#if SCANNER_201_OBSERVE
using System.Diagnostics;
using System.Text.Json;
using ZZZScannerNext.Core;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static readonly string[] S21RequiredScrollJsonFields =
    [
        "ScrollOrdinal", "Iteration", "FromTop", "RequestedToTop", "MaxVisibleTop", "AllowTwoRows",
        "ObserveEnd", "ProbeEnd", "ScrollTickDelayMs", "SettleBudgetMs", "QuietWindowMs", "ScrollbarPixelsPerRow",
        "BeforeAnchor", "BeforeScrollbar", "CaptureGenerationStart", "ActiveCaptureMode", "ActiveFrameBackend",
        "CoordinatorOutcome", "CoordinatorDecision", "ReleaseConfirmed", "TwoRowsConfirmed", "ReleaseConflictSeen",
        "DelayedConfirmed", "UnsafeShift", "Success", "RowsAdvanced", "Proof", "CaptureGenerationEnd",
        "WheelWaitMs", "SettleElapsedMs", "ReleaseMs", "HandoffAttempts", "HandoffMs", "TotalScrollWallMs",
        "TotalScrollWithHandoffMs", "ScannedRowsBeforeCount", "ScannedRowsAfterCount", "NewlyCoveredLogicalRows",
        "UnscannedGapDetected", "MissingRowsInScrollSpan", "ToTop", "AbortReason", "Aborted", "Committed", "Samples"
    ];

    private static readonly string[] S21RequiredSampleJsonFields =
    [
        "Phase", "Tick", "SampleOrdinal", "ElapsedMs", "IsFresh", "FrameSequence", "CaptureGeneration",
        "CaptureInterrupted", "FrameDistance", "MovedDistance", "Stable", "AnchorVerdict", "AnchorRow",
        "AnchorColumn", "AnchorRowsAdvanced", "NoMoveScore", "OneRowScore", "TwoRowScore", "StructuralDecision",
        "ReconciledDecision", "DecisionReason", "ScrollbarFound", "ScrollbarDelta", "ThumbFresh"
    ];

    private static IEnumerable<(string Name, Func<Task> Run)> S21NavObserve201Tests()
    {
        yield return ("S2.1 nav observe: env var gate off by default and exact 1 activation", S21TestEnvVarGateAsync);
        yield return ("S2.1 nav observe: bounded scroll/sample caps and overflow drop accounting", S21TestBoundedCapsAsync);
        yield return ("S2.1 nav observe: FaultHookOnSample disables observer cleanly without throwing", S21TestFaultIsolationAsync);
        yield return ("S2.1 nav observe: full JSON schema and unscanned gap detection", S21TestJsonSchemaAndGapDetectionAsync);
        yield return ("S2.1 nav observe: fake scroll lifecycle Begin through ExportToDirectory", S21TestFullLifecycleAsync);
        yield return ("S2.1 nav observe: leaving-row gap window exactness without off-by-one", S21TestLeavingRowGapWindowAsync);
        yield return ("S2.1 nav observe: pre-wheel failure caps, SafeRecordAbort and Committed semantics", S21TestPreWheelAbortCommitAsync);
    }

    private static Task S21TestEnvVarGateAsync()
    {
        var previous = Environment.GetEnvironmentVariable(NavigationObservation201Sink.TraceEnvVarName);
        try
        {
            Environment.SetEnvironmentVariable(NavigationObservation201Sink.TraceEnvVarName, null);
            AssertTrue(NavigationObservation201Sink.TryCreateFromEnvironment() is null, "unset env var must return null");
            Environment.SetEnvironmentVariable(NavigationObservation201Sink.TraceEnvVarName, "0");
            AssertTrue(NavigationObservation201Sink.TryCreateFromEnvironment() is null, "'0' must return null");
            Environment.SetEnvironmentVariable(NavigationObservation201Sink.TraceEnvVarName, "true");
            AssertTrue(NavigationObservation201Sink.TryCreateFromEnvironment() is null, "'true' must return null (only exact '1')");
            Environment.SetEnvironmentVariable(NavigationObservation201Sink.TraceEnvVarName, "1");
            var sink = NavigationObservation201Sink.TryCreateFromEnvironment();
            AssertTrue(sink is not null, "'1' must create sink");
            AssertEqual(NavigationObservation201Sink.DefaultMaxScrolls, sink!.MaxScrolls);
            AssertEqual(256, sink.MaxScrolls);
            AssertEqual(NavigationObservation201Sink.DefaultMaxSamplesPerScroll, sink.MaxSamplesPerScroll);
            AssertEqual(64, sink.MaxSamplesPerScroll);
            AssertTrue(!sink.DisabledByError && sink.ObserverErrorCount == 0 && sink.Scrolls.Count == 0);
            AssertEqual("2.0.1-s04-observe", NavigationObservation201Sink.BuildStamp);
            AssertEqual("ZZZ_SCANNER_S21_NAV_TRACE", NavigationObservation201Sink.TraceEnvVarName);
            AssertEqual("s21-nav-observation.json", NavigationObservation201Sink.ObservationFileName);

            var lowClamp = new NavigationObservation201Sink(maxScrolls: 0, maxSamplesPerScroll: -5);
            AssertEqual(1, lowClamp.MaxScrolls);
            AssertEqual(1, lowClamp.MaxSamplesPerScroll);
            var highClamp = new NavigationObservation201Sink(maxScrolls: 9999, maxSamplesPerScroll: 9999);
            AssertTrue(highClamp.MaxScrolls <= NavigationObservation201Sink.MaxAllowedScrolls
                && highClamp.MaxSamplesPerScroll <= NavigationObservation201Sink.MaxAllowedSamplesPerScroll);
        }
        finally
        {
            Environment.SetEnvironmentVariable(NavigationObservation201Sink.TraceEnvVarName, previous);
        }
        return Task.CompletedTask;
    }

    private static async Task S21TestBoundedCapsAsync()
    {
        var sink = new NavigationObservation201Sink(maxScrolls: 2, maxSamplesPerScroll: 3);
        var s1 = sink.BeginScroll(1, 40, 41, 117, false, false, false, 60, 500, 120, 20.0,
            S21Anchor(), S21Thumb(), 7, "dxgi", "dxgi-raw");
        AssertTrue(s1 is not null && ReferenceEquals(sink.LastBegunScroll, s1));
        for (var i = 1; i <= 5; i++) S21Record(sink, s1, i, phase: i <= 2 ? "FastProbe" : "Settle");
        AssertEqual(3, s1!.Samples.Count);
        AssertTrue(s1.SampleOverflowed);
        AssertEqual(2, s1.DroppedSamples);
        AssertEqual(1, sink.OverflowedSamplesTotal);
        AssertEqual(2, sink.DroppedSamplesTotal);
        AssertTrue(!sink.OverflowedScrolls && sink.DroppedScrolls == 0);
        S21Complete(sink, s1);
        sink.RecordHandoffAndCommit(s1, true, 1, "Anchor", 1, 5.0, 41, Enumerable.Range(1, 42).ToArray(), Enumerable.Range(1, 43).ToArray());
        AssertTrue(s1.CommitRecorded && s1.Success);

        var s2 = sink.BeginScroll(2, 41, 42, 117, true, false, false, 60, 500, 120, 20.0,
            S21Anchor(row: 2), S21Thumb(centerY: 120), 7, "dxgi", "dxgi-raw");
        AssertTrue(s2 is not null && s2.ScrollOrdinal == 2);
        S21Record(sink, s2, 1, phase: "FastProbe");
        AssertEqual(1, s2!.Samples.Count);

        var dropped = sink.BeginScroll(3, 42, 43, 117, true, false, false, 60, 500, 120, 20.0,
            S21Anchor(row: 2), S21Thumb(), 7, "dxgi", "dxgi-raw");
        AssertTrue(dropped is null && sink.LastBegunScroll is null);
        AssertTrue(sink.OverflowedScrolls && sink.DroppedScrolls == 1);
        AssertEqual(2, sink.Scrolls.Count);

        S21Record(sink, dropped, 1, phase: "FastProbe");
        S21Complete(sink, dropped);
        sink.RecordHandoffAndCommit(dropped, true, 99, "TwoRows", 9, 99.0, 45, [1], [1, 2, 3, 4]);
        S21Record(sink, null, 2, phase: "Settle");

        AssertEqual(1, s2.Samples.Count);
        AssertTrue(!s2.CommitRecorded && !s2.Success && s2.Proof.Length == 0);
        AssertEqual(3, s1.Samples.Count);
        AssertEqual(2, s1.DroppedSamples);
        AssertEqual(2, sink.DroppedSamplesTotal);
        AssertTrue(!sink.DisabledByError && sink.ObserverErrorCount == 0);

        var tempDir = Directory.CreateTempSubdirectory("s21-cap-export-");
        try
        {
            AssertTrue(sink.ExportToDirectory(tempDir.FullName));
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(tempDir.FullName, NavigationObservation201Sink.ObservationFileName)));
            var bh = doc.RootElement.GetProperty("boundsAndHealth");
            AssertEqual(2, bh.GetProperty("recordedScrolls").GetInt32());
            AssertTrue(bh.GetProperty("overflowedScrolls").GetBoolean());
            AssertEqual(1, bh.GetProperty("droppedScrolls").GetInt32());
            AssertEqual(1, bh.GetProperty("overflowedSamplesTotal").GetInt32());
            AssertEqual(2, bh.GetProperty("droppedSamplesTotal").GetInt32());
            AssertEqual(3, doc.RootElement.GetProperty("scrolls")[0].GetProperty("Samples").GetArrayLength());
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    private static Task S21TestFaultIsolationAsync()
    {
        var sink = new NavigationObservation201Sink();
        sink.FaultHookOnSample = ordinal =>
        {
            if (ordinal == 2) throw new InvalidOperationException("injected_s21_observer_fault");
        };

        var scroll = S21Begin(sink);
        AssertTrue(scroll is not null);
        S21Record(sink, scroll, 1);
        AssertEqual(1, scroll!.Samples.Count);
        AssertTrue(!sink.DisabledByError);

        S21Record(sink, scroll, 2);
        AssertTrue(sink.DisabledByError);
        AssertEqual(1, sink.ObserverErrorCount);
        AssertEqual("InvalidOperationException", sink.LastObserverError!);
        AssertEqual(1, scroll.Samples.Count);

        S21Record(sink, scroll, 3);
        var second = S21Begin(sink, fromTop: 50);
        AssertTrue(second is null);
        S21Complete(sink, scroll);
        sink.RecordHandoffAndCommit(scroll, true, 1, "Anchor", 1, 10, 41, [1, 2, 3], [1, 2, 3, 4]);
        AssertEqual(1, sink.ObserverErrorCount);
        AssertEqual(1, sink.Scrolls.Count);
        AssertEqual(1, scroll.Samples.Count);
        AssertTrue(!scroll.Completed && !scroll.CommitRecorded);

        var tempDir = Directory.CreateTempSubdirectory("s21-fault-export-");
        try
        {
            AssertTrue(sink.ExportToDirectory(tempDir.FullName));
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(tempDir.FullName, NavigationObservation201Sink.ObservationFileName)));
            var bh = doc.RootElement.GetProperty("boundsAndHealth");
            AssertTrue(bh.GetProperty("disabledByError").GetBoolean());
            AssertEqual(1, bh.GetProperty("observerErrorCount").GetInt32());
            AssertEqual("InvalidOperationException", bh.GetProperty("lastObserverError").GetString()!);
            AssertEqual("2.0.1-s04-observe", doc.RootElement.GetProperty("buildStamp").GetString()!);
        }
        finally
        {
            tempDir.Delete(true);
        }

        var exportFaultDir = Directory.CreateTempSubdirectory("s21-export-fault-");
        try
        {
            File.WriteAllText(Path.Combine(exportFaultDir.FullName, NavigationObservation201Sink.ObservationFileName), "do-not-overwrite");
            var exportFaultSink = new NavigationObservation201Sink();
            AssertTrue(!exportFaultSink.ExportToDirectory(exportFaultDir.FullName));
            AssertTrue(exportFaultSink.DisabledByError && exportFaultSink.ObserverErrorCount == 1);
            AssertEqual("do-not-overwrite", File.ReadAllText(Path.Combine(exportFaultDir.FullName, NavigationObservation201Sink.ObservationFileName)));
        }
        finally
        {
            exportFaultDir.Delete(true);
        }
        return Task.CompletedTask;
    }

    private static Task S21TestJsonSchemaAndGapDetectionAsync()
    {
        var sink = new NavigationObservation201Sink();
        AssertTrue(sink.PreWheelFailures is not null && sink.PreWheelFailures.Count == 0);
        var clean = S21Begin(sink, fromTop: 40, requestedToTop: 41);
        S21Record(sink, clean, 1, phase: "FastProbe");
        sink.RecordSample(clean, "Settle", 1, 2, 25.0, 150, 7, RowAdvanceDecision.OneRow,
            new RowScrollObservation(RowAdvanceEvaluator.Evaluate(10, 60, 80, 5), 1, null, null, true, false),
            null, default, null, false);
        S21Complete(sink, clean, 120.0);
        sink.RecordHandoffAndCommit(clean, true, 1, "Anchor", 1, 20.0, 41,
            Enumerable.Range(1, 42).ToArray(), Enumerable.Range(1, 43).ToArray(), committed: true, totalScrollWithHandoffMs: 140.5);
        AssertTrue(clean is { UnscannedGapDetected: false, Committed: true });
        AssertEqual(0, clean!.MissingRowsInScrollSpan.Count);
        AssertTrue(clean.NewlyCoveredLogicalRows.SequenceEqual(new[] { 43 }));
        AssertEqual(42, clean.ScannedRowsBeforeCount);
        AssertEqual(43, clean.ScannedRowsAfterCount);
        AssertEqual(120.0, clean.TotalScrollWallMs);

        var gapped = S21Begin(sink, fromTop: 41, requestedToTop: 42);
        S21Record(sink, gapped, 1, phase: "Settle");
        S21Complete(sink, gapped);
        var beforeB = Enumerable.Range(1, 41).ToArray();
        var afterB = Enumerable.Range(1, 41).Concat([43]).ToArray();
        sink.RecordHandoffAndCommit(gapped, true, 2, "TwoRows", 2, 55.25, 43, beforeB, afterB, committed: true);
        AssertTrue(gapped is { UnscannedGapDetected: true, Committed: true });
        AssertTrue(gapped!.MissingRowsInScrollSpan.SequenceEqual(new[] { 42 }));
        AssertTrue(gapped.NewlyCoveredLogicalRows.SequenceEqual(new[] { 43 }));

        var unsortedBefore = new[] { 5, 3, 1, 2 };
        var unsortedAfter = new[] { 6, 5, 4, 3, 2, 1 };
        var sortedCheck = S21Begin(sink, fromTop: 1, requestedToTop: 2);
        sink.RecordHandoffAndCommit(sortedCheck, true, 1, "Anchor", 0, 0.0, 2, unsortedBefore, unsortedAfter, committed: true);
        AssertTrue(sortedCheck!.NewlyCoveredLogicalRows.SequenceEqual(new[] { 4, 6 }));
        AssertTrue(!sortedCheck.UnscannedGapDetected && sortedCheck.MissingRowsInScrollSpan.Count == 0);
        var nullTop = S21Begin(sink, fromTop: 10, requestedToTop: 11);
        sink.RecordHandoffAndCommit(nullTop, false, 0, "Legacy", 0, 0.0, null, [10], [10], committed: false);
        AssertTrue(!nullTop!.UnscannedGapDetected && !nullTop.Committed);

        var tempDir = Directory.CreateTempSubdirectory("s21-schema-export-");
        try
        {
            AssertTrue(sink.ExportToDirectory(tempDir.FullName, "completed", "item_limit_reached", false, 100, 99, 98, 1, 2, 54321));
            var path = Path.Combine(tempDir.FullName, NavigationObservation201Sink.ObservationFileName);
            var text = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            AssertEqual("2.0.1-s04-observe", root.GetProperty("buildStamp").GetString()!);
            AssertEqual("ZZZ_SCANNER_S21_NAV_TRACE=1", root.GetProperty("envFlag").GetString()!);
            var summary = root.GetProperty("sessionSummary");
            AssertEqual("completed", summary.GetProperty("status").GetString()!);
            AssertEqual("item_limit_reached", summary.GetProperty("terminationCode").GetString()!);
            AssertEqual(100, summary.GetProperty("visited").GetInt32());
            AssertEqual(54321, summary.GetProperty("elapsedMs").GetInt64());
            var bh = root.GetProperty("boundsAndHealth");
            AssertEqual(256, bh.GetProperty("maxScrolls").GetInt32());
            AssertEqual(64, bh.GetProperty("maxSamplesPerScroll").GetInt32());
            AssertEqual(64, bh.GetProperty("maxPreWheelFailures").GetInt32());
            AssertEqual(4, bh.GetProperty("recordedScrolls").GetInt32());
            AssertTrue(!bh.GetProperty("disabledByError").GetBoolean());
            AssertTrue(root.TryGetProperty("preWheelFailures", out var pwfRoot) && pwfRoot.ValueKind == JsonValueKind.Array);
            AssertEqual(0, pwfRoot.GetArrayLength());

            var scrolls = root.GetProperty("scrolls");
            AssertEqual(4, scrolls.GetArrayLength());
            foreach (var scrollEl in scrolls.EnumerateArray())
            {
                foreach (var field in S21RequiredScrollJsonFields)
                    AssertTrue(scrollEl.TryGetProperty(field, out _), $"scroll JSON missing required field '{field}'");
                foreach (var field in new[] { "Verdict", "Row", "Column", "Best", "Second" })
                    AssertTrue(scrollEl.GetProperty("BeforeAnchor").TryGetProperty(field, out _), $"BeforeAnchor missing '{field}'");
                foreach (var field in new[] { "Found", "StartY", "EndY", "CenterY", "FrameSequence" })
                    AssertTrue(scrollEl.GetProperty("BeforeScrollbar").TryGetProperty(field, out _), $"BeforeScrollbar missing '{field}'");
                foreach (var sampleEl in scrollEl.GetProperty("Samples").EnumerateArray())
                    foreach (var field in S21RequiredSampleJsonFields)
                        AssertTrue(sampleEl.TryGetProperty(field, out _), $"sample JSON missing required field '{field}'");
            }

            var cleanJson = scrolls[0];
            AssertEqual(40, cleanJson.GetProperty("FromTop").GetInt32());
            AssertEqual(41, cleanJson.GetProperty("ToTop").GetInt32());
            AssertTrue(!cleanJson.GetProperty("UnscannedGapDetected").GetBoolean());
            AssertTrue(cleanJson.GetProperty("Committed").GetBoolean());
            AssertEqual(120.0, cleanJson.GetProperty("TotalScrollWallMs").GetDouble());
            AssertEqual(140.5, cleanJson.GetProperty("TotalScrollWithHandoffMs").GetDouble());
            AssertEqual(JsonValueKind.Null, cleanJson.GetProperty("AbortReason").ValueKind);
            AssertEqual(43, cleanJson.GetProperty("NewlyCoveredLogicalRows")[0].GetInt32());
            var gappedJson = scrolls[1];
            AssertTrue(gappedJson.GetProperty("UnscannedGapDetected").GetBoolean());
            AssertEqual(42, gappedJson.GetProperty("MissingRowsInScrollSpan")[0].GetInt32());
            AssertEqual(JsonValueKind.Null, scrolls[3].GetProperty("ToTop").ValueKind);

            AssertTrue(!sink.ExportToDirectory(tempDir.FullName));
            AssertEqual(text, File.ReadAllText(path));
        }
        finally
        {
            tempDir.Delete(true);
        }
        return Task.CompletedTask;
    }

    private static Task S21TestLeavingRowGapWindowAsync()
    {
        var sink = new NavigationObservation201Sink();

        var a = S21Begin(sink, fromTop: 5, requestedToTop: 6);
        sink.RecordHandoffAndCommit(a, true, 1, "Anchor", 0, 1.0, 6,
            [1, 2, 3, 4, 5], [1, 2, 3, 4, 5], committed: true);
        AssertTrue(a is { UnscannedGapDetected: false, ToTop: 6, Committed: true });
        AssertEqual(0, a!.MissingRowsInScrollSpan.Count);

        var b = S21Begin(sink, fromTop: 5, requestedToTop: 6);
        sink.RecordHandoffAndCommit(b, true, 1, "Anchor", 0, 1.0, 6,
            [1, 2, 3, 4, 5], [1, 2, 3, 4], committed: true);
        AssertTrue(b is { UnscannedGapDetected: true, ToTop: 6 });
        AssertTrue(b!.MissingRowsInScrollSpan.SequenceEqual(new[] { 5 }));

        var c = S21Begin(sink, fromTop: 5, requestedToTop: 6);
        sink.RecordHandoffAndCommit(c, true, 2, "TwoRows", 0, 1.0, 7,
            [1, 2, 3, 4, 5], [1, 2, 3, 4, 5], committed: true);
        AssertTrue(c is { UnscannedGapDetected: true, ToTop: 7 });
        AssertTrue(c!.MissingRowsInScrollSpan.SequenceEqual(new[] { 6 }));

        var d = S21Begin(sink, fromTop: 5, requestedToTop: 7);
        sink.RecordHandoffAndCommit(d, true, 2, "TwoRows", 0, 1.0, 7,
            [1, 2, 3, 4, 5], [1, 2, 3, 4, 5, 6], committed: true);
        AssertTrue(d is { UnscannedGapDetected: false, ToTop: 7 });

        var uncommitted = S21Begin(sink, fromTop: 5, requestedToTop: 6);
        sink.SafeRecordAbort(uncommitted, "TimeoutException");
        sink.RecordHandoffAndCommit(uncommitted, false, 1, "Legacy", 0, 0.0, 5,
            [1, 2, 3, 4, 5], [1, 2, 3, 4], committed: false);
        AssertTrue(!uncommitted!.Committed && uncommitted.ToTop == 5 && uncommitted.AbortReason == "TimeoutException");
        AssertTrue(uncommitted.UnscannedGapDetected);
        AssertTrue(uncommitted.MissingRowsInScrollSpan.SequenceEqual(new[] { 5 }));
        return Task.CompletedTask;
    }

    private static Task S21TestPreWheelAbortCommitAsync()
    {
        var emptyDir = Directory.CreateTempSubdirectory("s21-empty-pw-");
        try
        {
            var emptySink = new NavigationObservation201Sink();
            AssertTrue(emptySink.ExportToDirectory(emptyDir.FullName));
            using var emptyDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(emptyDir.FullName, NavigationObservation201Sink.ObservationFileName)));
            AssertEqual(JsonValueKind.Array, emptyDoc.RootElement.GetProperty("preWheelFailures").ValueKind);
            AssertEqual(0, emptyDoc.RootElement.GetProperty("preWheelFailures").GetArrayLength());
        }
        finally { emptyDir.Delete(true); }

        var sink = new NavigationObservation201Sink();
        sink.SafeRecordPreWheelFailure(3, 10, "anchor_baseline_unconfirmed", 7);
        sink.SafeRecordPreWheelFailure(4, 11, "baseline_unavailable", 7);
        sink.SafeRecordPreWheelFailure(5, 12, "before_wheel", 8);
        AssertEqual(3, sink.PreWheelFailures.Count);
        AssertEqual("anchor_baseline_unconfirmed", sink.PreWheelFailures[0].Reason);
        AssertEqual(3, sink.PreWheelFailures[0].Iteration);
        AssertEqual(10, sink.PreWheelFailures[0].FromTop);
        AssertEqual(7, sink.PreWheelFailures[0].CaptureGeneration);

        var pwDir = Directory.CreateTempSubdirectory("s21-pw-export-");
        try
        {
            AssertTrue(sink.ExportToDirectory(pwDir.FullName));
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(pwDir.FullName, NavigationObservation201Sink.ObservationFileName)));
            var arr = doc.RootElement.GetProperty("preWheelFailures");
            AssertEqual(3, arr.GetArrayLength());
            AssertEqual("baseline_unavailable", arr[1].GetProperty("Reason").GetString()!);
            AssertEqual("before_wheel", arr[2].GetProperty("Reason").GetString()!);
            AssertEqual(12, arr[2].GetProperty("FromTop").GetInt32());
            AssertEqual(8, arr[2].GetProperty("CaptureGeneration").GetInt32());
        }
        finally { pwDir.Delete(true); }

        var capSink = new NavigationObservation201Sink();
        for (var i = 0; i < 70; i++) capSink.SafeRecordPreWheelFailure(i, 20 + i, "before_wheel", 1);
        AssertEqual(NavigationObservation201Sink.MaxPreWheelFailures, capSink.PreWheelFailures.Count);
        AssertEqual(64, capSink.PreWheelFailures.Count);
        AssertTrue(capSink.PreWheelFailuresOverflowed && capSink.DroppedPreWheelFailures == 6);
        var capDir = Directory.CreateTempSubdirectory("s21-pw-cap-");
        try
        {
            AssertTrue(capSink.ExportToDirectory(capDir.FullName));
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(capDir.FullName, NavigationObservation201Sink.ObservationFileName)));
            AssertEqual(64, doc.RootElement.GetProperty("preWheelFailures").GetArrayLength());
            var bh = doc.RootElement.GetProperty("boundsAndHealth");
            AssertEqual(64, bh.GetProperty("recordedPreWheelFailures").GetInt32());
            AssertEqual(6, bh.GetProperty("droppedPreWheelFailures").GetInt32());
            AssertTrue(bh.GetProperty("preWheelFailuresOverflowed").GetBoolean());
        }
        finally { capDir.Delete(true); }

        var abortSink = new NavigationObservation201Sink();
        var s1 = S21Begin(abortSink, fromTop: 5, requestedToTop: 6);
        S21Record(abortSink, s1, 1);
        abortSink.CompleteScroll(s1, "Accepted", "OneRow", true, false, false, false, false, 7,
            10.0, 20.0, 30.0, totalScrollWallMs: 80.0);
        AssertTrue(s1 is { Completed: true, TotalScrollWallMs: 80.0, Committed: false });
        AssertTrue(s1!.WallWatch is not null && !s1.WallWatch.IsRunning);
        abortSink.SafeRecordAbort(s1, "OperationCanceledException");
        AssertTrue(s1.Aborted && s1.AbortReason == "OperationCanceledException" && !s1.Committed);
        abortSink.RecordHandoffAndCommit(s1, false, 0, "Legacy", 0, 0.0, 5, [1, 2, 3, 4, 5], [1, 2, 3, 4, 5],
            committed: false, totalScrollWithHandoffMs: 210.0);
        AssertEqual(80.0, s1.TotalScrollWallMs);
        AssertEqual(210.0, s1.TotalScrollWithHandoffMs);
        AssertTrue(!s1.Committed && s1.AbortReason == "OperationCanceledException");

        var s2 = S21Begin(abortSink, fromTop: 8, requestedToTop: 9);
        abortSink.RecordCoordinatorResult(s2, "Accepted", "OneRow", 33.5);
        var rw = Stopwatch.StartNew();
        abortSink.AttachReleaseWatch(s2, rw);
        abortSink.SafeRecordAbort(s2, "InvalidOperationException");
        AssertTrue(!s2!.Committed && s2.AbortReason == "InvalidOperationException");
        abortSink.CompleteFromState(s2, false, false, false, false, 7, 65.0);
        AssertTrue(s2.Completed && s2.CoordinatorOutcome == "Accepted" && s2.SettleElapsedMs == 33.5);
        AssertTrue(s2.WallWatch is { IsRunning: false } && s2.ReleaseWatch is { IsRunning: false });
        AssertEqual(33.5, s2.SettleElapsedMs);
        var s2Wall = s2.TotalScrollWallMs;
        abortSink.RecordHandoffAndCommit(s2, false, 0, "Legacy", 0, 0.0, 8, [1, 2], [1, 2], committed: false);
        AssertEqual(s2Wall, s2.TotalScrollWallMs);
        AssertTrue(s2.TotalScrollWithHandoffMs >= s2.TotalScrollWallMs && !s2.Committed);

        var s3 = S21Begin(abortSink, fromTop: 10, requestedToTop: 11);
        abortSink.RecordCoordinatorResult(s3, "Accepted", "OneRow", 41.0);
        var rw3 = Stopwatch.StartNew();
        abortSink.AttachReleaseWatch(s3, rw3);
        abortSink.MarkReleaseConfirmed(s3);
        abortSink.CompleteFromState(s3, false, false, false, false, 7, 62.0);
        AssertTrue(s3 is { Completed: true, ReleaseConfirmed: true, SettleElapsedMs: 41.0, Committed: false });
        AssertTrue(s3!.ReleaseWatch is { IsRunning: false } && s3.TotalScrollWallMs == s3.TotalScrollWithHandoffMs);
        abortSink.CompleteFromState(s3, true, true, true, true, 99, 1.0);
        AssertEqual("Accepted", s3.CoordinatorOutcome);
        AssertTrue(!s3.UnsafeShift);
        abortSink.RecordHandoffAndCommit(s3, true, 1, "Anchor", 1, 5.0, 11, [1, 2], [1, 2, 3], committed: true);
        AssertTrue(s3.Committed && s3.ToTop == 11);

        var faultSink = new NavigationObservation201Sink { FaultHookOnSample = _ => throw new InvalidOperationException("f") };
        var fs = S21Begin(faultSink);
        S21Record(faultSink, fs, 1);
        AssertTrue(faultSink.DisabledByError && faultSink.ObserverErrorCount == 1);
        faultSink.SafeRecordPreWheelFailure(1, 1, "before_wheel", 1);
        faultSink.SafeRecordAbort(fs, "ShouldBeIgnored");
        faultSink.SafeRecordAbort(null, "NullSafe");
        AssertEqual(0, faultSink.PreWheelFailures.Count);
        AssertEqual(1, faultSink.ObserverErrorCount);
        AssertTrue(fs is { Aborted: false, AbortReason: null });
        return Task.CompletedTask;
    }

    private static Task S21TestFullLifecycleAsync()
    {
        var sink = new NavigationObservation201Sink();
        var baselineAnchor = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 3, 9, 100, 92, [], 0.5);
        var beforeThumb = new ScanController.ScrollbarThumbProbe(true, 100, 180, 1910, 140, true, 500);

        var scroll = sink.BeginScroll(
            iteration: 7,
            fromTop: 40,
            requestedToTop: 41,
            maxVisibleTop: 117,
            allowTwoRows: false,
            observeEnd: false,
            probeEnd: false,
            scrollTickDelayMs: 60,
            settleBudgetMs: 500,
            quietWindowMs: 120,
            scrollbarPixelsPerRow: 20.0,
            beforeAnchor: baselineAnchor,
            beforeScrollbar: beforeThumb,
            captureGenerationStart: 11,
            activeCaptureMode: "dxgi",
            activeFrameBackend: "dxgi-raw");
        AssertTrue(scroll is not null && ReferenceEquals(sink.Scrolls.Single(), scroll));
        AssertTrue(ReferenceEquals(sink.LastBegunScroll, scroll));

        var structural = new RowAdvanceEvidence(RowAdvanceDecision.Ambiguous, 0, 60, 70, 10, false, 60, 70, 65, 18, "no_clear_margin");
        var reconciled = new RowAdvanceEvidence(RowAdvanceDecision.OneRow, 1, 10, 70, 60, true, 60, 10, 70, 12, "scrollbar_1_row_position_confirmed");
        var probeSample = new RowScrollObservation(structural, 3, 20, 0, true, false);
        var settleSample = new RowScrollObservation(reconciled, 1, 20, 1, true, false);

        sink.RecordSample(scroll, "FastProbe", 1, 1, 12.345, 101, 11, structural.Decision, probeSample,
            new SelectionAnchorObservation(SelectionAnchorVerdict.Weak, null, null, 70, 65, [], 0.4), beforeThumb, 0, true);
        sink.RecordSample(scroll, "Settle", 1, 1, 48.2, 102, 11, structural.Decision, settleSample,
            new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 2, 9, 95, 80, [], 0.4), beforeThumb, 20, true);
        var releaseObs = new RowScrollObservation(reconciled, 0, 20, 1, true, false);
        sink.RecordSample(scroll, NavigationObservation201Sink.ReleasePhaseName, 1, 1, 85.0, 103, 11,
            structural.Decision, releaseObs, new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 2, 9, 99, 80, [], 0.4),
            beforeThumb with { CenterY = 160 }, 20, true);

        AssertEqual(3, scroll!.Samples.Count);
        var s0 = scroll.Samples[0];
        AssertEqual("FastProbe", s0.Phase);
        AssertEqual("Ambiguous", s0.StructuralDecision);
        AssertEqual("Ambiguous", s0.ReconciledDecision);
        AssertEqual("no_clear_margin", s0.DecisionReason);
        AssertEqual("Weak", s0.AnchorVerdict);
        AssertTrue(s0.AnchorRow is null && s0.Stable && s0.IsFresh && !s0.CaptureInterrupted);
        var s1 = scroll.Samples[1];
        AssertEqual("Settle", s1.Phase);
        AssertEqual("Ambiguous", s1.StructuralDecision);
        AssertEqual("OneRow", s1.ReconciledDecision);
        AssertEqual(12, s1.MovedDistance);
        AssertTrue(s1.AnchorRow == 2 && s1.AnchorRowsAdvanced == 1 && s1.ScrollbarDelta == 20);
        var s2 = scroll.Samples[2];
        AssertEqual("Release", s2.Phase);
        AssertTrue(s2.ScrollbarDelta == 20 && s2.AnchorRow == 2 && s2.Stable);

        sink.CompleteScroll(scroll, "Accepted", "OneRow", releaseConfirmed: true, twoRowsConfirmed: false,
            releaseConflictSeen: false, delayedConfirmed: false, unsafeShift: false, captureGenerationEnd: 11,
            wheelWaitMs: 64.25, settleElapsedMs: 40.5, releaseMs: 22.75, totalScrollWallMs: 128.0);
        AssertTrue(scroll.Completed);
        AssertEqual("Accepted", scroll.CoordinatorOutcome);
        AssertEqual("OneRow", scroll.CoordinatorDecision);
        AssertTrue(scroll.ReleaseConfirmed && !scroll.TwoRowsConfirmed && !scroll.UnsafeShift);
        AssertEqual(128.0, scroll.TotalScrollWallMs);
        AssertTrue(scroll.WallWatch is { IsRunning: false });

        sink.CompleteScroll(scroll, "AmbiguousStop", "Ambiguous", false, false, true, true, true, 99, 1, 1, 1, 1.0);
        AssertEqual("Accepted", scroll.CoordinatorOutcome);

        var before = Enumerable.Range(1, 42).ToArray();
        var after = Enumerable.Range(1, 44).ToArray();
        sink.RecordHandoffAndCommit(scroll, true, 1, "Anchor", handoffAttempts: 2, handoffMs: 31.415,
            toTop: 41, scannedRowsBefore: before, scannedRowsAfter: after, committed: true, totalScrollWithHandoffMs: 165.5);
        AssertTrue(scroll.CommitRecorded && scroll.Success && scroll.Committed);
        AssertEqual(1, scroll.RowsAdvanced);
        AssertEqual("Anchor", scroll.Proof);
        AssertEqual(2, scroll.HandoffAttempts);
        AssertEqual(31.42, scroll.HandoffMs);
        AssertEqual(128.0, scroll.TotalScrollWallMs);
        AssertEqual(165.5, scroll.TotalScrollWithHandoffMs);
        AssertTrue(scroll.NewlyCoveredLogicalRows.SequenceEqual(new[] { 43, 44 }));
        AssertTrue(!scroll.UnscannedGapDetected);
        sink.RecordHandoffAndCommit(scroll, false, 0, "Legacy", 0, 0, 40, before, before, committed: false, totalScrollWithHandoffMs: 999.0);
        AssertTrue(scroll.Success && scroll.RowsAdvanced == 1 && scroll.Committed && scroll.TotalScrollWallMs == 128.0);

        sink.ClearLastBegun();
        AssertTrue(sink.LastBegunScroll is null);

        var tempDir = Directory.CreateTempSubdirectory("s21-lifecycle-export-");
        try
        {
            AssertTrue(sink.ExportToDirectory(tempDir.FullName, "completed", "", false, 10, 10, 10, 0, 0, 5000));
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(tempDir.FullName, NavigationObservation201Sink.ObservationFileName)));
            var sc = doc.RootElement.GetProperty("scrolls")[0];
            AssertEqual(1, sc.GetProperty("ScrollOrdinal").GetInt32());
            AssertEqual(7, sc.GetProperty("Iteration").GetInt32());
            AssertEqual("Unique", sc.GetProperty("BeforeAnchor").GetProperty("Verdict").GetString()!);
            AssertEqual(3, sc.GetProperty("BeforeAnchor").GetProperty("Row").GetInt32());
            AssertEqual(9, sc.GetProperty("BeforeAnchor").GetProperty("Column").GetInt32());
            AssertEqual(100, sc.GetProperty("BeforeAnchor").GetProperty("Best").GetInt32());
            AssertEqual(92, sc.GetProperty("BeforeAnchor").GetProperty("Second").GetInt32());
            AssertEqual(140, sc.GetProperty("BeforeScrollbar").GetProperty("CenterY").GetInt32());
            AssertEqual(500, sc.GetProperty("BeforeScrollbar").GetProperty("FrameSequence").GetInt64());
            AssertEqual("dxgi", sc.GetProperty("ActiveCaptureMode").GetString()!);
            AssertEqual("dxgi-raw", sc.GetProperty("ActiveFrameBackend").GetString()!);
            AssertEqual(3, sc.GetProperty("Samples").GetArrayLength());
            AssertEqual("Release", sc.GetProperty("Samples")[2].GetProperty("Phase").GetString()!);
            AssertEqual(128.0, sc.GetProperty("TotalScrollWallMs").GetDouble());
            AssertEqual(165.5, sc.GetProperty("TotalScrollWithHandoffMs").GetDouble());
            AssertTrue(sc.GetProperty("Committed").GetBoolean());
            AssertEqual(JsonValueKind.Null, sc.GetProperty("AbortReason").ValueKind);
            AssertEqual(0, sc.GetProperty("MissingRowsInScrollSpan").GetArrayLength());
            AssertEqual(41, sc.GetProperty("ToTop").GetInt32());
            AssertEqual(2, sc.GetProperty("HandoffAttempts").GetInt32());
            AssertEqual(2, sc.GetProperty("NewlyCoveredLogicalRows").GetArrayLength());
        }
        finally
        {
            tempDir.Delete(true);
        }
        return Task.CompletedTask;
    }

    private static SelectionAnchorObservation S21Anchor(
        SelectionAnchorVerdict verdict = SelectionAnchorVerdict.Unique, int? row = 3, int? column = 9) =>
        new(verdict, row, column, 100, 92, [], 0.5);

    private static ScanController.ScrollbarThumbProbe S21Thumb(bool found = true, int centerY = 140, long seq = 50) =>
        new(found, 100, 180, 1910, centerY, true, seq);

    private static ObservedScroll201? S21Begin(NavigationObservation201Sink sink, int fromTop = 40, int requestedToTop = 41) =>
        sink.BeginScroll(1, fromTop, requestedToTop, 117, false, false, false, 60, 500, 120, 20.0,
            S21Anchor(), S21Thumb(), 7, "dxgi", "dxgi-raw");

    private static void S21Record(NavigationObservation201Sink sink, ObservedScroll201? scroll, int sampleOrdinal, string phase = "FastProbe")
    {
        var evidence = new RowAdvanceEvidence(RowAdvanceDecision.OneRow, 1, 10, 60, 50, true, 60, 10, 70, 5, "one_row_confirmed");
        var observation = new RowScrollObservation(evidence, 1, 20, 1, true, false);
        sink.RecordSample(scroll, phase, 1, sampleOrdinal, sampleOrdinal * 10.0, 100 + sampleOrdinal, 7,
            RowAdvanceDecision.OneRow, observation, S21Anchor(row: 2), S21Thumb(centerY: 160), 20, true);
    }

    private static void S21Complete(NavigationObservation201Sink sink, ObservedScroll201? scroll, double totalScrollWallMs = 100.0) =>
        sink.CompleteScroll(scroll, "Accepted", "OneRow", true, false, false, false, false, 7, 64.0, 30.0, 20.0, totalScrollWallMs);

    private static async Task<int> S21RunStandaloneAsync(string outJsonPath)
    {
        var results = new List<object>();
        var failed = 0;
        foreach (var (name, run) in S21NavObserve201Tests())
        {
            try
            {
                await run();
                results.Add(new { name, status = "PASS" });
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception ex)
            {
                failed++;
                results.Add(new { name, status = "FAIL", error = ex.Message });
                Console.Error.WriteLine($"FAIL {name}: {ex}");
            }
        }
        var total = results.Count;
        var payload = new
        {
            buildStamp = NavigationObservation201Sink.BuildStamp,
            envFlag = $"{NavigationObservation201Sink.TraceEnvVarName}=1",
            total,
            failed,
            checks = results
        };
        File.WriteAllText(outJsonPath, JsonSerializer.Serialize(payload, JsonDefaults.Write));
        Console.WriteLine($"s21_nav_observe_201.total={total}");
        Console.WriteLine($"s21_nav_observe_201.failed={failed}");
        return failed == 0 ? 0 : 1;
    }
}
#endif
