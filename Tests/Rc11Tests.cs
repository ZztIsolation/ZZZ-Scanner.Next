using System.Drawing;
using System.Text.Json;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Rc11Tests()
    {
        yield return ("RC1.1 verified journal, torn tail and atomic snapshots", TestCheckpoint);
        yield return ("RC1.1 recover after journal write failure", TestJournalFailure);
        yield return ("RC1.1 replay 711 delayed motion", ReplayDelayedWheel);
        yield return ("RC1.1 frozen screen never authorizes input", TestFrozenWheel);
        yield return ("RC1.1 verified overshoot and next unvisited row", TestOvershoot);
        yield return ("RC1.1 row signatures from settled frame", TestSettledFrame);
        yield return ("RC1.1 bitmap probe equals clipped RGB reference", TestBitmapProbe);
        yield return ("RC1.1 recalibration reuses active DXGI session", TestRecalibration);
        yield return ("RC1.1 interrupted export cannot pass", TestMissingExport);
    }

    private static DriveDiscExport SampleDisc(int index) => new()
    {
        Index = index, Name = "啄木鸟电音", Rarity = "S", Level = 15, MaxLevel = 15,
        Slot = 1, MainStat = new() { ["生命值"] = 2200 },
        SubStats = [new() { ["暴击率"] = "2.4%" }]
    };

    private static Task TestCheckpoint()
    {
        var dir = Directory.CreateTempSubdirectory("rc11-").FullName;
        try
        {
            var saved = new List<DriveDiscExport>();
            using (var writer = new ScanCheckpoint(dir, (_, _) => { }))
            {
                for (var i = 1; i <= 27; i++)
                {
                    if (i == 8) continue; // Failed OCR is not a verified disc.
                    saved.Add(SampleDisc(i));
                    writer.Commit(saved[^1], saved);
                }
                var checkpoint = File.ReadAllText(Path.Combine(dir, ScanCheckpoint.SnapshotName));
                AssertEqual(25, JsonDocument.Parse(checkpoint).RootElement.GetArrayLength());
                AssertThrows<IOException>(() => ScanCheckpoint.Recover(dir));
            }
            var journal = Path.Combine(dir, ScanCheckpoint.JournalName);
            File.AppendAllText(journal, "{\"序号\":28");
            var path = ScanCheckpoint.Recover(dir);
            var recovered = File.ReadAllText(path);
            AssertEqual(JsonSerializer.Serialize(saved, ZZZScannerNext.Core.JsonDefaults.Write), recovered);
            AssertThrows<IOException>(() => ScanCheckpoint.Recover(dir));
            AssertEqual(recovered, File.ReadAllText(path));
            File.AppendAllText(journal, "\n");
            AssertThrows<JsonException>(() => ScanCheckpoint.ReadJournal(dir));
            File.WriteAllLines(journal, [File.ReadLines(journal).First(), File.ReadLines(journal).First()]);
            AssertThrows<InvalidDataException>(() => ScanCheckpoint.ReadJournal(dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
        return Task.CompletedTask;
    }

    private static Task TestJournalFailure()
    {
        var dir = Directory.CreateTempSubdirectory("rc11-").FullName;
        try
        {
            var records = new List<string>();
            File.WriteAllText(Path.Combine(dir, ScanCheckpoint.JournalName), "existing");
            using var checkpoint = new ScanCheckpoint(dir, (kind, _) => records.Add(kind));
            var item = SampleDisc(1);
            checkpoint.Commit(item, [item]);
            AssertTrue(records.Contains("SCAN_JOURNAL_ERROR"));
            AssertTrue(File.Exists(Path.Combine(dir, ScanCheckpoint.SnapshotName)));
            AssertEqual("existing", File.ReadAllText(Path.Combine(dir, ScanCheckpoint.JournalName)));
        }
        finally { Directory.Delete(dir, true); }
        return Task.CompletedTask;
    }

    private static async Task ReplayDelayedWheel()
    {
        // Observations 18-43 include the historical second input. They cannot prove
        // how the game would have moved without that input. Replay that prefix
        // separately with a synthetic late one-row response.
        var trace = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "rc11-711.csv"))
            .Skip(1).Select(row => row.Split(',')).ToArray();
        AssertEqual(43, trace.Length);
        foreach (var useRecordedMotion in new[] { false, true })
        {
            var ticks = 0;
            var i = 0;
            long now = 0;
            var result = await RowScrollCoordinator.RunAsync(2, ScrollAcceptMode.Safe, 10,
                (_, _) => { ticks++; return Task.CompletedTask; },
                (_, _, _, _) =>
                {
                    var row = trace[i++];
                    now = int.Parse(row[0]);
                    if (!useRecordedMotion && now >= 997)
                        return Task.FromResult(new RowScrollObservation(RowAdvanceEvaluator.Evaluate(60, 2, 80, 60), 0, 6, 1));
                    var decision = Enum.Parse<RowAdvanceDecision>(row[3]);
                    int? shift = int.TryParse(row[6], out var anchor) ? 3 - anchor : null;
                    var evidence = RowAdvanceEvaluator.Evaluate(2, 70, 80, int.Parse(row[4]))
                        with { Decision = decision, Strong = decision != RowAdvanceDecision.Ambiguous };
                    return Task.FromResult(new RowScrollObservation(evidence, int.Parse(row[5]), shift == 0 ? 0 : null, shift));
                }, null, CancellationToken.None, 503, 300, ScrollRecovery.QuietWindow(true), () => now);
            AssertEqual(1, ticks);
            AssertEqual(useRecordedMotion ? RowAdvanceDecision.TwoRows : RowAdvanceDecision.OneRow, result.Evidence.Decision);
            if (useRecordedMotion)
            {
                AssertEqual(42, i);
                AssertEqual("Release", trace[i][2]);
                AssertEqual("1", trace[i][6]);
                AssertEqual("0", trace[i][5]);
            }
        }
    }

    private static async Task TestFrozenWheel()
    {
        foreach (var gdi in new[] { true, false })
        foreach (var responsive in new[] { true, false })
        {
            long clock = 0;
            var ticks = 0;
            var result = await RowScrollCoordinator.RunAsync(2, ScrollAcceptMode.Safe, 10,
                (_, _) =>
                {
                    if (++ticks == 2) AssertTrue(clock >= ScrollRecovery.QuietWindow(gdi));
                    return Task.CompletedTask;
                },
                (_, _, _, _) =>
                {
                    clock += 30;
                    return Task.FromResult(ticks == 2
                        ? new RowScrollObservation(RowAdvanceEvaluator.Evaluate(70, 1, 60, 60), 0, 5, 1)
                        : new RowScrollObservation(RowAdvanceEvaluator.Evaluate(1, 60, 70, 1), responsive ? 1 : 0, 0, 0));
                }, null, CancellationToken.None, 500, 300, ScrollRecovery.QuietWindow(gdi), () => clock);
            AssertEqual(responsive ? 2 : 1, ticks);
            AssertEqual(responsive, result.Accepted);
        }
    }

    private static Task TestOvershoot()
    {
        var tracker = new OvershootRecovery();
        var start = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 3, 9, 100, 0, [], 0);
        var end = start with { Row = 1 };
        RowVisualSignature Row(short value) => new((ulong)value, [value, value]);
        RowVisualSignature[] before = [Row(10), Row(90), Row(210), Row(110)];
        RowVisualSignature[] after = [before[2], before[3], Row(0), Row(20)];
        var evidence = RowAdvanceEvaluator.Evaluate(80, 70, 3, 60);
        bool Sample(int delta = 11, bool fresh = true, bool conflict = false) =>
            tracker.Observe(start, end, evidence, before, after, true, fresh, delta, 5.632, conflict);
        AssertTrue(!Sample() && !Sample(fresh: false) && !Sample());
        AssertTrue(!Sample(6) && !Sample() && Sample());
        after[0] = Row(10);
        AssertTrue(!Sample());
        after[0] = before[2];
        AssertTrue(!Sample(conflict: true) && !Sample() && !Sample());
        var read = Enumerable.Range(1, 79).ToHashSet();
        AssertTrue(ScanController.CanRecoverOverlap(read, 77, 107, 110));
        AssertTrue(!ScanController.CanRecoverOverlap(read, 77, 78, 81));
        var rows = ScanController.BuildOverlapScanCandidates(79, 107, 110, 4, read).ToArray();
        AssertEqual(2, rows.Length);
        AssertEqual(80, rows[0].LogicalRow);
        AssertEqual(2, rows[0].VisualRow);
        AssertEqual(81, rows[1].LogicalRow);
        read.Remove(78);
        AssertTrue(!ScanController.CanRecoverOverlap(read, 77, 107, 110));
        var traversal = new VerifiedInventoryTraversal(9);
        for (var i = 1; i < 77; i++) traversal.Advance(i, 1, true);
        traversal.RecoverTwoRows(77);
        AssertEqual(new VerifiedInventoryPosition(80, 1), traversal.Capture(80, 2, 1)!.Value);
        return Task.CompletedTask;
    }

    private static Task TestSettledFrame()
    {
        using var image = new Bitmap(80, 80);
        using (var g = Graphics.FromImage(image)) g.FillRectangle(Brushes.White, 20, 5, 22, 17);
        using var frame = new BitmapCapturedFrame(image, "test");
        var row = ScanController.ReadRowSignatures(frame, new Rectangle(-50, 5, 80, 80), [new Rectangle(-50, 5, 80, 40)]);
        AssertEqual(0, RowVisualSignatureExtractor.Distance(row[0], RowVisualSignatureExtractor.Create(image, new Rectangle(0, 0, 80, 40))));
        return Task.CompletedTask;
    }

    private static Task TestBitmapProbe()
    {
        using var bitmap = new Bitmap(123, 57);
        using var reference = new Bitmap(123, 57, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        for (var y = 0; y < 57; y++)
        for (var x = 0; x < 123; x++)
        {
            var color = Color.FromArgb(x + y, x * 2, y * 4, x);
            bitmap.SetPixel(x, y, color);
            reference.SetPixel(x, y, color);
        }
        foreach (var candidate in new[] { new Rectangle(11, 2, 70, 28), new Rectangle(-2, -3, 92, 30),
            new Rectangle(80, 35, 60, 40), new Rectangle(130, 80, 12, 4) })
        {
            var roi = new Rectangle(10, 12, 50, 22);
            var offset = new Point(2, 3);
            AssertEqual(VisualProbeEvaluator.EvaluateRelativeTextRowPresence(reference, roi, candidate, offset),
                VisualProbeEvaluator.EvaluateRelativeTextRowPresence(bitmap, roi, candidate, offset));
        }
        return Task.CompletedTask;
    }

    private static Task TestRecalibration()
    {
        var original = new Rectangle(0, 0, 1920, 1080);
        var moved = new Rectangle(-1920, 0, 1920, 1080);
        AssertTrue(!GameWindow.NeedsCaptureRebuild(original, original, "dxgi"));
        AssertTrue(GameWindow.NeedsCaptureRebuild(original, moved, "dxgi"));
        AssertTrue(!GameWindow.NeedsCaptureRebuild(original, moved, "gdi"));
        return Task.CompletedTask;
    }

    private static Task TestMissingExport()
    {
        var dir = Directory.CreateTempSubdirectory("rc11-").FullName;
        var output = Console.Out;
        try
        {
            File.WriteAllLines(Path.Combine(dir, "scan.log"),
            [
                "[2026-12-21T00:00:00Z] Start scan. MaxItems=0, OcrWorkers=2, OcrBatchSize=1, OcrQueueCapacity=4, OcrIntraOpThreads=1",
                "[2026-12-21T00:00:00Z] Traversal: overlap-signature-page. totalRows=1",
                "[2026-12-21T00:00:01Z] EVENT #1 OVERLAP_ROW_SCANNED: logicalRow=1, scannedRows=1/1",
                "[2026-12-21T00:00:01Z] End: overlap-signature-page completed. visited=1, expectedInventory=1, queued=1, completed=1, failed=0."
            ]);
            using var text = new StringWriter();
            Console.SetOut(text);
            AssertEqual(1, ScanBenchmark.Run(dir, null));
            AssertTrue(text.ToString().Contains("current.traversal_complete=true"));
            AssertTrue(text.ToString().Contains("current.full_scan_complete=false"));
        }
        finally { Console.SetOut(output); Directory.Delete(dir, true); }
        return Task.CompletedTask;
    }
}
