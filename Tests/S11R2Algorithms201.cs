namespace ZZZScannerNext.RegressionTests;

internal static partial class S11PanelEval201
{
    // R2 is an offline experiment. It deliberately has no target, viewport or
    // delivery evidence, so every returned decision remains non-deliverable.
    private static AlgorithmDecision EvaluateR2(
        RoiFeatures[]? before,
        IReadOnlyList<FrameInput> frames,
        int startGeneration,
        string mode)
    {
        string selectedMode = mode.Trim().ToUpperInvariant();
        if (selectedMode is not ("W" or "A" or "B" or "C"))
            throw new ArgumentException("R2 mode must be W, A, B, or C.", nameof(mode));

        if (before is null || before.Length != RequiredRoiCount)
            return R2Fallback("missing_before_baseline");

        bool sawDarkTrough = false;
        long lastFreshSequence = 0;
        long highestObservedSequence = 0;
        FrameInput? previousReadable = null;
        int stableReadableFrames = 0;
        var localStableFrames = new int[RequiredRoiCount];
        string lastFallback = "not_triggered_within_240ms";
        double? lastMinIoU = null;
        double? lastMaxResidual = null;
        int? lastChanged = null;

        foreach (var frame in frames)
        {
            if (frame.ElapsedMs > P2MaxWindowMs)
                break;

            // This check is made from the prefix currently supplied. No later
            // frame, final frame, OCR result, or fixed-delay assumption is used.
            if (frame.CaptureGeneration != startGeneration)
                return R2Fallback("session_changed");
            if (frame.HasFrameGap)
                return R2Fallback("frame_gap_unconfirmed");
            if (frame.FrameSequence <= 0)
            {
                lastFallback = "non_positive_frame_sequence";
                continue;
            }

            if (highestObservedSequence > 0 && frame.FrameSequence > highestObservedSequence + 1)
                return R2Fallback("frame_sequence_gap");
            if (frame.IsNewFrame && frame.FrameSequence <= highestObservedSequence)
            {
                lastFallback = "new_frame_reused_or_reversed_sequence";
                continue;
            }
            if (frame.FrameSequence > highestObservedSequence)
                highestObservedSequence = frame.FrameSequence;

            if (!frame.IsNewFrame || frame.FrameSequence <= lastFreshSequence)
            {
                lastFallback = "duplicate_or_non_new_frame";
                continue;
            }
            lastFreshSequence = frame.FrameSequence;

            if (frame.Features.Length != RequiredRoiCount)
            {
                previousReadable = null;
                stableReadableFrames = 0;
                Array.Clear(localStableFrames);
                lastFallback = "incomplete_roi_features";
                continue;
            }

            bool allBelowDarkTrough = true;
            for (int roi = 0; roi < RequiredRoiCount; roi++)
            {
                if (frame.Features[roi].Contrast >= P2DarkTroughMaxContrast)
                {
                    allBelowDarkTrough = false;
                    break;
                }
            }
            if (allBelowDarkTrough)
            {
                sawDarkTrough = true;
                previousReadable = null;
                stableReadableFrames = 0;
                Array.Clear(localStableFrames);
                lastFallback = "in_dark_trough";
                continue;
            }

            if (frame.VisibleRois != RequiredRoiCount || !frame.ValidBoundary)
            {
                previousReadable = null;
                stableReadableFrames = 0;
                Array.Clear(localStableFrames);
                lastFallback = "layout_not_12_roi";
                continue;
            }
            if (!sawDarkTrough)
            {
                previousReadable = null;
                stableReadableFrames = 0;
                Array.Clear(localStableFrames);
                lastFallback = "no_dark_trough_observed";
                continue;
            }

            bool allReadable = true;
            for (int roi = 0; roi < RequiredRoiCount; roi++)
            {
                if (frame.Features[roi].Contrast < P2MinReadableContrast)
                {
                    allReadable = false;
                    break;
                }
            }
            if (!allReadable)
            {
                previousReadable = null;
                stableReadableFrames = 0;
                Array.Clear(localStableFrames);
                lastFallback = "contrast_below_140";
                continue;
            }

            if (previousReadable is null)
            {
                previousReadable = frame;
                stableReadableFrames = 1;
                for (int roi = 0; roi < RequiredRoiCount; roi++)
                    localStableFrames[roi] = 1;
                lastFallback = "waiting_second_fresh_frame";
                continue;
            }

            double minIoU = double.MaxValue;
            int changedVsBefore = 0;
            double maxResidualOnChanged = 0.0;
            bool anyResidualViolation = false;
            for (int roi = 0; roi < RequiredRoiCount; roi++)
            {
                var prior = previousReadable.Features[roi];
                var current = frame.Features[roi];
                double pairIoU = ComputeStrokeIoU(prior, current);
                if (pairIoU < minIoU)
                    minIoU = pairIoU;
                localStableFrames[roi] = pairIoU >= P2MinConsecutiveIoU
                    ? localStableFrames[roi] + 1
                    : 1;

                double beforeIoU = ComputeStrokeIoU(before[roi], current);
                if (beforeIoU < P2MaxBeforeIoU)
                {
                    changedVsBefore++;
                    double oldResidual = ComputeOldStrokeResidualRatio(before[roi], current);
                    if (oldResidual > maxResidualOnChanged)
                        maxResidualOnChanged = oldResidual;
                    if (oldResidual > P2MaxBeforeIoU)
                        anyResidualViolation = true;
                }
            }

            stableReadableFrames = minIoU >= P2MinConsecutiveIoU
                ? stableReadableFrames + 1
                : 1;
            lastMinIoU = minIoU;
            lastMaxResidual = maxResidualOnChanged;
            lastChanged = changedVsBefore;

            int requiredGlobalStableFrames = selectedMode is "W" or "C" ? 4 : 2;
            bool localTimingReady = localStableFrames.All(x => x >= 3);
            bool residualReady = !anyResidualViolation;
            bool modeReady = selectedMode switch
            {
                "W" => stableReadableFrames >= requiredGlobalStableFrames,
                "A" => residualReady,
                "B" => localTimingReady,
                "C" => residualReady && localTimingReady && stableReadableFrames >= requiredGlobalStableFrames,
                _ => false
            };

            int requiredBaseStableFrames = selectedMode is "W" or "C" ? requiredGlobalStableFrames : 2;
            if (minIoU >= P2MinConsecutiveIoU &&
                changedVsBefore >= P2MinChangedRoisVsBefore &&
                stableReadableFrames >= requiredBaseStableFrames &&
                modeReady)
            {
                string reason = selectedMode switch
                {
                    "W" => "r2_w_p2_plus_two_extra_stable_fresh_frames",
                    "A" => "r2_a_old_stroke_residual_guard",
                    "B" => "r2_b_per_roi_local_timing_guard",
                    "C" => "r2_c_combined_w_a_b_guards",
                    _ => "r2_unknown"
                };
                return new(
                    Triggered: true,
                    SelectedFrameIndex: frame.FrameIndex,
                    SelectedFrameSequence: frame.FrameSequence,
                    SelectedElapsedMs: Math.Round(frame.ElapsedMs, 2),
                    VisibleRoisAtSelection: frame.VisibleRois,
                    FallbackOrReason: reason,
                    Deliverable: false,
                    DeliverableNote: "experimental_only_non_deliverable",
                    MinMetricAcrossRois: Math.Round(minIoU, 4),
                    MaxResidualAcrossRois: Math.Round(maxResidualOnChanged, 4),
                    ChangedRoisVsBefore: changedVsBefore);
            }

            lastFallback = changedVsBefore < P2MinChangedRoisVsBefore
                ? "insufficient_diff_vs_before"
                : minIoU < P2MinConsecutiveIoU
                    ? "iou_below_092"
                    : selectedMode is "A" or "C" && !residualReady
                        ? "old_stroke_residual_above_070"
                        : selectedMode is "B" or "C" && !localTimingReady
                            ? "local_value_timing_not_settled"
                            : stableReadableFrames < requiredGlobalStableFrames
                                ? "waiting_extra_stable_frames"
                                : "r2_guard_rejected";
            previousReadable = frame;
        }

        return new(
            Triggered: false,
            SelectedFrameIndex: null,
            SelectedFrameSequence: null,
            SelectedElapsedMs: null,
            VisibleRoisAtSelection: null,
            FallbackOrReason: lastFallback,
            Deliverable: false,
            DeliverableNote: "experimental_only_non_deliverable",
            MinMetricAcrossRois: lastMinIoU.HasValue ? Math.Round(lastMinIoU.Value, 4) : null,
            MaxResidualAcrossRois: lastMaxResidual.HasValue ? Math.Round(lastMaxResidual.Value, 4) : null,
            ChangedRoisVsBefore: lastChanged);
    }

    private static AlgorithmDecision R2Fallback(string reason) => new(
        Triggered: false,
        SelectedFrameIndex: null,
        SelectedFrameSequence: null,
        SelectedElapsedMs: null,
        VisibleRoisAtSelection: null,
        FallbackOrReason: reason,
        Deliverable: false,
        DeliverableNote: "experimental_only_non_deliverable",
        MinMetricAcrossRois: null,
        MaxResidualAcrossRois: null,
        ChangedRoisVsBefore: null);

    private static double ComputeOldStrokeResidualRatio(RoiFeatures before, RoiFeatures current)
    {
        int n = Math.Min(before.StrokeMask.Length, current.StrokeMask.Length);
        if (n == 0 || before.StrokeCount == 0)
            return 0.0;
        int residual = 0;
        int oldCount = 0;
        for (int i = 0; i < n; i++)
        {
            if (!before.StrokeMask[i])
                continue;
            oldCount++;
            if (current.StrokeMask[i])
                residual++;
        }
        return oldCount == 0 ? 0.0 : (double)residual / oldCount;
    }
}
