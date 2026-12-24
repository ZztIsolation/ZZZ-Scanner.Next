using System.Collections.Concurrent;
using System.Text.Json;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Core;
using ZZZScannerNext.Ocr;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Rc21Tests()
    {
        yield return ("RC2.1 reject inconsistent levels", TestBadLevels);
        yield return ("RC2.1 legal levels and formats", TestLevels);
        yield return ("RC2.1 blank GDI panel at 763", TestBlankPanel);
        yield return ("RC2.1 delayed unit movement after 792", TestDelayedRow);
        yield return ("RC2.1 stop conditions", TestOutcomes);
        yield return ("RC2.1 inventory estimates and coverage", TestCounts);
        foreach (var scenario in new[] { "ordered", "unordered", "gap", "missing", "no-position", "same-cell", "level", "level-after-error", "adjacent" })
            yield return ("RC2.1 commit " + scenario, () => WithRc21Dir(dir => TestCommit(dir, scenario)));
        yield return ("RC2.1 prefer newer checkpoint", () => WithRc21Dir(TestNewerSnapshot));
        foreach (var scenario in new[] { "no-journal", "no-snapshot", "broken-journal", "conflict", "bad-level", "broken-both" })
            yield return ("RC2.1 recovery " + scenario, () => WithRc21Dir(dir => TestRecoveryFiles(dir, scenario)));
        foreach (var scenario in new[] { "valid", "missing-tail", "wrong-tail", "missing-cell", "repeated-cell", "filtered" })
            yield return ("RC2.1 coverage " + scenario, () => WithRc21Dir(dir => TestCoverageReport(dir, scenario)));
        foreach (var defect in new[] { "control", "row", "index", "file", "non15", "broken" })
            yield return ("RC2.1 benchmark " + defect, () => WithRc21Dir(dir => CheckBenchmark(dir, defect)));
    }

    private static Task WithRc21Dir(Action<string> test)
    {
        var dir = Directory.CreateTempSubdirectory("rc21-").FullName;
        try { test(dir); }
        finally { Directory.Delete(dir, true); }
        return Task.CompletedTask;
    }

    private static Task TestBlankPanel()
    {
        using var image = new System.Drawing.Bitmap(450, 517);
        using var blank = new BitmapCapturedFrame((System.Drawing.Bitmap)image.Clone(), "gdi");
        AssertTrue(!CellObservation.HasPanelSignal(blank));
        using (var graphics = System.Drawing.Graphics.FromImage(image)) graphics.Clear(System.Drawing.Color.DimGray);
        using var visible = new BitmapCapturedFrame((System.Drawing.Bitmap)image.Clone(), "gdi");
        AssertTrue(CellObservation.HasPanelSignal(visible));
        return Task.CompletedTask;
    }

    private static Task TestDelayedRow()
    {
        // GDI release at top 86: samples 1-14 frozen at one pixel, 15-16
        // moving, 17-18 steady at six pixels with the same selected column.
        foreach (var scenario in new[] { "valid", "reverse", "other-column", "reset", "missing", "overshoot", "wrong-match" })
        {
            var state = new DelayedRowConfirmation();
            var stuck = RowAdvanceEvaluator.Evaluate(56,57,57,56);
            var aligned = RowAdvanceEvaluator.Evaluate(12,7,19,12);
            for (var i = 0; i < 14; i++)
                AssertTrue(!state.Observe(true,0,"anchor_grid_movement_conflict",true,1,6,stuck,true));
            AssertTrue(!state.Observe(false,scenario == "reverse" ? -1 : null,"no_structural_match_anchor_unavailable",
                false,2,6,RowAdvanceEvaluator.Evaluate(62,61,62,62),true));
            AssertTrue(!state.Observe(false,1,"anchor_1_row_confirmed",true,6,6,aligned,true));
            AssertTrue(!state.Observe(true,1,"anchor_1_row_confirmed",true,6,6,aligned,true));
            AssertEqual(scenario == "valid",state.Observe(true,1,"anchor_1_row_confirmed",scenario != "other-column",
                scenario == "missing" ? null : scenario == "overshoot" ? 12 : 6,6,
                scenario == "wrong-match" ? stuck : aligned,scenario != "reset"));
        }
        return Task.CompletedTask;
    }

    private static Task TestLevels()
    {
        foreach (var (max, rarity) in new[] { (9, "B"), (12, "A"), (15, "S") })
        for (int i = 0; i <= max; i++)
        foreach (var text in new[] { $"{i}/{max}", $"等级{i:D2}/{max:D2}", $"Lv. {i} ／ {max}" })
        {
            var level = DriveDiscLevel.Parse(text);
            AssertTrue(level.HasValue && level.Value.Current == i && level.Value.Matches(rarity));
        }
        AssertEqual(0, DriveDiscLevel.Parse("等级Ｏ０／１５")!.Value.Current);
        return Task.CompletedTask;
    }

    private static Task TestOutcomes()
    {
        var cancel = ScanOutcome.Decide(null, true, false, false, 3, 3, 0, 0);
        AssertTrue(cancel.Partial && cancel.ExitCode == 130 && !cancel.TaskComplete);
        var failure = ScanOutcome.Decide("duplicate_guard", false, false, false, 3, 2, 0, 0);
        var cli = ScanRunResultFactory.FromSession(new ScanSessionResult { Outcome = failure });
        AssertTrue(failure.Partial && !cli.Success && cli.TerminationCode == "duplicate_guard" && failure.ExitCode == 1);
        var limited = ScanOutcome.Decide(null, false, true, false, 200, 200, 0, 200);
        AssertTrue(limited.TaskComplete && !limited.TraversalComplete && !limited.Partial);
        var partial = ScanOutcome.Decide(null, false, true, true, 3, 2, 1, 0);
        AssertTrue(!partial.TaskComplete && partial.TraversalComplete && partial.Partial);
        AssertTrue(!ScanOutcome.Decide(null, false, true, true, 3, 2, 0, 0).TaskComplete);
        AssertTrue(!ScanOutcome.Decide("non_level_15_stop", false, false, false, 3, 2, 0, 0, 3, false).TaskComplete);
        return Task.CompletedTask;
    }

    private static Task TestCounts()
    {
        var rows = Enumerable.Range(1,109).ToHashSet();
        var cells = Enumerable.Range(0,988).Select(i => (i/9+1,i%9+1)).ToHashSet();
        foreach (var estimate in new int?[] { null, 988, 987, 982, 981, 979, 900, 88, 8, 989, 990, 997, 1088 })
        {
            var count = new InventoryCountState(estimate, estimate);
            AssertTrue(!count.ConfirmSingle(8,true,36,true));
            AssertTrue(!count.ConfirmTail(rows,107,9,980,7));
            AssertTrue(!count.ConfirmTail(rows,107,9,981,null));
            AssertTrue(count.ConfirmTail(rows,107,9,981,7));
            AssertEqual(988, count.Confirmed!.Value);
            AssertTrue(count.Covers(cells, 9));
            AssertEqual(estimate.HasValue && estimate != 988, count.Corrected);
        }
        cells.Remove((110,7));
        cells.Add((110,8));
        var state = new InventoryCountState(988, 988);
        AssertTrue(state.ConfirmTail(rows,107,9,981,7) && !state.Covers(cells,9));
        return Task.CompletedTask;
    }

    private static void TestCommit(string dir, string scenario)
    {
        using var queue = new BlockingCollection<ScanController.OcrWorkResult>();
        var results = new ConcurrentBag<DriveDiscExport>();
        var counters = new ScanController.Counters { Queued = 4, Visited = 4 };
        using var log = new ScanController.ScanLog(Path.Combine(dir,"scan.log"));
        using var cts = new CancellationTokenSource();
        var options = new ScanOptions { StopAtNonLevel15 = scenario.StartsWith("level") };
        foreach (var i in scenario == "unordered" ? new[] { 3,2,4,1 } : new[] { 1,2,3,4 })
        {
            var pos = new VerifiedInventoryPosition(1, scenario == "same-cell" && i == 2 ? 1 : i);
            if (i == 2 && scenario is "gap" or "missing") continue;
            if (i == 2 && scenario is not ("level" or "adjacent"))
            {
                queue.Add(ScanController.OcrWorkResult.Failure(i, TargetVerificationKind.ChangedText,
                    "bad", "fixture", scenario == "no-position" ? null : pos));
                continue;
            }
            var item = SampleDisc(i);
            if (i == 4) item.Name = "自由蓝调";
            if (i == 2 && scenario == "level" || i == 3 && scenario == "missing") item.Name = "赤翼夜曲";
            if (i == 3 && options.StopAtNonLevel15) item.Level = 9;
            queue.Add(ScanController.OcrWorkResult.Success(i,item,TargetVerificationKind.ChangedText,null,pos));
        }
        queue.CompleteAdding();
        ScanController.ConsumeOcrResults(queue, results, counters, dir, new Progress<ScanProgress>(), log,
            new DuplicateGuard(9), options, cts);
        var outcome = ScanOutcome.Decide(counters.StopReason,false,true,false,4,counters.Completed,counters.Failed,
            0,counters.StopAfterIndex,options.StopAtNonLevel15);
        if (scenario is "ordered" or "unordered" or "missing")
        {
            AssertTrue(!cts.IsCancellationRequested && outcome.Partial);
            AssertEqual(scenario == "missing" ? "ocr_incomplete" : "ocr_item_failed", outcome.Code);
            AssertTrue(ScanCheckpoint.ReadJournal(dir).Select(x => x.Index).SequenceEqual([1,3,4]));
        }
        else if (options.StopAtNonLevel15)
        {
            AssertEqual("non_level_15_stop", outcome.Code);
            AssertEqual(scenario == "level", outcome.TaskComplete);
            AssertTrue(outcome.Partial && !outcome.TraversalComplete && cts.IsCancellationRequested);
        }
        else AssertTrue(cts.IsCancellationRequested && !outcome.TaskComplete);
    }

    // Use the actual mixed-image OCR results from RC2, including identical first and third discs.
    private static void CommitMixedOcr(string dir, IReadOnlyList<DriveDiscExport?> received)
    {
        using var queue = new BlockingCollection<ScanController.OcrWorkResult>();
        using var cts = new CancellationTokenSource();
        using var log = new ScanController.ScanLog(Path.Combine(dir, "scan.log"));
        var results = new ConcurrentBag<DriveDiscExport>();
        var counters = new ScanController.Counters { Visited = 3, Queued = 3 };
        foreach (var i in new[] { 3, 1, 2 })
        {
            var position = new VerifiedInventoryPosition(1, i);
            queue.Add(received[i - 1] is { } item
                ? ScanController.OcrWorkResult.Success(i, item, TargetVerificationKind.ChangedText, null, position)
                : ScanController.OcrWorkResult.Failure(i, TargetVerificationKind.ChangedText, "bad ROI", "invalid region", position));
        }
        queue.CompleteAdding();
        ScanController.ConsumeOcrResults(queue, results, counters, dir, new Progress<ScanProgress>(), log,
            new DuplicateGuard(9), new ScanOptions { StopAtNonLevel15 = false }, cts);
        AssertEqual(2, counters.Completed);
        AssertEqual(1, counters.Failed);
        AssertTrue(!cts.IsCancellationRequested && counters.StopReason is null);
        var path = ScanCheckpoint.Recover(dir);
        AssertTrue(JsonSerializer.Deserialize<List<DriveDiscExport>>(File.ReadAllBytes(path), JsonDefaults.Read)!
            .Select(d => d.Index).SequenceEqual([1, 3]));
        AssertTrue(File.Exists(Path.Combine(dir, "failed-items", "0002.json")));
    }

    private static Task TestBadLevels()
    {
        var cleaner = new DriveDiscCleaner(WikiData.Load());
        foreach (var bad in new[] { "99/15", "15/12", "15/5", "15/1", "12/12", "09/09", "1515" })
            AssertThrows<InvalidDataException>(() => cleaner.Clean(1, "S",
                [new(1,"呼啸沙龙[1]"),new(1,bad),new(1,"生命值"),new(1,"2200")]));
        return Task.CompletedTask;
    }

    private static void TestNewerSnapshot(string dir)
    {
        var items = Enumerable.Range(1, 28).Select(SampleDisc).ToArray();
        File.WriteAllLines(Path.Combine(dir, ScanCheckpoint.JournalName),
            items.Take(25).Select(x => JsonSerializer.Serialize(x, JsonDefaults.Wire)));
        ScanCheckpoint.SaveAtomic(Path.Combine(dir, ScanCheckpoint.SnapshotName), items);
        AssertEqual(28, JsonDocument.Parse(File.ReadAllText(ScanCheckpoint.Recover(dir))).RootElement.GetArrayLength());
    }

    private static void TestRecoveryFiles(string dir, string scenario)
    {
        var journal = Path.Combine(dir, ScanCheckpoint.JournalName);
        var snapshot = Path.Combine(dir, ScanCheckpoint.SnapshotName);
        var items = new[] { SampleDisc(1), SampleDisc(3) };
        if (scenario != "no-journal")
            File.WriteAllLines(journal, items.Select(i => JsonSerializer.Serialize(i, JsonDefaults.Wire)));
        if (scenario is "broken-journal" or "broken-both") File.AppendAllText(journal, "{broken}\n");
        if (scenario == "conflict") items[0].Name = "自由蓝调";
        if (scenario == "bad-level") items[0].Level = 8;
        if (scenario == "broken-both") File.WriteAllText(snapshot,"[");
        else if (scenario != "no-snapshot") ScanCheckpoint.SaveAtomic(snapshot, items);
        if (scenario is "conflict" or "broken-both")
        {
            AssertThrows<InvalidDataException>(() => ScanCheckpoint.Recover(dir));
            AssertTrue(!File.Exists(Path.Combine(dir, "export.recovered.partial.json")));
            return;
        }
        var recovered = ScanCheckpoint.Recover(dir, out var source);
        AssertEqual(scenario is "no-snapshot" or "bad-level" ? ScanCheckpoint.JournalName : ScanCheckpoint.SnapshotName, source);
        if (scenario == "bad-level") items[0] = SampleDisc(1);
        AssertEqual(File.ReadAllText(recovered), JsonSerializer.Serialize(items, JsonDefaults.Write));
        AssertThrows<IOException>(() => ScanCheckpoint.Recover(dir));
    }

    private static void TestCoverageReport(string dir, string scenario)
    {
        var lines = new List<string>
        {
            "[2026-12-21T00:00:00Z] EVENT #1 SCAN_PROCESS: candidate=1.0.54-rc2.1",
            "[2026-12-21T00:00:00Z] Start scan. MaxItems=0, OcrWorkers=1, OcrBatchSize=1, OcrQueueCapacity=4, OcrIntraOpThreads=1",
            "[2026-12-21T00:00:00Z] SelectionAnchorMode=Verify",
            "[2026-12-21T00:00:00Z] Traversal: overlap-signature-page. inventoryCount=1, columns=9",
            "[2026-12-21T00:00:01Z] EVENT #2 OVERLAP_ROW_SCANNED: logicalRow=1, scannedRows=1/1",
            "[2026-12-21T00:00:01Z] EVENT #3 ITEM_TARGET_VERIFICATION: index=1, kind=ChangedText",
            "[2026-12-21T00:00:01Z] EVENT #4 ITEM_POSITION_VERIFIED: index=1, logicalRow=1, column=1"
        };
        if (scenario != "missing-tail")
            lines.Add("[2026-12-21T00:00:01Z] EVENT #5 INVENTORY_END_OBSERVED: totalRows=1, count=2, lastRowColumns=" + (scenario == "wrong-tail" ? 1 : 2));
        bool filtered = scenario == "filtered";
        if (filtered) lines.Add("[2026-12-21T00:00:01Z] EVENT #6 ITEM_FILTERED: logicalRow=1, column=2, rarity=B");
        else
        {
            lines.Add("[2026-12-21T00:00:01Z] EVENT #6 ITEM_TARGET_VERIFICATION: index=2, kind=ChangedText");
            if (scenario != "missing-cell")
                lines.Add("[2026-12-21T00:00:01Z] EVENT #7 ITEM_POSITION_VERIFIED: index=2, logicalRow=1, column=" + (scenario == "repeated-cell" ? 1 : 2));
        }
        var count = filtered ? 1 : 2;
        lines.Add($"[2026-12-21T00:00:02Z] End: overlap-signature-page completed. visited=2, expectedInventory=2, queued={count}, completed={count}, failed=0.");
        lines.Add($"[2026-12-21T00:00:03Z] EVENT #8 SCAN_TERMINAL: visited=2, queued={count}, completed={count}, failed=0, partial=False, terminationCode=, exportFile=export.json");
        File.WriteAllLines(Path.Combine(dir,"scan.log"),lines);
        var other = SampleDisc(2);
        other.Name = "自由蓝调";
        ScanCheckpoint.SaveAtomic(Path.Combine(dir,"export.json"), filtered ? [SampleDisc(1)] : [SampleDisc(1),other]);
        using var sink = new StringWriter();
        var original = Console.Out;
        try
        {
            Console.SetOut(sink);
            AssertEqual(scenario is "valid" or "filtered" ? 0 : 1, ScanBenchmark.Run(dir,null));
        }
        finally { Console.SetOut(original); }
    }

    private static void CheckBenchmark(string dir, string defect)
    {
        var level = defect is "non15" or "broken";
        var lines = new List<string> {
            "[2026-12-21T00:00:00Z] Start scan. MaxItems=0, OcrWorkers=1, OcrBatchSize=1, OcrQueueCapacity=4, OcrIntraOpThreads=1, StopAtNonLevel15=" + level,
            "[2026-12-21T00:00:00Z] Traversal: overlap-signature-page. totalRows=2",
            "[2026-12-21T00:00:01Z] EVENT #1 OVERLAP_ROW_SCANNED: logicalRow=1, scannedRows=1/2",
            "[2026-12-21T00:00:02Z] EVENT #2 OVERLAP_ROW_SCANNED: logicalRow=" + (defect == "row" ? 1 : 2) + ", scannedRows=2/2",
            "[2026-12-21T00:00:03Z] End: overlap-signature-page completed. visited=2, expectedInventory=2, queued=2, completed=2, failed=0.",
            "[2026-12-21T00:00:04Z] EVENT #3 SCAN_TERMINAL: visited=2, queued=2, completed=" + (level
                ? "1, failed=0, partial=True, terminationCode=non_level_15_stop, exportFile=export.partial.json"
                : "2, failed=0, partial=False, terminationCode=, exportFile=export.json")
        };
        File.WriteAllLines(Path.Combine(dir, "scan.log"), lines);
        if (level)
        {
            File.WriteAllText(Path.Combine(dir, "0002.non15.txt"), "level=12");
            if (defect == "broken") File.WriteAllText(Path.Combine(dir,"export.partial.json"), "[{");
        }
        else
        {
            var other = SampleDisc(defect == "index" ? 1 : 2);
            other.Name = "自由蓝调";
            ScanCheckpoint.SaveAtomic(Path.Combine(dir, defect == "file" ? "export.partial.json" : "export.json"), [SampleDisc(1), other]);
        }
        var original = Console.Out;
        using var sink = new StringWriter();
        try { Console.SetOut(sink); AssertEqual(defect == "control" ? 0 : 1, ScanBenchmark.Run(dir, null)); }
        finally { Console.SetOut(original); }
    }
}
