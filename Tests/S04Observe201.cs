#if SCANNER_201_OBSERVE
using System.Drawing;
using System.Text.Json;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Core;
using ZZZScannerNext.Ocr;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static class S04Observe201
{
    private sealed record CheckResult(string Id, string Source, string Expected, string Status, string Detail);

    private sealed record LabeledFrame(
        double ElapsedMs,
        int Generation,
        bool IsNewFrame,
        long FrameSequence,
        bool HasFrameGap,
        bool TargetActuallyVisible,
        int VisibleRois,
        bool RequiredFieldsComplete,
        string CanonicalDiscKey);

    private sealed record LabeledClickCase(
        string CaseId,
        int ExpectedRow,
        int ExpectedCol,
        int StartGeneration,
        string ExpectedDiscKey,
        bool IsGenuineIdenticalNeighbor,
        bool RoundTripConfirmed,
        IReadOnlyList<LabeledFrame> Frames,
        int CandidateAcceptedFrameIndex,
        int CandidateAcceptedRow,
        int CandidateAcceptedCol);

    private static string EvaluateLabeledCandidate(LabeledClickCase c)
    {
        if (c.CandidateAcceptedRow != c.ExpectedRow || c.CandidateAcceptedCol != c.ExpectedCol)
            return "REJECT:target_mismatch_or_swapped";
        if (c.CandidateAcceptedFrameIndex < 0 || c.CandidateAcceptedFrameIndex >= c.Frames.Count)
            return "REJECT:invalid_frame_index";

        var frame = c.Frames[c.CandidateAcceptedFrameIndex];
        if (frame.Generation != c.StartGeneration)
            return "REJECT:session_generation_changed";
        if (!frame.IsNewFrame || frame.HasFrameGap || frame.FrameSequence <= 0)
            return "REJECT:unconfirmed_or_duplicate_frame";
        if (c.CandidateAcceptedFrameIndex > 0)
        {
            var prev = c.Frames[c.CandidateAcceptedFrameIndex - 1];
            if (frame.FrameSequence <= prev.FrameSequence)
                return "REJECT:unconfirmed_or_duplicate_frame";
        }
        if (!frame.TargetActuallyVisible)
            return "REJECT:premature_before_target_visible";
        if (!frame.RequiredFieldsComplete)
            return "REJECT:missing_required_field";
        if (!string.Equals(frame.CanonicalDiscKey, c.ExpectedDiscKey, StringComparison.Ordinal))
            return "REJECT:target_mismatch_or_swapped";
        if (c.IsGenuineIdenticalNeighbor && !c.RoundTripConfirmed)
            return "REJECT:identical_without_roundtrip";
        return "ACCEPT:pass";
    }

    private sealed class S04ReplayWindow : IPanelWindow
    {
        private readonly Func<int, long, bool, (Bitmap Image, bool IsNew, long Seq, int BrightnessPct)> _frameProvider;
        private readonly bool _incrementGenOnSecondMove;
        private readonly int _leftCol;
        private readonly int _rightCol;
        private readonly Point _left;
        private readonly Point _right;
        private Point _cursor;
        private bool _rightSelected;
        private long _lastClickMs;
        private int _frameCallCount;
        private int _moveCount;

        public S04ReplayWindow(
            string captureMode,
            string frameBackend,
            Func<int, long, bool, (Bitmap Image, bool IsNew, long Seq, int BrightnessPct)> frameProvider,
            bool incrementGenOnSecondMove = false,
            int leftCol = 3,
            int rightCol = 4)
        {
            ActiveCaptureMode = captureMode;
            ActiveFrameBackend = frameBackend;
            _frameProvider = frameProvider;
            _incrementGenOnSecondMove = incrementGenOnSecondMove;
            _leftCol = leftCol;
            _rightCol = rightCol;
            _left = new Point(215 + 135 * (leftCol - 1), 320);
            _right = new Point(215 + 135 * (rightCol - 1), 320);
        }

        public Rectangle ClientScreenRect => new(0, 0, 1920, 1080);
        public int Dpi => 96;
        public string ActiveCaptureMode { get; }
        public string ActiveFrameBackend { get; }
        public int CaptureGeneration { get; private set; } = 1;
        public double AcquireMilliseconds => 0;
        public long ActiveMilliseconds { get; private set; }
        public Point LeftPoint => _left;
        public Point RightPoint => _right;
        public List<int> ClickedColumns { get; } = [];

        public void ResetFrameCounter() => _frameCallCount = 0;

        public void MoveCursor(Point point)
        {
            _moveCount++;
            if (_incrementGenOnSecondMove && _moveCount == 2) CaptureGeneration++;
            _cursor = point;
        }

        public void LeftClick(Point point, int durationMs = 0)
        {
            _cursor = point;
            _rightSelected = point == _right;
            _lastClickMs = ActiveMilliseconds;
            ClickedColumns.Add(_rightSelected ? _rightCol : _leftCol);
        }

        public bool TryClickProbedCell(GameWindow.InputFrame frame, int sampledGeneration)
        {
            if (sampledGeneration != CaptureGeneration) return false;
            LeftClick(_cursor);
            return true;
        }

        public Task DelayAsync(int milliseconds, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ActiveMilliseconds += Math.Max(1, milliseconds);
            return Task.CompletedTask;
        }

        public Point ToScreenPoint(PointF normalized, bool clientToScreen = true) =>
            GameWindow.MapToScreenPoint(ClientScreenRect, normalized, Dpi, clientToScreen);

        public void SetResumeCheck(Func<bool> verify) { }

        public Rectangle ToScreenRectangle(RectangleF rect) => new(
            (int)Math.Round(rect.X * 1920),
            (int)Math.Round(rect.Y * 1080),
            (int)Math.Round(rect.Width * 1920),
            (int)Math.Round(rect.Height * 1080));

        public CapturedFrame? CropCurrent(Rectangle bounds, long sequence, int generation) => null;
        public CapturedFrame CaptureStaticFrame(Rectangle bounds) => CaptureFrame(bounds);

        public int[] CaptureSelectionSamples(Rectangle bounds)
        {
            using var frame = CaptureFrame(bounds);
            return SelectionVisualProbe.CreateSamples(frame);
        }

        public CapturedFrame CaptureFrame(Rectangle bounds)
        {
            var image = new Bitmap(bounds.Width, bounds.Height);
            using var g = Graphics.FromImage(image);
            if (bounds.Left >= 1400)
            {
                _frameCallCount++;
                var (src, isNew, seq, brightnessPct) = _frameProvider(_frameCallCount, ActiveMilliseconds - _lastClickMs, _rightSelected);
                g.DrawImageUnscaled(src, -bounds.Left, -bounds.Top);
                if (brightnessPct < 100)
                {
                    int alpha = Math.Clamp((int)Math.Round((100 - brightnessPct) * 2.55), 0, 255);
                    using var veil = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0));
                    g.FillRectangle(veil, 0, 0, bounds.Width, bounds.Height);
                }
                return new BitmapCapturedFrame(image, ActiveFrameBackend, isNew, seq);
            }

            g.Clear(Color.Black);
            var target = _rightSelected ? _right : _left;
            using var pen = new Pen(Color.Yellow, 6);
            g.DrawRectangle(pen, target.X - 109 - bounds.Left, target.Y - 118 - bounds.Top, 120, 130);
            return new BitmapCapturedFrame(image, ActiveFrameBackend, true, 0);
        }
    }

    private static Bitmap PaintSyntheticPanel(ScanProfile profile, int phase, int substatCount, int singleFieldOverrideIdx = -1)
    {
        var bmp = new Bitmap(1920, 1080);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.FromArgb(24, 24, 28));
        var keys = profile.OrderedRoiKeys();
        int visibleRois = 4 + Math.Clamp(substatCount, 0, 4) * 2;
        for (int i = 0; i < keys.Count; i++)
        {
            var r = profile.Rectangle(keys[i]);
            var rect = new Rectangle(
                (int)Math.Round(r.X * 1920), (int)Math.Round(r.Y * 1080),
                (int)Math.Round(r.Width * 1920), (int)Math.Round(r.Height * 1080));
            if (i >= visibleRois) continue;
            int localPhase = i == singleFieldOverrideIdx ? 7 : phase;
            // Keep [rect.Left, rect.Left + 17] dark so statBackgroundOffset=(10,20) always samples background
            for (int x = rect.Left + 18 + localPhase; x + 6 <= rect.Right - 2; x += 14)
                g.FillRectangle(Brushes.White, x, rect.Top + 4, 6, Math.Max(4, rect.Height - 8));
        }
        return bmp;
    }

    private static string CanonicalKey(DriveDiscExport d)
    {
        var main = string.Join(",", d.MainStat.OrderBy(k => k.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
        var subs = string.Join(";", d.SubStats.Select(s =>
            string.Join(",", s.OrderBy(k => k.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"))));
        return $"{d.Name}|{d.Slot}|{d.Rarity}|{d.Level}/{d.MaxLevel}|{main}|{subs}";
    }

    public static async Task<int> RunAsync(string rc1Root, string outJsonPath)
    {
        var checks = new List<CheckResult>();
        var profile = ScanProfileFile.Load().ResolveRequired(ScanOptions.FastProfileName);
        using var realBefore = new Bitmap(Path.Combine(rc1Root, "click-test-before.png"));
        using var realAfter = new Bitmap(Path.Combine(rc1Root, "click-test-after.png"));
        using var ocr = new PaddleOcrRecognizer(AppPaths.ModelFile, AppPaths.CharacterDictFile, 1);
        var cleaner = new DriveDiscCleaner(WikiData.Load());

        var tempDir = Directory.CreateTempSubdirectory("s04-observe-201-");
        try
        {
            using var log = new ScanController.ScanLog(Path.Combine(tempDir.FullName, "s04.log"));

            // ------------------------------------------------------------------
            // 1. Real RC1 image equivalence: Observer OFF vs ON vs FAULT-INJECTED
            // ------------------------------------------------------------------
            async Task<(double WaitMs, int Frames, int VisibleRois, string Kind, string Accept, string DiscKey, PanelObservation201Sink? Sink)>
                RunRealSingleClickAsync(bool attachObserver, bool injectFault, int delayMs = 0, bool identical = false, bool frozen = false, bool sessionChange = false)
            {
                var options = new ScanOptions { FastMode = true, CaptureMode = CaptureMode.Dxgi, PanelMinAcceptFloorMs = 110 };
                var requestedFloor = options.PanelMinAcceptFloorMs;
                ScanModeDefaults.ApplyFastSafety(options);
                var runtime = ScanController.CreateRuntime(options, profile, options.OcrQueueCapacity);
                runtime.Positions = new VerifiedInventoryTraversal(9);
                PanelObservation201Sink? sink = null;
                if (attachObserver)
                {
                    sink = new PanelObservation201Sink(
                        maxFramesPerCell: 128,
                        requestedPanelMinFloorMs: requestedFloor,
                        actualPanelMinFloorMs: options.PanelMinAcceptFloorMs,
                        fastModeRequested: true,
                        fastModeActive: true,
                        requestedCaptureMode: "dxgi");
                    if (injectFault)
                    {
                        sink.FaultHookOnFrame = f => { if (f == 2) throw new InvalidOperationException("injected_observer_fault"); };
                    }
                    runtime.Observe201 = sink;
                }

                int clicks = 0;
                long seq = 100;
                var win = new S04ReplayWindow("dxgi", "dxgi-raw", (call, sinceClick, rightSel) =>
                {
                    seq++;
                    if (identical) return (realBefore, true, seq, 100);
                    if (frozen) return (clicks == 1 ? realAfter : realBefore, true, seq, 100);
                    bool showAfter = rightSel && sinceClick >= delayMs;
                    return (showAfter ? realAfter : realBefore, true, seq, 100);
                }, incrementGenOnSecondMove: sessionChange);

                var panel = win.ToScreenRectangle(profile.Rectangle("detailPanel"));
                var change = win.ToScreenRectangle(profile.Rectangle("panelChangeProbeRect"));
                var fields = ScanController.BuildRois(win, profile, panel);
                var offset = GameWindow.MapToScreenPoint(win.ClientScreenRect, profile.Point("statBackgroundOffset"), win.Dpi, false);

                win.LeftClick(win.LeftPoint);
                clicks = win.ClickedColumns.Count;
                var box = ScanController.SelectionProbeRect(win, win.RightPoint);
                var border = ScanController.CaptureSelectionSignature(win, box);
                var ctx = new ScanController.PanelContext(win, profile, panel, fields, offset, change, runtime, log);
                var prev = ScanController.CaptureCurrentPanelSignatures(win, panel, change, fields);
                if (frozen)
                {
                    var witness = new ScanController.PanelLocation(win.LeftPoint, new(1, 3));
                    using var obsW = await ScanController.VisitPanelAsync(ctx, witness, win.CaptureGeneration, default, alreadySelected: true);
                    ctx.Remember(witness, obsW);
                    prev = null;
                }

                win.LeftClick(win.RightPoint);
                clicks = win.ClickedColumns.Count;
                using var cap = await ScanController.CaptureStablePanelWithRetryAsync(
                    ctx,
                    new(win.RightPoint, new ScanController.PanelLocation(win.LeftPoint, new(1, 3)), 1, 1, 4, 9, 1),
                    new(prev, box, border),
                    default, postScrollFirstCell: false, sceneAdaptivePanelFloorEligible: true, firstQueuedItem: frozen, onlyDisc: false);
                var cleaned = cleaner.Clean(4, "S", ocr.Recognize(cap.Image, fields.Take(cap.VisibleRoiCount).ToArray()));
                return (cap.WaitMilliseconds, cap.FrameCount, cap.VisibleRoiCount, cap.TargetVerificationKind.ToString(), cap.AcceptReason, CanonicalKey(cleaned), sink);
            }

            var offRes = await RunRealSingleClickAsync(attachObserver: false, injectFault: false);
            var onRes = await RunRealSingleClickAsync(attachObserver: true, injectFault: false);
            var faultRes = await RunRealSingleClickAsync(attachObserver: true, injectFault: true);

            bool eqAll = offRes.WaitMs == onRes.WaitMs && offRes.WaitMs == faultRes.WaitMs
                && offRes.Frames == onRes.Frames && offRes.Frames == faultRes.Frames
                && offRes.VisibleRois == onRes.VisibleRois && offRes.VisibleRois == faultRes.VisibleRois
                && offRes.Kind == onRes.Kind && offRes.Kind == faultRes.Kind
                && offRes.Accept == onRes.Accept && offRes.Accept == faultRes.Accept
                && offRes.DiscKey == onRes.DiscKey && offRes.DiscKey == faultRes.DiscKey;
            bool onObserved = onRes.Sink is { DisabledByError: false, Cells.Count: 1 }
                && onRes.Sink.Cells[0].Frames.Count > 0
                && onRes.Sink.Cells[0].InnerSampleAccepted
                && onRes.Sink.Cells[0].OuterAdoptionStatus == "adopted_direct"
                && onRes.Sink.Cells[0].EnqueueStatus == "unknown"
                && onRes.Sink.Cells[0].ClockOrigin == PanelObservation201Sink.ClockOriginLabel
                && onRes.Sink.Cells[0].PreFirstSampleUnknown;
            bool faultIsolated = faultRes.Sink is { DisabledByError: true, ObserverErrorCount: 1, LastObserverError: "InvalidOperationException" };
            if (!eqAll || !onObserved || !faultIsolated)
                throw new InvalidOperationException($"Equivalence/fault isolation failed: eq={eqAll}, on={onObserved}, fault={faultIsolated}");

            checks.Add(new("S04-1_real_ocr_switch_equivalence_and_fault_isolation", "actual_sampled",
                "Observer OFF, ON, and frame-2 fault-injected ON yield identical .54 decision/wait/OCR; separates innerAccept/outerAdopted/enqueueUnknown and clockOrigin=post_settle_active_ms",
                "PASS", $"postSettleWaitMs={offRes.WaitMs}, frames={offRes.Frames}, rois={offRes.VisibleRois}, innerAccepted=True, outerStatus={onRes.Sink!.Cells[0].OuterAdoptionStatus}, enqueue={onRes.Sink.Cells[0].EnqueueStatus}, clockOrigin={onRes.Sink.Cells[0].ClockOrigin}, faultDisabled={faultRes.Sink!.DisabledByError}"));

            // ------------------------------------------------------------------
            // 2. Real RC1 images: Delayed recovery (450/600/1300ms), Identical (A->A) + DuplicateGuard, Frozen A rejection
            // ------------------------------------------------------------------
            var d450 = await RunRealSingleClickAsync(true, false, delayMs: 450);
            var d600 = await RunRealSingleClickAsync(true, false, delayMs: 600);
            var d1300 = await RunRealSingleClickAsync(true, false, delayMs: 1300);
            var idAA = await RunRealSingleClickAsync(true, false, identical: true);
            bool delaysOk = d450.DiscKey == offRes.DiscKey && d600.DiscKey == offRes.DiscKey && d1300.DiscKey == offRes.DiscKey;
            bool idOk = idAA.Kind == nameof(TargetVerificationKind.IdenticalNeighborRoundTrip) && idAA.DiscKey != offRes.DiscKey;

            bool frozenRejected = false;
            try { _ = await RunRealSingleClickAsync(true, false, frozen: true); }
            catch (TimeoutException ex) when (ex.GetType().Name == "PanelCellCaptureException") { frozenRejected = true; }

            bool sessionRejected = false;
            try { _ = await RunRealSingleClickAsync(true, false, delayMs: 1500, sessionChange: true); }
            catch (TimeoutException ex) when (ex.GetType().Name == "PanelCellCaptureException") { sessionRejected = true; }

            if (!delaysOk || !idOk || !frozenRejected || !sessionRejected)
                throw new InvalidOperationException($"Real replay scenarios failed: delays={delaysOk}, id={idOk}, frozen={frozenRejected}, session={sessionRejected}");

            checks.Add(new("S04-2_real_ocr_delay_identical_frozen_session", "actual_sampled",
                "With observer ON: 450/600/1300ms delayed B recover, A->A uses IdenticalNeighborRoundTrip, Frozen A and SessionChange throw PanelCellCaptureException",
                "PASS", $"d450Wait={d450.WaitMs}, d600Wait={d600.WaitMs}, d1300Wait={d1300.WaitMs}, identicalKind={idAA.Kind}, frozenRej=PanelCellCaptureException, sessionRej=PanelCellCaptureException"));

            // ------------------------------------------------------------------
            // 3. Config requested 110ms -> actual 120ms (FastMode) vs 110ms (Normal) & untriggered control invalidity
            // ------------------------------------------------------------------
            var normalOpt = new ScanOptions { FastMode = false, CaptureMode = CaptureMode.Dxgi, PanelMinAcceptFloorMs = 110 };
            ScanModeDefaults.ApplyFastSafety(normalOpt);
            var fastOpt = new ScanOptions { FastMode = true, CaptureMode = CaptureMode.Dxgi, PanelMinAcceptFloorMs = 110 };
            ScanModeDefaults.ApplyFastSafety(fastOpt);
            var normalRt = ScanController.CreateRuntime(normalOpt, profile, normalOpt.OcrQueueCapacity);
            var fastRt = ScanController.CreateRuntime(fastOpt, profile, fastOpt.OcrQueueCapacity);
            if (normalRt.PanelMinAcceptFloorMs != 110 || fastRt.PanelMinAcceptFloorMs != 120)
                throw new InvalidOperationException("Fast safety floor enforcement mismatch.");

            if (onRes.Sink!.StrategyTriggeredCount != 0 || onRes.Sink.Cells[0].ActualMinAcceptMs != 120
                || onRes.Sink.Cells[0].RequestedMinFloorMs != 110)
                throw new InvalidOperationException("Unexpected policy or strategy activation in baseline.");
            checks.Add(new("S04-3_config_110_to_120_and_untriggered_control", "actual_prod_config",
                "FastMode resets requested 110ms floor to 120ms (Normal keeps 110ms); StrategyTriggeredCount==0 cannot claim strategy active",
                "PASS", $"normalActual={normalRt.PanelMinAcceptFloorMs}ms, fastRequested=110->actual={fastRt.PanelMinAcceptFloorMs}ms, observerCellActual={onRes.Sink.Cells[0].ActualMinAcceptMs}ms, strategyTriggered={onRes.Sink.StrategyTriggeredCount} (marked INVALID_UNTRIGGERED_CONTROL)"));

            // ------------------------------------------------------------------
            // 4. Synthetic DXGI replays through real CaptureStablePanelAsync:
            //    (a) Bounded overflow, (b) Duplicate/cached frames, (c) 3-substat 10-ROI + delayed 4th substat 10->12 + 4->3,
            //    (d) Luminance ramp & pre-first-sample unknown, (e) Single-ROI small diff, (f) Post-scroll 1st vs 2nd cell
            // ------------------------------------------------------------------
            using var synA4 = PaintSyntheticPanel(profile, phase: 0, substatCount: 4);
            using var synB4 = PaintSyntheticPanel(profile, phase: 6, substatCount: 4);
            using var synB3 = PaintSyntheticPanel(profile, phase: 6, substatCount: 3);
            using var synA4OneField = PaintSyntheticPanel(profile, phase: 0, substatCount: 4, singleFieldOverrideIdx: 5);

            async Task<(ScanController.PanelCapture Cap, PanelObservation201Sink Sink)> RunSyntheticCellAsync(
                Func<int, long, bool, (Bitmap Image, bool IsNew, long Seq, int BrightnessPct)> provider,
                PanelObservation201Sink sink,
                bool afterScroll = false,
                bool postScrollFirst = false,
                int logicalRow = 2,
                int col = 2,
                Bitmap? priorPanel = null)
            {
                var opt = new ScanOptions { FastMode = true, CaptureMode = CaptureMode.Dxgi };
                ScanModeDefaults.ApplyFastSafety(opt);
                var rt = ScanController.CreateRuntime(opt, profile, opt.OcrQueueCapacity);
                rt.Positions = new VerifiedInventoryTraversal(9);
                rt.Observe201 = sink;

                int neighborCol = col > 1 ? col - 1 : 2;
                var win = new S04ReplayWindow("dxgi", "dxgi-raw", provider, leftCol: neighborCol, rightCol: col);
                var panel = win.ToScreenRectangle(profile.Rectangle("detailPanel"));
                var change = win.ToScreenRectangle(profile.Rectangle("panelChangeProbeRect"));
                var fields = ScanController.BuildRois(win, profile, panel);
                var offset = GameWindow.MapToScreenPoint(win.ClientScreenRect, profile.Point("statBackgroundOffset"), win.Dpi, false);

                win.LeftClick(win.LeftPoint);
                var box = ScanController.SelectionProbeRect(win, win.RightPoint);
                var border = ScanController.CaptureSelectionSignature(win, box);
                var ctx = new ScanController.PanelContext(win, profile, panel, fields, offset, change, rt, log);
                var prev = ScanController.CaptureCurrentPanelSignatures(win, panel, change, fields);

                sink.SafeSetPendingCellContext(afterScroll, postScrollFirst);
                win.LeftClick(win.RightPoint);
                win.ResetFrameCounter();
                var cap = await ScanController.CaptureStablePanelWithRetryAsync(
                    ctx,
                    new(win.RightPoint, new ScanController.PanelLocation(win.LeftPoint, new(1, neighborCol)), 1, 1, col, 9, logicalRow),
                    new(prev, box, border),
                    default, postScrollFirstCell: postScrollFirst, sceneAdaptivePanelFloorEligible: !afterScroll, firstQueuedItem: false, onlyDisc: false);
                return (cap, sink);
            }

            // 4a. Bounded overflow (MaxCells=2, MaxFramesPerCell=3 across 3 cells) + verify dropped 3rd cell never mutates cell #2!
            var boundedSink = new PanelObservation201Sink(maxCells: 2, maxFramesPerCell: 3);
            long bSeq = 1;
            for (int c = 0; c < 2; c++)
            {
                using var cap = (await RunSyntheticCellAsync((call, ms, r) => (r ? synB4 : synA4, true, ++bSeq, 100), boundedSink, logicalRow: 1, col: c + 2)).Cap;
            }
            boundedSink.SafeRecordOuterEnqueueStatus("enqueued");
            var cell2AdoptionBeforeDrop = boundedSink.Cells[1].OuterAdoptionStatus;
            var cell2EnqueueBeforeDrop = boundedSink.Cells[1].EnqueueStatus;
            using (var cap3Dropped = (await RunSyntheticCellAsync((call, ms, r) => (r ? synB4 : synA4, true, ++bSeq, 100), boundedSink, logicalRow: 1, col: 4)).Cap)
            {
                boundedSink.SafeRecordOuterDiscarded("simulated_overflow_cell_discard");
                boundedSink.SafeRecordOuterEnqueueStatus("filtered");
            }
            if (boundedSink.Cells.Count != 2 || !boundedSink.OverflowedCells || boundedSink.DroppedCells != 1 || boundedSink.DroppedFramesTotal <= 0
                || boundedSink.Cells[1].OuterAdoptionStatus != cell2AdoptionBeforeDrop
                || boundedSink.Cells[1].EnqueueStatus != cell2EnqueueBeforeDrop)
                throw new InvalidOperationException("Bounded overflow tracking or prior-cell immutability check failed.");
            checks.Add(new("S04-4a_bounded_memory_and_overflow_telemetry", "synthetic",
                "Cap at MaxCells=2, MaxFramesPerCell=3 reports overflow & drop counts while dropped 3rd cell never mutates prior recorded cell #2",
                "PASS", $"recordedCells={boundedSink.Cells.Count}, droppedCells={boundedSink.DroppedCells}, droppedFrames={boundedSink.DroppedFramesTotal}, priorCell2Preserved=True({cell2AdoptionBeforeDrop}/{cell2EnqueueBeforeDrop})"));

            // 4b. DXGI cached & duplicate FrameSequence ignored by .54 and recorded by observer
            var dupSink = new PanelObservation201Sink(maxFramesPerCell: 128);
            long dSeq = 20;
            using (var dupCap = (await RunSyntheticCellAsync((call, ms, r) =>
            {
                if (!r) return (synA4, true, 10, 100);
                // call 1..2: cached (IsNew=false); call 3..4: duplicate sequence 20; call 5+: fresh incrementing
                if (call <= 2) return (synB4, false, 20, 100);
                if (call == 3) return (synB4, true, 20, 100);
                if (call == 4) return (synB4, true, 20, 100);
                return (synB4, true, ++dSeq, 100);
            }, dupSink)).Cap)
            {
                int notDistinct = dupSink.Cells[0].Frames.Count(f => !f.IsDistinctNewFrame);
                if (notDistinct < 3 || dupCap.VisibleRoiCount != 12)
                    throw new InvalidOperationException($"Duplicate frame telemetry unexpected: notDistinct={notDistinct}");
                checks.Add(new("S04-4b_dxgi_cached_and_duplicate_frame_ignored", "synthetic",
                    "Cached (IsNewFrame=false) and repeated FrameSequence frames are recorded as IsDistinctNewFrame=false and never counted as stable",
                    "PASS", $"recordedNonDistinctFrames={notDistinct}, totalRecordedFrames={dupSink.Cells[0].Frames.Count}, acceptedRois={dupCap.VisibleRoiCount}"));
            }

            // 4c. 3-substat (10-ROI), 4->3 transition, delayed 4th after 2x10-ROI vs after >=3x10-ROI (Checkpoint #3)
            // The simulated clock advances 1 ms per poll. Keep the decision frame as well.
            var layoutSink = new PanelObservation201Sink(maxFramesPerCell: 128);
            long lSeq = 100;
            using (var cap4 = (await RunSyntheticCellAsync((call, ms, r) => (r ? synB4 : synA4, true, ++lSeq, 100), layoutSink, logicalRow: 5, col: 2)).Cap)
            {
                if (cap4.VisibleRoiCount != 12) throw new InvalidOperationException("Expected 12 ROIs.");
            }
            using (var cap3 = (await RunSyntheticCellAsync((call, ms, r) => (r ? synB3 : synA4, true, ++lSeq, 100), layoutSink, logicalRow: 5, col: 3)).Cap)
            {
                var c3 = layoutSink.Cells[1];
                bool sawReq3 = c3.Frames.Any(f => f.VisibleRoiCount == 10 && f.RequiredRoiBoundaryFrames == 3);
                if (cap3.VisibleRoiCount != 10 || !sawReq3 || c3.LayoutTransition != "12->10")
                    throw new InvalidOperationException($"3-substat check failed: rois={cap3.VisibleRoiCount}, req3={sawReq3}, trans={c3.LayoutTransition}");
            }
            // Delayed 4th substat arriving after 2 actually observed 10-ROI frames (settle=30ms + 25ms change gate => ms>=55 evaluates layout; ms=55,56 observe 10 ROIs; ms>=57 shows 12 ROIs)
            using (var capDelayedAfter2 = (await RunSyntheticCellAsync((call, ms, r) =>
                (!r ? synA4 : (ms < 57 ? synB3 : synB4), true, ++lSeq, 100), layoutSink, logicalRow: 5, col: 4)).Cap)
            {
                var cDelay2 = layoutSink.Cells[2];
                int count10Before12 = cDelay2.Frames.TakeWhile(f => f.VisibleRoiCount != 12).Count(f => f.VisibleRoiCount == 10);
                if (capDelayedAfter2.VisibleRoiCount != 12 || count10Before12 != 2 || cDelay2.LayoutTransition != "10->12")
                    throw new InvalidOperationException($"Delayed-after-2 failed: rois={capDelayedAfter2.VisibleRoiCount}, count10={count10Before12}, trans={cDelay2.LayoutTransition}");
            }
            // Delayed 4th substat arriving AFTER >= 3 observed 10-ROI frames & past 120ms post-settle (ms < 200 -> 10 ROIs; ms >= 200 -> 12 ROIs)
            int late4AcceptedRois;
            int late4Observed10Frames;
            using (var capDelayedAfter3 = (await RunSyntheticCellAsync((call, ms, r) =>
                (!r ? synA4 : (ms < 200 ? synB3 : synB4), true, ++lSeq, 100), layoutSink, logicalRow: 5, col: 5)).Cap)
            {
                var cDelayLate = layoutSink.Cells[3];
                late4AcceptedRois = capDelayedAfter3.VisibleRoiCount;
                late4Observed10Frames = cDelayLate.Frames.Count(f => f.VisibleRoiCount == 10);
            }
            if (layoutSink.Cells.Count != 4 || late4AcceptedRois is not (10 or 12)
                || layoutSink.Cells.Any(c => c.FrameOverflowed || c.Frames.Count == 0
                   || c.Frames[^1].VisibleRoiCount != c.InnerAcceptedVisibleRoiCount))
                throw new InvalidOperationException("Layout trace incomplete or decision frame missing.");
            if (late4Observed10Frames < 3)
                throw new InvalidOperationException($"Late-4th test did not observe >=3 10-ROI frames (actual={late4Observed10Frames}).");
            string late4Status = late4AcceptedRois == 10 ? "OBSERVED_GAP" : "PASS";
            checks.Add(new("S04-4c_layout_10roi_delayed4th_after2_and_after3", "synthetic",
                "Steady 3-substat requires 3 boundary frames (12->10); delayed 4th after 2x10-ROI catches 12; delayed 4th after >=3x10-ROI & 120ms empirically tested",
                late4Status, $"steady3=12->10(reqBoundary=3); delayedAfter2->accepted12(10->12); delayedAfter>=3(obs10Frames={late4Observed10Frames})->acceptedRois={late4AcceptedRois} ({(late4AcceptedRois == 10 ? "confirms 3-frame 10-ROI boundary cannot distinguish true-3 from >140ms late-4th" : "waited for 12")})"));

            // 4d. Luminance fade-in ramp & pre-first-sample unknown
            var lumaSink = new PanelObservation201Sink(maxFramesPerCell: 128);
            long fSeq = 200;
            using (var lumaCap = (await RunSyntheticCellAsync((call, ms, r) =>
            {
                if (!r) return (synA4, true, ++fSeq, 100);
                int pct = call switch { 1 => 0, 2 => 45, 3 => 75, _ => 100 };
                return (synB4, true, ++fSeq, pct);
            }, lumaSink)).Cap)
            {
                var frames = lumaSink.Cells[0].Frames;
                bool sawBlank = frames.Any(f => !f.HasPanelSignal);
                double minLuma = frames.Min(f => f.MeanLuma);
                double maxLuma = frames.Max(f => f.MeanLuma);
                if (!sawBlank || maxLuma <= minLuma || !lumaSink.Cells[0].PreFirstSampleUnknown)
                    throw new InvalidOperationException($"Luminance ramp check failed: blank={sawBlank}, min={minLuma}, max={maxLuma}");
                checks.Add(new("S04-4d_luminance_fade_in_and_pre_sample_unknown", "synthetic",
                    "Observer records dark blackout frame (HasPanelSignal=false), rising MeanLuma ramp, and marks PreFirstSampleUnknown=true",
                    "PASS", $"sawBlank={sawBlank}, minLuma={minLuma}, maxLuma={maxLuma}, preFirstSampleUnknown={lumaSink.Cells[0].PreFirstSampleUnknown}, postSettleWaitMs={lumaCap.WaitMilliseconds}"));
            }

            // 4e. Single-ROI small change: actually compare returned image ROI #5 against BOTH old (synA4) and new (synA4OneField)!
            var singleSink = new PanelObservation201Sink();
            long sSeq = 300;
            using (var singleCap = (await RunSyntheticCellAsync((call, ms, r) => (r ? synA4OneField : synA4, true, ++sSeq, 100), singleSink)).Cap)
            {
                var panelScreen = new Rectangle(
                    (int)Math.Round(profile.Rectangle("detailPanel").X * 1920),
                    (int)Math.Round(profile.Rectangle("detailPanel").Y * 1080),
                    (int)Math.Round(profile.Rectangle("detailPanel").Width * 1920),
                    (int)Math.Round(profile.Rectangle("detailPanel").Height * 1080));
                var roi5Key = profile.OrderedRoiKeys()[5];
                var roi5Norm = profile.Rectangle(roi5Key);
                var roi5Local = new Rectangle(
                    (int)Math.Round(roi5Norm.X * 1920) - panelScreen.X,
                    (int)Math.Round(roi5Norm.Y * 1080) - panelScreen.Y,
                    (int)Math.Round(roi5Norm.Width * 1920),
                    (int)Math.Round(roi5Norm.Height * 1080));
                long diffVsOld = 0, diffVsNew = 0;
                for (int y = roi5Local.Top; y < roi5Local.Bottom; y += 2)
                for (int x = roi5Local.Left; x < roi5Local.Right; x += 2)
                {
                    var pRet = singleCap.Image.GetPixel(x, y);
                    var pOld = synA4.GetPixel(panelScreen.X + x, panelScreen.Y + y);
                    var pNew = synA4OneField.GetPixel(panelScreen.X + x, panelScreen.Y + y);
                    diffVsOld += Math.Abs(pRet.R - pOld.R);
                    diffVsNew += Math.Abs(pRet.R - pNew.R);
                }
                if (diffVsNew != 0 || diffVsOld <= 0)
                    throw new InvalidOperationException($"Single-ROI pixel check failed: diffVsNew={diffVsNew}, diffVsOld={diffVsOld}");
                checks.Add(new("S04-4e_single_roi_small_change_observation", "synthetic",
                    "Returned image ROI #5 matches new single-field panel (diffVsNew==0) and differs from old panel (diffVsOld>0)",
                    "PASS", $"roi5DiffVsNew={diffVsNew}, roi5DiffVsOld={diffVsOld}, targetKind={singleCap.TargetVerificationKind}, postSettleWaitMs={singleCap.WaitMilliseconds}"));
            }

            // 4f. Post-scroll first cell vs post-scroll second cell: isolate ONLY recovery/discard variable on SAME (row=10, col=2)!
            var scrollSink = new PanelObservation201Sink();
            long pSeq = 400;
            // Run A (clean): row=10 col=1 (postScrollFirst) -> adopted -> row=10 col=2 (continuous eligible)
            using (var c1 = (await RunSyntheticCellAsync((call, ms, r) => (r ? synB4 : synA4, true, ++pSeq, 100), scrollSink, afterScroll: true, postScrollFirst: true, logicalRow: 10, col: 1)).Cap) { }
            using (var c2 = (await RunSyntheticCellAsync((call, ms, r) => (r ? synB4 : synA4, true, ++pSeq, 100), scrollSink, afterScroll: true, postScrollFirst: false, logicalRow: 10, col: 2)).Cap) { }
            // Run B (ONLY variable changed: predecessor row=10 col=1 discarded/recovered before SAME row=10 col=2!)
            using (var c3 = (await RunSyntheticCellAsync((call, ms, r) => (r ? synB4 : synA4, true, ++pSeq, 100), scrollSink, afterScroll: true, postScrollFirst: true, logicalRow: 10, col: 1)).Cap) { }
            scrollSink.SafeRecordOuterDiscarded("matching_last_queued_panel");
            using (var c4 = (await RunSyntheticCellAsync((call, ms, r) => (r ? synB4 : synA4, true, ++pSeq, 100), scrollSink, afterScroll: true, postScrollFirst: false, logicalRow: 10, col: 2)).Cap) { }
            var cell1 = scrollSink.Cells[0];
            var cell2 = scrollSink.Cells[1];
            var cell4 = scrollSink.Cells[3];
            if (!cell1.PostScrollFirstCell || cell1.EligibleSameRowAfterScrollSecond
                || !cell2.IsPostScrollSecondCell || !cell2.EligibleSameRowAfterScrollSecond
                || cell4.LogicalRow != 10 || cell4.Column != 2 || !cell4.IsPostScrollSecondCell || cell4.EligibleSameRowAfterScrollSecond)
                throw new InvalidOperationException("Post-scroll first vs second cell classification failed.");
            checks.Add(new("S04-4f_post_scroll_first_vs_second_cell", "synthetic",
                "On identical (row=10,col=2): continuous after col=1 -> eligible; changing ONLY predecessor discard/recovery -> ineligible",
                "PASS", $"col1(10,1)={cell1.BranchReason}; cleanCol2(10,2)={cell2.BranchReason}; afterPredecessorDiscardCol2(10,2)={cell4.BranchReason}"));

            // ------------------------------------------------------------------
            // 5. Independent Labeled Offline Comparator (Checkpoint #2 & S0.4 item 2)
            // ------------------------------------------------------------------
            var framesNormal = new[]
            {
                new LabeledFrame(20, 1, true, 101, false, false, 12, true, "DISC_A"),
                new LabeledFrame(35, 1, true, 102, false, false, 12, true, "DISC_A"), // new frame, seq++, 12 ROIs, STILL OLD DISC_A!
                new LabeledFrame(95, 1, true, 103, false, true, 12, true, "DISC_B"),
                new LabeledFrame(115, 1, true, 104, false, true, 12, true, "DISC_B")
            };
            var compCases = new (string Name, LabeledClickCase Case, string ExpectedPrefix)[]
            {
                ("premature_1frame_even_with_new_seq_12roi", new("C1", 1, 4, 1, "DISC_B", false, false, framesNormal, 1, 1, 4), "REJECT:premature_before_target_visible"),
                ("swapped_target_position", new("C2", 1, 4, 1, "DISC_B", false, false, framesNormal, 3, 1, 5), "REJECT:target_mismatch_or_swapped"),
                ("missing_required_field", new("C3", 1, 4, 1, "DISC_B", false, false, [
                    new LabeledFrame(95, 1, true, 103, false, true, 10, false, "DISC_B")
                ], 0, 1, 4), "REJECT:missing_required_field"),
                ("duplicate_frame_seq_rejected", new("C4", 1, 4, 1, "DISC_B", false, false, [
                    new LabeledFrame(95, 1, true, 103, false, true, 12, true, "DISC_B"),
                    new LabeledFrame(110, 1, true, 103, false, true, 12, true, "DISC_B")
                ], 1, 1, 4), "REJECT:unconfirmed_or_duplicate_frame"),
                ("regressing_frame_seq_rejected", new("C4b", 1, 4, 1, "DISC_B", false, false, [
                    new LabeledFrame(95, 1, true, 103, false, true, 12, true, "DISC_B"),
                    new LabeledFrame(110, 1, true, 102, false, true, 12, true, "DISC_B")
                ], 1, 1, 4), "REJECT:unconfirmed_or_duplicate_frame"),
                ("non_sequenced_seq0_rejected", new("C4c", 1, 4, 1, "DISC_B", false, false, [
                    new LabeledFrame(95, 1, true, 0, false, true, 12, true, "DISC_B")
                ], 0, 1, 4), "REJECT:unconfirmed_or_duplicate_frame"),
                ("frame_gap_unconfirmed_rejected", new("C5", 1, 4, 1, "DISC_B", false, false, [
                    new LabeledFrame(95, 1, true, 103, true, true, 12, true, "DISC_B")
                ], 0, 1, 4), "REJECT:unconfirmed_or_duplicate_frame"),
                ("session_change_rejected", new("C6", 1, 4, 1, "DISC_B", false, false, [
                    new LabeledFrame(95, 2, true, 103, false, true, 12, true, "DISC_B")
                ], 0, 1, 4), "REJECT:session_generation_changed"),
                ("identical_without_roundtrip_rejected", new("C7", 1, 4, 1, "DISC_A", true, false, [
                    new LabeledFrame(115, 1, true, 104, false, true, 12, true, "DISC_A")
                ], 0, 1, 4), "REJECT:identical_without_roundtrip"),
                ("valid_delayed_B_accepted", new("C8", 1, 4, 1, "DISC_B", false, false, framesNormal, 3, 1, 4), "ACCEPT:pass"),
                ("valid_identical_AA_with_roundtrip_accepted", new("C9", 1, 4, 1, "DISC_A", true, true, [
                    new LabeledFrame(3200, 1, true, 150, false, true, 12, true, "DISC_A")
                ], 0, 1, 4), "ACCEPT:pass")
            };
            foreach (var (name, tc, expectedVerdict) in compCases)
            {
                var actual = EvaluateLabeledCandidate(tc);
                if (actual != expectedVerdict)
                    throw new InvalidOperationException($"Comparator case {name} expected {expectedVerdict} but got {actual}");
            }
            checks.Add(new("S04-5_independent_labeled_comparator_11cases", "synthetic",
                "Reject premature(seq++/12ROI), swapped, missing-field, dup/regressing/seq0-frame, frame-gap, session-change, unverified A->A; accept valid B & roundtrip A->A",
                "PASS", "11/11 independent labeled comparator cases matched exact verdicts"));

            // ------------------------------------------------------------------
            // 6. S0.5 env-gate (ZZZ_SCANNER_S04_TRACE=1), EnqueuedItemIndex, and CreateNew s04-observation.json export
            // ------------------------------------------------------------------
            var prevEnv = Environment.GetEnvironmentVariable(PanelObservation201Sink.TraceEnvVarName);
            try
            {
                Environment.SetEnvironmentVariable(PanelObservation201Sink.TraceEnvVarName, null);
                var offByDefault = PanelObservation201Sink.TryCreateFromEnvironment(
                    110, 120, 105, 120, 110, 120, "Safe", "Safe", "Static", "Static", true, true, "dxgi");
                Environment.SetEnvironmentVariable(PanelObservation201Sink.TraceEnvVarName, "0");
                var offWhenZero = PanelObservation201Sink.TryCreateFromEnvironment(
                    110, 120, 105, 120, 110, 120, "Safe", "Safe", "Static", "Static", true, true, "dxgi");
                Environment.SetEnvironmentVariable(PanelObservation201Sink.TraceEnvVarName, "1");
                var onWhenOne = PanelObservation201Sink.TryCreateFromEnvironment(
                    110, 120, 105, 120, 110, 120, "Safe", "Safe", "Static", "Static", true, true, "dxgi");
                if (offByDefault is not null || offWhenZero is not null || onWhenOne is null || onWhenOne.MaxCells != 256)
                    throw new InvalidOperationException("ZZZ_SCANNER_S04_TRACE env gate mismatch.");

                long eSeq = 600;
                using (var capEnv = (await RunSyntheticCellAsync((call, ms, r) => (r ? synB4 : synA4, true, ++eSeq, 100), onWhenOne, logicalRow: 3, col: 4)).Cap) { }
                onWhenOne.SafeRecordOuterEnqueueStatus("enqueued", 42);
                var exportTestDir = Path.Combine(tempDir.FullName, "s05-export-test");
                Directory.CreateDirectory(exportTestDir);
                bool firstExport = onWhenOne.SafeExportToDirectory(exportTestDir, "completed", "item_limit_reached", false, 42, 42, 42, 0, 0, 12345);
                var exportedPath = Path.Combine(exportTestDir, PanelObservation201Sink.ObservationFileName);
                var exportedText = File.ReadAllText(exportedPath);
                bool secondExportBlocked = !onWhenOne.SafeExportToDirectory(exportTestDir, "completed", "item_limit_reached", false, 42, 42, 42, 0, 0, 99999);
                using var doc = JsonDocument.Parse(exportedText);
                var rootEl = doc.RootElement;
                bool jsonValid = rootEl.GetProperty("buildStamp").GetString() == PanelObservation201Sink.BuildStamp
                    && rootEl.GetProperty("requestedPolicy").GetProperty("panelMinFloorMs").GetInt32() == 110
                    && rootEl.GetProperty("actualPolicy").GetProperty("panelMinFloorMs").GetInt32() == 120
                    && rootEl.GetProperty("boundsAndHealth").GetProperty("maxCells").GetInt32() == 256
                    && rootEl.GetProperty("cells")[0].GetProperty("EnqueuedItemIndex").GetInt32() == 42;
                if (!firstExport || !secondExportBlocked || !jsonValid || File.ReadAllText(exportedPath) != exportedText)
                    throw new InvalidOperationException("s04-observation.json export or CreateNew immutability check failed.");

                checks.Add(new("S04-6_s05_env_gate_enqueue_index_and_createnew_export", "synthetic",
                    "ZZZ_SCANNER_S04_TRACE unset/0 -> null; =1 -> maxCells=256, records requested110/actual120 & enqueuedItemIndex=42, exports s04-observation.json via CreateNew without overwriting",
                    "PASS", "unset=null, '0'=null, '1'=attached(maxCells=256), enqueuedItemIndex=42, CreateNew export=True, secondOverwriteBlocked=True"));

                // ------------------------------------------------------------------
                // 7. ZZZ_SCANNER_S04_FIRST_ROW pair: default/invalid=1 vs firstRow=70 (skip without overflow, no skipped predecessor, exported fields)
                // ------------------------------------------------------------------
                var prevFirstRowEnv = Environment.GetEnvironmentVariable(PanelObservation201Sink.FirstRowEnvVarName);
                try
                {
                    Environment.SetEnvironmentVariable(PanelObservation201Sink.TraceEnvVarName, "1");
                    Environment.SetEnvironmentVariable(PanelObservation201Sink.FirstRowEnvVarName, null);
                    var defRowSink = PanelObservation201Sink.TryCreateFromEnvironment(
                        110, 120, 105, 120, 110, 120, "Safe", "Safe", "Static", "Static", true, true, "dxgi");
                    Environment.SetEnvironmentVariable(PanelObservation201Sink.FirstRowEnvVarName, "0");
                    var zeroRowSink = PanelObservation201Sink.TryCreateFromEnvironment(
                        110, 120, 105, 120, 110, 120, "Safe", "Safe", "Static", "Static", true, true, "dxgi");
                    Environment.SetEnvironmentVariable(PanelObservation201Sink.FirstRowEnvVarName, "70");
                    var deepRowSink = PanelObservation201Sink.TryCreateFromEnvironment(
                        110, 120, 105, 120, 110, 120, "Safe", "Safe", "Static", "Static", true, true, "dxgi");
                    if (defRowSink is null || defRowSink.FirstLogicalRow != 1
                        || zeroRowSink is null || zeroRowSink.FirstLogicalRow != 1
                        || deepRowSink is null || deepRowSink.FirstLogicalRow != 70)
                        throw new InvalidOperationException("ZZZ_SCANNER_S04_FIRST_ROW parsing mismatch.");

                    long rSeq = 700;
                    // Row 69 skipped before firstLogicalRow=70 -> must NOT count as overflow or become predecessor
                    using (var c69 = (await RunSyntheticCellAsync((call, ms, r) => (r ? synB4 : synA4, true, ++rSeq, 100), deepRowSink, afterScroll: true, postScrollFirst: false, logicalRow: 69, col: 1)).Cap) { }
                    deepRowSink.SafeRecordOuterEnqueueStatus("enqueued", 613);
                    // Row 70 col 1 (first recorded) -> PriorAdoptedVisibleRoiCount must be null
                    using (var c70_1 = (await RunSyntheticCellAsync((call, ms, r) => (r ? synB4 : synA4, true, ++rSeq, 100), deepRowSink, afterScroll: true, postScrollFirst: true, logicalRow: 70, col: 1)).Cap) { }
                    deepRowSink.SafeRecordOuterEnqueueStatus("enqueued", 622);
                    // Row 70 col 2 -> continuous after recorded col 1
                    using (var c70_2 = (await RunSyntheticCellAsync((call, ms, r) => (r ? synB3 : synA4, true, ++rSeq, 100), deepRowSink, afterScroll: true, postScrollFirst: false, logicalRow: 70, col: 2)).Cap) { }
                    deepRowSink.SafeRecordOuterEnqueueStatus("enqueued", 623);

                    var deepExportDir = Path.Combine(tempDir.FullName, "s05-firstrow-export");
                    Directory.CreateDirectory(deepExportDir);
                    bool deepExported = deepRowSink.SafeExportToDirectory(deepExportDir, "completed", "", false, 623, 623, 623, 0, 0, 50000);
                    using var deepDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(deepExportDir, PanelObservation201Sink.ObservationFileName)));
                    var bh = deepDoc.RootElement.GetProperty("boundsAndHealth");

                    // Also verify S04ReplayWindow ClickedColumns tracks passed leftCol/rightCol
                    var colCheckWin = new S04ReplayWindow("dxgi", "dxgi-raw", (c, m, r) => (synA4, true, 1, 100), leftCol: 1, rightCol: 2);
                    colCheckWin.LeftClick(colCheckWin.LeftPoint);
                    colCheckWin.LeftClick(colCheckWin.RightPoint);
                    bool colsTracked = colCheckWin.ClickedColumns.SequenceEqual([1, 2]);

                    bool deepValid = deepExported
                        && deepRowSink.SkippedBeforeFirstRow == 1
                        && !deepRowSink.OverflowedCells && deepRowSink.DroppedCells == 0
                        && deepRowSink.Cells.Count == 2
                        && deepRowSink.Cells[0].LogicalRow == 70 && deepRowSink.Cells[0].PriorAdoptedVisibleRoiCount is null
                        && deepRowSink.Cells[1].LogicalRow == 70 && deepRowSink.Cells[1].Column == 2 && deepRowSink.Cells[1].EligibleSameRowAfterScrollSecond
                        && bh.GetProperty("firstLogicalRow").GetInt32() == 70
                        && bh.GetProperty("skippedBeforeFirstRow").GetInt32() == 1
                        && colsTracked;
                    if (!deepValid)
                        throw new InvalidOperationException("ZZZ_SCANNER_S04_FIRST_ROW behavior or ClickedColumns check failed.");

                    checks.Add(new("S04-7_first_row_filter_and_clicked_columns", "synthetic",
                        "ZZZ_SCANNER_S04_FIRST_ROW default/0 -> 1; =70 skips row 69 without overflow or predecessor leak, records row 70 & exports firstLogicalRow/skippedBeforeFirstRow; ClickedColumns uses leftCol/rightCol",
                        "PASS", "default=1, '0'=1, '70' skippedBeforeFirstRow=1(overflow=False,dropped=0), row70_col1_prior=null, row70_col2_eligible=True, exported(firstLogicalRow=70,skipped=1), clickedCols=[1,2]"));
                }
                finally
                {
                    Environment.SetEnvironmentVariable(PanelObservation201Sink.FirstRowEnvVarName, prevFirstRowEnv);
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(PanelObservation201Sink.TraceEnvVarName, prevEnv);
            }

            var report = new
            {
                buildStamp = PanelObservation201Sink.BuildStamp,
                clockOrigin = PanelObservation201Sink.ClockOriginLabel,
                totalChecks = checks.Count,
                passed = checks.Count(c => c.Status == "PASS"),
                observedGaps = checks.Count(c => c.Status == "OBSERVED_GAP"),
                checks,
                sanitizedSampleTraces = new
                {
                    actualSampledRealRc1 = new
                    {
                        source = "actual_sampled",
                        description = "Real RC1 4->5 slot screenshot through CaptureStablePanelWithRetryAsync (observer ON)",
                        cell = onRes.Sink!.Cells[0]
                    },
                    syntheticDxgiDuplicateFrames = new
                    {
                        source = "synthetic",
                        description = "Synthetic DXGI cached + duplicate FrameSequence trace",
                        cell = dupSink.Cells[0]
                    },
                    syntheticLayoutDelayed4th = new
                    {
                        source = "synthetic",
                        description = "Synthetic 4->3, delayed-4th-after-2, and delayed-4th-after->=3 traces",
                        cells = layoutSink.Cells
                    },
                    syntheticLuminanceRamp = new
                    {
                        source = "synthetic",
                        description = "Synthetic fade-in brightness ramp trace",
                        cell = lumaSink.Cells[0]
                    }
                }
            };
            using (var output = new FileStream(outJsonPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, report, JsonDefaults.Write);
            foreach (var c in checks)
                Console.WriteLine($"[{c.Status}] {c.Id} ({c.Source}) | {c.Detail}");
            Console.WriteLine($"s04_observe_201.completed={checks.Count}");
            return 0;
        }
        finally
        {
            tempDir.Delete(true);
        }
    }
}
#endif
