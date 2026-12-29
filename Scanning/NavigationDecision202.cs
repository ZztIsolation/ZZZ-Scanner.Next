namespace ZZZScannerNext.Scanning;

// A release decision never sends input. RowScrollCoordinator owns wheel retries.
internal enum NavigationCandidate202
{
    NoMove,
    OneRow,
    TwoRows,
    Partial,
    Rebound,
    Conflict,
    Unknown
}

internal enum NavigationAction202
{
    Commit,
    Observe,
    Stop,
    Freeze
}

internal readonly record struct NavigationObservation202(
    long Sequence,
    int Generation,
    long TimeMs,
    NavigationCandidate202 Candidate,
    bool IsFresh,
    bool Stable,
    bool LayoutConsistent,
    bool AnchorConsistent,
    int MovementPixels,
    bool Focused = true,
    bool Cancelled = false,
    string Reason = "");

internal readonly record struct NavigationDecision202(
    NavigationAction202 Action,
    NavigationCandidate202 Candidate,
    int Rows,
    string Reason)
{
    public bool Terminal => Action is NavigationAction202.Commit
        or NavigationAction202.Stop or NavigationAction202.Freeze;
}

internal sealed class NavigationRecovery202
{
    internal const int DefaultMaxSamples = 10;
    internal const int DefaultMaxElapsedMs = 900;

    private readonly int _maxSamples;
    private readonly int _maxElapsedMs;
    private readonly int _requiredStableFrames;
    private int _consecutive;
    private int _samples;
    private long _startMs;
    private NavigationObservation202? _previous;
    private NavigationCandidate202? _positive;
    private NavigationDecision202? _terminal;

    internal NavigationRecovery202(int maxSamples = DefaultMaxSamples, int maxElapsedMs = DefaultMaxElapsedMs,
        int requiredStableFrames = 2)
    {
        _maxSamples = Math.Max(1, maxSamples);
        _maxElapsedMs = Math.Max(1, maxElapsedMs);
        _requiredStableFrames = Math.Max(2, requiredStableFrames);
    }

    internal NavigationDecision202 Observe(NavigationObservation202 observation)
    {
        if (_terminal is { } final) return final;
        if (_samples++ == 0) _startMs = observation.TimeMs;
        var decision = Evaluate(observation);
        if (decision.Terminal) _terminal = decision;
        else _previous = observation;
        return decision;
    }

    private NavigationDecision202 Evaluate(NavigationObservation202 current)
    {
        var candidate = current.Candidate;
        long elapsed = current.TimeMs - _startMs;
        if (elapsed > _maxElapsedMs)
            return Freeze(NavigationCandidate202.Unknown, "recovery_time_budget_exhausted");
        if (current.Cancelled || !current.Focused)
            return Freeze(NavigationCandidate202.Unknown, "cancelled_or_focus_lost");
        if (!current.IsFresh || current.Sequence < 0 || current.TimeMs < 0 ||
            _previous is { } last && (current.Generation != last.Generation ||
                current.Sequence <= last.Sequence || current.TimeMs <= last.TimeMs))
            return Freeze(NavigationCandidate202.Unknown, "stale_or_generation_changed");
        if (candidate is NavigationCandidate202.Conflict or NavigationCandidate202.Rebound)
            return Freeze(candidate, current.Reason.Length == 0 ? "position_conflict_or_rebound" : current.Reason);

        // A pause breaks consecutive confirmation but cannot erase an earlier conflicting shift.
        if (current.Stable && candidate is NavigationCandidate202.OneRow or NavigationCandidate202.TwoRows)
        {
            if (_positive is { } prior && prior != candidate)
                return Freeze(NavigationCandidate202.Conflict, "conflicting_positive_candidates");
            _positive = candidate;
            if (!current.LayoutConsistent || !current.AnchorConsistent)
                return Freeze(NavigationCandidate202.Conflict, "positive_shift_without_layout_and_anchor_agreement");
            if (++_consecutive >= _requiredStableFrames)
            {
                int rows = candidate == NavigationCandidate202.TwoRows ? 2 : 1;
                return new(NavigationAction202.Commit, candidate, rows,
                    rows == 2 ? "two_rows_stable" : "one_row_stable");
            }
        }
        else _consecutive = 0;

        bool noMove = current.Stable && candidate == NavigationCandidate202.NoMove;
        if (noMove)
        {
            if (!current.LayoutConsistent || !current.AnchorConsistent ||
                current.MovementPixels > RowAdvanceEvaluator.MovementTolerance)
                return Freeze(candidate, "unrecognized_navigation_state");
            // An inconsistent no-move observation already terminated its stream.
            if (_previous is { Stable: true, Candidate: NavigationCandidate202.NoMove })
                return new(NavigationAction202.Stop, candidate, 0, "stable_no_move_no_response");
        }

        if (_samples >= _maxSamples || elapsed >= _maxElapsedMs)
            return Freeze(candidate, "insufficient_evidence_after_bounded_recovery");
        return new(NavigationAction202.Observe, candidate, 0, noMove ? "need_second_stable_no_move_sample" :
            current.Reason.Length == 0 ? "waiting_for_independent_evidence" : current.Reason);
    }

    private static NavigationDecision202 Freeze(NavigationCandidate202 candidate, string reason) =>
        new(NavigationAction202.Freeze, candidate, 0, reason);
}
