using System.Collections.Concurrent;
using System.Text.Json;
using ZZZScannerNext.Core;
using ZZZScannerNext.Cleaning;

namespace ZZZScannerNext.Scanning;

public sealed partial class ScanController
{
    internal sealed record OcrWorkResult(
        int Index,
        DriveDiscExport? Export,
        TargetVerificationKind TargetVerificationKind,
        string? ErrorDetail,
        string? ErrorMessage,
        VerifiedInventoryPosition? Position = null, byte[]? FailureImage = null, DriveDiscLevel? StopLevel = null, int? StopOrdinal = null)
    {
        public static OcrWorkResult Success(
            int index,
            DriveDiscExport export,
            TargetVerificationKind targetVerificationKind,
            string? detail = null,
            VerifiedInventoryPosition? position = null)
        {
            return new OcrWorkResult(index, export, targetVerificationKind, detail, null, position);
        }

        public static OcrWorkResult Failure(
            int index,
            TargetVerificationKind targetVerificationKind,
            string errorDetail,
            string errorMessage, VerifiedInventoryPosition? position = null)
        {
            return new OcrWorkResult(index, null, targetVerificationKind, errorDetail, errorMessage, position);
        }
    }

    internal sealed class Counters
    {
        // Producer-owned. A deferred row can revisit the same cell on the next viewport.
        public HashSet<(int Row, int Column)> VisitedPositions { get; } = [];
        // External cancellation also applies while draining. A navigation error
        // alone must still let workers finish already captured items.
        public CancellationToken UserCancellation { get; init; }
        // One permit spans capture, recognition and ordered commit. Only the
        // producer waits, so a late first result can always reach the sorter.
        public SemaphoreSlim? Outstanding { get; init; }
        public int ReserveIndex(CancellationToken token)
        {
            Outstanding?.Wait(token);
            return Interlocked.Increment(ref Queued);
        }
        public bool StopOcr => UserCancellation.IsCancellationRequested || Volatile.Read(ref StopAfterIndex) > 0;
        public bool CoversCount(int? expected) => expected is > 0 && Visited == expected && Visited == Queued + Filtered;
#if SCANNER_202_TRIAL
        public bool HasVerifiedCoverage => false;
#else
        public bool HasVerifiedCoverage => Inventory.Confirmed == Visited && Visited == Queued + Filtered;
#endif
        public int Visited;
        public int Queued;
        public int Completed;
        public int Failed;
        public bool TraversalComplete;
        public InventoryCountState Inventory = new(null, null);
        public int Filtered;
        public int Retries;
        public int Recovered;
        public int ConsecutiveErrors;
        public int HealthEpoch;
        public int Missing;
        public int StopAfterIndex;
        public string? StopReason;
    }

    internal static void ConsumeOcrResults(
        BlockingCollection<OcrWorkResult> ocrResults,
        ConcurrentBag<DriveDiscExport> results,
        Counters counters,
        string outputDir,
        IProgress<ScanProgress> progress,
        ScanLog scanLog,
        DuplicateGuard duplicateGuard,
        ScanOptions options,
        CancellationTokenSource linked)
    {
        using var checkpoint = new ScanCheckpoint(outputDir, scanLog.WriteEvent);
        var pending = new SortedDictionary<int, OcrWorkResult>();
        var nextIndex = 1;
        foreach (var result in ocrResults.GetConsumingEnumerable())
        {
            if (counters.StopOcr)
            {
                continue;
            }

            if (result.Index < nextIndex || !pending.TryAdd(result.Index, result))
            {
                Interlocked.CompareExchange(ref counters.StopReason, "ocr_incomplete", null);
                scanLog.WriteEvent("OCR_RESULT_DUPLICATED", $"index={result.Index}");
                continue;
            }
            var previous = nextIndex;
            nextIndex = FlushOcrResults(pending, nextIndex, allowGaps: false, checkpoint, results, counters, outputDir, progress, scanLog, duplicateGuard, options, linked);
            if (nextIndex > previous) counters.Outstanding?.Release(nextIndex - previous);
        }

        nextIndex = FlushOcrResults(pending, nextIndex, allowGaps: true, checkpoint, results, counters, outputDir, progress, scanLog, duplicateGuard, options, linked);
        if (!counters.StopOcr && nextIndex <= counters.Queued)
            RecordMissing(nextIndex, counters.Queued, counters, scanLog);
        checkpoint.Snapshot(results);
    }

    private static void RecordMissing(int from, int through, Counters counters, ScanLog log)
    {
        counters.Missing += through - from + 1;
        Interlocked.CompareExchange(ref counters.StopReason, "ocr_incomplete", null);
        log.WriteEvent("OCR_RESULT_MISSING", $"from={from}, through={through}");
    }

    private static int FlushOcrResults(
        SortedDictionary<int, OcrWorkResult> pending,
        int nextIndex,
        bool allowGaps,
        ScanCheckpoint checkpoint,
        ConcurrentBag<DriveDiscExport> results,
        Counters counters,
        string outputDir,
        IProgress<ScanProgress> progress,
        ScanLog scanLog,
        DuplicateGuard duplicateGuard,
        ScanOptions options,
        CancellationTokenSource linked)
    {
        if (counters.StopOcr)
        {
            pending.Clear();
            return nextIndex;
        }

        while (pending.Count > 0 && !counters.StopOcr)
        {
            var index = nextIndex;
            if (!pending.TryGetValue(index, out var result))
            {
                if (!allowGaps)
                {
                    break;
                }

                index = pending.Keys.First();
                RecordMissing(nextIndex, index - 1, counters, scanLog);
                result = pending[index];
            }

            pending.Remove(index);
            nextIndex = Math.Max(nextIndex, index + 1);
            DriveDiscLevel? stopLevel = result.StopLevel;
            if (stopLevel is null && options.StopAtNonLevel15 && result.Export is { Level: not 15 } trigger)
                stopLevel = new DriveDiscLevel(trigger.Level, trigger.MaxLevel);
            if (stopLevel is { } level)
            {
                // Boundary evidence is not an exported item. It must still be
                // a real switch to a new position before it can stop the scan.
                if ((result.StopOrdinal is int expected
                        && (result.Position is not { } pos || (pos.Row - 1) * 9 + pos.Column != expected))
                    || !duplicateGuard.ObserveFailure(result.Index, result.TargetVerificationKind, result.Position))
                {
                    Interlocked.CompareExchange(ref counters.StopReason, "duplicate_guard", null);
                    Interlocked.CompareExchange(ref counters.StopAfterIndex, result.Index, 0);
                    scanLog.WriteEvent("OCR_REPEATED_POSITION", $"index={result.Index}");
                    linked.Cancel();
                    return nextIndex;
                }
                Interlocked.CompareExchange(ref counters.StopAfterIndex, result.Index, 0);
                Interlocked.CompareExchange(ref counters.StopReason, "non_level_15_stop", null);
                pending.Clear();
                var detail = result.ErrorDetail ?? BuildExportDetail(result.Export!);
                scanLog.WriteEvent("LEVEL_STOP_CONFIRMED", $"index={result.Index}, level={level.Current}, max={level.Maximum}, logicalRow={result.Position?.Row}, column={result.Position?.Column}, kind={result.TargetVerificationKind}");
                try { File.WriteAllText(Path.Combine(outputDir, $"{result.Index:0000}.non15.txt"), detail); }
                catch (Exception error) when (ScanCheckpoint.StorageError(error))
                {
                    counters.StopReason = "stop_record_failed";
                    scanLog.WriteEvent("OCR_DIAGNOSTICS_ERROR", $"index={result.Index}, error={error.GetType().Name}");
                }
                scanLog.Write($"Stop at #{result.Index}: detected non-15 drive disc {level.Rarity} {level.Current}/{level.Maximum}.");
                Report(progress, counters, $"检测到非15级驱动盘 #{result.Index}：{level.Current}/{level.Maximum}，扫描停止。");
                linked.Cancel();
                return nextIndex;
            }

            if (result.Export is not null)
            {
                counters.ConsecutiveErrors = 0;
                if (!duplicateGuard.Observe(result.Export, result.TargetVerificationKind, out var duplicateReason, result.Position))
                {
                    Interlocked.CompareExchange(ref counters.StopAfterIndex, result.Index, 0);
                    Interlocked.CompareExchange(ref counters.StopReason, "duplicate_guard", null);
                    scanLog.Write($"Duplicate guard canceled scan at #{result.Index}: {duplicateReason}");
                    Report(progress, counters, $"重复保护触发：{duplicateReason}");
                    linked.Cancel();
                    return nextIndex;
                }

                scanLog.WriteEvent(
                    "ITEM_TARGET_VERIFICATION",
                    $"index={result.Index}, kind={result.TargetVerificationKind}");
                if (result.Position is { } position)
                    scanLog.WriteEvent("ITEM_POSITION_VERIFIED", $"index={result.Index}, logicalRow={position.Row}, column={position.Column}, kind={result.TargetVerificationKind}");

                results.Add(result.Export);
                checkpoint.Commit(result.Export, results);
                Interlocked.Increment(ref counters.Completed);
                var message = result.Export.Index % 25 == 0
                    ? $"识别 #{result.Export.Index}：{result.Export.Name} {result.Export.Rarity} {result.Export.Level}/{result.Export.MaxLevel}"
                    : "";
                Report(progress, counters, message, result.Export);
            }
            else
            {
                if (!duplicateGuard.ObserveFailure(result.Index, result.TargetVerificationKind, result.Position))
                {
                    Interlocked.CompareExchange(ref counters.StopReason, "duplicate_guard", null);
                    Interlocked.CompareExchange(ref counters.StopAfterIndex, result.Index, 0);
                    scanLog.WriteEvent("OCR_REPEATED_POSITION", $"index={result.Index}");
                    linked.Cancel();
                    return nextIndex;
                }
                Interlocked.Increment(ref counters.Failed);
                if (++counters.ConsecutiveErrors % 3 == 0)
                {
                    Interlocked.Increment(ref counters.HealthEpoch);
                    scanLog.WriteEvent("OCR_HEALTH_CHECK", $"index={result.Index}, consecutiveFailures={counters.ConsecutiveErrors}, action=full_panel_without_templates");
                }
                scanLog.WriteEvent("OCR_ITEM_SKIPPED",
                    $"index={result.Index}, logicalRow={result.Position?.Row}, column={result.Position?.Column}, kind={result.TargetVerificationKind}");
                try
                {
                    File.WriteAllText(Path.Combine(outputDir, $"{result.Index:0000}.error.txt"), result.ErrorDetail ?? result.ErrorMessage ?? "Unknown OCR error");
                    var path = Path.Combine(Directory.CreateDirectory(Path.Combine(outputDir, "failed-items")).FullName, $"{result.Index:0000}");
                    File.WriteAllText(path + ".json", JsonSerializer.Serialize(new
                    {
                        result.Index, result.Position, verification = result.TargetVerificationKind.ToString(),
                        result.ErrorMessage, result.ErrorDetail
                    }, JsonDefaults.Write));
                    if (result.FailureImage is not null) File.WriteAllBytes(path + ".png", result.FailureImage);
                }
                catch (Exception ex) when (ScanCheckpoint.StorageError(ex))
                {
                    scanLog.WriteEvent("OCR_DIAGNOSTICS_ERROR", $"index={result.Index}, error={ex.GetType().Name}");
                }
                scanLog.Write($"OCR item failed #{result.Index}: {result.ErrorMessage}");
                Report(progress, counters, $"第 {result.Index} 件无法识别，已跳过并继续扫描。");
            }
        }

        return nextIndex;
    }
}
