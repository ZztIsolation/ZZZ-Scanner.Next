namespace ZZZScannerNext.Scanning;

// Per-window history only. Deadlines affect slow observations, never the earliest acceptance.
internal sealed class ScrollRecovery
{
    private readonly Queue<int> _durations = new();
    private int _generation = -1;
    private readonly Queue<int> _pitch = new();

    public void RecordPitch(int generation, int delta)
    {
        if (generation != _generation || delta <= 0) return;
        if (_pitch.Count == 9) _pitch.Dequeue();
        _pitch.Enqueue(delta);
    }

    public double ObservedPitch(int generation)
    {
        if (_generation != generation || _pitch.Count < 5) return 0;
        var median = _pitch.Order().ElementAt(_pitch.Count / 2);
        return _pitch.Count(value => Math.Abs(value - median) <= 1) * 3 >= _pitch.Count * 2 ? median : 0;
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
            || before.Length != 4 || after.Length != 4
            || RowVisualSignatureExtractor.Distance(before[2], after[0]) > RowAdvanceEvaluator.MatchTolerance
            || RowVisualSignatureExtractor.Distance(before[3], after[1]) > RowAdvanceEvaluator.MatchTolerance)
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
