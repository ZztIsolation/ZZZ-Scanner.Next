using System.Drawing;

namespace ZZZScannerNext.Scanning;

public sealed partial class ScanController
{
    internal static bool IsConfirmedPair(int? confirmed, int? logicalRow, int visualRow, int column, int columns) =>
        confirmed == 2 && logicalRow == 1 && visualRow == 1 && column == 1 && columns == 2;

    private static async Task ConfirmDirectSelectionAsync(IPanelWindow window, ScanProfile profile, int column,
        int epoch, CancellationToken token, bool allowRestart = false)
    {
        await ConfirmSelectionAsync(window, profile, new(1, column), epoch, token, allowRestart);
    }

    private static async Task ConfirmSelectionAsync(IPanelWindow window, ScanProfile profile,
        SelectionGridCell cell, int epoch, CancellationToken token, bool allowRestart = false)
    {
        var grid = window.ToScreenRectangle(profile.Rectangle("listGridRect"));
        var rects = BuildVisualRowSignatureRects(grid, profile.VisibleRows);
        window.MoveCursor(ListNeutralPoint(window, grid));
        var gate = new SelectionAnchorBaselineGate(cell);
        ViewportSignatures? prior = null;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            await window.DelayAsync(65, token);
            var frame = CaptureViewportSignatures(window, grid, rects, profile, staticSample: true);
            if (epoch != window.CaptureGeneration)
            {
                if (!allowRestart) throw new StalePanelException("确认选中位置时截图环境变化。");
                epoch = window.CaptureGeneration;
                gate = new SelectionAnchorBaselineGate(cell);
                prior = null;
            }
            if (!FrameFreshness.IsDistinctNewFrame(frame.IsNewFrame, frame.FrameSequence, prior?.FrameSequence ?? -1))
                continue;
            if (gate.Observe(frame.Anchor, prior is { } last && SameViewport(last.Rows, frame.Rows)))
                return;
            prior = frame;
        }
        throw new StalePanelException($"无法确认第 {cell.Row} 行第 {cell.Column} 格的选中位置。");
    }

    internal static async Task<FirstPairBootstrapResult> CaptureConfirmedPairAsync(IPanelWindow window,
        ScanProfile profile, Rectangle panelRect, IReadOnlyList<Rectangle> rois, Point statOffset,
        Rectangle change, ScanRuntimeState runtime, ScanLog log, Point first, Point second, CancellationToken token)
    {
        return await CapturePairVisitsAsync(new(window, profile, panelRect, rois, statOffset, change, runtime, log),
            new(first, new(1, 1)), new(second, new(1, 2)), 1, true, token);
    }

    private static async Task<FirstPairBootstrapResult> CapturePairVisitsAsync(PanelContext context,
        PanelLocation left, PanelLocation right, int? logicalRow, bool shortInventory, CancellationToken token)
    {
        var window = context.Window;
        var log = context.Log;
        int epoch = window.CaptureGeneration;
        PanelSnapshot? previousLeft = null, previousRight = null;
        for (int round = 1; round <= 3; round++)
        {
            int wait = round == 1 ? DetailGraceMs : ExtendedDetailGraceMs;
            PanelCapture? a = null, b = null;
            try
            {
                a = await VisitPanelAsync(context, left, epoch, token, graceMs: wait);
                b = await VisitPanelAsync(context, right, epoch, token, graceMs: wait);
                if (shortInventory)
                {
                    foreach (int column in new[] { 1, 2 })
                        log.WriteEvent("PAIR_SELECTION_CONFIRMED", $"column={column}, generation={epoch}, stableFrames=2");
                }
                RequireSession(window, epoch);
                log.WriteEvent("PAIR_VISIT", $"round={round}, generation={epoch}, left={left.Cell}, right={right.Cell}");
                if (previousLeft?.Matches(a) == true && previousRight?.Matches(b) == true)
                {
                    if (shortInventory)
                    {
                        log.WriteEvent("PAIR_DETAILS_CONFIRMED", $"generation={epoch}, rounds={round}, identical={SameVisit(a, b)}");
                    }
                    else
                    {
                        foreach (var point in new[] { left, right })
                            log.WriteEvent("PANEL_RETURN_CONFIRMED",
                                $"logicalRow={logicalRow}, column={point.Cell.Column}, generation={epoch}, method=pair_revisit");
                    }
                    a.ConfirmRoundTrip();
                    b.ConfirmRoundTrip();
                    var result = new FirstPairBootstrapResult(a, b, b.ProbeSignatures, "second");
                    a = b = null;
                    return result;
                }
                previousLeft = new(a);
                previousRight = new(b);
            }
            finally
            {
                a?.Dispose();
                b?.Dispose();
            }
        }
        throw new StalePanelException("两次回访仍无法确认首对驱动盘的详情。");
    }
}
