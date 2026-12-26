using System.Drawing;
using System.Globalization;
using System.Numerics;

namespace ZZZScannerNext.Scanning;

internal readonly record struct S12RoiStrokeFeatures(
    int P10,
    int P99,
    int Contrast,
    ulong[] StrokeWords,
    int StrokeCount);

internal sealed record S12EarlyBaseline(
    S12RoiStrokeFeatures[] Features,
    int Generation,
    bool WasEarlyCaptured);

internal readonly record struct S12EarlyTrigger(
    bool Triggered,
    bool IsDirectSwap,
    bool InDarkTrough,
    int Branch,
    long DarkTroughSequence,
    long FirstFrameSequence,
    long SecondFrameSequence,
    long ThirdFrameSequence,
    double MinPairIoU,
    int ChangedRoisVsBefore,
    int MinActiveContrast,
    int Roi10Contrast,
    int Roi11Contrast,
    double ClickElapsedMs,
    string Reason,
    S12RoiStrokeFeatures[]? ActiveFeatures)
{
    internal static S12EarlyTrigger None(string reason, bool inDarkTrough = false) =>
        new(false, false, inDarkTrough, 0, 0, 0, 0, 0, 0.0, 0, 0, 0, 0, 0.0, reason, null);
}

internal sealed record S12EarlyCaptureProof(
    string Mode,
    int LogicalRow,
    int Column,
    int Fields,
    long DarkTroughFrame,
    long FirstFrame,
    long SecondFrame,
    long ThirdFrame,
    double MinPairIoU,
    int ChangedRois,
    int MinActiveContrast,
    int Roi10Contrast,
    int Roi11Contrast,
    double ClickElapsedMs,
    int Generation)
{
    internal string FormatEventDetail() =>
        $"mode={Mode}, logicalRow={LogicalRow}, column={Column}, fields={Fields}, darkTroughFrame={DarkTroughFrame}, firstFrame={FirstFrame}, secondFrame={SecondFrame}, thirdFrame={ThirdFrame}, minIoU={MinPairIoU.ToString("F4", CultureInfo.InvariantCulture)}, changedRois={ChangedRois}, minContrast={MinActiveContrast}, roi10Contrast={Roi10Contrast}, roi11Contrast={Roi11Contrast}, clickElapsedMs={ClickElapsedMs.ToString("F1", CultureInfo.InvariantCulture)}, generation={Generation}";
}

internal static class Speed201EnvironmentGate
{
    internal const int VerifiedWidth = 1920;
    internal const int VerifiedHeight = 1080;
    internal const int VerifiedDpi = 96;
    internal const string VerifiedVisualProfileId = "local-1920x1080-current";

    internal static bool IsEligible(
        bool fastModeActive,
        bool dxgiActive,
        string? frameBackend,
        int clientWidth,
        int clientHeight,
        int dpi,
        string? visualProfileId,
        bool shiftedVisualEnvironment,
        bool profileForceSafePanel,
        bool panelProbeForceSafe,
        bool fastOcrDisabledByHealth) =>
        fastModeActive
        && dxgiActive
        && string.Equals(frameBackend, "dxgi-raw", StringComparison.OrdinalIgnoreCase)
        && clientWidth == VerifiedWidth
        && clientHeight == VerifiedHeight
        && dpi == VerifiedDpi
        && string.Equals(visualProfileId, VerifiedVisualProfileId, StringComparison.OrdinalIgnoreCase)
        && !shiftedVisualEnvironment
        && !profileForceSafePanel
        && !panelProbeForceSafe
        && !fastOcrDisabledByHealth;
}

internal static class PanelEarlyCapture201
{
    internal const double MaxWindowMs = 240.0;
    internal const double DarkTroughMaxBlankElapsedMs = 120.0;
    internal const int DarkTroughMaxContrast = 25;
    internal const int MinReadableContrast = 140;
    internal const double MinConsecutiveIoU = 0.92;
    internal const double MaxBeforeIoU = 0.70;
    internal const int MinChangedRois = 2;
    internal const int Roi11BlankMaxContrast = 25;
    internal const int Roi10HeaderCeiling = 170;
    internal const int MinWarmupQueuedItems = 12;
    internal const int RequiredRoiCount = 12;
    internal const int DirectSwapMinContrast = 180;
    internal const double DirectSwapMinConsecutiveIoU = 0.95;
    internal const int DirectSwapRequiredStableFrames = 3;

    internal static bool IsCellEligibleForEarlyCapture(
        int queuedCount,
        bool resampling,
        bool checkLevel,
        bool isBufferedRow) =>
        queuedCount >= MinWarmupQueuedItems && !resampling && !checkLevel && !isBufferedRow;

    internal static bool CanEnableEarlyCapture(
        bool directSelection,
        bool onlyDisc,
        bool postScrollFirstCell,
        bool firstQueuedItem,
        bool resampling,
        bool allowEarlyCapture,
        bool dxgiActive,
        ScanPace pace,
        int roisCount,
        int fullPanelProbeCount,
        S12EarlyBaseline? beforeBaseline,
        int panelGeneration,
        bool observeModeActive,
        bool environmentEligible = true)
    {
        if (observeModeActive) return false;
        if (!environmentEligible) return false;
        if (directSelection || onlyDisc || postScrollFirstCell || firstQueuedItem || resampling) return false;
        if (!allowEarlyCapture) return false;
        if (!dxgiActive) return false;
        if (pace != ScanPace.Normal) return false;
        if (roisCount != RequiredRoiCount || fullPanelProbeCount != RequiredRoiCount) return false;
        if (beforeBaseline is null || beforeBaseline.Features.Length != RequiredRoiCount) return false;
        if (beforeBaseline.Generation != panelGeneration) return false;
        return true;
    }

    internal static void ExtractContrasts(
        BgraCapturedFrame frame,
        IReadOnlyList<Rectangle> rois,
        Span<int> p10s,
        Span<int> p99s,
        Span<int> contrasts,
        int count = RequiredRoiCount)
    {
        var raw = frame.RawBytes;
        var stride = frame.Stride;
        var full = new Rectangle(0, 0, frame.Width, frame.Height);
        Span<int> hist = stackalloc int[256];
        var limit = Math.Min(count, Math.Min(rois.Count, Math.Min(p10s.Length, Math.Min(p99s.Length, contrasts.Length))));

        for (var r = 0; r < limit; r++)
        {
            var rect = Rectangle.Intersect(rois[r], full);
            if (rect.Width <= 0 || rect.Height <= 0 || (long)(rect.Bottom - 1) * stride + rect.Right * 4L > raw.Length)
            {
                p10s[r] = 0;
                p99s[r] = 0;
                contrasts[r] = 0;
                continue;
            }

            hist.Clear();
            var total = rect.Width * rect.Height;
            for (var y = rect.Top; y < rect.Bottom; y++)
            {
                var rowOff = y * stride;
                var off = rowOff + rect.Left * 4;
                for (var x = rect.Left; x < rect.Right; x++, off += 4)
                {
                    var lum = (byte)((raw[off + 2] * 299 + raw[off + 1] * 587 + raw[off] * 114) / 1000);
                    hist[lum]++;
                }
            }

            var p10 = QuantileFromHist(hist, total, 0.10);
            var p99 = QuantileFromHist(hist, total, 0.99);
            p10s[r] = p10;
            p99s[r] = p99;
            contrasts[r] = Math.Max(0, p99 - p10);
        }
    }

    internal static S12RoiStrokeFeatures[] ExtractStrokeFeatures(
        BgraCapturedFrame frame,
        IReadOnlyList<Rectangle> rois,
        ReadOnlySpan<int> p10s,
        ReadOnlySpan<int> p99s,
        int count = RequiredRoiCount)
    {
        var raw = frame.RawBytes;
        var stride = frame.Stride;
        var full = new Rectangle(0, 0, frame.Width, frame.Height);
        var result = new S12RoiStrokeFeatures[count];

        for (var r = 0; r < count; r++)
        {
            var p10 = p10s[r];
            var p99 = p99s[r];
            var contrast = Math.Max(0, p99 - p10);
            var rect = r < rois.Count ? Rectangle.Intersect(rois[r], full) : Rectangle.Empty;
            if (contrast <= 0 || rect.Width <= 0 || rect.Height <= 0 || (long)(rect.Bottom - 1) * stride + rect.Right * 4L > raw.Length)
            {
                result[r] = new S12RoiStrokeFeatures(p10, p99, contrast, [], 0);
                continue;
            }

            var total = rect.Width * rect.Height;
            var wordCount = (total + 63) >> 6;
            var words = new ulong[wordCount];
            var thresholdDoubled = p99 + p10;
            var strokeCount = 0;
            var bitIndex = 0;

            for (var y = rect.Top; y < rect.Bottom; y++)
            {
                var off = y * stride + rect.Left * 4;
                for (var x = rect.Left; x < rect.Right; x++, off += 4, bitIndex++)
                {
                    var lum = (raw[off + 2] * 299 + raw[off + 1] * 587 + raw[off] * 114) / 1000;
                    if (lum * 2 >= thresholdDoubled)
                    {
                        words[bitIndex >> 6] |= 1UL << (bitIndex & 63);
                        strokeCount++;
                    }
                }
            }

            result[r] = new S12RoiStrokeFeatures(p10, p99, contrast, words, strokeCount);
        }

        return result;
    }

    internal static S12EarlyBaseline? ExtractBaseline(
        BgraCapturedFrame frame,
        IReadOnlyList<Rectangle> rois,
        int generation,
        bool wasEarlyCaptured)
    {
        if (rois.Count != RequiredRoiCount)
        {
            return null;
        }

        Span<int> p10s = stackalloc int[RequiredRoiCount];
        Span<int> p99s = stackalloc int[RequiredRoiCount];
        Span<int> contrasts = stackalloc int[RequiredRoiCount];
        ExtractContrasts(frame, rois, p10s, p99s, contrasts, RequiredRoiCount);
        var features = ExtractStrokeFeatures(frame, rois, p10s, p99s, RequiredRoiCount);
        return new S12EarlyBaseline(features, generation, wasEarlyCaptured);
    }

    internal static double ComputeStrokeIoU(S12RoiStrokeFeatures a, S12RoiStrokeFeatures b)
    {
        if (a.StrokeWords.Length == 0 || b.StrokeWords.Length == 0 || a.StrokeCount == 0 || b.StrokeCount == 0)
        {
            return 0.0;
        }

        var wordCount = Math.Min(a.StrokeWords.Length, b.StrokeWords.Length);
        var inter = 0;
        var uni = 0;
        for (var i = 0; i < wordCount; i++)
        {
            var wa = a.StrokeWords[i];
            var wb = b.StrokeWords[i];
            inter += BitOperations.PopCount(wa & wb);
            uni += BitOperations.PopCount(wa | wb);
        }

        return uni == 0 ? 0.0 : (double)inter / uni;
    }

    internal static int CountChangedRois(
        S12RoiStrokeFeatures[] beforeFeatures,
        BgraCapturedFrame frame,
        IReadOnlyList<Rectangle> rois,
        int activeCount)
    {
        if (activeCount <= 0 || activeCount > RequiredRoiCount
            || beforeFeatures.Length < activeCount || rois.Count < activeCount)
        {
            return 0;
        }

        Span<int> p10s = stackalloc int[RequiredRoiCount];
        Span<int> p99s = stackalloc int[RequiredRoiCount];
        Span<int> contrasts = stackalloc int[RequiredRoiCount];
        ExtractContrasts(frame, rois, p10s, p99s, contrasts, activeCount);
        var current = ExtractStrokeFeatures(frame, rois, p10s, p99s, activeCount);

        var changed = 0;
        for (var r = 0; r < activeCount; r++)
        {
            if (ComputeStrokeIoU(beforeFeatures[r], current[r]) < MaxBeforeIoU)
            {
                changed++;
            }
        }

        return changed;
    }

    private static int QuantileFromHist(ReadOnlySpan<int> hist, int total, double q)
    {
        if (total <= 0) return 0;
        var target = (int)Math.Ceiling(q * total);
        if (target < 1) target = 1;
        var acc = 0;
        for (var v = 0; v < 256; v++)
        {
            acc += hist[v];
            if (acc >= target) return v;
        }

        return 255;
    }
}

internal sealed class S12EarlyCaptureState
{
    private readonly S12RoiStrokeFeatures[] _beforeFeatures;
    private readonly int _startGeneration;
    private readonly IReadOnlyList<Rectangle> _rois;
    private readonly bool _allowDirectSwap;

    private bool _permanentlyDisabled;
    private bool _sawDarkTrough;
    private bool _exitedDarkTrough;
    private long _darkTroughSequence;
    private long _lastFreshSeq;
    private long _highestSeq;
    private S12RoiStrokeFeatures[]? _prevReadableFeatures;
    private int _prevReadableBranch;
    private long _prevReadableSeq;
    private int _stableReadableFrames;
    private S12RoiStrokeFeatures[]? _directPrevFeatures;
    private int _directBranch;
    private long _directFirstSeq;
    private long _directSecondSeq;
    private int _directStableFrames;
    private string _lastReason = "init";

    internal S12EarlyCaptureState(
        S12RoiStrokeFeatures[] beforeFeatures,
        int startGeneration,
        IReadOnlyList<Rectangle> rois,
        bool allowDirectSwap = false)
    {
        if (beforeFeatures.Length != PanelEarlyCapture201.RequiredRoiCount || rois.Count != PanelEarlyCapture201.RequiredRoiCount)
        {
            _beforeFeatures = [];
            _startGeneration = startGeneration;
            _rois = rois;
            _allowDirectSwap = false;
            _permanentlyDisabled = true;
            _lastReason = "missing_before_baseline";
            return;
        }

        _beforeFeatures = beforeFeatures;
        _startGeneration = startGeneration;
        _rois = rois;
        _allowDirectSwap = allowDirectSwap;
    }

    internal bool IsActive => !_permanentlyDisabled;
    internal bool SawDarkTrough => _sawDarkTrough;
    internal bool AllowDirectSwap => _allowDirectSwap;
    internal long DarkTroughSequence => _darkTroughSequence;
    internal string LastReason => _lastReason;

    internal void Disable(string reason = "disabled")
    {
        _permanentlyDisabled = true;
        ResetReadable();
        ResetDirect();
        _lastReason = reason;
    }

    internal S12EarlyTrigger ObserveFrame(
        BgraCapturedFrame frame,
        double clickElapsedMs,
        int generation,
        bool hasPanelSignal,
        int visibleRois,
        bool validBoundary)
    {
        if (_permanentlyDisabled)
        {
            return S12EarlyTrigger.None(_lastReason);
        }

        if (clickElapsedMs > PanelEarlyCapture201.MaxWindowMs)
        {
            Disable("window_expired");
            return S12EarlyTrigger.None("window_expired");
        }

        if (generation != _startGeneration)
        {
            Disable("session_changed");
            return S12EarlyTrigger.None("session_changed");
        }

        var seq = frame.FrameSequence;
        if (seq <= 0)
        {
            _lastReason = "non_positive_frame_sequence";
            return S12EarlyTrigger.None(_lastReason);
        }

        if (_highestSeq > 0 && seq > _highestSeq + 1)
        {
            Disable("frame_sequence_gap");
            return S12EarlyTrigger.None("frame_sequence_gap");
        }

        if (frame.IsNewFrame && seq <= _highestSeq)
        {
            _lastReason = "new_frame_reused_or_reversed_sequence";
            return S12EarlyTrigger.None(_lastReason);
        }

        if (seq > _highestSeq)
        {
            _highestSeq = seq;
        }

        if (!frame.IsNewFrame || seq <= _lastFreshSeq)
        {
            _lastReason = "duplicate_or_non_new_frame";
            return S12EarlyTrigger.None(_lastReason);
        }

        if (_lastFreshSeq > 0 && seq != _lastFreshSeq + 1)
        {
            Disable("fresh_sequence_non_contiguous");
            return S12EarlyTrigger.None("fresh_sequence_non_contiguous");
        }

        _lastFreshSeq = seq;

        Span<int> p10s = stackalloc int[PanelEarlyCapture201.RequiredRoiCount];
        Span<int> p99s = stackalloc int[PanelEarlyCapture201.RequiredRoiCount];
        Span<int> contrasts = stackalloc int[PanelEarlyCapture201.RequiredRoiCount];
        PanelEarlyCapture201.ExtractContrasts(frame, _rois, p10s, p99s, contrasts, PanelEarlyCapture201.RequiredRoiCount);

        var all12Dark = true;
        for (var r = 0; r < PanelEarlyCapture201.RequiredRoiCount; r++)
        {
            if (contrasts[r] >= PanelEarlyCapture201.DarkTroughMaxContrast)
            {
                all12Dark = false;
                break;
            }
        }

        if (all12Dark)
        {
            if (_exitedDarkTrough || clickElapsedMs >= PanelEarlyCapture201.DarkTroughMaxBlankElapsedMs)
            {
                Disable("post_trough_or_expired_dark_blank");
                return S12EarlyTrigger.None("post_trough_or_expired_dark_blank", inDarkTrough: false);
            }

            _sawDarkTrough = true;
            _darkTroughSequence = seq;
            ResetReadable();
            ResetDirect();
            _lastReason = "in_dark_trough";
            return S12EarlyTrigger.None("in_dark_trough", inDarkTrough: true);
        }

        if (!hasPanelSignal)
        {
            ResetReadable();
            ResetDirect();
            _lastReason = "no_panel_signal";
            return S12EarlyTrigger.None(_lastReason);
        }

        if (_sawDarkTrough)
        {
            _exitedDarkTrough = true;
        }

        if (!_sawDarkTrough)
        {
            ResetReadable();
            if (!_allowDirectSwap)
            {
                ResetDirect();
                _lastReason = "no_dark_trough_observed";
                return S12EarlyTrigger.None(_lastReason);
            }

            return ObserveDirectSwap(frame, clickElapsedMs, seq, p10s, p99s, contrasts, visibleRois, validBoundary);
        }

        ResetDirect();

        int branch;
        if (visibleRois == 12)
        {
            if (!validBoundary)
            {
                ResetReadable();
                _lastReason = "invalid_boundary_12";
                return S12EarlyTrigger.None(_lastReason);
            }

            branch = 12;
        }
        else if (visibleRois == 10)
        {
            if (contrasts[11] >= PanelEarlyCapture201.Roi11BlankMaxContrast)
            {
                ResetReadable();
                _lastReason = "roi11_not_blank_10roi";
                return S12EarlyTrigger.None(_lastReason);
            }

            if (contrasts[10] > PanelEarlyCapture201.Roi10HeaderCeiling)
            {
                ResetReadable();
                _lastReason = "roi10_above_ceiling";
                return S12EarlyTrigger.None(_lastReason);
            }

            branch = 10;
        }
        else
        {
            ResetReadable();
            _lastReason = "layout_not_12_or_10";
            return S12EarlyTrigger.None(_lastReason);
        }

        var minActiveContrast = int.MaxValue;
        for (var r = 0; r < branch; r++)
        {
            if (contrasts[r] < minActiveContrast)
            {
                minActiveContrast = contrasts[r];
            }

            if (contrasts[r] < PanelEarlyCapture201.MinReadableContrast)
            {
                ResetReadable();
                _lastReason = "contrast_below_140";
                return S12EarlyTrigger.None(_lastReason);
            }
        }

        if (_prevReadableFeatures is not null && _prevReadableBranch != branch)
        {
            ResetReadable();
        }

        var currentFeatures = PanelEarlyCapture201.ExtractStrokeFeatures(frame, _rois, p10s, p99s, branch);
        if (_prevReadableFeatures is null)
        {
            _prevReadableFeatures = currentFeatures;
            _prevReadableBranch = branch;
            _prevReadableSeq = seq;
            _stableReadableFrames = 1;
            _lastReason = "waiting_second_readable_fresh_frame";
            return S12EarlyTrigger.None(_lastReason);
        }

        var minPairIoU = double.MaxValue;
        var changedVsBefore = 0;
        for (var r = 0; r < branch; r++)
        {
            var iou = PanelEarlyCapture201.ComputeStrokeIoU(_prevReadableFeatures[r], currentFeatures[r]);
            if (iou < minPairIoU)
            {
                minPairIoU = iou;
            }

            if (PanelEarlyCapture201.ComputeStrokeIoU(_beforeFeatures[r], currentFeatures[r]) < PanelEarlyCapture201.MaxBeforeIoU)
            {
                changedVsBefore++;
            }
        }

        _stableReadableFrames = minPairIoU >= PanelEarlyCapture201.MinConsecutiveIoU ? _stableReadableFrames + 1 : 1;
        var firstSeq = _prevReadableSeq;
        _prevReadableFeatures = currentFeatures;
        _prevReadableBranch = branch;
        _prevReadableSeq = seq;

        if (minPairIoU >= PanelEarlyCapture201.MinConsecutiveIoU
            && _stableReadableFrames >= 2
            && changedVsBefore >= PanelEarlyCapture201.MinChangedRois)
        {
            _lastReason = branch == 12 ? "s12_early_12roi" : "s12_early_10roi";
            return new S12EarlyTrigger(
                Triggered: true,
                IsDirectSwap: false,
                InDarkTrough: false,
                Branch: branch,
                DarkTroughSequence: _darkTroughSequence,
                FirstFrameSequence: firstSeq,
                SecondFrameSequence: seq,
                ThirdFrameSequence: 0,
                MinPairIoU: minPairIoU,
                ChangedRoisVsBefore: changedVsBefore,
                MinActiveContrast: minActiveContrast,
                Roi10Contrast: contrasts[10],
                Roi11Contrast: contrasts[11],
                ClickElapsedMs: clickElapsedMs,
                Reason: _lastReason,
                ActiveFeatures: currentFeatures);
        }

        _lastReason = "guard_not_ready";
        return S12EarlyTrigger.None(_lastReason);
    }

    private S12EarlyTrigger ObserveDirectSwap(
        BgraCapturedFrame frame,
        double clickElapsedMs,
        long seq,
        ReadOnlySpan<int> p10s,
        ReadOnlySpan<int> p99s,
        ReadOnlySpan<int> contrasts,
        int visibleRois,
        bool validBoundary)
    {
        int branch;
        if (visibleRois == 12)
        {
            if (!validBoundary)
            {
                ResetDirect();
                _lastReason = "direct_swap_invalid_boundary_12";
                return S12EarlyTrigger.None(_lastReason);
            }

            branch = 12;
        }
        else if (visibleRois == 10)
        {
            if (contrasts[11] >= PanelEarlyCapture201.Roi11BlankMaxContrast)
            {
                ResetDirect();
                _lastReason = "direct_swap_roi11_not_blank_10roi";
                return S12EarlyTrigger.None(_lastReason);
            }

            if (contrasts[10] > PanelEarlyCapture201.Roi10HeaderCeiling)
            {
                ResetDirect();
                _lastReason = "direct_swap_roi10_above_ceiling";
                return S12EarlyTrigger.None(_lastReason);
            }

            branch = 10;
        }
        else
        {
            ResetDirect();
            _lastReason = "direct_swap_layout_not_12_or_10";
            return S12EarlyTrigger.None(_lastReason);
        }

        var minActiveContrast = int.MaxValue;
        for (var r = 0; r < branch; r++)
        {
            if (contrasts[r] < minActiveContrast)
            {
                minActiveContrast = contrasts[r];
            }

            if (contrasts[r] < PanelEarlyCapture201.DirectSwapMinContrast)
            {
                ResetDirect();
                _lastReason = "direct_swap_contrast_below_180";
                return S12EarlyTrigger.None(_lastReason);
            }
        }

        var currentFeatures = PanelEarlyCapture201.ExtractStrokeFeatures(frame, _rois, p10s, p99s, branch);
        var changedVsBefore = 0;
        for (var r = 0; r < branch; r++)
        {
            if (PanelEarlyCapture201.ComputeStrokeIoU(_beforeFeatures[r], currentFeatures[r]) < PanelEarlyCapture201.MaxBeforeIoU)
            {
                changedVsBefore++;
            }
        }

        if (changedVsBefore < PanelEarlyCapture201.MinChangedRois)
        {
            ResetDirect();
            _lastReason = "direct_swap_unchanged";
            return S12EarlyTrigger.None(_lastReason);
        }

        if (_directPrevFeatures is null || _directBranch != branch)
        {
            _directPrevFeatures = currentFeatures;
            _directBranch = branch;
            _directFirstSeq = seq;
            _directSecondSeq = 0;
            _directStableFrames = 1;
            _lastReason = "direct_swap_waiting_frames";
            return S12EarlyTrigger.None(_lastReason);
        }

        var minPairIoU = double.MaxValue;
        for (var r = 0; r < branch; r++)
        {
            var iou = PanelEarlyCapture201.ComputeStrokeIoU(_directPrevFeatures[r], currentFeatures[r]);
            if (iou < minPairIoU)
            {
                minPairIoU = iou;
            }
        }

        if (minPairIoU < PanelEarlyCapture201.DirectSwapMinConsecutiveIoU)
        {
            _directPrevFeatures = currentFeatures;
            _directBranch = branch;
            _directFirstSeq = seq;
            _directSecondSeq = 0;
            _directStableFrames = 1;
            _lastReason = "direct_swap_mid_swap_reset";
            return S12EarlyTrigger.None(_lastReason);
        }

        _directStableFrames++;
        if (_directStableFrames == 2)
        {
            _directSecondSeq = seq;
        }

        _directPrevFeatures = currentFeatures;
        if (_directStableFrames >= PanelEarlyCapture201.DirectSwapRequiredStableFrames)
        {
            var firstSeq = _directFirstSeq;
            var secondSeq = _directSecondSeq;
            // Slide window so if outer selection gate needs one more frame, next triplet stays contiguous.
            _directFirstSeq = secondSeq;
            _directSecondSeq = seq;
            _lastReason = branch == 12 ? "s12_direct_12roi" : "s12_direct_10roi";
            return new S12EarlyTrigger(
                Triggered: true,
                IsDirectSwap: true,
                InDarkTrough: false,
                Branch: branch,
                DarkTroughSequence: 0,
                FirstFrameSequence: firstSeq,
                SecondFrameSequence: secondSeq,
                ThirdFrameSequence: seq,
                MinPairIoU: minPairIoU,
                ChangedRoisVsBefore: changedVsBefore,
                MinActiveContrast: minActiveContrast,
                Roi10Contrast: contrasts[10],
                Roi11Contrast: contrasts[11],
                ClickElapsedMs: clickElapsedMs,
                Reason: _lastReason,
                ActiveFeatures: currentFeatures);
        }

        _lastReason = "direct_swap_waiting_third_frame";
        return S12EarlyTrigger.None(_lastReason);
    }

    private void ResetReadable()
    {
        _prevReadableFeatures = null;
        _prevReadableBranch = 0;
        _prevReadableSeq = 0;
        _stableReadableFrames = 0;
    }

    private void ResetDirect()
    {
        _directPrevFeatures = null;
        _directBranch = 0;
        _directFirstSeq = 0;
        _directSecondSeq = 0;
        _directStableFrames = 0;
    }
}
