using System.Drawing;
using System.Drawing.Imaging;
using ZZZScannerNext.Scanning;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Core;
using ZZZScannerNext.Ocr;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Rc2Tests()
    {
        yield return ("RC2 batch inference isolates rejected item", TestIsolatedBatch);
        yield return ("RC2 real mixed OCR batch with damaged middle ROI", TestMixedOcrImages);
        yield return ("RC2 cancellation and sink errors never replay", TestOcrSink);
        yield return ("RC2 exact selection edge pixels and quartile", TestSelectionParity);
        yield return ("RC2 unknown total requires a contiguous tail", TestObservedTail);
        yield return ("RC2 ambiguous end never commits a full scan", TestObservedEnd);
        yield return ("RC2 track end springback after 981 items", TestEndSpringback);
        yield return ("RC2 empty cross differs from a dark screenshot", TestEmptyCross);
        if (Environment.GetEnvironmentVariable("ZZZ_SCANNER_RC2_TAIL") is { Length: > 0 } tail)
            yield return ("RC2 native final row with seven cards", () => TestTailImage(tail));
        yield return ("RC2 measured scrollbar travel resets on fallback", TestMeasuredPitch);
        yield return ("RC2 unknown total 988 item traversal", TestUnknownTraversal);
    }

    private static Task TestIsolatedBatch()
    {
        foreach (var batchFailure in new[] { true, false })
        {
            var results = new List<int>();
            var retries = new List<int>();
            var count = IsolatedOcr.Run<int[], int>(4,
                () => batchFailure ? throw new InvalidDataException() : [1, 2, 3, 4],
                (items, i) => i == 1 ? throw new InvalidDataException() : items[i],
                (i, _) => { retries.Add(i); return i == 1 ? -2 : i + 1; },
                results.Add, () => false);
            AssertEqual(batchFailure ? 4 : 1, count);
            AssertTrue(retries.SequenceEqual(batchFailure ? [0, 1, 2, 3] : new[] { 1 }));
            AssertTrue(results.SequenceEqual([1, -2, 3, 4]));
        }
        return Task.CompletedTask;
    }

    private static Task TestMixedOcrImages()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ocr-equivalence.png.b64");
        using var stream = new MemoryStream(Convert.FromBase64String(File.ReadAllText(path)));
        using var image = new Bitmap(stream);
        Rectangle[] good = [new(0, 0, 225, 40), new(0, 40, 135, 30), new(0, 70, 302, 41),
            new(0, 111, 100, 41), new(0, 152, 302, 41), new(0, 193, 100, 41)];
        var bad = good.ToArray();
        bad[1] = new Rectangle(-1, 40, 135, 30);
        PaddleOcrRecognizer.OcrBatchInput[] inputs = [new(image, good), new(image, bad), new(image, good)];
        using var recognizer = new PaddleOcrRecognizer(AppPaths.ModelFile, AppPaths.CharacterDictFile, 1);
        var cleaner = new DriveDiscCleaner(WikiData.Load());
        var received = new List<DriveDiscExport?>();
        var retryCount = IsolatedOcr.Run<PaddleOcrRecognizer.OcrBatchRecognition, DriveDiscExport?>(
            inputs.Length, () => recognizer.RecognizeBatchDetailed(inputs),
            (batch, index) => cleaner.Clean(index + 1, "S", batch.Results[index]),
            (index, _) =>
            {
                try { return cleaner.Clean(index + 1, "S", recognizer.Recognize(image, inputs[index].Rois)); }
                catch (ArgumentOutOfRangeException) when (index == 1) { return null; }
            }, received.Add, () => false);
        AssertEqual(3, retryCount);
        AssertEqual(3, received.Count);
        AssertEqual(1, received[0]!.Index);
        AssertTrue(received[1] is null);
        AssertEqual(3, received[2]!.Index);
        AssertEqual("呼啸沙龙", received[2]!.Name);
        AssertEqual(received[0]!.RawOcr, received[2]!.RawOcr);
        return WithRc21Dir(dir => CommitMixedOcr(dir, received));
    }

    private static Task TestOcrSink()
    {
        var published = new List<int>();
        var retries = 0;
        int Retry(int i, Exception ex) { retries++; return i; }
        AssertThrows<IOException>(() => IsolatedOcr.Run<int[], int>(3, () => [1, 2, 3],
            (a, i) => a[i], Retry, i => { if (i == 2) throw new IOException(); published.Add(i); }, () => false));
        AssertTrue(published.SequenceEqual([1]));
        AssertThrows<OperationCanceledException>(() => IsolatedOcr.Run<int[], int>(3,
            () => throw new OperationCanceledException(), (a, i) => a[i], Retry, published.Add, () => false));
        IsolatedOcr.Run<int[], int>(3, () => [2, 3, 4], (a, i) => a[i], Retry, published.Add, () => published.Count >= 2);
        AssertEqual(0, retries);
        AssertTrue(published.SequenceEqual([1, 2]));
        return Task.CompletedTask;
    }

    private static Task TestSelectionParity()
    {
        foreach (var size in new[] { new Size(1, 1), new Size(144, 168), new Size(83, 97), new Size(36, 25) })
        {
            using var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
            var legacy = new List<int>();
            for (var y = 0; y < size.Height; y += 2)
            for (var x = 0; x < size.Width; x += 2)
            {
                var color = Color.FromArgb((x + y) % 256, x, y, (x * y) % 256);
                bitmap.SetPixel(x, y, color);
                var bandX = Math.Min(24, Math.Max(1, size.Width / 3));
                var bandY = Math.Min(24, Math.Max(1, size.Height / 3));
                if (x >= bandX && x < size.Width - bandX && y >= bandY && y < size.Height - bandY) continue;
                var c = bitmap.GetPixel(x, y);
                legacy.Add((c.R * 299 + c.G * 587 + c.B * 114) / 1000);
                legacy.Add(Math.Max(0, (c.R + c.G) / 2 - c.B));
            }
            var samples = SelectionVisualProbe.CreateSamples(bitmap);
            AssertTrue(samples.SequenceEqual(legacy));
            var other = samples.Reverse().ToArray();
            var largest = samples.Zip(other, (a, b) => Math.Abs(a - b)).OrderDescending().Take(Math.Max(1, samples.Length / 4));
            AssertEqual((int)largest.Average(), SelectionVisualProbe.MeasureLocalizedMovement(samples, other));
        }
        return Task.CompletedTask;
    }

    private static Task TestObservedTail()
    {
        AssertEqual(7, ObservedInventory.CountPrefix([true,true,true,true,true,true,true,false,false])!.Value);
        AssertEqual(9, ObservedInventory.CountPrefix(Enumerable.Repeat(true, 9).ToArray())!.Value);
        AssertTrue(ObservedInventory.CountPrefix([false, false]) is null);
        AssertTrue(ObservedInventory.CountPrefix([true, false, true]) is null);
        AssertTrue(ObservedInventory.CountPrefix([false, true, true]) is null);
        return Task.CompletedTask;
    }

    private static Task TestObservedEnd()
    {
        AssertTrue(ObservedInventory.AtTrackEnd(true, 842, 862, 862));
        AssertTrue(!ObservedInventory.AtTrackEnd(true, 836, 857, 862));
        AssertTrue(!ObservedInventory.AtTrackEnd(false, 842, 862, 862));
        AssertTrue(!ObservedInventory.AtTrackEnd(true, 862, 862, 862));
        AssertTrue(ObservedInventory.ConfirmEnd(true, 0, 2, 2, 2, false));
        AssertTrue(!ObservedInventory.ConfirmEnd(false, 0, 2, 2, 2, false));
        AssertTrue(!ObservedInventory.ConfirmEnd(true, 1, 2, 2, 2, false));
        AssertTrue(!ObservedInventory.ConfirmEnd(true, 0, 2, 1, 2, false));
        AssertTrue(!ObservedInventory.ConfirmEnd(true, 0, 1, 2, 2, false));
        AssertTrue(!ObservedInventory.ConfirmEnd(true, 0, 2, 2, 2, true));
        return Task.CompletedTask;
    }

    private static async Task TestEndSpringback()
    {
        // Initial frame changes from the first masked run at top 107.
        int[] distances = [57, 49, 41, 43, 38, 11, 17, 10, 8, 6, 5, 4, 2, 0];
        foreach (var atEnd in new[] { false, true })
        {
            var ticks = 0;
            var sample = 0;
            long now = 0;
            var result = await RowScrollCoordinator.RunAsync(atEnd ? 1 : 2, ScrollAcceptMode.Safe, 10,
                (_, _) => { ticks++; return Task.CompletedTask; },
                (_, _, _, _) =>
                {
                    now += 25;
                    var distance = distances[Math.Min(sample++, distances.Length - 1)];
                    var row = RowAdvanceEvaluator.Evaluate(5, 10, 13, distance > 4 ? 41 : 5)
                        with { Decision = distance > 4 ? RowAdvanceDecision.Ambiguous : RowAdvanceDecision.NoMove };
                    return Task.FromResult(new RowScrollObservation(row, distance, 0, 0));
                }, null, CancellationToken.None, 500, 300, 1400, () => now, atEnd);
            AssertEqual(1, ticks);
            AssertEqual(atEnd ? RowScrollCoordinatorOutcome.NoMovementStop : RowScrollCoordinatorOutcome.AmbiguousStop, result.Outcome);
        }
    }

    private static Task TestEmptyCross()
    {
        using var grid = new Bitmap(140, 140);
        using var g = Graphics.FromImage(grid);
        g.Clear(Color.Black);
        AssertTrue(!ObservedInventory.IsEmptyTile(grid, new Point(70, 70), 1));
        using var pen = new Pen(Color.FromArgb(38, 38, 38), 9);
        g.DrawLine(pen, 35, 35, 105, 105);
        g.DrawLine(pen, 105, 35, 35, 105);
        AssertTrue(ObservedInventory.IsEmptyTile(grid, new Point(70, 66), 1));
        return Task.CompletedTask;
    }

    private static Task TestTailImage(string path)
    {
        using var grid = new Bitmap(path);
        var profile = ScanProfileFile.Load().ResolveRequired(ScanOptions.FastProfileName);
        foreach (var origin in new[] { Point.Empty, new Point(-1920, 36) })
        {
            var bounds = new Rectangle(origin, new Size(1920, 1080));
            var region = new Rectangle(origin.X + 96, origin.Y + 208, 1216, 684);
            AssertEqual(7, ScanController.ReadVisiblePrefix(grid, bounds, region, profile, 4)!.Value);
            AssertEqual(34, ScanController.ReadVisiblePrefix(grid, bounds, region, profile, 1)!.Value);
        }
        return Task.CompletedTask;
    }

    private static Task TestMeasuredPitch()
    {
        var policy = new ScrollRecovery();
        policy.SettleBudget(1);
        foreach (var pixels in new[] { 5,6,5,6 }) policy.RecordPitch(1, pixels);
        AssertEqual(0d, policy.ObservedPitch(1));
        policy.RecordPitch(1, 6);
        AssertEqual(5.6d, Math.Round(policy.ObservedPitch(1), 6));
        policy.RecordPitch(1, 32);
        AssertEqual(5.6d, Math.Round(policy.ObservedPitch(1), 6));
        policy.SettleBudget(2);
        AssertEqual(0d, policy.ObservedPitch(2));
        return Task.CompletedTask;
    }

    private static Task TestUnknownTraversal()
    {
        var visited = new HashSet<int>();
        for (var top = 1; top <= 107; top++)
            foreach (var row in ScanController.BuildOverlapScanCandidates(top, 1109, 1112, 4, visited))
                AssertTrue(visited.Add(row.LogicalRow));
        AssertTrue(ObservedInventory.HasPrefix(visited, 107, 9, 981));
        AssertTrue(!ObservedInventory.HasPrefix(visited, 107, 9, 980));
        var next = ScanController.BuildOverlapScanCandidates(107, 107, 110, 4, visited).Single();
        AssertEqual(110, next.LogicalRow);
        AssertEqual(4, next.VisualRow);
        visited.Remove(3);
        AssertTrue(!ObservedInventory.HasPrefix(visited, 107, 9, 981));
        return Task.CompletedTask;
    }
}
