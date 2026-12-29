using System.Drawing;

namespace ZZZScannerNext.Scanning;

public sealed partial class ScanController
{
    // Each stationary viewport is tied to the verified top or to the result of
    // a single commanded scroll. Re-selecting a tile must never move this origin.
    internal sealed class ViewportContinuity
    {
        private readonly IPanelWindow window;
        private readonly ScanProfile profile;
        private readonly ScanLog log;
        private readonly Rectangle[] rects;
        private readonly bool fineTrack;
        private RowVisualSignature[] rows = [];
        private ScrollbarThumbProbe thumb;
        private int bottomGeneration = -1;
        private RowVisualSignature[]? bottomSample;
        private int top;
        private int sameFrameChecks, adjacentChecks;
        internal bool GridNavigation { get; init; }

        internal ViewportContinuity(IPanelWindow window, ScanProfile profile, ScanLog log, int? expectedCount)
        {
            this.window = window;
            this.profile = profile;
            this.log = log;
            int track = Math.Abs(window.ToScreenPoint(profile.Point("scrollBarBottom")).Y
                - window.ToScreenPoint(profile.Point("scrollBarTop")).Y);
            fineTrack = !expectedCount.HasValue || expectedCount.Value > track * profile.VisibleColumns / 2;
            rects = BuildVisualRowSignatureRects(window.ToScreenRectangle(profile.Rectangle("listGridRect")), profile.VisibleRows);
        }

        internal void Remember(int logicalTop, RowVisualSignature[] confirmed, ScrollbarThumbProbe track, bool shortPage = false)
        {
            top = logicalTop;
            rows = confirmed;
            bottomGeneration = -1;
            bottomSample = null;
            if (!shortPage && !track.Found && !GridNavigation)
            {
                // A single missing release sample must not turn off tracking.
                var a = CaptureScrollbarThumbProbe(window, profile);
                var b = CaptureScrollbarThumbProbe(window, profile);
                if (!a.Found || !Matches(logicalTop, logicalTop, confirmed, CaptureRowSignatures(window, rects), a, b))
                    throw NavigationFailure("无法重新确认滚动条和当前列表位置。");
                track = b;
            }
            thumb = track;
            window.SetResumeCheck(ResumeMatches);
        }

        // At the two live pauses (rows 58 and 60), duplicate intermediate
        // frames scored 45/46. Settled releases in those runs scored 0..9.
        // Allow more variation than the settled samples, but less than the
        // generic movement classifier, which also accepts transitional frames.
        private const int SettledRowTolerance = RowAdvanceEvaluator.MatchTolerance / 2;
        internal static bool RowAligned(int score, int? travel, double pitch) =>
            score <= SettledRowTolerance &&
            (pitch < 3 || travel is null || travel > 0 && Math.Abs(travel.Value - pitch) <= Math.Max(2, pitch * .35));

        internal static bool ThumbMatches(ScrollbarThumbProbe expected, ScrollbarThumbProbe observed) =>
            expected.Found == observed.Found && (!expected.Found ||
                Math.Abs(expected.StartY - observed.StartY) <= 1 && Math.Abs(expected.EndY - observed.EndY) <= 1);

        // The extractor subtracts each row's median. A single animated cell
        // can flip that median and shift every sample by the same amount.
        // Remove only this common shift; keep the existing motion thresholds.
        internal static int StationaryDistance(RowVisualSignature left, RowVisualSignature right)
        {
            var original = RowVisualSignatureExtractor.Distance(left, right);
            if (original <= RowAdvanceEvaluator.MovementTolerance ||
                left.NormalizedLuminance.Length != RowVisualSignatureExtractor.Columns * RowVisualSignatureExtractor.Rows
                || left.NormalizedLuminance.Length != right.NormalizedLuminance.Length) return original;

            Span<int> deltas = stackalloc int[left.NormalizedLuminance.Length];
            for (int i = 0; i < deltas.Length; i++)
                deltas[i] = left.NormalizedLuminance[i] - right.NormalizedLuminance[i];
            deltas.Sort();
            int offset = deltas[deltas.Length / 2];
            if (Math.Abs(offset) > RowAdvanceEvaluator.MatchTolerance) return original;
            for (int i = 0; i < deltas.Length; i++) deltas[i] = Math.Abs(deltas[i] - offset);
            deltas.Sort();
            int keep = deltas.Length - deltas.Length * RowVisualSignatureExtractor.TrimPercent / 100;
            int sum = 0;
            for (int i = 0; i < keep; i++) sum += deltas[i];
            return Math.Min(original, sum / keep);
        }

        private const int LocalAnimationTolerance = 16;

        internal static bool StationaryRows(ReadOnlySpan<int> distances, bool fixedThumb)
        {
            if (distances.Length != 4) return false;
            int sum = 0, worst = 0;
            foreach (var distance in distances)
            {
                sum += distance;
                worst = Math.Max(worst, distance);
            }
            // A hover or selection animation on one row can outlive the
            // wheel. Require a fixed thumb and three independently stable rows.
            return fixedThumb && worst <= LocalAnimationTolerance && sum - worst <= 3 * RowAdvanceEvaluator.MovementTolerance;
        }

        internal static bool Matches(int expectedTop, int logicalTop, RowVisualSignature[] baseline,
            RowVisualSignature[] observed, ScrollbarThumbProbe expected, ScrollbarThumbProbe current)
        {
            if (logicalTop <= 0 || expectedTop != logicalTop || !ThumbMatches(expected, current)
                || !ComparableRows(baseline, observed)) return false;
            return SameViewport(baseline, observed, expected.Found
                && expected.StartY == current.StartY && expected.EndY == current.EndY);
        }

        // Hash equality alone is insufficient for position continuity.
        private static bool ComparableRows(RowVisualSignature[] baseline, RowVisualSignature[] observed)
        {
            if (baseline.Length != observed.Length) return false;
            for (int i = 0; i < observed.Length; i++)
                if (observed[i].NormalizedLuminance.Length == 0 ||
                    observed[i].NormalizedLuminance.Length != baseline[i].NormalizedLuminance.Length)
                    return false;
            return true;
        }

        // Only after an independent no-move proof at the exact track end.
        // A quantized or uncalibrated scrollbar cannot corroborate the rows.
        internal void BeginTailCheck(ScrollbarThumbProbe release, double measuredPitch,
            RowVisualSignature[]? verifiedRelease = null)
        {
            bottomSample = null;
            bottomGeneration = measuredPitch >= 3 && !fineTrack && thumb.Found &&
                thumb.StartY == release.StartY && thumb.EndY == release.EndY &&
                ObservedInventory.AtTrackEnd(release.Found, release.StartY, release.EndY,
                    window.ToScreenPoint(profile.Point("scrollBarBottom")).Y)
                ? window.CaptureGeneration : -1;
            // Retain the independently verified bottom view before moving the pointer.
            // Never seed this reference from an image that failed continuity.
            if (bottomGeneration >= 0 && verifiedRelease != null &&
                Matches(top, top, rows, verifiedRelease, thumb, release))
                bottomSample = verifiedRelease;
        }

        private bool MatchesBottom(RowVisualSignature[] observed)
        {
            if (bottomSample is null || observed.Length != 4 || !ComparableRows(rows, observed)) return false;
            for (int i = 0; i < observed.Length; i++)
                if (StationaryDistance(rows[i], observed[i]) > LocalAnimationTolerance ||
                    StationaryDistance(bottomSample[i], observed[i]) > RowAdvanceEvaluator.MovementTolerance)
                    return false;
            return true;
        }

        // A stationary viewport and a commanded scroll are different questions.
        // Never infer a row from the thumb. While stationary, a translation of
        // both ends contradicts "same view" even if repeated rows look alike.
        private bool GridMatches(int logicalTop, RowVisualSignature[] current, ScrollbarThumbProbe track) =>
            top > 0 && top == logicalTop && rows.Length == 4 && ComparableRows(rows, current)
            && SameViewport(rows, current) && (!thumb.Found || !track.Found ||
                !((track.StartY > thumb.StartY + 1 && track.EndY > thumb.EndY + 1) ||
                  (track.StartY < thumb.StartY - 1 && track.EndY < thumb.EndY - 1)));

        // When the original frame is unavailable, acquire the grid and track
        // together. Mixing two presents can create a false conflict.
        private (RowVisualSignature[] Rows, ScrollbarThumbProbe Thumb) ReadGridFrame(long sequence = 0, int generation = -1)
        {
            var strip = ScrollbarProbeBounds(window, profile);
            var bounds = Rectangle.Union(Rectangle.Union(rects[0], rects[^1]), strip);
            var crop = sequence > 0 ? window.CropCurrent(bounds, sequence, generation) : null;
            using var image = crop ?? window.CaptureStaticFrame(bounds);
            var track = ReadScrollbarThumb(image, strip, profile.Color("scrollBar"), Math.Max(0, profile.ColorTolerance),
                image.IsNewFrame || crop != null, new Point(strip.Left - bounds.Left, strip.Top - bounds.Top));
            return (ReadRowSignatures(image, bounds, rects), track with { SameFrame = crop != null });
        }

        private bool ResumeMatches()
        {
            if (!GridNavigation)
                return Matches(top, top, rows, CaptureRowSignatures(window, rects), thumb, CaptureScrollbarThumbProbe(window, profile));
            var (current, track) = ReadGridFrame();
            return ThumbMatches(thumb, track) && GridMatches(top, current, track);
        }

        internal async ValueTask<bool> StillCurrentAsync(long sequence, int generation, CancellationToken token,
            string source = "cell")
        {
            if (GridNavigation)
            {
                if (generation != window.CaptureGeneration) return false;
                var (current, track) = ReadGridFrame(sequence, generation);
                if (track.SameFrame) sameFrameChecks++;
                else adjacentChecks++;
                if (GridMatches(top, current, track) && generation == window.CaptureGeneration) return true;
                await CheckAsync(top, current, source, token, track);
                return false;
            }
            if (!thumb.Found) return generation == window.CaptureGeneration;
            var sample = CaptureScrollbarThumbProbe(window, profile, sequence, generation);
            if (sample.SameFrame) sameFrameChecks++;
            else adjacentChecks++;
            if (ThumbMatches(thumb, sample) && generation == window.CaptureGeneration)
            {
                if (!fineTrack && thumb.CenterY == sample.CenterY) return true;
                if (Matches(top, top, rows, CaptureRowSignatures(window, rects), thumb, sample) && generation == window.CaptureGeneration)
                    return true;
            }
            await CheckAsync(top, null, source, token);
            log.WriteEvent("VIEWPORT_RESAMPLE", $"top={top}, phase={source}, thumb={thumb.CenterY}/{sample.CenterY}");
            return false;
        }

        internal async ValueTask<bool> CheckAsync(int logicalTop, RowVisualSignature[]? sample, string phase,
            CancellationToken token, ScrollbarThumbProbe? track = null)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (attempt > 0) await window.DelayAsync(45, token);
                int epoch = window.CaptureGeneration;
                if (GridNavigation && sample == null && track == null)
                    (sample, track) = ReadGridFrame();
                var observed = sample ?? CaptureRowSignatures(window, rects);
                var current = track ?? (GridNavigation && bottomGeneration < 0 && !thumb.Found
                    ? default : CaptureScrollbarThumbProbe(window, profile));
                bool match = epoch == window.CaptureGeneration && (GridNavigation && bottomGeneration < 0
                    ? GridMatches(logicalTop, observed, current) : Matches(top, logicalTop, rows, observed, thumb, current));
                if (bottomGeneration == epoch && epoch == window.CaptureGeneration && logicalTop == top &&
                    current.Found && current.StartY == thumb.StartY && current.EndY == thumb.EndY)
                {
                    // Freeze one independently accepted frame. Never move either
                    // reference in response to a conflict or repeated samples.
                    if (match && phase == "tail_sample" && attempt == 0 && observed.Length == 4)
                        bottomSample ??= observed;
                    if (!match && MatchesBottom(observed))
                    {
                        match = true;
                        log.WriteEvent("VIEWPORT_BOTTOM_STABLE", $"phase={phase}, top={top}, thumb={current.CenterY}");
                    }
                }
                if (match)
                {
                    if (phase == "complete")
                        log.WriteEvent("VIEWPORT_SAMPLES", $"sameFrame={sameFrameChecks}, adjacent={adjacentChecks}");
                    if (attempt > 0 || phase is "entry" or "complete" or "tail" or "bottom")
                        log.WriteEvent("VIEWPORT_CONFIRMED", $"phase={phase}, top={logicalTop}, retry={attempt}, thumb={current.CenterY}");
                    return attempt == 0;
                }
                log.WriteEvent("VIEWPORT_CONFLICT", $"phase={phase}, top={logicalTop}, expected={top}, attempt={attempt}, thumb={thumb.CenterY}/{current.CenterY}, distances={string.Join("/", rows.Zip(observed, StationaryDistance))}, counts={rows.Length}/{observed.Length}");
                sample = null;
                track = null;
            }
            throw NavigationFailure("仓库位置发生变化，重试后仍无法确认原来的列表位置。");
        }
    }
}
