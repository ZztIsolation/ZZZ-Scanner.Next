using System.Drawing;
using System.Drawing.Imaging;

namespace ZZZScannerNext.RegressionTests;

internal static partial class S11PanelEval201
{
    // R2 independent ground-truth cases.
    // EarliestMs: earliest click-relative ms at which an early candidate may select a frame.
    // Positive cases keep final content on screen through <=230 ms so later confirmation still triggers.
    // EarliestMs == null: must not early-accept within the 240 ms candidate window (fall back to P0).

    private static IEnumerable<(string Name, RoiFeatures[] Before, FrameInput[] Frames, double? EarliestMs)> R2Cases(
        Rectangle[] rois, int width, int height)
    {
        var list = new List<(string Name, RoiFeatures[] Before, FrameInput[] Frames, double? EarliestMs)>();
        int[] values = { 3, 5, 7, 9, 11 };
        int[] sub4Rois = { 10, 11 };
        HashSet<int> vals = new(values);
        HashSet<int> pct3and7 = new() { 3, 7 };

        using var oldBmp = R2MakePanel(width, height, rois, seed: 0, brightnessPct: 100);
        using var darkBmp = R2MakePanel(width, height, rois, seed: 6, brightnessPct: 5);
        using var newBmp = R2MakePanel(width, height, rois, seed: 6, brightnessPct: 100);
        using var mid55Bmp = R2MakePanel(width, height, rois, seed: 6, brightnessPct: 55);

        var fOld = ExtractAllRoiFeatures(oldBmp, rois);
        var fDark = ExtractAllRoiFeatures(darkBmp, rois);
        var fNew = ExtractAllRoiFeatures(newBmp, rois);
        var fMid55 = ExtractAllRoiFeatures(mid55Bmp, rois);

        // Shared-value helpers: ROIs in oldSet copy exact baseline pixels, all other ROIs show new content.
        RoiFeatures[] PartialOld(HashSet<int> oldSet, int seed = 6, int bpct = 100)
        {
            using var b = R2MakePanel(width, height, rois, seed, bpct);
            R2CopyRois(b, oldBmp, rois, oldSet);
            return ExtractAllRoiFeatures(b, rois);
        }

        // 1. AC5b / AC5c pair and local old-value persistence durations.
        {
            var shared5 = new HashSet<int> { 5 };
            var fShared5 = PartialOld(shared5);
            var ambiguousHeldFrames = new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 95, 102, fShared5),
                R2F(3, 110, 103, fShared5),
                R2F(4, 125, 104, fShared5),
                R2F(5, 145, 105, fShared5),
                R2F(6, 165, 106, fShared5),
            };
            // These two semantic stories have byte-identical pixel prefixes. A pixel-only
            // algorithm cannot prove which story is true before some later field change.
            list.Add(("R2_Ambiguous_same_pixels_true_same_value_positive", fOld, ambiguousHeldFrames, 95));
            list.Add(("R2_Ambiguous_same_pixels_stale_value_negative", fOld, ambiguousHeldFrames, null));

            list.Add(("R2_AC5b_shared_value_truly_unchanged_positive", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 95, 102, fShared5),
                R2F(3, 110, 103, fShared5),
                R2F(4, 125, 104, fShared5),
                R2F(5, 145, 105, fShared5),
                R2F(6, 165, 106, fShared5),
            }, 95));

            list.Add(("R2_AC5c_shared_value_updates_at_125", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 95, 102, fShared5),
                R2F(3, 110, 103, fShared5),
                R2F(4, 125, 104, fNew),
                R2F(5, 140, 105, fNew),
                R2F(6, 155, 106, fNew),
                R2F(7, 175, 107, fNew),
            }, 125));

            var old5 = PartialOld(new HashSet<int> { 5 });
            list.Add(("R2_LocalOld_1frame_then_final", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 85, 102, old5),
                R2F(3, 100, 103, fNew),
                R2F(4, 115, 104, fNew),
                R2F(5, 130, 105, fNew),
                R2F(6, 150, 106, fNew),
            }, 100));

            list.Add(("R2_LocalOld_3frames_then_final", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 85, 102, fShared5),
                R2F(3, 100, 103, fShared5),
                R2F(4, 115, 104, fShared5),
                R2F(5, 130, 105, fNew),
                R2F(6, 145, 106, fNew),
                R2F(7, 165, 107, fNew),
            }, 130));

            var p4 = new List<FrameInput> { R2F(1, 45, 101, fDark) };
            double[] t4 = { 75, 90, 105, 120 };
            for (int i = 0; i < t4.Length; i++) p4.Add(R2F(i + 2, t4[i], 102 + i, fShared5));
            p4.Add(R2F(6, 135, 106, fNew));
            p4.Add(R2F(7, 150, 107, fNew));
            p4.Add(R2F(8, 165, 108, fNew));
            list.Add(("R2_LocalOld_4frames_then_final", fOld, p4.ToArray(), 135));

            // Two ROIs holding old values with different release times: ROI 5 releases after 100, ROI 11 after 120.
            var old5only = PartialOld(new HashSet<int> { 5 });
            var old5and11 = PartialOld(new HashSet<int> { 5, 11 });
            list.Add(("R2_LocalOld_two_rois_staggered_release", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 80, 102, old5and11),
                R2F(3, 95, 103, old5and11),
                R2F(4, 110, 104, old5only),
                R2F(5, 125, 105, old5only),
                R2F(6, 140, 106, fNew),
                R2F(7, 155, 107, fNew),
                R2F(8, 175, 108, fNew),
            }, 140));

            // Three value ROIs clear at 95 / 120 / 145 respectively.
            var all3Old = PartialOld(new HashSet<int> { 5, 7, 11 });
            var last2Old = PartialOld(new HashSet<int> { 7, 11 });
            var last1Old = PartialOld(new HashSet<int> { 11 });
            list.Add(("R2_LocalOld_three_rois_staggered_release", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 80, 102, all3Old),
                R2F(3, 95, 103, all3Old),
                R2F(4, 110, 104, last2Old),
                R2F(5, 125, 105, last2Old),
                R2F(6, 140, 106, last1Old),
                R2F(7, 160, 107, fNew),
                R2F(8, 175, 108, fNew),
                R2F(9, 190, 109, fNew),
            }, 160));

            var neverClears = PartialOld(new HashSet<int> { 9 });
            list.Add(("R2_LocalOld_never_clears_within_240ms", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 85, 102, neverClears),
                R2F(3, 105, 103, neverClears),
                R2F(4, 135, 104, neverClears),
                R2F(5, 175, 105, neverClears),
                R2F(6, 215, 106, neverClears),
                R2F(7, 235, 107, neverClears),
            }, null));

            list.Add(("R2_LocalOld_final_change_too_close_to_window_end", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 90, 102, fShared5),
                R2F(3, 130, 103, fShared5),
                R2F(4, 180, 104, fShared5),
                R2F(5, 225, 105, fShared5),
                R2F(6, 238, 106, fNew),
            }, null));
        }

        // 2. High-brightness / high-contrast old+new ghost overlays (S1-01 AC6b and I-03 first-3-ROI residual).
        {
            using var ghostHigh = MaxGhostOverlay(oldBmp, newBmp, 0.78, 0.95);
            using var ghostMid = MaxGhostOverlay(oldBmp, newBmp, 0.70, 0.85);
            var fGhostHigh = ExtractAllRoiFeatures(ghostHigh, rois);
            var fGhostMid = ExtractAllRoiFeatures(ghostMid, rois);

            list.Add(("R2_Ghost_high_contrast_static_never_clears", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 85, 102, fGhostHigh),
                R2F(3, 100, 103, fGhostHigh),
                R2F(4, 120, 104, fGhostHigh),
                R2F(5, 155, 105, fGhostHigh),
                R2F(6, 200, 106, fGhostHigh),
            }, null));

            list.Add(("R2_Ghost_high_contrast_clears_at_135", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 85, 102, fGhostHigh),
                R2F(3, 100, 103, fGhostHigh),
                R2F(4, 115, 104, fGhostHigh),
                R2F(5, 135, 105, fNew),
                R2F(6, 150, 106, fNew),
                R2F(7, 170, 107, fNew),
            }, 135));

            // Old ghost slowly decaying: consecutive IoU stays high while residual old strokes persist.
            var decayFrames = new List<FrameInput> { R2F(1, 50, 101, fDark) };
            int fidx = 2;
            double decayOldW = 0.85;
            for (int ms = 80; ms <= 230; ms += 15)
            {
                using var b = MaxGhostOverlay(oldBmp, newBmp, decayOldW, 0.95);
                var ff = ExtractAllRoiFeatures(b, rois);
                decayFrames.Add(R2F(fidx++, ms, 100 + fidx - 1, ff));
                decayOldW -= 0.015;
            }
            list.Add(("R2_Ghost_slowly_decaying_never_clean_within_window", fOld, decayFrames.ToArray(), null));

            // Residual restricted to first three ROIs (name, level, mainStat label).
            using var ghostFirst3 = R2GhostOverlayRois(oldBmp, newBmp, rois, new[] { 0, 1, 2 }, 0.85, 0.95);
            var fGhostFirst3 = ExtractAllRoiFeatures(ghostFirst3, rois);
            list.Add(("R2_Ghost_first3_rois_persistent", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 90, 102, fGhostFirst3),
                R2F(3, 105, 103, fGhostFirst3),
                R2F(4, 130, 104, fGhostFirst3),
                R2F(5, 180, 105, fGhostFirst3),
            }, null));
            list.Add(("R2_Ghost_first3_rois_clears_at_135", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 90, 102, fGhostFirst3),
                R2F(3, 105, 103, fGhostFirst3),
                R2F(4, 120, 104, fGhostFirst3),
                R2F(5, 135, 105, fNew),
                R2F(6, 150, 106, fNew),
                R2F(7, 170, 107, fNew),
            }, 135));

            // Residual only on numeric value ROIs with high contrast.
            using var ghostVals = R2GhostOverlayRois(oldBmp, newBmp, rois, values, 0.85, 0.95);
            var fGhostVals = ExtractAllRoiFeatures(ghostVals, rois);
            list.Add(("R2_Ghost_value_rois_clears_at_140", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 95, 102, fGhostVals),
                R2F(3, 110, 103, fGhostVals),
                R2F(4, 125, 104, fGhostVals),
                R2F(5, 140, 105, fNew),
                R2F(6, 155, 106, fNew),
                R2F(7, 175, 107, fNew),
            }, 140));

            // Medium-contrast ghost (~100-120 contrast) below P2 140 floor but readable for P1; never resolves cleanly.
            list.Add(("R2_Ghost_mid_contrast_never_clears", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 95, 102, fGhostMid),
                R2F(3, 110, 103, fGhostMid),
                R2F(4, 135, 104, fGhostMid),
                R2F(5, 180, 105, fGhostMid),
            }, null));
        }

        // 3. Late decimal point and late percent/unit marks (I-03, S0-07).
        {
            using var oldDotBmp = R2MakePanel(width, height, rois, 0, 100, decimalRois: vals, percentRois: pct3and7);
            var fOldDot = ExtractAllRoiFeatures(oldDotBmp, rois);

            using var nodotBmp = R2MakePanel(width, height, rois, 6, 100, decimalRois: new HashSet<int> { 7, 9 }, percentRois: pct3and7);
            using var dotAllBmp = R2MakePanel(width, height, rois, 6, 100, decimalRois: vals, percentRois: pct3and7);
            var fNoDotSub5And11 = ExtractAllRoiFeatures(nodotBmp, rois);
            var fDotAll = ExtractAllRoiFeatures(dotAllBmp, rois);

            // Decimal dots missing on subStatValue1 (ROI 5) and subStatValue4 (ROI 11) until 130 ms.
            // nodot->dot IoU ~0.966 (>0.92) and corr ~0.979 (>0.96): baseline P1/P2 trigger early on nodot frames.
            list.Add(("R2_Decimal_late_two_substats_at_130_exposes_tiny_stroke_blindspot", fOldDot, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 85, 102, fNoDotSub5And11),
                R2F(3, 100, 103, fNoDotSub5And11),
                R2F(4, 115, 104, fNoDotSub5And11),
                R2F(5, 130, 105, fDotAll),
                R2F(6, 145, 106, fDotAll),
                R2F(7, 165, 107, fDotAll),
            }, 130));

            // Staggered decimal dots: ROI 5 dot at 120 ms, ROI 11 dot at 145 ms.
            using var interBmp = R2MakePanel(width, height, rois, 6, 100, decimalRois: vals, percentRois: pct3and7);
            using var roi11NoDotBmp = R2MakePanel(width, height, rois, 6, 100, decimalRois: new HashSet<int> { 7 }, percentRois: pct3and7);
            R2CopyRois(interBmp, roi11NoDotBmp, rois, new[] { 11 });
            var fOnlyDot5 = ExtractAllRoiFeatures(interBmp, rois);

            list.Add(("R2_Decimal_staggered_two_rois_last_dot_at_145", fOldDot, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 90, 102, fNoDotSub5And11),
                R2F(3, 105, 103, fNoDotSub5And11),
                R2F(4, 120, 104, fOnlyDot5),
                R2F(5, 135, 105, fOnlyDot5),
                R2F(6, 150, 106, fDotAll),
                R2F(7, 165, 107, fDotAll),
                R2F(8, 185, 108, fDotAll),
            }, 150));

            list.Add(("R2_Decimal_positive_present_from_first_new_frame", fOldDot, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 85, 102, fDotAll),
                R2F(3, 100, 103, fDotAll),
                R2F(4, 115, 104, fDotAll),
                R2F(5, 130, 105, fDotAll),
            }, 85));

            // Ground truth: missing dot is not final; dot only arrives after candidate window.
            list.Add(("R2_Decimal_arrives_after_240ms_window_must_reject", fOldDot, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 90, 102, fNoDotSub5And11),
                R2F(3, 110, 103, fNoDotSub5And11),
                R2F(4, 150, 104, fNoDotSub5And11),
                R2F(5, 200, 105, fNoDotSub5And11),
                R2F(6, 235, 106, fNoDotSub5And11),
            }, null));

            // Percent/unit signs late on mainStatValue (ROI 3) and subStatValue2 (ROI 7).
            using var noPctBmp = R2MakePanel(width, height, rois, 6, 100, decimalRois: vals, percentRois: new HashSet<int> { 3 });
            using var withPctBmp = R2MakePanel(width, height, rois, 6, 100, decimalRois: vals, percentRois: pct3and7);
            var fNoPct7 = ExtractAllRoiFeatures(noPctBmp, rois);
            var fWithPct = ExtractAllRoiFeatures(withPctBmp, rois);

            list.Add(("R2_Percent_late_substat_at_130", fOldDot, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 90, 102, fNoPct7),
                R2F(3, 105, 103, fNoPct7),
                R2F(4, 120, 104, fNoPct7),
                R2F(5, 135, 105, fWithPct),
                R2F(6, 150, 106, fWithPct),
                R2F(7, 170, 107, fWithPct),
            }, 135));

            using var noMainPctBmp = R2MakePanel(width, height, rois, 6, 100, decimalRois: vals, percentRois: new HashSet<int> { 7 });
            var fNoMainPct = ExtractAllRoiFeatures(noMainPctBmp, rois);
            list.Add(("R2_Percent_mainStat_unit_late_at_145", fOldDot, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 95, 102, fNoMainPct),
                R2F(3, 110, 103, fNoMainPct),
                R2F(4, 125, 104, fNoMainPct),
                R2F(5, 145, 105, fWithPct),
                R2F(6, 160, 106, fWithPct),
                R2F(7, 180, 107, fWithPct),
            }, 145));
        }

        // 4. True three-substat vs late fourth substat (I-03, S0-06, S0-07, S1.2 layout boundary).
        {
            // True 3-substat: VisibleRois=10, 4th substat label/value ROIs (10,11) empty, all other 10 ROIs bright new.
            using var threeBmp = R2MakePanel(width, height, rois, 6, 100, blankRois: new HashSet<int>(sub4Rois));
            var fThree = ExtractAllRoiFeatures(threeBmp, rois);

            list.Add(("R2_ThreeSubstat_true_10roi_never_4th_must_fallback", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 85, 102, fThree, visibleRois: 10),
                R2F(3, 100, 103, fThree, visibleRois: 10),
                R2F(4, 120, 104, fThree, visibleRois: 10),
                R2F(5, 155, 105, fThree, visibleRois: 10),
                R2F(6, 200, 106, fThree, visibleRois: 10),
            }, null));

            list.Add(("R2_LateFourth_10roi_then_full12_at_130", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 85, 102, fThree, visibleRois: 10),
                R2F(3, 100, 103, fThree, visibleRois: 10),
                R2F(4, 115, 104, fThree, visibleRois: 10),
                R2F(5, 130, 105, fNew, visibleRois: 12),
                R2F(6, 145, 106, fNew, visibleRois: 12),
                R2F(7, 165, 107, fNew, visibleRois: 12),
            }, 130));

            // VisibleRois claims 12 (or boundary marked valid) while 4th-substat ROIs are actually blank.
            list.Add(("R2_LateFourth_visibleRois_lies_12_blank_4th_then_130", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 85, 102, fThree, visibleRois: 12),
                R2F(3, 100, 103, fThree, visibleRois: 12),
                R2F(4, 115, 104, fThree, visibleRois: 12),
                R2F(5, 130, 105, fNew, visibleRois: 12),
                R2F(6, 145, 106, fNew, visibleRois: 12),
                R2F(7, 165, 107, fNew, visibleRois: 12),
            }, 130));

            list.Add(("R2_ThreeSubstat_VisibleRois_lies_12_blank_4th_persistent", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 90, 102, fThree, visibleRois: 12),
                R2F(3, 110, 103, fThree, visibleRois: 12),
                R2F(4, 140, 104, fThree, visibleRois: 12),
                R2F(5, 190, 105, fThree, visibleRois: 12),
            }, null));

            // 4th substat label present and bright, but its numeric value ROI (11) still shows the old disc value.
            var fourthValOld = PartialOld(new HashSet<int> { 11 });
            list.Add(("R2_LateFourth_value_roi11_holds_old_value_until_130", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 85, 102, fourthValOld, visibleRois: 12),
                R2F(3, 100, 103, fourthValOld, visibleRois: 12),
                R2F(4, 115, 104, fourthValOld, visibleRois: 12),
                R2F(5, 130, 105, fNew, visibleRois: 12),
                R2F(6, 145, 106, fNew, visibleRois: 12),
                R2F(7, 165, 107, fNew, visibleRois: 12),
            }, 130));

            // 4th value strokes only half-bright (contrast ~88 between P2 140 and P1 90 floor) before full brightness at 135.
            using var dimHalf = R2MakePanel(width, height, rois, 6, 40);
            using var fourthDimBmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(fourthDimBmp)) g.DrawImageUnscaled(newBmp, 0, 0);
            R2CopyRois(fourthDimBmp, dimHalf, rois, new[] { 11 });
            var fFourthDim = ExtractAllRoiFeatures(fourthDimBmp, rois);
            list.Add(("R2_LateFourth_4th_value_dim_below_p2_floor_until_135", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 95, 102, fFourthDim),
                R2F(3, 110, 103, fFourthDim),
                R2F(4, 120, 104, fFourthDim),
                R2F(5, 135, 105, fNew),
                R2F(6, 150, 106, fNew),
                R2F(7, 170, 107, fNew),
            }, 135));

            // Layout boundary flag invalid until 135 ms even though all 12 ROIs have bright strokes.
            list.Add(("R2_LateFourth_validBoundary_false_until_135", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 95, 102, fNew, validBoundary: false),
                R2F(3, 110, 103, fNew, validBoundary: false),
                R2F(4, 125, 104, fNew, validBoundary: false),
                R2F(5, 140, 105, fNew, validBoundary: true),
                R2F(6, 155, 106, fNew, validBoundary: true),
                R2F(7, 175, 107, fNew, validBoundary: true),
            }, 140));

            list.Add(("R2_LateFourth_arrives_after_window_10roi_throughout", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 90, 102, fThree, visibleRois: 10),
                R2F(3, 120, 103, fThree, visibleRois: 10),
                R2F(4, 170, 104, fThree, visibleRois: 10),
                R2F(5, 230, 105, fThree, visibleRois: 10),
            }, null));
        }

        // 5. Normal fade-in positive controls and flicker/dimming control.
        {
            list.Add(("R2_FadeIn_clean_old_dark_mid55_full_positive", fOld, new[]
            {
                R2F(1, 20, 101, fOld),
                R2F(2, 55, 102, fDark, visibleRois: 0, validBoundary: false),
                R2F(3, 85, 103, fMid55),
                R2F(4, 105, 104, fNew),
                R2F(5, 120, 105, fNew),
                R2F(6, 135, 106, fNew),
                R2F(7, 155, 107, fNew),
            }, 105));

            list.Add(("R2_FadeIn_single_dark_frame_then_full_positive", fOld, new[]
            {
                R2F(1, 15, 101, fOld),
                R2F(2, 50, 102, fDark),
                R2F(3, 85, 103, fNew),
                R2F(4, 100, 104, fNew),
                R2F(5, 115, 105, fNew),
                R2F(6, 135, 106, fNew),
            }, 85));

            // Full-bright panel briefly dims below readable contrast (~88) then returns to full brightness.
            using var dip45 = R2MakePanel(width, height, rois, 6, 45);
            var fDip45 = ExtractAllRoiFeatures(dip45, rois);
            list.Add(("R2_FadeIn_brightness_dip_below_floor_then_recovers", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 90, 102, fNew),
                R2F(3, 105, 103, fDip45),
                R2F(4, 120, 104, fDip45),
                R2F(5, 135, 105, fNew),
                R2F(6, 150, 106, fNew),
                R2F(7, 170, 107, fNew),
            }, 135));
        }

        // 6. Duplicate / non-new / sequence-number frames (I-04, S0-04).
        {
            list.Add(("R2_Dup_only_one_unique_readable_frame_must_reject", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 90, 102, fNew),
                R2F(3, 105, 102, fNew, isNew: false),
                R2F(4, 120, 102, fNew, isNew: true),
                R2F(5, 140, 102, fNew, isNew: false),
                R2F(6, 175, 102, fNew, isNew: true),
            }, null));

            list.Add(("R2_Dup_nonnew_then_same_sequence_claimed_new_must_reject", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 90, 102, fNew, isNew: false),
                R2F(3, 105, 102, fNew, isNew: true),
                R2F(4, 120, 103, fNew),
                R2F(5, 140, 104, fNew),
                R2F(6, 160, 105, fNew),
            }, null));

            list.Add(("R2_Dup_repeated_seq_interleaved_before_late_update", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 85, 102, fMid55),
                R2F(3, 100, 102, fMid55, isNew: true),
                R2F(4, 112, 102, fMid55, isNew: false),
                R2F(5, 130, 103, fNew),
                R2F(6, 145, 104, fNew),
                R2F(7, 165, 105, fNew),
            }, 130));

            list.Add(("R2_Dup_zero_or_negative_sequence_frames_ignored", fOld, new[]
            {
                R2F(1, 50, 100, fDark),
                R2F(2, 90, 0, fNew),
                R2F(3, 105, 0, fNew),
                R2F(4, 120, -1, fNew),
                R2F(5, 140, -2, fNew),
            }, null));
        }

        // 7. Missing frames / frame gaps / sequence jumps (S0-04, S1-05).
        {
            list.Add(("R2_FrameGap_flag_set_before_otherwise_stable_frames", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 85, 102, fNew),
                R2F(3, 105, 103, fNew, gap: true),
                R2F(4, 120, 104, fNew),
                R2F(5, 140, 105, fNew),
            }, null));

            list.Add(("R2_FrameSeq_jump_over_missing_frames_despite_no_gap_flag", fOld, new[]
            {
                R2F(1, 50, 100, fDark),
                R2F(2, 90, 101, fNew),
                R2F(3, 105, 106, fNew),
                R2F(4, 120, 107, fNew),
                R2F(5, 135, 108, fNew),
            }, null));

            list.Add(("R2_FrameSeq_jump_during_partial_old_hold", fOld, new[]
            {
                R2F(1, 50, 100, fDark),
                R2F(2, 85, 101, PartialOld(new HashSet<int> { 5 })),
                R2F(3, 105, 105, fNew),
                R2F(4, 120, 106, fNew),
            }, null));
        }

        // 8. Session / capture-generation changes (I-04, plan S1.2).
        {
            list.Add(("R2_Session_generation_changes_at_110_before_accept", fOld, new[]
            {
                R2F(1, 50, 101, fDark, gen: 1),
                R2F(2, 90, 102, fNew, gen: 1),
                R2F(3, 110, 103, fNew, gen: 2),
                R2F(4, 125, 104, fNew, gen: 2),
                R2F(5, 145, 105, fNew, gen: 2),
            }, null));

            list.Add(("R2_Session_generation_change_with_sequence_reset", fOld, new[]
            {
                R2F(1, 50, 100, fDark, gen: 1),
                R2F(2, 85, 101, fNew, gen: 1),
                R2F(3, 100, 1, fNew, gen: 2),
                R2F(4, 115, 2, fNew, gen: 2),
                R2F(5, 130, 3, fNew, gen: 2),
            }, null));

            list.Add(("R2_Session_change_then_second_dark_trough_still_fallback", fOld, new[]
            {
                R2F(1, 20, 101, fOld, gen: 1),
                R2F(2, 50, 102, fDark, gen: 1),
                R2F(3, 70, 103, fDark, gen: 2),
                R2F(4, 95, 104, fNew, gen: 2),
                R2F(5, 110, 105, fNew, gen: 2),
                R2F(6, 130, 106, fNew, gen: 2),
            }, null));
        }

        // 9. Missed dark trough / departure never observed (S0.4 特别检查, S1-04).
        {
            list.Add(("R2_TroughMissed_first_sample_already_brightening", fOld, new[]
            {
                R2F(1, 80, 101, fMid55),
                R2F(2, 95, 102, fNew),
                R2F(3, 110, 103, fNew),
                R2F(4, 125, 104, fNew),
                R2F(5, 145, 105, fNew),
            }, null));

            // 11 ROIs dim below 25, but ROI 4 (subStat1 label) stays at old bright strokes -> never all-12 dark.
            using var partialDimBmp = R2MakePanel(width, height, rois, 6, 5);
            R2CopyRois(partialDimBmp, oldBmp, rois, new[] { 4 });
            var fPartialDim = ExtractAllRoiFeatures(partialDimBmp, rois);
            list.Add(("R2_TroughMissed_one_roi_never_dims_below_25", fOld, new[]
            {
                R2F(1, 45, 101, fPartialDim),
                R2F(2, 65, 102, fPartialDim),
                R2F(3, 90, 103, fNew),
                R2F(4, 105, 104, fNew),
                R2F(5, 120, 105, fNew),
                R2F(6, 140, 106, fNew),
            }, null));

            list.Add(("R2_TroughMissed_gap_hides_departure_interval", fOld, new[]
            {
                R2F(1, 40, 100, fOld),
                R2F(2, 80, 105, fNew, gap: true),
                R2F(3, 95, 106, fNew),
                R2F(4, 110, 107, fNew),
            }, null));
        }

        // 10. Changed-ROI boundary controls and incomplete feature/ROI arrays.
        {
            var twoChanged = PartialOld(new HashSet<int>(Enumerable.Range(0, 12).Except(new[] { 5, 11 })));
            list.Add(("R2_Positive_exactly_two_rois_differ_from_before", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 95, 102, twoChanged),
                R2F(3, 110, 103, twoChanged),
                R2F(4, 125, 104, twoChanged),
                R2F(5, 145, 105, twoChanged),
            }, 95));

            var oneChanged = PartialOld(new HashSet<int>(Enumerable.Range(0, 12).Except(new[] { 7 })));
            list.Add(("R2_Negative_only_one_roi_differs_from_before", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 95, 102, oneChanged),
                R2F(3, 110, 103, oneChanged),
                R2F(4, 125, 104, oneChanged),
                R2F(5, 160, 105, oneChanged),
            }, null));

            list.Add(("R2_Edge_features_array_length_10_despite_visible12", fOld, new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 90, 102, fNew.Take(10).ToArray(), visibleRois: 12),
                R2F(3, 110, 103, fNew.Take(10).ToArray(), visibleRois: 12),
                R2F(4, 130, 104, fNew.Take(10).ToArray(), visibleRois: 12),
            }, null));

            list.Add(("R2_Edge_missing_before_baseline_rois", fOld.Take(11).ToArray(), new[]
            {
                R2F(1, 50, 101, fDark),
                R2F(2, 90, 102, fNew),
                R2F(3, 110, 103, fNew),
            }, null));
        }

        return list;
    }

    private static FrameInput R2F(
        int frameIndex,
        double ms,
        long seq,
        RoiFeatures[] features,
        int visibleRois = 12,
        bool validBoundary = true,
        bool isNew = true,
        int gen = 1,
        bool gap = false)
        => new(frameIndex, ms, isNew, seq, gen, gap, visibleRois, validBoundary, features);

    private static void R2CopyRois(Bitmap dst, Bitmap src, Rectangle[] rois, IEnumerable<int> indices)
    {
        using var g = Graphics.FromImage(dst);
        foreach (int i in indices)
        {
            g.ResetClip();
            g.SetClip(rois[i]);
            g.DrawImageUnscaled(src, 0, 0);
        }
        g.ResetClip();
    }

    private static Bitmap R2GhostOverlayRois(
        Bitmap oldBmp, Bitmap newBmp, Rectangle[] rois, IEnumerable<int> roiIndices,
        double oldWeight, double newWeight)
    {
        int w = newBmp.Width, h = newBmp.Height;
        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(dst)) g.DrawImageUnscaled(newBmp, 0, 0);

        var target = new bool[w * h];
        foreach (int r in roiIndices)
        {
            var rect = Rectangle.Intersect(rois[r], new Rectangle(0, 0, w, h));
            for (int y = rect.Top; y < rect.Bottom; y++)
                for (int x = rect.Left; x < rect.Right; x++)
                    target[y * w + x] = true;
        }

        var full = new Rectangle(0, 0, w, h);
        var dOld = oldBmp.LockBits(full, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var dDst = dst.LockBits(full, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            int len = dOld.Stride * h;
            var bo = new byte[len];
            var bd = new byte[len];
            System.Runtime.InteropServices.Marshal.Copy(dOld.Scan0, bo, 0, len);
            System.Runtime.InteropServices.Marshal.Copy(dDst.Scan0, bd, 0, len);
            int stride = dOld.Stride;
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    if (!target[y * w + x]) continue;
                    int off = row + x * 4;
                    for (int c = 0; c < 3; c++)
                        bd[off + c] = (byte)Math.Clamp(Math.Round(Math.Max(bo[off + c] * oldWeight, bd[off + c] * newWeight)), 0, 255);
                }
            }
            System.Runtime.InteropServices.Marshal.Copy(bd, 0, dDst.Scan0, len);
        }
        finally
        {
            oldBmp.UnlockBits(dOld);
            dst.UnlockBits(dDst);
        }
        return dst;
    }

    private static Bitmap R2MakePanel(
        int width, int height, Rectangle[] rois, int seed, int brightnessPct,
        HashSet<int>? blankRois = null,
        HashSet<int>? decimalRois = null,
        HashSet<int>? percentRois = null)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.FromArgb(20, 20, 24));
        int val = Math.Clamp((int)Math.Round(240.0 * brightnessPct / 100.0), 0, 255);
        using var brush = new SolidBrush(Color.FromArgb(val, val, val));

        for (int r = 0; r < rois.Length; r++)
        {
            if (blankRois is not null && blankRois.Contains(r)) continue;
            var rect = rois[r];
            int phase = seed % 12;
            bool isValue = r == 3 || (r >= 5 && r % 2 == 1);
            if (!isValue)
            {
                for (int x = rect.Left + 8 + phase; x + 5 <= rect.Right - 4; x += 13)
                    g.FillRectangle(brush, x, rect.Top + 4, 5, Math.Max(4, rect.Height - 8));
                continue;
            }

            for (int x = rect.Left + 6 + phase; x + 4 <= rect.Right - 24; x += 11)
                g.FillRectangle(brush, x, rect.Top + 5, 4, Math.Max(4, rect.Height - 11));

            if (decimalRois is not null && decimalRois.Contains(r))
                g.FillRectangle(brush, rect.Right - 12, rect.Bottom - 11, 5, 5);

            if (percentRois is not null && percentRois.Contains(r))
            {
                g.FillRectangle(brush, rect.Right - 16, rect.Top + 7, 4, 4);
                g.FillRectangle(brush, rect.Right - 16, rect.Bottom - 11, 4, 4);
                for (int dy = 0; dy < 18; dy++)
                    g.FillRectangle(brush, rect.Right - 16 + (int)(dy * 0.5), rect.Bottom - 10 - dy, 3, 2);
            }
        }
        return bmp;
    }
}
