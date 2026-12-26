using System.Buffers;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using ZZZScannerNext.Core;
using ZZZScannerNext.Scanning;
using ImageSignature = ZZZScannerNext.Scanning.ScanController.ImageSignature;
using PanelCapture = ZZZScannerNext.Scanning.ScanController.PanelCapture;
using ScanRuntimeState = ZZZScannerNext.Scanning.ScanController.ScanRuntimeState;

namespace ZZZScannerNext.RegressionTests;

internal static partial class S11PanelEval201
{
    internal static (int[] P10s, int[] P99s, int[] Contrasts, double[] PairIoUs) RunS11ReferenceForParity(
        Bitmap bmpA,
        Bitmap bmpB,
        Rectangle[] rois)
    {
        var fa = ExtractAllRoiFeatures(bmpA, rois);
        var fb = ExtractAllRoiFeatures(bmpB, rois);
        var p10s = fa.Select(x => (int)x.P10).ToArray();
        var p99s = fa.Select(x => (int)x.P99).ToArray();
        var contrasts = fa.Select(x => (int)x.Contrast).ToArray();
        var ious = new double[rois.Length];
        for (var i = 0; i < rois.Length; i++)
        {
            ious[i] = ComputeStrokeIoU(fa[i], fb[i]);
        }

        return (p10s, p99s, contrasts, ious);
    }
}

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> S12ProductionTests201()
    {
        yield return ("S1.2 numerical parity: raw-BGRA contrasts and bit-packed IoU match S11PanelEval201",
            S12TestNumericalParityAsync);
        yield return ("S1.2 eligibility guards: CanEnableEarlyCapture rejects every unsafe state",
            S12TestEligibilityGuardsAsync);
        yield return ("S1.2 production positive: 12-ROI early accept before 120ms floor",
            S12TestProduction12RoiEarlyAcceptAsync);
        yield return ("S1.2 production positive: 10-ROI early accept with ROI10=142 and ROI11 blank",
            S12TestProduction10RoiEarlyAcceptAsync);
        yield return ("S1.2 safety: no dark trough refuses early accept",
            S12TestSafetyNoDarkTroughAsync);
        yield return ("S1.2 safety: frame sequence gap disables S1.2 and falls back to .54",
            S12TestSafetySequenceGapAsync);
        yield return ("S1.2 safety: generation change mid-window throws with 0 orphan events",
            S12TestSafetyGenerationChangeAsync);
        yield return ("S1.2 safety: 10-ROI rejects ROI11>=25 and ROI10>170",
            S12TestSafetyTenRoiBoundsAsync);
        yield return ("S1.2 safety: only 1 changed ROI refuses early accept",
            S12TestSafetyOnlyOneChangedRoiAsync);
        yield return ("S1.2 critical defense: early cell then identical brightening to 233 round-trips",
            S12EarlyThenIdenticalMustRoundTripAsync);
        yield return ("S1.2 critical defense: early cell then frozen brightening to 233 round-trips",
            S12EarlyThenFrozenBrighteningMustRoundTripAsync);
        yield return ("S1.2 critical defense: 10-ROI early cell (150) then identical brightening to 233 round-trips",
            S12Early10RoiThenIdenticalMustRoundTripAsync);
        yield return ("S1.2 P0-3: matching_last_queued_panel discard drops EarlyCaptureProof with 0 orphan events",
            S12TestMatchingLastQueuedDiscardDropsProofAsync);
        yield return ("S1.2 safety: wrong-cell selection throws SelectionLost with 0 orphan events",
            S12TestSafetyWrongCellSelectionLostAsync);
        yield return ("S1.2 benchmark contract: EarlyPanel 2.0.1-s12 valid and all tampered rejections",
            S12TestBenchmarkEarlyPanelContractAsync);
        yield return ("S1.2 v2: CaptureCurrentPanelBaseline extracts 12-ROI baseline with inset probe rect",
            S12TestCaptureCurrentPanelBaselineInsetRectAsync);
        yield return ("S1.2 v2: DirectSwap 12-ROI positive (zero-settle, stale reject, 3f trigger, resets WasEarlyCaptured)",
            S12TestDirectSwap12RoiPositiveAsync);
        yield return ("S1.2 v2: DirectSwap 10-ROI positive (ROI10=142, ROI11 blank, resets WasEarlyCaptured)",
            S12TestDirectSwap10RoiPositiveAsync);
        yield return ("S1.2 v2: DirectSwap negative guards (non-early, 2f, minC<180, mid-swap reset, identical, frozen)",
            S12TestDirectSwapNegativeGuardsAsync);
        yield return ("S1.2 v2: benchmark DirectSwap contract valid and all tampering rejections",
            S12TestBenchmarkDirectSwapContractAsync);
        yield return ("S1.2 v3: PanelContext.Remember skips dim early captures and keeps full-bright witnesses",
            S12TestPanelContextSkipsDimEarlyCaptureWitnessAsync);
        yield return ("S3.1 dark trough: 32ms change then 63ms normal dark trough does not trigger PANEL_BLANK_RETRY",
            S31DarkTroughNoFalseBlankRetryAsync);
        yield return ("S3.1 dark trough: persistent blank >=120ms triggers PANEL_BLANK_RETRY and degrades pace",
            S31DarkTroughExpiredBlankTriggersRetryAsync);
        yield return ("S3.1 dark trough: post-fade-in blackout triggers PANEL_BLANK_RETRY and degrades pace",
            S31PostTroughBlankTriggersRetryAsync);
        yield return ("S3.1 environment gate: all 11 flags enforced on both CanEnableEarlyCapture and CanRequestTwoRows",
            S31EnvironmentGateGuardsAsync);
        yield return ("S3.1 profile health: DXGI acquire wait subtracted; real stalls still trigger ForceSafePanel",
            S31ProfileHealthSubtractsAcquireWaitAsync);
    }

    private static byte[] BuildSyntheticPanelBgra(
        Rectangle[] rois,
        int width,
        int height,
        int seed,
        int bgLuma,
        int strokeLuma,
        bool blank10And11 = false,
        int? roi10ContrastOverride = null,
        int? roi11ContrastOverride = null,
        int[]? copyRoiSeedsFrom = null,
        int? copyFromBg = null,
        int? copyFromStroke = null,
        HashSet<int>? copyRois = null,
        Point? statOffset = null)
    {
        var stride = width * 4;
        var bgra = new byte[height * stride];
        FillBgraBox(bgra, width, height, stride, 0, 0, width, height, bgLuma);

        for (var r = 0; r < rois.Length; r++)
        {
            var rect = rois[r];
            if (blank10And11 && r is 10 or 11)
            {
                if (r == 10 && roi10ContrastOverride is int c10 && c10 > 0)
                {
                    DrawRoiBars(bgra, width, height, stride, rect, r, seed, 20, Math.Clamp(20 + c10, 0, 255));
                }
                else if (r == 11 && roi11ContrastOverride is int c11 && c11 > 0)
                {
                    DrawRoiBars(bgra, width, height, stride, rect, r, seed, 20, Math.Clamp(20 + c11, 0, 255));
                }
                if (statOffset is Point soBlank)
                    FillBgraBox(bgra, width, height, stride, rect.X + soBlank.X - 4, rect.Y + soBlank.Y - 4, 9, 9, bgLuma);
                continue;
            }

            var useCopy = copyRois is not null && copyRois.Contains(r) && copyRoiSeedsFrom is { Length: > 0 };
            var useSeed = useCopy ? copyRoiSeedsFrom![0] : seed;
            var useBg = useCopy && copyFromBg.HasValue ? copyFromBg.Value : bgLuma;
            var useStroke = useCopy && copyFromStroke.HasValue ? copyFromStroke.Value : strokeLuma;
            DrawRoiBars(bgra, width, height, stride, rect, r, useSeed, useBg, useStroke);
            if (statOffset is Point so)
                FillBgraBox(bgra, width, height, stride, rect.X + so.X - 4, rect.Y + so.Y - 4, 9, 9, bgLuma);
        }

        return bgra;
    }

    private static void DrawRoiBars(
        byte[] bgra,
        int width,
        int height,
        int stride,
        Rectangle rect,
        int roiIndex,
        int seed,
        int bgLuma,
        int strokeLuma)
    {
        FillBgraBox(bgra, width, height, stride, rect.Left, rect.Top, rect.Width, rect.Height, bgLuma);
        var phase = (seed * 5 + roiIndex * 3) % 13;
        var isValue = roiIndex == 3 || (roiIndex >= 5 && roiIndex % 2 == 1);
        if (!isValue)
        {
            for (var x = rect.Left + 6 + phase; x + 5 <= rect.Right - 4; x += 13)
            {
                FillBgraBox(bgra, width, height, stride, x, rect.Top + 4, 5, Math.Max(4, rect.Height - 8), strokeLuma);
            }
        }
        else
        {
            for (var x = rect.Left + 5 + phase; x + 4 <= rect.Right - 14; x += 11)
            {
                FillBgraBox(bgra, width, height, stride, x, rect.Top + 5, 4, Math.Max(4, rect.Height - 10), strokeLuma);
            }
        }
    }

    private static void FillBgraBox(byte[] bgra, int width, int height, int stride, int x0, int y0, int w, int h, int luma)
    {
        var xs = Math.Max(0, x0);
        var ys = Math.Max(0, y0);
        var xe = Math.Min(width, x0 + w);
        var ye = Math.Min(height, y0 + h);
        var v = (byte)Math.Clamp(luma, 0, 255);
        for (var y = ys; y < ye; y++)
        {
            for (var x = xs; x < xe; x++)
            {
                var off = y * stride + x * 4;
                bgra[off] = v;
                bgra[off + 1] = v;
                bgra[off + 2] = v;
                bgra[off + 3] = 255;
            }
        }
    }

    private static BgraCapturedFrame WrapBgra(byte[] bgra, int width, int height, long seq, bool isNew = true)
    {
        var stride = width * 4;
        var byteLen = stride * height;
        var rented = ArrayPool<byte>.Shared.Rent(byteLen);
        Array.Copy(bgra, rented, byteLen);
        return new BgraCapturedFrame(width, height, stride, rented, byteLen, "dxgi-raw", isNew, seq);
    }

    private static Bitmap BgraToBitmap(byte[] bgra, int width, int height)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var rowBytes = width * 4;
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(bgra, y * rowBytes, IntPtr.Add(data.Scan0, y * data.Stride), rowBytes);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }

        return bmp;
    }

    private static async Task<PanelCapture> S12InvokeInnerAsync(
        M3Cards cards,
        M3Window window,
        ScanRuntimeState runtime,
        ScanController.ScanLog log,
        ImageSignature[]? previous,
        S12EarlyBaseline? previousEarlyBaseline,
        bool allowEarlyCapture,
        bool resampling = false,
        int? timeoutOverrideMs = null,
        bool postScrollFirstCell = false,
        SelectionGridCell? expectedSelection = null,
        SelectionGridCell? cell = null)
    {
        var method = typeof(ScanController).GetMethod("CaptureStablePanelAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var cellParam = method.GetParameters().Single(p => p.Name == "cell").ParameterType;
        var cellType = Nullable.GetUnderlyingType(cellParam)!;
        object? cellObj = cell is { } c
            ? Activator.CreateInstance(cellType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[] { c.Row, c.Column }, null)
            : null;
        var map = new Dictionary<string, object?>
        {
            ["window"] = window,
            ["profile"] = cards.Profile,
            ["panelRect"] = cards.PanelRect,
            ["rois"] = cards.Rois,
            ["statOffset"] = cards.StatOffset,
            ["panelChangeProbeRect"] = cards.ChangeRect,
            ["previousPanelSignatures"] = previous,
            ["selectionProbeRect"] = cards.SelectionProbeRect,
            ["beforeSelectionSignature"] = window.BeforeSelectionSignature,
            ["runtimeState"] = runtime,
            ["scanLog"] = log,
            ["token"] = CancellationToken.None,
            ["postScrollFirstCell"] = postScrollFirstCell,
            ["sceneAdaptivePanelFloorEligible"] = false,
            ["timeoutOverrideMs"] = timeoutOverrideMs,
            ["onlyDisc"] = false,
            ["cell"] = cellObj,
            ["visit"] = null,
            ["expectedSelection"] = expectedSelection,
            ["previousEarlyBaseline"] = previousEarlyBaseline,
            ["allowEarlyCapture"] = allowEarlyCapture,
            ["resampling"] = resampling
        };
        var args = method.GetParameters().Select(p => map[p.Name!]).ToArray();
        var task = (Task)method.Invoke(null, args)!;
        await task;
        return (PanelCapture)task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static Task<PanelCapture> S12InvokeOuterAsync(
        M3Cards cards,
        M3Window window,
        ScanRuntimeState runtime,
        ScanController.ScanLog log,
        ImageSignature[]? previous,
        S12EarlyBaseline? previousEarlyBaseline,
        bool allowEarlyCapture,
        bool postScrollFirstCell = false,
        bool resampling = false)
    {
        var context = new ScanController.PanelContext(
            window, cards.Profile, cards.PanelRect, cards.Rois, cards.StatOffset, cards.ChangeRect, runtime, log);
        var targetCell = window.TargetCell;
        var neighborCell = new SelectionGridCell(targetCell.Row, targetCell.Column == 1 ? 2 : 1);
        var neighborPoint = cards.CellCenter(neighborCell.Row, neighborCell.Column);
        var target = new ScanController.PanelTarget(
            cards.ClickPoint,
            new ScanController.PanelLocation(neighborPoint, neighborCell),
            1, targetCell.Row, targetCell.Column, 9, targetCell.Row);
        var evidence = new ScanController.ClickEvidence(
            previous, cards.SelectionProbeRect, window.BeforeSelectionSignature,
            previousEarlyBaseline, allowEarlyCapture, resampling);
        return ScanController.CaptureStablePanelWithRetryAsync(
            context, target, evidence, CancellationToken.None,
            postScrollFirstCell, false, false, false);
    }

    private static M3Card MakeS12Card(M3Cards cards, byte[] bgra, int expectedVisibleCount)
    {
        var stride = M3Cards.PanelWidth * 4;
        for (var i = 0; i < cards.Rois.Length; i++)
        {
            var roi = cards.Rois[i];
            FillBgraBox(bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, stride,
                roi.X + cards.StatOffset.X - 4, roi.Y + cards.StatOffset.Y - 4, 9, 9, 20);
        }

        var probes = new ImageSignature[12];
        var texts = new byte[12][];
        using var frame = WrapBgra(bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 1);
        for (var i = 0; i < 12; i++)
        {
            var rect = cards.ProbeRects[i];
            var samples = new int[32];
            for (var row = 0; row < 4; row++)
            for (var col = 0; col < 8; col++)
            {
                var x = rect.X + Math.Min(rect.Width - 1, (int)Math.Round((col + 0.5) * rect.Width / 8));
                var y = rect.Y + Math.Min(rect.Height - 1, (int)Math.Round((row + 0.5) * rect.Height / 4));
                var c = frame.GetPixel(x, y);
                samples[row * 8 + col] = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
            }
            probes[i] = new ImageSignature(0, samples, false, null, -1);
            texts[i] = PanelChangeEvidence.Read(frame, rect);
        }

        // Fill stat-offset background pixel with dark 20 so row presence works consistently with synthetic cards.
        return new M3Card { VisibleCount = expectedVisibleCount, Bgra = bgra, BaseProbes = probes, Texts = texts };
    }

    private static S12EarlyBaseline ExtractCardBaseline(M3Cards cards, M3Card card, int generation, bool wasEarly)
    {
        using var frame = WrapBgra(card.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 1);
        return PanelEarlyCapture201.ExtractBaseline(frame, cards.Rois, generation, wasEarly)
            ?? throw new InvalidOperationException("Failed to extract S12 baseline.");
    }

    private static Task S12TestNumericalParityAsync()
    {
        var cards = M3Cards.Shared;
        const int w = M3Cards.PanelWidth, h = M3Cards.PanelHeight;

        var cases = new[]
        {
            (Name: "12roi_mid_vs_bright",
             A: BuildSyntheticPanelBgra(cards.Rois, w, h, seed: 2, bgLuma: 20, strokeLuma: 180),
             B: BuildSyntheticPanelBgra(cards.Rois, w, h, seed: 2, bgLuma: 20, strokeLuma: 253)),
            (Name: "12roi_diff_seed",
             A: BuildSyntheticPanelBgra(cards.Rois, w, h, seed: 1, bgLuma: 24, strokeLuma: 220),
             B: BuildSyntheticPanelBgra(cards.Rois, w, h, seed: 7, bgLuma: 24, strokeLuma: 175)),
            (Name: "10roi_header_142_vs_12roi",
             A: BuildSyntheticPanelBgra(cards.Rois, w, h, seed: 3, bgLuma: 20, strokeLuma: 185, blank10And11: true, roi10ContrastOverride: 142),
             B: BuildSyntheticPanelBgra(cards.Rois, w, h, seed: 3, bgLuma: 20, strokeLuma: 250, blank10And11: true, roi10ContrastOverride: 142)),
            (Name: "dark_trough_odd_sum_threshold",
             A: BuildSyntheticPanelBgra(cards.Rois, w, h, seed: 5, bgLuma: 19, strokeLuma: 38),
             B: BuildSyntheticPanelBgra(cards.Rois, w, h, seed: 5, bgLuma: 20, strokeLuma: 41)),
        };

        foreach (var (name, bytesA, bytesB) in cases)
        {
            using var bmpA = BgraToBitmap(bytesA, w, h);
            using var bmpB = BgraToBitmap(bytesB, w, h);
            var (refP10, refP99, refContrast, refIoUs) = S11PanelEval201.RunS11ReferenceForParity(bmpA, bmpB, cards.Rois);

            using var frameA = WrapBgra(bytesA, w, h, 1);
            using var frameB = WrapBgra(bytesB, w, h, 2);
            var p10A = new int[12];
            var p99A = new int[12];
            var conA = new int[12];
            var p10B = new int[12];
            var p99B = new int[12];
            var conB = new int[12];
            PanelEarlyCapture201.ExtractContrasts(frameA, cards.Rois, p10A, p99A, conA);
            PanelEarlyCapture201.ExtractContrasts(frameB, cards.Rois, p10B, p99B, conB);
            var featA = PanelEarlyCapture201.ExtractStrokeFeatures(frameA, cards.Rois, p10A, p99A);
            var featB = PanelEarlyCapture201.ExtractStrokeFeatures(frameB, cards.Rois, p10B, p99B);

            for (var r = 0; r < 12; r++)
            {
                AssertEqual(refP10[r], p10A[r]);
                AssertEqual(refP99[r], p99A[r]);
                AssertEqual(refContrast[r], conA[r]);
                var actualIoU = PanelEarlyCapture201.ComputeStrokeIoU(featA[r], featB[r]);
                AssertTrue(Math.Abs(refIoUs[r] - actualIoU) < 1e-9,
                    $"{name} ROI {r}: expected IoU={refIoUs[r]:R}, actual={actualIoU:R}");
            }
        }

        return Task.CompletedTask;
    }

    private static Task S12TestEligibilityGuardsAsync()
    {
        var cards = M3Cards.Shared;
        var dummyFeatures = new S12RoiStrokeFeatures[12];
        var goodBaseline = new S12EarlyBaseline(dummyFeatures, Generation: 1, WasEarlyCaptured: false);
        var wrongGenBaseline = new S12EarlyBaseline(dummyFeatures, Generation: 2, WasEarlyCaptured: false);
        var shortBaseline = new S12EarlyBaseline(new S12RoiStrokeFeatures[10], Generation: 1, WasEarlyCaptured: false);

        bool Call(
            bool directSelection = false,
            bool onlyDisc = false,
            bool postScrollFirstCell = false,
            bool firstQueuedItem = false,
            bool resampling = false,
            bool allowEarlyCapture = true,
            bool dxgiActive = true,
            ScanPace pace = ScanPace.Normal,
            int roisCount = 12,
            int fullPanelProbeCount = 12,
            S12EarlyBaseline? beforeBaseline = null,
            bool useNull = false,
            int panelGeneration = 1,
            bool observeModeActive = false,
            bool environmentEligible = true) =>
            PanelEarlyCapture201.CanEnableEarlyCapture(
                directSelection, onlyDisc, postScrollFirstCell, firstQueuedItem, resampling,
                allowEarlyCapture, dxgiActive, pace, roisCount, fullPanelProbeCount,
                useNull ? null : (beforeBaseline ?? goodBaseline),
                panelGeneration, observeModeActive, environmentEligible);

        AssertTrue(Call(), "positive control must allow early capture");
        AssertTrue(!Call(environmentEligible: false), "environmentEligible=false must block");
        AssertTrue(!Call(allowEarlyCapture: false), "warmup <12 (allowEarlyCapture=false) must block");
        AssertTrue(!Call(postScrollFirstCell: true), "postScrollFirstCell must block");
        AssertTrue(!Call(directSelection: true), "directSelection must block");
        AssertTrue(!Call(onlyDisc: true), "onlyDisc must block");
        AssertTrue(!Call(firstQueuedItem: true), "firstQueuedItem must block");
        AssertTrue(!Call(resampling: true), "resampling must block");
        AssertTrue(!Call(dxgiActive: false), "GDI mode must block");
        AssertTrue(!Call(pace: ScanPace.Uneven), "Uneven pace must block");
        AssertTrue(!Call(pace: ScanPace.Slow), "Slow pace must block");
        AssertTrue(!Call(roisCount: 10), "roisCount != 12 must block");
        AssertTrue(!Call(fullPanelProbeCount: 10), "fullPanelProbeCount != 12 must block");
        AssertTrue(!Call(useNull: true), "missing baseline must block");
        AssertTrue(!Call(beforeBaseline: shortBaseline), "length-10 baseline must block");
        AssertTrue(!Call(beforeBaseline: wrongGenBaseline), "wrong-generation baseline must block");
        AssertTrue(!Call(observeModeActive: true), "S0.4 observe mode must block");
        AssertEqual(12, PanelEarlyCapture201.MinWarmupQueuedItems);

        // P0-1 / P0-2 cell-level eligibility gate (warmup, resampling, checkLevel, bufferedRow)
        AssertTrue(PanelEarlyCapture201.IsCellEligibleForEarlyCapture(12, false, false, false), "eligible cell must pass");
        AssertTrue(!PanelEarlyCapture201.IsCellEligibleForEarlyCapture(11, false, false, false), "warmup <12 must block");
        AssertTrue(!PanelEarlyCapture201.IsCellEligibleForEarlyCapture(12, true, false, false), "resampling must block");
        AssertTrue(!PanelEarlyCapture201.IsCellEligibleForEarlyCapture(12, false, true, false), "checkLevel must block (P0-1/P0-2)");
        AssertTrue(!PanelEarlyCapture201.IsCellEligibleForEarlyCapture(12, false, false, true), "bufferedRow must block");
        return Task.CompletedTask;
    }

    private sealed class SequenceM3Window : IPanelWindow
    {
        private readonly M3Cards _cards;
        private readonly Func<int, (M3Card Card, long Seq, bool IsNew, int Gen)> _selector;
        private int _panelCall;
        private long _nonPanelSeq = 9000;
        private Point _cursor;

        public SequenceM3Window(
            M3Cards cards,
            Func<int, (M3Card Card, long Seq, bool IsNew, int Gen)> selector,
            SelectionGridCell? targetCell = null,
            SelectionGridCell? baselineTile = null)
        {
            _cards = cards;
            _selector = selector;
            TargetCell = targetCell ?? new SelectionGridCell(1, 2);
            BaselineTile = baselineTile ?? new SelectionGridCell(1, 1);
            SelectedCell = BaselineTile;
        }

        public SelectionGridCell TargetCell { get; }
        public SelectionGridCell BaselineTile { get; }
        public SelectionGridCell SelectedCell { get; set; }
        public SelectionGridCell? GridBorderOverride { get; set; }
        public ImageSignature BeforeSelectionSignature { get; set; }
        public long ActiveMilliseconds { get; private set; }
        public void AdvanceMs(long deltaMs) => ActiveMilliseconds += Math.Max(0, deltaMs);
        public int CaptureGeneration { get; set; } = 1;
        public Rectangle ClientScreenRect => new(0, 0, 1920, 1080);
        public int Dpi => 96;
        public string ActiveCaptureMode => "dxgi";
        public string ActiveFrameBackend => "dxgi-raw";
        public double AcquireMilliseconds => 0;

        public Rectangle ToScreenRectangle(RectangleF rect) => new(
            (int)Math.Round(rect.X * ClientScreenRect.Width) + ClientScreenRect.X,
            (int)Math.Round(rect.Y * ClientScreenRect.Height) + ClientScreenRect.Y,
            Math.Max(1, (int)Math.Round(rect.Width * ClientScreenRect.Width)),
            Math.Max(1, (int)Math.Round(rect.Height * ClientScreenRect.Height)));

        public Point ToScreenPoint(PointF normalized, bool clientToScreen = true) =>
            GameWindow.MapToScreenPoint(ClientScreenRect, normalized, Dpi, clientToScreen);

        public void SetResumeCheck(Func<bool> verify) { }

        public Task DelayAsync(int milliseconds, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Delays.Add(milliseconds);
            ActiveMilliseconds += Math.Max(1, milliseconds);
            return Task.CompletedTask;
        }

        public List<int> Delays { get; } = [];

        public void MoveCursor(Point point) => _cursor = point;
        public void LeftClick(Point point, int durationMs = 0) => _cursor = point;
        public bool TryClickProbedCell(GameWindow.InputFrame frame, int sampledGeneration) => sampledGeneration == CaptureGeneration;

        public CapturedFrame CaptureFrame(Rectangle bounds)
        {
            if (bounds == _cards.PanelRect)
            {
                _panelCall++;
                var (card, seq, isNew, gen) = _selector(_panelCall);
                CaptureGeneration = gen;
                return Render(bounds, card, seq, isNew);
            }

            return Render(bounds, null, ++_nonPanelSeq, true);
        }

        public CapturedFrame CaptureStaticFrame(Rectangle bounds) => Render(bounds, null, ++_nonPanelSeq, true);

        public CapturedFrame? CropCurrent(Rectangle bounds, long sequence, int generation) =>
            generation == CaptureGeneration ? Render(bounds, null, sequence > 0 ? sequence : ++_nonPanelSeq, true) : null;

        public int[] CaptureSelectionSamples(Rectangle bounds)
        {
            using var frame = Render(bounds, null, 1, true);
            return SelectionVisualProbe.CreateSamples(frame);
        }

        private BgraCapturedFrame Render(Rectangle bounds, M3Card? panelCard, long sequence, bool isNew)
        {
            var w = bounds.Width;
            var h = bounds.Height;
            var stride = w * 4;
            var byteCount = h * stride;
            var buffer = ArrayPool<byte>.Shared.Rent(byteCount);
            for (var i = 0; i < byteCount; i += 4)
            {
                buffer[i] = 20;
                buffer[i + 1] = 20;
                buffer[i + 2] = 20;
                buffer[i + 3] = 255;
            }

            if (panelCard is not null)
            {
                var panelOverlap = Rectangle.Intersect(bounds, _cards.PanelRect);
                if (!panelOverlap.IsEmpty)
                {
                    var cs = M3Cards.PanelWidth * 4;
                    for (var y = panelOverlap.Top; y < panelOverlap.Bottom; y++)
                    {
                        var srcRow = y - _cards.PanelRect.Y;
                        var srcX = panelOverlap.Left - _cards.PanelRect.X;
                        var dstX = panelOverlap.Left - bounds.X;
                        var dstY = y - bounds.Y;
                        Array.Copy(panelCard.Bgra, srcRow * cs + srcX * 4, buffer, dstY * stride + dstX * 4, panelOverlap.Width * 4);
                    }
                }
            }

            var borderCell = GridBorderOverride ?? SelectedCell;
            var c = new Point(166 + (borderCell.Column - 1) * 135, 267 + (borderCell.Row - 1) * 175);
            int left = c.X - 64, top = c.Y - 50, right = c.X + 64, bottom = c.Y + 68;
            FillScreenYellow(buffer, stride, bounds, left - 4, top - 4, 8, 128);
            FillScreenYellow(buffer, stride, bounds, right - 4, top - 4, 8, 128);
            FillScreenYellow(buffer, stride, bounds, left - 4, top - 4, 136, 8);
            FillScreenYellow(buffer, stride, bounds, left - 4, bottom - 4, 136, 8);
            return new BgraCapturedFrame(w, h, stride, buffer, byteCount, "dxgi-raw", isNew, sequence);
        }

        private static void FillScreenYellow(byte[] buffer, int stride, Rectangle bounds, int sx, int sy, int w, int h)
        {
            int x0 = Math.Max(bounds.Left, sx), x1 = Math.Min(bounds.Right, sx + w);
            int y0 = Math.Max(bounds.Top, sy), y1 = Math.Min(bounds.Bottom, sy + h);
            for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
            {
                var o = (y - bounds.Y) * stride + (x - bounds.X) * 4;
                buffer[o] = 0;
                buffer[o + 1] = 215;
                buffer[o + 2] = 237;
                buffer[o + 3] = 255;
            }
        }
    }

    private static async Task<PanelCapture> S12InvokeInnerWithSeqWindowAsync(
        M3Cards cards,
        SequenceM3Window window,
        ScanRuntimeState runtime,
        ScanController.ScanLog log,
        ImageSignature[]? previous,
        S12EarlyBaseline? previousEarlyBaseline,
        bool allowEarlyCapture)
    {
        var method = typeof(ScanController).GetMethod("CaptureStablePanelAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var cellParam = method.GetParameters().Single(p => p.Name == "cell").ParameterType;
        var cellType = Nullable.GetUnderlyingType(cellParam)!;
        var cellObj = Activator.CreateInstance(cellType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, new object[] { window.TargetCell.Row, window.TargetCell.Column }, null);
        var map = new Dictionary<string, object?>
        {
            ["window"] = window,
            ["profile"] = cards.Profile,
            ["panelRect"] = cards.PanelRect,
            ["rois"] = cards.Rois,
            ["statOffset"] = cards.StatOffset,
            ["panelChangeProbeRect"] = cards.ChangeRect,
            ["previousPanelSignatures"] = previous,
            ["selectionProbeRect"] = cards.SelectionProbeRect,
            ["beforeSelectionSignature"] = window.BeforeSelectionSignature,
            ["runtimeState"] = runtime,
            ["scanLog"] = log,
            ["token"] = CancellationToken.None,
            ["postScrollFirstCell"] = false,
            ["sceneAdaptivePanelFloorEligible"] = false,
            ["timeoutOverrideMs"] = null,
            ["onlyDisc"] = false,
            ["cell"] = cellObj,
            ["visit"] = null,
            ["expectedSelection"] = (SelectionGridCell?)window.TargetCell,
            ["previousEarlyBaseline"] = previousEarlyBaseline,
            ["allowEarlyCapture"] = allowEarlyCapture,
            ["resampling"] = false
        };
        var args = method.GetParameters().Select(p => map[p.Name!]).ToArray();
        var task = (Task)method.Invoke(null, args)!;
        await task;
        return (PanelCapture)task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static SequenceM3Window CreateSeqWindow(
        M3Cards cards,
        Func<int, (M3Card Card, long Seq, bool IsNew, int Gen)> selector)
    {
        var target = new SelectionGridCell(1, 2);
        var baselineTile = new SelectionGridCell(1, 1);
        var w = new SequenceM3Window(cards, selector, target, baselineTile);
        w.SelectedCell = baselineTile;
        w.BeforeSelectionSignature = new ImageSignature(0, w.CaptureSelectionSamples(cards.SelectionProbeRect), true);
        w.SelectedCell = target;
        return w;
    }

    private static async Task S12TestProduction12RoiEarlyAcceptAsync()
    {
        var cards = M3Cards.Shared;
        var beforeCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 250), 12);
        var darkCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 25), 0);
        var targetMid = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 185), 12);
        var beforeEarly = ExtractCardBaseline(cards, beforeCard, 1, wasEarly: false);
        var beforeProbes = beforeCard.BaseProbesFor(12, 1);

        var window = CreateSeqWindow(cards, call => call switch
        {
            1 => (darkCard, 101, true, 1),
            2 => (targetMid, 102, true, 1),
            _ => (targetMid, 102 + (call - 2), true, 1)
        });
        var runtime = NewM3Runtime(cards.Profile);
        var dir = Directory.CreateTempSubdirectory("s12-pos12-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await S12InvokeInnerWithSeqWindowAsync(cards, window, runtime, log, beforeProbes, beforeEarly, allowEarlyCapture: true);
            }
            using (capture)
            {
                AssertEqual("s12_early_12roi", capture.AcceptReason);
                AssertEqual(12, capture.VisibleRoiCount);
                AssertEqual(TargetVerificationKind.ChangedText, capture.TargetVerificationKind);
                AssertTrue(capture.WaitMilliseconds < 120, $"Expected early accept before 120ms floor, got {capture.WaitMilliseconds}");
                AssertEqual(120, capture.MinimumAcceptMilliseconds);
                AssertTrue(capture.TargetSelectionStableFrames >= 2, $"Expected >=2 selection stable frames, got {capture.TargetSelectionStableFrames}");
                AssertTrue(capture.EarlyBaseline is { WasEarlyCaptured: true, Features.Length: 12 });
                AssertTrue(capture.EarlyCaptureProof is not null, "Expected EarlyCaptureProof attached to returned PanelCapture");
                var proof = capture.EarlyCaptureProof!;
                AssertEqual(1, proof.LogicalRow);
                AssertEqual(2, proof.Column);
                AssertEqual(12, proof.Fields);
                AssertEqual(101L, proof.DarkTroughFrame);
                AssertTrue(proof.FirstFrame > proof.DarkTroughFrame && proof.SecondFrame == proof.FirstFrame + 1, proof.FormatEventDetail());
                AssertTrue(proof.ChangedRois >= 2 && proof.MinActiveContrast == 165 && proof.Roi10Contrast == 165 && proof.Roi11Contrast == 165, proof.FormatEventDetail());
                AssertTrue(proof.ClickElapsedMs is >= 25.0 and < 120.0, proof.FormatEventDetail());
                var formatted = proof.FormatEventDetail();
                var m12 = System.Text.RegularExpressions.Regex.Match(formatted, @"^mode=dark_trough, logicalRow=1, column=2, fields=12, darkTroughFrame=101, firstFrame=(\d+), secondFrame=(\d+), thirdFrame=0, minIoU=1\.0000, changedRois=12, minContrast=165, roi10Contrast=165, roi11Contrast=165, clickElapsedMs=([\d.]+), generation=1$");
                AssertTrue(m12.Success, formatted);
            }
            var lines = ReadLogLines(logPath);
            // CaptureStablePanelAsync MUST NOT emit PANEL_EARLY_CAPTURE_CONFIRMED prematurely.
            AssertEqual(0, lines.Count(l => l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED", StringComparison.Ordinal)));
            AssertTrue(runtime.GridChecks >= 1, "Expected SelectedAt grid check before S1.2 accept");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S12TestProduction10RoiEarlyAcceptAsync()
    {
        var cards = M3Cards.Shared;
        var beforeCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 250), 12);
        var darkCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 25), 0);
        var tenBytes = BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 185, blank10And11: true, roi10ContrastOverride: 142);
        var tenCard = MakeS12Card(cards, tenBytes, 10);
        var beforeEarly = ExtractCardBaseline(cards, beforeCard, 1, wasEarly: false);
        var beforeProbes = beforeCard.BaseProbesFor(12, 1);

        // Verify ROI10=142 yields EvaluateVisibleRois count == 10 with production policy.
        using (var probeFrame = WrapBgra(tenBytes, M3Cards.PanelWidth, M3Cards.PanelHeight, 1))
        {
            var policy = cards.Profile.VisualProbes?.RowPresence ?? new RowPresenceProbePolicy();
            var presence = new bool[12];
            for (var i = 0; i < 12; i++)
                presence[i] = i <= 3 || VisualProbeEvaluator.EvaluateRelativeTextRowPresence(probeFrame, cards.Rois[2], cards.Rois[i], cards.StatOffset, policy).Present;
            var eval = ScanController.EvaluateVariableRoiLayout(presence, cards.Profile.OrderedRoiKeys());
            AssertEqual(10, eval.Count);
        }

        var window = CreateSeqWindow(cards, call => call switch
        {
            1 => (darkCard, 201, true, 1),
            2 => (tenCard, 202, true, 1),
            _ => (tenCard, 202 + (call - 2), true, 1)
        });
        var runtime = NewM3Runtime(cards.Profile);
        var dir = Directory.CreateTempSubdirectory("s12-pos10-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await S12InvokeInnerWithSeqWindowAsync(cards, window, runtime, log, beforeProbes, beforeEarly, allowEarlyCapture: true);
            }
            using (capture)
            {
                AssertEqual("s12_early_10roi", capture.AcceptReason);
                AssertEqual(10, capture.VisibleRoiCount);
                AssertEqual(TargetVerificationKind.ChangedText, capture.TargetVerificationKind);
                AssertTrue(capture.WaitMilliseconds < 120, $"Expected early accept before 120ms floor, got {capture.WaitMilliseconds}");
                AssertTrue(capture.EarlyBaseline is { WasEarlyCaptured: true, Features.Length: 12 });
                AssertTrue(capture.EarlyCaptureProof is not null, "Expected EarlyCaptureProof attached to returned 10-ROI PanelCapture");
                var proof = capture.EarlyCaptureProof!;
                AssertEqual(10, proof.Fields);
                AssertEqual(201L, proof.DarkTroughFrame);
                AssertTrue(proof.FirstFrame > proof.DarkTroughFrame && proof.SecondFrame == proof.FirstFrame + 1, proof.FormatEventDetail());
                AssertTrue(proof.ChangedRois >= 2 && proof.MinActiveContrast == 165 && proof.Roi10Contrast == 142 && proof.Roi11Contrast == 0, proof.FormatEventDetail());
                AssertTrue(proof.ClickElapsedMs is >= 25.0 and < 120.0, proof.FormatEventDetail());
                var formatted = proof.FormatEventDetail();
                var m10 = System.Text.RegularExpressions.Regex.Match(formatted, @"^mode=dark_trough, logicalRow=1, column=2, fields=10, darkTroughFrame=201, firstFrame=(\d+), secondFrame=(\d+), thirdFrame=0, minIoU=1\.0000, changedRois=10, minContrast=165, roi10Contrast=142, roi11Contrast=0, clickElapsedMs=([\d.]+), generation=1$");
                AssertTrue(m10.Success, formatted);
            }
            AssertEqual(0, ReadLogLines(logPath).Count(l => l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S12TestSafetyNoDarkTroughAsync()
    {
        var cards = M3Cards.Shared;
        var beforeCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 250), 12);
        var targetCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 250), 12);
        var beforeEarly = ExtractCardBaseline(cards, beforeCard, 1, wasEarly: false);
        var beforeProbes = beforeCard.BaseProbesFor(12, 1);

        var window = CreateSeqWindow(cards, call => (targetCard, 100 + call, true, 1));
        var dir = Directory.CreateTempSubdirectory("s12-nodark-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await S12InvokeInnerWithSeqWindowAsync(cards, window, NewM3Runtime(cards.Profile), log, beforeProbes, beforeEarly, allowEarlyCapture: true);
            }
            using (capture)
            {
                AssertTrue(!capture.AcceptReason.StartsWith("s12_early_", StringComparison.Ordinal), $"Must not early-accept without dark trough: {capture.AcceptReason}");
                AssertTrue(capture.WaitMilliseconds >= 120, $"Must obey 120ms floor on fallback, got {capture.WaitMilliseconds}");
            }
            AssertEqual(0, ReadLogLines(logPath).Count(l => l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S12TestSafetySequenceGapAsync()
    {
        var cards = M3Cards.Shared;
        var beforeCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 250), 12);
        var darkCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 25), 0);
        var targetCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 250), 12);
        var beforeEarly = ExtractCardBaseline(cards, beforeCard, 1, wasEarly: false);
        var beforeProbes = beforeCard.BaseProbesFor(12, 1);

        var window = CreateSeqWindow(cards, call => call switch
        {
            1 => (darkCard, 101, true, 1),
            2 => (targetCard, 103, true, 1), // jump 101 -> 103 disables S1.2
            _ => (targetCard, 103 + (call - 2), true, 1)
        });
        var dir = Directory.CreateTempSubdirectory("s12-gap-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await S12InvokeInnerWithSeqWindowAsync(cards, window, NewM3Runtime(cards.Profile), log, beforeProbes, beforeEarly, allowEarlyCapture: true);
            }
            using (capture)
            {
                AssertTrue(!capture.AcceptReason.StartsWith("s12_early_", StringComparison.Ordinal), $"Must fall back on seq gap: {capture.AcceptReason}");
                AssertTrue(capture.WaitMilliseconds >= 120);
            }
            AssertEqual(0, ReadLogLines(logPath).Count(l => l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S12TestSafetyGenerationChangeAsync()
    {
        var cards = M3Cards.Shared;
        var beforeCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 250), 12);
        var darkCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 25), 0);
        var targetCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 185), 12);
        var beforeEarly = ExtractCardBaseline(cards, beforeCard, 1, wasEarly: false);
        var beforeProbes = beforeCard.BaseProbesFor(12, 1);

        var window = CreateSeqWindow(cards, call => call switch
        {
            1 => (darkCard, 101, true, 1),
            2 => (targetCard, 102, true, 1),
            _ => (targetCard, 103, true, 2) // generation switches right before 2nd readable frame
        });
        var dir = Directory.CreateTempSubdirectory("s12-gen-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "scan.log");
            TimeoutException thrown;
            using (var log = new ScanController.ScanLog(logPath))
            {
                try
                {
                    using var unexpected = await S12InvokeInnerWithSeqWindowAsync(cards, window, NewM3Runtime(cards.Profile), log, beforeProbes, beforeEarly, allowEarlyCapture: true);
                    throw new InvalidOperationException("Generation change unexpectedly accepted.");
                }
                catch (Exception ex) when (ex is TimeoutException or TargetInvocationException)
                {
                    thrown = UnwrapTimeout(ex);
                }
            }
            AssertEqual("StalePanelException", thrown.GetType().Name);
            AssertEqual(0, ReadLogLines(logPath).Count(l => l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S12TestSafetyTenRoiBoundsAsync()
    {
        var cards = M3Cards.Shared;
        var beforeCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 250), 12);
        var darkCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 25), 0);
        var bad11 = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 185, blank10And11: true, roi10ContrastOverride: 142, roi11ContrastOverride: 40), 10);
        var bad10 = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 185, blank10And11: true, roi10ContrastOverride: 200), 10);
        var beforeEarly = ExtractCardBaseline(cards, beforeCard, 1, wasEarly: false);

        foreach (var (label, card) in new[] { ("roi11_40", bad11), ("roi10_200", bad10) })
        {
            var state = new S12EarlyCaptureState(beforeEarly.Features, 1, cards.Rois);
            using var fDark = WrapBgra(darkCard.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 101);
            using var f1 = WrapBgra(card.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 102);
            using var f2 = WrapBgra(card.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 103);
            AssertTrue(state.ObserveFrame(fDark, 40, 1, false, 0, false).InDarkTrough, label);
            AssertTrue(!state.ObserveFrame(f1, 80, 1, true, 10, false).Triggered, label);
            var t2 = state.ObserveFrame(f2, 100, 1, true, 10, false);
            AssertTrue(!t2.Triggered, $"{label} must refuse early accept, got {t2.Reason}");
        }

        await Task.CompletedTask;
    }

    private static async Task S12TestSafetyOnlyOneChangedRoiAsync()
    {
        var cards = M3Cards.Shared;
        var beforeCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 250), 12);
        var darkCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 25), 0);
        var oneChanged = MakeS12Card(cards, BuildSyntheticPanelBgra(
            cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight,
            seed: 6, bgLuma: 20, strokeLuma: 250,
            copyRoiSeedsFrom: [1], copyFromBg: 20, copyFromStroke: 250,
            copyRois: Enumerable.Range(0, 12).Where(r => r != 7).ToHashSet()), 12);
        var beforeEarly = ExtractCardBaseline(cards, beforeCard, 1, wasEarly: false);
        var beforeProbes = beforeCard.BaseProbesFor(12, 1);

        var window = CreateSeqWindow(cards, call => call switch
        {
            1 => (darkCard, 101, true, 1),
            2 => (oneChanged, 102, true, 1),
            _ => (oneChanged, 102 + (call - 2), true, 1)
        });
        var dir = Directory.CreateTempSubdirectory("s12-onechg-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await S12InvokeInnerWithSeqWindowAsync(cards, window, NewM3Runtime(cards.Profile), log, beforeProbes, beforeEarly, allowEarlyCapture: true);
            }
            using (capture)
            {
                AssertTrue(!capture.AcceptReason.StartsWith("s12_early_", StringComparison.Ordinal), $"Must not early-accept with only 1 changed ROI: {capture.AcceptReason}");
                AssertTrue(capture.WaitMilliseconds >= 120);
            }
            AssertEqual(0, ReadLogLines(logPath).Count(l => l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S12EarlyThenIdenticalMustRoundTripAsync()
    {
        var cards = M3Cards.Shared;
        var priorCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 250), 12);
        var darkCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 25), 0);
        var cell1Mid160 = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 180), 12);
        var cell2Bright233 = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 253), 12);
        var priorEarly = ExtractCardBaseline(cards, priorCard, 1, wasEarly: false);
        var priorProbes = priorCard.BaseProbesFor(12, 1);

        var dir = Directory.CreateTempSubdirectory("s12-ident-").FullName;
        try
        {
            // Step 1: Cell 1 accepted early by S1.2 at contrast ~160.
            var w1 = CreateSeqWindow(cards, call => call switch
            {
                1 => (darkCard, 101, true, 1),
                2 => (cell1Mid160, 102, true, 1),
                _ => (cell1Mid160, 102 + (call - 2), true, 1)
            });
            PanelCapture cell1Capture;
            using (var log1 = new ScanController.ScanLog(Path.Combine(dir, "cell1.log")))
            {
                cell1Capture = await S12InvokeInnerWithSeqWindowAsync(cards, w1, NewM3Runtime(cards.Profile), log1, priorProbes, priorEarly, allowEarlyCapture: true);
            }
            using (cell1Capture)
            {
                AssertEqual("s12_early_12roi", cell1Capture.AcceptReason);
                AssertTrue(cell1Capture.EarlyBaseline is { WasEarlyCaptured: true });

                // Step 2: Cell 2 is IDENTICAL disc brightening from 160 -> 233 (with dark trough).
                var w2 = CreateTargetWindow(cards);
                w2.PanelCardSelector = w => w.SelectedCell != w.TargetCell ? priorCard
                    : w.AttemptElapsedMs < 20 ? darkCard : cell2Bright233;
                var outerLogPath = Path.Combine(dir, "cell2.log");
                PanelCapture cell2Capture;
                using (var log2 = new ScanController.ScanLog(outerLogPath))
                {
                    cell2Capture = await S12InvokeOuterAsync(cards, w2, NewM3Runtime(cards.Profile), log2,
                        cell1Capture.ProbeSignatures, cell1Capture.EarlyBaseline, allowEarlyCapture: true);
                }
                using (cell2Capture)
                {
                    AssertEqual(TargetVerificationKind.IdenticalNeighborRoundTrip, cell2Capture.TargetVerificationKind);
                }
                var lines = ReadLogLines(outerLogPath);
                AssertEqual(1, lines.Count(l => l.Contains(" PANEL_RETURN_CONFIRMED: ", StringComparison.Ordinal)));
                AssertEqual(1, lines.Count(l => l.Contains(" PANEL_FINAL_FRAME_UNCHANGED: ", StringComparison.Ordinal)));
                AssertEqual(0, lines.Count(l => l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED", StringComparison.Ordinal)));
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S12EarlyThenFrozenBrighteningMustRoundTripAsync()
    {
        var cards = M3Cards.Shared;
        var priorCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 250), 12);
        var darkCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 25), 0);
        var cell1Mid160 = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 180), 12);
        var frozenBright233 = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 253), 12);
        var priorEarly = ExtractCardBaseline(cards, priorCard, 1, wasEarly: false);
        var priorProbes = priorCard.BaseProbesFor(12, 1);

        var dir = Directory.CreateTempSubdirectory("s12-frozen-").FullName;
        try
        {
            var w1 = CreateSeqWindow(cards, call => call switch
            {
                1 => (darkCard, 101, true, 1),
                2 => (cell1Mid160, 102, true, 1),
                _ => (cell1Mid160, 102 + (call - 2), true, 1)
            });
            PanelCapture cell1Capture;
            using (var log1 = new ScanController.ScanLog(Path.Combine(dir, "cell1.log")))
            {
                cell1Capture = await S12InvokeInnerWithSeqWindowAsync(cards, w1, NewM3Runtime(cards.Profile), log1, priorProbes, priorEarly, allowEarlyCapture: true);
            }
            using (cell1Capture)
            {
                AssertEqual("s12_early_12roi", cell1Capture.AcceptReason);
                AssertTrue(cell1Capture.EarlyBaseline is { WasEarlyCaptured: true });

                // Cell 2 has NO dark trough: frozen old panel finishes brightening 160 -> 233.
                var w2 = CreateTargetWindow(cards);
                w2.PanelCardSelector = w => w.SelectedCell != w.TargetCell ? priorCard
                    : w.AttemptElapsedMs < 20 ? cell1Mid160 : frozenBright233;
                var innerLogPath = Path.Combine(dir, "cell2-inner.log");
                TimeoutException thrown;
                using (var log2 = new ScanController.ScanLog(innerLogPath))
                {
                    try
                    {
                        using var unexpected = await S12InvokeInnerAsync(cards, w2, NewM3Runtime(cards.Profile), log2,
                            cell1Capture.ProbeSignatures, cell1Capture.EarlyBaseline, allowEarlyCapture: true,
                            expectedSelection: w2.TargetCell, cell: w2.TargetCell);
                        throw new InvalidOperationException("Frozen brightening old panel unexpectedly accepted as ChangedText.");
                    }
                    catch (Exception ex) when (ex is TimeoutException or TargetInvocationException)
                    {
                        thrown = UnwrapTimeout(ex);
                    }
                }
                AssertEqual("StalePanelException", thrown.GetType().Name);
                AssertTrue(ReadGraceElapsed(thrown), "Frozen brightening must run full grace period");
                AssertEqual(0, ReadLogLines(innerLogPath).Count(l => l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED", StringComparison.Ordinal)));
                AssertEqual(1, ReadLogLines(innerLogPath).Count(l => l.Contains(" PANEL_FINAL_FRAME_UNCHANGED: ", StringComparison.Ordinal)));
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S12Early10RoiThenIdenticalMustRoundTripAsync()
    {
        var cards = M3Cards.Shared;
        var priorCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 250), 12);
        var darkCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 25), 0);
        var cell1Ten150 = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 170, blank10And11: true), 10);
        var cell2Ten233 = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 253, blank10And11: true), 10);
        var priorEarly = ExtractCardBaseline(cards, priorCard, 1, wasEarly: false);
        var priorProbes = priorCard.BaseProbesFor(12, 1);

        var dir = Directory.CreateTempSubdirectory("s12-ident10-").FullName;
        try
        {
            var w1 = CreateSeqWindow(cards, call => call switch
            {
                1 => (darkCard, 101, true, 1),
                2 => (cell1Ten150, 102, true, 1),
                _ => (cell1Ten150, 102 + (call - 2), true, 1)
            });
            PanelCapture cell1Capture;
            using (var log1 = new ScanController.ScanLog(Path.Combine(dir, "cell1.log")))
            {
                cell1Capture = await S12InvokeInnerWithSeqWindowAsync(cards, w1, NewM3Runtime(cards.Profile), log1, priorProbes, priorEarly, allowEarlyCapture: true);
            }
            using (cell1Capture)
            {
                AssertEqual("s12_early_10roi", cell1Capture.AcceptReason);
                AssertEqual(10, cell1Capture.VisibleRoiCount);
                AssertTrue(cell1Capture.EarlyBaseline is { WasEarlyCaptured: true });
                AssertTrue(cell1Capture.EarlyCaptureProof is { Fields: 10 });

                var w2 = CreateTargetWindow(cards);
                w2.PanelCardSelector = w => w.SelectedCell != w.TargetCell ? priorCard
                    : w.AttemptElapsedMs < 20 ? darkCard : cell2Ten233;
                var outerLogPath = Path.Combine(dir, "cell2.log");
                PanelCapture cell2Capture;
                using (var log2 = new ScanController.ScanLog(outerLogPath))
                {
                    cell2Capture = await S12InvokeOuterAsync(cards, w2, NewM3Runtime(cards.Profile), log2,
                        cell1Capture.ProbeSignatures, cell1Capture.EarlyBaseline, allowEarlyCapture: true);
                }
                using (cell2Capture)
                {
                    AssertEqual(TargetVerificationKind.IdenticalNeighborRoundTrip, cell2Capture.TargetVerificationKind);
                    AssertTrue(cell2Capture.EarlyCaptureProof is null);
                }
                var lines = ReadLogLines(outerLogPath);
                AssertEqual(1, lines.Count(l => l.Contains(" PANEL_RETURN_CONFIRMED: ", StringComparison.Ordinal)));
                AssertEqual(1, lines.Count(l => l.Contains(" PANEL_FINAL_FRAME_UNCHANGED: ", StringComparison.Ordinal)));
                AssertEqual(0, lines.Count(l => l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED", StringComparison.Ordinal)));
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S12TestMatchingLastQueuedDiscardDropsProofAsync()
    {
        var cards = M3Cards.Shared;
        var priorCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 250), 12);
        var darkCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 25), 0);
        var targetMid = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 185), 12);
        var priorEarly = ExtractCardBaseline(cards, priorCard, 1, wasEarly: false);
        var priorProbes = priorCard.BaseProbesFor(12, 1);
        // Set runtime.LastQueuedPanel to a DIFFERENT array instance matching targetMid so
        // CaptureStablePanelWithRetryAsync triggers matching_last_queued_panel discard after S1.2 early capture.
        var matchingLastQueued = targetMid.BaseProbesFor(12, 1);

        var dir = Directory.CreateTempSubdirectory("s12-p03-").FullName;
        try
        {
            var panelCalls = 0;
            var callsBeforeReturn = 0;
            var window = CreateTargetWindow(cards);
            window.PanelCardSelector = w =>
            {
                if (w.SelectedCell != w.TargetCell)
                {
                    if (callsBeforeReturn == 0) callsBeforeReturn = panelCalls;
                    return priorCard;
                }
                panelCalls++;
                return panelCalls == 1 ? darkCard : targetMid;
            };
            var runtime = NewM3Runtime(cards.Profile);
            runtime.LastQueuedPanel = matchingLastQueued;

            var logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await S12InvokeOuterAsync(cards, window, runtime, log, priorProbes, priorEarly, allowEarlyCapture: true);
            }
            AssertTrue(callsBeforeReturn is >= 2 and < 120, $"Expected inner S1.2 early accept before matching_last_queued_panel discard (<120 frames), got {callsBeforeReturn}");
            using (capture)
            {
                AssertTrue(capture.EarlyCaptureProof is null, "Discarded S1.2 capture must NOT leak EarlyCaptureProof");
                AssertTrue(!capture.AcceptReason.StartsWith("s12_early_", StringComparison.Ordinal),
                    $"Expected fallback accept reason after discard, got {capture.AcceptReason}");
                AssertEqual(TargetVerificationKind.IdenticalNeighborRoundTrip, capture.TargetVerificationKind);
            }
            var lines = ReadLogLines(logPath);
            AssertEqual(0, lines.Count(l => l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED", StringComparison.Ordinal)));
            AssertEqual(1, lines.Count(l => l.Contains("PANEL_RETURN_CONFIRMED", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S12TestSafetyWrongCellSelectionLostAsync()
    {
        var cards = M3Cards.Shared;
        var beforeCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 250), 12);
        var darkCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 25), 0);
        var targetMid = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 185), 12);
        var beforeEarly = ExtractCardBaseline(cards, beforeCard, 1, wasEarly: false);
        var beforeProbes = beforeCard.BaseProbesFor(12, 1);

        var window = CreateSeqWindow(cards, call => call switch
        {
            1 => (darkCard, 101, true, 1),
            2 => (targetMid, 102, true, 1),
            _ => (targetMid, 102 + (call - 2), true, 1)
        });
        // Yellow border stays on wrong tile (1, 3) so SelectedAt returns false!
        window.GridBorderOverride = new SelectionGridCell(1, 3);
        var dir = Directory.CreateTempSubdirectory("s12-wrongsel-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "scan.log");
            TimeoutException thrown;
            using (var log = new ScanController.ScanLog(logPath))
            {
                try
                {
                    using var unexpected = await S12InvokeInnerWithSeqWindowAsync(cards, window, NewM3Runtime(cards.Profile), log, beforeProbes, beforeEarly, allowEarlyCapture: true);
                    throw new InvalidOperationException("Wrong-cell selection unexpectedly accepted.");
                }
                catch (Exception ex) when (ex is TimeoutException or TargetInvocationException)
                {
                    thrown = UnwrapTimeout(ex);
                }
            }
            AssertEqual("StalePanelException", thrown.GetType().Name);
            var selectionLost = (bool)thrown.GetType().GetProperty("SelectionLost", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(thrown)!;
            AssertTrue(selectionLost, "Expected SelectionLost=true");
            AssertEqual(0, ReadLogLines(logPath).Count(l => l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static Task S12TestBenchmarkEarlyPanelContractAsync()
    {
        int CheckCase(string label, List<string> lines, List<DriveDiscExport> exports, int expectedExit, out string output)
        {
            var dir = Directory.CreateTempSubdirectory("s12-bench-").FullName;
            try
            {
                File.WriteAllLines(Path.Combine(dir, "scan.log"), lines);
                ScanCheckpoint.SaveAtomic(Path.Combine(dir, "export.json"), exports);
                var code = RunBenchmarkQuiet(dir, out output);
                AssertTrue(code == expectedExit, $"{label}: expected exit {expectedExit}, got {code}\n{output}");
                return code;
            }
            finally { Directory.Delete(dir, true); }
        }

        var (baseLines, exports) = S22BuildValidTraversal("2.0.1-s12", assertInvariants: false);
        var validLines = new List<string>(baseLines);

        // Pair cell (2, 1) as s12_early_12roi and cell (2, 2) as s12_early_10roi.
        void PatchCellTiming(List<string> target, int row, int col, int visible, string accept)
        {
            var idx = target.FindIndex(l => l.Contains($"CELL_TIMING:", StringComparison.Ordinal)
                && l.Contains($"logicalRow={row},", StringComparison.Ordinal)
                && l.Contains($"col={col}/", StringComparison.Ordinal));
            AssertTrue(idx >= 0, $"missing CELL_TIMING for ({row},{col})");
            var confirmed = $"[2026-12-25T18:50:10.0000000Z] EVENT #888{col} PANEL_EARLY_CAPTURE_CONFIRMED: logicalRow={row}, column={col}, fields={visible}, darkTroughFrame={100 * col}, firstFrame={100 * col + 1}, secondFrame={100 * col + 2}, minIoU=0.9800, changedRois=4, minContrast=165, roi10Contrast={(visible == 12 ? 165 : 142)}, roi11Contrast={(visible == 12 ? 165 : 0)}, clickElapsedMs=95.0, generation=1";
            target.Insert(idx, confirmed);
            target[idx + 1] += $", visibleRois={visible}/12, accept={accept}";
        }

        PatchCellTiming(validLines, 2, 1, 12, "s12_early_12roi");
        PatchCellTiming(validLines, 2, 2, 10, "s12_early_10roi");

        CheckCase("valid-s12", validLines, exports, 0, out var validOut);
        AssertTrue(validOut.Contains("current.early_panel_capture_count=2", StringComparison.Ordinal), validOut);
        AssertTrue(validOut.Contains("current.verified_two_row_scroll_count=4", StringComparison.Ordinal), validOut);

        // Negative 1: same log stamped 2.0.1-s22 or 1.0.54 -> exit 1
        CheckCase("stamp-s22", validLines.Select(l => l.Replace("candidate=2.0.1-s12", "candidate=2.0.1-s22", StringComparison.Ordinal)).ToList(), exports, 1, out _);
        CheckCase("stamp-1.0.54", validLines.Select(l => l.Replace("candidate=2.0.1-s12", "candidate=1.0.54", StringComparison.Ordinal)).ToList(), exports, 1, out _);

        // Negative 2: missing PANEL_EARLY_CAPTURE_CONFIRMED for s12_early_12roi -> exit 1
        var missingConfirmed = validLines.Where(l => !l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED: logicalRow=2, column=1,", StringComparison.Ordinal)).ToList();
        CheckCase("missing-confirmed", missingConfirmed, exports, 1, out _);

        // Negative 3: orphan PANEL_EARLY_CAPTURE_CONFIRMED on normal .54 cell (2, 3) -> exit 1
        var orphan = new List<string>(validLines);
        orphan.Add("[2026-12-25T18:50:11.0000000Z] EVENT #8999 PANEL_EARLY_CAPTURE_CONFIRMED: logicalRow=2, column=3, fields=12, darkTroughFrame=300, firstFrame=301, secondFrame=302, minIoU=0.9800, changedRois=4, minContrast=165, roi10Contrast=165, roi11Contrast=165, clickElapsedMs=95.0, generation=1");
        CheckCase("orphan-confirmed", orphan, exports, 1, out _);

        // Negative 4: tampered fields (firstFrame<=darkTroughFrame, secondFrame<=firstFrame, changedRois=1, minContrast=130)
        CheckCase("bad-firstFrame", validLines.Select(l => l.Replace("firstFrame=101", "firstFrame=100", StringComparison.Ordinal)).ToList(), exports, 1, out _);
        CheckCase("bad-secondFrame", validLines.Select(l => l.Replace("secondFrame=102", "secondFrame=101", StringComparison.Ordinal)).ToList(), exports, 1, out _);
        CheckCase("bad-changedRois", validLines.Select(l => l.Replace("changedRois=4", "changedRois=1", StringComparison.Ordinal)).ToList(), exports, 1, out _);
        CheckCase("bad-minContrast", validLines.Select(l => l.Replace("minContrast=165", "minContrast=130", StringComparison.Ordinal)).ToList(), exports, 1, out _);

        // Negative 5: fields=12 mismatch vs visibleRois=10/12
        CheckCase("bad-fields-mismatch", validLines.Select(l => l.Replace("logicalRow=2, column=2, fields=10,", "logicalRow=2, column=2, fields=12,", StringComparison.Ordinal)).ToList(), exports, 1, out _);

        return Task.CompletedTask;
    }

    private static Task S12TestCaptureCurrentPanelBaselineInsetRectAsync()
    {
        var cards = M3Cards.Shared;
        // Verify exact scan_profiles.json inset geometry precondition: panelChangeProbeRect != detailPanel.
        AssertTrue(cards.ChangeRect != cards.PanelRect, "Expected scan_profiles.json panelChangeProbeRect to be inset from detailPanel");

        var card = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 3, bgLuma: 20, strokeLuma: 250), 12);
        var window = CreateSeqWindow(cards, call => (card, 500 + call, true, 1));
        var (signatures, baseline) = ScanController.CaptureCurrentPanelBaseline(window, cards.PanelRect, cards.ChangeRect, cards.Rois);
        AssertEqual(12, signatures.Length);
        AssertTrue(baseline is not null, "CaptureCurrentPanelBaseline must extract non-null 12-ROI baseline even when panelChangeProbeRect != detailPanel");
        AssertEqual(12, baseline!.Features.Length);
        AssertEqual(1, baseline.Generation);
        AssertTrue(!baseline.WasEarlyCaptured, "Baseline extracted from current panel must have WasEarlyCaptured=false");
        AssertTrue(baseline.Features.All(f => f.Contrast >= 200), "Expected readable contrasts across all 12 ROIs");
        return Task.CompletedTask;
    }

    private static async Task S12TestDirectSwap12RoiPositiveAsync()
    {
        var cards = M3Cards.Shared;
        var beforeCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 185), 12);
        var targetCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 250), 12);
        // Simulate immediately after a dark-trough s12_early_* cell (WasEarlyCaptured=true).
        var beforeEarly = ExtractCardBaseline(cards, beforeCard, 1, wasEarly: true);
        var beforeProbes = beforeCard.BaseProbesFor(12, 1);

        var window = CreateSeqWindow(cards, call => call switch
        {
            1 => (beforeCard, 301, true, 1), // stale pre-swap frame (changed=0) -> rejected
            2 => (beforeCard, 302, true, 1), // stale pre-swap frame (changed=0) -> rejected
            _ => (targetCard, 300 + call, true, 1) // 3+ consecutive changed frames at minC=230
        });
        var dir = Directory.CreateTempSubdirectory("s12-ds12-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await S12InvokeInnerWithSeqWindowAsync(cards, window, NewM3Runtime(cards.Profile), log, beforeProbes, beforeEarly, allowEarlyCapture: true);
            }
            using (capture)
            {
                // Zero-settle check: first delay MUST be poll interval (<= 15ms), NOT 30ms settleDelay!
                AssertTrue(window.Delays.Count > 0 && window.Delays[0] < cards.Profile.PanelSettleDelayMs,
                    $"Expected zero-settle when s12Eligible=true, firstDelay={window.Delays.FirstOrDefault()}ms, settleDelay={cards.Profile.PanelSettleDelayMs}ms");
                AssertEqual("s12_direct_12roi", capture.AcceptReason);
                AssertEqual(12, capture.VisibleRoiCount);
                AssertEqual(TargetVerificationKind.ChangedText, capture.TargetVerificationKind);
                AssertEqual(3, capture.RoiCompleteFrames);
                AssertTrue(capture.WaitMilliseconds < 120, $"Expected direct_swap before 120ms floor, got {capture.WaitMilliseconds}");
                AssertTrue(capture.EarlyBaseline is { WasEarlyCaptured: false, Features.Length: 12 },
                    "DirectSwap MUST reset EarlyBaseline.WasEarlyCaptured=false so next cell must re-anchor via dark trough");
                AssertTrue(capture.EarlyCaptureProof is not null);
                var p = capture.EarlyCaptureProof!;
                AssertEqual("direct_swap", p.Mode);
                AssertEqual(0L, p.DarkTroughFrame);
                AssertTrue(p.FirstFrame >= 303 && p.SecondFrame == p.FirstFrame + 1 && p.ThirdFrame == p.SecondFrame + 1, p.FormatEventDetail());
                AssertTrue(p.MinActiveContrast >= 180 && p.ChangedRois >= 2, p.FormatEventDetail());
                AssertTrue(p.FormatEventDetail().StartsWith("mode=direct_swap, ", StringComparison.Ordinal), p.FormatEventDetail());
            }
            AssertEqual(0, ReadLogLines(logPath).Count(l => l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S12TestDirectSwap10RoiPositiveAsync()
    {
        var cards = M3Cards.Shared;
        var beforeCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 185), 12);
        var tenCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 250, blank10And11: true, roi10ContrastOverride: 142), 10);
        var beforeEarly = ExtractCardBaseline(cards, beforeCard, 1, wasEarly: true);
        var beforeProbes = beforeCard.BaseProbesFor(12, 1);

        var window = CreateSeqWindow(cards, call => (tenCard, 400 + call, true, 1));
        var dir = Directory.CreateTempSubdirectory("s12-ds10-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await S12InvokeInnerWithSeqWindowAsync(cards, window, NewM3Runtime(cards.Profile), log, beforeProbes, beforeEarly, allowEarlyCapture: true);
            }
            using (capture)
            {
                AssertEqual("s12_direct_10roi", capture.AcceptReason);
                AssertEqual(10, capture.VisibleRoiCount);
                AssertTrue(capture.EarlyBaseline is { WasEarlyCaptured: false, Features.Length: 12 },
                    "DirectSwap 10-ROI MUST reset EarlyBaseline.WasEarlyCaptured=false");
                AssertTrue(capture.EarlyCaptureProof is { Mode: "direct_swap", Fields: 10, DarkTroughFrame: 0, Roi10Contrast: 142, Roi11Contrast: 0 });
                var p = capture.EarlyCaptureProof!;
                AssertTrue(p.FirstFrame > 0 && p.SecondFrame == p.FirstFrame + 1 && p.ThirdFrame == p.SecondFrame + 1, p.FormatEventDetail());
            }
            AssertEqual(0, ReadLogLines(logPath).Count(l => l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S12TestDirectSwapNegativeGuardsAsync()
    {
        var cards = M3Cards.Shared;
        var beforeCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 185), 12);
        var dimChanged = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 180), 12); // contrast 160 < 180
        var brightChanged = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 253), 12); // contrast 233 >= 180
        var otherChanged = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 9, bgLuma: 20, strokeLuma: 253), 12); // different strokes -> pairIoU < 0.95
        var identicalBright = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 253), 12); // changed=0 vs beforeCard

        var nonEarlyBaseline = ExtractCardBaseline(cards, beforeCard, 1, wasEarly: false);
        var earlyBaseline = ExtractCardBaseline(cards, beforeCard, 1, wasEarly: true);

        // 1. WasEarlyCaptured=false -> MUST NOT direct-swap even with 3 bright changed frames
        {
            var s = new S12EarlyCaptureState(nonEarlyBaseline.Features, 1, cards.Rois, allowDirectSwap: false);
            using var f1 = WrapBgra(brightChanged.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 101);
            using var f2 = WrapBgra(brightChanged.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 102);
            using var f3 = WrapBgra(brightChanged.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 103);
            AssertTrue(!s.ObserveFrame(f1, 10, 1, true, 12, true).Triggered);
            AssertTrue(!s.ObserveFrame(f2, 20, 1, true, 12, true).Triggered);
            var t3 = s.ObserveFrame(f3, 30, 1, true, 12, true);
            AssertTrue(!t3.Triggered && t3.Reason == "no_dark_trough_observed", t3.Reason);
        }

        // 2. Only 2 changed frames -> MUST wait for 3rd
        {
            var s = new S12EarlyCaptureState(earlyBaseline.Features, 1, cards.Rois, allowDirectSwap: true);
            using var f1 = WrapBgra(brightChanged.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 101);
            using var f2 = WrapBgra(brightChanged.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 102);
            using var f3 = WrapBgra(brightChanged.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 103);
            AssertTrue(!s.ObserveFrame(f1, 10, 1, true, 12, true).Triggered);
            AssertTrue(!s.ObserveFrame(f2, 20, 1, true, 12, true).Triggered);
            var t3 = s.ObserveFrame(f3, 30, 1, true, 12, true);
            AssertTrue(t3.Triggered && t3.IsDirectSwap && t3.FirstFrameSequence == 101 && t3.SecondFrameSequence == 102 && t3.ThirdFrameSequence == 103);
        }

        // 3. minC=160 < 180 -> rejected
        {
            var s = new S12EarlyCaptureState(earlyBaseline.Features, 1, cards.Rois, allowDirectSwap: true);
            using var f1 = WrapBgra(dimChanged.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 101);
            using var f2 = WrapBgra(dimChanged.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 102);
            using var f3 = WrapBgra(dimChanged.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 103);
            AssertTrue(!s.ObserveFrame(f1, 10, 1, true, 12, true).Triggered);
            AssertTrue(!s.ObserveFrame(f2, 20, 1, true, 12, true).Triggered);
            var t3 = s.ObserveFrame(f3, 30, 1, true, 12, true);
            AssertTrue(!t3.Triggered && t3.Reason == "direct_swap_contrast_below_180", t3.Reason);
        }

        // 4. Mid-swap instability (pairIoU < 0.95 on 2nd frame) resets 3-frame counter
        {
            var s = new S12EarlyCaptureState(earlyBaseline.Features, 1, cards.Rois, allowDirectSwap: true);
            using var f1 = WrapBgra(otherChanged.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 101);
            using var f2 = WrapBgra(brightChanged.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 102);
            using var f3 = WrapBgra(brightChanged.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 103);
            using var f4 = WrapBgra(brightChanged.Bgra, M3Cards.PanelWidth, M3Cards.PanelHeight, 104);
            AssertTrue(!s.ObserveFrame(f1, 10, 1, true, 12, true).Triggered);
            AssertTrue(!s.ObserveFrame(f2, 20, 1, true, 12, true).Triggered); // reset at 102
            AssertTrue(!s.ObserveFrame(f3, 30, 1, true, 12, true).Triggered); // only 2nd stable frame
            var t4 = s.ObserveFrame(f4, 40, 1, true, 12, true);
            AssertTrue(t4.Triggered && t4.IsDirectSwap && t4.FirstFrameSequence == 102 && t4.SecondFrameSequence == 103 && t4.ThirdFrameSequence == 104);
        }

        // 5. Identical disc brightening 165 -> 233 (no dark trough) & frozen old panel -> rejected and forced into IdenticalNeighborRoundTrip
        {
            var w = CreateTargetWindow(cards);
            w.PanelCardSelector = win => win.SelectedCell != win.TargetCell ? brightChanged
                : win.AttemptElapsedMs < 15 ? beforeCard : identicalBright;
            var dir = Directory.CreateTempSubdirectory("s12-ds-ident-").FullName;
            try
            {
                var logPath = Path.Combine(dir, "scan.log");
                PanelCapture cap;
                using (var log = new ScanController.ScanLog(logPath))
                {
                    cap = await S12InvokeOuterAsync(cards, w, NewM3Runtime(cards.Profile), log, beforeCard.BaseProbesFor(12, 1), earlyBaseline, allowEarlyCapture: true);
                }
                using (cap)
                {
                    AssertEqual(TargetVerificationKind.IdenticalNeighborRoundTrip, cap.TargetVerificationKind);
                    AssertTrue(cap.EarlyCaptureProof is null);
                }
                var lines = ReadLogLines(logPath);
                AssertEqual(1, lines.Count(l => l.Contains("PANEL_RETURN_CONFIRMED", StringComparison.Ordinal)));
                AssertEqual(1, lines.Count(l => l.Contains("PANEL_FINAL_FRAME_UNCHANGED", StringComparison.Ordinal)));
                AssertEqual(0, lines.Count(l => l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED", StringComparison.Ordinal)));
            }
            finally { Directory.Delete(dir, true); }
        }
    }

    private static Task S12TestBenchmarkDirectSwapContractAsync()
    {
        int CheckCase(string label, List<string> lines, List<DriveDiscExport> exports, int expectedExit, out string output)
        {
            var dir = Directory.CreateTempSubdirectory("s12-bench-ds-").FullName;
            try
            {
                File.WriteAllLines(Path.Combine(dir, "scan.log"), lines);
                ScanCheckpoint.SaveAtomic(Path.Combine(dir, "export.json"), exports);
                var code = RunBenchmarkQuiet(dir, out output);
                AssertTrue(code == expectedExit, $"{label}: expected exit {expectedExit}, got {code}\n{output}");
                return code;
            }
            finally { Directory.Delete(dir, true); }
        }

        var (baseLines, exports) = S22BuildValidTraversal("2.0.1-s12", assertInvariants: false);
        var validLines = new List<string>(baseLines);

        void AddProof(int row, int col, string mode, int visible, string accept, long dark, long f1, long f2, long f3, int minC)
        {
            var idx = validLines.FindIndex(l => l.Contains("CELL_TIMING:", StringComparison.Ordinal)
                && l.Contains($"logicalRow={row},", StringComparison.Ordinal)
                && l.Contains($"col={col}/", StringComparison.Ordinal));
            AssertTrue(idx >= 0, $"missing CELL_TIMING for ({row},{col})");
            var confirmed = $"[2026-12-25T18:50:10.0000000Z] EVENT #900{col} PANEL_EARLY_CAPTURE_CONFIRMED: mode={mode}, logicalRow={row}, column={col}, fields={visible}, darkTroughFrame={dark}, firstFrame={f1}, secondFrame={f2}, thirdFrame={f3}, minIoU=0.9800, changedRois=4, minContrast={minC}, roi10Contrast={(visible == 12 ? minC : 142)}, roi11Contrast={(visible == 12 ? minC : 0)}, clickElapsedMs=72.0, generation=1";
            validLines.Insert(idx, confirmed);
            validLines[idx + 1] += $", visibleRois={visible}/12, accept={accept}";
        }

        AddProof(2, 1, "dark_trough", 12, "s12_early_12roi", 100, 101, 102, 0, 165);
        AddProof(2, 2, "direct_swap", 12, "s12_direct_12roi", 0, 201, 202, 203, 233);
        AddProof(2, 3, "direct_swap", 10, "s12_direct_10roi", 0, 301, 302, 303, 220);

        CheckCase("valid-ds", validLines, exports, 0, out var validOut);
        AssertTrue(validOut.Contains("current.early_panel_capture_count=3", StringComparison.Ordinal), validOut);
        AssertTrue(validOut.Contains("current.early_panel_direct_swap_count=2", StringComparison.Ordinal), validOut);

        // Formal 2.0.1 stamp must satisfy the exact same EarlyPanel + VerifiedTwoRow + DirectSwap contract.
        CheckCase("valid-formal-2.0.1", validLines.Select(l => l.Replace("candidate=2.0.1-s12", "candidate=2.0.1", StringComparison.Ordinal)).ToList(), exports, 0, out var formalOut);
        AssertTrue(formalOut.Contains("current.early_panel_capture_count=3", StringComparison.Ordinal), formalOut);
        AssertTrue(formalOut.Contains("current.early_panel_direct_swap_count=2", StringComparison.Ordinal), formalOut);
        CheckCase("formal-2.0.1-minContrast-170", validLines.Select(l => l.Replace("candidate=2.0.1-s12", "candidate=2.0.1", StringComparison.Ordinal).Replace("minContrast=233", "minContrast=170", StringComparison.Ordinal)).ToList(), exports, 1, out _);
        CheckCase("formal-2.0.1-missing-confirmed", validLines.Where(l => !l.Contains("PANEL_EARLY_CAPTURE_CONFIRMED: mode=direct_swap, logicalRow=2, column=2,", StringComparison.Ordinal)).Select(l => l.Replace("candidate=2.0.1-s12", "candidate=2.0.1", StringComparison.Ordinal)).ToList(), exports, 1, out _);

        // Tamperings: all MUST exit 1
        CheckCase("ds-minContrast-170", validLines.Select(l => l.Replace("minContrast=233", "minContrast=170", StringComparison.Ordinal)).ToList(), exports, 1, out _);
        CheckCase("ds-thirdFrame-bad", validLines.Select(l => l.Replace("thirdFrame=203", "thirdFrame=202", StringComparison.Ordinal)).ToList(), exports, 1, out _);
        CheckCase("ds-darkFrame-nonzero", validLines.Select(l => l.Replace("darkTroughFrame=0, firstFrame=201", "darkTroughFrame=199, firstFrame=201", StringComparison.Ordinal)).ToList(), exports, 1, out _);
        CheckCase("ds-pair-mismatch", validLines.Select(l => l.Replace("accept=s12_direct_12roi", "accept=s12_early_12roi", StringComparison.Ordinal)).ToList(), exports, 1, out _);
        CheckCase("ds-under-s22", validLines.Select(l => l.Replace("candidate=2.0.1-s12", "candidate=2.0.1-s22", StringComparison.Ordinal)).ToList(), exports, 1, out _);
        CheckCase("ds-unknown-mode", validLines.Select(l => l.Replace("mode=direct_swap, logicalRow=2, column=2", "mode=bogus, logicalRow=2, column=2", StringComparison.Ordinal)).ToList(), exports, 1, out _);
        CheckCase("dt-thirdFrame-nonzero", validLines.Select(l => l.Replace("mode=dark_trough, logicalRow=2, column=1, fields=12, darkTroughFrame=100, firstFrame=101, secondFrame=102, thirdFrame=0,", "mode=dark_trough, logicalRow=2, column=1, fields=12, darkTroughFrame=100, firstFrame=101, secondFrame=102, thirdFrame=99,", StringComparison.Ordinal)).ToList(), exports, 1, out _);

        return Task.CompletedTask;
    }

    private static Task S12TestPanelContextSkipsDimEarlyCaptureWitnessAsync()
    {
        var cards = M3Cards.Shared;
        PanelCapture MakeCap(int luma, bool wasEarly)
        {
            var samples = Enumerable.Repeat(luma, 32).ToArray();
            var probes = Enumerable.Range(0, 12).Select(_ => new ImageSignature(0, samples, false, null, 1)).ToArray();
            var baseline = new S12EarlyBaseline(new S12RoiStrokeFeatures[12], 1, wasEarly);
            var bmp = new Bitmap(1, 1);
            return new PanelCapture(
                bmp, 12, 50, false, probes, 3,
                20, 20, 20, 30, 30, "panel", "test",
                1, 1, 1, 1, 1, 1, 120, 2, 1, "test",
                wasEarly ? "s12_early_10roi" : "changed_stable_full_roi",
                PanelAcceptMode.Safe, PostScrollPanelAcceptMode.Safe, PanelFloorMode.Static,
                120, 120, 120, "test", 0, 0, 2, 2, 2, TargetVerificationKind.ChangedText, "ready")
            {
                Generation = 1,
                EarlyBaseline = baseline
            };
        }

        var runtime = NewM3Runtime(cards.Profile);
        var logDir = Directory.CreateTempSubdirectory("s12-ctx-").FullName;
        try
        {
            using var log = new ScanController.ScanLog(Path.Combine(logDir, "scan.log"));
            var col1 = new ScanController.PanelLocation(new Point(100, 100), new SelectionGridCell(1, 1));
            var col2 = new ScanController.PanelLocation(new Point(200, 100), new SelectionGridCell(1, 2));
            var col3 = new ScanController.PanelLocation(new Point(300, 100), new SelectionGridCell(1, 3));

            using var fullDistinct = MakeCap(40, wasEarly: false);
            using var dimEarlyDistinct = MakeCap(174, wasEarly: true);
            using var fullSame = MakeCap(233, wasEarly: false);
            using var current = MakeCap(233, wasEarly: false);

            // Case A: col1=fullBrightDistinct, col2=dimEarlyDistinct(skipped), col3=fullBrightSameAsCurrent
            // FindWitness(current, fallback: col3) MUST pick col1 with col1's snapshot.
            var ctxA = new ScanController.PanelContext(new SequenceM3Window(cards, _ => (cards.Baseline12, 1, true, 1)),
                cards.Profile, cards.PanelRect, cards.Rois, cards.StatOffset, cards.ChangeRect, runtime, log);
            ctxA.Remember(col1, fullDistinct);
            ctxA.Remember(col2, dimEarlyDistinct);
            ctxA.Remember(col3, fullSame);
            var (witA, snapA) = ctxA.FindWitness(current, col3);
            AssertEqual(col1, witA);
            AssertTrue(snapA is not null, "Expected non-null snapshot from full-bright col1");

            // Case B: col1=fullBrightSameAsCurrent, col2=dimEarlyDistinct(skipped)
            // FindWitness(current, fallback: col2) MUST return (col2, Snapshot: null).
            var ctxB = new ScanController.PanelContext(new SequenceM3Window(cards, _ => (cards.Baseline12, 1, true, 1)),
                cards.Profile, cards.PanelRect, cards.Rois, cards.StatOffset, cards.ChangeRect, runtime, log);
            ctxB.Remember(col1, fullSame);
            ctxB.Remember(col2, dimEarlyDistinct);
            var (witB, snapB) = ctxB.FindWitness(current, col2);
            AssertEqual(col2, witB);
            AssertTrue(snapB is null, "Dim early capture col2 must NOT be stored as a strict witness snapshot");
        }
        finally { Directory.Delete(logDir, true); }

        return Task.CompletedTask;
    }

    private static async Task S31DarkTroughNoFalseBlankRetryAsync()
    {
        var cards = M3Cards.Shared;
        // Simulate prior dark-trough early capture (dim baseline) -> 32ms brightness jump (sawPanelChange=true)
        // -> 63ms normal dark trough (all black) -> fade-in readable at 85ms & 100ms.
        var dimBefore = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 150), 12);
        var brightenSame = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 245), 12);
        var blackCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 0, strokeLuma: 0), 0);
        var targetMid = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 185), 12);
        var beforeEarly = ExtractCardBaseline(cards, dimBefore, 1, wasEarly: true);
        var beforeProbes = dimBefore.BaseProbesFor(12, 1);

        SequenceM3Window? winRef = null;
        winRef = CreateSeqWindow(cards, call =>
        {
            switch (call)
            {
                case 1:
                    winRef!.AdvanceMs(31);
                    return (brightenSame, 501, true, 1); // brightness change sets sawPanelChange=true at ~32ms
                case 2:
                    winRef!.AdvanceMs(30);
                    return (blackCard, 502, true, 1);    // normal dark trough at ~63ms (<120ms)
                case 3:
                    winRef!.AdvanceMs(20);
                    return (targetMid, 503, true, 1);    // readable fade-in at ~84ms
                default:
                    winRef!.AdvanceMs(15);
                    return (targetMid, 500 + call, true, 1);
            }
        });
        var runtime = NewM3Runtime(cards.Profile);
        var dir = Directory.CreateTempSubdirectory("s31-trough-ok-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await S12InvokeInnerWithSeqWindowAsync(cards, winRef, runtime, log, beforeProbes, beforeEarly, allowEarlyCapture: true);
            }
            using (capture)
            {
                AssertEqual("s12_early_12roi", capture.AcceptReason);
                AssertTrue(!capture.SawBlank, "Normal dark trough (<120ms) must NOT set SawBlank=true");
                AssertEqual(ScanPace.Normal, runtime.Pacing.Pace);
            }
            var lines = ReadLogLines(logPath);
            AssertEqual(0, lines.Count(l => l.Contains("PANEL_BLANK_RETRY", StringComparison.Ordinal)));
            AssertEqual(0, lines.Count(l => l.Contains("SCAN_PACING", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S31DarkTroughExpiredBlankTriggersRetryAsync()
    {
        var cards = M3Cards.Shared;
        var beforeCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 150), 12);
        var blackCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 0, strokeLuma: 0), 0);
        var targetBright = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 250), 12);
        var beforeEarly = ExtractCardBaseline(cards, beforeCard, 1, wasEarly: true);
        var beforeProbes = beforeCard.BaseProbesFor(12, 1);

        SequenceM3Window? winRef = null;
        winRef = CreateSeqWindow(cards, call =>
        {
            switch (call)
            {
                case 1:
                    winRef!.AdvanceMs(62);
                    return (blackCard, 601, true, 1);    // dark trough at ~63ms
                case 2:
                    winRef!.AdvanceMs(62);
                    return (blackCard, 602, true, 1);    // still black at ~126ms (>=120ms -> MUST report blank retry & degrade!)
                default:
                    winRef!.AdvanceMs(15);
                    return (targetBright, 600 + call, true, 1);
            }
        });
        var runtime = NewM3Runtime(cards.Profile);
        var dir = Directory.CreateTempSubdirectory("s31-trough-exp-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await S12InvokeInnerWithSeqWindowAsync(cards, winRef, runtime, log, beforeProbes, beforeEarly, allowEarlyCapture: true);
            }
            using (capture)
            {
                AssertTrue(capture.SawBlank, "Persistent blank >=120ms must set SawBlank=true");
                AssertTrue(!capture.AcceptReason.StartsWith("s12_early_", StringComparison.Ordinal),
                    $"Must fall back after expired blank, got {capture.AcceptReason}");
                AssertTrue(runtime.Pacing.Pace != ScanPace.Normal, $"Expected degraded pace, got {runtime.Pacing.Pace}");
            }
            var lines = ReadLogLines(logPath);
            AssertEqual(1, lines.Count(l => l.Contains("PANEL_BLANK_RETRY", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task S31PostTroughBlankTriggersRetryAsync()
    {
        var cards = M3Cards.Shared;
        var beforeCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 1, bgLuma: 20, strokeLuma: 150), 12);
        var blackCard = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 0, strokeLuma: 0), 0);
        var targetMid = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 185), 12);
        var targetBright = MakeS12Card(cards, BuildSyntheticPanelBgra(cards.Rois, M3Cards.PanelWidth, M3Cards.PanelHeight, seed: 6, bgLuma: 20, strokeLuma: 250), 12);
        var beforeEarly = ExtractCardBaseline(cards, beforeCard, 1, wasEarly: true);
        var beforeProbes = beforeCard.BaseProbesFor(12, 1);

        SequenceM3Window? winRef = null;
        winRef = CreateSeqWindow(cards, call =>
        {
            switch (call)
            {
                case 1:
                    winRef!.AdvanceMs(45);
                    return (blackCard, 701, true, 1);    // dark trough at ~46ms
                case 2:
                    winRef!.AdvanceMs(20);
                    return (targetMid, 702, true, 1);    // fades in at ~67ms -> sets _exitedDarkTrough=true
                case 3:
                    winRef!.AdvanceMs(20);
                    return (blackCard, 703, true, 1);    // unexpected post-trough blackout at ~88ms (<120ms, MUST trigger retry!)
                default:
                    winRef!.AdvanceMs(15);
                    return (targetBright, 700 + call, true, 1);
            }
        });
        var runtime = NewM3Runtime(cards.Profile);
        var dir = Directory.CreateTempSubdirectory("s31-trough-post-").FullName;
        try
        {
            var logPath = Path.Combine(dir, "scan.log");
            PanelCapture capture;
            using (var log = new ScanController.ScanLog(logPath))
            {
                capture = await S12InvokeInnerWithSeqWindowAsync(cards, winRef, runtime, log, beforeProbes, beforeEarly, allowEarlyCapture: true);
            }
            using (capture)
            {
                AssertTrue(capture.SawBlank, "Post-trough blackout must set SawBlank=true");
                AssertTrue(!capture.AcceptReason.StartsWith("s12_early_", StringComparison.Ordinal),
                    $"Must fall back on post-trough blackout, got {capture.AcceptReason}");
                if (!capture.SlowReported)
                {
                    runtime.Pacing.Observe(capture.WaitMilliseconds, capture.ChangeMilliseconds, false, capture.SawBlank);
                }
                AssertTrue(runtime.Pacing.Pace != ScanPace.Normal, $"Expected degraded pace, got {runtime.Pacing.Pace}");
            }
            var lines = ReadLogLines(logPath);
            AssertEqual(1, lines.Count(l => l.Contains("PANEL_BLANK_RETRY", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static Task S31EnvironmentGateGuardsAsync()
    {
        bool Check(
            bool fastModeActive = true,
            bool dxgiActive = true,
            string? frameBackend = "dxgi-raw",
            int clientWidth = 1920,
            int clientHeight = 1080,
            int dpi = 96,
            string? visualProfileId = Speed201EnvironmentGate.VerifiedVisualProfileId,
            bool shiftedVisualEnvironment = false,
            bool profileForceSafePanel = false,
            bool panelProbeForceSafe = false,
            bool fastOcrDisabledByHealth = false) =>
            Speed201EnvironmentGate.IsEligible(
                fastModeActive, dxgiActive, frameBackend, clientWidth, clientHeight, dpi,
                visualProfileId, shiftedVisualEnvironment, profileForceSafePanel,
                panelProbeForceSafe, fastOcrDisabledByHealth);

        AssertTrue(Check(), "verified local 1920x1080 DPI 96 dxgi-raw fast neutral healthy must pass");

        var negatives = new (string Label, bool Allowed)[]
        {
            ("fastModeActive=false", Check(fastModeActive: false)),
            ("dxgiActive=false", Check(dxgiActive: false)),
            ("frameBackend=dxgi-bitmap", Check(frameBackend: "dxgi-bitmap")),
            ("clientWidth=1600", Check(clientWidth: 1600)),
            ("clientHeight=900", Check(clientHeight: 900)),
            ("dpi=120", Check(dpi: 120)),
            ("visualProfileId=cloud", Check(visualProfileId: "cloud-1920x1080-current")),
            ("shiftedVisualEnvironment=true", Check(shiftedVisualEnvironment: true)),
            ("profileForceSafePanel=true", Check(profileForceSafePanel: true)),
            ("panelProbeForceSafe=true", Check(panelProbeForceSafe: true)),
            ("fastOcrDisabledByHealth=true", Check(fastOcrDisabledByHealth: true))
        };

        var goodFeatures = new S12RoiStrokeFeatures[12];
        var goodBaseline = new S12EarlyBaseline(goodFeatures, 1, false);
        var rois = M3Cards.Shared.Rois;
        var anchorRow3 = new SelectionAnchorObservation(SelectionAnchorVerdict.Unique, 3, 9, 100, 92, [], 0);
        var thumbFound = new ScanController.ScrollbarThumbProbe(true, 100, 200, 100, 150, IsNewFrame: true, FrameSequence: 1000);

        foreach (var (label, allowed) in negatives)
        {
            AssertTrue(!allowed, $"Speed201EnvironmentGate must reject {label}");
            AssertTrue(!PanelEarlyCapture201.CanEnableEarlyCapture(
                false, false, false, false, false, true, true, ScanPace.Normal,
                12, 12, goodBaseline, 1, false, environmentEligible: allowed),
                $"CanEnableEarlyCapture must block {label}");
            AssertTrue(!FixedTwoRowScrollPolicy.CanRequestTwoRows(
                true, true, false, true, ScanPace.Normal, 6, 10, anchorRow3, thumbFound, 6.0, 224,
                environmentEligible: allowed),
                $"CanRequestTwoRows must block {label}");
        }

        // Also assert positive runtime helper wiring via ScanRuntimeState.IsSpeed201EnvironmentEligible.
        var cards = M3Cards.Shared;
        var window = CreateSeqWindow(cards, _ => (cards.Baseline12, 1, true, 1));
        var runtime = NewM3Runtime(cards.Profile);
        AssertTrue(runtime.IsSpeed201EnvironmentEligible(window), "verified ScanRuntimeState must be eligible");
        runtime.FastModeActive = false;
        AssertTrue(!runtime.IsSpeed201EnvironmentEligible(window), "FastModeActive=false must block");
        runtime.FastModeActive = true;
        runtime.ShiftedVisualEnvironment = true;
        AssertTrue(!runtime.IsSpeed201EnvironmentEligible(window), "ShiftedVisualEnvironment=true must block");
        runtime.ShiftedVisualEnvironment = false;
        runtime.VisualProfileId = "cloud-1920x1080-current";
        AssertTrue(!runtime.IsSpeed201EnvironmentEligible(window), "non-local visualProfileId must block");
        return Task.CompletedTask;
    }

    private static Task S31ProfileHealthSubtractsAcquireWaitAsync()
    {
        var cards = M3Cards.Shared;
        var method = typeof(ScanController).GetMethod("ObserveAcceptedPanel", BindingFlags.Static | BindingFlags.NonPublic)!;
        PanelCapture MakeTimedCap(double captureMs, double acquireMs, double waitMs = 150.0)
        {
            return new PanelCapture(
                new Bitmap(1, 1), 12, waitMs, false, [], 6,
                30, 30, 60, 80, 80, "text-core", "test",
                captureMs, 3, 1, 140, 0.5, 1, 120, 2, 1, "test",
                "s12_early_12roi", PanelAcceptMode.Safe, PostScrollPanelAcceptMode.Safe, PanelFloorMode.Static,
                120, 120, 120, "test", 0, 0, 2, 2, 2, TargetVerificationKind.ChangedText, "ready")
            {
                Generation = 1,
                AcquireMs = acquireMs
            };
        }

        var dir = Directory.CreateTempSubdirectory("s31-health-").FullName;
        try
        {
            // Case 1: 60fps DXGI raw (captureMs=135, acquireMs=120 -> effective 15ms <= 90ms) -> PROFILE_HEALTH_OK, ForceSafePanel=false
            var okRuntime = NewM3Runtime(cards.Profile);
            var okLogPath = Path.Combine(dir, "ok.log");
            using (var log = new ScanController.ScanLog(okLogPath))
            {
                for (var i = 0; i < 12; i++)
                {
                    using var cap = MakeTimedCap(captureMs: 135.0, acquireMs: 120.0);
                    method.Invoke(null, [okRuntime, cap, log, false]);
                }
            }
            AssertTrue(!okRuntime.ProfileHealth.ForceSafePanel, "DXGI VSync acquire wait must NOT trigger ForceSafePanel");
            var okLines = ReadLogLines(okLogPath);
            AssertEqual(0, okLines.Count(l => l.Contains("PROFILE_HEALTH_DEGRADED", StringComparison.Ordinal)));
            AssertEqual(1, okLines.Count(l => l.Contains("PROFILE_HEALTH_OK source=panel_capture", StringComparison.Ordinal)));
            AssertTrue(okLines.Any(l => l.Contains("captureAvgMs=15.0", StringComparison.Ordinal)), string.Join("\n", okLines));

            // Case 2: Real stall / GDI (captureMs=135, acquireMs=0 -> effective 135ms > 90ms) -> PROFILE_HEALTH_DEGRADED, ForceSafePanel=true, blocks early & 2-row
            var badRuntime = NewM3Runtime(cards.Profile);
            var badLogPath = Path.Combine(dir, "bad.log");
            using (var log = new ScanController.ScanLog(badLogPath))
            {
                for (var i = 0; i < 12; i++)
                {
                    using var cap = MakeTimedCap(captureMs: 135.0, acquireMs: 0.0);
                    method.Invoke(null, [badRuntime, cap, log, false]);
                }
            }
            AssertTrue(badRuntime.ProfileHealth.ForceSafePanel, "Real >90ms capture stall must trigger ForceSafePanel");
            var window = CreateSeqWindow(cards, _ => (cards.Baseline12, 1, true, 1));
            AssertTrue(!badRuntime.IsSpeed201EnvironmentEligible(window), "ForceSafePanel must disable Speed201EnvironmentGate");
            var badLines = ReadLogLines(badLogPath);
            AssertEqual(1, badLines.Count(l => l.Contains("PROFILE_HEALTH_DEGRADED source=panel_capture", StringComparison.Ordinal)));
        }
        finally { Directory.Delete(dir, true); }

        return Task.CompletedTask;
    }
}
