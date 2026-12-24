using System.Drawing;

namespace ZZZScannerNext.Scanning;

internal static class ObservedInventory
{
    // A hole in the middle is uncertain. Only a contiguous prefix may define a tail.
    public static int? CountPrefix(IReadOnlyList<bool> occupied)
    {
        var count = 0;
        for (var i = 0; i < occupied.Count; i++)
        {
            if (!occupied[i]) continue;
            if (count != i) return null;
            count++;
        }
        return count > 0 ? count : null;
    }

    // The empty tile has a low-contrast grey X on black. A plain dark patch
    // (including a failed capture) or a textured card cannot establish an empty slot.
    public static bool IsEmptyTile(Bitmap grid, Point center, double scale)
    {
        int Pixel(int x, int y)
        {
            var color = grid.GetPixel(x, y);
            return Math.Max(color.R, Math.Max(color.G, color.B));
        }
        var step = Math.Max(1, (int)Math.Round(3 * scale));
        var radius = Math.Max(4, (int)Math.Round(32 * scale));
        if (center.X - radius - 2 * step < 0 || center.X + radius + 2 * step >= grid.Width
            || center.Y - radius - 2 * step < 0 || center.Y + radius + 2 * step >= grid.Height) return false;
        for (var dx = -2; dx <= 2; dx++)
        for (var dy = -2; dy <= 2; dy++)
        {
            var x = center.X + dx * step;
            var y = center.Y + dy * step;
            var matches = 0;
            int minBackground = 255, maxBackground = 0;
            foreach (var signX in new[] { -1, 1 })
            foreach (var signY in new[] { -1, 1 })
            for (var i = 2; i <= 4; i++)
            {
                var d = radius * i / 4;
                var stroke = Pixel(x + signX * d, y + signY * d);
                var background = Math.Max(Pixel(x + signX * d, y), Pixel(x, y + signY * d));
                // The X and the surrounding black level move together under
                // a brightness shift. A textured disc does not have a flat surround.
                minBackground = Math.Min(minBackground, background);
                maxBackground = Math.Max(maxBackground, background);
                if (stroke - background is >= 12 and <= 90) matches++;
            }
            if (matches >= 10 && maxBackground - minBackground <= 15) return true;
        }
        return false;
    }

    public static bool HasPrefix(IReadOnlySet<int> scanned, int top, int columns, int visited) =>
        top >= 1 && columns > 0 && scanned.Count == top + 2 && visited == scanned.Count * columns
        && Enumerable.Range(1, scanned.Count).All(scanned.Contains);

    public static bool AtTrackEnd(bool found, int start, int end, int trackEnd) =>
        // On a long list, the penultimate position can be a single pixel from the end.
        found && end - start >= 4 && trackEnd == end;

    public static bool ConfirmEnd(bool atEndBefore, int? shift, int stableAnchor, int stableThumb,
        int required, bool conflict) => atEndBefore && shift == 0 && stableAnchor >= Math.Max(2, required)
        && stableThumb >= 2 && !conflict;
}

public sealed partial class ScanController
{
    private static async Task<int?> TryCountSingleViewportAsync(GameWindow window, ScanProfile profile,
        ScanLog log, CancellationToken token)
    {
        if (CaptureScrollbarThumbProbe(window, profile).Found) return null;
        var count = await ReadVisiblePrefixAsync(window, profile, 1, log, token);
        if (count is not > 0 || CaptureScrollbarThumbProbe(window, profile).Found) return null;
        var full = profile.VisibleRows * profile.VisibleColumns;
        if (count > full - profile.VisibleColumns)
        {
            // A missing thumb may be a failed probe at the bottom of a larger list.
            // Verify both directions without ever clicking the risky fourth row.
            if (!await VerifyShortListAsync(window, profile, count.Value, log, token)) return null;
        }
        log.WriteEvent("INVENTORY_SINGLE_VIEWPORT", $"count={count}");
        return count;
    }

    private static async Task<bool> VerifyShortListAsync(GameWindow window, ScanProfile profile,
        int count, ScanLog log, CancellationToken token)
    {
        var grid = window.ToScreenRectangle(profile.Rectangle("listGridRect"));
        var rows = BuildVisualRowSignatureRects(grid, profile.VisibleRows);
        var neutral = ListNeutralPoint(window, grid);
        var offset = profile.Point("driveDiscOffset");
        var step = profile.Point("driveDiscStep");
        var col = Math.Max(1, profile.VisibleColumns / 2);
        var epoch = window.CaptureGeneration;
        window.LeftClick(window.ToScreenPoint(new PointF(offset.X + col * step.X, offset.Y + 2 * step.Y)));
        window.MoveCursor(neutral);
        await Task.Delay(220, token);
        var baseline = CaptureViewportSignatures(window, grid, rows, profile, col, staticSample: true);
        if (baseline.Anchor is not { Unique: true, Row: 2 } || epoch != window.CaptureGeneration) return false;
        foreach (var delta in new[] { 120, -120 })
        {
            window.MoveCursor(window.ToScreenPoint(profile.Point("listWheelArea")));
            await Task.Delay(50, token);
            if (epoch != window.CaptureGeneration || CaptureScrollbarThumbProbe(window, profile).Found) return false;
            window.MouseWheel(delta);
            await Task.Delay(300, token);
            window.MoveCursor(neutral);
            // Give a delayed response the same quiet window as a normal wheel attempt.
            var start = window.ActiveMilliseconds;
            while (window.ActiveMilliseconds - start < ScrollRecovery.QuietWindow(window.ActiveCaptureMode == "gdi"))
            {
                await Task.Delay(100, token);
                var sample = CaptureViewportSignatures(window, grid, rows, profile, col, staticSample: true);
                if (epoch != window.CaptureGeneration || sample.Anchor is not { Unique: true, Row: 2 }
                    || !SameViewport(baseline.Rows, sample.Rows) || CaptureScrollbarThumbProbe(window, profile).Found)
                    return false;
            }
            log.WriteEvent("SINGLE_VIEWPORT_STATIONARY", $"direction={delta}, count={count}");
        }
        return await ReadVisiblePrefixAsync(window, profile, 1, log, token) == count
            && !CaptureScrollbarThumbProbe(window, profile).Found && epoch == window.CaptureGeneration;
    }

    private static async Task<int?> ReadVisiblePrefixAsync(GameWindow window, ScanProfile profile,
        int firstRow, ScanLog log, CancellationToken token, ViewportContinuity? continuity = null, int logicalTop = 1)
    {
        var grid = window.ToScreenRectangle(profile.Rectangle("listGridRect"));
        window.MoveCursor(ListNeutralPoint(window, grid));
        int? previous = null;
        var matches = 0;
        var generation = window.CaptureGeneration;
        var rects = BuildVisualRowSignatureRects(grid, profile.VisibleRows);
        // Recheck the boundary in a second burst after the transition window.
        // Drop the entire burst on movement or a generation change.
        const int required = 3;
        bool released = false;
        for (var attempt = 0; attempt < 14; attempt++)
        {
            await Task.Delay(released && matches == 0 ? 160 : 65, token);
            using var pixels = new BitmapCapturedFrame(window.Capture(grid), "grid");
            var frame = pixels.BorrowBitmap;
            bool valid = continuity is null ||
                await continuity.CheckAsync(logicalTop, ReadRowSignatures(pixels, grid, rects), "tail_sample", token);
            if (!valid || generation != window.CaptureGeneration)
            {
                generation = window.CaptureGeneration;
                released = false;
                matches = 0;
                previous = null;
                continue;
            }
            var count = ReadVisiblePrefix(frame, window.ClientScreenRect, grid, profile, firstRow);
            if (count != previous || !count.HasValue) released = false;
            matches = count.HasValue && count == previous ? matches + 1 : count.HasValue ? 1 : 0;
            previous = count;
            log.WriteEvent("INVENTORY_GRID_PROBE", $"fromRow={firstRow}, occupied={count}, matches={matches}/{required}");
            if (matches < required) continue;
            if (released) return count;
            released = true;
            matches = 0;
        }
        return null;
    }

    internal static int? ReadVisiblePrefix(Bitmap frame, Rectangle client, Rectangle grid, ScanProfile profile, int firstRow)
    {
        if (frame.Size != grid.Size || firstRow is < 1 or > 4) return null;
        var scale = client.Height / 1080d;
        var offset = profile.Point("driveDiscOffset");
        var step = profile.Point("driveDiscStep");
        var tileOffset = profile.Point("selectionTileCenterOffset");
        var radius = Math.Max(4, (int)Math.Round(36 * scale));
        var occupied = new List<bool>();
        for (var row = firstRow; row <= 4; row++)
        for (var col = 1; col <= profile.VisibleColumns; col++)
        {
            // The click point sits near the lower-right corner. Its colour patch
            // extends past the last column, but the centre of the icon is fully visible.
            var tile = GameWindow.MapToScreenPoint(client, new PointF(offset.X + step.X * col + tileOffset.X,
                offset.Y + step.Y * row + tileOffset.Y), 96);
            tile.Offset(-grid.X, -grid.Y);
            var area = new Rectangle(tile.X - radius, tile.Y - radius, radius * 2 + 1, radius * 2 + 1);
            if (!new Rectangle(Point.Empty, frame.Size).Contains(area)) return null;
            if (ObservedInventory.IsEmptyTile(frame, tile, scale))
            {
                occupied.Add(false);
                continue;
            }
            using var patch = frame.Clone(area, frame.PixelFormat);
            if (!CellObservation.HasCardFeatures(patch)) return null;
            occupied.Add(true);
        }
        // All tiles must carry the empty marker. A dark screenshot failed above.
        if (firstRow == 1 && occupied.Count > 0 && !occupied.Any(x => x)) return 0;
        return ObservedInventory.CountPrefix(occupied);
    }
}
