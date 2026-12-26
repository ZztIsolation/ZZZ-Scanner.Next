using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Core;
using ZZZScannerNext.Ocr;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

/// <summary>
/// S1.1 offline evaluation comparing P1 (brightness-normalized correlation/residual + contrast/trend)
/// and P2 (stroke contour IoU, fixed plan.md parameters) on the 40-click 1.0.53 development trace,
/// plus discriminative positive/negative anti-cases and strict prefix-independence proofs.
/// Zero future lookahead, zero dependence on final frame or final OCR, zero private disc text in reports.
/// </summary>
internal static partial class S11PanelEval201
{
    // ---- Locked Pre-Run Parameters (NEVER tuned post-hoc) ----
    // P1: Brightness-Normalized Shape Correlation & Residual + Readable Contrast + Brightening Trend
    private const double P1DepartureMaxAllContrast = 40.0;
    private const double P1MinReadableContrast = 90.0;
    private const double P1MinNormCorr = 0.96;
    private const double P1MaxNormResidual = 0.06;
    private const double P1MaxBrighteningDrop = 5.0;
    private const double P1MaxBeforeCorr = 0.80;
    private const int P1MinChangedRoisVsBefore = 2;
    private const double P1MaxWindowMs = 240.0;

    // P2: Stroke Contour (exact plan.md S1.1 fixed parameters: 25 / 140 / 0.92 / 0.70 / 240ms)
    private const double P2DarkTroughMaxContrast = 25.0;
    private const double P2MinReadableContrast = 140.0;
    private const double P2MinConsecutiveIoU = 0.92;
    private const double P2MaxBeforeIoU = 0.70;
    private const int P2MinChangedRoisVsBefore = 2;
    private const double P2MaxWindowMs = 240.0;

    private const int RequiredRoiCount = 12;

    // ---- Manifest DTOs ----
    private sealed class TraceManifest
    {
        public bool Success { get; set; }
        public string Profile { get; set; } = "";
        public string CaptureMode { get; set; } = "";
        public string FrameBackend { get; set; } = "";
        public int ClientWidth { get; set; }
        public int ClientHeight { get; set; }
        public int Dpi { get; set; }
        public int DurationMs { get; set; }
        public TraceRoi[] Rois { get; set; } = [];
        public TraceItem[] Items { get; set; } = [];
    }

    private sealed class TraceRoi
    {
        public string Key { get; set; } = "";
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    private sealed class TraceItem
    {
        public int Index { get; set; }
        public string Directory { get; set; } = "";
        public int LogicalRow { get; set; }
        public int VisualRow { get; set; }
        public int Column { get; set; }
        public string Rarity { get; set; } = "S";
        public bool PostScrollFirstCell { get; set; }
        public double? TChangeMs { get; set; }
        public double? TFullRoiMs { get; set; }
        public double? TTextCoreStableMs { get; set; }
        public TraceFrameMeta[] Frames { get; set; } = [];
    }

    private sealed class TraceFrameMeta
    {
        public int FrameIndex { get; set; }
        public string File { get; set; } = "";
        public double ElapsedMs { get; set; }
        public bool IsNewFrame { get; set; }
        public long FrameSequence { get; set; }
        public int VisibleRois { get; set; }
        public bool ValidBoundary { get; set; }
        public int TextCoreStableFrames { get; set; }
    }

    // ---- Prefix-Only Frame Input & Feature Extraction ----
    private sealed record FrameInput(
        int FrameIndex,
        double ElapsedMs,
        bool IsNewFrame,
        long FrameSequence,
        int CaptureGeneration,
        bool HasFrameGap,
        int VisibleRois,
        bool ValidBoundary,
        RoiFeatures[] Features);

    private sealed record RoiFeatures(
        double P10,
        double P99,
        double Contrast,
        double MeanLuma,
        double[] NormValues,   // [0..1] brightness-normalized for P1 (length = w*h)
        double NormMean,
        double NormStd,
        bool[] StrokeMask,     // bright strokes >= (P99+P10)/2 for P2
        int StrokeCount);

    private sealed record AlgorithmDecision(
        bool Triggered,
        int? SelectedFrameIndex,
        long? SelectedFrameSequence,
        double? SelectedElapsedMs,
        int? VisibleRoisAtSelection,
        string FallbackOrReason,
        bool Deliverable,
        string DeliverableNote,
        double? MinMetricAcrossRois,
        double? MaxResidualAcrossRois,
        int? ChangedRoisVsBefore);

    private sealed record OcrEvalResult(
        bool CleanSucceeded,
        string? CleanErrorType,
        int FastAssistHits,
        int FastAssistTotal,
        int PpOcrRois,
        bool HealthDisabledFallback,
        double FastMatchMs,
        double PpOcrMs,
        double TotalOcrCleanMs,
        DriveDiscExport? CleanedDisc);

    private static RoiFeatures[] ExtractAllRoiFeatures(Bitmap bmp, Rectangle[] rois)
    {
        var result = new RoiFeatures[rois.Length];
        var full = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(full, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var stride = data.Stride;
            var allBytes = new byte[stride * bmp.Height];
            Marshal.Copy(data.Scan0, allBytes, 0, allBytes.Length);

            var hist = new int[256];
            for (int r = 0; r < rois.Length; r++)
            {
                var rect = Rectangle.Intersect(rois[r], full);
                if (rect.Width <= 0 || rect.Height <= 0)
                {
                    result[r] = new RoiFeatures(0, 0, 0, 0, [], 0, 0, [], 0);
                    continue;
                }

                Array.Clear(hist);
                int n = rect.Width * rect.Height;
                var gray = new byte[n];
                long sumLuma = 0;
                int k = 0;
                for (int y = rect.Top; y < rect.Bottom; y++)
                {
                    int rowOff = y * stride;
                    for (int x = rect.Left; x < rect.Right; x++)
                    {
                        int off = rowOff + x * 4;
                        byte b = allBytes[off];
                        byte g = allBytes[off + 1];
                        byte rr = allBytes[off + 2];
                        byte lum = (byte)((rr * 299 + g * 587 + b * 114) / 1000);
                        gray[k++] = lum;
                        hist[lum]++;
                        sumLuma += lum;
                    }
                }

                double p10 = QuantileFromHist(hist, n, 0.10);
                double p99 = QuantileFromHist(hist, n, 0.99);
                double contrast = Math.Max(0.0, p99 - p10);
                double meanLuma = (double)sumLuma / n;

                // Brightness-normalized vector for P1
                var norm = new double[n];
                double normSum = 0.0;
                if (contrast > 1e-6)
                {
                    double inv = 1.0 / contrast;
                    for (int i = 0; i < n; i++)
                    {
                        double v = (gray[i] - p10) * inv;
                        if (v < 0.0) v = 0.0;
                        else if (v > 1.0) v = 1.0;
                        norm[i] = v;
                        normSum += v;
                    }
                }
                double normMean = normSum / n;
                double varSum = 0.0;
                for (int i = 0; i < n; i++)
                {
                    double d = norm[i] - normMean;
                    varSum += d * d;
                }
                double normStd = Math.Sqrt(varSum / n);

                // Bright stroke mask for P2: Y >= (P99 + P10)/2
                var mask = new bool[n];
                int strokeCount = 0;
                if (contrast > 0.0)
                {
                    double thresh = 0.5 * (p99 + p10);
                    for (int i = 0; i < n; i++)
                    {
                        if (gray[i] >= thresh)
                        {
                            mask[i] = true;
                            strokeCount++;
                        }
                    }
                }

                result[r] = new RoiFeatures(p10, p99, contrast, meanLuma, norm, normMean, normStd, mask, strokeCount);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return result;
    }

    private static double QuantileFromHist(int[] hist, int total, double q)
    {
        if (total <= 0) return 0.0;
        int target = (int)Math.Ceiling(q * total);
        if (target < 1) target = 1;
        int acc = 0;
        for (int v = 0; v < 256; v++)
        {
            acc += hist[v];
            if (acc >= target) return v;
        }
        return 255.0;
    }

    private static double ComputePearsonCorr(RoiFeatures a, RoiFeatures b)
    {
        int n = Math.Min(a.NormValues.Length, b.NormValues.Length);
        if (n == 0 || a.NormStd < 1e-6 || b.NormStd < 1e-6) return 0.0;
        double cov = 0.0;
        for (int i = 0; i < n; i++)
            cov += (a.NormValues[i] - a.NormMean) * (b.NormValues[i] - b.NormMean);
        return cov / (n * a.NormStd * b.NormStd);
    }

    private static double ComputeNormMae(RoiFeatures a, RoiFeatures b)
    {
        int n = Math.Min(a.NormValues.Length, b.NormValues.Length);
        if (n == 0) return 1.0;
        double sum = 0.0;
        for (int i = 0; i < n; i++)
            sum += Math.Abs(a.NormValues[i] - b.NormValues[i]);
        return sum / n;
    }

    private static double ComputeStrokeIoU(RoiFeatures a, RoiFeatures b)
    {
        int n = Math.Min(a.StrokeMask.Length, b.StrokeMask.Length);
        if (n == 0 || a.StrokeCount == 0 || b.StrokeCount == 0) return 0.0;
        int inter = 0, uni = 0;
        for (int i = 0; i < n; i++)
        {
            bool sa = a.StrokeMask[i], sb = b.StrokeMask[i];
            if (sa && sb) inter++;
            if (sa || sb) uni++;
        }
        return uni == 0 ? 0.0 : (double)inter / uni;
    }

    // ---- P1: Strictly Prefix-Only Evaluation (Independent from P2, Zero Future) ----
    private static AlgorithmDecision EvaluateP1PrefixOnly(
        RoiFeatures[]? beforeFeatures,
        IReadOnlyList<FrameInput> frames,
        int startGeneration,
        bool hasTargetAndViewportEvidence)
    {
        if (beforeFeatures is null || beforeFeatures.Length != RequiredRoiCount)
            return new(false, null, null, null, null, "missing_before_baseline", false, "no_baseline", null, null, null);

        bool sawDeparture = false;
        long lastFreshSeq = 0;
        FrameInput? prevEligible = null;
        string lastFallback = "not_triggered_within_240ms";

        for (int idx = 0; idx < frames.Count; idx++)
        {
            var f = frames[idx];
            if (f.ElapsedMs > P1MaxWindowMs) break;

            if (f.CaptureGeneration != startGeneration)
            {
                return new(false, null, null, null, null, "session_changed", false, "session_changed", null, null, null);
            }
            if (f.HasFrameGap)
            {
                return new(false, null, null, null, null, "frame_gap_unconfirmed", false, "fallback_to_p0", null, null, null);
            }
            if (!f.IsNewFrame || f.FrameSequence <= 0 || f.FrameSequence <= lastFreshSeq)
            {
                lastFallback = "duplicate_or_non_new_frame";
                continue;
            }
            lastFreshSeq = f.FrameSequence;

            if (f.Features.Length != RequiredRoiCount)
            {
                prevEligible = null;
                lastFallback = "incomplete_roi_features";
                continue;
            }

            // Check departure from old panel (all 12 ROIs dropped below P1DepartureMaxAllContrast)
            bool allDim = true;
            for (int r = 0; r < RequiredRoiCount; r++)
            {
                if (f.Features[r].Contrast >= P1DepartureMaxAllContrast) { allDim = false; break; }
            }
            if (allDim)
            {
                sawDeparture = true;
                prevEligible = null;
                lastFallback = "in_departure_trough";
                continue;
            }

            if (f.VisibleRois != RequiredRoiCount || !f.ValidBoundary)
            {
                prevEligible = null;
                lastFallback = "layout_not_12_roi";
                continue;
            }

            if (!sawDeparture)
            {
                prevEligible = null;
                lastFallback = "no_old_panel_departure";
                continue;
            }

            bool allReadable = true;
            for (int r = 0; r < RequiredRoiCount; r++)
            {
                if (f.Features[r].Contrast < P1MinReadableContrast) { allReadable = false; break; }
            }
            if (!allReadable)
            {
                prevEligible = null;
                lastFallback = "contrast_below_p1_min";
                continue;
            }

            if (prevEligible is null)
            {
                prevEligible = f;
                lastFallback = "waiting_second_fresh_frame";
                continue;
            }

            double minCorr = double.MaxValue;
            double maxRes = 0.0;
            bool trendOk = true;
            int changedVsBefore = 0;
            for (int r = 0; r < RequiredRoiCount; r++)
            {
                var prevR = prevEligible.Features[r];
                var curR = f.Features[r];
                if (curR.Contrast < prevR.Contrast - P1MaxBrighteningDrop) trendOk = false;
                double corr = ComputePearsonCorr(prevR, curR);
                double res = ComputeNormMae(prevR, curR);
                if (corr < minCorr) minCorr = corr;
                if (res > maxRes) maxRes = res;
                double corrBefore = ComputePearsonCorr(beforeFeatures[r], curR);
                if (corrBefore < P1MaxBeforeCorr) changedVsBefore++;
            }

            if (trendOk && minCorr >= P1MinNormCorr && maxRes <= P1MaxNormResidual && changedVsBefore >= P1MinChangedRoisVsBefore)
            {
                return new(
                    Triggered: true,
                    SelectedFrameIndex: f.FrameIndex,
                    SelectedFrameSequence: f.FrameSequence,
                    SelectedElapsedMs: Math.Round(f.ElapsedMs, 2),
                    VisibleRoisAtSelection: f.VisibleRois,
                    FallbackOrReason: "accepted_p1_norm_corr_res",
                    Deliverable: hasTargetAndViewportEvidence,
                    DeliverableNote: hasTargetAndViewportEvidence ? "deliverable_with_target_and_viewport" : "readability_candidate_only_missing_target_and_viewport",
                    MinMetricAcrossRois: Math.Round(minCorr, 4),
                    MaxResidualAcrossRois: Math.Round(maxRes, 4),
                    ChangedRoisVsBefore: changedVsBefore);
            }

            lastFallback = !trendOk ? "dimming_trend_rejected"
                : changedVsBefore < P1MinChangedRoisVsBefore ? "insufficient_diff_vs_before"
                : minCorr < P1MinNormCorr ? "corr_below_threshold"
                : "residual_above_threshold";
            prevEligible = f;
        }

        return new(false, null, null, null, null, lastFallback, false, "fallback_to_p0", null, null, null);
    }

    // ---- P2: Strictly Prefix-Only Evaluation (Exact plan.md 25/140/0.92/0.70/240ms) ----
    private static AlgorithmDecision EvaluateP2PrefixOnly(
        RoiFeatures[]? beforeFeatures,
        IReadOnlyList<FrameInput> frames,
        int startGeneration,
        bool hasTargetAndViewportEvidence)
    {
        if (beforeFeatures is null || beforeFeatures.Length != RequiredRoiCount)
            return new(false, null, null, null, null, "missing_before_baseline", false, "no_baseline", null, null, null);

        bool sawDarkTrough = false;
        long lastFreshSeq = 0;
        FrameInput? prevReadable = null;
        string lastFallback = "not_triggered_within_240ms";

        for (int idx = 0; idx < frames.Count; idx++)
        {
            var f = frames[idx];
            if (f.ElapsedMs > P2MaxWindowMs) break;

            if (f.CaptureGeneration != startGeneration)
            {
                return new(false, null, null, null, null, "session_changed", false, "session_changed", null, null, null);
            }
            if (f.HasFrameGap)
            {
                return new(false, null, null, null, null, "frame_gap_unconfirmed", false, "fallback_to_p0", null, null, null);
            }
            if (!f.IsNewFrame || f.FrameSequence <= 0 || f.FrameSequence <= lastFreshSeq)
            {
                lastFallback = "duplicate_or_non_new_frame";
                continue;
            }
            lastFreshSeq = f.FrameSequence;

            if (f.Features.Length != RequiredRoiCount)
            {
                prevReadable = null;
                lastFallback = "incomplete_roi_features";
                continue;
            }

            bool allBelow25 = true;
            for (int r = 0; r < RequiredRoiCount; r++)
            {
                if (f.Features[r].Contrast >= P2DarkTroughMaxContrast) { allBelow25 = false; break; }
            }
            if (allBelow25)
            {
                sawDarkTrough = true;
                prevReadable = null;
                lastFallback = "in_dark_trough";
                continue;
            }

            if (f.VisibleRois != RequiredRoiCount || !f.ValidBoundary)
            {
                prevReadable = null;
                lastFallback = "layout_not_12_roi";
                continue;
            }

            if (!sawDarkTrough)
            {
                prevReadable = null;
                lastFallback = "no_dark_trough_observed";
                continue;
            }

            bool allReadable140 = true;
            for (int r = 0; r < RequiredRoiCount; r++)
            {
                if (f.Features[r].Contrast < P2MinReadableContrast) { allReadable140 = false; break; }
            }
            if (!allReadable140)
            {
                prevReadable = null;
                lastFallback = "contrast_below_140";
                continue;
            }

            if (prevReadable is null)
            {
                prevReadable = f;
                lastFallback = "waiting_second_fresh_frame";
                continue;
            }

            double minIoU = double.MaxValue;
            int changedVsBefore = 0;
            for (int r = 0; r < RequiredRoiCount; r++)
            {
                double iou = ComputeStrokeIoU(prevReadable.Features[r], f.Features[r]);
                if (iou < minIoU) minIoU = iou;
                double iouBefore = ComputeStrokeIoU(beforeFeatures[r], f.Features[r]);
                if (iouBefore < P2MaxBeforeIoU) changedVsBefore++;
            }

            if (minIoU >= P2MinConsecutiveIoU && changedVsBefore >= P2MinChangedRoisVsBefore)
            {
                return new(
                    Triggered: true,
                    SelectedFrameIndex: f.FrameIndex,
                    SelectedFrameSequence: f.FrameSequence,
                    SelectedElapsedMs: Math.Round(f.ElapsedMs, 2),
                    VisibleRoisAtSelection: f.VisibleRois,
                    FallbackOrReason: "accepted_p2_stroke_iou",
                    Deliverable: hasTargetAndViewportEvidence,
                    DeliverableNote: hasTargetAndViewportEvidence ? "deliverable_with_target_and_viewport" : "readability_candidate_only_missing_target_and_viewport",
                    MinMetricAcrossRois: Math.Round(minIoU, 4),
                    MaxResidualAcrossRois: null,
                    ChangedRoisVsBefore: changedVsBefore);
            }

            lastFallback = changedVsBefore < P2MinChangedRoisVsBefore ? "insufficient_diff_vs_before" : "iou_below_092";
            prevReadable = f;
        }

        return new(false, null, null, null, null, lastFallback, false, "fallback_to_p0", null, null, null);
    }

    // ---- Real .54 OCR + FastOcrAssist + DriveDiscCleaner Evaluation ----
    private static OcrEvalResult RunReal54Ocr(
        Bitmap image,
        Rectangle[] rois,
        int itemIndex,
        string rarity,
        PaddleOcrRecognizer recognizer,
        FastOcrAssistEngine? fastAssist,
        DriveDiscCleaner cleaner)
    {
        var totalSw = Stopwatch.StartNew();
        int hits = 0, fastTotal = 0, ppRois = rois.Length;
        bool healthDisabled = false;
        double fastMs = 0.0, ppMs = 0.0;
        IReadOnlyList<OcrResult> merged;

        if (fastAssist is not null)
        {
            var plan = fastAssist.Plan(itemIndex, rarity, image, rois);
            hits = plan.FastAcceptedCount;
            fastTotal = plan.Decisions.Count;
            ppRois = plan.PpOcrRois.Length;
            fastMs = plan.FastMatchMs;
            healthDisabled = plan.Decisions.Any(d => d.Reason == "health_disabled_low_accept_rate");
            var ppSw = Stopwatch.StartNew();
            var ppRes = plan.PpOcrRois.Length > 0
                ? recognizer.Recognize(image, plan.PpOcrRois)
                : Array.Empty<OcrResult>();
            ppSw.Stop();
            ppMs = ppSw.Elapsed.TotalMilliseconds;
            merged = plan.Merge(ppRes);
        }
        else
        {
            var ppSw = Stopwatch.StartNew();
            merged = recognizer.Recognize(image, rois);
            ppSw.Stop();
            ppMs = ppSw.Elapsed.TotalMilliseconds;
        }

        try
        {
            var disc = cleaner.Clean(itemIndex, rarity, merged);
            totalSw.Stop();
            return new(true, null, hits, fastTotal, ppRois, healthDisabled, Math.Round(fastMs, 2), Math.Round(ppMs, 2), Math.Round(totalSw.Elapsed.TotalMilliseconds, 2), disc);
        }
        catch (Exception ex)
        {
            totalSw.Stop();
            return new(false, ex.GetType().Name, hits, fastTotal, ppRois, healthDisabled, Math.Round(fastMs, 2), Math.Round(ppMs, 2), Math.Round(totalSw.Elapsed.TotalMilliseconds, 2), null);
        }
    }

    // Privacy-safe field-by-field comparison (returns mismatched field names only, NEVER disc values)
    private static string[] CompareDiscFieldsPrivacySafe(DriveDiscExport? cand, DriveDiscExport? finalRef)
    {
        if (finalRef is null) return ["final_ref_clean_failed"];
        if (cand is null) return ["candidate_clean_failed"];
        var diffs = new List<string>();
        if (!string.Equals(cand.Name, finalRef.Name, StringComparison.Ordinal)) diffs.Add("name");
        if (cand.Slot != finalRef.Slot) diffs.Add("slot");
        if (!string.Equals(cand.Rarity, finalRef.Rarity, StringComparison.Ordinal)) diffs.Add("rarity");
        if (cand.Level != finalRef.Level) diffs.Add("level");
        if (cand.MaxLevel != finalRef.MaxLevel) diffs.Add("maxLevel");

        static string NormDict(Dictionary<string, object> d) =>
            string.Join(",", d.OrderBy(k => k.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));

        if (!string.Equals(NormDict(cand.MainStat), NormDict(finalRef.MainStat), StringComparison.Ordinal))
            diffs.Add("mainStat");

        if (cand.SubStats.Count != finalRef.SubStats.Count)
        {
            diffs.Add($"subStatCount({cand.SubStats.Count}vs{finalRef.SubStats.Count})");
        }
        else
        {
            for (int i = 0; i < cand.SubStats.Count; i++)
            {
                if (!string.Equals(NormDict(cand.SubStats[i]), NormDict(finalRef.SubStats[i]), StringComparison.Ordinal))
                    diffs.Add($"subStat{i + 1}");
            }
        }
        return diffs.ToArray();
    }

    private static object SummarizeMs(List<double> values)
    {
        if (values.Count == 0) return new { count = 0 };
        var sorted = values.OrderBy(v => v).ToArray();
        double Pct(double p)
        {
            int idx = Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1);
            return Math.Round(sorted[idx], 2);
        }
        return new
        {
            count = sorted.Length,
            minMs = Math.Round(sorted[0], 2),
            p50Ms = Pct(0.50),
            p90Ms = Pct(0.90),
            p95Ms = Pct(0.95),
            maxMs = Math.Round(sorted[^1], 2),
            meanMs = Math.Round(sorted.Average(), 2)
        };
    }

    // ---- Synthetic Helpers for Discriminative Anti-Cases ----
    private static Bitmap MakePanelBitmap(int width, int height, Rectangle[] rois, int patternSeed, int brightnessPct, int blankRoiIndex = -1, int altPatternRoiIndex = -1)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.FromArgb(20, 20, 24));
        int val = Math.Clamp((int)Math.Round(240.0 * brightnessPct / 100.0), 0, 255);
        using var brush = new SolidBrush(Color.FromArgb(val, val, val));
        for (int r = 0; r < rois.Length; r++)
        {
            if (r == blankRoiIndex) continue;
            var rect = rois[r];
            int phase = (r == altPatternRoiIndex ? (patternSeed + 6) : patternSeed) % 12;
            for (int x = rect.Left + 8 + phase; x + 5 <= rect.Right - 4; x += 13)
                g.FillRectangle(brush, x, rect.Top + 4, 5, Math.Max(4, rect.Height - 8));
        }
        return bmp;
    }

    private static Bitmap BlendBitmaps(Bitmap a, Bitmap b, double alphaB)
    {
        int w = a.Width, h = a.Height;
        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, w, h);
        var da = a.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var db = b.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var dd = dst.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int len = da.Stride * h;
            var ba = new byte[len]; var bb = new byte[len]; var bd = new byte[len];
            Marshal.Copy(da.Scan0, ba, 0, len);
            Marshal.Copy(db.Scan0, bb, 0, len);
            double alphaA = 1.0 - alphaB;
            for (int i = 0; i < len; i += 4)
            {
                bd[i] = (byte)Math.Clamp(Math.Round(ba[i] * alphaA + bb[i] * alphaB), 0, 255);
                bd[i + 1] = (byte)Math.Clamp(Math.Round(ba[i + 1] * alphaA + bb[i + 1] * alphaB), 0, 255);
                bd[i + 2] = (byte)Math.Clamp(Math.Round(ba[i + 2] * alphaA + bb[i + 2] * alphaB), 0, 255);
                bd[i + 3] = 255;
            }
            Marshal.Copy(bd, 0, dd.Scan0, len);
        }
        finally
        {
            a.UnlockBits(da); b.UnlockBits(db); dst.UnlockBits(dd);
        }
        return dst;
    }

    private static Bitmap MaxGhostOverlay(Bitmap oldBmp, Bitmap newBmp, double oldWeight, double newWeight)
    {
        int w = oldBmp.Width, h = oldBmp.Height;
        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, w, h);
        var da = oldBmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var db = newBmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var dd = dst.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int len = da.Stride * h;
            var ba = new byte[len]; var bb = new byte[len]; var bd = new byte[len];
            Marshal.Copy(da.Scan0, ba, 0, len);
            Marshal.Copy(db.Scan0, bb, 0, len);
            for (int i = 0; i < len; i += 4)
            {
                bd[i] = (byte)Math.Clamp(Math.Round(Math.Max(ba[i] * oldWeight, bb[i] * newWeight)), 0, 255);
                bd[i + 1] = (byte)Math.Clamp(Math.Round(Math.Max(ba[i + 1] * oldWeight, bb[i + 1] * newWeight)), 0, 255);
                bd[i + 2] = (byte)Math.Clamp(Math.Round(Math.Max(ba[i + 2] * oldWeight, bb[i + 2] * newWeight)), 0, 255);
                bd[i + 3] = 255;
            }
            Marshal.Copy(bd, 0, dd.Scan0, len);
        }
        finally
        {
            oldBmp.UnlockBits(da); newBmp.UnlockBits(db); dst.UnlockBits(dd);
        }
        return dst;
    }

    public static int Run(string manifestPath, string outputDir)
    {
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException("Trace manifest not found.", manifestPath);
        if (!Directory.Exists(outputDir))
            throw new DirectoryNotFoundException("Output directory must be created by caller.");

        var reportPath = Path.Combine(outputDir, "s11-panel-eval-report.json");
        if (File.Exists(reportPath)) throw new IOException("Report already exists.");
        var rootDir = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var manifest = JsonSerializer.Deserialize<TraceManifest>(File.ReadAllText(manifestPath), JsonDefaults.Read)
            ?? throw new InvalidDataException("Invalid trace-manifest.json.");

        VerifyTrace(manifest, rootDir);
        var runs = ReadReference(outputDir, manifest);
        var conditionalReplay = new List<object>();
        var rois = manifest.Rois.Select(r => new Rectangle(r.X, r.Y, r.Width, r.Height)).ToArray();
        var roiKeys = manifest.Rois.Select(r => r.Key).ToArray();
        if (rois.Length != RequiredRoiCount)
            throw new InvalidDataException($"Expected 12 ROIs in trace manifest, got {rois.Length}.");

        var wiki = WikiData.Load();
        var cleaner = new DriveDiscCleaner(wiki);
        using var recognizer = new PaddleOcrRecognizer(AppPaths.ModelFile, AppPaths.CharacterDictFile, 3);

        // Configure INDEPENDENT real .54 FastOcrAssistEngine instances per candidate (prevents cross-candidate health state contamination!)
        var requiredFastOcrLabels = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["mainStat"] = wiki.StatRules.SlotMainStats.Values
                .SelectMany(s => s)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToArray()
        };
        FastOcrTemplateIndex.TryValidateFastModeIndex("", out var indexFile, out var indexMsg);
        FastOcrAssistEngine? CreateAssist() => FastOcrAssistEngine.TryCreate(
            indexFile, roiKeys, "local-1920x1080-current", ProfileRoutingMode.Strict, requiredFastOcrLabels, _ => { });
        var fastAssistFinal = CreateAssist();
        var fastAssistP1 = CreateAssist();
        var fastAssistP2 = CreateAssist();
        var fastAssistP0 = CreateAssist();
        if (fastAssistP0 is null || fastAssistP1 is null || fastAssistP2 is null || fastAssistFinal is null)
            throw new InvalidDataException("Strict template routing unavailable.");

        // Warmup OCR once using a separate throwaway assist instance
        {
            var firstFinalPath = Path.Combine(rootDir, manifest.Items[0].Directory, manifest.Items[0].Frames[^1].File);
            using var warmBmp = new Bitmap(firstFinalPath);
            _ = RunReal54Ocr(warmBmp, rois, 0, "S", recognizer, CreateAssist(), cleaner);
        }

        var perItemRows = new List<object>(manifest.Items.Length);
        var p1Times = new List<double>();
        var p2Times = new List<double>();
        var finalTimes = new List<double>();
        var p1FastHits = 0; var p1FastTotal = 0; var p1PpRois = 0; double p1OcrMsSum = 0; int p1HealthDisabledItems = 0;
        var p2FastHits = 0; var p2FastTotal = 0; var p2PpRois = 0; double p2OcrMsSum = 0; int p2HealthDisabledItems = 0;
        var finFastHits = 0; var finFastTotal = 0; var finPpRois = 0; double finOcrMsSum = 0; int finHealthDisabledItems = 0;
        int p1Match = 0, p1Mismatch = 0, p1Untriggered = 0, p1CleanFail = 0;
        int p2Match = 0, p2Mismatch = 0, p2Untriggered = 0, p2CleanFail = 0;
        int finalCleanFail = 0;
        int prefixProofCheckedP1 = 0, prefixProofPassedP1 = 0;
        int prefixProofCheckedP2 = 0, prefixProofPassedP2 = 0;

        int panelW = 450, panelH = 517;

        foreach (var item in manifest.Items)
        {
            var itemDir = Path.Combine(rootDir, item.Directory);
            var beforePath = Path.Combine(itemDir, "before.png");
            using var bBmp = new Bitmap(beforePath);
            if (bBmp.Width != panelW || bBmp.Height != panelH) throw new InvalidDataException("Unexpected baseline dimensions.");
            var beforeFeats = ExtractAllRoiFeatures(bBmp, rois);

            var frameInputs = new List<FrameInput>(item.Frames.Length);
            var frameBitmaps = new Dictionary<int, string>(item.Frames.Length);
            foreach (var fm in item.Frames)
            {
                var fp = Path.Combine(itemDir, fm.File);
                frameBitmaps[fm.FrameIndex] = fp;
                using var fBmp = new Bitmap(fp);
                if (fBmp.Size != bBmp.Size) throw new InvalidDataException("Unexpected frame dimensions.");
                var feats = ExtractAllRoiFeatures(fBmp, rois);
                frameInputs.Add(new FrameInput(
                    fm.FrameIndex, fm.ElapsedMs, fm.IsNewFrame, fm.FrameSequence,
                    CaptureGeneration: 1, HasFrameGap: false, fm.VisibleRois, fm.ValidBoundary, feats));
            }

            var finalFrame = item.Frames[^1];
            finalTimes.Add(finalFrame.ElapsedMs);
            var finalPath = Path.Combine(itemDir, finalFrame.File);
            OcrEvalResult finalOcr;
            using (var finBmp = new Bitmap(finalPath))
            {
                finalOcr = RunReal54Ocr(finBmp, rois, item.Index, item.Rarity, recognizer, fastAssistFinal, cleaner);
            }
            if (!finalOcr.CleanSucceeded) finalCleanFail++;
            if (finalOcr.HealthDisabledFallback) finHealthDisabledItems++;
            finFastHits += finalOcr.FastAssistHits;
            finFastTotal += finalOcr.FastAssistTotal;
            finPpRois += finalOcr.PpOcrRois;
            finOcrMsSum += finalOcr.TotalOcrCleanMs;

            // Evaluate P1 & P2 independently (strictly prefix-only, hasTargetAndViewportEvidence=false on historical crops)
            var d1 = EvaluateP1PrefixOnly(beforeFeats, frameInputs, startGeneration: 1, hasTargetAndViewportEvidence: false);
            var d2 = EvaluateP2PrefixOnly(beforeFeats, frameInputs, startGeneration: 1, hasTargetAndViewportEvidence: false);

            // Strict prefix-independence proof on every triggered click (truncate at K + poison K+1..end)
            if (d1.Triggered && d1.SelectedFrameIndex.HasValue)
            {
                prefixProofCheckedP1++;
                int posK = frameInputs.FindIndex(x => x.FrameIndex == d1.SelectedFrameIndex.Value);
                var truncated = frameInputs.Take(posK + 1).ToList();
                var d1Trunc = EvaluateP1PrefixOnly(beforeFeats, truncated, 1, false);
                var poisoned = truncated.Concat(frameInputs.Skip(posK + 1).Select(x => x with { Features = beforeFeats! })).ToList();
                var d1Poison = EvaluateP1PrefixOnly(beforeFeats, poisoned, 1, false);
                if (d1Trunc == d1 && d1Poison == d1) prefixProofPassedP1++;
                else throw new InvalidOperationException($"P1 prefix-independence violated on item #{item.Index}!");
            }
            if (d2.Triggered && d2.SelectedFrameIndex.HasValue)
            {
                prefixProofCheckedP2++;
                int posK = frameInputs.FindIndex(x => x.FrameIndex == d2.SelectedFrameIndex.Value);
                var truncated = frameInputs.Take(posK + 1).ToList();
                var d2Trunc = EvaluateP2PrefixOnly(beforeFeats, truncated, 1, false);
                var poisoned = truncated.Concat(frameInputs.Skip(posK + 1).Select(x => x with { Features = beforeFeats! })).ToList();
                var d2Poison = EvaluateP2PrefixOnly(beforeFeats, poisoned, 1, false);
                if (d2Trunc == d2 && d2Poison == d2) prefixProofPassedP2++;
                else throw new InvalidOperationException($"P2 prefix-independence violated on item #{item.Index}!");
            }

            // Run real .54 OCR on P1 & P2 candidate frames and compare field-by-field vs own final frame
            OcrEvalResult? p1Ocr = null;
            string[]? p1Diffs = null;
            if (d1.Triggered && d1.SelectedFrameIndex.HasValue)
            {
                p1Times.Add(d1.SelectedElapsedMs!.Value);
                using var bmp1 = new Bitmap(frameBitmaps[d1.SelectedFrameIndex.Value]);
                p1Ocr = RunReal54Ocr(bmp1, rois, item.Index, item.Rarity, recognizer, fastAssistP1, cleaner);
                p1FastHits += p1Ocr.FastAssistHits; p1FastTotal += p1Ocr.FastAssistTotal;
                p1PpRois += p1Ocr.PpOcrRois; p1OcrMsSum += p1Ocr.TotalOcrCleanMs;
                if (p1Ocr.HealthDisabledFallback) p1HealthDisabledItems++;
                if (!p1Ocr.CleanSucceeded) p1CleanFail++;
                p1Diffs = CompareDiscFieldsPrivacySafe(p1Ocr.CleanedDisc, finalOcr.CleanedDisc);
                if (p1Diffs.Length == 0) p1Match++; else p1Mismatch++;
            }
            else p1Untriggered++;

            OcrEvalResult? p2Ocr = null;
            string[]? p2Diffs = null;
            if (d2.Triggered && d2.SelectedFrameIndex.HasValue)
            {
                p2Times.Add(d2.SelectedElapsedMs!.Value);
                using var bmp2 = new Bitmap(frameBitmaps[d2.SelectedFrameIndex.Value]);
                p2Ocr = RunReal54Ocr(bmp2, rois, item.Index, item.Rarity, recognizer, fastAssistP2, cleaner);
                p2FastHits += p2Ocr.FastAssistHits; p2FastTotal += p2Ocr.FastAssistTotal;
                p2PpRois += p2Ocr.PpOcrRois; p2OcrMsSum += p2Ocr.TotalOcrCleanMs;
                if (p2Ocr.HealthDisabledFallback) p2HealthDisabledItems++;
                if (!p2Ocr.CleanSucceeded) p2CleanFail++;
                p2Diffs = CompareDiscFieldsPrivacySafe(p2Ocr.CleanedDisc, finalOcr.CleanedDisc);
                if (p2Diffs.Length == 0) p2Match++; else p2Mismatch++;
            }
            else p2Untriggered++;

            foreach (var run in runs.Where(x => x.Index == item.Index))
            {
                var samples = run.Sampled.Select(k => frameInputs[k - 1]).ToArray();
                var p1 = EvaluateP1PrefixOnly(beforeFeats, samples, 1, false);
                var p2 = EvaluateP2PrefixOnly(beforeFeats, samples, 1, false);
                // The 38 ms condition is the primary comparison. All other starts
                // test whether the dark interval is still observable.
                object? p0Ocr = null;
                if (run.Start == 38)
                {
                    using var bitmap = new Bitmap(frameBitmaps[run.Accepted!.Value]);
                    var ocr = RunReal54Ocr(bitmap, rois, item.Index, item.Rarity, recognizer, fastAssistP0, cleaner);
                    p0Ocr = new {
                        match = CompareDiscFieldsPrivacySafe(ocr.CleanedDisc, finalOcr.CleanedDisc).Length == 0,
                        ocr.FastAssistHits, ocr.PpOcrRois, ocr.TotalOcrCleanMs
                    };
                }
                conditionalReplay.Add(new {
                    item.Index, run.Start, first = samples[0].ElapsedMs, p0 = run.At, p0Ocr,
                    p1 = ConditionalPick(p1, d1, run, p1Diffs),
                    p2 = ConditionalPick(p2, d2, run, p2Diffs)
                });
            }

            perItemRows.Add(new
            {
                index = item.Index,
                logicalRow = item.LogicalRow,
                column = item.Column,
                postScrollFirstCell = item.PostScrollFirstCell,
                manifestRawTimestamps = new { tChangeMs = item.TChangeMs, tFullRoiMs = item.TFullRoiMs, tTextCoreStableMs = item.TTextCoreStableMs },
                p0Status = "unreconstructable_missing_selection_and_viewport_evidence",
                finalRef = new
                {
                    frameIndex = finalFrame.FrameIndex,
                    frameSequence = finalFrame.FrameSequence,
                    elapsedMs = finalFrame.ElapsedMs,
                    visibleRois = finalFrame.VisibleRois,
                    cleanSucceeded = finalOcr.CleanSucceeded,
                    fastHits = finalOcr.FastAssistHits,
                    ppOcrRois = finalOcr.PpOcrRois,
                    ocrMs = finalOcr.TotalOcrCleanMs
                },
                p1 = new
                {
                    triggered = d1.Triggered,
                    frameIndex = d1.SelectedFrameIndex,
                    frameSequence = d1.SelectedFrameSequence,
                    elapsedMs = d1.SelectedElapsedMs,
                    visibleRois = d1.VisibleRoisAtSelection,
                    reason = d1.FallbackOrReason,
                    deliverable = d1.Deliverable,
                    minCorr = d1.MinMetricAcrossRois,
                    maxResidual = d1.MaxResidualAcrossRois,
                    changedRoisVsBefore = d1.ChangedRoisVsBefore,
                    ocrMatchFinal = p1Diffs is not null && p1Diffs.Length == 0,
                    mismatchFields = p1Diffs ?? [],
                    cleanSucceeded = p1Ocr?.CleanSucceeded,
                    fastHits = p1Ocr?.FastAssistHits,
                    ppOcrRois = p1Ocr?.PpOcrRois,
                    ocrMs = p1Ocr?.TotalOcrCleanMs
                },
                p2 = new
                {
                    triggered = d2.Triggered,
                    frameIndex = d2.SelectedFrameIndex,
                    frameSequence = d2.SelectedFrameSequence,
                    elapsedMs = d2.SelectedElapsedMs,
                    visibleRois = d2.VisibleRoisAtSelection,
                    reason = d2.FallbackOrReason,
                    deliverable = d2.Deliverable,
                    minIoU = d2.MinMetricAcrossRois,
                    changedRoisVsBefore = d2.ChangedRoisVsBefore,
                    ocrMatchFinal = p2Diffs is not null && p2Diffs.Length == 0,
                    mismatchFields = p2Diffs ?? [],
                    cleanSucceeded = p2Ocr?.CleanSucceeded,
                    fastHits = p2Ocr?.FastAssistHits,
                    ppOcrRois = p2Ocr?.PpOcrRois,
                    ocrMs = p2Ocr?.TotalOcrCleanMs
                }
            });
        }

        // Synthetic controls are separate from OCR of the historical panels.
        var antiCases = new List<object>();
        using (var oldBmp = MakePanelBitmap(panelW, panelH, rois, patternSeed: 0, brightnessPct: 100))
        using (var darkBmp = MakePanelBitmap(panelW, panelH, rois, patternSeed: 6, brightnessPct: 5))
        using (var midBmp = MakePanelBitmap(panelW, panelH, rois, patternSeed: 6, brightnessPct: 55))
        using (var fullNewBmp = MakePanelBitmap(panelW, panelH, rois, patternSeed: 6, brightnessPct: 100))
        using (var partialDelayBmp = MakePanelBitmap(panelW, panelH, rois, patternSeed: 6, brightnessPct: 100, blankRoiIndex: 5))
        using (var partialOldDigitBmp = MakePanelBitmap(panelW, panelH, rois, patternSeed: 6, brightnessPct: 100, altPatternRoiIndex: 5))
        using (var threeSubstatBmp = MakePanelBitmap(panelW, panelH, rois, patternSeed: 6, brightnessPct: 100, blankRoiIndex: 11))
        using (var ghostBlendBmp = BlendBitmaps(oldBmp, fullNewBmp, alphaB: 0.50))
        using (var highContrastGhostBmp = MaxGhostOverlay(oldBmp, fullNewBmp, oldWeight: 0.78, newWeight: 0.95))
        {
            var fOld = ExtractAllRoiFeatures(oldBmp, rois);
            var fDark = ExtractAllRoiFeatures(darkBmp, rois);
            var fMid = ExtractAllRoiFeatures(midBmp, rois);
            var fNew = ExtractAllRoiFeatures(fullNewBmp, rois);
            var fPartBlank = ExtractAllRoiFeatures(partialDelayBmp, rois);
            var fPartOldDigit = ExtractAllRoiFeatures(partialOldDigitBmp, rois);
            var fThree = ExtractAllRoiFeatures(threeSubstatBmp, rois);
            var fGhost = ExtractAllRoiFeatures(ghostBlendBmp, rois);
            var fHighGhost = ExtractAllRoiFeatures(highContrastGhostBmp, rois);

            void RecordAnti(string id, string expected, AlgorithmDecision a1, AlgorithmDecision a2, bool p1Ok, bool p2Ok, string note = "")
            {
                string p1Status = p1Ok ? "PASS" : "OBSERVED_WEAKNESS";
                string p2Status = p2Ok ? "PASS" : "OBSERVED_WEAKNESS";
                antiCases.Add(new
                {
                    id,
                    expected,
                    p1 = new { status = p1Status, triggered = a1.Triggered, frame = a1.SelectedFrameIndex, elapsedMs = a1.SelectedElapsedMs, reason = a1.FallbackOrReason, minCorr = a1.MinMetricAcrossRois, maxRes = a1.MaxResidualAcrossRois },
                    p2 = new { status = p2Status, triggered = a2.Triggered, frame = a2.SelectedFrameIndex, elapsedMs = a2.SelectedElapsedMs, reason = a2.FallbackOrReason, minIoU = a2.MinMetricAcrossRois },
                    note
                });
                Console.WriteLine($"[ANTI] {id,-36} | P1={p1Status}({a1.FallbackOrReason},f={a1.SelectedFrameIndex}) | P2={p2Status}({a2.FallbackOrReason},f={a2.SelectedFrameIndex})");
            }

            // AC1: Duplicate / non-new frame repetition (must NOT accept on repeated FrameSequence or IsNewFrame=false)
            {
                var seq = new List<FrameInput>
                {
                    new(1, 20, true, 10, 1, false, 12, true, fOld),
                    new(2, 50, true, 11, 1, false, 12, true, fDark),
                    new(3, 90, true, 12, 1, false, 12, true, fNew),
                    new(4, 105, false, 12, 1, false, 12, true, fNew), // cached IsNewFrame=false
                    new(5, 120, true, 12, 1, false, 12, true, fNew),  // repeated FrameSequence=12
                };
                var a1 = EvaluateP1PrefixOnly(fOld, seq, 1, true);
                var a2 = EvaluateP2PrefixOnly(fOld, seq, 1, true);
                RecordAnti("AC1_duplicate_or_non_new_frame", "Both reject (only 1 distinct readable frame)", a1, a2, !a1.Triggered, !a2.Triggered);
            }

            // AC2: Stable old panel (no departure / frozen on before, even with seq++ and 12 ROIs)
            {
                var seq = new List<FrameInput>
                {
                    new(1, 20, true, 10, 1, false, 12, true, fOld),
                    new(2, 50, true, 11, 1, false, 12, true, fOld),
                    new(3, 90, true, 12, 1, false, 12, true, fOld),
                    new(4, 120, true, 13, 1, false, 12, true, fOld),
                };
                var a1 = EvaluateP1PrefixOnly(fOld, seq, 1, true);
                var a2 = EvaluateP2PrefixOnly(fOld, seq, 1, true);
                RecordAnti("AC2_stable_old_panel_no_change", "Both reject frozen old panel", a1, a2, !a1.Triggered, !a2.Triggered);
            }

            // AC3: Missing field / 3-substat (10 ROIs or 1 ROI blank even if VisibleRois claims 12)
            {
                var seq10 = new List<FrameInput>
                {
                    new(1, 50, true, 11, 1, false, 10, true, fDark),
                    new(2, 90, true, 12, 1, false, 10, true, fThree),
                    new(3, 110, true, 13, 1, false, 10, true, fThree),
                };
                var a1a = EvaluateP1PrefixOnly(fOld, seq10, 1, true);
                var a2a = EvaluateP2PrefixOnly(fOld, seq10, 1, true);
                RecordAnti("AC3a_three_substat_10roi_rejected", "Both reject 10-ROI layout in 4-substat gate", a1a, a2a, !a1a.Triggered, !a2a.Triggered);

                var seqLied12 = new List<FrameInput>
                {
                    new(1, 50, true, 11, 1, false, 12, true, fDark),
                    new(2, 90, true, 12, 1, false, 12, true, fPartBlank), // ROI #5 blank even though VisibleRois=12!
                    new(3, 110, true, 13, 1, false, 12, true, fPartBlank),
                };
                var a1b = EvaluateP1PrefixOnly(fOld, seqLied12, 1, true);
                var a2b = EvaluateP2PrefixOnly(fOld, seqLied12, 1, true);
                RecordAnti("AC3b_blank_roi_despite_visible12", "Both reject when 1 ROI is blank even if VisibleRois=12", a1b, a2b, !a1b.Triggered, !a2b.Triggered);
            }

            // AC4: Session change & frame gap
            {
                var seqSess = new List<FrameInput>
                {
                    new(1, 50, true, 11, 1, false, 12, true, fDark),
                    new(2, 90, true, 12, 1, false, 12, true, fNew),
                    new(3, 110, true, 13, 2, false, 12, true, fNew), // generation changed 1->2
                };
                var a1s = EvaluateP1PrefixOnly(fOld, seqSess, 1, true);
                var a2s = EvaluateP2PrefixOnly(fOld, seqSess, 1, true);
                RecordAnti("AC4a_session_generation_changed", "Both reject on capture generation change", a1s, a2s, !a1s.Triggered, !a2s.Triggered);

                var seqGap = new List<FrameInput>
                {
                    new(1, 50, true, 11, 1, false, 12, true, fDark),
                    new(2, 90, true, 12, 1, false, 12, true, fNew),
                    new(3, 110, true, 13, 1, true, 12, true, fNew), // HasFrameGap=true
                };
                var a1g = EvaluateP1PrefixOnly(fOld, seqGap, 1, true);
                var a2g = EvaluateP2PrefixOnly(fOld, seqGap, 1, true);
                RecordAnti("AC4b_frame_gap_unconfirmed", "Both reject accepting on gapped/unconfirmed frame", a1g, a2g, !a1g.Triggered, !a2g.Triggered);
            }

            // AC5: Partial numeric delay (11 ROIs ready at f=2..3, ROI #5 blank at f=2..3, changes at f=4, stabilizes at f=5)
            {
                var seqDelay = new List<FrameInput>
                {
                    new(1, 50, true, 11, 1, false, 12, true, fDark),
                    new(2, 85, true, 12, 1, false, 12, true, fPartBlank),
                    new(3, 100, true, 13, 1, false, 12, true, fPartBlank),
                    new(4, 115, true, 14, 1, false, 12, true, fPartOldDigit), // ROI #5 intermediate digit
                    new(5, 130, true, 15, 1, false, 12, true, fNew),          // ROI #5 changes to final
                    new(6, 145, true, 16, 1, false, 12, true, fNew),          // ROI #5 stable at f=6
                };
                var a1 = EvaluateP1PrefixOnly(fOld, seqDelay, 1, true);
                var a2 = EvaluateP2PrefixOnly(fOld, seqDelay, 1, true);
                RecordAnti("AC5_partial_numeric_delay", "Must NOT accept at f<=5; accept only at f==6 when all 12 ROIs settle", a1, a2,
                    a1.Triggered && a1.SelectedFrameIndex == 6,
                    a2.Triggered && a2.SelectedFrameIndex == 6);
            }

            // Same input through frame 3 in both cases. One old value can be
            // genuine, or it may persist for two frames while the rest updates.
            {
                FrameInput[] prefix = [
                    new(1, 50, true, 11, 1, false, 12, true, fDark),
                    new(2, 95, true, 12, 1, false, 12, true, fPartOldDigit),
                    new(3, 110, true, 13, 1, false, 12, true, fPartOldDigit)
                ];
                var a1 = EvaluateP1PrefixOnly(fOld, prefix, 1, true);
                var a2 = EvaluateP2PrefixOnly(fOld, prefix, 1, true);
                RecordAnti("AC5b_legitimately_shared_value", "One unchanged field is correct here",
                    a1, a2, a1.SelectedFrameIndex == 3, a2.SelectedFrameIndex == 3);
                FrameInput[] delayed = [..prefix,
                    new(4, 125, true, 14, 1, false, 12, true, fNew),
                    new(5, 140, true, 15, 1, false, 12, true, fNew)];
                var b1 = EvaluateP1PrefixOnly(fOld, delayed, 1, true);
                var b2 = EvaluateP2PrefixOnly(fOld, delayed, 1, true);
                RecordAnti("AC5c_two_frame_old_value", "The same field only updates at 125 ms",
                    b1, b2, !b1.Triggered || b1.SelectedFrameIndex >= 5, !b2.Triggered || b2.SelectedFrameIndex >= 5);
            }

            // AC6a: Old+New 50/50 cross-fade ghost overlay (dim contrast ~110: tests P1 vs P2 contrast threshold)
            {
                var seqGhost = new List<FrameInput>
                {
                    new(1, 50, true, 11, 1, false, 12, true, fDark),
                    new(2, 95, true, 12, 1, false, 12, true, fGhost),
                    new(3, 110, true, 13, 1, false, 12, true, fGhost),
                };
                var a1 = EvaluateP1PrefixOnly(fOld, seqGhost, 1, true);
                var a2 = EvaluateP2PrefixOnly(fOld, seqGhost, 1, true);
                double minGhostC = fGhost.Min(x => x.Contrast);
                RecordAnti("AC6_old_new_ghost_overlay_50_50", "Stress test: 50/50 old+new blend (contrast~110); report honestly without tuning", a1, a2,
                    !a1.Triggered, !a2.Triggered,
                    $"minContrast={Math.Round(minGhostC, 1)} (<140 so P2 rejected by contrast floor alone, NOT ghost immunity)");
            }

            // AC6b: High-contrast spatial ghost overlay (max(0.78*old, 0.95*new): contrast>=140 AND both old+new strokes present!)
            {
                double minHighC = fHighGhost.Min(x => x.Contrast);
                if (minHighC < P2MinReadableContrast)
                    throw new InvalidOperationException($"AC6b failed precondition: minContrast={minHighC} < 140");
                var seqHighGhost = new List<FrameInput>
                {
                    new(1, 50, true, 11, 1, false, 12, true, fDark),
                    new(2, 95, true, 12, 1, false, 12, true, fHighGhost),
                    new(3, 110, true, 13, 1, false, 12, true, fHighGhost),
                };
                var a1 = EvaluateP1PrefixOnly(fOld, seqHighGhost, 1, true);
                var a2 = EvaluateP2PrefixOnly(fOld, seqHighGhost, 1, true);
                RecordAnti("AC6b_high_contrast_ghost_overlay", "High-contrast (>=140) spatial old+new stroke overlay; exposes ghost boundary of BOTH P1 and P2", a1, a2,
                    !a1.Triggered, !a2.Triggered,
                    $"minContrast={Math.Round(minHighC, 1)} (>=140); old & new strokes spatially coexist; neither P1 nor P2 checks old-stroke residual containment");
            }

            // AC7: Positive control — clean fade-in (old -> dark trough -> brightening mid -> stable full new)
            {
                var seqPos = new List<FrameInput>
                {
                    new(1, 20, true, 10, 1, false, 12, true, fOld),
                    new(2, 55, true, 11, 1, false, 12, true, fDark),
                    new(3, 85, true, 12, 1, false, 12, true, fMid),   // brightness 55% (~120 contrast: P1 readable, P2 <140)
                    new(4, 100, true, 13, 1, false, 12, true, fNew),  // brightness 100% (P1 accepts here, P2 1st frame >=140)
                    new(5, 115, true, 14, 1, false, 12, true, fNew),  // brightness 100% (P2 accepts here)
                };
                var a1 = EvaluateP1PrefixOnly(fOld, seqPos, 1, true);
                var a2 = EvaluateP2PrefixOnly(fOld, seqPos, 1, true);
                RecordAnti("AC7_positive_clean_fade_in", "Both accept cleanly after dark trough & brightening (P1 at f=4, P2 at f=5)", a1, a2,
                    a1.Triggered && a1.SelectedFrameIndex == 4,
                    a2.Triggered && a2.SelectedFrameIndex == 5);
            }
        }

        // Write privacy-safe structured report
        var report = new
        {
            datasetRole = "development_set_only_1.0.53_40_dxgi_clicks_not_blind_test",
            deliverabilityBoundary = "Historical 40-click trace contains detail-panel crops only (no left-grid selection or viewport continuity). All P1/P2 hits are historical readability candidates only (deliverable=false). Full .54 P0 is unreconstructable here.",
            fastOcrAssistConfig = new
            {
                enabled = fastAssistFinal is not null,
                isolatedPerCandidate = true,
                visualProfileId = fastAssistFinal?.VisualProfileId ?? "disabled",
                routingMode = ProfileRoutingMode.Strict.ToString(),
                templateCount = fastAssistFinal?.TemplateCount ?? 0,
                validationMessage = indexMsg
            },
            lockedPreRunParameters = new
            {
                p1 = new
                {
                    departureMaxAllContrast = P1DepartureMaxAllContrast,
                    minReadableContrast = P1MinReadableContrast,
                    minNormCorr = P1MinNormCorr,
                    maxNormResidual = P1MaxNormResidual,
                    maxBrighteningDrop = P1MaxBrighteningDrop,
                    maxBeforeCorr = P1MaxBeforeCorr,
                    minChangedRoisVsBefore = P1MinChangedRoisVsBefore,
                    maxWindowMs = P1MaxWindowMs
                },
                p2 = new
                {
                    darkTroughMaxContrast = P2DarkTroughMaxContrast,
                    minReadableContrast = P2MinReadableContrast,
                    minConsecutiveIoU = P2MinConsecutiveIoU,
                    maxBeforeIoU = P2MaxBeforeIoU,
                    minChangedRoisVsBefore = P2MinChangedRoisVsBefore,
                    maxWindowMs = P2MaxWindowMs
                }
            },
            summary40Clicks = new
            {
                totalItems = manifest.Items.Length,
                postScrollItems = manifest.Items.Count(i => i.PostScrollFirstCell),
                p0 = new
                {
                    status = "unreconstructable_missing_selection_and_viewport_evidence",
                    manifestTChangeMs = SummarizeMs(manifest.Items.Where(i => i.TChangeMs.HasValue).Select(i => i.TChangeMs!.Value).ToList()),
                    manifestTTextCoreStableMsWarningPremature = SummarizeMs(manifest.Items.Where(i => i.TTextCoreStableMs.HasValue).Select(i => i.TTextCoreStableMs!.Value).ToList())
                },
                finalFrameReference = new
                {
                    timingMs = SummarizeMs(finalTimes),
                    cleanFailed = finalCleanFail,
                    fastAssistHits = finFastHits,
                    fastAssistTotalFields = finFastTotal,
                    fastAssistHealthDisabledItems = finHealthDisabledItems,
                    ppOcrRois = finPpRois,
                    meanOcrCleanMs = Math.Round(finOcrMsSum / manifest.Items.Length, 2)
                },
                p1 = new
                {
                    triggered = p1Times.Count,
                    untriggeredFallback = p1Untriggered,
                    ocrMatchFinal = p1Match,
                    ocrMismatchFinal = p1Mismatch,
                    cleanFailed = p1CleanFail,
                    timingMs = SummarizeMs(p1Times),
                    fastAssistHits = p1FastHits,
                    fastAssistTotalFields = p1FastTotal,
                    fastAssistHealthDisabledItems = p1HealthDisabledItems,
                    ppOcrRois = p1PpRois,
                    meanOcrCleanMs = p1Times.Count > 0 ? Math.Round(p1OcrMsSum / p1Times.Count, 2) : (double?)null,
                    prefixIndependenceProof = $"{prefixProofPassedP1}/{prefixProofCheckedP1}"
                },
                p2 = new
                {
                    triggered = p2Times.Count,
                    untriggeredFallback = p2Untriggered,
                    ocrMatchFinal = p2Match,
                    ocrMismatchFinal = p2Mismatch,
                    cleanFailed = p2CleanFail,
                    timingMs = SummarizeMs(p2Times),
                    fastAssistHits = p2FastHits,
                    fastAssistTotalFields = p2FastTotal,
                    fastAssistHealthDisabledItems = p2HealthDisabledItems,
                    ppOcrRois = p2PpRois,
                    meanOcrCleanMs = p2Times.Count > 0 ? Math.Round(p2OcrMsSum / p2Times.Count, 2) : (double?)null,
                    prefixIndependenceProof = $"{prefixProofPassedP2}/{prefixProofCheckedP2}"
                }
            },
            antiCases,
            conditionalReplay,
            perItem = perItemRows
        };

        using (var output = new FileStream(reportPath, FileMode.CreateNew))
            JsonSerializer.Serialize(output, report, JsonDefaults.Write);

        Console.WriteLine($"=== S1.1 40-CLICK DEV SET SUMMARY ===");
        Console.WriteLine($"P1: triggered={p1Times.Count}/40, matchFinal={p1Match}, mismatch={p1Mismatch}, cleanFail={p1CleanFail}, fastHits={p1FastHits}/{p1FastTotal}(healthOff={p1HealthDisabledItems}), ppRois={p1PpRois}, prefixProof={prefixProofPassedP1}/{prefixProofCheckedP1}");
        Console.WriteLine($"P2: triggered={p2Times.Count}/40, matchFinal={p2Match}, mismatch={p2Mismatch}, cleanFail={p2CleanFail}, fastHits={p2FastHits}/{p2FastTotal}(healthOff={p2HealthDisabledItems}), ppRois={p2PpRois}, prefixProof={prefixProofPassedP2}/{prefixProofCheckedP2}");
        Console.WriteLine($"FinalRef: cleanFail={finalCleanFail}, fastHits={finFastHits}/{finFastTotal}(healthOff={finHealthDisabledItems}), ppRois={finPpRois}");
        Console.WriteLine($"s11_panel_eval.completed=true");
        return 0;
    }
}
