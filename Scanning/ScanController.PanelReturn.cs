namespace ZZZScannerNext.Scanning;

public sealed partial class ScanController
{
    // Only the unchanged-content and forced revisit paths pay this delay.
    private const int DetailGraceMs = 700;

    private const int ExtendedDetailGraceMs = 1800;

    internal sealed record PanelSnapshot(int Epoch, int Count, ImageSignature[] Probes)
    {
        internal PanelSnapshot(PanelCapture panel) : this(panel.Generation, panel.VisibleRoiCount, panel.ProbeSignatures) { }

        internal bool Matches(PanelCapture sample) => Epoch == sample.Generation && Count == sample.VisibleRoiCount
            && ProbeChangeDistance(Probes, sample.ProbeSignatures) <= PanelStableTolerance;
    }

    private static void RequireSession(IPanelWindow window, int epoch)
    {
        if (window.CaptureGeneration != epoch)
            throw new StalePanelException("截图环境已变化，需重新确认详情。");
    }

    private static bool SameVisit(PanelCapture a, PanelCapture b) => new PanelSnapshot(a).Matches(b);

    private static void RequireSameVisit(PanelCapture expected, PanelCapture actual)
    {
        if (!SameVisit(expected, actual))
            throw new StalePanelException("同一格的两次详情不一致。");
    }

    internal static async Task<PanelCapture> VisitPanelAsync(PanelContext context, PanelLocation target, int epoch,
        CancellationToken token, PanelSnapshot? prior = null, bool alreadySelected = false, int graceMs = DetailGraceMs)
    {
        var (window, profile, panel, fields, offset, change, runtime, log) = context;
        token.ThrowIfCancellationRequested();
        RequireSession(window, epoch);
        if (!alreadySelected)
        {
            window.MoveCursor(target.Point);
            token.ThrowIfCancellationRequested();
            RequireSession(window, epoch);
            if (!window.TryClickProbedCell(default, epoch))
            {
                RequireSession(window, epoch);
                window.MoveCursor(target.Point);
                token.ThrowIfCancellationRequested();
                if (!window.TryClickProbedCell(default, epoch))
                    throw new StalePanelException("鼠标位置不稳定，无法复核驱动盘。");
            }
        }

        var started = window.ActiveMilliseconds;
        await ConfirmSelectionAsync(window, profile, target.Cell, epoch, token);
        int remaining = graceMs - (int)(window.ActiveMilliseconds - started);
        if (remaining > 0) await window.DelayAsync(remaining, token);
        for (int read = 1; ; read++)
        {
            token.ThrowIfCancellationRequested();
            RequireSession(window, epoch);
            var sample = await CaptureStablePanelAsync(window, profile, panel, fields, offset, change, null,
                default, default, runtime, log, token, postScrollFirstCell: false,
                sceneAdaptivePanelFloorEligible: false, visit: target.Cell);
            try
            {
                RequireSession(window, epoch);
                if (prior is null || prior.Matches(sample)) return sample;
                if (read == 2) throw new StalePanelException("复核时未能重现该格已确认的详情。");
                log.WriteEvent("PANEL_RECHECK", $"row={target.Cell.Row}, column={target.Cell.Column}, generation={epoch}");
            }
            catch
            {
                sample.Dispose();
                throw;
            }
            sample.Dispose();
            // Keep the selection in place. Another click would restart a slow update.
            await window.DelayAsync(DetailGraceMs, token);
        }
    }

    private static async Task<PanelCapture> VerifyPanelReturnAsync(PanelContext context, PanelTarget target,
        CancellationToken token, bool reselect, int? waitedEpoch)
    {
        var window = context.Window;
        long started = window.ActiveMilliseconds;
        var current = new PanelLocation(target.Click, new(target.Row, target.Column));
        int epoch = window.CaptureGeneration;
        if (reselect && context.Runtime.Continuity is { } location &&
            !await location.StillCurrentAsync(0, epoch, token, "reselect"))
            throw new StalePanelException("重选前仓库位置发生变化。");
        bool reuseWait = !reselect && waitedEpoch == epoch;
        using var first = await VisitPanelAsync(context, current, epoch, token, alreadySelected: !reselect,
            graceMs: reuseWait ? 0 : DetailGraceMs);
        var (witness, expected) = context.FindWitness(first, target.Neighbor
            ?? throw new StalePanelException("当前格没有可复核的邻格。"));
        // A conflict with an already-read witness is never proof of two equal discs.
        using var away = await VisitPanelAsync(context, witness, epoch, token, expected);
        bool identical = SameVisit(first, away);
        var returned = await VisitPanelAsync(context, current, epoch, token,
            graceMs: ExtendedDetailGraceMs);
        try
        {
            if (identical || !SameVisit(first, returned))
            {
                // Repeat with a longer, asymmetric wait. If the first target was
                // stale, the latest two matching visits can still recover it.
                using var secondAway = await VisitPanelAsync(context, witness, epoch, token, new PanelSnapshot(away));
                var final = await VisitPanelAsync(context, current, epoch, token, new PanelSnapshot(returned),
                    graceMs: ExtendedDetailGraceMs);
                returned.Dispose();
                returned = final;
                identical = SameVisit(away, final);
            }
            RequireSession(window, epoch);
            context.Log.WriteEvent("PANEL_RETURN_CONFIRMED",
                $"logicalRow={target.LogicalRow}, column={target.Column}, generation={epoch}, method={(identical ? "same_details" : "distinct_witness")}, witness={witness.Cell}, reusedWait={reuseWait}, elapsedMs={window.ActiveMilliseconds - started}");
            returned.ConfirmRoundTrip();
            return returned;
        }
        catch
        {
            returned.Dispose();
            throw;
        }
    }
}
