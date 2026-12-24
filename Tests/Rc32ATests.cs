using System.Collections.Concurrent;
using System.Text.Json;
using ZZZScannerNext.Core;
using ZZZScannerNext.Scanning;
using ZZZScannerNext.WebSocket;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Rc32ATests()
    {
        foreach (bool stream in new[] { false, true })
        foreach (var scenario in new[] { "full", "limit", "empty", "level", "failed", "no-end", "missing", "cancelled",
            "under-count", "over-limit", "unverified", "wrong-count" })
            yield return ($"RC3.2-A terminal {scenario} stream={stream}", () => CheckWebCoverage(scenario, stream));
        yield return ("RC3.2-C still requires return evidence",
            () => WithRc21Dir(dir => EvidenceReport(dir, "missing-return", "1.0.54-rc3.2-c")));
        foreach (var issue in new[] { "normal", "return", "wrong-return", "missing-return", "pair-return",
            "pair-retry", "pair-no-details", "pair-mixed-generation", "same-frame", "generation", "lost-version" })
            yield return ("RC3.2-B benchmark " + issue, () => WithRc21Dir(dir => EvidenceReport(dir, issue, "1.0.54-rc3.2-b")));
        foreach (var issue in new[] { "normal", "no-detail", "same-frame", "generation", "lost-version", "duplicate-version" })
            yield return ("RC3.2-A benchmark " + issue, () => WithRc21Dir(dir => EvidenceReport(dir, issue, "1.0.54-rc3.2-a")));
        yield return ("RC3.2-A cancellation during ordered drain", () => WithRc21Dir(dir => CancelAtCommit(dir, false)));
        yield return ("RC3.2-A cancellation before ordered drain", () => WithRc21Dir(dir => CancelAtCommit(dir, true)));
        yield return ("RC3.2-A stop versus final delivery", CheckStopRace);
        yield return ("RC3.2-A stopped OCR does not retry or publish", CheckStoppedBatch);
        yield return ("RC3.2-A legacy count boundaries", CheckLegacyEnd);
        yield return ("RC3.2-A replay selection before panel", PanelReplay.CheckClock);
        yield return ("RC3.2-E synthetic panel replay", PanelReplay.RunSynthetic);
        if (Environment.GetEnvironmentVariable("ZZZ_SCANNER_RC1_FIXTURE") is { Length: > 0 } root)
            yield return ("RC3.2-A real panel replay controls", () => PanelReplay.Run(root, false));
    }

    private static Task CheckWebCoverage(string scenario, bool stream)
    {
        int count = scenario == "empty" ? 0 : 2;
        int failed = scenario == "failed" ? 1 : 0;
        int queued = count + failed + (scenario is "missing" or "level" ? 1 : 0);
        bool full = scenario is "full" or "empty";
        bool level = scenario == "level";
        var outcome = ScanOutcome.Decide(level ? "non_level_15_stop" : null, scenario == "cancelled", !level,
            scenario is not ("no-end" or "limit" or "under-count" or "level"), queued, count, failed,
            scenario switch { "limit" => 2, "under-count" => 10, "over-limit" => 1, _ => 0 },
            level ? 3 : 0, level, scenario != "unverified");
        var result = new ScanSessionResult
        {
            Outcome = outcome, Partial = outcome.Partial, TerminationCode = outcome.Code,
            Items = Enumerable.Range(1, scenario == "wrong-count" ? 1 : count).Select(SampleDisc).ToList(),
            Visited = queued, Completed = count, Queued = queued, Failed = failed
        };
        var wire = JsonSerializer.SerializeToElement(WebSocketHost.CompletionPayload(result, stream), JsonDefaults.Wire);
        AssertEqual(full, wire.GetProperty("inventoryComplete").GetBoolean());
        AssertEqual(scenario == "full", wire.GetProperty("eligibleForRemoveMissing").GetBoolean());
        // The pre-1.0.54 calculator knows only partial and failed.
        AssertEqual(!full, wire.GetProperty("partial").GetBoolean());
        AssertEqual(!stream, wire.TryGetProperty("items", out _));
        AssertEqual(outcome.TaskComplete, wire.GetProperty("taskComplete").GetBoolean());
        if (scenario == "limit")
        {
            var cli = ScanRunResultFactory.FromSession(result);
            AssertTrue(cli.Success && !cli.Partial && outcome.ExitCode == 0);
            AssertEqual("item_limit_reached", wire.GetProperty("terminationCode").GetString()!);
        }
        if (scenario is "no-end" or "under-count" or "over-limit" or "missing" or "failed")
            AssertTrue(!outcome.TaskComplete && outcome.Partial);
        return Task.CompletedTask;
    }

    private static async Task CheckStopRace()
    {
        var stopped = new WebSocketHost.ScanDecision();
        AssertTrue(stopped.TryStop() && !stopped.TryFinish() && !stopped.TryStop());
        AssertTrue(stopped.FinishAsCancellation(new InvalidOperationException()));
        var fault = new WebSocketHost.ScanDecision();
        AssertTrue(!fault.FinishAsCancellation(new InvalidOperationException()) && !fault.TryStop());
        var interrupted = new WebSocketHost.ScanDecision();
        AssertTrue(interrupted.FinishAsCancellation(new OperationCanceledException()) && !interrupted.TryStop());
        var finished = new WebSocketHost.ScanDecision();
        AssertTrue(finished.TryFinish() && !finished.TryStop() && !finished.TryFinish());
        for (int i = 0; i < 50; i++)
        {
            var decision = new WebSocketHost.ScanDecision();
            var results = await Task.WhenAll(Task.Run(decision.TryStop), Task.Run(decision.TryFinish));
            AssertTrue(results[0] != results[1] && decision.StopRequested == results[0]);
        }
    }

    private static Task CheckLegacyEnd()
    {
        var counters = new ScanController.Counters { Visited = 36, Queued = 30, Filtered = 6 };
        AssertTrue(counters.CoversCount(36) && !counters.CoversCount(988) && !counters.CoversCount(null));
        counters.Filtered--;
        AssertTrue(!counters.CoversCount(36));
        AssertEqual(ScanEarlyStopDisposition.DiscardQueuedOcr, ScanEarlyStopPolicy.Resolve(true, false, true, false));
        AssertEqual(ScanEarlyStopDisposition.DrainQueuedOcr, ScanEarlyStopPolicy.Resolve(false, true, false, true));
        return Task.CompletedTask;
    }

    private static Task CheckStoppedBatch()
    {
        bool stop = false;
        int published = 0, retries = 0;
        IsolatedOcr.Run<object, int>(2, () => new(), (_, i) =>
        {
            stop = true;
            throw new InvalidDataException();
        }, (i, _) => ++retries, _ => published++, () => stop);
        AssertEqual(0, retries);
        AssertEqual(0, published);
        return Task.CompletedTask;
    }

    private sealed class StopOnItem(CancellationTokenSource stop) : IProgress<ScanProgress>
    {
        public List<int> Streamed { get; } = [];
        public void Report(ScanProgress value)
        {
            if (value.Item is null) return;
            Streamed.Add(value.Item.Index);
            stop.Cancel();
        }
    }

    private static void CancelAtCommit(string dir, bool before)
    {
        using var stop = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var counters = new ScanController.Counters { Queued = 4, UserCancellation = stop.Token };
        using var queue = new BlockingCollection<ScanController.OcrWorkResult>();
        using var log = new ScanController.ScanLog(Path.Combine(dir, "scan.log"));
        var results = new ConcurrentBag<DriveDiscExport>();
        var progress = new StopOnItem(stop);
        foreach (var i in new[] { 4, 3, 2, 1 })
            queue.Add(ScanController.OcrWorkResult.Success(i, SampleDisc(i), TargetVerificationKind.IdenticalNeighborRoundTrip,
                null, new VerifiedInventoryPosition(1, i)));
        queue.CompleteAdding();
        if (before) stop.Cancel();
        ScanController.ConsumeOcrResults(queue, results, counters, dir, progress, log, new DuplicateGuard(9), new(), linked);
        AssertEqual(before ? 0 : 1, counters.Completed);
        AssertEqual(0, counters.Missing);
        AssertTrue(queue.IsCompleted && results.Select(item => item.Index).SequenceEqual(progress.Streamed));
        if (before) AssertTrue(!File.Exists(Path.Combine(dir, ScanCheckpoint.JournalName)));
        else AssertTrue(ScanCheckpoint.ReadJournal(dir).Select(item => item.Index).SequenceEqual(progress.Streamed));
    }
}
