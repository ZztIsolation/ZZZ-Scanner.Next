namespace ZZZScannerNext.Scanning;

internal enum ScrollbarTrackClickProgress
{
    Advanced,
    ReachedNearTop,
    Stalled,
    Abort
}

internal static class ScrollbarTrackResetPolicy
{
    internal const int MaxTrackClicks = 16;
    internal const int MinTrackClickGapPx = 45;
    internal const int TrackClickDurationMs = 65;
    internal const int TrackClickSettleMs = 200;
    internal const int MaxStalledTrackClicks = 2;
    internal const int MaxNearTopWheelTicks = 12;
    internal const int NearTopWheelDelayMs = 115;
    internal const int NearTopCheckStride = 2;

    internal static bool CanClickTrackAboveThumb(bool thumbFound, int thumbStartY, int thumbEndY,
        int scrollTopY, int scrollBottomY) =>
        thumbFound
        && thumbEndY - thumbStartY >= 4
        && thumbStartY - scrollTopY >= MinTrackClickGapPx
        && thumbEndY <= scrollBottomY + 2;

    internal static ScrollbarTrackClickProgress EvaluateTrackClickProgress(int beforeStartY, bool afterFound,
        int afterStartY, bool sameGeneration, int scrollTopY, ref int stalledClicks)
    {
        if (!sameGeneration || !afterFound || afterStartY > beforeStartY
            || stalledClicks >= MaxStalledTrackClicks)
        {
            return ScrollbarTrackClickProgress.Abort;
        }
        if (afterStartY <= scrollTopY + 1 || NeedsNearTopWheel(true, afterStartY, scrollTopY))
        {
            stalledClicks = 0;
            return ScrollbarTrackClickProgress.ReachedNearTop;
        }
        if (afterStartY < beforeStartY)
        {
            stalledClicks = 0;
            return ScrollbarTrackClickProgress.Advanced;
        }
        stalledClicks++;
        return stalledClicks >= MaxStalledTrackClicks
            ? ScrollbarTrackClickProgress.Stalled
            : ScrollbarTrackClickProgress.Advanced;
    }

    internal static bool NeedsNearTopWheel(bool thumbFound, int thumbStartY, int scrollTopY) =>
        thumbFound && thumbStartY > scrollTopY + 1
        && thumbStartY - scrollTopY < MinTrackClickGapPx;
}

internal static class FixedTwoRowScrollPolicy
{
    internal const int MinTopRowForTwoRow = 6;
    internal const int MinRowsMarginToBottom = 4;
    internal const int TwoRowDetentCount = 2;
    internal const int TwoRowDetentIntervalMs = 55;
    internal const int MinTwoRowSettleBudgetMs = 650;

    internal static bool CanRequestTwoRows(
        bool allowTwoRows,
        bool anchorActive,
        bool probeEnd,
        bool dxgiActive,
        ScanPace pace,
        int visibleTopLogicalRow,
        int maxVisibleTop,
        SelectionAnchorObservation? baselineAnchor,
        ScanController.ScrollbarThumbProbe beforeScrollbar,
        double scrollbarPixelsPerRow,
        int scrollBottomY,
        bool environmentEligible = true) =>
        allowTwoRows
        && environmentEligible
        && anchorActive
        && !probeEnd
        && dxgiActive
        && pace == ScanPace.Normal
        && visibleTopLogicalRow >= MinTopRowForTwoRow
        && visibleTopLogicalRow + 2 <= maxVisibleTop - 2
        && baselineAnchor is { Unique: true, Row: 3 }
        && beforeScrollbar.Found
        && scrollbarPixelsPerRow >= 2
        && double.IsFinite(scrollbarPixelsPerRow)
        && scrollBottomY - beforeScrollbar.EndY >= MinRowsMarginToBottom * (scrollbarPixelsPerRow < 4 ? scrollbarPixelsPerRow + 1 : scrollbarPixelsPerRow);

    internal static int DetentsForTick(bool requestTwoRows, int tick) =>
        requestTwoRows && tick == 1 ? TwoRowDetentCount : 1;

    // Only used after the move has been confirmed. The first released frame
    // may still differ from the last moving frame even at the expected slot.
    internal static bool NeedsCooldown(int tick, bool requestedPair, int advanced,
        int required, int samples, bool settlingAtTarget) =>
        tick != 1 || advanced != (requestedPair ? 2 : 1) ||
        samples > required + (settlingAtTarget ? 1 : 0);

    // A header estimate can restrict a speed-up. It never grants tail access.
    internal static bool CanRequestGridPair(bool reachable, bool environmentEligible,
        bool endProbe, ScanPace pace, int top, int? estimate, int stableSteps, int? selectedRow) =>
        reachable && environmentEligible && !endProbe && pace == ScanPace.Normal &&
        top >= MinTopRowForTwoRow && stableSteps >= MinTopRowForTwoRow - 1 && selectedRow == 3 &&
        estimate is > 0 && (estimate.Value - 1) / 9 + 1 - 3 - top >= MinRowsMarginToBottom;
}

// Per-window history only. Deadlines affect slow observations, never the earliest acceptance.
internal sealed class ScrollRecovery
{
    private readonly Queue<int> _durations = new();
    private int _generation = -1;
    private readonly Queue<double> _pitch = new();

    public void RecordPitch(int generation, int delta, int rows = 1)
    {
        if (generation != _generation || delta <= 0 || rows <= 0) return;
        if (_pitch.Count == 9) _pitch.Dequeue();
        _pitch.Enqueue(delta / (double)rows);
    }

    public double ObservedPitch(int generation)
    {
        if (_generation != generation || _pitch.Count < 5) return 0;
        var ordered = _pitch.Order().ToArray();
        var median = ordered[ordered.Length / 2];
        double sum = 0;
        var inliers = 0;
        foreach (var value in ordered)
        {
            if (Math.Abs(value - median) <= 1.0)
            {
                sum += value;
                inliers++;
            }
        }
        return inliers * 3 >= ordered.Length * 2 ? sum / inliers : 0;
    }

    public int SettleBudget(int generation)
    {
        if (generation != _generation)
        {
            _generation = generation;
            _durations.Clear();
            _pitch.Clear();
        }
        if (_durations.Count < 4) return 500;
        var p90 = _durations.Order().ElementAt((_durations.Count - 1) * 9 / 10);
        return Math.Clamp(p90 + 150, 500, 750);
    }

    public void Record(int generation, double elapsedMs)
    {
        if (generation != _generation || elapsedMs <= 0) return;
        if (_durations.Count == 12) _durations.Dequeue();
        _durations.Enqueue((int)Math.Ceiling(elapsedMs));
    }

    public static bool HasMovement(RowScrollObservation sample) =>
        sample.IsNewFrame && (sample.AnchorRowsAdvanced is not null and not 0
            || sample.Evidence.MovedDistance >= RowScrollCoordinator.MinimumPartialMovementDistance
            || sample.Evidence.Decision is RowAdvanceDecision.OneRow or RowAdvanceDecision.TwoRows);

    public static bool ContinueRelease(long elapsedMs, int samples, int normalSamples, int budgetMs) =>
        elapsedMs < budgetMs && (samples < normalSamples || elapsedMs < 350 || samples < normalSamples + 12);

    public static bool CanConfirmOverlap(RowAdvanceEvidence pitch, RowAdvanceEvidence legacy, int? delta,
        bool thumbFresh, bool conflict) =>
        !conflict && thumbFresh && delta > 0 && pitch.Strong && pitch.Decision == RowAdvanceDecision.OneRow
        && legacy.Decision == RowAdvanceDecision.OneRow && legacy.UsesScrollbarPosition;

    // Large animation delays can produce many identical GDI screenshots. A second
    // gesture needs evidence of a responsive viewport and an unchanged thumb.
    internal static int QuietWindow(bool gdi) => gdi ? 1900 : 1400;

    public static bool CanDrag(int start, int end, int top, int bottom, int previousStart, int previousEnd) =>
        start > top + (bottom - top) / 3 && end <= bottom + 2 && end - start >= 4
        && Math.Abs(start - previousStart) <= 1 && Math.Abs(end - previousEnd) <= 1;
}

// Only a verified 3 -> 1 transition can retain both unscanned rows on screen.
// Require two independent, settled observations with matching scrollbar travel.
internal sealed class OvershootRecovery
{
    private int? lastDelta;
    private int matches;
    private bool contradicted;

    internal static bool OverlapMatches(RowVisualSignature[] before, RowVisualSignature[] after) =>
        before.Length == 4 && after.Length == 4 &&
        before[2].NormalizedLuminance.Length > 0 && before[3].NormalizedLuminance.Length > 0 &&
        before[2].NormalizedLuminance.Length == after[0].NormalizedLuminance.Length &&
        before[3].NormalizedLuminance.Length == after[1].NormalizedLuminance.Length &&
        RowVisualSignatureExtractor.Distance(before[2], after[0]) <= RowAdvanceEvaluator.MatchTolerance &&
        RowVisualSignatureExtractor.Distance(before[3], after[1]) <= RowAdvanceEvaluator.MatchTolerance;

    public bool Observe(SelectionAnchorObservation baseline, SelectionAnchorObservation current,
        RowAdvanceEvidence decision, RowVisualSignature[] before, RowVisualSignature[] after,
        bool stable, bool thumbFresh, int? delta, double pixelsPerRow, bool conflict)
    {
        contradicted |= conflict;
        if (contradicted || !stable || !thumbFresh || delta is not > 0 || pixelsPerRow < 2
            || !double.IsFinite(pixelsPerRow) || Math.Abs(delta.Value / pixelsPerRow - 2) > .35
            || !baseline.Unique || baseline.Row != 3 || !current.Unique || current.Row != 1
            || baseline.Column is null || current.Column != baseline.Column
            || decision.Decision != RowAdvanceDecision.TwoRows || !decision.Strong
            || !OverlapMatches(before, after))
        {
            matches = 0;
            return false;
        }
        matches = lastDelta == delta ? matches + 1 : 1;
        lastDelta = delta;
        return matches >= 2;
    }
}

// During a stalled animation the thumb can move a fraction of a row while the
// selection is still in the original row. Only a subsequent, measured unit
// shift may supersede that specific contradiction. Never authorizes input.
internal sealed class DelayedRowConfirmation
{
    private bool partial;
    private bool blocked;
    private int confirmations;
    private int? previous;

    public bool Observe(bool stable, int? shift, string reason, bool sameColumn,
        int? freshDelta, double pitch, RowAdvanceEvidence grid, bool sameGeneration)
    {
        if (!sameGeneration || pitch < 2 || !double.IsFinite(pitch) || shift is < 0 or > 1)
            blocked = true;
        if (stable && reason == "anchor_grid_movement_conflict")
        {
            if (shift == 0 && sameColumn && freshDelta is > 0 && freshDelta < .75 * pitch
                && grid.BestScore > RowAdvanceEvaluator.MatchTolerance) partial = true;
            else blocked = true;
        }
        if (stable && (reason is "anchor_structure_conflict" or "anchor_impossible_shift"
            || grid.Strong && grid.Decision == RowAdvanceDecision.TwoRows)) blocked = true;
        var matched = partial && !blocked && stable && sameColumn && shift == 1
            && reason == "anchor_1_row_confirmed" && freshDelta is > 0
            && Math.Abs(freshDelta.Value / pitch - 1) <= .2
            && grid.OneRowScore <= RowAdvanceEvaluator.MatchTolerance
            && grid.OneRowScore < Math.Min(grid.NoMoveScore, grid.TwoRowScore)
            && grid.MovedDistance > RowAdvanceEvaluator.MovementTolerance;
        confirmations = matched ? (previous == freshDelta ? confirmations + 1 : 1) : 0;
        previous = freshDelta;
        return confirmations >= 2;
    }
}
