using System.Drawing;
using System.Drawing.Imaging;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Rc32DTests()
    {
        foreach (int y in new[] { -2160, -1080, -620, -601, -600, -610, 0, 1080 })
            yield return ($"RC3.2-D scrollbar origin {y}", () => CheckThumbCoordinates(y));
        foreach (int n in new[] { 1, 2, 9, 18, 27, 36, 981, 988 })
            yield return ($"RC3.2-D exact item limit {n}", () => CheckLimit(n));
        yield return ("RC3.2-D do not reinterpret displaced grid as count correction", CheckContinuity);
        yield return ("RC3.2-D dark and bright empty marks", CheckEmptyMark);
        yield return ("RC3.2-D 541 stalled release cannot pass on border alone", CheckLateAlignment);
        if (Environment.GetEnvironmentVariable("ZZZ_SCANNER_RC2_TAIL") is { Length: > 0 } path)
            foreach (int lift in new[] { 0, 30, 31, 44, 65 })
                yield return ($"RC3.2-D tail brightness +{lift}", () => CheckBrightTail(path, lift));
    }

    private static Task CheckThumbCoordinates(int y)
    {
        var bounds = new Rectangle(-174, y, 5, 672);
        using var image = new BitmapCapturedFrame(new Bitmap(5, 672), "test", true, 92);
        using var bmp = new Bitmap(5, 672);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Black);
            g.FillRectangle(Brushes.Red, 0, 7, 1, 4);
            g.FillRectangle(Brushes.Red, 1, 600, 3, 21);
        }
        using var frame = new BitmapCapturedFrame(new Bitmap(bmp), "test", true, 91);
        var found = ScanController.ReadScrollbarThumb(frame, bounds, Color.Red, 0, true);
        AssertTrue(found.Found && found.StartY == y + 600 && found.EndY == y + 620);
        AssertEqual(y + 610, found.CenterY);
        AssertEqual(-172, found.CenterX);
        AssertEqual(91L, found.FrameSequence);
        AssertTrue(!ScanController.ReadScrollbarThumb(image, bounds, Color.Red, 0, true).Found);
        return Task.CompletedTask;
    }

    private static Task CheckLimit(int limit)
    {
        AssertTrue(!ScanController.ReachedItemLimit(0, limit));
        AssertTrue(!ScanController.ReachedItemLimit(limit, limit - 1));
        AssertTrue(ScanController.ReachedItemLimit(limit, limit));
        AssertTrue(ScanController.ReachedItemLimit(limit, limit + 1));
        var outcome = ScanOutcome.Decide(null, false, true, false, limit, limit, 0, limit);
        AssertTrue(outcome.TaskComplete && !outcome.InventoryComplete);
        return Task.CompletedTask;
    }

    private static Task CheckLateAlignment()
    {
        // 20:25:47.853 at row 58, the game paused one pixel short.
        AssertTrue(!ScanController.ViewportContinuity.RowAligned(45, 5, 6));
        AssertTrue(!ScanController.ViewportContinuity.RowAligned(46, 5, 6));
        AssertTrue(ScanController.ViewportContinuity.RowAligned(5, 6, 6));
        AssertTrue(!ScanController.ViewportContinuity.RowAligned(5, 11, 6));
        AssertTrue(ScanController.ViewportContinuity.RowAligned(9, 4, 0));
        // End-of-list no-movement tick, then the late-landing counterexamples.
        AssertTrue(ScanController.ViewportContinuity.StationaryRows([4, 8, 14, 4], true));
        AssertTrue(!ScanController.ViewportContinuity.StationaryRows([4, 8, 14, 4], false));
        AssertTrue(!ScanController.ViewportContinuity.StationaryRows([60, 55, 63, 49], true));
        AssertTrue(!ScanController.ViewportContinuity.StationaryRows([58, 57, 57, 47], true));
        return Task.CompletedTask;
    }

    private static Task CheckContinuity()
    {
        static RowVisualSignature Row(int n) => new((ulong)n,
            Enumerable.Range(0, 64).Select(i => (short)(i % 2 == 0 ? n * 35 : -n * 35)).ToArray());
        RowVisualSignature[] top = [Row(1), Row(2), Row(3), Row(4)];
        RowVisualSignature[] moved = [Row(2), Row(3), Row(4), Row(5)];
        var track = new ScanController.ScrollbarThumbProbe(true, -700, -680, 0, -690);
        bool Accept(int logicalRow, RowVisualSignature[] rows, int delta) =>
            ScanController.ViewportContinuity.Matches(1, logicalRow, top, rows, track,
                track with { StartY = track.StartY + delta, EndY = track.EndY + delta });
        AssertTrue(Accept(1, top, 0) && Accept(1, top, 1));
        AssertTrue(!Accept(1, top, 6) && !Accept(1, moved, 0) && !Accept(1, moved, 6));
        AssertTrue(!Accept(2, top, 0));
        AssertTrue(!Accept(1, [new(top[0].Hash, []), .. top.Skip(1)], 0));
        AssertTrue(!Accept(1, [new(top[0].Hash, new short[192]), .. top.Skip(1)], 0));
        AssertTrue(!ScanController.ViewportContinuity.ThumbMatches(track, default));
        var texture = Enumerable.Range(0, 192).Select(i => (short)((i * 43 % 131) - 64)).ToArray();
        var medianShift = texture.Select((v,i) => (short)(i < 15 ? v + 80 : v + 24)).ToArray();
        AssertTrue(ScanController.ViewportContinuity.StationaryDistance(new(1, texture), new(2, medianShift)) == 0);
        var displaced = texture.Reverse().ToArray();
        AssertTrue(ScanController.ViewportContinuity.StationaryDistance(new(1, texture), new(2, displaced)) > 6);
        return Task.CompletedTask;
    }

    private static Task CheckEmptyMark()
    {
        foreach (int level in new[] { 0, 31, 64, 96, 140 })
        {
            using var bmp = new Bitmap(140, 140);
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.FromArgb(level, level, level));
            var c = level + 37;
            using var pen = new Pen(Color.FromArgb(c, c, c), 9);
            var center = new Point(70, 70);
            AssertTrue(!ObservedInventory.IsEmptyTile(bmp, center, 1));
            g.DrawLine(pen, 35, 35, 105, 105);
            AssertTrue(!ObservedInventory.IsEmptyTile(bmp, center, 1));
            g.DrawLine(pen, 105, 35, 35, 105);
            AssertTrue(ObservedInventory.IsEmptyTile(bmp, center, 1));
        }
        return Task.CompletedTask;
    }

    private static Task CheckBrightTail(string path, int lift)
    {
        using var source = new Bitmap(path);
        using var grid = new Bitmap(source.Width, source.Height);
        using (var g = Graphics.FromImage(grid))
        using (var attrs = new ImageAttributes())
        {
            float shift = lift / 255f;
            attrs.SetColorMatrix(new ColorMatrix { Matrix40 = shift, Matrix41 = shift, Matrix42 = shift });
            g.DrawImage(source, new Rectangle(Point.Empty, grid.Size), 0, 0, grid.Width, grid.Height, GraphicsUnit.Pixel, attrs);
        }
        var profile = ScanProfileFile.Load().ResolveRequired(ScanOptions.FastProfileName);
        var client = new Rectangle(-1920, -1080, 1920, 1080);
        var region = new Rectangle(client.X + 96, client.Y + 208, 1216, 684);
        AssertEqual(7, ScanController.ReadVisiblePrefix(grid, client, region, profile, 4) ?? -1);
        AssertEqual(34, ScanController.ReadVisiblePrefix(grid, client, region, profile, 1) ?? -1);
        return Task.CompletedTask;
    }
}
