using static ZZZScannerNext.Scanning.NavigationVision202;

namespace ZZZScannerNext.Scanning;

// A pre-release witness. Never extrapolate movement through missing frames.
internal sealed record NavigationMotion202(string Status, long LastMs, Motion? Track,
    double? LeftPixels = null, double? RightPixels = null, Motion? Smoothed = null)
{
    internal const int MaxFrames = 32;
    internal const int MaxGapMs = 120;
    internal const double RowTolerance = .08;

    // A swallowed wheel and a full final row can both leave the thumb exactly
    // at the end. Only credit an observed short excursion AND a return of
    // both the unselected grid and the selected card to the original position.
    internal static bool ReturnedAtEnd(Frame origin, IReadOnlyList<Frame> frames, Frame release)
    {
        if (origin.Grid.Pitch is not double pitch || origin.Border.Center is not double y ||
            origin.Grid.Offset is not double phase || Math.Abs(phase) > .04 * pitch ||
            release.Generation != origin.Generation || release.Backend != origin.Backend || release.Border.Column != origin.Border.Column ||
            release.Grid.Offset is not double final || release.Border.Center is not double last ||
            Math.Abs(final - phase) > .04 * pitch || Math.Abs(last - y) > .04 * pitch) return false;
        bool displaced = false;
        long time = origin.TimeMs;
        long sequence = origin.Sequence;
        foreach (var frame in frames)
        {
            if (frame.Generation != origin.Generation || frame.Backend != origin.Backend || frame.Border.Column != origin.Border.Column ||
                frame.TimeMs <= time || frame.Sequence <= sequence) return false;
            time = frame.TimeMs;
            sequence = frame.Sequence;
            if (frame.Border.Center is not double current || frame.Grid.Offset is not double offset) continue;
            var delta = (y - current) / pitch;
            if (delta is < -.08 or > .45) return false;
            displaced |= delta > .08 && Math.Abs((phase - offset) / pitch - delta) < .04;
        }
        return displaced && release.TimeMs > time && release.Sequence > sequence;
    }

    internal static NavigationMotion202 Assess(Frame origin, IReadOnlyList<Frame> frames)
    {
        if (frames.Count < 3 || frames.Count > MaxFrames) return new("insufficient_frames", 0, null);
        var first = frames[0];
        var last = frames[^1];
        // The first captured frame may be partway through a step. Unwrap the
        // measured grid phase only when every step is shorter than half a row.
        // Cross-check with the selected card without using it to choose the step.
        if (TrackGrid(origin, frames) is { } distance)
            return new("grid_track", last.TimeMs, new(distance,
                origin.Border.Center - last.Border.Center, false, false, frames.Count, 0, 0));
        if (origin.TimeMs >= first.TimeMs || origin.Sequence >= first.Sequence ||
            origin.Generation != first.Generation || origin.Backend != first.Backend || origin.Border.Column != first.Border.Column ||
            origin.Grid.DesignPitch != first.Grid.DesignPitch || origin.Grid.Pitch is not double pitch ||
            origin.Border.Center is not double start || first.Border.Center is not double initial ||
            first.Grid.Offset is not double offset || Math.Abs(offset) > pitch * .04 ||
            Math.Abs(initial - start) > pitch * RowTolerance)
            return new("origin_missing", last.TimeMs, null);

        // Keep temporal matching independent of the selected column. Require
        // both halves of the remaining columns to move together.
        // A repeating texture can produce a reverse correlation peak even as
        // the selection advances. An inconsistent track cannot supply either
        // a motion confirmation or a veto of an independently measured overlap.
        bool borderReversed = false, disagreed = false;
        double furthest = 0;
        foreach (var f in frames)
        {
            if (f.Border.Center is not double cy) continue;
            double shift = initial - cy;
            borderReversed |= furthest - shift > pitch * RowTolerance;
            furthest = Math.Max(furthest, shift);
        }
        var track = NavigationVision202.Track(frames, (i, total) =>
        {
            if (frames[i].Border.Center is double cy)
                disagreed |= Math.Abs(initial - cy - total) > pitch * RowTolerance;
        });
        if (borderReversed) return new("reversed", last.TimeMs, track);
        if (track.HasGap) return new("gap", last.TimeMs, track);
        if (track.Reversed) return new(disagreed && track.Net > .9 * pitch ? "ambiguous" : "reversed", last.TimeMs, track);
        if (track.Pixels is double raw && Math.Abs(raw / pitch - 1) > RowTolerance)
            return new("not_one_row", last.TimeMs, track);

        // Reduce raster-phase sensitivity before matching the vertical profiles.
        // The same radius as patch alignment, with no change to the search range
        // or the uniqueness threshold. Never pick a shift based on the request.
        var filtered = frames.Select(f => f with { Strips = f.Strips.Select(Smooth).ToArray() }).ToArray();
        bool intermediate = false, mismatch = false;
        var smooth = NavigationVision202.Track(filtered, (i, total) =>
        {
            if (frames[i].Border.Center is not double y) return;
            mismatch |= Math.Abs(initial - y - total) > pitch * RowTolerance;
            intermediate |= total / pitch is > .12 and < .88;
        });
        bool Supports(Motion part) => !part.Reversed && part.Pixels is double delta &&
            Math.Abs(delta / pitch - 1) <= RowTolerance && part.ValidSteps - part.Stationary >= 2;
        if (smooth.Reversed) return new("reversed", last.TimeMs, track, Smoothed: smooth);
        if (mismatch || !intermediate || !Supports(smooth) || smooth.Net is not double net ||
            Math.Abs(net / pitch - 1) > RowTolerance)
            return new("ambiguous", last.TimeMs, track, Smoothed: smooth);

        var left = NavigationVision202.Track(filtered.Select(f => f with { Strips = f.Strips[..4] }).ToArray());
        var right = NavigationVision202.Track(filtered.Select(f => f with { Strips = f.Strips[4..] }).ToArray());
        return new(Supports(left) && Supports(right) ? "one_row" : "not_synchronized",
            last.TimeMs, track, left.Pixels, right.Pixels, smooth);
    }

    private static double? TrackGrid(Frame origin, IReadOnlyList<Frame> frames)
    {
        if (!GridEvidence202.Aligned(origin)) return null;
        double pitch = origin.Grid.Pitch!.Value, y = origin.Border.Center!.Value;
        double previous = origin.Grid.Offset!.Value, total = 0, furthest = 0;
        int moving = 0;
        Frame prior = origin;
        foreach (var frame in frames)
        {
            if (frame.Generation != origin.Generation || frame.Backend != origin.Backend ||
                frame.Grid.DesignPitch != origin.Grid.DesignPitch || frame.Border.Column != origin.Border.Column ||
                frame.TimeMs <= prior.TimeMs || frame.Sequence <= prior.Sequence ||
                prior != origin && (frame.Sequence != prior.Sequence + 1 || frame.TimeMs-prior.TimeMs > MaxGapMs) ||
                frame.Grid.BandPitch is not double step || Math.Abs(step-pitch) > pitch*.04 ||
                frame.Grid.Residual is not double residual || residual > pitch*.04 ||
                frame.Grid.Offset is not double phase || frame.Border.Center is not double current) return null;
            double delta = Math.IEEERemainder(previous - phase, pitch);
            if (Math.Abs(delta) >= pitch * .45) return null;
            total += delta;
            if (Math.Abs(y-current-total) > pitch * RowTolerance || furthest-total > pitch * RowTolerance)
                return null;
            if (delta > pitch*.04 && total/pitch is >.08 and <.92) moving++;
            previous = phase;
            prior = frame;
            furthest = Math.Max(furthest,total);
        }
        return moving >= 2 && Math.Abs(total/pitch-1) <= RowTolerance ? total : null;
    }

    // A second, independently aligned release may follow the first by one
    // capture interval. Never extend the deadline through an unbounded chain.
    internal bool CanConfirm(GridEvidence202 evidence, long timeMs, long? firstConfirmation)
    {
        if (Status is not ("one_row" or "grid_track") || !evidence.SupportsMotion()) return false;
        if (firstConfirmation is not long previous)
            return timeMs - LastMs is >= 0 and <= MaxGapMs;
        return previous - LastMs is >= 0 and <= MaxGapMs &&
            timeMs - previous is > 0 and <= MaxGapMs;
    }

    private static byte[] Smooth(byte[] strip)
    {
        const int stride = 5;
        var result = (byte[])strip.Clone();
        for (int i = 2 * stride; i < strip.Length - 2 * stride; i++)
            result[i] = (byte)((strip[i - 2 * stride] + strip[i - stride] + strip[i] +
                strip[i + stride] + strip[i + 2 * stride] + 2) / 5);
        return result;
    }
}
