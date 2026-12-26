using System.Buffers;
using System.Drawing;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using ZZZScannerNext.Scanning;
using ImageSignature = ZZZScannerNext.Scanning.ScanController.ImageSignature;
using PanelCapture = ZZZScannerNext.Scanning.ScanController.PanelCapture;
using ScanRuntimeState = ZZZScannerNext.Scanning.ScanController.ScanRuntimeState;
using CvRect = System.Drawing.Rectangle;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> M3FastWinTests201()
    {
        yield return ("M3 fixture geometry, anchor and dense-text preconditions", M3FixtureSelfCheckAsync);

        yield return ("M3 F1 first DetailCandidate.Verify fails and retries within DetailGraceMs",
            M3F1RetrySucceedsAsync);
        yield return ("M3 F1 persistent DetailCandidate failure waits DetailGraceMs with GraceElapsed",
            M3F1PersistentFailureAsync);
        yield return ("M3 F1 zero-distance after latch bypasses DetailCandidate until DetailGraceMs",
            M3F1ZeroDistanceBypassAsync);
        yield return ("M3 F1 CanContinue layout change falls back to neighbour review",
            M3F1CanContinueLayoutMismatchAsync);
        yield return ("M3 F1 retry with firstDistance>8 never emits accepted=True and keeps ScanBenchmark valid",
            M3F1RetryDistanceAbove8NeverAcceptedAsync);

        yield return ("M3 F2 grid_anchor double-frame SelectedAt accepts and passes ScanBenchmark",
            M3F2GridAnchorAcceptsAsync);
        yield return ("M3 F2 grid_anchor accepts 10-ROI layout",
            M3F2GridAnchorTenRoiAsync);
        yield return ("M3 F2 border onTarget true skips candidate SelectedAt and uses border source",
            M3F2BorderPreferredAsync);
        yield return ("M3 F2 wrong tile grid_anchor SelectedAt=false rejected",
            M3F2WrongTileRejectedAsync);

        foreach (int distance in new[] { 2, 5, 12, 14 })
            yield return ($"M3 F3 weak 8x4 distance {distance} promotes before 110ms Normal pacing 0 revisit",
                () => M3F3WeakPromotesAsync(distance));
        yield return ("M3 F3 10-ROI weak 8x4 distance 5 promotes before 110ms Normal pacing 0 revisit",
            M3F3TenRoiWeakPromotesAsync);
        yield return ("M3 F3 wrong-tile grid gate blocks weak promotion",
            M3F3WrongTileGateAsync);
        yield return ("M3 F3 identical #649 bypasses weak promotion and round-trips",
            M3F3Identical649Async);
        yield return ("M3 F3 frozen stale panel without text edit never promotes and recovers",
            M3F3FrozenStaleAsync);
        foreach (int shift in new[] { -2, -1, 1, 2 })
            yield return ($"M3 F3 pure rigid shift {shift:+0;-0}px rejected",
                () => M3F3PureShiftAsync(shift));
        foreach (int dy in new[] { -2, 1, 2 })
            yield return ($"M3 F3 pure vertical rigid shift dy={dy:+0;-0}px rejected",
                () => M3F3VerticalShiftAsync(dy));
        yield return ("M3 F3 1300ms delayed load never promotes early and recovers B",
            M3F3DelayedLoad1300Async);

        yield return ("M3 Q2 R1 policy constants and CanClickTrackAboveThumb boundaries",
            M3R1ClickGateAsync);
        yield return ("M3 Q2 R1 deep track clicks and near-top wheel thresholds",
            M3R1DeepAndNearTopAsync);
        yield return ("M3 Q2 R1 two-click stall abort and stall reset on progress",
            M3R1StallAsync);
        yield return ("M3 Q2 R1 reversal, generation, and missing-thumb immediate abort",
            M3R1AbortPrecedenceAsync);

        yield return ("S3.1 Uneven pace: similar non-identical disc accepts locally via 2-frame text review",
            S31UnevenSimilarAcceptsLocallyAsync);
        yield return ("S3.1 Uneven pace: identical distance=0 still forces round-trip",
            S31UnevenIdenticalStillRoundTripsAsync);
        yield return ("S3.1 Slow pace: similar non-identical disc stays conservative and round-trips",
            S31SlowSimilarStillRoundTripsAsync);
        yield return ("S3.1 Uneven pace: postScrollFirstCell and rigid shift still reject local accept",
            S31UnevenPostScrollAndShiftRejectAsync);
    }

    private static void M3FastWinEvidenceReport(string dir)
    {
        EvidenceReport(dir, "normal", "2.0.1-m3");
        TestCoverageReport(dir, "valid");
        var path = Path.Combine(dir, "scan.log");
        var text = File.ReadAllText(path).Replace("1.0.54-rc2.1", "2.0.1-m3");
        const string detail = "PANEL_DETAIL_CHECK: logicalRow=1, column=2, generation=1, sameSession=True, firstFrame=12, secondFrame=15, firstDistance=5, changedFields=2, distance=5, fields=12, onTarget=True, accepted=True, selectionSource=grid_anchor";
        const string timing = "CELL_TIMING: index=2, pass=1, logicalRow=1, visualRow=1, col=2/2, afterScroll=False, postScrollFirstCell=False, panelWaitMs=160.0, enqueueWaitMs=0.0, fallback=False, visibleRois=12/12, totalMs=180, panelFrames=14, changeMs=50.0, selectionChangeMs=40.0, fullRoiMs=50.0, stableMs=60.0, panelTextStableMs=60.0, panelStableSource=panel, panelStabilityReason=configured_panel, targetSelectionStableFrames=2, targetVerificationKind=ChangedText, rarityProbeMs=5.0, selectionProbeMs=0.1, captureMs=150.0, signatureMs=2.0, visibleRoiMs=3.0, frameLoopMs=160.0, frameToBitmapMs=0.5, bitmapCreatedCount=1, quickAccept=False, quickRejectReason=disabled, adaptiveThrottleMs=0, ocrBacklogBeforeEnqueue=0, adaptivePanelMinMs=120, adaptivePanelSamples=2, adaptivePanelReason=warmup, panelAcceptMode=Safe, postScrollAcceptMode=Safe, panelMinFloorMs=120, roiCompleteFrames=12, selectedStableFrames=2, acceptGateReason=ready, panelFloorMode=Static, sameRowPanelFloorMs=120, postScrollPanelFloorMs=120, panelFloorReason=warmup, floorWaitLimitedMs=0.0, panelAcceptElapsedVsFloorMs=40.0, scrollTickDelayMs=60, accept=aligned_text_confirmed_full_roi, moveMs=0.2, clickMs=1.0, clickToReadyMs=200, initialWaitMs=30.0, frameWaitMs=5.0, sharedReads=4";
        File.WriteAllText(path, text + $"[2026-12-21T00:00:04Z] EVENT #90 {detail}\n[2026-12-21T00:00:04Z] EVENT #91 {timing}\n");
        AssertEqual(0, RunBenchmarkQuiet(dir));
        File.WriteAllText(path, File.ReadAllText(path).Replace("onTarget=True", "onTarget=False"));
        AssertEqual(1, RunBenchmarkQuiet(dir));
        File.WriteAllText(path, File.ReadAllText(path).Replace("onTarget=False", "onTarget=True").Replace("candidate=2.0.1-m3", "candidate=2.0.1-s04-observe"));
        AssertEqual(1, RunBenchmarkQuiet(dir));
    }

    private static int RunBenchmarkQuiet(string dir, out string output)
    {
        var original = Console.Out;
        using var sink = new StringWriter();
        try
        {
            Console.SetOut(sink);
            int code = ScanBenchmark.Run(dir, null);
            Console.SetOut(original);
            output = sink.ToString();
            return code;
        }
        finally { Console.SetOut(original); }
    }

    private static int RunBenchmarkQuiet(string dir) => RunBenchmarkQuiet(dir, out _);

    private static ScanRuntimeState NewM3Runtime(ScanProfile profile)
    {
        var options = new ScanOptions { FastMode = true, CaptureMode = CaptureMode.Dxgi };
        var runtime = ScanController.CreateRuntime(options, profile, 16);
        runtime.Positions = new VerifiedInventoryTraversal(9);
        runtime.FastModeActive = true;
        runtime.VisualProfileId = Speed201EnvironmentGate.VerifiedVisualProfileId;
        return runtime;
    }

    private static async Task M3FixtureSelfCheckAsync()
    {
        var f = M3Cards.Shared;
        foreach (var cell in new[] { new SelectionGridCell(1, 1), new SelectionGridCell(1, 2), new SelectionGridCell(1, 3), new SelectionGridCell(2, 5), new SelectionGridCell(4, 9) })
        {
            var window = new M3Window(f) { SelectedCell = cell };
            using var grid = window.CaptureFrame(f.GridRect);
            var geometry = SelectionAnchorGeometry.FromProfile(f.Profile, window.ClientScreenRect, f.GridRect);
            var found = SelectionAnchorDetector.FindUnique(grid, geometry, f.Profile.VisualProbes?.SelectionAnchor ?? new SelectionAnchorPolicy());
            AssertTrue(found.Unique && found.Row == cell.Row && found.Column == cell.Column,
                $"Expected unique anchor at {cell}, got {found.Verdict} row={found.Row} col={found.Column}");
        }

        var baseline = f.Baseline12;
        foreach (int distance in new[] { 2, 5, 12, 14 })
        {
            var pair = f.ChangedPair(12, distance, M3Cards.DefaultChangedRois);
            AssertEqual(distance, M3ProbeDistance(baseline.BaseProbes, pair.Target.BaseProbes));
            AssertTrue(pair.Target.VisibleCount == 12);
            AssertTrue(pair.Target.Texts[11] is { Length: 576 });
            using var frame = pair.Target.WrapFrame(1);
            int confirmed = 0;
            for (int i = 2; i < 12; i++)
                if (PanelChangeEvidence.ConfirmedChange(pair.BaselineTexts[i], pair.Target.Texts[i], pair.Target.Texts[i], frame, f.ProbeRects[i]))
                    confirmed++;
            AssertTrue(confirmed == M3Cards.DefaultChangedRois.Length, $"Expected {M3Cards.DefaultChangedRois.Length} confirmed fields, got {confirmed}");
        }

        var tenPair = f.ChangedPair(10, 5, M3Cards.DefaultChangedRois);
        AssertEqual(10, tenPair.Target.VisibleCount);
        AssertTrue(tenPair.Target.VisibleCount is 10 or 12);
        var tenBaseline = M3Cards.BuildBaselineArray(baseline, 10, 1);
        AssertTrue(tenBaseline[9].Text is not null && tenBaseline[10].Text is null);

        foreach (int shift in new[] { -2, -1, 1, 2 })
        {
            var shifted = f.Shifted(shift);
            AssertEqual(12, shifted.VisibleCount);
        }
        await Task.CompletedTask;
    }

    private static int M3ProbeDistance(IReadOnlyList<ImageSignature> a, IReadOnlyList<ImageSignature> b)
    {
        int max = 0;
        for (int i = 0; i < Math.Min(a.Count, b.Count); i++)
            max = Math.Max(max, VisualProbeEvaluator.MeasureLuminanceMovement(a[i].Samples, b[i].Samples));
        return max;
    }

    private static async Task<PanelCapture> M3InnerAsync(
        M3Cards cards, M3Window window, ScanRuntimeState runtime, ScanController.ScanLog log,
        ImageSignature[]? previous, int? timeoutOverrideMs = null, bool postScrollFirstCell = false,
        SelectionGridCell? expectedSelection = null, SelectionGridCell? cell = null)
    {
        var method = typeof(ScanController).GetMethod("CaptureStablePanelAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var cellParam = method.GetParameters().Single(p => p.Name == "cell").ParameterType;
        var cellType = Nullable.GetUnderlyingType(cellParam)!;
        object? cellObj = cell is { } c
            ? Activator.CreateInstance(cellType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[] { c.Row, c.Column }, null)
            : null;
        var map = new Dictionary<string, object?>
        {
            ["window"] = window,
            ["profile"] = cards.Profile,
            ["panelRect"] = cards.PanelRect,
            ["rois"] = cards.Rois,
            ["statOffset"] = cards.StatOffset,
            ["panelChangeProbeRect"] = cards.ChangeRect,
            ["previousPanelSignatures"] = previous,
            ["selectionProbeRect"] = cards.SelectionProbeRect,
            ["beforeSelectionSignature"] = window.BeforeSelectionSignature,
            ["runtimeState"] = runtime,
            ["scanLog"] = log,
            ["token"] = CancellationToken.None,
            ["postScrollFirstCell"] = postScrollFirstCell,
            ["sceneAdaptivePanelFloorEligible"] = false,
            ["timeoutOverrideMs"] = timeoutOverrideMs,
            ["onlyDisc"] = false,
            ["cell"] = cellObj,
            ["visit"] = null,
            ["expectedSelection"] = expectedSelection,
            ["previousEarlyBaseline"] = null,
            ["allowEarlyCapture"] = false,
            ["resampling"] = false
        };
        var args = method.GetParameters().Select(p => map[p.Name!]).ToArray();
        var task = (Task)method.Invoke(null, args)!;
        await task;
        return (PanelCapture)task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static Task<PanelCapture> M3OuterAsync(
        M3Cards cards, M3Window window, ScanRuntimeState runtime, ScanController.ScanLog log,
        ImageSignature[]? previous, bool postScrollFirstCell = false)
    {
        var context = new ScanController.PanelContext(window, cards.Profile, cards.PanelRect, cards.Rois,
            cards.StatOffset, cards.ChangeRect, runtime, log);
        var targetCell = window.TargetCell;
        var neighborCell = new SelectionGridCell(targetCell.Row, targetCell.Column == 1 ? 2 : 1);
        var neighborPoint = cards.CellCenter(neighborCell.Row, neighborCell.Column);
        var target = new ScanController.PanelTarget(cards.ClickPoint,
            new ScanController.PanelLocation(neighborPoint, neighborCell),
            1, targetCell.Row, targetCell.Column, 9, targetCell.Row);
        var evidence = new ScanController.ClickEvidence(previous, cards.SelectionProbeRect, window.BeforeSelectionSignature);
        return ScanController.CaptureStablePanelWithRetryAsync(context, target, evidence, CancellationToken.None,
            postScrollFirstCell, false, false, false);
    }

    private static TimeoutException UnwrapTimeout(Exception ex)
    {
        while (ex is TargetInvocationException { InnerException: not null } tie) ex = tie.InnerException!;
        if (ex is TimeoutException timeout) return timeout;
        throw new InvalidOperationException($"Expected TimeoutException, got {ex.GetType().FullName}: {ex.Message}", ex);
    }

    private static bool ReadGraceElapsed(TimeoutException ex) =>
        (bool)(ex.GetType().GetProperty("GraceElapsed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(ex)!);

    private static string[] ReadLogLines(string path)
    {
        return File.Exists(path) ? File.ReadAllLines(path) : Array.Empty<string>();
    }

    private static List<string> DetailLines(IEnumerable<string> lines, bool? accepted = null) =>
        lines.Where(l => l.Contains(" PANEL_DETAIL_CHECK: ", StringComparison.Ordinal)
            && (accepted is null || l.Contains($"accepted={accepted.Value}", StringComparison.Ordinal))).ToList();

    private static ScanRuntimeState NewM3RuntimeWithPace(ScanProfile profile, ScanPace targetPace)
    {
        var runtime = NewM3Runtime(profile);
        if (targetPace == ScanPace.Uneven)
        {
            runtime.Pacing.Observe(350, 40, false, true); // +4 -> Uneven (pressure=4)
            AssertEqual(ScanPace.Uneven, runtime.Pacing.Pace);
        }
        else if (targetPace == ScanPace.Slow)
        {
            runtime.Pacing.Observe(700, 40, false, true);
            runtime.Pacing.Observe(700, 40, false, true);
            AssertEqual(ScanPace.Slow, runtime.Pacing.Pace);
        }
        return runtime;
    }

    private static async Task S31UnevenSimilarAcceptsLocallyAsync()
    {
        var cards = M3Cards.Shared;
        var pair = cards.ChangedPair(12, 5, M3Cards.DefaultChangedRois);
        var window = CreateTargetWindow(cards);
        window.CurrentCard = pair.Target;
        window.PanelCardSelector = w => w.AttemptElapsedMs < 45 ? cards.TransientFlash : pair.Target;

        var runtime = NewM3RuntimeWithPace(cards.Profile, ScanPace.Uneven);
        var dir = Directory.CreateTempSubdirectory("s31-uneven-ok-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await M3OuterAsync(cards, window, runtime, log, pair.Baseline);
            }
            using (capture)
            {
                AssertEqual(TargetVerificationKind.ChangedText, capture.TargetVerificationKind);
                AssertEqual("aligned_text_confirmed_full_roi", capture.AcceptReason);
                AssertTrue(capture.WaitMilliseconds < 700, $"Expected local accept before DetailGraceMs, got {capture.WaitMilliseconds}");
            }
            var lines = ReadLogLines(logPath);
            var checks = DetailLines(lines, accepted: true);
            AssertEqual(1, checks.Count);
            AssertTrue(!lines.Any(l => l.Contains("PANEL_RETURN_CONFIRMED") || l.Contains("PANEL_STALE_RETRY") || l.Contains("PANEL_FINAL_FRAME_UNCHANGED")),
                "Expected 0 neighbor round-trips under Uneven for verified similar different disc");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S31UnevenIdenticalStillRoundTripsAsync()
    {
        var cards = M3Cards.Shared;
        var baseline = cards.Baseline12;
        var window = CreateTargetWindow(cards);
        window.CurrentCard = baseline;
        window.PanelCardSelector = w => w.SelectedCell != w.TargetCell ? cards.TransientFlash : baseline;
        var runtime = NewM3RuntimeWithPace(cards.Profile, ScanPace.Uneven);
        var dir = Directory.CreateTempSubdirectory("s31-uneven-ident-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await M3OuterAsync(cards, window, runtime, log, baseline.BaseProbesFor(12, 1));
            }
            using (capture)
            {
                AssertEqual(TargetVerificationKind.IdenticalNeighborRoundTrip, capture.TargetVerificationKind);
            }
            var lines = ReadLogLines(logPath);
            AssertEqual(0, DetailLines(lines, accepted: true).Count);
            AssertEqual(1, lines.Count(l => l.Contains("PANEL_RETURN_CONFIRMED")));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S31SlowSimilarStillRoundTripsAsync()
    {
        var cards = M3Cards.Shared;
        var pair = cards.ChangedPair(12, 5, M3Cards.DefaultChangedRois);
        var window = CreateTargetWindow(cards);
        window.CurrentCard = pair.Target;
        window.PanelCardSelector = w => w.SelectedCell != w.TargetCell ? cards.Baseline12
            : w.AttemptElapsedMs < 45 ? cards.TransientFlash : pair.Target;
        var runtime = NewM3RuntimeWithPace(cards.Profile, ScanPace.Slow);
        var dir = Directory.CreateTempSubdirectory("s31-slow-sim-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await M3OuterAsync(cards, window, runtime, log, pair.Baseline);
            }
            using (capture)
            {
                AssertEqual(TargetVerificationKind.IdenticalNeighborRoundTrip, capture.TargetVerificationKind);
            }
            var lines = ReadLogLines(logPath);
            AssertEqual(0, DetailLines(lines, accepted: true).Count);
            AssertEqual(1, lines.Count(l => l.Contains("PANEL_RETURN_CONFIRMED")));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S31UnevenPostScrollAndShiftRejectAsync()
    {
        var cards = M3Cards.Shared;
        var pair = cards.ChangedPair(12, 5, M3Cards.DefaultChangedRois);
        // 1. postScrollFirstCell under Uneven must NOT accept locally.
        var wPost = CreateTargetWindow(cards);
        wPost.CurrentCard = pair.Target;
        wPost.PanelCardSelector = w => w.SelectedCell != w.TargetCell ? cards.Baseline12
            : w.AttemptElapsedMs < 45 ? cards.TransientFlash : pair.Target;
        var dir = Directory.CreateTempSubdirectory("s31-uneven-ps-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "ps.log");
            PanelCapture cap;
            using (var log = new ScanController.ScanLog(logPath))
            {
                cap = await M3OuterAsync(cards, wPost, NewM3RuntimeWithPace(cards.Profile, ScanPace.Uneven), log, pair.Baseline, postScrollFirstCell: true);
            }
            using (cap)
            {
                AssertEqual(TargetVerificationKind.IdenticalNeighborRoundTrip, cap.TargetVerificationKind);
            }
            AssertEqual(0, DetailLines(ReadLogLines(logPath), accepted: true).Count);

            // 2. Rigid shift only under Uneven must NOT accept locally.
            var shifted = cards.Shifted(1);
            var wShift = CreateTargetWindow(cards);
            wShift.CurrentCard = shifted;
            wShift.PanelCardSelector = _ => shifted;
            var shiftLog = Path.Combine(dir, "shift.log");
            TimeoutException thrown;
            using (var log = new ScanController.ScanLog(shiftLog))
            {
                try
                {
                    using var unexpected = await M3InnerAsync(cards, wShift, NewM3RuntimeWithPace(cards.Profile, ScanPace.Uneven), log,
                        cards.Baseline12.BaseProbesFor(12, 1), 1200, false, wShift.TargetCell, wShift.TargetCell);
                    throw new InvalidOperationException("Rigid shift unexpectedly accepted under Uneven.");
                }
                catch (Exception ex) when (ex is TimeoutException or TargetInvocationException)
                {
                    thrown = UnwrapTimeout(ex);
                }
            }
            AssertEqual("StalePanelException", thrown.GetType().Name);
            AssertEqual(0, DetailLines(ReadLogLines(shiftLog), accepted: true).Count);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static M3Window CreateTargetWindow(M3Cards cards, SelectionGridCell? target = null)
    {
        var t = target ?? new SelectionGridCell(1, 2);
        var window = new M3Window(cards, t, new SelectionGridCell(t.Row, t.Column == 1 ? 2 : 1));
        window.SelectedCell = window.BaselineTile;
        window.CurrentCard = cards.Baseline12;
        window.BeforeSelectionSignature = new ImageSignature(0,
            window.CaptureSelectionSamples(cards.SelectionProbeRect), true);
        window.SelectedCell = t;
        return window;
    }

    private static async Task M3F1RetrySucceedsAsync()
    {
        var cards = M3Cards.Shared;
        var pair = cards.ChangedPair(12, 5, M3Cards.DefaultChangedRois);
        var window = CreateTargetWindow(cards);
        window.CurrentCard = pair.Target;
        window.PanelCardSelector = w => w.AttemptElapsedMs < 45 ? cards.TransientFlash : pair.Target;
        window.SuppressBorderCrop = w => w.AttemptElapsedMs >= 129.5 && w.AttemptElapsedMs < 130.5;

        var runtime = NewM3Runtime(cards.Profile);
        var dir = Directory.CreateTempSubdirectory("m3-f1-").FullName;
        try
        {
            string[] lines;
            PanelCapture capture;
            string logPath = Path.Combine(dir, "scan.log");
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await M3OuterAsync(cards, window, runtime, log, pair.Baseline);
            }
            using (capture)
            {
                lines = ReadLogLines(logPath);
                AssertEqual(TargetVerificationKind.ChangedText, capture.TargetVerificationKind);
                AssertEqual("aligned_text_confirmed_full_roi", capture.AcceptReason);
                AssertTrue(capture.WaitMilliseconds < 700, $"Expected accept before DetailGraceMs, got {capture.WaitMilliseconds}");
            }
            var checks = DetailLines(lines);
            AssertEqual(2, checks.Count);
            AssertTrue(checks[0].Contains("accepted=False", StringComparison.Ordinal) && checks[0].Contains("selectionSource=none", StringComparison.Ordinal), checks[0]);
            AssertTrue(checks[1].Contains("accepted=True", StringComparison.Ordinal) && checks[1].Contains("onTarget=True", StringComparison.Ordinal) && checks[1].Contains("selectionSource=border", StringComparison.Ordinal), checks[1]);
            AssertTrue(!lines.Any(l => l.Contains("PANEL_STALE_RETRY") || l.Contains("PANEL_RETURN_CONFIRMED") || l.Contains("PANEL_FINAL_FRAME_UNCHANGED") || l.Contains("PANEL_CAPTURE_RETRY")), "Expected 0 revisit events");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task M3F1PersistentFailureAsync()
    {
        var cards = M3Cards.Shared;
        var pair = cards.ChangedPair(12, 5, M3Cards.DefaultChangedRois);
        var runtime = NewM3Runtime(cards.Profile);
        var dir = Directory.CreateTempSubdirectory("m3-f1p-").FullName;
        try
        {
            string logPath = Path.Combine(dir, "inner.log");
            var window = CreateTargetWindow(cards);
            window.CurrentCard = pair.Target;
            window.PanelCardSelector = w => w.AttemptElapsedMs < 45 ? cards.TransientFlash : pair.Target;
            window.SuppressBorderCrop = w => w.AttemptElapsedMs >= 120;
            window.GridBorderSelector = _ => new SelectionGridCell(1, 3);

            TimeoutException thrown;
            using (var log = new ScanController.ScanLog(logPath))
            {
                try
                {
                    using var unexpected = await M3InnerAsync(cards, window, runtime, log, pair.Baseline, 1200, false, window.TargetCell, window.TargetCell);
                    throw new InvalidOperationException("Persistent failure unexpectedly accepted.");
                }
                catch (Exception ex) when (ex is TimeoutException or TargetInvocationException)
                {
                    thrown = UnwrapTimeout(ex);
                }
            }
            AssertEqual("StalePanelException", thrown.GetType().Name);
            AssertTrue(ReadGraceElapsed(thrown), $"Expected GraceElapsed=true after full DetailGraceMs, msg={thrown.Message}, elapsed={window.AttemptElapsedMs}, tail={string.Join(" | ", ReadLogLines(logPath).TakeLast(6))}");
            AssertTrue(window.AttemptElapsedMs >= 700 && window.AttemptElapsedMs < 780, $"Expected elapsed in [700,780), got {window.AttemptElapsedMs}");
            var innerLines = ReadLogLines(logPath);
            var checks = DetailLines(innerLines, false);
            AssertTrue(checks.Count >= 8, $"Expected multiple grace-window retries, got {checks.Count}");
            AssertEqual(0, DetailLines(innerLines, true).Count);
            AssertTrue(checks.All(l => l.Contains("selectionSource=none", StringComparison.Ordinal)));
            AssertEqual(1, innerLines.Count(l => l.Contains(" PANEL_FINAL_FRAME_UNCHANGED: ", StringComparison.Ordinal)));

            string outerLogPath = Path.Combine(dir, "outer.log");
            var window2 = CreateTargetWindow(cards);
            var witnessCard = cards.ChangedPair(12, 20, M3Cards.DefaultChangedRois).Target;
            window2.PanelCardSelector = w => w.SelectedCell != w.TargetCell ? witnessCard : w.AttemptElapsedMs < 45 ? cards.TransientFlash : pair.Target;
            window2.SuppressBorderCrop = w => w.AttemptElapsedMs >= 120;
            window2.GridBorderSelector = w => w.AttemptElapsedMs < 550 ? new SelectionGridCell(1, 3) : w.SelectedCell;
            PanelCapture recovered;
            try
            {
                using var log = new ScanController.ScanLog(outerLogPath);
                recovered = await M3OuterAsync(cards, window2, NewM3Runtime(cards.Profile), log, pair.Baseline);
            }
            catch (Exception ex)
            {
                var chain = new List<string>();
                for (var e = ex; e is not null; e = e.InnerException) chain.Add($"{e.GetType().Name}: {e.Message}");
                throw new InvalidOperationException($"{string.Join(" -> ", chain)} | elapsed={window2.AttemptElapsedMs} | tail={string.Join(" ; ", ReadLogLines(outerLogPath).TakeLast(12))}");
            }
            using (recovered)
            {
                var outerLines = ReadLogLines(outerLogPath);
                AssertEqual(TargetVerificationKind.IdenticalNeighborRoundTrip, recovered.TargetVerificationKind);
                AssertEqual(1, outerLines.Count(l => l.Contains(" PANEL_RETURN_CONFIRMED: ", StringComparison.Ordinal)));
                AssertEqual(1, outerLines.Count(l => l.Contains(" PANEL_STALE_RETRY: ", StringComparison.Ordinal)));
                AssertEqual(0, DetailLines(outerLines, true).Count);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task M3F1ZeroDistanceBypassAsync()
    {
        var cards = M3Cards.Shared;
        var baseline = cards.Baseline12;
        var window = CreateTargetWindow(cards);
        window.CurrentCard = cards.TransientFlash;
        window.PanelCardSelector = w => w.AttemptElapsedMs < 45 ? cards.TransientFlash : baseline;

        var runtime = NewM3Runtime(cards.Profile);
        var dir = Directory.CreateTempSubdirectory("m3-f1z-").FullName;
        try
        {
            string logPath = Path.Combine(dir, "inner.log");
            TimeoutException thrown;
            using (var log = new ScanController.ScanLog(logPath))
            {
                try
                {
                    using var unexpected = await M3InnerAsync(cards, window, runtime, log, baseline.BaseProbesFor(12, 1), null, false, window.TargetCell, window.TargetCell);
                    throw new InvalidOperationException("Zero-distance panel unexpectedly accepted without round-trip.");
                }
                catch (Exception ex) when (ex is TimeoutException or TargetInvocationException)
                {
                    thrown = UnwrapTimeout(ex);
                }
            }
            AssertEqual("StalePanelException", thrown.GetType().Name);
            AssertTrue(ReadGraceElapsed(thrown));
            AssertTrue(window.AttemptElapsedMs >= 700 && window.AttemptElapsedMs < 760, $"Got elapsed {window.AttemptElapsedMs}");
            var lines = ReadLogLines(logPath);
            AssertEqual(0, DetailLines(lines).Count);
            AssertTrue(!lines.Any(l => l.Contains("PANEL_WEAK_CHANGE_CONFIRMED")), "Zero distance must not weak-promote");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task M3F1CanContinueLayoutMismatchAsync()
    {
        var cards = M3Cards.Shared;
        var pair12 = cards.ChangedPair(12, 5, M3Cards.DefaultChangedRois);
        var ten = cards.ChangedPair(10, 5, M3Cards.DefaultChangedRois);
        var window = CreateTargetWindow(cards);
        window.CurrentCard = pair12.Target;
        window.PanelCardSelector = w => w.AttemptElapsedMs < 45 ? cards.TransientFlash
            : w.AttemptElapsedMs < 130 ? pair12.Target : ten.Target;

        var dir = Directory.CreateTempSubdirectory("m3-f1c-").FullName;
        try
        {
            string logPath = Path.Combine(dir, "inner.log");
            TimeoutException thrown;
            using (var log = new ScanController.ScanLog(logPath))
            {
                try
                {
                    using var unexpected = await M3InnerAsync(cards, window, NewM3Runtime(cards.Profile), log, pair12.Baseline, null, false, window.TargetCell, window.TargetCell);
                    throw new InvalidOperationException("Layout-mismatched review unexpectedly accepted.");
                }
                catch (Exception ex) when (ex is TimeoutException or TargetInvocationException)
                {
                    thrown = UnwrapTimeout(ex);
                }
            }
            AssertEqual("StalePanelException", thrown.GetType().Name);
            AssertTrue(!ReadGraceElapsed(thrown), $"Expected GraceElapsed=false before grace expiry, elapsed={window.AttemptElapsedMs}");
            AssertTrue(window.AttemptElapsedMs < 700);
            AssertTrue(!ReadLogLines(logPath).Any(l => l.Contains("accepted=True") && l.Contains("PANEL_DETAIL_CHECK")));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task M3F2GridAnchorAcceptsAsync()
    {
        var cards = M3Cards.Shared;
        var pair = cards.ChangedPair(12, 5, M3Cards.DefaultChangedRois);
        var window = CreateTargetWindow(cards);
        window.CurrentCard = pair.Target;
        window.PanelCardSelector = w => w.AttemptElapsedMs < 45 ? cards.TransientFlash : pair.Target;
        window.SuppressBorderCrop = _ => true;

        var runtime = NewM3Runtime(cards.Profile);
        var dir = Directory.CreateTempSubdirectory("m3-f2-").FullName;
        try
        {
            string logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await M3OuterAsync(cards, window, runtime, log, pair.Baseline);
            }
            string[] lines;
            using (capture)
            {
                AssertEqual(TargetVerificationKind.ChangedText, capture.TargetVerificationKind);
                AssertEqual("aligned_text_confirmed_full_roi", capture.AcceptReason);
                AssertTrue(runtime.GridChecks >= 3, $"Expected double-frame grid checks plus final check, got {runtime.GridChecks}");
                lines = ReadLogLines(logPath);
            }
            AssertEqual(0, DetailLines(lines, false).Count);
            var accepted = DetailLines(lines, true);
            AssertEqual(1, accepted.Count);
            AssertTrue(accepted[0].Contains("onTarget=True", StringComparison.Ordinal), accepted[0]);
            AssertTrue(accepted[0].EndsWith("selectionSource=grid_anchor", StringComparison.Ordinal), accepted[0]);
            AssertTrue(!lines.Any(l => l.Contains("PANEL_STALE_RETRY") || l.Contains("PANEL_RETURN_CONFIRMED")), "Expected 0 revisit");

            var benchDir = Path.Combine(dir, "bench");
            Directory.CreateDirectory(benchDir);
            TestCoverageReport(benchDir, "valid");
            var benchLog = Path.Combine(benchDir, "scan.log");
            var detailMessage = accepted[0][(accepted[0].IndexOf("PANEL_DETAIL_CHECK:", StringComparison.Ordinal))..];
            var timing = M3CellTimingLine(capture, 1, 2, 9, 12);
            File.WriteAllText(benchLog,
                File.ReadAllText(benchLog).Replace("1.0.54-rc2.1", "2.0.1-m3")
                + $"[2026-12-21T00:00:04Z] EVENT #90 {detailMessage}\n[2026-12-21T00:00:04Z] EVENT #91 {timing}\n");
            int benchCode = RunBenchmarkQuiet(benchDir, out var benchOutput);
            AssertTrue(benchCode == 0, $"Expected ScanBenchmark.Run exit 0, got {benchCode}: {benchOutput}");
            File.WriteAllText(benchLog, File.ReadAllText(benchLog).Replace("onTarget=True", "onTarget=False"));
            AssertEqual(1, RunBenchmarkQuiet(benchDir));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static string M3CellTimingLine(PanelCapture capture, int logicalRow, int col, int maxColumns, int totalRois)
    {
        int visible = capture.VisibleRoiCount;
        return $"CELL_TIMING: index=2, pass=1, logicalRow={logicalRow}, visualRow=1, col={col}/{maxColumns}, afterScroll=False, postScrollFirstCell=False, panelWaitMs={capture.WaitMilliseconds:F1}, enqueueWaitMs=0.0, fallback=False, visibleRois={visible}/{totalRois}, totalMs=180, panelFrames={Math.Max(1, capture.FrameCount)}, changeMs={capture.ChangeMilliseconds:F1}, selectionChangeMs=40.0, fullRoiMs=50.0, stableMs=60.0, panelTextStableMs=60.0, panelStableSource=panel, panelStabilityReason=configured_panel, targetSelectionStableFrames=2, targetVerificationKind=ChangedText, rarityProbeMs=5.0, selectionProbeMs=0.1, captureMs=150.0, signatureMs=2.0, visibleRoiMs=3.0, frameLoopMs=160.0, frameToBitmapMs=0.5, bitmapCreatedCount=1, quickAccept=False, quickRejectReason=disabled, adaptiveThrottleMs=0, ocrBacklogBeforeEnqueue=0, adaptivePanelMinMs=120, adaptivePanelSamples=2, adaptivePanelReason=warmup, panelAcceptMode=Safe, postScrollAcceptMode=Safe, panelMinFloorMs=120, roiCompleteFrames=12, selectedStableFrames=2, acceptGateReason=ready, panelFloorMode=Static, sameRowPanelFloorMs=120, postScrollPanelFloorMs=120, panelFloorReason=warmup, floorWaitLimitedMs=0.0, panelAcceptElapsedVsFloorMs=40.0, scrollTickDelayMs=60, accept={capture.AcceptReason}, moveMs=0.2, clickMs=1.0, clickToReadyMs=200, initialWaitMs=30.0, frameWaitMs=5.0, sharedReads=4";
    }

    private static async Task M3F2GridAnchorTenRoiAsync()
    {
        var cards = M3Cards.Shared;
        var pair = cards.ChangedPair(10, 5, M3Cards.DefaultChangedRois);
        var window = CreateTargetWindow(cards);
        window.CurrentCard = pair.Target;
        window.PanelCardSelector = w => w.AttemptElapsedMs < 45 ? cards.TransientFlash : pair.Target;
        window.SuppressBorderCrop = _ => true;

        var runtime = NewM3Runtime(cards.Profile);
        var dir = Directory.CreateTempSubdirectory("m3-f2-10-").FullName;
        try
        {
            string logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await M3OuterAsync(cards, window, runtime, log, pair.Baseline);
            }
            using (capture)
            {
                AssertEqual(10, capture.VisibleRoiCount);
                AssertEqual(TargetVerificationKind.ChangedText, capture.TargetVerificationKind);
                AssertTrue(capture.AcceptReason == "aligned_text_confirmed_full_roi");
            }
            var lines = ReadLogLines(logPath);
            var accepted = DetailLines(lines, true);
            AssertEqual(1, accepted.Count);
            AssertTrue(accepted[0].Contains("fields=10", StringComparison.Ordinal) && accepted[0].EndsWith("selectionSource=grid_anchor", StringComparison.Ordinal), accepted[0]);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task M3F2BorderPreferredAsync()
    {
        var cards = M3Cards.Shared;
        var pair = cards.ChangedPair(12, 5, M3Cards.DefaultChangedRois);
        var window = CreateTargetWindow(cards);
        window.CurrentCard = pair.Target;
        window.PanelCardSelector = w => w.AttemptElapsedMs < 45 ? cards.TransientFlash : pair.Target;

        var runtime = NewM3Runtime(cards.Profile);
        var dir = Directory.CreateTempSubdirectory("m3-f2b-").FullName;
        try
        {
            string logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await M3OuterAsync(cards, window, runtime, log, pair.Baseline);
            }
            using (capture)
            {
                AssertEqual(TargetVerificationKind.ChangedText, capture.TargetVerificationKind);
                AssertEqual(1, runtime.GridChecks);
            }
            var accepted = DetailLines(ReadLogLines(logPath), true);
            AssertEqual(1, accepted.Count);
            AssertTrue(accepted[0].EndsWith("selectionSource=border", StringComparison.Ordinal), accepted[0]);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task M3F2WrongTileRejectedAsync()
    {
        var cards = M3Cards.Shared;
        var pair = cards.ChangedPair(12, 5, M3Cards.DefaultChangedRois);
        var window = CreateTargetWindow(cards);
        window.CurrentCard = pair.Target;
        window.PanelCardSelector = w => w.AttemptElapsedMs < 45 ? cards.TransientFlash : pair.Target;
        window.SuppressBorderCrop = w => w.AttemptElapsedMs >= 120;
        window.GridBorderSelector = _ => new SelectionGridCell(1, 3);

        var runtime = NewM3Runtime(cards.Profile);
        var dir = Directory.CreateTempSubdirectory("m3-f2w-").FullName;
        try
        {
            string logPath = Path.Combine(dir, "inner.log");
            TimeoutException thrown;
            using (var log = new ScanController.ScanLog(logPath))
            {
                try
                {
                    using var unexpected = await M3InnerAsync(cards, window, runtime, log, pair.Baseline, 1200, false, window.TargetCell, window.TargetCell);
                    throw new InvalidOperationException("Wrong-tile grid selection unexpectedly accepted.");
                }
                catch (Exception ex) when (ex is TimeoutException or TargetInvocationException)
                {
                    thrown = UnwrapTimeout(ex);
                }
            }
            AssertEqual("StalePanelException", thrown.GetType().Name);
            AssertTrue(ReadGraceElapsed(thrown));
            var lines = ReadLogLines(logPath);
            AssertEqual(0, DetailLines(lines, true).Count);
            var failedChecks = DetailLines(lines, false);
            AssertTrue(failedChecks.Count >= 3, $"Expected repeated rejected DetailCandidate.Verify checks, got {failedChecks.Count}, elapsed={window.AttemptElapsedMs}, msg={thrown.Message}, tail={string.Join(" | ", lines.TakeLast(8))}");
            AssertTrue(failedChecks.All(l => l.Contains("onTarget=False", StringComparison.Ordinal) && l.Contains("selectionSource=none", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task M3F1RetryDistanceAbove8NeverAcceptedAsync()
    {
        var cards = M3Cards.Shared;
        var pair5 = cards.ChangedPair(12, 5, M3Cards.DefaultChangedRois);
        var pair9 = cards.ChangedPair(12, 9, M3Cards.DefaultChangedRois);
        var window = CreateTargetWindow(cards);
        window.CurrentCard = pair5.Target;
        // Flash latches sawPanelChange, first candidate captures distance=5, second frame fails Verify
        // (border suppressed & wrong grid anchor), then panel drifts to distance=9 (>8).
        window.PanelCardSelector = w => w.AttemptElapsedMs < 45 ? cards.TransientFlash
            : w.AttemptElapsedMs < 135 ? pair5.Target : pair9.Target;
        window.SuppressBorderCrop = w => w.AttemptElapsedMs >= 129.5 && w.AttemptElapsedMs < 130.5;
        window.GridBorderSelector = w => w.AttemptElapsedMs >= 129.5 && w.AttemptElapsedMs < 130.5
            ? new SelectionGridCell(1, 3) : w.TargetCell;

        var dir = Directory.CreateTempSubdirectory("m3-f1-d9-").FullName;
        try
        {
            string logPath = Path.Combine(dir, "inner.log");
            TimeoutException thrown;
            using (var log = new ScanController.ScanLog(logPath))
            {
                try
                {
                    using var unexpected = await M3InnerAsync(cards, window, NewM3Runtime(cards.Profile), log,
                        pair5.Baseline, null, false, window.TargetCell, window.TargetCell);
                    throw new InvalidOperationException("Distance>8 retry unexpectedly accepted via DetailCandidate.");
                }
                catch (Exception ex) when (ex is TimeoutException or TargetInvocationException)
                {
                    thrown = UnwrapTimeout(ex);
                }
            }
            AssertEqual("StalePanelException", thrown.GetType().Name);
            AssertTrue(ReadGraceElapsed(thrown), "Persistent Distance>8 retry must wait full DetailGraceMs");
            var lines = ReadLogLines(logPath);
            AssertEqual(0, DetailLines(lines, true).Count);
            AssertTrue(DetailLines(lines, false).Any(l => l.Contains("firstDistance=9,", StringComparison.Ordinal)),
                "Expected rejected PANEL_DETAIL_CHECK with firstDistance=9 proving guard exercised");

            // Confirm emitted rejected PANEL_DETAIL_CHECK lines do not break ScanBenchmark.Run.
            await WithRc21Dir(benchDir =>
            {
                TestCoverageReport(benchDir, "valid");
                var benchPath = Path.Combine(benchDir, "scan.log");
                var text = File.ReadAllText(benchPath).Replace("1.0.54-rc2.1", "2.0.1-m3");
                var rejectedDetail = DetailLines(lines, false).First(l => l.Contains("firstDistance=9,", StringComparison.Ordinal));
                var detailSuffix = rejectedDetail[(rejectedDetail.IndexOf("PANEL_DETAIL_CHECK:", StringComparison.Ordinal))..];
                File.WriteAllText(benchPath, text + $"[2026-12-21T00:00:04Z] EVENT #90 {detailSuffix}\n");
                AssertEqual(0, RunBenchmarkQuiet(benchDir));
            });
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task M3F3TenRoiWeakPromotesAsync()
    {
        var cards = M3Cards.Shared;
        var pair = cards.ChangedPair(10, 5, [3, 5]);
        var window = CreateTargetWindow(cards);
        window.CurrentCard = pair.Target;

        var runtime = NewM3Runtime(cards.Profile);
        var dir = Directory.CreateTempSubdirectory("m3-f3-10roi-").FullName;
        try
        {
            string logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await M3OuterAsync(cards, window, runtime, log, pair.Baseline);
            }
            using (capture)
            {
                AssertEqual(10, capture.VisibleRoiCount);
                AssertEqual(ScanPace.Normal, runtime.Pacing.Pace);
                AssertTrue(!capture.SlowReported, "Expected SlowReported=false");
                AssertEqual(TargetVerificationKind.ChangedText, capture.TargetVerificationKind);
                AssertTrue(capture.ChangeMilliseconds is > 0 and < 110, $"Expected virtual ChangeMilliseconds < 110, got {capture.ChangeMilliseconds}");
            }
            var lines = ReadLogLines(logPath);
            var promoted = lines.Where(l => l.Contains(" PANEL_WEAK_CHANGE_CONFIRMED: ", StringComparison.Ordinal)).ToArray();
            AssertEqual(1, promoted.Length);
            AssertTrue(promoted[0].Contains("fields=10,", StringComparison.Ordinal), promoted[0]);
            AssertTrue(DetailLines(lines, true).Count == 1, "Expected 1 accepted PANEL_DETAIL_CHECK for 10-ROI distance=5");
            AssertTrue(!lines.Any(l => l.Contains("PANEL_STALE_RETRY") || l.Contains("PANEL_RETURN_CONFIRMED")));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task M3F3VerticalShiftAsync(int dy)
    {
        var cards = M3Cards.Shared;
        var shifted = cards.ShiftedVertical(dy);
        int probeDist = M3ProbeDistance(cards.Baseline12.BaseProbes, shifted.BaseProbes);
        AssertTrue(probeDist is >= 1 and <= 15, $"Expected weak 8x4 distance (1..15) for vertical shift dy={dy}, got {probeDist}");
        var baselineProbes = cards.Baseline12.BaseProbesFor(12, 1);
        var dir = Directory.CreateTempSubdirectory("m3-vshift-").FullName;
        try
        {
            string innerLog = Path.Combine(dir, "inner.log");
            var window = CreateTargetWindow(cards);
            window.CurrentCard = shifted;
            window.PanelCardSelector = _ => shifted;
            using (var log = new ScanController.ScanLog(innerLog))
            {
                try
                {
                    using var unexpected = await M3InnerAsync(cards, window, NewM3Runtime(cards.Profile), log, baselineProbes, null, false, window.TargetCell, window.TargetCell);
                    throw new InvalidOperationException($"Pure vertical shift dy={dy}px unexpectedly accepted.");
                }
                catch (Exception ex) when (ex is TimeoutException or TargetInvocationException)
                {
                    AssertEqual("StalePanelException", UnwrapTimeout(ex).GetType().Name);
                }
            }
            var lines = ReadLogLines(innerLog);
            AssertTrue(!lines.Any(l => l.Contains("PANEL_WEAK_CHANGE_CONFIRMED")), $"Vertical shift dy={dy} must not weak-promote");
            AssertEqual(0, DetailLines(lines, true).Count);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task M3F3WeakPromotesAsync(int distance)
    {
        AssertTrue(distance is >= 1 and <= 14);
        var cards = M3Cards.Shared;
        var pair = cards.ChangedPair(12, distance, M3Cards.DefaultChangedRois);
        var window = CreateTargetWindow(cards);
        window.CurrentCard = pair.Target;

        var runtime = NewM3Runtime(cards.Profile);
        var dir = Directory.CreateTempSubdirectory("m3-f3-").FullName;
        try
        {
            string logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await M3OuterAsync(cards, window, runtime, log, pair.Baseline);
            }
            using (capture)
            {
                AssertEqual(ScanPace.Normal, runtime.Pacing.Pace);
                AssertTrue(!capture.SlowReported, "Expected SlowReported=false");
                AssertEqual(TargetVerificationKind.ChangedText, capture.TargetVerificationKind);
                AssertTrue(capture.ChangeMilliseconds is > 0 and < 110, $"Expected ChangeMilliseconds < 110, got {capture.ChangeMilliseconds}");
            }
            var lines = ReadLogLines(logPath);
            var promoted = lines.Where(l => l.Contains(" PANEL_WEAK_CHANGE_CONFIRMED: ", StringComparison.Ordinal)).ToArray();
            AssertEqual(1, promoted.Length);
            AssertTrue(promoted[0].Contains($"distance={distance},", StringComparison.Ordinal), promoted[0]);
            AssertTrue(promoted[0].Contains("changedFields=", StringComparison.Ordinal) && promoted[0].Contains("fields=12", StringComparison.Ordinal), promoted[0]);
            var m = Regex.Match(promoted[0], @"changedFields=(\d+), fields=12, firstFrame=(\d+), secondFrame=(\d+), elapsedMs=([\d.]+)$", RegexOptions.CultureInvariant);
            AssertTrue(m.Success, promoted[0]);
            AssertTrue(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) >= 1);
            AssertTrue(long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) > long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
            AssertTrue(double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) < 110, promoted[0]);
            if (distance <= 8)
            {
                AssertTrue(DetailLines(lines, true).Count >= 1, "Expected PANEL_DETAIL_CHECK accept when finalDistance <= 8");
            }
            AssertTrue(!lines.Any(l => l.Contains("PANEL_STALE_RETRY") || l.Contains("PANEL_RETURN_CONFIRMED") || l.Contains("PANEL_CAPTURE_RETRY")), "Expected 0 revisit");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task M3F3WrongTileGateAsync()
    {
        var cards = M3Cards.Shared;
        var pair = cards.ChangedPair(12, 12, M3Cards.DefaultChangedRois);
        var window = CreateTargetWindow(cards);
        window.CurrentCard = pair.Target;
        window.GridBorderSelector = _ => new SelectionGridCell(1, 3);

        var dir = Directory.CreateTempSubdirectory("m3-f3w-").FullName;
        try
        {
            string logPath = Path.Combine(dir, "inner.log");
            TimeoutException thrown;
            using (var log = new ScanController.ScanLog(logPath))
            {
                try
                {
                    using var unexpected = await M3InnerAsync(cards, window, NewM3Runtime(cards.Profile), log, pair.Baseline, null, false, window.TargetCell, window.TargetCell);
                    throw new InvalidOperationException("Wrong-tile weak change unexpectedly promoted and accepted.");
                }
                catch (Exception ex) when (ex is TimeoutException or TargetInvocationException)
                {
                    thrown = UnwrapTimeout(ex);
                }
            }
            AssertEqual("StalePanelException", thrown.GetType().Name);
            AssertTrue(!ReadGraceElapsed(thrown));
            AssertTrue(!ReadLogLines(logPath).Any(l => l.Contains("PANEL_WEAK_CHANGE_CONFIRMED")));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task M3F3Identical649Async()
    {
        var cards = M3Cards.Shared;
        var baseline = cards.Baseline12;
        var window = CreateTargetWindow(cards);
        window.CurrentCard = baseline;
        window.PanelCardSelector = w => baseline;
        var runtime = NewM3Runtime(cards.Profile);

        var dir = Directory.CreateTempSubdirectory("m3-649-").FullName;
        try
        {
            string innerLog = Path.Combine(dir, "inner.log");
            TimeoutException thrown;
            using (var log = new ScanController.ScanLog(innerLog))
            {
                try
                {
                    using var unexpected = await M3InnerAsync(cards, window, runtime, log, baseline.BaseProbesFor(12, 1), null, false, window.TargetCell, window.TargetCell);
                    throw new InvalidOperationException("Identical #649 unexpectedly accepted without round-trip.");
                }
                catch (Exception ex) when (ex is TimeoutException or TargetInvocationException)
                {
                    thrown = UnwrapTimeout(ex);
                }
            }
            AssertTrue(window.AttemptElapsedMs >= 700, $"Expected full DetailGraceMs wait, got {window.AttemptElapsedMs}");
            var innerLines = ReadLogLines(innerLog);
            AssertEqual(0, DetailLines(innerLines).Count);
            AssertTrue(!innerLines.Any(l => l.Contains("PANEL_WEAK_CHANGE_CONFIRMED")));

            string outerLog = Path.Combine(dir, "outer.log");
            var window2 = CreateTargetWindow(cards);
            window2.PanelCardSelector = _ => baseline;
            PanelCapture roundTrip;
            using (var log = new ScanController.ScanLog(outerLog))
            {
                roundTrip = await M3OuterAsync(cards, window2, NewM3Runtime(cards.Profile), log, baseline.BaseProbesFor(12, 1));
            }
            using (roundTrip)
            {
                AssertEqual(TargetVerificationKind.IdenticalNeighborRoundTrip, roundTrip.TargetVerificationKind);
            }
            var outerLines = ReadLogLines(outerLog);
            AssertEqual(1, outerLines.Count(l => l.Contains(" PANEL_RETURN_CONFIRMED: ", StringComparison.Ordinal)));
            AssertTrue(!outerLines.Any(l => l.Contains("PANEL_WEAK_CHANGE_CONFIRMED")));
            var confirmLine = outerLines.First(l => l.Contains(" PANEL_RETURN_CONFIRMED: ", StringComparison.Ordinal));
            var em = Regex.Match(confirmLine, @"elapsedMs=(\d+)", RegexOptions.CultureInvariant);
            AssertTrue(em.Success && long.Parse(em.Groups[1].Value, CultureInfo.InvariantCulture) >= 1800, confirmLine);
            AssertTrue(window2.Delays.Any(d => d >= 1200), $"Expected ExtendedDetailGraceMs 1800ms grace remainder delay, delays=[{string.Join(",", window2.Delays.Where(d => d >= 500))}]");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task M3F3FrozenStaleAsync()
    {
        var cards = M3Cards.Shared;
        var stale = cards.FrozenStale12;
        var window = CreateTargetWindow(cards);
        window.CurrentCard = stale;
        window.PanelCardSelector = _ => stale;

        var dir = Directory.CreateTempSubdirectory("m3-stale-").FullName;
        try
        {
            string innerLog = Path.Combine(dir, "inner.log");
            TimeoutException thrown;
            using (var log = new ScanController.ScanLog(innerLog))
            {
                try
                {
                    using var unexpected = await M3InnerAsync(cards, window, NewM3Runtime(cards.Profile), log, cards.Baseline12.BaseProbesFor(12, 1), null, false, window.TargetCell, window.TargetCell);
                    throw new InvalidOperationException("Frozen stale panel unexpectedly accepted.");
                }
                catch (Exception ex) when (ex is TimeoutException or TargetInvocationException)
                {
                    thrown = UnwrapTimeout(ex);
                }
            }
            AssertEqual("StalePanelException", thrown.GetType().Name);
            AssertTrue(!ReadGraceElapsed(thrown));
            var innerLines = ReadLogLines(innerLog);
            AssertTrue(!innerLines.Any(l => l.Contains("PANEL_WEAK_CHANGE_CONFIRMED")));
            AssertEqual(0, DetailLines(innerLines).Count);

            string outerLog = Path.Combine(dir, "outer.log");
            var window2 = CreateTargetWindow(cards);
            var witnessCard = cards.ChangedPair(12, 20, M3Cards.DefaultChangedRois).Target;
            window2.PanelCardSelector = w => w.SelectedCell == window2.TargetCell ? stale : witnessCard;
            PanelCapture recovered;
            using (var log = new ScanController.ScanLog(outerLog))
            {
                recovered = await M3OuterAsync(cards, window2, NewM3Runtime(cards.Profile), log, cards.Baseline12.BaseProbesFor(12, 1));
            }
            using (recovered)
            {
                AssertEqual(TargetVerificationKind.IdenticalNeighborRoundTrip, recovered.TargetVerificationKind);
            }
            var outerLines = ReadLogLines(outerLog);
            AssertTrue(!outerLines.Any(l => l.Contains("PANEL_WEAK_CHANGE_CONFIRMED")));
            AssertEqual(0, DetailLines(outerLines, true).Count);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task M3F3PureShiftAsync(int shift)
    {
        var cards = M3Cards.Shared;
        var shifted = cards.Shifted(shift);
        var baselineProbes = cards.Baseline12.BaseProbesFor(12, 1);

        var dir = Directory.CreateTempSubdirectory("m3-shift-").FullName;
        try
        {
            string innerLog = Path.Combine(dir, "inner.log");
            var window = CreateTargetWindow(cards);
            window.CurrentCard = shifted;
            window.PanelCardSelector = _ => shifted;
            using (var log = new ScanController.ScanLog(innerLog))
            {
                try
                {
                    using var unexpected = await M3InnerAsync(cards, window, NewM3Runtime(cards.Profile), log, baselineProbes, null, false, window.TargetCell, window.TargetCell);
                    throw new InvalidOperationException($"Pure shift {shift}px unexpectedly accepted.");
                }
                catch (Exception ex) when (ex is TimeoutException or TargetInvocationException)
                {
                    AssertEqual("StalePanelException", UnwrapTimeout(ex).GetType().Name);
                }
            }
            var innerLines = ReadLogLines(innerLog);
            AssertTrue(!innerLines.Any(l => l.Contains("PANEL_WEAK_CHANGE_CONFIRMED")), $"Pure shift {shift} must not weak-promote");
            AssertEqual(0, DetailLines(innerLines, true).Count);

            string outerLog = Path.Combine(dir, "outer.log");
            var window2 = CreateTargetWindow(cards);
            var witnessCard = cards.ChangedPair(12, 20, M3Cards.DefaultChangedRois).Target;
            window2.PanelCardSelector = w => w.SelectedCell == window2.TargetCell ? shifted : witnessCard;
            PanelCapture recovered;
            using (var log = new ScanController.ScanLog(outerLog))
            {
                recovered = await M3OuterAsync(cards, window2, NewM3Runtime(cards.Profile), log, baselineProbes);
            }
            using (recovered)
            {
                AssertEqual(TargetVerificationKind.IdenticalNeighborRoundTrip, recovered.TargetVerificationKind);
            }
            var outerLines = ReadLogLines(outerLog);
            AssertTrue(!outerLines.Any(l => l.Contains("PANEL_WEAK_CHANGE_CONFIRMED")));
            AssertEqual(0, DetailLines(outerLines, true).Count);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task M3F3DelayedLoad1300Async()
    {
        var cards = M3Cards.Shared;
        var pair = cards.ChangedPair(12, 20, M3Cards.DefaultChangedRois);
        var baseline = cards.Baseline12;
        var targetCard = pair.Target;
        var window = CreateTargetWindow(cards);
        window.CurrentCard = baseline;
        long loadStart = window.ActiveMilliseconds;
        var witnessCard = cards.ChangedPair(12, 40, M3Cards.DefaultChangedRois).Target;
        window.PanelCardSelector = w =>
        {
            if (w.SelectedCell != w.TargetCell) return witnessCard;
            return w.ActiveMilliseconds - loadStart < 1300 ? baseline : targetCard;
        };

        var dir = Directory.CreateTempSubdirectory("m3-delay-").FullName;
        try
        {
            string logPath = Path.Combine(dir, "scan.log");
            PanelCapture recovered;
            using (var log = new ScanController.ScanLog(logPath))
            {
                recovered = await M3OuterAsync(cards, window, NewM3Runtime(cards.Profile), log, baseline.BaseProbesFor(12, 1));
            }
            using (recovered)
            {
                AssertEqual(TargetVerificationKind.IdenticalNeighborRoundTrip, recovered.TargetVerificationKind);
                AssertTrue(M3ProbeDistance(recovered.ProbeSignatures, targetCard.BaseProbes) == 0, "Recovered panel must be target card B");
                AssertTrue(M3ProbeDistance(recovered.ProbeSignatures, baseline.BaseProbes) > 0);
            }
            var lines = ReadLogLines(logPath);
            AssertTrue(!lines.Any(l => l.Contains("PANEL_WEAK_CHANGE_CONFIRMED")), "Delayed load must never weak-promote early");
            AssertEqual(0, DetailLines(lines, true).Count);
            AssertTrue(lines.Any(l => l.Contains(" PANEL_RETURN_CONFIRMED: ", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static Task M3R1ClickGateAsync()
    {
        AssertEqual(16, ScrollbarTrackResetPolicy.MaxTrackClicks);
        AssertEqual(45, ScrollbarTrackResetPolicy.MinTrackClickGapPx);
        AssertEqual(65, ScrollbarTrackResetPolicy.TrackClickDurationMs);
        AssertEqual(200, ScrollbarTrackResetPolicy.TrackClickSettleMs);
        AssertEqual(2, ScrollbarTrackResetPolicy.MaxStalledTrackClicks);
        AssertEqual(12, ScrollbarTrackResetPolicy.MaxNearTopWheelTicks);
        AssertEqual(115, ScrollbarTrackResetPolicy.NearTopWheelDelayMs);
        AssertEqual(2, ScrollbarTrackResetPolicy.NearTopCheckStride);

        const int top = 242, bottom = 862;
        AssertTrue(ScrollbarTrackResetPolicy.CanClickTrackAboveThumb(true, top + 45, top + 65, top, bottom));
        AssertTrue(!ScrollbarTrackResetPolicy.CanClickTrackAboveThumb(false, top + 45, top + 65, top, bottom));
        AssertTrue(!ScrollbarTrackResetPolicy.CanClickTrackAboveThumb(true, top + 44, top + 64, top, bottom));
        AssertTrue(ScrollbarTrackResetPolicy.CanClickTrackAboveThumb(true, top + 100, top + 104, top, bottom));
        AssertTrue(!ScrollbarTrackResetPolicy.CanClickTrackAboveThumb(true, top + 100, top + 103, top, bottom));
        AssertTrue(ScrollbarTrackResetPolicy.CanClickTrackAboveThumb(true, bottom - 10, bottom + 2, top, bottom));
        AssertTrue(!ScrollbarTrackResetPolicy.CanClickTrackAboveThumb(true, bottom - 10, bottom + 3, top, bottom));
        return Task.CompletedTask;
    }

    private static Task M3R1DeepAndNearTopAsync()
    {
        const int top = 242;
        int y = 700, stalled = 0, clicks = 0;
        while (clicks < ScrollbarTrackResetPolicy.MaxTrackClicks)
        {
            if (!ScrollbarTrackResetPolicy.CanClickTrackAboveThumb(true, y, y + 20, top, 862)) break;
            int next = y - 120;
            var progress = ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(y, true, next, true, top, ref stalled);
            y = next;
            clicks++;
            if (progress == ScrollbarTrackClickProgress.ReachedNearTop) break;
            AssertEqual(ScrollbarTrackClickProgress.Advanced, progress);
        }
        AssertTrue(clicks < ScrollbarTrackResetPolicy.MaxTrackClicks, "Deep click sequence should reach near-top before cap");
        AssertEqual(0, stalled);
        AssertTrue(y <= top + 1 || ScrollbarTrackResetPolicy.NeedsNearTopWheel(true, y, top));

        AssertTrue(!ScrollbarTrackResetPolicy.NeedsNearTopWheel(false, top + 20, top));
        AssertTrue(!ScrollbarTrackResetPolicy.NeedsNearTopWheel(true, top, top));
        AssertTrue(!ScrollbarTrackResetPolicy.NeedsNearTopWheel(true, top + 1, top));
        AssertTrue(ScrollbarTrackResetPolicy.NeedsNearTopWheel(true, top + 2, top));
        AssertTrue(ScrollbarTrackResetPolicy.NeedsNearTopWheel(true, top + 44, top));
        AssertTrue(!ScrollbarTrackResetPolicy.NeedsNearTopWheel(true, top + 45, top));

        y = top + 30;
        int wheelTicks = 0, lastStart = y;
        while (wheelTicks < ScrollbarTrackResetPolicy.MaxNearTopWheelTicks
            && ScrollbarTrackResetPolicy.NeedsNearTopWheel(true, y, top))
        {
            wheelTicks++;
            y = Math.Max(top, y - 8);
            if (wheelTicks % ScrollbarTrackResetPolicy.NearTopCheckStride == 0)
            {
                AssertTrue(y <= lastStart);
                lastStart = y;
            }
        }
        AssertTrue(wheelTicks <= ScrollbarTrackResetPolicy.MaxNearTopWheelTicks);
        AssertTrue(!ScrollbarTrackResetPolicy.NeedsNearTopWheel(true, y, top));
        return Task.CompletedTask;
    }

    private static Task M3R1StallAsync()
    {
        const int top = 242;
        int stalled = 0;
        var first = ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(600, true, 600, true, top, ref stalled);
        AssertEqual(ScrollbarTrackClickProgress.Advanced, first);
        AssertEqual(1, stalled);
        var second = ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(600, true, 600, true, top, ref stalled);
        AssertEqual(ScrollbarTrackClickProgress.Stalled, second);
        AssertEqual(2, stalled);

        stalled = 0;
        AssertEqual(ScrollbarTrackClickProgress.Advanced,
            ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(600, true, 600, true, top, ref stalled));
        AssertEqual(ScrollbarTrackClickProgress.Advanced,
            ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(600, true, 540, true, top, ref stalled));
        AssertEqual(0, stalled);
        AssertEqual(ScrollbarTrackClickProgress.Advanced,
            ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(540, true, 540, true, top, ref stalled));
        AssertEqual(ScrollbarTrackClickProgress.Stalled,
            ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(540, true, 540, true, top, ref stalled));

        int preset = ScrollbarTrackResetPolicy.MaxStalledTrackClicks;
        AssertEqual(ScrollbarTrackClickProgress.Abort,
            ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(540, true, 500, true, top, ref preset));
        return Task.CompletedTask;
    }

    private static Task M3R1AbortPrecedenceAsync()
    {
        const int top = 242;
        int stalled = 0;
        AssertEqual(ScrollbarTrackClickProgress.Abort,
            ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(500, true, 501, true, top, ref stalled));
        AssertEqual(0, stalled);
        AssertEqual(ScrollbarTrackClickProgress.Abort,
            ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(500, true, 900, true, top, ref stalled));

        AssertEqual(ScrollbarTrackClickProgress.Abort,
            ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(500, true, 450, false, top, ref stalled));
        AssertEqual(ScrollbarTrackClickProgress.Abort,
            ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(500, true, top + 10, false, top, ref stalled));

        AssertEqual(ScrollbarTrackClickProgress.Abort,
            ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(500, false, 0, true, top, ref stalled));
        AssertEqual(ScrollbarTrackClickProgress.Abort,
            ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(500, false, top + 10, false, top, ref stalled));

        AssertEqual(ScrollbarTrackClickProgress.ReachedNearTop,
            ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(290, true, 280, true, top, ref stalled));
        AssertEqual(ScrollbarTrackClickProgress.ReachedNearTop,
            ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(280, true, top + 1, true, top, ref stalled));
        return Task.CompletedTask;
    }

    private sealed class M3Card
    {
        public required int VisibleCount { get; init; }
        public required byte[] Bgra { get; init; }
        public required ImageSignature[] BaseProbes { get; init; }
        public required byte[][] Texts { get; init; }

        public BgraCapturedFrame WrapFrame(long sequence) =>
            M3Cards.RentFrameCopy(Bgra, sequence);

        public ImageSignature[] BaseProbesFor(int visibleCount, int generation) =>
            M3Cards.BuildBaselineArray(this, visibleCount, generation);
    }

    private sealed record M3Pair(ImageSignature[] Baseline, byte[][] BaselineTexts, M3Card Target);

    private sealed class M3Cards
    {
        public static readonly int[] DefaultChangedRois = [4, 6];
        public static readonly M3Cards Shared = new();
        public const int PanelWidth = 450, PanelHeight = 517;

        public ScanProfile Profile { get; } = ScanProfileFile.Load().ResolveRequired(ScanOptions.FastProfileName);
        public Rectangle PanelRect { get; }
        public Rectangle ChangeRect { get; }
        public Rectangle GridRect { get; }
        public CvRect[] Rois { get; }
        public Rectangle[] ProbeRects { get; }
        public Point StatOffset { get; }
        public Point ClickPoint { get; }
        public Rectangle SelectionProbeRect { get; }
        public M3Card Baseline12 { get; }
        public M3Card TransientFlash { get; }
        public M3Card FrozenStale12 { get; }

        private readonly Dictionary<(int Count, int Distance, string Key), M3Pair> _pairs = new();
        private readonly Dictionary<int, M3Card> _shifted = new();
        private readonly M3Card _baseline10;

        private M3Cards()
        {
            PanelRect = MapRect(Profile.Rectangle("detailPanel"));
            ChangeRect = MapRect(Profile.Rectangle("panelChangeProbeRect"));
            GridRect = MapRect(Profile.Rectangle("listGridRect"));
            AssertEqual(12, Profile.OrderedRoiKeys().Count());
            Rois = Profile.OrderedRoiKeys()
                .Select(k =>
                {
                    var r = MapRect(Profile.Rectangle(k));
                    return new CvRect(r.X - PanelRect.X, r.Y - PanelRect.Y, r.Width, r.Height);
                })
                .ToArray();
            ProbeRects = new ScanController.PanelGeometry(PanelRect, ChangeRect, Rois, Profile.OrderedRoiKeys()).Probes;
            StatOffset = GameWindow.MapToScreenPoint(new Rectangle(0, 0, 1920, 1080), Profile.Point("statBackgroundOffset"), 96, false);
            AssertEqual(450, PanelRect.Width);
            AssertEqual(517, PanelRect.Height);
            AssertEqual(12, ProbeRects.Length);
            var t = new SelectionGridCell(1, 2);
            ClickPoint = CellCenter(t.Row, t.Column);
            SelectionProbeRect = ScanController.SelectionProbeRect(new M3RectWindow(), ClickPoint);

            Baseline12 = BuildCard(12, _ => 28, _ => 0);
            _baseline10 = BuildCard(10, _ => 28, _ => 0);
            TransientFlash = BuildCard(12, _ => 110, _ => 0);
            FrozenStale12 = BuildCard(12, _ => 40, _ => 0);
            AssertEqual(82, M3ProbeDistance(Baseline12.BaseProbes, TransientFlash.BaseProbes));
            AssertEqual(12, M3ProbeDistance(Baseline12.BaseProbes, FrozenStale12.BaseProbes));
        }

        public Point CellCenter(int row, int column)
        {
            var geometry = SelectionAnchorGeometry.FromProfile(Profile, new Rectangle(0, 0, 1920, 1080), new Rectangle(0, 0, 1920, 1080));
            return geometry.Center(row, column);
        }

        public M3Pair ChangedPair(int visibleCount, int distance, IReadOnlyCollection<int> changedRois)
        {
            var key = string.Join("-", changedRois.OrderBy(x => x));
            if (_pairs.TryGetValue((visibleCount, distance, key), out var cached)) return cached;
            var baseline = visibleCount == 12 ? Baseline12 : _baseline10;
            AssertEqual(visibleCount, baseline.VisibleCount);
            for (int shiftB = 1; shiftB <= 13; shiftB++)
            {
                var target = BuildCard(visibleCount, _ => 28 + distance, i => changedRois.Contains(i) ? shiftB : 0);
                using var frame = target.WrapFrame(99);
                bool allMatch = true;
                for (int i = 2; i < visibleCount; i++)
                {
                    bool expected = changedRois.Contains(i);
                    bool actual = PanelChangeEvidence.ConfirmedChange(baseline.Texts[i], target.Texts[i], target.Texts[i], frame, ProbeRects[i]);
                    if (actual != expected) { allMatch = false; break; }
                }
                if (!allMatch || M3ProbeDistance(baseline.BaseProbes, target.BaseProbes) != distance) continue;
                var pair = new M3Pair(BuildBaselineArray(baseline, visibleCount, 1), baseline.Texts, target);
                _pairs[(visibleCount, distance, key)] = pair;
                return pair;
            }
            throw new InvalidOperationException($"Could not construct confirmed weak-change card for distance={distance}, fields={key}.");
        }

        public M3Card Shifted(int dx)
        {
            if (_shifted.TryGetValue(dx, out var cached)) return cached;
            int stride = PanelWidth * 4;
            var src = Baseline12.Bgra;
            var dst = new byte[src.Length];
            for (int y = 0; y < PanelHeight; y++)
            {
                for (int x = 0; x < PanelWidth; x++)
                {
                    int sx = x - dx;
                    int di = y * stride + x * 4;
                    if (sx >= 0 && sx < PanelWidth)
                        Array.Copy(src, y * stride + sx * 4, dst, di, 4);
                    else
                    {
                        dst[di] = 28; dst[di + 1] = 28; dst[di + 2] = 28; dst[di + 3] = 255;
                    }
                }
            }
            var card = FinishCard(12, dst);
            _shifted[dx] = card;
            return card;
        }

        public M3Card ShiftedVertical(int dy)
        {
            int stride = PanelWidth * 4;
            var bgra = new byte[PanelHeight * stride];
            FillLocalBox(bgra, stride, 0, 0, PanelWidth, PanelHeight, 28);
            for (int i = 0; i < 12; i++)
            {
                var rect = ProbeRects[i];
                int background = 34; // Weak +6 luminance delta (<16) so F3 weak-change path is exercised directly
                FillLocalBox(bgra, stride, rect.X, rect.Y, rect.Width, rect.Height, background);
                int pitch = 15, barWidth = 7;
                int yTop = Math.Clamp(rect.Y + 3 + dy, rect.Y, rect.Bottom - 1);
                int yBot = Math.Clamp(rect.Bottom - 3 + dy, yTop + 1, rect.Bottom);
                for (int x = rect.X - pitch; x < rect.Right + pitch; x += pitch)
                {
                    int left = Math.Max(rect.X, x + 2);
                    int right = Math.Min(rect.Right, x + 2 + barWidth);
                    if (right > left)
                        FillLocalBox(bgra, stride, left, yTop, right - left, Math.Max(1, yBot - yTop), 220);
                }
                for (int row = 0; row < 4; row++)
                for (int col = 0; col < 8; col++)
                {
                    int sx = rect.X + Math.Min(rect.Width - 1, (int)Math.Round((col + 0.5) * rect.Width / 8));
                    int sy = rect.Y + Math.Min(rect.Height - 1, (int)Math.Round((row + 0.5) * rect.Height / 4));
                    FillLocalBox(bgra, stride, sx - 1, sy - 1, 3, 3, background);
                }
                var roi = Rois[i];
                FillLocalBox(bgra, stride, roi.X + StatOffset.X - 4, roi.Y + StatOffset.Y - 4, 9, 9, 28);
            }
            return FinishCard(12, bgra);
        }

        public static ImageSignature[] BuildBaselineArray(M3Card card, int visibleCount, int generation)
        {
            var result = new ImageSignature[12];
            for (int i = 0; i < 12; i++)
                result[i] = card.BaseProbes[i] with
                {
                    Text = i >= 2 && i < visibleCount ? (byte[])card.Texts[i].Clone() : null,
                    Generation = generation
                };
            return result;
        }

        private M3Card BuildCard(int visibleCount, Func<int, int> bg, Func<int, int> shift)
        {
            int stride = PanelWidth * 4;
            var bgra = new byte[PanelHeight * stride];
            FillLocalBox(bgra, stride, 0, 0, PanelWidth, PanelHeight, 28);
            for (int i = 0; i < visibleCount; i++)
            {
                var rect = ProbeRects[i];
                int background = bg(i);
                FillLocalBox(bgra, stride, rect.X, rect.Y, rect.Width, rect.Height, background);
                int pitch = 15, barWidth = 7, s = shift(i);
                for (int x = rect.X - pitch + s; x < rect.Right + pitch; x += pitch)
                {
                    int left = Math.Max(rect.X, x + 2);
                    int right = Math.Min(rect.Right, x + 2 + barWidth);
                    if (right > left)
                        FillLocalBox(bgra, stride, left, rect.Y + 3, right - left, Math.Max(1, rect.Height - 6), 220);
                }
                for (int row = 0; row < 4; row++)
                for (int col = 0; col < 8; col++)
                {
                    int sx = rect.X + Math.Min(rect.Width - 1, (int)Math.Round((col + 0.5) * rect.Width / 8));
                    int sy = rect.Y + Math.Min(rect.Height - 1, (int)Math.Round((row + 0.5) * rect.Height / 4));
                    FillLocalBox(bgra, stride, sx - 1, sy - 1, 3, 3, background);
                }
                var roi = Rois[i];
                FillLocalBox(bgra, stride, roi.X + StatOffset.X - 4, roi.Y + StatOffset.Y - 4, 9, 9, 28);
            }
            return FinishCard(visibleCount, bgra);
        }

        public static BgraCapturedFrame RentFrameCopy(byte[] source, long sequence)
        {
            int byteCount = PanelWidth * PanelHeight * 4;
            var rented = ArrayPool<byte>.Shared.Rent(byteCount);
            Array.Copy(source, rented, byteCount);
            return new BgraCapturedFrame(PanelWidth, PanelHeight, PanelWidth * 4, rented, byteCount, "dxgi", true, sequence);
        }

        private M3Card FinishCard(int visibleCount, byte[] bgra)
        {
            var probes = new ImageSignature[12];
            var texts = new byte[12][];
            using var frame = RentFrameCopy(bgra, 1);
            for (int i = 0; i < 12; i++)
            {
                var rect = ProbeRects[i];
                var samples = new int[32];
                for (int row = 0; row < 4; row++)
                for (int col = 0; col < 8; col++)
                {
                    int x = rect.X + Math.Min(rect.Width - 1, (int)Math.Round((col + 0.5) * rect.Width / 8));
                    int y = rect.Y + Math.Min(rect.Height - 1, (int)Math.Round((row + 0.5) * rect.Height / 4));
                    var c = frame.GetPixel(x, y);
                    samples[row * 8 + col] = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
                }
                probes[i] = new ImageSignature(0, samples, false, null, -1);
                texts[i] = PanelChangeEvidence.Read(frame, rect);
            }
            var presence = new bool[12];
            var probesOut = new RowPresenceProbeResult?[12];
            var policy = Profile.VisualProbes?.RowPresence ?? new RowPresenceProbePolicy();
            for (int i = 0; i < 12; i++)
            {
                probesOut[i] = i <= 3 ? null : VisualProbeEvaluator.EvaluateRelativeTextRowPresence(frame, Rois[2], Rois[i], StatOffset, policy);
                presence[i] = probesOut[i] is null || probesOut[i]!.Value.Present;
            }
            var layout = ScanController.EvaluateVariableRoiLayout(presence, Profile.OrderedRoiKeys(), probesOut);
            if (!layout.ValidBoundary || layout.Count != visibleCount)
                throw new InvalidOperationException($"Card ROI layout mismatch: expected {visibleCount}, got {layout.Count} valid={layout.ValidBoundary} reason={layout.InvalidReason}");
            return new M3Card { VisibleCount = layout.Count, Bgra = bgra, BaseProbes = probes, Texts = texts };
        }

        private static void FillLocalBox(byte[] bgra, int stride, int x0, int y0, int w, int h, int luma)
        {
            int xStart = Math.Max(0, x0), yStart = Math.Max(0, y0);
            int xEnd = Math.Min(PanelWidth, x0 + w), yEnd = Math.Min(PanelHeight, y0 + h);
            for (int y = yStart; y < yEnd; y++)
            for (int x = xStart; x < xEnd; x++)
            {
                int o = y * stride + x * 4;
                bgra[o] = (byte)luma; bgra[o + 1] = (byte)luma; bgra[o + 2] = (byte)luma; bgra[o + 3] = 255;
            }
        }

        private static Rectangle MapRect(RectangleF r) => new(
            (int)Math.Round(r.X * 1920), (int)Math.Round(r.Y * 1080),
            Math.Max(1, (int)Math.Round(r.Width * 1920)), Math.Max(1, (int)Math.Round(r.Height * 1080)));

        private sealed class M3RectWindow : IPanelWindow
        {
            public Rectangle ClientScreenRect => new(0, 0, 1920, 1080);
            public int Dpi => 96;
            public string ActiveCaptureMode => "dxgi";
            public string ActiveFrameBackend => "dxgi";
            public long ActiveMilliseconds => 0;
            public double AcquireMilliseconds => 0;
            public int CaptureGeneration => 1;
            public Rectangle ToScreenRectangle(RectangleF rect) => MapRect(rect);
            public Point ToScreenPoint(PointF normalized, bool clientToScreen = true) => GameWindow.MapToScreenPoint(ClientScreenRect, normalized, 96, clientToScreen);
            public void SetResumeCheck(Func<bool> verify) { }
            public CapturedFrame CaptureFrame(Rectangle bounds) => throw new NotSupportedException();
            public CapturedFrame CaptureStaticFrame(Rectangle bounds) => throw new NotSupportedException();
            public CapturedFrame? CropCurrent(Rectangle bounds, long sequence, int generation) => null;
            public int[] CaptureSelectionSamples(Rectangle bounds) => throw new NotSupportedException();
            public void MoveCursor(Point point) { }
            public void LeftClick(Point point, int durationMs = 0) { }
            public bool TryClickProbedCell(GameWindow.InputFrame frame, int sampledGeneration) => false;
        }
    }

    private sealed class M3Window : IPanelWindow
    {
        private readonly M3Cards _cards;
        private long _frameSequence;
        private Point _cursor;
        private long? _innerStartClock;

        public M3Window(M3Cards cards, SelectionGridCell? targetCell = null, SelectionGridCell? baselineTile = null)
        {
            _cards = cards;
            TargetCell = targetCell ?? new SelectionGridCell(1, 2);
            BaselineTile = baselineTile ?? new SelectionGridCell(1, 1);
            SelectedCell = BaselineTile;
            CurrentCard = cards.Baseline12;
        }

        public SelectionGridCell TargetCell { get; }
        public SelectionGridCell BaselineTile { get; }
        public SelectionGridCell SelectedCell { get; set; }
        public SelectionGridCell? BorderCellOverride { get; set; }
        public Func<M3Window, SelectionGridCell>? GridBorderSelector { get; set; }
        public Func<M3Window, bool>? SuppressBorderCrop { get; set; }
        public Func<M3Window, M3Card>? PanelCardSelector { get; set; }
        public M3Card CurrentCard { get; set; }
        public ImageSignature BeforeSelectionSignature { get; set; }
        public long ActiveMilliseconds { get; private set; }
        public List<int> Delays { get; } = [];
        public List<Point> ClickedPoints { get; } = [];

        public Rectangle ClientScreenRect => new(0, 0, 1920, 1080);
        public int Dpi => 96;
        public string ActiveCaptureMode => "dxgi";
        public string ActiveFrameBackend => "dxgi";
        public double AcquireMilliseconds => 0;
        public int CaptureGeneration { get; set; } = 1;
        public double AttemptElapsedMs => _innerStartClock is { } start ? ActiveMilliseconds - start : 0;

        public Rectangle ToScreenRectangle(RectangleF rect) => new(
            (int)Math.Round(rect.X * ClientScreenRect.Width) + ClientScreenRect.X,
            (int)Math.Round(rect.Y * ClientScreenRect.Height) + ClientScreenRect.Y,
            Math.Max(1, (int)Math.Round(rect.Width * ClientScreenRect.Width)),
            Math.Max(1, (int)Math.Round(rect.Height * ClientScreenRect.Height)));

        public Point ToScreenPoint(PointF normalized, bool clientToScreen = true) =>
            GameWindow.MapToScreenPoint(ClientScreenRect, normalized, Dpi, clientToScreen);

        public void SetResumeCheck(Func<bool> verify) { }

        public void ResetAttemptClock() => _innerStartClock = null;

        public Task DelayAsync(int milliseconds, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ActiveMilliseconds += Math.Max(1, milliseconds);
            Delays.Add(milliseconds);
            _innerStartClock ??= ActiveMilliseconds;
            return Task.CompletedTask;
        }

        public void MoveCursor(Point point) => _cursor = point;

        public void LeftClick(Point point, int durationMs = 0)
        {
            ClickedPoints.Add(point);
            _cursor = point;
            int bestRow = 1, bestCol = 1, bestDist = int.MaxValue;
            for (int r = 1; r <= 4; r++)
            for (int c = 1; c <= 9; c++)
            {
                var center = _cards.CellCenter(r, c);
                int d = Math.Abs(center.X - point.X) + Math.Abs(center.Y - point.Y);
                if (d < bestDist) { bestDist = d; bestRow = r; bestCol = c; }
            }
            SelectedCell = new SelectionGridCell(bestRow, bestCol);
        }

        public bool TryClickProbedCell(GameWindow.InputFrame frame, int sampledGeneration)
        {
            if (sampledGeneration != CaptureGeneration) return false;
            LeftClick(_cursor);
            return true;
        }

        public CapturedFrame CaptureFrame(Rectangle bounds) => Render(bounds, ++_frameSequence);

        public CapturedFrame CaptureStaticFrame(Rectangle bounds) => Render(bounds, ++_frameSequence);

        public CapturedFrame? CropCurrent(Rectangle bounds, long sequence, int generation)
        {
            if (generation != CaptureGeneration && generation != -1) return null;
            if (bounds == _cards.SelectionProbeRect && SuppressBorderCrop?.Invoke(this) == true) return null;
            return Render(bounds, sequence > 0 ? sequence : ++_frameSequence);
        }

        public int[] CaptureSelectionSamples(Rectangle bounds)
        {
            using var frame = Render(bounds, 1);
            return SelectionVisualProbe.CreateSamples(frame);
        }

        private BgraCapturedFrame Render(Rectangle bounds, long sequence)
        {
            int w = bounds.Width, h = bounds.Height, stride = w * 4;
            int byteCount = h * stride;
            var buffer = ArrayPool<byte>.Shared.Rent(byteCount);
            for (int i = 0; i < buffer.Length; i += 4)
            {
                buffer[i] = 20; buffer[i + 1] = 20; buffer[i + 2] = 20; buffer[i + 3] = 255;
            }

            var panelOverlap = Rectangle.Intersect(bounds, _cards.PanelRect);
            if (!panelOverlap.IsEmpty)
            {
                var card = PanelCardSelector?.Invoke(this) ?? CurrentCard;
                int cs = M3Cards.PanelWidth * 4;
                for (int y = panelOverlap.Top; y < panelOverlap.Bottom; y++)
                {
                    int srcRow = y - _cards.PanelRect.Y;
                    int srcX = panelOverlap.Left - _cards.PanelRect.X;
                    int dstX = panelOverlap.Left - bounds.X;
                    int dstY = y - bounds.Y;
                    Array.Copy(card.Bgra, srcRow * cs + srcX * 4, buffer, dstY * stride + dstX * 4, panelOverlap.Width * 4);
                }
            }

            var borderCell = GridBorderSelector?.Invoke(this) ?? BorderCellOverride ?? SelectedCell;
            DrawYellowBorder(buffer, stride, bounds, borderCell);
            return new BgraCapturedFrame(w, h, stride, buffer, byteCount, "dxgi", true, sequence);
        }

        private static void DrawYellowBorder(byte[] buffer, int stride, Rectangle bounds, SelectionGridCell cell)
        {
            var c = new Point(166 + (cell.Column - 1) * 135, 267 + (cell.Row - 1) * 175);
            int left = c.X - 64, top = c.Y - 50, right = c.X + 64, bottom = c.Y + 68;
            FillScreenBox(buffer, stride, bounds, left - 4, top - 4, 8, 128);
            FillScreenBox(buffer, stride, bounds, right - 4, top - 4, 8, 128);
            FillScreenBox(buffer, stride, bounds, left - 4, top - 4, 128 + 8, 8);
            FillScreenBox(buffer, stride, bounds, left - 4, bottom - 4, 128 + 8, 8);
        }

        private static void FillScreenBox(byte[] buffer, int stride, Rectangle bounds, int sx, int sy, int w, int h)
        {
            int x0 = Math.Max(bounds.Left, sx), x1 = Math.Min(bounds.Right, sx + w);
            int y0 = Math.Max(bounds.Top, sy), y1 = Math.Min(bounds.Bottom, sy + h);
            for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int o = (y - bounds.Y) * stride + (x - bounds.X) * 4;
                buffer[o] = 0; buffer[o + 1] = 215; buffer[o + 2] = 237; buffer[o + 3] = 255;
            }
        }
    }
}
