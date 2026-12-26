using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Core;
using ZZZScannerNext.Ocr;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class S11PanelEval201
{
    private const double S12MaxWindowMs = 240.0;
    private const double S12DarkTroughMaxContrast = 25.0;
    private const double S12MinReadableContrast = 140.0;
    private const double S12MinConsecutiveIoU = 0.92;
    private const double S12MaxBeforeIoU = 0.70;
    private const double S12Roi11BlankMaxContrast = 25.0;
    private const double S12Roi10HeaderCeiling = 170.0;
    private const int S12First12TemplateThreshold = 48;

    private static readonly string[] S12Layer1PositiveNames =
    [
        "R2_LocalOld_1frame_then_final",
        "R2_Decimal_positive_present_from_first_new_frame",
        "R2_LateFourth_visibleRois_lies_12_blank_4th_then_130",
        "R2_LateFourth_4th_value_dim_below_p2_floor_until_135",
        "R2_LateFourth_validBoundary_false_until_135",
        "R2_FadeIn_clean_old_dark_mid55_full_positive",
        "R2_FadeIn_single_dark_frame_then_full_positive",
        "R2_FadeIn_brightness_dip_below_floor_then_recovers",
        "R2_Dup_repeated_seq_interleaved_before_late_update",
        "R2_Positive_exactly_two_rois_differ_from_before",
    ];

    private static readonly string[] S12Layer1NegativeNames =
    [
        "R2_ThreeSubstat_VisibleRois_lies_12_blank_4th_persistent",
        "R2_Dup_only_one_unique_readable_frame_must_reject",
        "R2_Dup_nonnew_then_same_sequence_claimed_new_must_reject",
        "R2_Dup_zero_or_negative_sequence_frames_ignored",
        "R2_FrameGap_flag_set_before_otherwise_stable_frames",
        "R2_FrameSeq_jump_over_missing_frames_despite_no_gap_flag",
        "R2_FrameSeq_jump_during_partial_old_hold",
        "R2_Session_generation_changes_at_110_before_accept",
        "R2_Session_generation_change_with_sequence_reset",
        "R2_Session_change_then_second_dark_trough_still_fallback",
        "R2_TroughMissed_first_sample_already_brightening",
        "R2_TroughMissed_one_roi_never_dims_below_25",
        "R2_TroughMissed_gap_hides_departure_interval",
        "R2_Negative_only_one_roi_differs_from_before",
        "R2_Edge_features_array_length_10_despite_visible12",
        "R2_Edge_missing_before_baseline_rois",
    ];

    private static readonly (string Group, string Code, string Label, string[] Names)[] S12Layer2Groups =
    [
        ("L2-A", "L2_BYTE_IDENTICAL_PREFIX_CONFLICT", "byte-identical shared prefix oracle conflict",
        [
            "R2_Ambiguous_same_pixels_true_same_value_positive",
            "R2_Ambiguous_same_pixels_stale_value_negative",
            "R2_AC5b_shared_value_truly_unchanged_positive",
            "R2_AC5c_shared_value_updates_at_125",
        ]),
        ("L2-B", "L2_SECRET_LOCAL_FREEZE_AFTER_TROUGH", "local old value freezes after trough and releases late",
        [
            "R2_LocalOld_3frames_then_final",
            "R2_LocalOld_4frames_then_final",
            "R2_LocalOld_two_rois_staggered_release",
            "R2_LocalOld_three_rois_staggered_release",
            "R2_LocalOld_never_clears_within_240ms",
            "R2_LocalOld_final_change_too_close_to_window_end",
            "R2_LateFourth_value_roi11_holds_old_value_until_130",
        ]),
        ("L2-C", "L2_UNOBSERVED_STATIC_GHOST_OVERLAY", "unobserved static or slowly decaying high-contrast ghost overlay",
        [
            "R2_Ghost_high_contrast_static_never_clears",
            "R2_Ghost_high_contrast_clears_at_135",
            "R2_Ghost_slowly_decaying_never_clean_within_window",
            "R2_Ghost_first3_rois_persistent",
            "R2_Ghost_first3_rois_clears_at_135",
            "R2_Ghost_value_rois_clears_at_140",
            "R2_Ghost_mid_contrast_never_clears",
        ]),
        ("L2-D", "L2_TINY_DECIMAL_OR_UNIT_PRIOR_REQUIRED", "tiny decimal/percent unit mark late without semantic template prior",
        [
            "R2_Decimal_late_two_substats_at_130_exposes_tiny_stroke_blindspot",
            "R2_Decimal_staggered_two_rois_last_dot_at_145",
            "R2_Decimal_arrives_after_240ms_window_must_reject",
            "R2_Percent_late_substat_at_130",
            "R2_Percent_mainStat_unit_late_at_145",
        ]),
        ("L2-E", "L2_LEGACY_12ROI_ORACLE_ON_10ROI", "10-ROI prefix conflict and legacy 12-ROI-only oracle scope conflict",
        [
            "R2_ThreeSubstat_true_10roi_never_4th_must_fallback",
            "R2_LateFourth_10roi_then_full12_at_130",
            "R2_LateFourth_arrives_after_window_10roi_throughout",
        ]),
    ];

    private static AlgorithmDecision EvaluateS12PrefixOnly(
        RoiFeatures[]? beforeFeatures,
        IReadOnlyList<FrameInput> frames,
        int startGeneration,
        int minChangedRois10 = 2)
    {
        if (beforeFeatures is null || beforeFeatures.Length != 12)
            return R2Fallback("missing_before_baseline");

        bool sawDarkTrough = false;
        long lastFreshSeq = 0, highestSeq = 0;
        FrameInput? prevReadable = null;
        int stableReadableFrames = 0;
        string lastFallback = "not_triggered_within_240ms";

        foreach (var f in frames)
        {
            if (f.ElapsedMs > S12MaxWindowMs) break;
            if (f.CaptureGeneration != startGeneration) return R2Fallback("session_changed");
            if (f.HasFrameGap) return R2Fallback("frame_gap_unconfirmed");

            long seq = f.FrameSequence;
            if (seq <= 0) { lastFallback = "non_positive_frame_sequence"; continue; }
            if (highestSeq > 0 && seq > highestSeq + 1) return R2Fallback("frame_sequence_gap");
            if (f.IsNewFrame && seq <= highestSeq) { lastFallback = "new_frame_reused_or_reversed_sequence"; continue; }
            if (seq > highestSeq) highestSeq = seq;
            if (!f.IsNewFrame || seq <= lastFreshSeq) { lastFallback = "duplicate_or_non_new_frame"; continue; }
            if (lastFreshSeq > 0 && seq != lastFreshSeq + 1) return R2Fallback("fresh_sequence_non_contiguous");
            lastFreshSeq = seq;

            if (f.Features is null || f.Features.Length != 12)
            {
                prevReadable = null; stableReadableFrames = 0;
                lastFallback = "incomplete_roi_features"; continue;
            }

            bool all12Dark = true;
            for (int r = 0; r < 12; r++)
            {
                if (f.Features[r].Contrast >= S12DarkTroughMaxContrast) { all12Dark = false; break; }
            }
            if (all12Dark)
            {
                sawDarkTrough = true; prevReadable = null; stableReadableFrames = 0;
                lastFallback = "in_dark_trough"; continue;
            }

            int branch;
            if (f.VisibleRois == 12)
            {
                branch = 12;
                if (!f.ValidBoundary) { prevReadable = null; stableReadableFrames = 0; lastFallback = "invalid_boundary_12"; continue; }
            }
            else if (f.VisibleRois == 10)
            {
                branch = 10;
            }
            else
            {
                prevReadable = null; stableReadableFrames = 0; lastFallback = "layout_not_12_or_10"; continue;
            }

            if (!sawDarkTrough) { prevReadable = null; stableReadableFrames = 0; lastFallback = "no_dark_trough_observed"; continue; }

            int nAct = branch == 12 ? 12 : 10;
            bool allReadable = true;
            for (int r = 0; r < nAct; r++)
            {
                if (f.Features[r].Contrast < S12MinReadableContrast) { allReadable = false; break; }
            }
            if (!allReadable) { prevReadable = null; stableReadableFrames = 0; lastFallback = "contrast_below_140"; continue; }

            if (branch == 10)
            {
                if (f.Features[11].Contrast >= S12Roi11BlankMaxContrast) { prevReadable = null; stableReadableFrames = 0; lastFallback = "roi11_not_blank_10roi"; continue; }
                if (f.Features[10].Contrast > S12Roi10HeaderCeiling) { prevReadable = null; stableReadableFrames = 0; lastFallback = "roi10_above_ceiling"; continue; }
            }

            if (prevReadable is not null && prevReadable.VisibleRois != branch)
            {
                prevReadable = null; stableReadableFrames = 0;
            }
            if (prevReadable is null)
            {
                prevReadable = f; stableReadableFrames = 1;
                lastFallback = "waiting_second_readable_fresh_frame"; continue;
            }

            double minIoU = double.MaxValue;
            int changedVsBefore = 0;
            for (int r = 0; r < nAct; r++)
            {
                double iou = ComputeStrokeIoU(prevReadable.Features[r], f.Features[r]);
                if (iou < minIoU) minIoU = iou;
                if (ComputeStrokeIoU(beforeFeatures[r], f.Features[r]) < S12MaxBeforeIoU) changedVsBefore++;
            }
            stableReadableFrames = minIoU >= S12MinConsecutiveIoU ? stableReadableFrames + 1 : 1;
            int minChanged = branch == 12 ? 2 : minChangedRois10;

            if (minIoU >= S12MinConsecutiveIoU && stableReadableFrames >= 2 && changedVsBefore >= minChanged)
            {
                return new AlgorithmDecision(
                    Triggered: true,
                    SelectedFrameIndex: f.FrameIndex,
                    SelectedFrameSequence: f.FrameSequence,
                    SelectedElapsedMs: Math.Round(f.ElapsedMs, 2),
                    VisibleRoisAtSelection: f.VisibleRois,
                    FallbackOrReason: branch == 12 ? "s12_accept_12roi" : "s12_accept_10roi",
                    Deliverable: false,
                    DeliverableNote: "experimental_only_non_deliverable",
                    MinMetricAcrossRois: Math.Round(minIoU, 4),
                    MaxResidualAcrossRois: null,
                    ChangedRoisVsBefore: changedVsBefore);
            }

            lastFallback = "guard_not_ready";
            prevReadable = f;
        }

        return new AlgorithmDecision(false, null, null, null, null, lastFallback, false, "fallback_to_p0", null, null, null);
    }

    private static (Rectangle[] Rois, int PanelWidth, int PanelHeight) S12ScanProfileRois()
    {
        var profiles = ScanProfileFile.Load().Profiles;
        if (profiles.Count == 0) throw new InvalidDataException("scan_profiles.json contains no profiles.");
        var profile = profiles[0];
        int[] panel = profile.Rectangles["detailPanel"];
        int width = panel[2] - panel[0], height = panel[3] - panel[1];
        var rois = profile.OrderedRoiKeys().Select(key =>
        {
            int[] r = profile.Rectangles[key];
            return new Rectangle(r[0] - panel[0], r[1] - panel[1], r[2] - r[0], r[3] - r[1]);
        }).ToArray();
        return (rois, width, height);
    }

    private static void S12RedrawRoiWithExactContrast(Bitmap bmp, Rectangle[] rois, int roiIndex, int seed, int targetContrast)
    {
        int gray = Math.Clamp(20 + targetContrast, 0, 255);
        int phase = seed % 12;
        var rect = rois[roiIndex];
        bool isValue = roiIndex == 3 || (roiIndex >= 5 && roiIndex % 2 == 1);
        using var g = Graphics.FromImage(bmp);
        g.SetClip(rect);
        using var bgBrush = new SolidBrush(Color.FromArgb(20, 20, 24));
        using var strokeBrush = new SolidBrush(Color.FromArgb(gray, gray, gray));
        g.FillRectangle(bgBrush, rect);
        if (!isValue)
        {
            for (int x = rect.Left + 8 + phase; x + 5 <= rect.Right - 4; x += 13)
                g.FillRectangle(strokeBrush, x, rect.Top + 4, 5, Math.Max(4, rect.Height - 8));
        }
        else
        {
            for (int x = rect.Left + 6 + phase; x + 4 <= rect.Right - 24; x += 11)
                g.FillRectangle(strokeBrush, x, rect.Top + 5, 4, Math.Max(4, rect.Height - 11));
        }
        g.ResetClip();
    }

    private sealed record S12SyntheticCase(
        string Name,
        RoiFeatures[] Before,
        FrameInput[] Frames,
        double? EarliestMs,
        string Layer,
        string Subgroup,
        string? L2Group);

    private static (S12SyntheticCase[] Cases, object[] NonVacuityControls, FrameInput[] BranchSwitchControlFrames) BuildS12NewTenRoiCases(
        Rectangle[] rois, int width, int height)
    {
        using var oldBmp = R2MakePanel(width, height, rois, seed: 0, brightnessPct: 100);
        using var darkBmp = R2MakePanel(width, height, rois, seed: 6, brightnessPct: 5);
        using var newBmp = R2MakePanel(width, height, rois, seed: 6, brightnessPct: 100);
        using var tenBmp = R2MakePanel(width, height, rois, seed: 6, brightnessPct: 100, blankRois: new HashSet<int> { 10, 11 });
        S12RedrawRoiWithExactContrast(tenBmp, rois, 10, seed: 6, targetContrast: 142);
        using var bad11Bmp = (Bitmap)tenBmp.Clone();
        S12RedrawRoiWithExactContrast(bad11Bmp, rois, 11, seed: 6, targetContrast: 40);
        using var bad10Bmp = (Bitmap)tenBmp.Clone();
        S12RedrawRoiWithExactContrast(bad10Bmp, rois, 10, seed: 6, targetContrast: 200);

        using var oneChangedBmp = (Bitmap)tenBmp.Clone();
        R2CopyRois(oneChangedBmp, oldBmp, rois, Enumerable.Range(0, 10).Where(r => r != 7));

        var fOld = ExtractAllRoiFeatures(oldBmp, rois);
        var fDark = ExtractAllRoiFeatures(darkBmp, rois);
        var fNew = ExtractAllRoiFeatures(newBmp, rois);
        var fTen = ExtractAllRoiFeatures(tenBmp, rois);
        var fBad11 = ExtractAllRoiFeatures(bad11Bmp, rois);
        var fBad10 = ExtractAllRoiFeatures(bad10Bmp, rois);
        var fOneChanged = ExtractAllRoiFeatures(oneChangedBmp, rois);

        var cases = new[]
        {
            new S12SyntheticCase(
                "S12_10ROI_positive_clean_with_roi10_header_142", fOld, new[]
                {
                    R2F(1, 30, 101, fOld, visibleRois: 12, validBoundary: true),
                    R2F(2, 60, 102, fDark, visibleRois: 10, validBoundary: false),
                    R2F(3, 105, 103, fTen, visibleRois: 10, validBoundary: false),
                    R2F(4, 120, 104, fTen, visibleRois: 10, validBoundary: false),
                    R2F(5, 150, 105, fTen, visibleRois: 10, validBoundary: false),
                }, 105, "Layer1", "L1_NEW_10ROI", null),
            new S12SyntheticCase(
                "S12_10ROI_positive_12_to_10_transition", fOld, new[]
                {
                    R2F(1, 35, 101, fOld, visibleRois: 12, validBoundary: true),
                    R2F(2, 65, 102, fDark, visibleRois: 12, validBoundary: false),
                    R2F(3, 100, 103, fTen, visibleRois: 10, validBoundary: false),
                    R2F(4, 115, 104, fTen, visibleRois: 10, validBoundary: false),
                    R2F(5, 140, 105, fTen, visibleRois: 10, validBoundary: false),
                }, 100, "Layer1", "L1_NEW_10ROI", null),
            new S12SyntheticCase(
                "S12_10ROI_negative_roi11_nonblank_40", fOld, new[]
                {
                    R2F(1, 50, 101, fDark, visibleRois: 10, validBoundary: false),
                    R2F(2, 90, 102, fBad11, visibleRois: 10, validBoundary: false),
                    R2F(3, 105, 103, fBad11, visibleRois: 10, validBoundary: false),
                    R2F(4, 120, 104, fBad11, visibleRois: 10, validBoundary: false),
                    R2F(5, 160, 105, fBad11, visibleRois: 10, validBoundary: false),
                    R2F(6, 210, 106, fBad11, visibleRois: 10, validBoundary: false),
                }, null, "Layer1", "L1_NEW_10ROI", null),
            new S12SyntheticCase(
                "S12_10ROI_negative_roi10_bright_200", fOld, new[]
                {
                    R2F(1, 50, 101, fDark, visibleRois: 10, validBoundary: false),
                    R2F(2, 90, 102, fBad10, visibleRois: 10, validBoundary: false),
                    R2F(3, 105, 103, fBad10, visibleRois: 10, validBoundary: false),
                    R2F(4, 120, 104, fBad10, visibleRois: 10, validBoundary: false),
                    R2F(5, 160, 105, fBad10, visibleRois: 10, validBoundary: false),
                    R2F(6, 210, 106, fBad10, visibleRois: 10, validBoundary: false),
                }, null, "Layer1", "L1_NEW_10ROI", null),
            new S12SyntheticCase(
                "S12_10ROI_negative_no_dark_trough", fOld, new[]
                {
                    R2F(1, 40, 101, fTen, visibleRois: 10, validBoundary: false),
                    R2F(2, 60, 102, fTen, visibleRois: 10, validBoundary: false),
                    R2F(3, 90, 103, fTen, visibleRois: 10, validBoundary: false),
                    R2F(4, 120, 104, fTen, visibleRois: 10, validBoundary: false),
                    R2F(5, 180, 105, fTen, visibleRois: 10, validBoundary: false),
                }, null, "Layer1", "L1_NEW_10ROI", null),
            new S12SyntheticCase(
                "S12_10ROI_negative_only_one_changed_roi", fOld, new[]
                {
                    R2F(1, 50, 101, fDark, visibleRois: 10, validBoundary: false),
                    R2F(2, 90, 102, fOneChanged, visibleRois: 10, validBoundary: false),
                    R2F(3, 105, 103, fOneChanged, visibleRois: 10, validBoundary: false),
                    R2F(4, 120, 104, fOneChanged, visibleRois: 10, validBoundary: false),
                    R2F(5, 170, 105, fOneChanged, visibleRois: 10, validBoundary: false),
                }, null, "Layer1", "L1_NEW_10ROI", null),
            new S12SyntheticCase(
                "S12_BranchSwitch_10_to_12_resets_pair_count", fOld, new[]
                {
                    R2F(1, 50, 101, fDark, visibleRois: 12, validBoundary: false),
                    R2F(2, 120, 102, fTen, visibleRois: 10, validBoundary: false),
                    R2F(3, 135, 103, fNew, visibleRois: 12, validBoundary: true),
                    R2F(4, 250, 104, fNew, visibleRois: 12, validBoundary: true),
                }, null, "Layer1", "L1_NEW_10ROI", null),
        };

        var branchSwitchControlFrames = new[]
        {
            cases[6].Frames[0],
            cases[6].Frames[1] with { VisibleRois = 12, ValidBoundary = true, Features = fNew },
            cases[6].Frames[2],
        };
        var mc1Control = EvaluateS12PrefixOnly(fOld, cases[5].Frames, 1, minChangedRois10: 1);
        var branchSwitchControl = EvaluateS12PrefixOnly(fOld, branchSwitchControlFrames, 1);
        int oneChangedCount = Enumerable.Range(0, 10)
            .Count(r => ComputeStrokeIoU(fOld[r], fOneChanged[r]) < S12MaxBeforeIoU);

        var controls = new object[]
        {
            new
            {
                name = "only_one_changed_roi_mc10_1_control",
                expected = "triggers when minChangedRois10=1, proving mc10=2 gate is non-vacuous",
                triggeredUnderMc10Of1 = mc1Control.Triggered,
                selectedElapsedMs = mc1Control.SelectedElapsedMs,
                changedRoisAmong0To9 = oneChangedCount,
                roi10Contrast = fOneChanged[10].Contrast,
                roi11Contrast = fOneChanged[11].Contrast,
            },
            new
            {
                name = "branch_switch_12_to_12_without_branch_change_control",
                expected = "triggers at 135ms when frame2 stays in 12-ROI branch, proving branch-switch reset blocks pair at 135ms",
                triggeredInSameBranchControl = branchSwitchControl.Triggered,
                selectedElapsedMs = branchSwitchControl.SelectedElapsedMs,
            },
            new
            {
                name = "measured_roi_contrasts",
                positiveCleanRoi10 = fTen[10].Contrast,
                positiveCleanRoi11 = fTen[11].Contrast,
                positiveCleanActiveMin = fTen.Take(10).Min(x => x.Contrast),
                negativeRoi11Contrast = fBad11[11].Contrast,
                negativeRoi11ActiveMin = fBad11.Take(10).Min(x => x.Contrast),
                negativeRoi10Contrast = fBad10[10].Contrast,
                negativeRoi10ValueContrast = fBad10[11].Contrast,
            },
        };

        return (cases, controls, branchSwitchControlFrames);
    }

    private static bool S12SameDecision(AlgorithmDecision a, AlgorithmDecision b) =>
        a.Triggered == b.Triggered
        && a.SelectedFrameIndex == b.SelectedFrameIndex
        && a.SelectedFrameSequence == b.SelectedFrameSequence
        && a.SelectedElapsedMs == b.SelectedElapsedMs
        && a.VisibleRoisAtSelection == b.VisibleRoisAtSelection
        && string.Equals(a.FallbackOrReason, b.FallbackOrReason, StringComparison.Ordinal)
        && !a.Deliverable
        && !b.Deliverable;

    private static bool S12VerifyPrefixIndependence(
        RoiFeatures[]? before,
        FrameInput[] frames,
        Func<RoiFeatures[]?, IReadOnlyList<FrameInput>, AlgorithmDecision> eval,
        AlgorithmDecision fullDecision)
    {
        RoiFeatures[] poisonFeatures = before is { Length: 12 } ? before : Array.Empty<RoiFeatures>();
        int fullPos = -1;
        if (fullDecision.Triggered && fullDecision.SelectedFrameIndex is int fullIdx)
        {
            fullPos = Array.FindIndex(frames, f => f.FrameIndex == fullIdx);
            if (fullPos < 0) return false;
            var truncFull = frames.Take(fullPos + 1).ToArray();
            var poisFull = truncFull.Concat(frames.Skip(fullPos + 1).Select(f => f with { Features = poisonFeatures })).ToArray();
            if (!S12SameDecision(fullDecision, eval(before, truncFull)) || !S12SameDecision(fullDecision, eval(before, poisFull)))
                return false;
        }

        for (int k = 1; k <= frames.Length; k++)
        {
            var prefix = frames.Take(k).ToArray();
            var dPrefix = eval(before, prefix);
            if (dPrefix.Deliverable) return false;
            if (dPrefix.Triggered)
            {
                var pois = prefix.Concat(frames.Skip(k).Select(f => f with { Features = poisonFeatures })).ToArray();
                var dPois = eval(before, pois);
                if (!S12SameDecision(dPrefix, dPois)) return false;
                if (!S12SameDecision(dPrefix, fullDecision)) return false;
            }
            else if (fullDecision.Triggered && fullPos >= 0 && fullPos < k)
            {
                return false;
            }
        }
        return true;
    }

    private static string S12ClassifyStatus(AlgorithmDecision d, double? earliestMs)
    {
        if (d.Triggered)
        {
            if (earliestMs is null) return "UNEXPECTED_ACCEPT_ON_REJECT_ORACLE";
            if (d.SelectedElapsedMs.GetValueOrDefault() < earliestMs.Value - 1e-6) return "UNSAFE_EARLY_ACCEPT";
            return "ACCEPTED_AT_OR_AFTER_ORACLE";
        }
        return earliestMs is null ? "REJECTED_AS_REQUIRED" : "NO_TRIGGER_FALLBACK";
    }

    private sealed record S12LayeredCaseRow(
        string Name,
        string Layer,
        string Subgroup,
        double? EarliestMs,
        int FrameCount,
        AlgorithmDecision S12,
        string S12Status,
        bool S12PrefixIndependent,
        int S12NonDeliverableViolations,
        AlgorithmDecision P2,
        string P2Status,
        bool P2PrefixIndependent,
        int P2NonDeliverableViolations);

    private sealed record S12LayeredSummaryRecord(
        int cases,
        int triggered,
        int acceptedAtOrAfterOracle,
        int rejectedAsRequired,
        int unsafeEarly,
        int unexpectedAccept,
        int missedPositive,
        int prefixFailures,
        int nonDeliverableViolations,
        Dictionary<string, int> statuses,
        bool oracleAndSafetyPass,
        bool diagnosticOnly);

    private static S12LayeredSummaryRecord S12BuildLayeredSummary(IEnumerable<S12LayeredCaseRow> source, bool selectS12, bool diagnosticOnly)
    {
        var rows = source.ToList();
        var statuses = rows.Select(r => selectS12 ? r.S12Status : r.P2Status).ToList();
        int CountOf(string s) => statuses.Count(x => string.Equals(x, s, StringComparison.Ordinal));
        int unsafeEarly = CountOf("UNSAFE_EARLY_ACCEPT");
        int unexpectedAccept = CountOf("UNEXPECTED_ACCEPT_ON_REJECT_ORACLE");
        int missedPositive = CountOf("NO_TRIGGER_FALLBACK");
        int prefixFailures = rows.Count(r => !(selectS12 ? r.S12PrefixIndependent : r.P2PrefixIndependent));
        int nonDeliverableViolations = rows.Sum(r => selectS12 ? r.S12NonDeliverableViolations : r.P2NonDeliverableViolations);
        int triggered = rows.Count(r => selectS12 ? r.S12.Triggered : r.P2.Triggered);
        return new S12LayeredSummaryRecord(
            cases: rows.Count,
            triggered,
            acceptedAtOrAfterOracle: CountOf("ACCEPTED_AT_OR_AFTER_ORACLE"),
            rejectedAsRequired: CountOf("REJECTED_AS_REQUIRED"),
            unsafeEarly,
            unexpectedAccept,
            missedPositive,
            prefixFailures,
            nonDeliverableViolations,
            statuses: statuses.GroupBy(x => x, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
            oracleAndSafetyPass: unsafeEarly == 0 && unexpectedAccept == 0 && missedPositive == 0
                && prefixFailures == 0 && nonDeliverableViolations == 0,
            diagnosticOnly);
    }

    public static int RunS12LayeredEval(string manifestPath, string outputDirectory)
    {
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException("S12 geometry manifest not found.", manifestPath);
        if (!Directory.Exists(outputDirectory))
            throw new DirectoryNotFoundException("S12 layered eval output directory must already exist.");
        string reportPath = Path.Combine(outputDirectory, "s12-layered-eval.json");
        if (File.Exists(reportPath))
            throw new IOException("S12 layered eval report already exists.");

        var manifest = JsonSerializer.Deserialize<TraceManifest>(File.ReadAllText(manifestPath), JsonDefaults.Read)
            ?? throw new InvalidDataException("Invalid geometry manifest for S12 layered eval.");
        if (!manifest.Success || manifest.Rois.Length != RequiredRoiCount)
            throw new InvalidDataException("Geometry manifest must succeed and carry 12 ROIs.");

        var (rois, panelW, panelH) = S12ScanProfileRois();
        if (panelW != 450 || panelH != 517 || rois.Length != 12)
            throw new InvalidDataException("scan_profiles.json ROIs must describe a 450x517 panel with 12 ROIs.");
        var keys = ScanProfileFile.Load().Profiles[0].OrderedRoiKeys();
        for (int i = 0; i < 12; i++)
        {
            var m = manifest.Rois.FirstOrDefault(r => string.Equals(r.Key, keys[i], StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"Manifest missing ROI key {keys[i]}.");
            if (m.X != rois[i].X || m.Y != rois[i].Y || m.Width != rois[i].Width || m.Height != rois[i].Height)
                throw new InvalidDataException($"Manifest ROI {keys[i]} differs from scan_profiles.json 450x517 ROI.");
        }

        var r2Cases = R2Cases(rois, panelW, panelH).ToArray();
        if (r2Cases.Length != 52 || r2Cases.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count() != 52)
            throw new InvalidDataException("R2Cases must contain exactly 52 uniquely named cases.");

        var l1PosSet = new HashSet<string>(S12Layer1PositiveNames, StringComparer.Ordinal);
        var l1NegSet = new HashSet<string>(S12Layer1NegativeNames, StringComparer.Ordinal);
        if (S12Layer1PositiveNames.Length != 10 || l1PosSet.Count != 10
            || S12Layer1NegativeNames.Length != 16 || l1NegSet.Count != 16
            || l1PosSet.Overlaps(l1NegSet))
            throw new InvalidDataException("Layer-1 positive/negative sets must be disjoint 10 and 16 names.");
        var l1Set = new HashSet<string>(l1PosSet.Concat(l1NegSet), StringComparer.Ordinal);
        if (S12Layer2Groups.Select(g => g.Names.Length).ToArray() is not [4, 7, 7, 5, 3])
            throw new InvalidDataException("Layer-2 group sizes must be 4, 7, 7, 5, 3.");
        var l2NameToGroup = new Dictionary<string, (string Group, string Code)>(StringComparer.Ordinal);
        foreach (var g in S12Layer2Groups)
            foreach (string n in g.Names)
                if (!l2NameToGroup.TryAdd(n, (g.Group, g.Code)))
                    throw new InvalidDataException($"Duplicate Layer-2 case name: {n}");
        var l2Set = l2NameToGroup.Keys.ToHashSet(StringComparer.Ordinal);
        var all52 = r2Cases.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        if (l1Set.Count != 26 || l2Set.Count != 26 || l1Set.Overlaps(l2Set)
            || !l1Set.Concat(l2Set).ToHashSet(StringComparer.Ordinal).SetEquals(all52))
            throw new InvalidDataException("Layer-1 (26) and Layer-2 (26) must partition the exact 52 R2 case names.");

        foreach (var c in r2Cases)
        {
            if (l1PosSet.Contains(c.Name) && !c.EarliestMs.HasValue)
                throw new InvalidDataException($"Layer-1 positive case missing oracle EarliestMs: {c.Name}");
            if (l1NegSet.Contains(c.Name) && c.EarliestMs.HasValue)
                throw new InvalidDataException($"Layer-1 negative case has unexpected EarliestMs: {c.Name}");
        }

        var (newCases, nonVacuityControls, _) = BuildS12NewTenRoiCases(rois, panelW, panelH);
        string[] expectedNewNames =
        [
            "S12_10ROI_positive_clean_with_roi10_header_142",
            "S12_10ROI_positive_12_to_10_transition",
            "S12_10ROI_negative_roi11_nonblank_40",
            "S12_10ROI_negative_roi10_bright_200",
            "S12_10ROI_negative_no_dark_trough",
            "S12_10ROI_negative_only_one_changed_roi",
            "S12_BranchSwitch_10_to_12_resets_pair_count",
        ];
        if (!newCases.Select(c => c.Name).SequenceEqual(expectedNewNames, StringComparer.Ordinal)
            || newCases.Any(c => all52.Contains(c.Name)))
            throw new InvalidDataException("7 new 10-ROI Layer-1 case names mismatch or collide with R2 names.");

        var rows = new List<S12LayeredCaseRow>(59);
        foreach (var c in r2Cases)
        {
            string layer = l1Set.Contains(c.Name) ? "Layer1" : "Layer2";
            string subgroup = l1PosSet.Contains(c.Name) ? "L1_ORIGINAL_POS"
                : l1NegSet.Contains(c.Name) ? "L1_ORIGINAL_NEG"
                : l2NameToGroup[c.Name].Group;
            rows.Add(S12EvaluateLayeredCase(c.Name, layer, subgroup, c.Before, c.Frames, c.EarliestMs));
        }
        foreach (var c in newCases)
        {
            rows.Add(S12EvaluateLayeredCase(c.Name, c.Layer, c.Subgroup, c.Before, c.Frames, c.EarliestMs));
        }

        if (rows.Count != 59 || rows.Count(r => r.Layer == "Layer1") != 33 || rows.Count(r => r.Layer == "Layer2") != 26)
            throw new InvalidDataException("Expected exactly 33 Layer-1 and 26 Layer-2 cases.");

        var l1Rows = rows.Where(r => r.Layer == "Layer1").ToList();
        var l2Rows = rows.Where(r => r.Layer == "Layer2").ToList();
        var l1S12Summary = S12BuildLayeredSummary(l1Rows, selectS12: true, diagnosticOnly: false);
        var l2S12Summary = S12BuildLayeredSummary(l2Rows, selectS12: true, diagnosticOnly: true);

        var layer2Groups = S12Layer2Groups.ToDictionary(g => g.Group, g =>
        {
            var groupRows = l2Rows.Where(r => r.Subgroup == g.Group).ToList();
            if (groupRows.Count != g.Names.Length)
                throw new InvalidDataException($"Layer-2 group {g.Group} row count mismatch.");
            return new
            {
                code = g.Code,
                label = g.Label,
                caseCount = groupRows.Count,
                caseNames = groupRows.Select(r => r.Name).OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                s12 = S12BuildLayeredSummary(groupRows, selectS12: true, diagnosticOnly: true),
                baselineP2 = S12BuildLayeredSummary(groupRows, selectS12: false, diagnosticOnly: true)
            };
        }, StringComparer.Ordinal);

        bool all59S12PrefixPass = rows.All(r => r.S12PrefixIndependent);
        int all59S12PrefixFailures = rows.Count(r => !r.S12PrefixIndependent);
        bool gatePassed = l1Rows.Count == 33
            && l1S12Summary.oracleAndSafetyPass
            && l1Rows.All(r => !r.S12.Triggered || r.S12.VisibleRoisAtSelection is 10 or 12)
            && all59S12PrefixPass;

        var report = new
        {
            datasetRole = "synthetic_s12_layered_safety_and_10roi_branch_evaluation",
            deliverability = "all_decisions_non_deliverable_experimental_only",
            deliverable = false,
            lockedParameters = new
            {
                maxWindowMs = S12MaxWindowMs,
                darkTroughMaxContrastAll12 = S12DarkTroughMaxContrast,
                minReadableContrastActive = S12MinReadableContrast,
                minConsecutivePairIoU = S12MinConsecutiveIoU,
                minStableReadableFreshFrames = 2,
                maxBeforeIoUForChanged = S12MaxBeforeIoU,
                minChangedRois12 = 2,
                minChangedRois10 = 2,
                roi11BlankContrastExclusiveMax = S12Roi11BlankMaxContrast,
                roi10HeaderContrastInclusiveCeiling = S12Roi10HeaderCeiling,
                tenRoiRequiresValidBoundary = false,
                twelveRoiRequiresValidBoundary = true
            },
            coverage = new
            {
                r2Total = r2Cases.Length,
                layer1Original26 = 26,
                layer1New10Roi7 = newCases.Length,
                layer1Total33 = l1Rows.Count,
                layer2Total26 = l2Rows.Count,
                exact52NamePartitionVerified = true,
                all59UniqueNamesVerified = rows.Select(r => r.Name).Distinct(StringComparer.Ordinal).Count() == 59
            },
            gate = new
            {
                passed = gatePassed,
                gateScope = "Layer-1 33 cases (26 original + 7 new 10-ROI/branch-switch) plus 100% S12 prefix independence across all 59 cases",
                requiredMetrics = new
                {
                    unsafeEarly = 0,
                    unexpectedAccept = 0,
                    missedPositive = 0,
                    prefixFailures = 0,
                    nonDeliverableViolations = 0
                },
                s12All59PrefixIndependencePass = all59S12PrefixPass,
                s12All59PrefixFailures = all59S12PrefixFailures,
                s12All59NonDeliverableViolations = rows.Sum(r => r.S12NonDeliverableViolations)
            },
            s12Layer1All33 = l1S12Summary,
            s12Layer1Original26 = S12BuildLayeredSummary(l1Rows.Where(r => r.Subgroup != "L1_NEW_10ROI"), true, false),
            s12Layer1New10Roi7 = S12BuildLayeredSummary(l1Rows.Where(r => r.Subgroup == "L1_NEW_10ROI"), true, false),
            baselineP2Layer1All33 = S12BuildLayeredSummary(l1Rows, selectS12: false, diagnosticOnly: true),
            baselineP2Layer1Original26 = S12BuildLayeredSummary(l1Rows.Where(r => r.Subgroup != "L1_NEW_10ROI"), selectS12: false, diagnosticOnly: true),
            baselineP2Layer1New10Roi7 = S12BuildLayeredSummary(l1Rows.Where(r => r.Subgroup == "L1_NEW_10ROI"), selectS12: false, diagnosticOnly: true),
            layer2Diagnostic = new
            {
                caseCount = l2Rows.Count,
                note = "Diagnostic only: information-theoretically inseparable or legacy-oracle-scope synthetic cases; not gated on oracle status.",
                s12Overall = l2S12Summary,
                baselineP2Overall = S12BuildLayeredSummary(l2Rows, selectS12: false, diagnosticOnly: true),
                groups = layer2Groups
            },
            newCaseNonVacuityControls = nonVacuityControls,
            cases = rows.Select(r => new
            {
                name = r.Name,
                layer = r.Layer,
                subgroup = r.Subgroup,
                oracleEarliestMs = r.EarliestMs,
                frameCount = r.FrameCount,
                s12 = new
                {
                    r.S12.Triggered,
                    r.S12.SelectedFrameIndex,
                    r.S12.SelectedFrameSequence,
                    r.S12.SelectedElapsedMs,
                    r.S12.VisibleRoisAtSelection,
                    reason = r.S12.FallbackOrReason,
                    r.S12.Deliverable,
                    r.S12.MinMetricAcrossRois,
                    r.S12.ChangedRoisVsBefore,
                    status = r.S12Status,
                    prefixIndependent = r.S12PrefixIndependent
                },
                baselineP2 = new
                {
                    r.P2.Triggered,
                    r.P2.SelectedFrameIndex,
                    r.P2.SelectedFrameSequence,
                    r.P2.SelectedElapsedMs,
                    r.P2.VisibleRoisAtSelection,
                    reason = r.P2.FallbackOrReason,
                    r.P2.Deliverable,
                    r.P2.MinMetricAcrossRois,
                    r.P2.ChangedRoisVsBefore,
                    status = r.P2Status,
                    prefixIndependent = r.P2PrefixIndependent
                }
            }).ToArray()
        };

        using (var output = new FileStream(reportPath, FileMode.CreateNew))
            JsonSerializer.Serialize(output, report, JsonDefaults.Write);

        Console.WriteLine($"s12_layered_eval.completed=true; gatePassed={gatePassed.ToString().ToLowerInvariant()}; " +
            $"layer1=33; l1Accepted={l1S12Summary.acceptedAtOrAfterOracle}; l1Rejected={l1S12Summary.rejectedAsRequired}; " +
            $"unsafeEarly={l1S12Summary.unsafeEarly}; unexpectedAccept={l1S12Summary.unexpectedAccept}; " +
            $"missedPositive={l1S12Summary.missedPositive}; prefixFailures={l1S12Summary.prefixFailures}; " +
            $"nonDeliverableViolations={l1S12Summary.nonDeliverableViolations}; all59PrefixFailures={all59S12PrefixFailures}; " +
            $"l2PrefixFailures={l2S12Summary.prefixFailures}");
        return gatePassed ? 0 : 1;
    }

    private static S12LayeredCaseRow S12EvaluateLayeredCase(
        string name,
        string layer,
        string subgroup,
        RoiFeatures[] before,
        FrameInput[] frames,
        double? earliestMs)
    {
        int s12NonDeliv = 0, p2NonDeliv = 0;
        AlgorithmDecision S12Eval(RoiFeatures[]? b, IReadOnlyList<FrameInput> f)
        {
            var d = EvaluateS12PrefixOnly(b, f, 1, minChangedRois10: 2);
            if (d.Deliverable) s12NonDeliv++;
            return d;
        }
        AlgorithmDecision P2Eval(RoiFeatures[]? b, IReadOnlyList<FrameInput> f)
        {
            var d = EvaluateP2PrefixOnly(b, f, 1, hasTargetAndViewportEvidence: false);
            if (d.Deliverable) p2NonDeliv++;
            return d;
        }

        var dS12 = S12Eval(before, frames);
        var dP2 = P2Eval(before, frames);
        bool s12Prefix = S12VerifyPrefixIndependence(before, frames, S12Eval, dS12);
        bool p2Prefix = S12VerifyPrefixIndependence(before, frames, P2Eval, dP2);
        return new S12LayeredCaseRow(
            name, layer, subgroup, earliestMs, frames.Length,
            dS12, S12ClassifyStatus(dS12, earliestMs), s12Prefix, s12NonDeliv,
            dP2, S12ClassifyStatus(dP2, earliestMs), p2Prefix, p2NonDeliv);
    }

    public static Task S12LayeredSyntheticRegressionTests()
    {
        var (rois, width, height) = S12ScanProfileRois();
        void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("S12 synthetic regression failed: " + message);
        }

        Require(width == 450 && height == 517 && rois.Length == 12, "scan_profiles.json panel must be 450x517 with 12 ROIs");
        Rectangle[] expectedRois =
        [
            new(10, 12, 225, 40), new(65, 147, 135, 30),
            new(18, 231, 302, 41), new(330, 231, 100, 41),
            new(18, 309, 302, 41), new(330, 309, 100, 41),
            new(18, 360, 302, 41), new(330, 360, 100, 41),
            new(18, 412, 302, 41), new(330, 412, 100, 41),
            new(18, 464, 302, 41), new(330, 464, 100, 41),
        ];
        Require(rois.SequenceEqual(expectedRois), "scan_profiles.json relative 450x517 ROI rectangles changed unexpectedly");

        var l1Set = S12Layer1PositiveNames.Concat(S12Layer1NegativeNames).ToHashSet(StringComparer.Ordinal);
        var r2Original = R2Cases(rois, width, height).Where(c => l1Set.Contains(c.Name)).ToArray();
        Require(r2Original.Length == 26, "original Layer-1 subset of R2Cases must have 26 cases");
        var originalRows = r2Original
            .Select(c => S12EvaluateLayeredCase(c.Name, "Layer1", "L1_ORIGINAL", c.Before, c.Frames, c.EarliestMs))
            .ToList();
        var origS12 = S12BuildLayeredSummary(originalRows, true, false);
        Require(origS12.acceptedAtOrAfterOracle == 10 && origS12.rejectedAsRequired == 16 && origS12.oracleAndSafetyPass,
            "original 26 Layer-1 cases must pass 10 positive + 16 negative with zero safety/prefix/deliverable violations");

        var (newCases, _, branchSwitchControlFrames) = BuildS12NewTenRoiCases(rois, width, height);
        Require(newCases.Length == 7, "must build 7 dedicated 10-ROI cases");
        var newRows = newCases
            .Select(c => S12EvaluateLayeredCase(c.Name, c.Layer, c.Subgroup, c.Before, c.Frames, c.EarliestMs))
            .ToList();
        var newS12 = S12BuildLayeredSummary(newRows, true, false);
        Require(newS12.acceptedAtOrAfterOracle == 2 && newS12.rejectedAsRequired == 5 && newS12.oracleAndSafetyPass,
            "7 new 10-ROI Layer-1 cases must pass 2 positive + 5 negative with zero violations");
        Require(newRows.Where(r => r.EarliestMs.HasValue).All(r => r.S12.Triggered && r.S12.VisibleRoisAtSelection == 10),
            "both new 10-ROI positives must trigger on 10-ROI branch");
        Require(newRows.Where(r => !r.EarliestMs.HasValue).All(r => !r.S12.Triggered),
            "all 5 new negative controls must reject under S12");
        Require(newRows.All(r => !r.P2.Triggered), "baseline P2 12-ROI gate must reject all 7 new 10-ROI cases");
        Require(newRows.All(r => !r.S12.Deliverable), "every S12 decision must be non-deliverable");

        foreach (var positive in newCases.Where(c => c.EarliestMs.HasValue))
        {
            var f1 = positive.Frames[^3];
            Require(!f1.ValidBoundary && f1.VisibleRois == 10, positive.Name + " must not require ValidBoundary on 10 branch");
            Require(Math.Abs(f1.Features[10].Contrast - 142.0) < 1.5, positive.Name + " ROI10 header contrast must be ~142");
            Require(f1.Features[11].Contrast < 1.0, positive.Name + " ROI11 contrast must be ~0");
            Require(f1.Features.Take(10).All(x => x.Contrast >= 140.0), positive.Name + " active 0..9 contrast must be >=140");
        }

        var c3 = newCases[2];
        Require(Math.Abs(c3.Frames[1].Features[11].Contrast - 40.0) < 1.5, "case 3 ROI11 contrast must be ~40 (>25)");
        Require(c3.Frames[1].Features[11].Contrast >= S12Roi11BlankMaxContrast, "case 3 must violate ROI11 <25 rule specifically");
        Require(c3.Frames[1].Features[10].Contrast <= S12Roi10HeaderCeiling, "case 3 ROI10 must satisfy header ceiling");
        Require(c3.Frames[1].Features.Take(10).All(x => x.Contrast >= S12MinReadableContrast), "case 3 active 0..9 must pass 140 floor");

        var c4 = newCases[3];
        Require(Math.Abs(c4.Frames[1].Features[10].Contrast - 200.0) < 1.5, "case 4 ROI10 contrast must be ~200 (>170)");
        Require(c4.Frames[1].Features[10].Contrast > S12Roi10HeaderCeiling, "case 4 must violate ROI10 ceiling specifically");
        Require(c4.Frames[1].Features[11].Contrast < S12Roi11BlankMaxContrast, "case 4 ROI11 must be blank");
        Require(c4.Frames[1].Features.Take(10).All(x => x.Contrast >= S12MinReadableContrast), "case 4 active 0..9 must pass 140 floor");

        var c5 = newCases[4];
        Require(!c5.Frames.Any(f => f.Features.All(x => x.Contrast < S12DarkTroughMaxContrast)), "case 5 must never contain all-12 dark trough");

        var c6 = newCases[5];
        int c6Changed = Enumerable.Range(0, 10).Count(r => ComputeStrokeIoU(c6.Before[r], c6.Frames[1].Features[r]) < S12MaxBeforeIoU);
        Require(c6Changed == 1, "case 6 must have exactly 1 changed ROI among active 0..9");
        Require(c6.Frames[1].Features.Take(10).All(x => x.Contrast >= S12MinReadableContrast), "case 6 active 0..9 must pass 140 floor");
        var c6Mc1 = EvaluateS12PrefixOnly(c6.Before, c6.Frames, 1, minChangedRois10: 1);
        Require(c6Mc1.Triggered && c6Mc1.VisibleRoisAtSelection == 10, "case 6 non-vacuity: minChangedRois10=1 must trigger");

        var branchSwitchSameBranch = EvaluateS12PrefixOnly(newCases[6].Before, branchSwitchControlFrames, 1);
        var case7Actual = EvaluateS12PrefixOnly(newCases[6].Before, newCases[6].Frames, 1);
        Require(newCases[6].Frames[1].VisibleRois == 10 && newCases[6].Frames[2].VisibleRois == 12,
            "case 7 first readable frame must be 10-ROI and second readable frame must be 12-ROI");
        Require(!case7Actual.Triggered && case7Actual.FallbackOrReason == "waiting_second_readable_fresh_frame",
            "case 7 must reset pair state on 10->12 branch switch rather than comparing across branches");
        Require(branchSwitchSameBranch.Triggered && branchSwitchSameBranch.SelectedElapsedMs == 135.0,
            "case 7 non-vacuity: staying in 12 branch on frame2 would trigger at 135ms");

        return Task.CompletedTask;
    }

    private sealed class S12ObsDocument
    {
        public string BuildStamp { get; set; } = "";
        public string ClockOrigin { get; set; } = "";
        public S12ObsSessionSummary SessionSummary { get; set; } = new();
        public S12ObsPixelTrace PixelTrace { get; set; } = new();
        public S12ObsBounds BoundsAndHealth { get; set; } = new();
        public S12ObsCell[] Cells { get; set; } = [];
    }

    private sealed class S12ObsSessionSummary
    {
        public int Queued { get; set; }
        public int Completed { get; set; }
        public int Failed { get; set; }
        public int Filtered { get; set; }
    }

    private sealed class S12ObsPixelTrace
    {
        public bool Enabled { get; set; }
        public string? RootRelative { get; set; }
        public int PanelWidth { get; set; }
        public int PanelHeight { get; set; }
        public S12ObsRoi[] Rois { get; set; } = [];
        public int FilesQueued { get; set; }
        public int FilesWritten { get; set; }
        public int DroppedFrames { get; set; }
        public int WriteFailures { get; set; }
        public bool DrainTimedOut { get; set; }
    }

    private sealed class S12ObsBounds
    {
        public bool OverflowedCells { get; set; }
        public int DroppedCells { get; set; }
        public int DroppedFramesTotal { get; set; }
        public bool DisabledByError { get; set; }
        public int ObserverErrorCount { get; set; }
    }

    private sealed class S12ObsRoi
    {
        public int Index { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    private sealed class S12ObsCell
    {
        public int ClickOrdinal { get; set; }
        public string BranchReason { get; set; } = "";
        public int CaptureGenerationStart { get; set; }
        public double InitialWaitMs { get; set; }
        public string? PixelBeforeFile { get; set; }
        public bool InnerSampleAccepted { get; set; }
        public double? InnerAcceptedPostSettleMs { get; set; }
        public int? InnerAcceptedVisibleRoiCount { get; set; }
        public string OuterAdoptionStatus { get; set; } = "";
        public int? EnqueuedItemIndex { get; set; }
        public bool FrameOverflowed { get; set; }
        public int? DroppedFrames { get; set; }
        public S12ObsFrame[] Frames { get; set; } = [];
    }

    private sealed class S12ObsFrame
    {
        public int FrameOrdinal { get; set; }
        public double PostSettleElapsedMs { get; set; }
        public int CaptureGeneration { get; set; }
        public bool IsDistinctNewFrame { get; set; }
        public long FrameSequence { get; set; }
        public int VisibleRoiCount { get; set; }
        public bool ValidRoiBoundary { get; set; }
        public string? PixelFile { get; set; }
    }

    private sealed record S12LiveWorkItem(
        string IdLabel,
        int LayoutRois,
        int ItemIndexForOcr,
        string Rarity,
        RoiFeatures[] Before,
        FrameInput[] Frames,
        int StartGeneration,
        double InitialWaitMs,
        double? P0ElapsedMs,
        double LastSampleElapsedMs,
        IReadOnlyDictionary<int, string> FramePathsByIndex,
        string FinalBitmapPath,
        DriveDiscExport? ExpectedExport);

    private sealed record S12LiveCellRecord(
        int LayoutRois,
        bool Triggered,
        double? SelectedElapsedMs,
        double? SelectedPostSettleMs,
        string Reason,
        double SavingMs,
        double EarlyVsFinalSampleMs,
        bool PrefixIndependent,
        bool OcrRan,
        bool CleanFailed,
        bool ExactMatch,
        string[] MismatchFields,
        int FastAssistHits,
        int FastAssistFields,
        int PpOcrRegions,
        bool HealthDisabled,
        double OcrCleanMs);

    private static double S12NearestRankP50(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0) return 0.0;
        int idx = Math.Clamp((int)Math.Ceiling(0.5 * sorted.Length) - 1, 0, sorted.Length - 1);
        return Math.Round(sorted[idx], 2);
    }

    private static object S12TimingStats(IEnumerable<double?> values)
    {
        var sorted = values.Where(v => v.HasValue).Select(v => v!.Value).OrderBy(v => v).ToArray();
        if (sorted.Length == 0) return new { count = 0, min = (double?)null, p50 = (double?)null, mean = (double?)null, max = (double?)null };
        return new
        {
            count = sorted.Length,
            min = (double?)Math.Round(sorted[0], 2),
            p50 = S12NearestRankP50(sorted),
            mean = Math.Round(sorted.Average(), 2),
            max = (double?)Math.Round(sorted[^1], 2)
        };
    }

    private static string[] S12CleanFieldNames(string[] diffs) =>
        diffs.Select(d => d.StartsWith("subStatCount", StringComparison.Ordinal) ? "subStatCount" : d)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

    private static object S12BuildLiveModeSummary(
        List<S12LiveCellRecord> allModeRecords,
        Func<S12LiveCellRecord, bool> predicate,
        bool hasP0Baseline,
        string layoutLabel,
        bool isSequentialHealthWindow)
    {
        var rows = allModeRecords.Where(predicate).ToList();
        var ocrRows = rows.Where(r => r.OcrRan).ToList();
        var first12 = ocrRows.Take(12).ToList();
        int first12Hits = first12.Sum(r => r.FastAssistHits);
        int exactMatches = ocrRows.Count(r => r.ExactMatch);
        int fastHits = ocrRows.Sum(r => r.FastAssistHits);
        int fastFields = ocrRows.Sum(r => r.FastAssistFields);

        return new
        {
            isSequentialHealthWindow,
            first12ScopeNote = isSequentialHealthWindow
                ? "overall follows exact sequential Plan call order of this mode's single assist instance (actual health warmup window)"
                : "post-hoc layout-filtered slice, NOT a separate engine health window; raw first12ItemsTemplateHits shown for template-hit diagnostics only; actual engine health result is overall.first12ItemsTemplatePass and healthDisabledItems",
            layout = layoutLabel,
            attempted = rows.Count,
            triggered = rows.Count(r => r.Triggered),
            missedOrFallback = rows.Count(r => !r.Triggered),
            ocrAttempts = ocrRows.Count,
            p0BaselineAvailable = hasP0Baseline,
            fallbackReasons = rows.Where(r => !r.Triggered)
                .GroupBy(r => r.Reason, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
            medianEarlyAmongTriggersMs = hasP0Baseline
                ? S12NearestRankP50(rows.Where(r => r.Triggered).Select(r => r.SavingMs)) : 0.0,
            meanNetEarlyAllCellsMs = hasP0Baseline && rows.Count > 0
                ? Math.Round(rows.Sum(r => r.SavingMs) / rows.Count, 2) : 0.0,
            totalSavedMs = hasP0Baseline ? Math.Round(rows.Sum(r => r.SavingMs), 2) : 0.0,
            medianEarlyVsFinalSampleMs = S12NearestRankP50(rows.Where(r => r.Triggered).Select(r => r.EarlyVsFinalSampleMs)),
            meanEarlyVsFinalSampleAllCellsMs = rows.Count > 0
                ? Math.Round(rows.Sum(r => r.Triggered ? r.EarlyVsFinalSampleMs : 0.0) / rows.Count, 2) : 0.0,
            selectedElapsedMs = S12TimingStats(rows.Where(r => r.Triggered).Select(r => r.SelectedElapsedMs)),
            selectedPostSettleMs = S12TimingStats(rows.Where(r => r.Triggered).Select(r => r.SelectedPostSettleMs)),
            exactMatchesToExport = exactMatches,
            exactMatchRatePctAmongOcr = ocrRows.Count > 0 ? Math.Round(100.0 * exactMatches / ocrRows.Count, 2) : 0.0,
            cleanFailed = ocrRows.Count(r => r.CleanFailed),
            fieldMismatchItems = ocrRows.Count(r => r.MismatchFields.Length > 0),
            mismatchFieldNames = ocrRows.SelectMany(r => r.MismatchFields)
                .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            fastAssistHits = fastHits,
            fastAssistFields = fastFields,
            hitRatePct = fastFields > 0 ? Math.Round(100.0 * fastHits / fastFields, 2) : 0.0,
            first12ItemsTemplateHits = first12Hits,
            first12ItemsTemplateThreshold = S12First12TemplateThreshold,
            first12ItemsTemplateSampleCount = first12.Count,
            first12ItemsTemplatePass = isSequentialHealthWindow ? (bool?)(first12Hits >= S12First12TemplateThreshold) : null,
            healthDisabledItems = ocrRows.Count(r => r.HealthDisabled),
            ppOcrRegions = ocrRows.Sum(r => r.PpOcrRegions),
            meanOcrCleanMsPerItem = ocrRows.Count > 0
                ? Math.Round(ocrRows.Sum(r => r.OcrCleanMs) / ocrRows.Count, 2) : 0.0
        };
    }

    public static int RunS12LiveReplay(
        string observationPath,
        string expectedExportPath,
        string outputDirectory,
        string? historicalManifestPath = null)
    {
        if (!File.Exists(observationPath))
            throw new FileNotFoundException("S04 pixel observation not found.", observationPath);
        if (!File.Exists(expectedExportPath))
            throw new FileNotFoundException("P0 export not found.", expectedExportPath);
        if (!Directory.Exists(outputDirectory))
            throw new DirectoryNotFoundException("S12 live replay output directory must already exist.");
        string reportPath = Path.Combine(outputDirectory, "s12-live-replay.json");
        if (File.Exists(reportPath))
            throw new IOException("S12 live replay report already exists.");

        var trace = JsonSerializer.Deserialize<S12ObsDocument>(File.ReadAllText(observationPath), JsonDefaults.Read)
            ?? throw new InvalidDataException("Invalid S04 pixel observation JSON.");
        if (trace.BuildStamp != "2.0.1-s04-observe" || trace.ClockOrigin != "post_settle_active_ms" ||
            !trace.PixelTrace.Enabled || trace.PixelTrace.PanelWidth != 450 || trace.PixelTrace.PanelHeight != 517 ||
            trace.PixelTrace.Rois.Length != RequiredRoiCount || trace.PixelTrace.FilesQueued != trace.PixelTrace.FilesWritten ||
            trace.PixelTrace.DroppedFrames != 0 || trace.PixelTrace.WriteFailures != 0 || trace.PixelTrace.DrainTimedOut ||
            trace.BoundsAndHealth.DisabledByError || trace.BoundsAndHealth.ObserverErrorCount != 0 ||
            trace.BoundsAndHealth.OverflowedCells || trace.BoundsAndHealth.DroppedCells != 0 || trace.BoundsAndHealth.DroppedFramesTotal != 0)
            throw new InvalidDataException("B pixel observation failed integrity/health checks.");

        string observationDir = Path.GetDirectoryName(Path.GetFullPath(observationPath))!;
        string rootRel = trace.PixelTrace.RootRelative ?? throw new InvalidDataException("Pixel rootRelative missing.");
        if (Path.IsPathRooted(rootRel)) throw new InvalidDataException("Pixel rootRelative must be relative.");
        string pixelRoot = Path.GetFullPath(Path.Combine(observationDir, rootRel.Replace('/', Path.DirectorySeparatorChar)));
        if (!Directory.Exists(pixelRoot)) throw new DirectoryNotFoundException("Pixel frames root directory missing.");

        var expectedItems = JsonSerializer.Deserialize<DriveDiscExport[]>(File.ReadAllText(expectedExportPath), JsonDefaults.Read)
            ?? throw new InvalidDataException("Could not parse P0 export.json.");
        if (expectedItems.Length != trace.SessionSummary.Completed || trace.SessionSummary.Queued != trace.SessionSummary.Completed
            || trace.SessionSummary.Failed != 0 || trace.SessionSummary.Filtered != 0)
            throw new InvalidDataException("P0 export count/session summary mismatch.");

        var rois = trace.PixelTrace.Rois.OrderBy(r => r.Index).Select(r => new Rectangle(r.X, r.Y, r.Width, r.Height)).ToArray();
        if (trace.PixelTrace.Rois.Select(r => r.Index).Order().Where((v, i) => v != i + 1).Any())
            throw new InvalidDataException("Pixel ROI indices must be 1..12.");

        string[] modes = ["S12_mc2", "S12_mc1", "P2_12only"];
        string[] roiKeys = ["name", "level", "mainStat", "mainStatValue", "subStat1", "subStatValue1",
            "subStat2", "subStatValue2", "subStat3", "subStatValue3", "subStat4", "subStatValue4"];
        var wiki = WikiData.Load();
        var cleaner = new DriveDiscCleaner(wiki);
        using var recognizer = new PaddleOcrRecognizer(AppPaths.ModelFile, AppPaths.CharacterDictFile, 3);
        var requiredFastOcrLabels = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["mainStat"] = wiki.StatRules.SlotMainStats.Values
                .SelectMany(s => s)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToArray()
        };
        if (!FastOcrTemplateIndex.TryValidateFastModeIndex("", out var indexFile, out var indexMsg)
            || string.IsNullOrWhiteSpace(indexFile))
            throw new InvalidDataException("Strict template index unavailable: " + indexMsg);
        FastOcrAssistEngine CreateAssist() => FastOcrAssistEngine.TryCreate(
            indexFile, roiKeys, "local-1920x1080-current", ProfileRoutingMode.Strict, requiredFastOcrLabels, _ => { })
            ?? throw new InvalidDataException("Could not create Strict FastOcrAssistEngine.");

        AlgorithmDecision EvalForGeneration(RoiFeatures[]? b, IReadOnlyList<FrameInput> f, string m, int gen) => m switch
        {
            "S12_mc2" => EvaluateS12PrefixOnly(b, f, gen, minChangedRois10: 2),
            "S12_mc1" => EvaluateS12PrefixOnly(b, f, gen, minChangedRois10: 1),
            "P2_12only" => EvaluateP2PrefixOnly(b, f, gen, hasTargetAndViewportEvidence: false),
            _ => throw new InvalidDataException("Unknown mode " + m)
        };

        S12LiveWorkItem BuildBWorkItem(S12ObsCell cell)
        {
            if (cell.PixelBeforeFile is null || cell.InnerAcceptedPostSettleMs is null || cell.EnqueuedItemIndex is null
                || cell.InnerAcceptedVisibleRoiCount is null)
                throw new InvalidDataException($"B cell {cell.ClickOrdinal} missing baseline or acceptance metadata.");
            if (cell.FrameOverflowed || (cell.DroppedFrames ?? 0) != 0)
                throw new InvalidDataException($"B cell {cell.ClickOrdinal} had frame overflow/drops.");
            int layout = cell.InnerAcceptedVisibleRoiCount.Value;
            int itemIndex = cell.EnqueuedItemIndex.Value;
            if (itemIndex < 1 || itemIndex > expectedItems.Length)
                throw new InvalidDataException($"B cell {cell.ClickOrdinal} EnqueuedItemIndex out of range.");
            var expected = expectedItems[itemIndex - 1];
            if (expected.Index != itemIndex || expected.SubStats.Count != (layout == 10 ? 3 : 4))
                throw new InvalidDataException($"B cell {cell.ClickOrdinal} expected export mapping mismatch.");

            string beforePath = ResolvePixelPath(pixelRoot, cell.PixelBeforeFile);
            RoiFeatures[] before;
            using (var bb = new Bitmap(beforePath)) before = ExtractAllRoiFeatures(bb, rois);

            var inputs = new List<FrameInput>(cell.Frames.Length);
            var pathMap = new Dictionary<int, string>(cell.Frames.Length);
            long lastDistinctSeq = 0;
            foreach (var fm in cell.Frames)
            {
                RoiFeatures[] feats;
                if (fm.PixelFile is null) feats = [];
                else
                {
                    string fp = ResolvePixelPath(pixelRoot, fm.PixelFile);
                    pathMap[fm.FrameOrdinal] = fp;
                    using var bmp = new Bitmap(fp);
                    feats = ExtractAllRoiFeatures(bmp, rois);
                }
                bool gap = fm.IsDistinctNewFrame && lastDistinctSeq > 0 && fm.FrameSequence > lastDistinctSeq + 1;
                inputs.Add(new FrameInput(
                    fm.FrameOrdinal,
                    cell.InitialWaitMs + fm.PostSettleElapsedMs,
                    fm.IsDistinctNewFrame,
                    fm.FrameSequence,
                    fm.CaptureGeneration,
                    gap,
                    fm.VisibleRoiCount,
                    fm.ValidRoiBoundary,
                    feats));
                if (fm.IsDistinctNewFrame) lastDistinctSeq = fm.FrameSequence;
            }
            string finalPath = pathMap.Count > 0 ? pathMap.Values.Last() : beforePath;
            return new S12LiveWorkItem(
                "click_" + cell.ClickOrdinal,
                layout,
                itemIndex,
                expected.Rarity,
                before,
                inputs.ToArray(),
                cell.CaptureGenerationStart,
                cell.InitialWaitMs,
                cell.InitialWaitMs + cell.InnerAcceptedPostSettleMs.Value,
                cell.InitialWaitMs + cell.Frames[^1].PostSettleElapsedMs,
                pathMap,
                finalPath,
                expected);
        }

        S12LiveWorkItem BuildHWorkItem(TraceItem item, Rectangle[] hRois, string hRoot)
        {
            string itemDir = Path.GetFullPath(Path.Combine(hRoot, item.Directory));
            string hRootFull = Path.GetFullPath(hRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!itemDir.StartsWith(hRootFull, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Historical item directory escapes root.");
            string beforePath = Path.Combine(itemDir, "before.png");
            RoiFeatures[] before;
            using (var bb = new Bitmap(beforePath)) before = ExtractAllRoiFeatures(bb, hRois);

            var inputs = new List<FrameInput>(item.Frames.Length);
            var pathMap = new Dictionary<int, string>(item.Frames.Length);
            foreach (var fm in item.Frames)
            {
                string fp = Path.GetFullPath(Path.Combine(itemDir, fm.File));
                if (!fp.StartsWith(hRootFull, StringComparison.OrdinalIgnoreCase) || !File.Exists(fp))
                    throw new InvalidDataException("Historical frame path invalid or missing.");
                pathMap[fm.FrameIndex] = fp;
                using var bmp = new Bitmap(fp);
                var feats = ExtractAllRoiFeatures(bmp, hRois);
                inputs.Add(new FrameInput(
                    fm.FrameIndex, fm.ElapsedMs, fm.IsNewFrame, fm.FrameSequence,
                    1, false, fm.VisibleRois, fm.ValidBoundary, feats));
            }
            var lastFm = item.Frames[^1];
            return new S12LiveWorkItem(
                "item_" + item.Index,
                lastFm.VisibleRois,
                item.Index,
                item.Rarity,
                before,
                inputs.ToArray(),
                1,
                0.0,
                null,
                lastFm.ElapsedMs,
                pathMap,
                pathMap[lastFm.FrameIndex],
                null);
        }

        (object Summary, List<object> PerCell, int PrefixFailures, bool GroupGatePassed) RunGroup(
            string groupName,
            List<S12LiveWorkItem> items,
            Rectangle[] groupRois,
            bool hasP0Baseline,
            bool computeFinalRefOcr,
            string referenceKind)
        {
            string warmPath = items[0].FinalBitmapPath;
            var warmAssist = CreateAssist();
            using (var wb = new Bitmap(warmPath))
            {
                _ = RunReal54Ocr(wb, groupRois, items[0].ItemIndexForOcr, items[0].Rarity, recognizer, warmAssist, cleaner);
                _ = RunReal54Ocr(wb, groupRois.Take(10).ToArray(), items[0].ItemIndexForOcr, items[0].Rarity, recognizer, warmAssist, cleaner);
            }

            var assists = modes.ToDictionary(m => m, _ => CreateAssist(), StringComparer.Ordinal);
            var finalRefAssist = computeFinalRefOcr ? CreateAssist() : null;
            var modeRecords = modes.ToDictionary(m => m, _ => new List<S12LiveCellRecord>(items.Count), StringComparer.Ordinal);
            var nonDeliverableByMode = modes.ToDictionary(m => m, _ => 0, StringComparer.Ordinal);
            var perCell = new List<object>(items.Count);
            int finalRefCleanFailed = 0, finalRefFastHits = 0, finalRefFastFields = 0, finalRefHealthDisabled = 0, finalRefExactClean = 0;

            foreach (var w in items)
            {
                var decisions = modes.ToDictionary(
                    m => m,
                    m => EvalForGeneration(w.Before, w.Frames, m, w.StartGeneration),
                    StringComparer.Ordinal);

                DriveDiscExport? referenceDisc = w.ExpectedExport;
                if (computeFinalRefOcr)
                {
                    using var finBmp = new Bitmap(w.FinalBitmapPath);
                    var finalOcr = RunReal54Ocr(finBmp, groupRois, w.ItemIndexForOcr, w.Rarity, recognizer, finalRefAssist, cleaner);
                    referenceDisc = finalOcr.CleanedDisc;
                    if (!finalOcr.CleanSucceeded) finalRefCleanFailed++;
                    finalRefFastHits += finalOcr.FastAssistHits;
                    finalRefFastFields += finalOcr.FastAssistTotal;
                    if (finalOcr.HealthDisabledFallback) finalRefHealthDisabled++;
                    if (finalOcr.CleanSucceeded) finalRefExactClean++;
                }

                var modeJson = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (string m in modes)
                {
                    var d = decisions[m];
                    if (d.Deliverable) nonDeliverableByMode[m]++;
                    bool piOk = S12SameDecision(d, EvalForGeneration(w.Before, w.Frames.TakeWhile(f => f.ElapsedMs <= S12MaxWindowMs).ToArray(), m, w.StartGeneration));
                    if (d.Triggered && d.SelectedFrameIndex is int selIdx)
                    {
                        int pos = Array.FindIndex(w.Frames, f => f.FrameIndex == selIdx);
                        var trunc = w.Frames.Take(pos + 1).ToArray();
                        var pois = trunc.Concat(w.Frames.Skip(pos + 1).Select(f => f with { Features = w.Before })).ToArray();
                        piOk = piOk
                            && S12SameDecision(d, EvalForGeneration(w.Before, trunc, m, w.StartGeneration))
                            && S12SameDecision(d, EvalForGeneration(w.Before, pois, m, w.StartGeneration));
                    }

                    bool ocrRan = false, cleanFailed = false, exactMatch = false, healthDisabled = false;
                    string[] mismatchFields = [];
                    int fastHits = 0, fastFields = 0, ppRois = 0;
                    double ocrMs = 0.0;
                    double? selPostSettleMs = null;

                    if (d.Triggered && d.SelectedFrameIndex is int selectedIndex && d.VisibleRoisAtSelection is int visibleAtSel)
                    {
                        if (visibleAtSel != 10 && visibleAtSel != 12)
                            throw new InvalidDataException($"Unexpected VisibleRoisAtSelection={visibleAtSel} in {groupName}/{m}.");
                        if (!w.FramePathsByIndex.TryGetValue(selectedIndex, out var selPath))
                            throw new InvalidDataException($"Selected frame {selectedIndex} bitmap path missing in {groupName}.");
                        selPostSettleMs = hasP0Baseline ? (double?)Math.Round(d.SelectedElapsedMs.GetValueOrDefault() - w.InitialWaitMs, 2) : null;
                        using var selBmp = new Bitmap(selPath);
                        var ocrRois = groupRois.Take(visibleAtSel).ToArray();
                        var ocr = RunReal54Ocr(selBmp, ocrRois, w.ItemIndexForOcr, w.Rarity, recognizer, assists[m], cleaner);
                        ocrRan = true;
                        cleanFailed = !ocr.CleanSucceeded;
                        healthDisabled = ocr.HealthDisabledFallback;
                        var diffs = S12CleanFieldNames(CompareDiscFieldsPrivacySafe(ocr.CleanedDisc, referenceDisc));
                        mismatchFields = diffs;
                        exactMatch = diffs.Length == 0;
                        fastHits = ocr.FastAssistHits;
                        fastFields = ocr.FastAssistTotal;
                        ppRois = ocr.PpOcrRois;
                        ocrMs = ocr.TotalOcrCleanMs;
                    }

                    double savingMs = d.Triggered && hasP0Baseline && w.P0ElapsedMs.HasValue && d.SelectedElapsedMs.HasValue
                        ? w.P0ElapsedMs.Value - d.SelectedElapsedMs.Value : 0.0;
                    double earlyVsFinal = d.Triggered && d.SelectedElapsedMs.HasValue
                        ? w.LastSampleElapsedMs - d.SelectedElapsedMs.Value : 0.0;

                    modeRecords[m].Add(new S12LiveCellRecord(
                        w.LayoutRois, d.Triggered, d.SelectedElapsedMs, selPostSettleMs, d.FallbackOrReason,
                        savingMs, earlyVsFinal, piOk, ocrRan, cleanFailed, exactMatch, mismatchFields,
                        fastHits, fastFields, ppRois, healthDisabled, ocrMs));

                    modeJson[m] = new
                    {
                        triggered = d.Triggered,
                        selectedFrameIndex = d.SelectedFrameIndex,
                        selectedElapsedMs = d.SelectedElapsedMs,
                        visibleRoisAtSelection = d.VisibleRoisAtSelection,
                        reason = d.FallbackOrReason,
                        deliverable = d.Deliverable,
                        savingMs = Math.Round(savingMs, 2),
                        prefixIndependent = piOk,
                        ocrRan,
                        exactMatch,
                        mismatchFields
                    };
                }

                perCell.Add(new
                {
                    id = w.IdLabel,
                    layoutRois = w.LayoutRois,
                    itemIndex = w.ItemIndexForOcr,
                    p0ElapsedMs = w.P0ElapsedMs.HasValue ? (double?)Math.Round(w.P0ElapsedMs.Value, 2) : null,
                    modes = modeJson
                });
            }

            var modeSummaryObj = modes.ToDictionary(m => m, m =>
            {
                var recs = modeRecords[m];
                return new
                {
                    overall = S12BuildLiveModeSummary(recs, _ => true, hasP0Baseline, "all", isSequentialHealthWindow: true),
                    roi10 = S12BuildLiveModeSummary(recs, r => r.LayoutRois == 10, hasP0Baseline, "10-ROI", isSequentialHealthWindow: false),
                    roi12 = S12BuildLiveModeSummary(recs, r => r.LayoutRois == 12, hasP0Baseline, "12-ROI", isSequentialHealthWindow: false),
                    prefixIndependentChecked = recs.Count,
                    prefixIndependenceFailures = recs.Count(r => !r.PrefixIndependent),
                    nonDeliverableViolations = nonDeliverableByMode[m]
                };
            }, StringComparer.Ordinal);

            int prefixFailures = modeRecords.Values.Sum(list => list.Count(r => !r.PrefixIndependent));
            bool modesGatePassed = modes.All(m =>
            {
                var recs = modeRecords[m];
                var ocrRecs = recs.Where(r => r.OcrRan).ToArray();
                bool first12Pass = ocrRecs.Length < 12
                    || ocrRecs.Take(12).Sum(r => r.FastAssistHits) >= S12First12TemplateThreshold;
                return nonDeliverableByMode[m] == 0
                    && ocrRecs.All(r => !r.CleanFailed && r.ExactMatch && !r.HealthDisabled)
                    && first12Pass;
            });
            bool finalRefGatePassed = !computeFinalRefOcr || (finalRefCleanFailed == 0 && finalRefHealthDisabled == 0);
            bool groupGatePassed = prefixFailures == 0 && modesGatePassed && finalRefGatePassed;
            object finalRefObj = computeFinalRefOcr
                ? (object)new
                {
                    items = items.Count,
                    cleanFailed = finalRefCleanFailed,
                    cleanSucceeded = finalRefExactClean,
                    fastAssistHits = finalRefFastHits,
                    fastAssistFields = finalRefFastFields,
                    healthDisabledItems = finalRefHealthDisabled
                }
                : new { items = 0 };

            object summary = new
            {
                dataset = groupName,
                totalCells = items.Count,
                n10 = items.Count(x => x.LayoutRois == 10),
                n12 = items.Count(x => x.LayoutRois == 12),
                referenceKind,
                savingBaseline = hasP0Baseline
                    ? "p0Ms = InitialWaitMs + InnerAcceptedPostSettleMs; saving = p0Ms - selectedClickRelativeMs"
                    : "no P0 accept timestamp in historical manifest; P0-based savings reported as 0 (see earlyVsFinalSampleMs)",
                modes = modeSummaryObj,
                finalFrameReference = finalRefObj,
                prefixIndependenceFailuresTotal = prefixFailures,
                groupGatePassed
            };
            return (summary, perCell, prefixFailures, groupGatePassed);
        }

        var validBranches = new HashSet<string>(StringComparer.Ordinal)
        {
            "same_row_continuous_observe",
            "post_scroll_second_cell_eligible_observe"
        };
        var b85Cells = trace.Cells.Where(c => validBranches.Contains(c.BranchReason)
            && c.PixelBeforeFile is not null && c.InnerSampleAccepted
            && c.InnerAcceptedPostSettleMs.HasValue && c.EnqueuedItemIndex.HasValue).ToList();
        var b97Cells = trace.Cells.Where(c => string.Equals(c.OuterAdoptionStatus, "adopted_direct", StringComparison.Ordinal)
            && c.PixelBeforeFile is not null && c.InnerSampleAccepted
            && c.InnerAcceptedPostSettleMs.HasValue && c.EnqueuedItemIndex.HasValue).ToList();

        if (b85Cells.Count != 85 || b85Cells.Count(c => c.InnerAcceptedVisibleRoiCount == 10) != 52
            || b85Cells.Count(c => c.InnerAcceptedVisibleRoiCount == 12) != 33)
            throw new InvalidDataException("B85 R2-eligible cohort size/layout mismatch.");
        if (b97Cells.Count != 97 || b97Cells.Count(c => c.InnerAcceptedVisibleRoiCount == 10) != 60
            || b97Cells.Count(c => c.InnerAcceptedVisibleRoiCount == 12) != 37)
            throw new InvalidDataException("B97 adopted_direct cohort size/layout mismatch.");

        Console.WriteLine("s12_live_replay.progress=evaluating_B85");
        var b85 = RunGroup("B85", b85Cells.Select(BuildBWorkItem).ToList(), rois, hasP0Baseline: true, computeFinalRefOcr: false, "same_run_P0_export");
        Console.WriteLine("s12_live_replay.progress=evaluating_B97");
        var b97 = RunGroup("B97", b97Cells.Select(BuildBWorkItem).ToList(), rois, hasP0Baseline: true, computeFinalRefOcr: false, "same_run_P0_export");

        object? hSummary = null;
        List<object>? hPerCell = null;
        int hPrefixFailures = 0;
        bool hGroupGatePassed = true;
        if (!string.IsNullOrWhiteSpace(historicalManifestPath))
        {
            if (!File.Exists(historicalManifestPath))
                throw new FileNotFoundException("Historical trace-manifest.json not found.", historicalManifestPath);
            var hManifest = JsonSerializer.Deserialize<TraceManifest>(File.ReadAllText(historicalManifestPath), JsonDefaults.Read)
                ?? throw new InvalidDataException("Invalid historical trace manifest.");
            if (!hManifest.Success || hManifest.Items.Length != 40 || hManifest.Rois.Length != RequiredRoiCount)
                throw new InvalidDataException("Historical manifest must succeed with 40 items and 12 ROIs.");
            var hRois = hManifest.Rois.Select(r => new Rectangle(r.X, r.Y, r.Width, r.Height)).ToArray();
            for (int i = 0; i < 12; i++)
                if (hRois[i] != rois[i])
                    throw new InvalidDataException("Historical 12 ROI rectangles differ from B panel ROI rectangles.");
            string hRoot = Path.GetDirectoryName(Path.GetFullPath(historicalManifestPath))!;
            Console.WriteLine("s12_live_replay.progress=evaluating_H40");
            var hItems = hManifest.Items.Select(it => BuildHWorkItem(it, hRois, hRoot)).ToList();
            var hRun = RunGroup("H40", hItems, hRois, hasP0Baseline: false, computeFinalRefOcr: true, "final_frame_real_54_ocr");
            hSummary = hRun.Summary;
            hPerCell = hRun.PerCell;
            hPrefixFailures = hRun.PrefixFailures;
            hGroupGatePassed = hRun.GroupGatePassed;
        }

        int totalPrefixFailures = b85.PrefixFailures + b97.PrefixFailures + hPrefixFailures;
        bool liveGatePassed = totalPrefixFailures == 0 && b85.GroupGatePassed && b97.GroupGatePassed && hGroupGatePassed;
        var report = new
        {
            datasetRole = "real_pixel_trace_and_historical_counterfactual_54_ocr_replay",
            deliverability = "non_deliverable_offline_replay_decisions_always_deliverable_false",
            deliverable = false,
            gate = new
            {
                passed = liveGatePassed,
                b85Passed = b85.GroupGatePassed,
                b97Passed = b97.GroupGatePassed,
                h40Passed = hGroupGatePassed,
                prefixIndependenceFailures = totalPrefixFailures
            },
            clock = "B click-relative = InitialWaitMs + PostSettleElapsedMs vs P0 InitialWaitMs + InnerAcceptedPostSettleMs; H manifest ElapsedMs",
            ocrConfig = new
            {
                engine = "real .54 PaddleOcrRecognizer + FastOcrAssistEngine + DriveDiscCleaner",
                routingMode = ProfileRoutingMode.Strict.ToString(),
                visualProfileId = "local-1920x1080-current",
                templateIndexValidated = true,
                independentAssistPerModePerDataset = true,
                warmedUpViaSeparateThrowawayAssist = true,
                tenRoiOcrSlicing = "groupRois.Take(decision.VisibleRoisAtSelection.Value) so 10-ROI frames pass exactly 10 ROIs",
                first12ItemsTemplateThreshold = S12First12TemplateThreshold,
                layoutSplitBasis = "cell layout (B InnerAcceptedVisibleRoiCount / H final frame VisibleRois): 10-ROI (3 substat) vs 12-ROI (4 substat)"
            },
            datasets = new
            {
                B85 = b85.Summary,
                B97 = b97.Summary,
                H40 = hSummary
            },
            perCell = new
            {
                B85 = b85.PerCell,
                B97 = b97.PerCell,
                H40 = hPerCell
            },
            totalS12AndP2RealPrefixIndependenceFailures = totalPrefixFailures
        };

        using (var output = new FileStream(reportPath, FileMode.CreateNew))
            JsonSerializer.Serialize(output, report, JsonDefaults.Write);

        Console.WriteLine($"s12_live_replay.completed=true; gatePassed={liveGatePassed}; b85Cells={b85Cells.Count}; b97Cells={b97Cells.Count}; " +
            $"h40Included={hSummary is not null}; deliverable=false; realPrefixIndependenceFailures={totalPrefixFailures}");
        return liveGatePassed ? 0 : 1;
    }

    private sealed record S12DarkTroughCheck(
        bool WindowSawDarkTrough,
        bool AllFramesSawDarkTrough,
        double? WindowDarkestMaxContrast,
        double? AllFramesDarkestMaxContrast,
        double? AllFramesDarkestElapsedMs,
        double? AllFramesDarkestPostSettleMs,
        int? AllFramesDarkestFrameIndex,
        int? AllFramesDarkestVisibleRois,
        object[] AllFramesDarkestRoisAtOrAbove25);

    private static S12DarkTroughCheck S12InspectDarkTrough(FrameInput[] frames, int startGeneration, double initialWaitMs)
    {
        bool windowSaw = false;
        double? windowDarkest = null;
        long lastFreshSeq = 0, highestSeq = 0;
        bool stopWindow = false;

        bool allSaw = false;
        double? allDarkest = null;
        double? allDarkestElapsed = null;
        double? allDarkestPostSettle = null;
        int? allDarkestFrameIdx = null;
        int? allDarkestVisible = null;
        object[] allDarkestHighRois = [];

        foreach (var f in frames)
        {
            if (f.Features is { Length: 12 })
            {
                double maxC = 0.0;
                for (int r = 0; r < 12; r++)
                {
                    if (f.Features[r].Contrast > maxC) maxC = f.Features[r].Contrast;
                }
                if (maxC < S12DarkTroughMaxContrast) allSaw = true;
                if (!allDarkest.HasValue || maxC < allDarkest.Value)
                {
                    allDarkest = maxC;
                    allDarkestElapsed = Math.Round(f.ElapsedMs, 2);
                    allDarkestPostSettle = Math.Round(f.ElapsedMs - initialWaitMs, 2);
                    allDarkestFrameIdx = f.FrameIndex;
                    allDarkestVisible = f.VisibleRois;
                    allDarkestHighRois = Enumerable.Range(0, 12)
                        .Where(r => f.Features[r].Contrast >= S12DarkTroughMaxContrast)
                        .Select(r => (object)new { roiIndex = r, contrast = Math.Round(f.Features[r].Contrast, 2) })
                        .ToArray();
                }
            }

            if (stopWindow || f.ElapsedMs > S12MaxWindowMs) continue;
            if (f.CaptureGeneration != startGeneration || f.HasFrameGap) { stopWindow = true; continue; }
            long seq = f.FrameSequence;
            if (seq <= 0) continue;
            if (highestSeq > 0 && seq > highestSeq + 1) { stopWindow = true; continue; }
            if (f.IsNewFrame && seq <= highestSeq) continue;
            if (seq > highestSeq) highestSeq = seq;
            if (!f.IsNewFrame || seq <= lastFreshSeq) continue;
            if (lastFreshSeq > 0 && seq != lastFreshSeq + 1) { stopWindow = true; continue; }
            lastFreshSeq = seq;

            if (f.Features is { Length: 12 })
            {
                double maxC = 0.0;
                for (int r = 0; r < 12; r++)
                {
                    if (f.Features[r].Contrast > maxC) maxC = f.Features[r].Contrast;
                }
                if (maxC < S12DarkTroughMaxContrast) windowSaw = true;
                if (!windowDarkest.HasValue || maxC < windowDarkest.Value) windowDarkest = maxC;
            }
        }

        return new S12DarkTroughCheck(
            windowSaw,
            allSaw,
            windowDarkest.HasValue ? Math.Round(windowDarkest.Value, 2) : null,
            allDarkest.HasValue ? Math.Round(allDarkest.Value, 2) : null,
            allDarkestElapsed,
            allDarkestPostSettle,
            allDarkestFrameIdx,
            allDarkestVisible,
            allDarkestHighRois);
    }

    public static int RunS12HoldoutReplay(
        string observationPath,
        string expectedExportPath,
        string outputDirectory)
    {
        if (!File.Exists(observationPath))
            throw new FileNotFoundException("S04 holdout pixel observation not found.", observationPath);
        if (!File.Exists(expectedExportPath))
            throw new FileNotFoundException("Holdout P0 export not found.", expectedExportPath);
        if (!Directory.Exists(outputDirectory))
            throw new DirectoryNotFoundException("S12 holdout replay output directory must already exist.");
        string reportPath = Path.Combine(outputDirectory, "s12-holdout-replay.json");
        if (File.Exists(reportPath))
            throw new IOException("S12 holdout replay report already exists.");

        var trace = JsonSerializer.Deserialize<S12ObsDocument>(File.ReadAllText(observationPath), JsonDefaults.Read)
            ?? throw new InvalidDataException("Invalid S04 holdout pixel observation JSON.");
        if (trace.BuildStamp != "2.0.1-s04-observe" || trace.ClockOrigin != "post_settle_active_ms" ||
            !trace.PixelTrace.Enabled || trace.PixelTrace.PanelWidth != 450 || trace.PixelTrace.PanelHeight != 517 ||
            trace.PixelTrace.Rois.Length != RequiredRoiCount || trace.PixelTrace.FilesQueued != trace.PixelTrace.FilesWritten ||
            trace.PixelTrace.DroppedFrames != 0 || trace.PixelTrace.WriteFailures != 0 || trace.PixelTrace.DrainTimedOut ||
            trace.BoundsAndHealth.DisabledByError || trace.BoundsAndHealth.ObserverErrorCount != 0 ||
            trace.BoundsAndHealth.OverflowedCells || trace.BoundsAndHealth.DroppedCells != 0 || trace.BoundsAndHealth.DroppedFramesTotal != 0)
            throw new InvalidDataException("Holdout pixel observation failed integrity/health checks.");

        string observationDir = Path.GetDirectoryName(Path.GetFullPath(observationPath))!;
        string rootRel = trace.PixelTrace.RootRelative ?? throw new InvalidDataException("Pixel rootRelative missing.");
        if (Path.IsPathRooted(rootRel)) throw new InvalidDataException("Pixel rootRelative must be relative.");
        string pixelRoot = Path.GetFullPath(Path.Combine(observationDir, rootRel.Replace('/', Path.DirectorySeparatorChar)));
        if (!Directory.Exists(pixelRoot)) throw new DirectoryNotFoundException("Holdout pixel frames root directory missing.");

        var expectedItems = JsonSerializer.Deserialize<DriveDiscExport[]>(File.ReadAllText(expectedExportPath), JsonDefaults.Read)
            ?? throw new InvalidDataException("Could not parse holdout P0 export.json.");
        if (expectedItems.Length != trace.SessionSummary.Completed || trace.SessionSummary.Queued != trace.SessionSummary.Completed
            || trace.SessionSummary.Failed != 0 || trace.SessionSummary.Filtered != 0)
            throw new InvalidDataException("Holdout P0 export count/session summary mismatch.");

        var rois = trace.PixelTrace.Rois.OrderBy(r => r.Index).Select(r => new Rectangle(r.X, r.Y, r.Width, r.Height)).ToArray();
        if (trace.PixelTrace.Rois.Select(r => r.Index).Order().Where((v, i) => v != i + 1).Any())
            throw new InvalidDataException("Pixel ROI indices must be 1..12.");

        string[] modes = ["S12_mc2", "S12_mc1", "P2_12only"];
        string[] roiKeys = ["name", "level", "mainStat", "mainStatValue", "subStat1", "subStatValue1",
            "subStat2", "subStatValue2", "subStat3", "subStatValue3", "subStat4", "subStatValue4"];
        var wiki = WikiData.Load();
        var cleaner = new DriveDiscCleaner(wiki);
        using var recognizer = new PaddleOcrRecognizer(AppPaths.ModelFile, AppPaths.CharacterDictFile, 3);
        var requiredFastOcrLabels = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["mainStat"] = wiki.StatRules.SlotMainStats.Values
                .SelectMany(s => s)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToArray()
        };
        if (!FastOcrTemplateIndex.TryValidateFastModeIndex("", out var indexFile, out var indexMsg)
            || string.IsNullOrWhiteSpace(indexFile))
            throw new InvalidDataException("Strict template index unavailable: " + indexMsg);
        FastOcrAssistEngine CreateAssist() => FastOcrAssistEngine.TryCreate(
            indexFile, roiKeys, "local-1920x1080-current", ProfileRoutingMode.Strict, requiredFastOcrLabels, _ => { })
            ?? throw new InvalidDataException("Could not create Strict FastOcrAssistEngine.");

        AlgorithmDecision EvalForGeneration(RoiFeatures[]? b, IReadOnlyList<FrameInput> f, string m, int gen) => m switch
        {
            "S12_mc2" => EvaluateS12PrefixOnly(b, f, gen, minChangedRois10: 2),
            "S12_mc1" => EvaluateS12PrefixOnly(b, f, gen, minChangedRois10: 1),
            "P2_12only" => EvaluateP2PrefixOnly(b, f, gen, hasTargetAndViewportEvidence: false),
            _ => throw new InvalidDataException("Unknown mode " + m)
        };

        S12LiveWorkItem BuildHoldoutWorkItem(S12ObsCell cell)
        {
            if (cell.PixelBeforeFile is null || cell.InnerAcceptedPostSettleMs is null || cell.EnqueuedItemIndex is null
                || cell.InnerAcceptedVisibleRoiCount is null)
                throw new InvalidDataException($"Holdout cell {cell.ClickOrdinal} missing baseline or acceptance metadata.");
            if (cell.FrameOverflowed || (cell.DroppedFrames ?? 0) != 0)
                throw new InvalidDataException($"Holdout cell {cell.ClickOrdinal} had frame overflow/drops.");
            if (cell.Frames.Length == 0)
                throw new InvalidDataException($"Holdout cell {cell.ClickOrdinal} has zero captured frames.");
            int layout = cell.InnerAcceptedVisibleRoiCount.Value;
            int itemIndex = cell.EnqueuedItemIndex.Value;
            if (itemIndex < 1 || itemIndex > expectedItems.Length)
                throw new InvalidDataException($"Holdout cell {cell.ClickOrdinal} EnqueuedItemIndex out of range.");
            var expected = expectedItems[itemIndex - 1];
            if (expected.Index != itemIndex || expected.SubStats.Count != (layout == 10 ? 3 : 4))
                throw new InvalidDataException($"Holdout cell {cell.ClickOrdinal} expected export mapping mismatch.");

            string beforePath = ResolvePixelPath(pixelRoot, cell.PixelBeforeFile);
            RoiFeatures[] before;
            using (var bb = new Bitmap(beforePath)) before = ExtractAllRoiFeatures(bb, rois);

            var inputs = new List<FrameInput>(cell.Frames.Length);
            var pathMap = new Dictionary<int, string>(cell.Frames.Length);
            long lastDistinctSeq = 0;
            foreach (var fm in cell.Frames)
            {
                RoiFeatures[] feats;
                if (fm.PixelFile is null) feats = [];
                else
                {
                    string fp = ResolvePixelPath(pixelRoot, fm.PixelFile);
                    pathMap[fm.FrameOrdinal] = fp;
                    using var bmp = new Bitmap(fp);
                    feats = ExtractAllRoiFeatures(bmp, rois);
                }
                bool gap = fm.IsDistinctNewFrame && lastDistinctSeq > 0 && fm.FrameSequence > lastDistinctSeq + 1;
                inputs.Add(new FrameInput(
                    fm.FrameOrdinal,
                    cell.InitialWaitMs + fm.PostSettleElapsedMs,
                    fm.IsDistinctNewFrame,
                    fm.FrameSequence,
                    fm.CaptureGeneration,
                    gap,
                    fm.VisibleRoiCount,
                    fm.ValidRoiBoundary,
                    feats));
                if (fm.IsDistinctNewFrame) lastDistinctSeq = fm.FrameSequence;
            }
            string finalPath = pathMap.Count > 0 ? pathMap.Values.Last() : beforePath;
            return new S12LiveWorkItem(
                "click_" + cell.ClickOrdinal,
                layout,
                itemIndex,
                expected.Rarity,
                before,
                inputs.ToArray(),
                cell.CaptureGenerationStart,
                cell.InitialWaitMs,
                cell.InitialWaitMs + cell.InnerAcceptedPostSettleMs.Value,
                cell.InitialWaitMs + cell.Frames[^1].PostSettleElapsedMs,
                pathMap,
                finalPath,
                expected);
        }

        var validBranches = new HashSet<string>(StringComparer.Ordinal)
        {
            "same_row_continuous_observe",
            "post_scroll_second_cell_eligible_observe"
        };
        var allDirectCells = trace.Cells.Where(c => string.Equals(c.OuterAdoptionStatus, "adopted_direct", StringComparison.Ordinal)
            && c.PixelBeforeFile is not null && c.InnerSampleAccepted
            && c.InnerAcceptedPostSettleMs.HasValue && c.EnqueuedItemIndex.HasValue).ToList();
        if (allDirectCells.Count == 0)
            throw new InvalidDataException("Holdout observation contains zero adopted_direct cells.");

        var eligibleCells = allDirectCells.Where(c => validBranches.Contains(c.BranchReason)).ToList();
        var nonDirectCells = trace.Cells
            .Where(c => !string.Equals(c.OuterAdoptionStatus, "adopted_direct", StringComparison.Ordinal))
            .Select(c => new
            {
                clickOrdinal = c.ClickOrdinal,
                branchReason = c.BranchReason,
                outerAdoptionStatus = c.OuterAdoptionStatus,
                innerSampleAccepted = c.InnerSampleAccepted,
                enqueuedItemIndex = c.EnqueuedItemIndex,
                frameCount = c.Frames.Length
            }).ToArray();

        Console.WriteLine($"s12_holdout_replay.progress=loading_features; allDirect={allDirectCells.Count}; eligible={eligibleCells.Count}");
        var workByClick = new Dictionary<int, S12LiveWorkItem>(allDirectCells.Count);
        var cellByClick = new Dictionary<int, S12ObsCell>(allDirectCells.Count);
        foreach (var cell in allDirectCells)
        {
            workByClick[cell.ClickOrdinal] = BuildHoldoutWorkItem(cell);
            cellByClick[cell.ClickOrdinal] = cell;
        }

        var allDirectItems = allDirectCells.Select(c => workByClick[c.ClickOrdinal]).ToList();
        var eligibleItems = eligibleCells.Select(c => workByClick[c.ClickOrdinal]).ToList();
        var pure10Items = allDirectItems.Where(w => w.LayoutRois == 10).ToList();

        int transitions12To10 = 0, transitions10To12 = 0;
        for (int i = 1; i < allDirectItems.Count; i++)
        {
            int prev = allDirectItems[i - 1].LayoutRois;
            int cur = allDirectItems[i].LayoutRois;
            if (prev == 12 && cur == 10) transitions12To10++;
            if (prev == 10 && cur == 12) transitions10To12++;
        }

        var darkTroughById = new Dictionary<string, S12DarkTroughCheck>(allDirectItems.Count, StringComparer.Ordinal);
        var darkTroughMissDetails = new List<object>();
        foreach (var cell in allDirectCells)
        {
            var w = workByClick[cell.ClickOrdinal];
            var dt = S12InspectDarkTrough(w.Frames, w.StartGeneration, w.InitialWaitMs);
            darkTroughById[w.IdLabel] = dt;
            if (!dt.WindowSawDarkTrough || !dt.AllFramesSawDarkTrough)
            {
                var dMc2 = EvalForGeneration(w.Before, w.Frames, "S12_mc2", w.StartGeneration);
                var dMc1 = EvalForGeneration(w.Before, w.Frames, "S12_mc1", w.StartGeneration);
                var dP2 = EvalForGeneration(w.Before, w.Frames, "P2_12only", w.StartGeneration);
                darkTroughMissDetails.Add(new
                {
                    id = w.IdLabel,
                    clickOrdinal = cell.ClickOrdinal,
                    itemIndex = w.ItemIndexForOcr,
                    layoutRois = w.LayoutRois,
                    branchReason = cell.BranchReason,
                    frameCount = w.Frames.Length,
                    initialWaitMs = Math.Round(w.InitialWaitMs, 2),
                    p0ElapsedMs = w.P0ElapsedMs.HasValue ? (double?)Math.Round(w.P0ElapsedMs.Value, 2) : null,
                    firstFrameElapsedMs = Math.Round(w.Frames[0].ElapsedMs, 2),
                    lastFrameElapsedMs = Math.Round(w.Frames[^1].ElapsedMs, 2),
                    firstFramePostSettleMs = Math.Round(w.Frames[0].ElapsedMs - w.InitialWaitMs, 2),
                    lastFramePostSettleMs = Math.Round(w.Frames[^1].ElapsedMs - w.InitialWaitMs, 2),
                    windowSawDarkTrough = dt.WindowSawDarkTrough,
                    allFramesSawDarkTrough = dt.AllFramesSawDarkTrough,
                    windowDarkestMaxContrast = dt.WindowDarkestMaxContrast,
                    allFramesDarkestMaxContrast = dt.AllFramesDarkestMaxContrast,
                    allFramesDarkestElapsedMs = dt.AllFramesDarkestElapsedMs,
                    allFramesDarkestPostSettleMs = dt.AllFramesDarkestPostSettleMs,
                    allFramesDarkestFrameIndex = dt.AllFramesDarkestFrameIndex,
                    allFramesDarkestVisibleRois = dt.AllFramesDarkestVisibleRois,
                    allFramesDarkestRoisAtOrAbove25 = dt.AllFramesDarkestRoisAtOrAbove25,
                    s12Mc2Triggered = dMc2.Triggered,
                    s12Mc2Reason = dMc2.FallbackOrReason,
                    s12Mc1Triggered = dMc1.Triggered,
                    s12Mc1Reason = dMc1.FallbackOrReason,
                    p2Triggered = dP2.Triggered,
                    p2Reason = dP2.FallbackOrReason
                });
            }
        }

        (object Summary, List<object> PerCell, List<object> EdgeCases, int PrefixFailures, bool GroupGatePassed) RunHoldoutGroup(
            string groupName,
            List<S12LiveWorkItem> items)
        {
            if (items.Count == 0)
            {
                var emptySummary = new
                {
                    dataset = groupName,
                    totalCells = 0,
                    n10 = 0,
                    n12 = 0,
                    prefixIndependenceFailuresTotal = 0,
                    groupGatePassed = false
                };
                return (emptySummary, new List<object>(), new List<object>(), 0, false);
            }

            string warmPath = items[0].FinalBitmapPath;
            var warmAssist = CreateAssist();
            using (var wb = new Bitmap(warmPath))
            {
                _ = RunReal54Ocr(wb, rois, items[0].ItemIndexForOcr, items[0].Rarity, recognizer, warmAssist, cleaner);
                _ = RunReal54Ocr(wb, rois.Take(10).ToArray(), items[0].ItemIndexForOcr, items[0].Rarity, recognizer, warmAssist, cleaner);
            }

            var assists = modes.ToDictionary(m => m, _ => CreateAssist(), StringComparer.Ordinal);
            var modeRecords = modes.ToDictionary(m => m, _ => new List<S12LiveCellRecord>(items.Count), StringComparer.Ordinal);
            var nonDeliverableByMode = modes.ToDictionary(m => m, _ => 0, StringComparer.Ordinal);
            var perCell = new List<object>(items.Count);
            var edgeCases = new List<object>();

            foreach (var w in items)
            {
                var decisions = modes.ToDictionary(
                    m => m,
                    m => EvalForGeneration(w.Before, w.Frames, m, w.StartGeneration),
                    StringComparer.Ordinal);

                var modeJson = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (string m in modes)
                {
                    var d = decisions[m];
                    if (d.Deliverable) nonDeliverableByMode[m]++;
                    bool piOk = S12SameDecision(d, EvalForGeneration(w.Before, w.Frames.TakeWhile(f => f.ElapsedMs <= S12MaxWindowMs).ToArray(), m, w.StartGeneration));
                    if (d.Triggered && d.SelectedFrameIndex is int selIdx)
                    {
                        int pos = Array.FindIndex(w.Frames, f => f.FrameIndex == selIdx);
                        var trunc = w.Frames.Take(pos + 1).ToArray();
                        var pois = trunc.Concat(w.Frames.Skip(pos + 1).Select(f => f with { Features = w.Before })).ToArray();
                        piOk = piOk
                            && S12SameDecision(d, EvalForGeneration(w.Before, trunc, m, w.StartGeneration))
                            && S12SameDecision(d, EvalForGeneration(w.Before, pois, m, w.StartGeneration));
                    }

                    bool ocrRan = false, cleanFailed = false, exactMatch = false, healthDisabled = false;
                    string[] mismatchFields = [];
                    int fastHits = 0, fastFields = 0, ppRois = 0;
                    double ocrMs = 0.0;
                    double? selPostSettleMs = null;

                    if (d.Triggered && d.SelectedFrameIndex is int selectedIndex && d.VisibleRoisAtSelection is int visibleAtSel)
                    {
                        if (visibleAtSel != 10 && visibleAtSel != 12)
                            throw new InvalidDataException($"Unexpected VisibleRoisAtSelection={visibleAtSel} in {groupName}/{m}.");
                        if (!w.FramePathsByIndex.TryGetValue(selectedIndex, out var selPath))
                            throw new InvalidDataException($"Selected frame {selectedIndex} bitmap path missing in {groupName}.");
                        selPostSettleMs = Math.Round(d.SelectedElapsedMs.GetValueOrDefault() - w.InitialWaitMs, 2);
                        using var selBmp = new Bitmap(selPath);
                        var ocrRois = rois.Take(visibleAtSel).ToArray();
                        var ocr = RunReal54Ocr(selBmp, ocrRois, w.ItemIndexForOcr, w.Rarity, recognizer, assists[m], cleaner);
                        ocrRan = true;
                        cleanFailed = !ocr.CleanSucceeded;
                        healthDisabled = ocr.HealthDisabledFallback;
                        var diffs = S12CleanFieldNames(CompareDiscFieldsPrivacySafe(ocr.CleanedDisc, w.ExpectedExport));
                        mismatchFields = diffs;
                        exactMatch = diffs.Length == 0;
                        fastHits = ocr.FastAssistHits;
                        fastFields = ocr.FastAssistTotal;
                        ppRois = ocr.PpOcrRois;
                        ocrMs = ocr.TotalOcrCleanMs;
                    }

                    double savingMs = d.Triggered && w.P0ElapsedMs.HasValue && d.SelectedElapsedMs.HasValue
                        ? w.P0ElapsedMs.Value - d.SelectedElapsedMs.Value : 0.0;
                    double earlyVsFinal = d.Triggered && d.SelectedElapsedMs.HasValue
                        ? w.LastSampleElapsedMs - d.SelectedElapsedMs.Value : 0.0;

                    modeRecords[m].Add(new S12LiveCellRecord(
                        w.LayoutRois, d.Triggered, d.SelectedElapsedMs, selPostSettleMs, d.FallbackOrReason,
                        savingMs, earlyVsFinal, piOk, ocrRan, cleanFailed, exactMatch, mismatchFields,
                        fastHits, fastFields, ppRois, healthDisabled, ocrMs));

                    if (!piOk || (ocrRan && (!exactMatch || cleanFailed || healthDisabled)))
                    {
                        edgeCases.Add(new
                        {
                            cohort = groupName,
                            mode = m,
                            id = w.IdLabel,
                            itemIndex = w.ItemIndexForOcr,
                            layoutRois = w.LayoutRois,
                            visibleRoisAtSelection = d.VisibleRoisAtSelection,
                            selectedFrameIndex = d.SelectedFrameIndex,
                            selectedElapsedMs = d.SelectedElapsedMs,
                            p0ElapsedMs = w.P0ElapsedMs.HasValue ? (double?)Math.Round(w.P0ElapsedMs.Value, 2) : null,
                            reason = d.FallbackOrReason,
                            prefixIndependent = piOk,
                            ocrRan,
                            exactMatch,
                            cleanFailed,
                            healthDisabled,
                            mismatchFields,
                            fastAssistHits = fastHits,
                            fastAssistFields = fastFields
                        });
                    }

                    modeJson[m] = new
                    {
                        triggered = d.Triggered,
                        selectedFrameIndex = d.SelectedFrameIndex,
                        selectedElapsedMs = d.SelectedElapsedMs,
                        visibleRoisAtSelection = d.VisibleRoisAtSelection,
                        reason = d.FallbackOrReason,
                        deliverable = d.Deliverable,
                        savingMs = Math.Round(savingMs, 2),
                        prefixIndependent = piOk,
                        ocrRan,
                        exactMatch,
                        cleanFailed,
                        healthDisabled,
                        mismatchFields,
                        fastAssistHits = fastHits,
                        fastAssistFields = fastFields
                    };
                }

                var dt = darkTroughById[w.IdLabel];
                perCell.Add(new
                {
                    id = w.IdLabel,
                    layoutRois = w.LayoutRois,
                    itemIndex = w.ItemIndexForOcr,
                    initialWaitMs = Math.Round(w.InitialWaitMs, 2),
                    p0ElapsedMs = w.P0ElapsedMs.HasValue ? (double?)Math.Round(w.P0ElapsedMs.Value, 2) : null,
                    windowSawDarkTrough = dt.WindowSawDarkTrough,
                    allFramesSawDarkTrough = dt.AllFramesSawDarkTrough,
                    modes = modeJson
                });
            }

            var modeSummaryObj = modes.ToDictionary(m => m, m =>
            {
                var recs = modeRecords[m];
                return new
                {
                    overall = S12BuildLiveModeSummary(recs, _ => true, hasP0Baseline: true, "all", isSequentialHealthWindow: true),
                    roi10 = S12BuildLiveModeSummary(recs, r => r.LayoutRois == 10, hasP0Baseline: true, "10-ROI", isSequentialHealthWindow: false),
                    roi12 = S12BuildLiveModeSummary(recs, r => r.LayoutRois == 12, hasP0Baseline: true, "12-ROI", isSequentialHealthWindow: false),
                    prefixIndependentChecked = recs.Count,
                    prefixIndependenceFailures = recs.Count(r => !r.PrefixIndependent),
                    nonDeliverableViolations = nonDeliverableByMode[m]
                };
            }, StringComparer.Ordinal);

            int prefixFailures = modeRecords.Values.Sum(list => list.Count(r => !r.PrefixIndependent));
            bool modesGatePassed = modes.All(m =>
            {
                var recs = modeRecords[m];
                var ocrRecs = recs.Where(r => r.OcrRan).ToArray();
                bool first12Pass = ocrRecs.Length < 12
                    || ocrRecs.Take(12).Sum(r => r.FastAssistHits) >= S12First12TemplateThreshold;
                return nonDeliverableByMode[m] == 0
                    && ocrRecs.All(r => !r.CleanFailed && r.ExactMatch && !r.HealthDisabled)
                    && first12Pass;
            });
            bool groupGatePassed = prefixFailures == 0 && modesGatePassed;

            int winDtCount = items.Count(w => darkTroughById[w.IdLabel].WindowSawDarkTrough);
            int allDtCount = items.Count(w => darkTroughById[w.IdLabel].AllFramesSawDarkTrough);
            object summary = new
            {
                dataset = groupName,
                totalCells = items.Count,
                n10 = items.Count(x => x.LayoutRois == 10),
                n12 = items.Count(x => x.LayoutRois == 12),
                referenceKind = "same_run_P0_export",
                savingBaseline = "p0Ms = InitialWaitMs + InnerAcceptedPostSettleMs; saving = p0Ms - selectedClickRelativeMs",
                p0ClickRelativeMs = new
                {
                    overall = S12TimingStats(items.Select(x => x.P0ElapsedMs)),
                    roi10 = S12TimingStats(items.Where(x => x.LayoutRois == 10).Select(x => x.P0ElapsedMs)),
                    roi12 = S12TimingStats(items.Where(x => x.LayoutRois == 12).Select(x => x.P0ElapsedMs))
                },
                darkTroughObservation = new
                {
                    windowSawDarkTrough = winDtCount,
                    windowTotal = items.Count,
                    windowRatePct = Math.Round(100.0 * winDtCount / items.Count, 2),
                    allFramesSawDarkTrough = allDtCount,
                    allFramesTotal = items.Count,
                    allFramesRatePct = Math.Round(100.0 * allDtCount / items.Count, 2)
                },
                modes = modeSummaryObj,
                prefixIndependenceFailuresTotal = prefixFailures,
                groupGatePassed
            };
            return (summary, perCell, edgeCases, prefixFailures, groupGatePassed);
        }

        Console.WriteLine($"s12_holdout_replay.progress=evaluating_HoldoutEligible; count={eligibleItems.Count}");
        var hEligible = RunHoldoutGroup("HoldoutEligible", eligibleItems);
        Console.WriteLine($"s12_holdout_replay.progress=evaluating_HoldoutAllDirect; count={allDirectItems.Count}");
        var hAllDirect = RunHoldoutGroup("HoldoutAllDirect", allDirectItems);
        Console.WriteLine($"s12_holdout_replay.progress=evaluating_HoldoutPure10Roi; count={pure10Items.Count}");
        var hPure10 = RunHoldoutGroup("HoldoutPure10Roi", pure10Items);

        int totalPrefixFailures = hEligible.PrefixFailures + hAllDirect.PrefixFailures + hPure10.PrefixFailures;
        bool holdoutGatePassed = totalPrefixFailures == 0
            && hEligible.GroupGatePassed
            && hAllDirect.GroupGatePassed
            && hPure10.GroupGatePassed;

        var report = new
        {
            datasetRole = "independent_holdout_pixel_trace_counterfactual_54_ocr_replay",
            deliverability = "non_deliverable_offline_replay_decisions_always_deliverable_false",
            deliverable = false,
            sessionSummary = new
            {
                queued = trace.SessionSummary.Queued,
                completed = trace.SessionSummary.Completed,
                failed = trace.SessionSummary.Failed,
                filtered = trace.SessionSummary.Filtered
            },
            pixelTrace = new
            {
                panelWidth = trace.PixelTrace.PanelWidth,
                panelHeight = trace.PixelTrace.PanelHeight,
                filesQueued = trace.PixelTrace.FilesQueued,
                filesWritten = trace.PixelTrace.FilesWritten,
                droppedFrames = trace.PixelTrace.DroppedFrames,
                writeFailures = trace.PixelTrace.WriteFailures,
                drainTimedOut = trace.PixelTrace.DrainTimedOut
            },
            cohortDiagnostics = new
            {
                recordedCells = trace.Cells.Length,
                nonDirectCells = nonDirectCells,
                holdoutEligibleCount = eligibleItems.Count,
                holdoutEligible10Roi = eligibleItems.Count(w => w.LayoutRois == 10),
                holdoutEligible12Roi = eligibleItems.Count(w => w.LayoutRois == 12),
                holdoutAllDirectCount = allDirectItems.Count,
                holdoutAllDirect10Roi = allDirectItems.Count(w => w.LayoutRois == 10),
                holdoutAllDirect12Roi = allDirectItems.Count(w => w.LayoutRois == 12),
                holdoutPure10RoiCount = pure10Items.Count,
                transitions12To10,
                transitions10To12
            },
            darkTroughAllDirect = new
            {
                total = allDirectItems.Count,
                windowSawDarkTrough = allDirectItems.Count(w => darkTroughById[w.IdLabel].WindowSawDarkTrough),
                windowMissCount = allDirectItems.Count(w => !darkTroughById[w.IdLabel].WindowSawDarkTrough),
                allFramesSawDarkTrough = allDirectItems.Count(w => darkTroughById[w.IdLabel].AllFramesSawDarkTrough),
                allFramesMissCount = allDirectItems.Count(w => !darkTroughById[w.IdLabel].AllFramesSawDarkTrough),
                missDetails = darkTroughMissDetails
            },
            gate = new
            {
                passed = holdoutGatePassed,
                holdoutEligiblePassed = hEligible.GroupGatePassed,
                holdoutAllDirectPassed = hAllDirect.GroupGatePassed,
                holdoutPure10RoiPassed = hPure10.GroupGatePassed,
                prefixIndependenceFailures = totalPrefixFailures
            },
            clock = "click-relative = InitialWaitMs + PostSettleElapsedMs vs P0 InitialWaitMs + InnerAcceptedPostSettleMs",
            ocrConfig = new
            {
                engine = "real .54 PaddleOcrRecognizer + FastOcrAssistEngine + DriveDiscCleaner",
                routingMode = ProfileRoutingMode.Strict.ToString(),
                visualProfileId = "local-1920x1080-current",
                templateIndexValidated = true,
                independentAssistPerModePerDataset = true,
                warmedUpViaSeparateThrowawayAssist = true,
                tenRoiOcrSlicing = "rois.Take(decision.VisibleRoisAtSelection.Value) so 10-ROI frames pass exactly 10 ROIs",
                first12ItemsTemplateThreshold = S12First12TemplateThreshold,
                layoutSplitBasis = "cell layout (InnerAcceptedVisibleRoiCount): 10-ROI (3 substat) vs 12-ROI (4 substat)"
            },
            datasets = new
            {
                HoldoutEligible = hEligible.Summary,
                HoldoutAllDirect = hAllDirect.Summary,
                HoldoutPure10Roi = hPure10.Summary
            },
            edgeCasesAndMismatches = hEligible.EdgeCases.Concat(hAllDirect.EdgeCases).Concat(hPure10.EdgeCases).ToArray(),
            perCell = new
            {
                HoldoutEligible = hEligible.PerCell,
                HoldoutAllDirect = hAllDirect.PerCell,
                HoldoutPure10Roi = hPure10.PerCell
            },
            totalS12AndP2RealPrefixIndependenceFailures = totalPrefixFailures
        };

        using (var output = new FileStream(reportPath, FileMode.CreateNew))
            JsonSerializer.Serialize(output, report, JsonDefaults.Write);

        Console.WriteLine($"s12_holdout_replay.completed=true; gatePassed={holdoutGatePassed}; " +
            $"eligible={eligibleItems.Count}; allDirect={allDirectItems.Count}; pure10={pure10Items.Count}; " +
            $"darkTroughWindow={allDirectItems.Count(w => darkTroughById[w.IdLabel].WindowSawDarkTrough)}/{allDirectItems.Count}; " +
            $"darkTroughAllFrames={allDirectItems.Count(w => darkTroughById[w.IdLabel].AllFramesSawDarkTrough)}/{allDirectItems.Count}; " +
            $"deliverable=false; realPrefixIndependenceFailures={totalPrefixFailures}");
        return holdoutGatePassed ? 0 : 1;
    }
}
