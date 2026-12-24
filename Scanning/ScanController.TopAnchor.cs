using System.Drawing;

namespace ZZZScannerNext.Scanning;

public sealed partial class ScanController
{
    private static async Task<bool> ConfirmTopWithSelectionAnchorAsync(GameWindow window, ScanProfile profile, ScanLog log, CancellationToken token, ViewportContinuity? continuity)
    {
        var grid = window.ToScreenRectangle(profile.Rectangle("listGridRect"));
        var rects = BuildVisualRowSignatureRects(grid, profile.VisibleRows);
        var neutral = ListNeutralPoint(window, grid);
        var wheel = window.ToScreenPoint(profile.Point("listWheelArea"));
        var topPoint = window.ToScreenPoint(profile.Point("scrollBarTop"));
        var offset = profile.Point("driveDiscOffset");
        var step = profile.Point("driveDiscStep");
        var column = profile.VisibleColumns;
        var alternateTried = false;
        var unchangedInputs = 0;
        var rearm = true;
        var epoch = window.CaptureGeneration;
        for (var input = 1; input <= 6; input++)
        {
            token.ThrowIfCancellationRequested();
            if (rearm)
            {
                window.LeftClick(window.ToScreenPoint(new PointF(offset.X + column * step.X, offset.Y + 2 * step.Y)));
                await Task.Delay(Math.Max(120, profile.ClickDelayMs), token);
                window.MoveCursor(neutral);
                await Task.Delay(80, token);
            }
            var before = CaptureViewportSignatures(window, grid, rects, profile, column, staticSample: true);
            if (epoch != window.CaptureGeneration)
            {
                epoch = window.CaptureGeneration;
                unchangedInputs = 0;
                rearm = true;
                continue;
            }
            if (before.Anchor is not { Unique: true, Row: 2 })
            {
                log.WriteEvent("RESET_TOP_ANCHOR_UNAVAILABLE", $"input={input}, {before.Anchor?.Describe()}");
                if (alternateTried) return false;
                alternateTried = true;
                column = Math.Max(1, profile.VisibleColumns / 2);
                rearm = true;
                unchangedInputs = 0;
                continue;
            }
            window.MoveCursor(wheel);
            await Task.Delay(40, token);
            window.MouseWheel(120);
            await Task.Delay(300, token);
            window.MoveCursor(neutral);
            var previous = before;
            var lastFrameSequence = before.FrameSequence;
            var stable = 0;
            int? lastRow = null;
            var confirmedThisInput = false;
            var freshSamples = 0;
            for (var sample = 1; freshSamples < 12 && sample <= 24; sample++)
            {
                await Task.Delay(Math.Max(15, profile.LoadPollMs), token);
                var after = CaptureViewportSignatures(window, grid, rects, profile, column, staticSample: true);
                if (epoch != window.CaptureGeneration)
                {
                    log.WriteEvent("RESET_TOP_ANCHOR_RESET", $"input={input}, generation={window.CaptureGeneration}");
                    return false;
                }
                if (!FrameFreshness.IsDistinctNewFrame(after.IsNewFrame, after.FrameSequence, lastFrameSequence))
                {
                    continue;
                }

                freshSamples++;
                lastFrameSequence = after.FrameSequence;
                var frameDistance = AnchorRowsDistance(previous.AnchorRows!, after.AnchorRows!);
                var contentDistance = AnchorRowsDistance(before.AnchorRows!, after.AnchorRows!);
                previous = after;
                var observed = after.Anchor!;
                stable = observed.Unique && frameDistance <= RowScrollCoordinator.StableFrameTolerance
                    ? lastRow == observed.Row ? stable + 1 : 1 : 0;
                lastRow = observed.Row;
                if (stable < 2) continue;
                if (observed.Row < 2)
                {
                    log.WriteEvent("RESET_TOP_ANCHOR_CONFLICT", $"input={input}, reason=opposite_direction, {observed.Describe()}");
                    return false;
                }
                var thumb = CaptureScrollbarThumbProbe(window, profile);
                var exactTop = thumb.Found && thumb.StartY == topPoint.Y;
                var topColor = ScrollTopResetCoordinator.IsTopColor(window.GetPixel(topPoint), profile.Color("scrollBar"), profile.ColorTolerance);
                if (epoch != window.CaptureGeneration) return false;
                // A visible thumb away from the top contradicts a matching background pixel.
                var noMove = TopAnchorPolicy.IsNoMovementAtTop(observed.Row!.Value, contentDistance, stable,
                    TopAnchorPolicy.AtTrackStart(thumb, topPoint.Y));
                unchangedInputs = noMove ? unchangedInputs + 1 : 0;
                log.WriteEvent("RESET_TOP_ANCHOR_EVIDENCE", $"input={input}/6, sample={sample}, rowBefore=2, rowAfter={observed.Row}, contentDistance={contentDistance}, stableFrames={stable}, exactThumbTop={exactTop}, topColor={topColor}, unchangedInputs={unchangedInputs}/2");
                if (unchangedInputs >= 2)
                {
                    continuity?.Remember(1, after.Rows, thumb);
                    log.WriteEvent("RESET_TOP_CONFIRMED", $"reason=anchor_no_move_and_track_top, verificationInputs={input}, unchangedInputs={unchangedInputs}");
                    return true;
                }
                rearm = observed.Row != 2;
                confirmedThisInput = true;
                break;
            }
            if (!confirmedThisInput)
            {
                log.WriteEvent("RESET_TOP_ANCHOR_UNSTABLE", $"input={input}, stableFrames={stable}");
                return false;
            }
        }
        return false;
    }

    private static int AnchorRowsDistance(IReadOnlyList<RowVisualSignature> before, IReadOnlyList<RowVisualSignature> after) =>
        before.Count == 0 || before.Count != after.Count ? int.MaxValue
        : (int)before.Select((row, i) => (double)RowVisualSignatureExtractor.Distance(row, after[i])).Average();
}

internal static class TopAnchorPolicy
{
    // A single pixel can represent an entire row in a large inventory.
    internal static bool AtTrackStart(ScanController.ScrollbarThumbProbe thumb, int top) =>
        thumb.Found && thumb.StartY == top && thumb.EndY - thumb.StartY >= 4;

    public static bool IsNoMovementAtTop(int observedRow, int contentDistance, int stableFrames, bool trackAtTop) =>
        observedRow == 2 && contentDistance <= RowAdvanceEvaluator.MovementTolerance && stableFrames >= 2 && trackAtTop;
}
