using System.Diagnostics;
using System.Drawing;
using ZZZScannerNext.Core;
using ZZZScannerNext.Ocr;
using CvRect = System.Drawing.Rectangle;

namespace ZZZScannerNext.Scanning;

public sealed partial class ScanController
{
    private static void ObserveAcceptedPanel(
        ScanRuntimeState runtimeState,
        PanelCapture panelCapture,
        ScanLog scanLog,
        bool postScrollFirstCell)
    {
        runtimeState.AdaptiveTiming?.ObservePanel(
            panelCapture.ChangeMilliseconds,
            panelCapture.FullRoiMilliseconds,
            panelCapture.StableMilliseconds,
            panelCapture.WaitMilliseconds,
            panelCapture.CaptureMilliseconds,
            panelCapture.FrameLoopMilliseconds,
            postScrollFirstCell);
        var effectiveCaptureMs = Math.Max(0.0, panelCapture.CaptureMilliseconds - panelCapture.AcquireMs);
        runtimeState.ProfileHealth.ObservePanel(panelCapture.WaitMilliseconds, effectiveCaptureMs, scanLog.Write);
        runtimeState.PanelStability.Observe(
            panelCapture.StableMilliseconds,
            panelCapture.PanelTextStableMilliseconds,
            panelCapture.PanelStableSource,
            panelCapture.PanelStabilityReason);
        runtimeState.PanelProbeHealth.Observe(
            panelCapture.ChangeMilliseconds,
            panelCapture.PanelAcceptMode,
            scanLog.Write);
    }

    private static async Task<FirstPairBootstrapResult> CaptureFirstPairAsync(
        GameWindow window,
        ScanProfile profile,
        Rectangle panelRect,
        IReadOnlyList<CvRect> rois,
        System.Drawing.Point statOffset,
        Rectangle panelChangeProbeRect,
        ScanRuntimeState runtimeState,
        ScanLog scanLog,
        PointF offset,
        PointF step,
        int pass,
        int visualRow,
        int firstColumn,
        int secondColumn,
        int maxColumns,
        int? logicalRow,
        string visibleTopText,
        string viewportStateText,
        CancellationToken token)
    {
        var firstPoint = window.ToScreenPoint(new PointF(offset.X + step.X * firstColumn, offset.Y + step.Y * visualRow));
        var secondPoint = window.ToScreenPoint(new PointF(offset.X + step.X * secondColumn, offset.Y + step.Y * visualRow));
        var timeoutMs = FirstPairBootstrapTiming.ResolveMaximumWaitMilliseconds(profile.LoadTimeoutMs);
        scanLog.WriteEvent(
            "FIRST_PAIR_BOOTSTRAP_START",
            $"pass={pass}, logicalRow={logicalRow?.ToString() ?? "unknown"}, visualRow={visualRow}, firstCol={firstColumn}, secondCol={secondColumn}, timeoutMs={timeoutMs}, visibleTopLogicalRow={visibleTopText}, state={viewportStateText}");

        var directGeneration = window.CaptureGeneration;
        window.MoveCursor(firstPoint);
        window.LeftClickCurrent();
        await Task.Delay(Math.Max(80, profile.ClickDelayMs), token);
        var provisionalFirstSignatures = CaptureCurrentPanelSignatures(window, panelRect, panelChangeProbeRect, rois);

        PanelCapture? directSecond = null;
        PanelCapture? directFirst = null;
        try
        {
            directSecond = await CaptureFirstPairTargetAsync(
                "second",
                secondPoint,
                new(visualRow, secondColumn),
                provisionalFirstSignatures,
                window,
                profile,
                panelRect,
                rois,
                statOffset,
                panelChangeProbeRect,
                runtimeState,
                scanLog,
                token,
                timeoutMs);
            directFirst = await CaptureFirstPairTargetAsync(
                "first_return",
                firstPoint,
                new(visualRow, firstColumn),
                directSecond.ProbeSignatures,
                window,
                profile,
                panelRect,
                rois,
                statOffset,
                panelChangeProbeRect,
                runtimeState,
                scanLog,
                token,
                timeoutMs);

            RequireSession(window, directGeneration);
            var result = new FirstPairBootstrapResult(directFirst, directSecond, directFirst.ProbeSignatures, "first");
            directFirst = null;
            directSecond = null;
            return result;
        }
        catch (TimeoutException ex)
        {
            scanLog.WriteEvent("FIRST_PAIR_RECOVERED", $"phase=direct_pair, reason={SanitizeLogValue(ex.Message)}, action=search_witness");
        }
        finally
        {
            directFirst?.Dispose();
            directSecond?.Dispose();
        }

        var witnessAttempts = 0;
        foreach (var candidate in BuildFirstPairWitnessCandidates(window, profile, offset, step, visualRow, firstColumn, secondColumn, maxColumns))
        {
            if (maxColumns < profile.VisibleColumns && candidate.VisualRow > visualRow) continue;
            token.ThrowIfCancellationRequested();
            var rarityProbe = DetectRarityAround(window, profile, candidate.Point);
            if (rarityProbe.Rarity is null)
            {
                await Task.Delay(25, token);
                rarityProbe = DetectRarityAround(window, profile, candidate.Point);
            }

            if (rarityProbe.Rarity is null)
            {
                continue;
            }

            witnessAttempts++;
            scanLog.WriteEvent("FIRST_PAIR_WITNESS_ATTEMPT", $"attempt={witnessAttempts}, visualRow={candidate.VisualRow}, col={candidate.Column}, rarity={rarityProbe.Rarity}, point={candidate.Point}");
            var witnessGeneration = window.CaptureGeneration;
            var activeSignatures = CaptureCurrentPanelSignatures(window, panelRect, panelChangeProbeRect, rois);
            PanelCapture? witness = null;
            PanelCapture? confirmedFirst = null;
            PanelCapture? witnessReturn = null;
            PanelCapture? confirmedSecond = null;
            try
            {
                witness = await CaptureFirstPairTargetAsync(
                    $"witness_{candidate.VisualRow}_{candidate.Column}", candidate.Point, new(candidate.VisualRow, candidate.Column), activeSignatures,
                    window, profile, panelRect, rois, statOffset, panelChangeProbeRect,
                    runtimeState, scanLog, token, timeoutMs);
                scanLog.WriteEvent("FIRST_PAIR_WITNESS_READY", $"attempt={witnessAttempts}, visualRow={candidate.VisualRow}, col={candidate.Column}, waitMs={witness.WaitMilliseconds:F1}");

                confirmedFirst = await CaptureFirstPairTargetAsync(
                    "first_from_witness", firstPoint, new(visualRow, firstColumn), witness.ProbeSignatures,
                    window, profile, panelRect, rois, statOffset, panelChangeProbeRect,
                    runtimeState, scanLog, token, timeoutMs);
                witnessReturn = await CaptureFirstPairTargetAsync(
                    $"witness_return_{candidate.VisualRow}_{candidate.Column}", candidate.Point, new(candidate.VisualRow, candidate.Column), confirmedFirst.ProbeSignatures,
                    window, profile, panelRect, rois, statOffset, panelChangeProbeRect,
                    runtimeState, scanLog, token, timeoutMs);
                confirmedSecond = await CaptureFirstPairTargetAsync(
                    "second_from_witness", secondPoint, new(visualRow, secondColumn), witnessReturn.ProbeSignatures,
                    window, profile, panelRect, rois, statOffset, panelChangeProbeRect,
                    runtimeState, scanLog, token, timeoutMs);
                RequireSameVisit(witness, witnessReturn);
                RequireSession(window, witnessGeneration);
                confirmedSecond.ConfirmRoundTrip();
                scanLog.WriteEvent("PANEL_RETURN_CONFIRMED",
                    $"logicalRow={logicalRow}, column={secondColumn}, generation={witnessGeneration}, method=first_pair");

                scanLog.WriteEvent("FIRST_PAIR_RECOVERED", $"phase=witness_round_trip, attempt={witnessAttempts}, witnessRow={candidate.VisualRow}, witnessCol={candidate.Column}");
                var result = new FirstPairBootstrapResult(confirmedFirst, confirmedSecond, confirmedSecond.ProbeSignatures, "second");
                confirmedFirst = null;
                confirmedSecond = null;
                return result;
            }
            catch (TimeoutException ex)
            {
                scanLog.WriteEvent("FIRST_PAIR_WITNESS_SKIPPED", $"attempt={witnessAttempts}, visualRow={candidate.VisualRow}, col={candidate.Column}, reason={SanitizeLogValue(ex.Message)}");
            }
            finally
            {
                witness?.Dispose();
                confirmedFirst?.Dispose();
                witnessReturn?.Dispose();
                confirmedSecond?.Dispose();
            }
        }

        // All available witnesses can genuinely be identical.
        return await CapturePairVisitsAsync(new(window, profile, panelRect, rois, statOffset, panelChangeProbeRect,
                runtimeState, scanLog), new(firstPoint, new(visualRow, firstColumn)),
            new(secondPoint, new(visualRow, secondColumn)), logicalRow, false, token);
    }

    private static async Task<PanelCapture> CaptureFirstPairTargetAsync(
        string label,
        System.Drawing.Point clickPoint,
        SelectionGridCell expected,
        ImageSignature[] previousPanelSignatures,
        GameWindow window,
        ScanProfile profile,
        Rectangle panelRect,
        IReadOnlyList<CvRect> rois,
        System.Drawing.Point statOffset,
        Rectangle panelChangeProbeRect,
        ScanRuntimeState runtimeState,
        ScanLog scanLog,
        CancellationToken token,
        int timeoutMs)
    {
        token.ThrowIfCancellationRequested();
        var selectionProbeRect = SelectionProbeRect(window, clickPoint);
        var beforeSelectionSignature = CaptureSelectionSignature(window, selectionProbeRect);
        window.MoveCursor(clickPoint);
        window.LeftClickCurrent();
        var capture = await CaptureStablePanelAsync(
            window, profile, panelRect, rois, statOffset, panelChangeProbeRect,
            previousPanelSignatures, selectionProbeRect, beforeSelectionSignature, runtimeState, scanLog, token,
            postScrollFirstCell: false,
            sceneAdaptivePanelFloorEligible: false,
            timeoutOverrideMs: timeoutMs, expectedSelection: expected);
        scanLog.WriteEvent(
            "FIRST_PAIR_CAPTURED",
            $"target={label}, point={clickPoint}, waitMs={capture.WaitMilliseconds:F1}, visibleRois={capture.VisibleRoiCount}/{rois.Count}, changeMs={FormatOptionalMs(capture.ChangeMilliseconds)}, stableFrames={capture.SelectedStableFrames}/{capture.RequiredStableFrames}, accept={capture.AcceptReason}");
        return capture;
    }

    private static IReadOnlyList<FirstPairWitnessCandidate> BuildFirstPairWitnessCandidates(
        GameWindow window,
        ScanProfile profile,
        PointF offset,
        PointF step,
        int firstVisualRow,
        int firstColumn,
        int secondColumn,
        int maxColumns)
    {
        return FirstPairWitnessPlanner.Build(
                firstVisualRow,
                firstColumn,
                secondColumn,
                maxColumns,
                profile.VisibleRows,
                profile.VisibleColumns)
            .Select(candidate => new FirstPairWitnessCandidate(
                candidate.VisualRow,
                candidate.Column,
                window.ToScreenPoint(new PointF(
                    offset.X + step.X * candidate.Column,
                    offset.Y + step.Y * candidate.VisualRow))))
            .ToArray();
    }

    internal readonly record struct PanelLocation(Point Point, SelectionGridCell Cell);

    internal sealed record PanelContext(IPanelWindow Window, ScanProfile Profile, Rectangle Panel,
        IReadOnlyList<CvRect> Fields, Point StatOffset, Rectangle ChangeProbe, ScanRuntimeState Runtime, ScanLog Log)
    {
        // Scoped to one visual row. Only cells already checked on this viewport are eligible.
        private readonly List<(PanelLocation Location, PanelSnapshot Snapshot)> seen = [];
        internal void Remember(PanelLocation location, PanelCapture capture)
        {
            // Mid-fade dark-trough early captures have dimmer 8x4 probe luminance than settled frames.
            if (capture.EarlyBaseline?.WasEarlyCaptured == true) return;
            seen.Add((location, new PanelSnapshot(capture)));
        }

        internal (PanelLocation Location, PanelSnapshot? Snapshot) FindWitness(PanelCapture current, PanelLocation fallback)
        {
            PanelSnapshot? expected = null;
            for (int i = seen.Count - 1; i >= 0; --i)
            {
                var prior = seen[i];
                if (prior.Snapshot.Epoch != current.Generation) continue;
                if (ProbeChangeDistance(prior.Snapshot.Probes, current.ProbeSignatures) > PanelStrongChangeTolerance)
                    return prior;
                if (prior.Location == fallback) expected = prior.Snapshot;
            }
            return (fallback, expected);
        }
    }

    internal readonly record struct PanelTarget(Point Click, PanelLocation? Neighbor, int Pass, int Row, int Column,
        int Columns, int? LogicalRow);

    internal readonly record struct ClickEvidence(
        ImageSignature[]? Previous,
        Rectangle Region,
        ImageSignature Border,
        S12EarlyBaseline? EarlyBaseline = null,
        bool AllowEarlyCapture = false,
        bool Resampling = false);

    internal static async Task<PanelCapture> CaptureStablePanelWithRetryAsync(PanelContext context,
        PanelTarget target, ClickEvidence evidence, CancellationToken token, bool postScrollFirstCell,
        bool sceneAdaptivePanelFloorEligible, bool firstQueuedItem, bool onlyDisc)
    {
        var (window, profile, panel, fields, offset, change, runtime, log) = context;
        var (_, _, pass, row, col, columns, logicalRow) = target;
        var epoch = window.CaptureGeneration;
        try
        {
            PanelCapture? accepted = null;
            var reselect = false;
            int? waitedEpoch = null;
            if (onlyDisc || !firstQueuedItem && (runtime.LastPanelEpoch is null || runtime.LastPanelEpoch == epoch))
            {
                try
                {
                    accepted = await CaptureStablePanelAsync(window, profile, panel, fields, offset, change,
                        evidence.Previous, evidence.Region, evidence.Border, runtime, log, token,
                        postScrollFirstCell, sceneAdaptivePanelFloorEligible, onlyDisc: onlyDisc,
                        cell: logicalRow.HasValue ? new CellAddress(logicalRow.Value, col) : null,
                        expectedSelection: new(row, col),
                        previousEarlyBaseline: evidence.EarlyBaseline,
                        allowEarlyCapture: evidence.AllowEarlyCapture,
                        resampling: evidence.Resampling);
                    // The first-pair fast path leaves tile 1 selected although tile 2
                    // was queued last. A filtered tile can also change the baseline.
                    if (target.Neighbor.HasValue && runtime.LastQueuedPanel is { } last
                        && !ReferenceEquals(last, evidence.Previous)
                        && ProbeChangeDistance(last, accepted.ProbeSignatures) <= PanelChangeTolerance)
                    {
#if SCANNER_201_OBSERVE
                        runtime.Observe201?.SafeRecordOuterDiscarded("matching_last_queued_panel");
#endif
                        accepted.Dispose();
                        accepted = null;
                    }
                }
                catch (TimeoutException ex) when (!onlyDisc && target.Neighbor.HasValue)
                {
                    reselect = ex is StalePanelException { SelectionLost: true };
                    // Only an unchanged final frame has already waited the full grace
                    // period on this target. Lost selection or a new session starts over.
                    if (ex is StalePanelException { GraceElapsed: true }) waitedEpoch = epoch;
                    string kind = epoch != window.CaptureGeneration ? "PANEL_SESSION_RETRY"
                        : ex is StalePanelException ? "PANEL_STALE_RETRY" : "PANEL_CAPTURE_RETRY";
                    log.WriteEvent(kind, $"pass={pass}, logicalRow={logicalRow}, visualRow={row}, col={col}/{columns}, reason={SanitizeLogValue(ex.Message)}");
                    runtime.PanelStability.MarkSafetyFallback();
#if SCANNER_201_OBSERVE
                    runtime.Observe201?.SafeRecordOuterDiscarded(kind);
#endif
                }
            }

            bool recovered = accepted is null;
            if (recovered && firstQueuedItem)
                log.WriteEvent("FIRST_CELL_REFRESH_REQUIRED", $"pass={pass}, logicalRow={logicalRow}, col={col}/{columns}");
            accepted ??= await VerifyPanelReturnAsync(context, target, token, reselect, waitedEpoch);
            if (recovered && firstQueuedItem)
                log.WriteEvent("FIRST_CELL_REFRESH_READY", $"pass={pass}, logicalRow={logicalRow}, col={col}/{columns}");
            if (runtime.AdaptiveTimingActive && !accepted.SlowReported &&
                runtime.Pacing.Observe(accepted.WaitMilliseconds, accepted.ChangeMilliseconds, recovered, accepted.SawBlank))
                log.WriteEvent("SCAN_PACING", $"pace={runtime.Pacing.Pace}, row={logicalRow}, col={col}");
#if SCANNER_201_OBSERVE
            runtime.Observe201?.SafeRecordOuterAdopted(
                logicalRow, col, accepted.VisibleRoiCount, accepted.Generation, recovered, onlyDisc);
#endif
            return accepted;
        }
        catch (TimeoutException ex)
        {
            throw new PanelCellCaptureException(pass, row, col, columns, logicalRow, onlyDisc ? 1 : 2,
                window, runtime.VisualProfileId, ex);
        }
    }

    private static Rectangle ClampRectangle(Rectangle rect, System.Drawing.Size bounds)
    {
        var left = Math.Clamp(rect.Left, 0, Math.Max(0, bounds.Width - 1));
        var top = Math.Clamp(rect.Top, 0, Math.Max(0, bounds.Height - 1));
        var right = Math.Clamp(rect.Right, left + 1, bounds.Width);
        var bottom = Math.Clamp(rect.Bottom, top + 1, bounds.Height);
        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    private static AdaptivePanelTimingDecision ResolveDefaultPanelTiming(
        ScanProfile profile,
        string captureMode,
        int panelMinAcceptFloorMs = 120,
        PanelFloorMode panelFloorMode = PanelFloorMode.Static,
        int sameRowPanelFloorMs = 105,
        int postScrollPanelFloorMs = 110)
    {
        var captureModeMinimum = string.Equals(captureMode, "dxgi", StringComparison.OrdinalIgnoreCase)
            ? Math.Clamp(panelMinAcceptFloorMs, 90, 120)
            : PanelCaptureTimingPolicy.GdiSafeMinimumAcceptMilliseconds;
        return new AdaptivePanelTimingDecision(
            PanelCaptureTimingPolicy.ResolveSafeMinimumAcceptMilliseconds(
                profile.PanelChangedMinimumAcceptMs,
                panelMinAcceptFloorMs,
                profile.LoadTimeoutMs,
                captureMode),
            PanelCaptureTimingPolicy.SafeRequiredStableFrames,
            0,
            WarmupComplete: false,
            AppliedAdaptiveMinimum: false,
            Reason: "disabled",
            PanelAcceptMode.Safe,
            PostScrollPanelAcceptMode.Safe,
            panelFloorMode,
            captureModeMinimum,
            Math.Clamp(sameRowPanelFloorMs, 100, 120),
            Math.Clamp(postScrollPanelFloorMs, 100, 120),
            "disabled");
    }

    private readonly record struct CellAddress(int Row, int Column);

    private sealed record DetailCandidate(ImageSignature[] Probes, int Visible, int Distance, ImageSignature? Border, long Sequence, bool GridSelected)
    {
        internal static ImageSignature? ReadBorder(IPanelWindow window, Rectangle rect, long sequence, int generation)
        {
            using var crop = window.CropCurrent(rect, sequence, generation);
            return crop is null ? null : new ImageSignature(0, SelectionVisualProbe.CreateSamples(crop), true);
        }

        internal bool Verify(DetailCandidate next, ImageSignature[] baseline, ImageSignature beforeSelection,
            int generation, ScanPace pace, ScanLog log, CapturedFrame image, Rectangle[] fields, CellAddress cell)
        {
            int changedFields = 0;
            for (int i = 2; i < Visible; i++)
                if (PanelChangeEvidence.ConfirmedChange(baseline[i].Text, Probes[i].Text, next.Probes[i].Text, image, fields[i]))
                    changedFields++;

            bool borderOnTarget = Border is { } first && next.Border is { } second
                && SignatureDistance(beforeSelection, first) > PanelChangeTolerance
                && SignatureDistance(beforeSelection, second) > PanelChangeTolerance
                && SignatureDistance(first, second) <= ListStableTolerance;
            bool gridOnTarget = !borderOnTarget && GridSelected && next.GridSelected;
            bool onTarget = borderOnTarget || gridOnTarget;
            var sameSession = baseline[2].Generation == generation && Probes[2].Generation == generation
                && next.Probes[2].Generation == generation;
            var accepted = Sequence > 0 && next.Sequence > Sequence && Distance <= PanelChangeTolerance
                && PanelChangeEvidence.MayAccept(Visible, Math.Min(Distance, next.Distance),
                changedFields, onTarget, sameSession, pace);
            log.WriteEvent("PANEL_DETAIL_CHECK", $"logicalRow={cell.Row}, column={cell.Column}, generation={generation}, sameSession={sameSession}, firstFrame={Sequence}, secondFrame={next.Sequence}, firstDistance={Distance}, changedFields={changedFields}, distance={next.Distance}, fields={Visible}, onTarget={onTarget}, accepted={accepted}, selectionSource={(borderOnTarget ? "border" : gridOnTarget ? "grid_anchor" : "none")}");
            return accepted;
        }
    }

    private sealed record WeakChangeCandidate(byte[]?[] Text, int Visible, long Sequence, int Generation, bool GridSelected);

    internal sealed class PanelGeometry(Rectangle panel, Rectangle change, IReadOnlyList<CvRect> fields,
        IReadOnlyList<string> keys)
    {
        public Rectangle[] Probes { get; } = TranslateProbeRectsToPanel(
            BuildPanelChangeProbeRectsForProbe(PanelProbeScreenRect(panel, change), panel, fields),
            PanelProbeScreenRect(panel, change), panel);
        public Rectangle[] Stable { get; } = BuildPanelStableProbeRects(panel, fields);
        public Rectangle[] TextCore { get; } = BuildTextCoreStableProbeRects(panel, fields);
        public IReadOnlyList<string> Keys => keys;
        public bool Matches(Rectangle area, Rectangle probe, IReadOnlyList<CvRect> rois) =>
            area == panel && probe == change && ReferenceEquals(rois, fields);
    }

    // Panel mode adds a check of the panel surface. Never bypass text stability.
    internal static int SelectStableFrames(bool panelMode, int panel, int text) =>
        panelMode ? Math.Min(panel, text) : text;

    private static async Task<PanelCapture> CaptureStablePanelAsync(
        IPanelWindow window,
        ScanProfile profile,
        Rectangle panelRect,
        IReadOnlyList<CvRect> rois,
        System.Drawing.Point statOffset,
        Rectangle panelChangeProbeRect,
        ImageSignature[]? previousPanelSignatures,
        Rectangle selectionProbeRect,
        ImageSignature beforeSelectionSignature,
        ScanRuntimeState runtimeState,
        ScanLog scanLog,
        CancellationToken token,
        bool postScrollFirstCell,
        bool sceneAdaptivePanelFloorEligible,
        int? timeoutOverrideMs = null, bool onlyDisc = false, CellAddress? cell = null,
        SelectionGridCell? visit = null, SelectionGridCell? expectedSelection = null,
        S12EarlyBaseline? previousEarlyBaseline = null,
        bool allowEarlyCapture = false,
        bool resampling = false)
    {
        var pacing = runtimeState.Pacing;
        var directSelection = onlyDisc || visit.HasValue;
        var timeout = TimeSpan.FromMilliseconds(timeoutOverrideMs.HasValue
            ? Math.Clamp(timeoutOverrideMs.Value, 1, profile.LoadTimeoutMs)
            : pacing.TimeoutMs(profile.LoadTimeoutMs));
        var interval = PanelCaptureTimingPolicy.ResolvePollDelayMilliseconds(
            Math.Max(5, profile.LoadPollMs),
            window.ActiveFrameBackend);
        var panelAcceptMode = runtimeState.PanelProbeHealth.ForceSafe || runtimeState.ProfileHealth.ForceSafePanel
            ? PanelAcceptMode.Safe
            : runtimeState.PanelAcceptMode;
        var postScrollPanelAcceptMode = runtimeState.PanelProbeHealth.ForceSafe || runtimeState.ProfileHealth.ForceSafePanel
            ? PostScrollPanelAcceptMode.Safe
            : runtimeState.PostScrollPanelAcceptMode;
        var panelTiming = runtimeState.AdaptiveTiming?.ResolvePanelTiming(
                profile,
                window.ActiveCaptureMode,
                panelAcceptMode,
                postScrollFirstCell,
                postScrollPanelAcceptMode,
                runtimeState.PanelMinAcceptFloorMs,
                runtimeState.PanelFloorMode,
                sceneAdaptivePanelFloorEligible,
                runtimeState.SameRowPanelMinAcceptFloorMs,
                runtimeState.PostScrollPanelMinAcceptFloorMs)
            ?? ResolveDefaultPanelTiming(profile, window.ActiveCaptureMode, runtimeState.PanelMinAcceptFloorMs, runtimeState.PanelFloorMode, runtimeState.SameRowPanelMinAcceptFloorMs, runtimeState.PostScrollPanelMinAcceptFloorMs);
        if (pacing.Pace != ScanPace.Normal ||
            (postScrollFirstCell && panelTiming.EffectivePostScrollPanelAcceptMode == PostScrollPanelAcceptMode.Safe))
        {
            panelTiming = ResolveDefaultPanelTiming(profile, window.ActiveCaptureMode, runtimeState.PanelMinAcceptFloorMs, runtimeState.PanelFloorMode, runtimeState.SameRowPanelMinAcceptFloorMs, runtimeState.PostScrollPanelMinAcceptFloorMs);
        }
        var stabilityDecision = runtimeState.PanelStability.Resolve();
        var settleDelay = Math.Clamp(profile.PanelSettleDelayMs, Math.Max(1, profile.MinPanelSettleDelayMs), 180);
        var changedMinimumAcceptMs = panelTiming.MinimumAcceptMilliseconds;
        var panelFloorReason = panelTiming.PanelFloorReason;
        var requiredStableFrames = panelTiming.RequiredStableFrames;
        var settling = Stopwatch.GetTimestamp();
        var panelGeneration = window.CaptureGeneration;
        var roiCompleteFrames = 0;
        var layout = runtimeState.Layout;
        if (layout is null || !layout.Matches(panelRect, panelChangeProbeRect, rois))
            layout = runtimeState.Layout = new PanelGeometry(panelRect, panelChangeProbeRect, rois, profile.OrderedRoiKeys());
        var fullPanelProbeRects = layout.Probes;
        var stableProbeRects = stabilityDecision.Source == PanelStabilitySource.TextCore
            ? Array.Empty<Rectangle>() : layout.Stable;
        var textCoreStableProbeRects = layout.TextCore;
#if SCANNER_201_OBSERVE
        runtimeState.Observe201?.SafeSetPixelTraceGeometry(panelRect.Size, rois);
        var observeModeActive = runtimeState.Observe201 is not null;
#else
        const bool observeModeActive = false;
#endif
        var s12Eligible = PanelEarlyCapture201.CanEnableEarlyCapture(
            directSelection: onlyDisc || visit.HasValue,
            onlyDisc: onlyDisc,
            postScrollFirstCell: postScrollFirstCell,
            firstQueuedItem: false,
            resampling: resampling,
            allowEarlyCapture: allowEarlyCapture,
            dxgiActive: string.Equals(window.ActiveCaptureMode, "dxgi", StringComparison.OrdinalIgnoreCase),
            pace: pacing.Pace,
            roisCount: rois.Count,
            fullPanelProbeCount: fullPanelProbeRects.Length,
            beforeBaseline: previousEarlyBaseline,
            panelGeneration: panelGeneration,
            observeModeActive: observeModeActive,
            environmentEligible: runtimeState.IsSpeed201EnvironmentEligible(window));
        var s12State = s12Eligible && previousEarlyBaseline is { } s12Before
            ? new S12EarlyCaptureState(s12Before.Features, panelGeneration, rois, allowDirectSwap: s12Before.WasEarlyCaptured)
            : null;
        var settle = s12Eligible ? Task.CompletedTask : window.DelayAsync(settleDelay, token);
        var initialGate = PanelCaptureGate.Initialize(previousPanelSignatures is not null);
        var sawPanelChange = directSelection || initialGate.SawPanelChange;
        var panelChangedFromBaseline = directSelection;
        var selectionChanged = initialGate.SelectionChanged;
        var selectionEvidenceGate = new PanelTargetEvidenceGate();
        ImageSignature? previousSelectionSignature = null;
        var selectionObservedFrame = -1;
        var selectionStableForObservedFrame = false;
        ImageSignature[]? previousStableProbeSignatures = null;
        ImageSignature[]? previousTextCoreStableProbeSignatures = null;
        // Alternate scratch buffers within this attempt. Accepted signatures are separate.
        ImageSignature[]? spareText = null, sparePanel = null;
        var stableProbeFrames = 0;
        var textCoreStableProbeFrames = 0;
        var weakPanelChange = false;
        var weakPanelChangeDistance = 0;
        var frameCount = 0;
        var captureMilliseconds = 0.0;
        var signatureMilliseconds = 0.0;
        var visibleRoiMilliseconds = 0.0;
        var frameLoopMilliseconds = 0.0;
        var frameToBitmapMilliseconds = 0.0;
        var bitmapCreatedCount = 0;
        double? changeMilliseconds = initialGate.ChangeMilliseconds;
        double? weakPanelChangeMilliseconds = null;
        double? selectionChangeMilliseconds = null;
        double? fullRoiMilliseconds = null;
        double? stableMilliseconds = null;
        double? textCoreStableMilliseconds = null;
        var acceptReason = "changed_stable_full_roi";
        var acceptGateReason = "waiting_for_panel_change";
        var lastVisibleCount = 0;
        var lastReadableRoiCount = -1;
        var roiKeys = layout.Keys;
        var lastRoiVisibility = new VisibleRoiEvaluation(0, roiKeys.FirstOrDefault(), null, false, "not_sampled");
        var unchangedFallbackDelay = TimeSpan.FromMilliseconds(Math.Clamp(
            profile.PanelUnchangedFallbackMs + pacing.ChangeGraceMs,
            Math.Max(1, profile.MinPanelUnchangedFallbackMs),
            profile.LoadTimeoutMs));
        await settle;
        var initialWaitMs = Stopwatch.GetElapsedTime(settling).TotalMilliseconds;
        var start = window.ActiveMilliseconds;
        var initialAcquire = window.AcquireMilliseconds;
#if SCANNER_201_OBSERVE
        var obsCell201 = runtimeState.Observe201?.SafeBeginCell(
            cell?.Row,
            (visit ?? expectedSelection)?.Row ?? 0,
            cell?.Column ?? (visit ?? expectedSelection)?.Column ?? 0,
            postScrollFirstCell,
            directSelection,
            panelGeneration,
            window.ActiveCaptureMode,
            changedMinimumAcceptMs,
            initialWaitMs,
            rois.Count);
#endif
        int sharedReads = 0;
        long selectionFrame = 0;
        var lastPanelFrameSequence = -1L;
        var blankReported = false;
        var slowReported = false;
        var initialPressure = pacing.BeginAttempt();
        void ObserveDelay(double elapsed, bool blank)
        {
            if (!runtimeState.AdaptiveTimingActive || timeoutOverrideMs.HasValue) return;
            if (slowReported)
            {
                if (pacing.Escalate(initialPressure, elapsed, blank))
                {
                    timeout = TimeSpan.FromMilliseconds(pacing.TimeoutMs(profile.LoadTimeoutMs));
                    scanLog.WriteEvent("SCAN_PACING", $"pace={pacing.Pace}, escalated=True, elapsedMs={elapsed:F1}");
                }
                return;
            }
            if (!ScanPacingPolicy.IsDelayedAttempt(elapsed, sawPanelChange, blank)) return;
            slowReported = true;
            if (pacing.Observe(elapsed, sawPanelChange ? changeMilliseconds : elapsed, false, blank))
                scanLog.WriteEvent("SCAN_PACING", $"pace={pacing.Pace}, duringCapture=True, elapsedMs={elapsed:F1}");
            timeout = TimeSpan.FromMilliseconds(pacing.TimeoutMs(profile.LoadTimeoutMs));
            unchangedFallbackDelay = TimeSpan.FromMilliseconds(Math.Min(timeout.TotalMilliseconds,
                Math.Max(unchangedFallbackDelay.TotalMilliseconds, profile.PanelUnchangedFallbackMs + Math.Max(100, pacing.ChangeGraceMs))));
        }
        DetailCandidate? similarCandidate = null;
        bool reviewPending = false;
        int? reviewVisibleCount = null;
        WeakChangeCandidate? weakChangeCandidate = null;
        var cachedUnchangedMilliseconds = 0.0;

        bool ObserveSelectionChange(double elapsed)
        {
            if (selectionEvidenceGate.Stable)
            {
                return true;
            }

            if (selectionObservedFrame == frameCount)
            {
                return selectionStableForObservedFrame;
            }

            if (directSelection)
                return true; // Proven by two direct selection observations, without a change claim.
            using var crop = window.CropCurrent(selectionProbeRect, selectionFrame, panelGeneration);
            if (crop is not null) sharedReads++;
            var currentSelectionSignature = crop is not null
                ? new ImageSignature(0, SelectionVisualProbe.CreateSamples(crop), true)
                : CaptureSelectionSignature(window, selectionProbeRect);
            var changed = SignatureDistance(beforeSelectionSignature, currentSelectionSignature) > PanelChangeTolerance;
            var stableWithPrevious = previousSelectionSignature is not null
                && SignatureDistance(previousSelectionSignature.Value, currentSelectionSignature) <= ListStableTolerance;
            previousSelectionSignature = currentSelectionSignature;
            var stable = selectionEvidenceGate.Observe(changed, stableWithPrevious, elapsed);
            selectionObservedFrame = frameCount;
            selectionStableForObservedFrame = stable;
            selectionChanged = selectionEvidenceGate.Changed;
            selectionChangeMilliseconds = selectionEvidenceGate.ChangeMilliseconds;
            return stable;
        }

        void WriteWeakPanelChangeBlocked(string reason, double elapsed)
        {
            scanLog.WriteEvent(
                "PANEL_WEAK_CHANGE_BLOCKED",
                $"weak_panel_change_blocked_reason={reason}, weakPanelChangeMs={FormatOptionalMs(weakPanelChangeMilliseconds)}, weakPanelChangeDistance={weakPanelChangeDistance}, strongTolerance={PanelStrongChangeTolerance}, elapsedMs={elapsed:F1}, selectionChangeMs={FormatOptionalMs(selectionChangeMilliseconds)}");
        }

        while (window.ActiveMilliseconds - start < timeout.TotalMilliseconds)
        {
            token.ThrowIfCancellationRequested();
            var frameLoop = Stopwatch.StartNew();
            frameCount++;
            var captureWatch = Stopwatch.StartNew();
            using var image = window.CaptureFrame(panelRect);
            captureWatch.Stop();
            captureMilliseconds += captureWatch.Elapsed.TotalMilliseconds;
            var elapsedMilliseconds = (double)(window.ActiveMilliseconds - start);
            if (window.CaptureGeneration != panelGeneration)
            {
#if SCANNER_201_OBSERVE
                runtimeState.Observe201?.SafeFailCell(obsCell201, "capture_generation_changed", window.CaptureGeneration);
#endif
                throw new StalePanelException("截图环境变化，重新确认当前驱动盘。");
            }
            var panelFresh = FrameFreshness.IsDistinctNewFrame(image, lastPanelFrameSequence);
            if (!panelFresh)
            {
#if SCANNER_201_OBSERVE
                runtimeState.Observe201?.SafeRecordFrame(
                    obsCell201, frameCount, elapsedMilliseconds, image, window.CaptureGeneration,
                    isDistinctNewFrame: false, hasPanelSignal: false, sawPanelChange: sawPanelChange,
                    panelChangeDistance: null, selectionChanged: selectionChanged, selectionStable: selectionEvidenceGate.Stable,
                    selectionStableFrames: selectionEvidenceGate.StableFrames, visibleRoiCount: 0, validRoiBoundary: false,
                    roiInvalidReason: "not_distinct_new_frame", roiCompleteFrames: roiCompleteFrames,
                    requiredRoiBoundaryFrames: RequiredRoiBoundaryFrames(lastVisibleCount, rois.Count, requiredStableFrames),
                    textCoreStableFrames: textCoreStableProbeFrames, panelStableFrames: stableProbeFrames,
                    acceptGateReason: "duplicate_or_cached_frame");
#endif
                weakChangeCandidate = null;
                ObserveDelay(elapsedMilliseconds, true);
                frameLoop.Stop();
                frameLoopMilliseconds += frameLoop.Elapsed.TotalMilliseconds;
                if (!sawPanelChange)
                {
                    cachedUnchangedMilliseconds += frameLoop.Elapsed.TotalMilliseconds + interval;
                }

                await window.DelayAsync(interval, token);
                continue;
            }

            selectionFrame = lastPanelFrameSequence = image.FrameSequence;
            var clickElapsedMs = initialWaitMs + elapsedMilliseconds;
            VisibleRoiEvaluation? cachedRoiVisibility = null;
            if (!CellObservation.HasPanelSignal(image))
            {
                var s12NormalDarkTrough = false;
                if (s12State is { IsActive: true } && image is BgraCapturedFrame blankBgra)
                {
                    var blankTrigger = s12State.ObserveFrame(
                        blankBgra, clickElapsedMs, panelGeneration, hasPanelSignal: false, visibleRois: 0, validBoundary: false);
                    s12NormalDarkTrough = blankTrigger.InDarkTrough
                        && clickElapsedMs < PanelEarlyCapture201.DarkTroughMaxBlankElapsedMs;
                }
#if SCANNER_201_OBSERVE
                runtimeState.Observe201?.SafeRecordFrame(
                    obsCell201, frameCount, elapsedMilliseconds, image, window.CaptureGeneration,
                    isDistinctNewFrame: true, hasPanelSignal: false, sawPanelChange: sawPanelChange,
                    panelChangeDistance: null, selectionChanged: selectionChanged, selectionStable: selectionEvidenceGate.Stable,
                    selectionStableFrames: selectionEvidenceGate.StableFrames, visibleRoiCount: 0, validRoiBoundary: false,
                    roiInvalidReason: "blank_or_no_panel_signal", roiCompleteFrames: 0,
                    requiredRoiBoundaryFrames: RequiredRoiBoundaryFrames(0, rois.Count, requiredStableFrames),
                    textCoreStableFrames: 0, panelStableFrames: 0,
                    acceptGateReason: "blank_frame");
#endif
                similarCandidate = null;
                weakChangeCandidate = null;
                if (!s12NormalDarkTrough)
                {
                    ObserveDelay(elapsedMilliseconds, true);
                }
                // Transition frames are never eligible. Don't charge a prolonged
                // blackout against the time spent actually observing unchanged text.
                if (!sawPanelChange) cachedUnchangedMilliseconds += frameLoop.Elapsed.TotalMilliseconds + interval;
                if (!blankReported && !s12NormalDarkTrough && ScanPacingPolicy.IsDelayedBlank(elapsedMilliseconds, sawPanelChange))
                {
                    blankReported = true;
                    s12State?.Disable("delayed_blank");
                    scanLog.WriteEvent("PANEL_BLANK_RETRY", $"elapsedMs={elapsedMilliseconds:F1}, backend={image.BackendName}");
                }
                previousStableProbeSignatures = previousTextCoreStableProbeSignatures = null;
                stableProbeFrames = textCoreStableProbeFrames = roiCompleteFrames = 0;
                lastReadableRoiCount = -1;
                frameLoopMilliseconds += frameLoop.Elapsed.TotalMilliseconds;
                if (blankReported && interval == 0)
                {
                    await window.DelayAsync(12, token);
                    if (!sawPanelChange) cachedUnchangedMilliseconds += 12;
                }
                else await window.DelayAsync(interval, token);
                continue;
            }

            ImageSignature[]? changeProbeSignatures = null;
            if (s12State is { IsActive: true } && image is BgraCapturedFrame s12Bgra)
            {
                S12EarlyTrigger s12Trigger;
                if (!s12State.SawDarkTrough && !s12State.AllowDirectSwap)
                {
                    s12Trigger = s12State.ObserveFrame(
                        s12Bgra, clickElapsedMs, panelGeneration, hasPanelSignal: true, visibleRois: 0, validBoundary: false);
                }
                else
                {
                    var s12VisWatch = Stopwatch.StartNew();
                    cachedRoiVisibility = EvaluateVisibleRois(
                        image,
                        rois,
                        roiKeys,
                        statOffset,
                        (profile.VisualProbes ?? new VisualProbeOptions()).RowPresence ?? new RowPresenceProbePolicy());
                    s12VisWatch.Stop();
                    visibleRoiMilliseconds += s12VisWatch.Elapsed.TotalMilliseconds;
                    s12Trigger = s12State.ObserveFrame(
                        s12Bgra, clickElapsedMs, panelGeneration, hasPanelSignal: true,
                        cachedRoiVisibility.Count, cachedRoiVisibility.ValidBoundary);
                }

                if (s12Trigger.Triggered)
                {
                    ObserveSelectionChange(elapsedMilliseconds);
                    if (selectionEvidenceGate.Stable)
                    {
                        if (runtimeState.Continuity is { } s12Continuity
                            && !await s12Continuity.StillCurrentAsync(image.FrameSequence, panelGeneration, token, "panel"))
                        {
                            s12State.Disable("continuity_lost");
                            previousStableProbeSignatures = previousTextCoreStableProbeSignatures = null;
                            stableProbeFrames = textCoreStableProbeFrames = roiCompleteFrames = 0;
                            lastReadableRoiCount = -1;
                            similarCandidate = null;
                            reviewPending = false;
                            reviewVisibleCount = null;
                            weakChangeCandidate = null;
                            throw new StalePanelException("位置已恢复，需复访当前驱动盘。");
                        }

                        var s12ProbeSignatures = CreateSignatures(image, fullPanelProbeRects);
                        if (previousPanelSignatures is { Length: > 0 } s12Ref
                            && PanelMovedWithoutEdit(image, fullPanelProbeRects, s12Ref, s12ProbeSignatures))
                        {
                            s12State.Disable("rigid_shift");
                            changeProbeSignatures = s12ProbeSignatures;
                        }
                        else
                        {
                            if (expectedSelection.HasValue && runtimeState.Positions is not null
                                && !SelectedAt(window, profile, expectedSelection.Value, image.FrameSequence, panelGeneration, runtimeState))
                            {
                                s12State.Disable("selection_lost");
                                throw new StalePanelException("读取详情时目标驱动盘的选中位置发生变化。") { SelectionLost = true };
                            }

                            if (panelGeneration != window.CaptureGeneration)
                            {
                                s12State.Disable("session_changed");
                                throw new StalePanelException("截图环境变化，重新确认当前驱动盘。");
                            }

                            for (var i = 2; i < s12Trigger.Branch; i++)
                            {
                                s12ProbeSignatures[i] = s12ProbeSignatures[i] with
                                {
                                    Text = PanelChangeEvidence.Read(image, fullPanelProbeRects[i]),
                                    Generation = panelGeneration
                                };
                            }

                            var s12BaselineWasEarly = !s12Trigger.IsDirectSwap;
                            var s12EarlyBaseline = s12Trigger.Branch == PanelEarlyCapture201.RequiredRoiCount
                                && s12Trigger.ActiveFeatures is { Length: PanelEarlyCapture201.RequiredRoiCount } fullFeatures
                                ? new S12EarlyBaseline(fullFeatures, panelGeneration, WasEarlyCaptured: s12BaselineWasEarly)
                                : PanelEarlyCapture201.ExtractBaseline(s12Bgra, rois, panelGeneration, wasEarlyCaptured: s12BaselineWasEarly);

                            var s12Mode = s12Trigger.IsDirectSwap ? "direct_swap" : "dark_trough";
                            var s12AcceptReason = s12Trigger.IsDirectSwap
                                ? (s12Trigger.Branch == 12 ? "s12_direct_12roi" : "s12_direct_10roi")
                                : (s12Trigger.Branch == 12 ? "s12_early_12roi" : "s12_early_10roi");
                            var s12Proof = cell is { Row: > 0 } proofCell
                                ? new S12EarlyCaptureProof(
                                    s12Mode,
                                    proofCell.Row,
                                    proofCell.Column,
                                    s12Trigger.Branch,
                                    s12Trigger.DarkTroughSequence,
                                    s12Trigger.FirstFrameSequence,
                                    s12Trigger.SecondFrameSequence,
                                    s12Trigger.ThirdFrameSequence,
                                    s12Trigger.MinPairIoU,
                                    s12Trigger.ChangedRoisVsBefore,
                                    s12Trigger.MinActiveContrast,
                                    s12Trigger.Roi10Contrast,
                                    s12Trigger.Roi11Contrast,
                                    s12Trigger.ClickElapsedMs,
                                    panelGeneration)
                                : null;

                            var s12BitmapWatch = Stopwatch.StartNew();
                            var s12AcceptedImage = image.ToBitmap();
                            s12BitmapWatch.Stop();
                            frameToBitmapMilliseconds += s12BitmapWatch.Elapsed.TotalMilliseconds;
                            bitmapCreatedCount++;
                            frameLoop.Stop();
                            frameLoopMilliseconds += frameLoop.Elapsed.TotalMilliseconds;

                            var s12WaitMs = (double)(window.ActiveMilliseconds - start);
                            return new PanelCapture(
                                s12AcceptedImage,
                                s12Trigger.Branch,
                                s12WaitMs,
                                usedFallback: false,
                                s12ProbeSignatures,
                                frameCount,
                                changeMilliseconds ?? elapsedMilliseconds,
                                selectionChangeMilliseconds,
                                fullRoiMilliseconds ?? elapsedMilliseconds,
                                stableMilliseconds ?? elapsedMilliseconds,
                                textCoreStableMilliseconds ?? elapsedMilliseconds,
                                stabilityDecision.SourceName,
                                stabilityDecision.Reason,
                                captureMilliseconds,
                                signatureMilliseconds,
                                visibleRoiMilliseconds,
                                frameLoopMilliseconds,
                                frameToBitmapMilliseconds,
                                bitmapCreatedCount,
                                changedMinimumAcceptMs,
                                requiredStableFrames,
                                panelTiming.SampleCount,
                                panelTiming.Reason,
                                s12AcceptReason,
                                panelTiming.EffectivePanelAcceptMode,
                                panelTiming.EffectivePostScrollPanelAcceptMode,
                                panelTiming.PanelFloorMode,
                                panelTiming.PanelMinAcceptFloorMs,
                                panelTiming.SameRowPanelFloorMs,
                                panelTiming.PostScrollPanelFloorMs,
                                panelFloorReason,
                                CalculateFloorWaitLimitedMilliseconds(changedMinimumAcceptMs, elapsedMilliseconds, elapsedMilliseconds, elapsedMilliseconds),
                                s12WaitMs - changedMinimumAcceptMs,
                                roiCompleteFrames: s12Trigger.IsDirectSwap ? 3 : 2,
                                selectedStableFrames: Math.Max(2, selectionEvidenceGate.StableFrames),
                                targetSelectionStableFrames: selectionEvidenceGate.StableFrames,
                                TargetVerificationKind.ChangedText,
                                "ready")
                            {
                                Generation = panelGeneration,
                                InitialWaitMs = initialWaitMs,
                                SharedReads = sharedReads,
                                SawBlank = blankReported,
                                SlowReported = slowReported,
                                AcquireMs = Math.Max(0, window.AcquireMilliseconds - initialAcquire),
                                EarlyBaseline = s12EarlyBaseline,
                                EarlyCaptureProof = s12Proof
                            };
                        }
                    }
                }
            }

            var signatureWatch = Stopwatch.StartNew();
            var fullPanelChangeDistance = 0;
#if SCANNER_201_OBSERVE
            int? obsChangeDistance = null;
#endif
            if (!sawPanelChange && previousPanelSignatures is not null && image.IsNewFrame)
            {
                changeProbeSignatures = CreateSignatures(image, fullPanelProbeRects);
                fullPanelChangeDistance = ProbeChangeDistance(previousPanelSignatures, changeProbeSignatures);
#if SCANNER_201_OBSERVE
                obsChangeDistance = fullPanelChangeDistance;
#endif
                var strongPanelChange = PanelCaptureGate.LatchStrongChange(
                    panelChangedFromBaseline,
                    fullPanelChangeDistance,
                    elapsedMilliseconds,
                    PanelStrongChangeTolerance,
                    MinReliablePanelChangeMs);
                if (strongPanelChange)
                {
                    sawPanelChange = true;
                    panelChangedFromBaseline = true;
                    changeMilliseconds ??= elapsedMilliseconds;
                }
                else if (fullPanelChangeDistance > PanelChangeTolerance)
                {
                    weakPanelChange = true;
                    weakPanelChangeDistance = Math.Max(weakPanelChangeDistance, fullPanelChangeDistance);
                    weakPanelChangeMilliseconds ??= elapsedMilliseconds;
                    ObserveSelectionChange(elapsedMilliseconds);
                }
            }

            if (!sawPanelChange && !directSelection && previousPanelSignatures is { Length: 12 } weakBaseline
                && image is BgraCapturedFrame && !postScrollFirstCell && !blankReported
                && changeProbeSignatures is not null && fullPanelChangeDistance > 0
                && elapsedMilliseconds >= MinReliablePanelChangeMs)
            {
                ObserveSelectionChange(elapsedMilliseconds);
                if (selectionEvidenceGate.Stable && image.FrameSequence > 0)
                {
                    var roiVis = EvaluateVisibleRois(
                        image,
                        rois,
                        roiKeys,
                        statOffset,
                        (profile.VisualProbes ?? new VisualProbeOptions()).RowPresence ?? new RowPresenceProbePolicy());
                    if (roiVis.ValidBoundary && roiVis.Count is 10 or 12
                        && weakBaseline[roiVis.Count - 1].Text is not null
                        && (roiVis.Count == 12 || weakBaseline[10].Text is null))
                    {
                        byte[]?[] curText = new byte[roiVis.Count][];
                        for (int i = 2; i < roiVis.Count; i++)
                            curText[i] = PanelChangeEvidence.Read(image, fullPanelProbeRects[i]);
                        var gridOk = !expectedSelection.HasValue || SelectedAt(window, profile, expectedSelection.Value,
                            image.FrameSequence, panelGeneration, runtimeState);
                        if (weakChangeCandidate is null || weakChangeCandidate.Visible != roiVis.Count
                            || weakChangeCandidate.Generation != panelGeneration)
                        {
                            weakChangeCandidate = new WeakChangeCandidate(curText, roiVis.Count, image.FrameSequence,
                                panelGeneration, gridOk);
                        }
                        else if (image.FrameSequence > weakChangeCandidate.Sequence)
                        {
                            var changedFields = 0;
                            for (int i = 2; i < roiVis.Count; i++)
                                if (PanelChangeEvidence.ConfirmedChange(weakBaseline[i].Text, weakChangeCandidate.Text[i], curText[i], image, fullPanelProbeRects[i]))
                                    changedFields++;
                            if (changedFields >= 1 && weakChangeCandidate.GridSelected && gridOk
                                && !PanelMovedWithoutEdit(image, fullPanelProbeRects, weakBaseline, changeProbeSignatures))
                            {
                                sawPanelChange = true;
                                panelChangedFromBaseline = true;
                                changeMilliseconds ??= elapsedMilliseconds;
                                scanLog.WriteEvent("PANEL_WEAK_CHANGE_CONFIRMED",
                                    $"distance={fullPanelChangeDistance}, changedFields={changedFields}, fields={roiVis.Count}, firstFrame={weakChangeCandidate.Sequence}, secondFrame={image.FrameSequence}, elapsedMs={elapsedMilliseconds:F1}");
                            }
                            else
                            {
                                weakChangeCandidate = new WeakChangeCandidate(curText, roiVis.Count, image.FrameSequence,
                                    panelGeneration, gridOk);
                            }
                        }
                    }
                    else
                    {
                        weakChangeCandidate = null;
                    }
                }
                else
                {
                    weakChangeCandidate = null;
                }
            }
            else if (!sawPanelChange && fullPanelChangeDistance == 0)
            {
                weakChangeCandidate = null;
            }

            ObserveDelay(elapsedMilliseconds, false);
            if (!sawPanelChange && previousPanelSignatures is not null)
            {
                ObserveSelectionChange(elapsedMilliseconds);
                signatureMilliseconds += signatureWatch.Elapsed.TotalMilliseconds;
#if SCANNER_201_OBSERVE
                runtimeState.Observe201?.SafeRecordFrame(
                    obsCell201, frameCount, elapsedMilliseconds, image, window.CaptureGeneration,
                    isDistinctNewFrame: true, hasPanelSignal: true, sawPanelChange: false,
                    panelChangeDistance: obsChangeDistance, selectionChanged: selectionChanged,
                    selectionStable: selectionEvidenceGate.Stable, selectionStableFrames: selectionEvidenceGate.StableFrames,
                    visibleRoiCount: 0, validRoiBoundary: false, roiInvalidReason: "before_panel_change",
                    roiCompleteFrames: 0, requiredRoiBoundaryFrames: requiredStableFrames,
                    textCoreStableFrames: 0, panelStableFrames: 0, acceptGateReason: "waiting_for_panel_change");
#endif
                var unchangedMs = window.ActiveMilliseconds - start - cachedUnchangedMilliseconds;
                // An early border change does not imply a completed detail update.
                if (unchangedMs >= Math.Max(unchangedFallbackDelay.TotalMilliseconds, DetailGraceMs))
                {
                    if (weakPanelChange) WriteWeakPanelChangeBlocked("no_detail_change", elapsedMilliseconds);
#if SCANNER_201_OBSERVE
                    runtimeState.Observe201?.SafeFailCell(obsCell201, "stale_panel_no_change", window.CaptureGeneration);
#endif
                    throw new StalePanelException("详情面板未检测到变化，需重新确认。");
                }
                frameLoopMilliseconds += frameLoop.Elapsed.TotalMilliseconds;
                await window.DelayAsync(interval, token);
                continue;
            }

            if (stableProbeRects.Length > 0)
            {
                var stableProbeSignatures = CreateSignatures(image, stableProbeRects, sparePanel);
                stableProbeFrames = previousStableProbeSignatures is not null
                    && AreProbesStable(previousStableProbeSignatures, stableProbeSignatures)
                        ? stableProbeFrames + 1
                        : 0;
                sparePanel = previousStableProbeSignatures;
                previousStableProbeSignatures = stableProbeSignatures;
                if (stableProbeFrames >= requiredStableFrames)
                {
                    stableMilliseconds ??= elapsedMilliseconds;
                }
            }

            {
                var textCoreStableProbeSignatures = CreateSignatures(image, textCoreStableProbeRects, spareText);
                textCoreStableProbeFrames = previousTextCoreStableProbeSignatures is not null
                    && AreProbesStable(previousTextCoreStableProbeSignatures, textCoreStableProbeSignatures)
                        ? textCoreStableProbeFrames + 1
                        : 0;
                spareText = previousTextCoreStableProbeSignatures;
                previousTextCoreStableProbeSignatures = textCoreStableProbeSignatures;
                if (textCoreStableProbeFrames >= requiredStableFrames)
                {
                    textCoreStableMilliseconds ??= elapsedMilliseconds;
                    if (stabilityDecision.Source == PanelStabilitySource.TextCore)
                    {
                        stableMilliseconds ??= elapsedMilliseconds;
                    }
                }
            }
            ObserveSelectionChange(elapsedMilliseconds);
            signatureWatch.Stop();
            signatureMilliseconds += signatureWatch.Elapsed.TotalMilliseconds;

            ImageSignature[] EnsureCurrentChangeProbeSignatures()
            {
                if (changeProbeSignatures is not null)
                {
                    return changeProbeSignatures;
                }

                var baselineWatch = Stopwatch.StartNew();
                changeProbeSignatures = CreateSignatures(image, fullPanelProbeRects);
                baselineWatch.Stop();
                signatureMilliseconds += baselineWatch.Elapsed.TotalMilliseconds;
                return changeProbeSignatures;
            }

            var visibleWatch = Stopwatch.StartNew();
            var roiVisibility = cachedRoiVisibility ?? EvaluateVisibleRois(
                image,
                rois,
                roiKeys,
                statOffset,
                (profile.VisualProbes ?? new VisualProbeOptions()).RowPresence ?? new RowPresenceProbePolicy());
            var visibleCount = roiVisibility.Count;
            lastVisibleCount = visibleCount;
            lastRoiVisibility = roiVisibility;
            if (cachedRoiVisibility is null)
            {
                visibleWatch.Stop();
                visibleRoiMilliseconds += visibleWatch.Elapsed.TotalMilliseconds;
            }
            else
            {
                visibleWatch.Stop();
            }
            if (roiVisibility.ValidBoundary)
            {
                roiCompleteFrames = lastReadableRoiCount == visibleCount
                    ? roiCompleteFrames + 1
                    : 1;
                lastReadableRoiCount = visibleCount;
                var requiredLayoutFrames = RequiredRoiBoundaryFrames(visibleCount, rois.Count, requiredStableFrames);
                if (roiCompleteFrames >= requiredLayoutFrames)
                {
                    fullRoiMilliseconds ??= elapsedMilliseconds;
                }
            }
            else
            {
                roiCompleteFrames = 0;
                lastReadableRoiCount = -1;
                weakChangeCandidate = null;
            }

            if (visibleCount > 0)
            {
                var requiredRoiCompleteFrames = RequiredRoiBoundaryFrames(visibleCount, rois.Count, requiredStableFrames);
                var panelReadable = roiVisibility.ValidBoundary && roiCompleteFrames >= requiredRoiCompleteFrames;
                var panelSelectedStableFrames = SelectStableFrames(stabilityDecision.Source == PanelStabilitySource.Panel,
                    stableProbeFrames, textCoreStableProbeFrames);
                var adaptiveEarlyEvidence = panelTiming.EffectivePanelAcceptMode == PanelAcceptMode.AdaptiveEarlyFullRoi
                    && stabilityDecision.Source == PanelStabilitySource.TextCore
                    && !directSelection && !slowReported;
                var effectiveRequiredStableFrames = adaptiveEarlyEvidence
                    ? 1
                    : requiredStableFrames;
                var selectedStableFrames = adaptiveEarlyEvidence
                    ? roiCompleteFrames
                    : panelSelectedStableFrames;
                var stableEnough = selectedStableFrames >= effectiveRequiredStableFrames
                    && (directSelection || selectionEvidenceGate.Stable);
                var roiEnough = panelReadable;
                acceptGateReason = !panelChangedFromBaseline
                    ? "waiting_for_panel_change"
                    : !directSelection && !selectionEvidenceGate.Stable
                        ? "waiting_for_target_selection_stability"
                        : !roiVisibility.ValidBoundary
                        ? roiVisibility.InvalidReason
                        : roiCompleteFrames < requiredRoiCompleteFrames
                            ? "waiting_for_variable_roi_stability"
                            : !stableEnough
                                ? "waiting_for_stable_frame"
                                : elapsedMilliseconds < changedMinimumAcceptMs
                                    ? "before_min_accept"
                                    : "ready";
                if (acceptGateReason != "ready") similarCandidate = null;
#if SCANNER_201_OBSERVE
                runtimeState.Observe201?.SafeRecordFrame(
                    obsCell201, frameCount, elapsedMilliseconds, image, window.CaptureGeneration,
                    isDistinctNewFrame: true, hasPanelSignal: true, sawPanelChange: sawPanelChange,
                    panelChangeDistance: obsChangeDistance, selectionChanged: selectionChanged,
                    selectionStable: directSelection || selectionEvidenceGate.Stable,
                    selectionStableFrames: directSelection ? 2 : selectionEvidenceGate.StableFrames,
                    visibleRoiCount: visibleCount, validRoiBoundary: roiVisibility.ValidBoundary,
                    roiInvalidReason: roiVisibility.InvalidReason, roiCompleteFrames: roiCompleteFrames,
                    requiredRoiBoundaryFrames: requiredRoiCompleteFrames,
                    textCoreStableFrames: textCoreStableProbeFrames, panelStableFrames: stableProbeFrames,
                    acceptGateReason: acceptGateReason);
#endif
                if (roiEnough
                    && panelChangedFromBaseline
                    && elapsedMilliseconds >= changedMinimumAcceptMs
                    && stableEnough)
                {
                    // Verify while this exact panel is still the latest frame, before
                    // any anchor capture, witness click or quality recheck. A transient
                    // displacement invalidates every accumulated frame in this sample.
                    if (runtimeState.Continuity is { } continuity
                        && !await continuity.StillCurrentAsync(image.FrameSequence, panelGeneration, token, "panel"))
                    {
                        s12State?.Disable("continuity_lost");
                        previousStableProbeSignatures = previousTextCoreStableProbeSignatures = null;
                        stableProbeFrames = textCoreStableProbeFrames = roiCompleteFrames = 0;
                        lastReadableRoiCount = -1;
                        similarCandidate = null;
                        reviewPending = false;
                        reviewVisibleCount = null;
                        weakChangeCandidate = null;
                        if (!directSelection)
                            throw new StalePanelException("位置已恢复，需复访当前驱动盘。");
                        await window.DelayAsync(Math.Max(25, interval), token);
                        continue;
                    }
                    var acceptedProbeSignatures = EnsureCurrentChangeProbeSignatures();
                    if (!directSelection && previousPanelSignatures is { Length: > 0 } reference &&
                        PanelMovedWithoutEdit(image, fullPanelProbeRects, reference, acceptedProbeSignatures))
                    {
                        similarCandidate = null;
                        if (elapsedMilliseconds >= DetailGraceMs)
                            throw new StalePanelException("详情变化仅有位置平移，需独立复访。");
                        acceptGateReason = "waiting_for_panel_after_shift";
                        await window.DelayAsync(Math.Max(10, interval), token);
                        continue;
                    }
                    var finalDistanceFromBaseline = previousPanelSignatures is not null
                        ? ProbeChangeDistance(previousPanelSignatures, acceptedProbeSignatures)
                        : int.MaxValue;
                    if (!directSelection
                        && previousEarlyBaseline is { WasEarlyCaptured: true } eb
                        && eb.Generation == panelGeneration
                        && image is BgraCapturedFrame bgraFinal
                        && visibleCount is 10 or 12
                        && rois.Count == PanelEarlyCapture201.RequiredRoiCount)
                    {
                        var changedGlyphRois = PanelEarlyCapture201.CountChangedRois(eb.Features, bgraFinal, rois, visibleCount);
                        if (changedGlyphRois == 0)
                        {
                            finalDistanceFromBaseline = 0;
                        }
                    }
                    // Save dense text samples only at acceptance, never for animation frames.
                    var canCompare = runtimeState.Positions is not null && image is BgraCapturedFrame && visibleCount is 10 or 12
                        && fullPanelProbeRects.Length == rois.Count && rois.Count == 12;
                    if (canCompare)
                    {
                        for (int i = 2; i < visibleCount; i++)
                            acceptedProbeSignatures[i] = acceptedProbeSignatures[i] with
                            {
                                Text = PanelChangeEvidence.Read(image, fullPanelProbeRects[i]),
                                Generation = panelGeneration
                            };
                    }
                    var requireWitness = PanelChangeEvidence.NeedsReview(reviewPending,
                        PanelCaptureGate.RequiresNeighborRoundTripForFinalFrame(
                            previousPanelSignatures is not null, false, false, finalDistanceFromBaseline, PanelChangeTolerance));
                    if (requireWitness && PanelChangeEvidence.CanContinue(reviewPending, reviewVisibleCount, visibleCount)
                        && cell is { } address && canCompare && previousPanelSignatures is { Length: 12 } baseline
                        && baseline[visibleCount - 1].Text is not null && (visibleCount == 12 || baseline[10].Text is null)
                        && selectionEvidenceGate.Stable && !postScrollFirstCell && !blankReported && !adaptiveEarlyEvidence && !slowReported
                        && finalDistanceFromBaseline > 0 && pacing.Pace != ScanPace.Slow)
                    {
                        // Check text and selection on two distinct ready frames.
                        // A zero-distance pair always retains the neighbour round trip.
                        var border = DetailCandidate.ReadBorder(window, selectionProbeRect, selectionFrame, panelGeneration);
                        bool borderMoved = border is { } b && SignatureDistance(beforeSelectionSignature, b) > PanelChangeTolerance;
                        bool gridSelected = !borderMoved && expectedSelection.HasValue
                            && SelectedAt(window, profile, expectedSelection.Value, selectionFrame, panelGeneration, runtimeState);
                        var next = new DetailCandidate(acceptedProbeSignatures, visibleCount, finalDistanceFromBaseline,
                            border, selectionFrame, gridSelected);
                        if (similarCandidate is null)
                        {
                            reviewPending = true;
                            reviewVisibleCount = visibleCount;
                            similarCandidate = next;
                            frameLoopMilliseconds += frameLoop.Elapsed.TotalMilliseconds;
                            await window.DelayAsync(interval, token);
                            continue;
                        }
                        requireWitness = !similarCandidate.Verify(next, baseline, beforeSelectionSignature,
                            window.CaptureGeneration, pacing.Pace, scanLog, image, fullPanelProbeRects, address);
                        if (requireWitness && elapsedMilliseconds < DetailGraceMs)
                        {
                            similarCandidate = null;
                            frameLoopMilliseconds += frameLoop.Elapsed.TotalMilliseconds;
                            await window.DelayAsync(Math.Max(interval, 20), token);
                            continue;
                        }
                    }
                    if (requireWitness)
                    {
                        if (elapsedMilliseconds < DetailGraceMs
                            && PanelChangeEvidence.CanContinue(reviewPending, reviewVisibleCount, visibleCount))
                        {
                            frameLoopMilliseconds += frameLoop.Elapsed.TotalMilliseconds;
                            await window.DelayAsync(Math.Max(interval, 25), token);
                            continue;
                        }
                        scanLog.WriteEvent(
                            "PANEL_FINAL_FRAME_UNCHANGED",
                            $"elapsedMs={elapsedMilliseconds:F1}, changeMs={FormatOptionalMs(changeMilliseconds)}, finalDistance={finalDistanceFromBaseline}, tolerance={PanelChangeTolerance}, quickAccept=False");
                        throw new StalePanelException("详情面板最终稳定帧与上一件一致，需执行邻格往返确认。")
                            { GraceElapsed = elapsedMilliseconds >= DetailGraceMs };
                    }

                    if (directSelection || (expectedSelection.HasValue && runtimeState.Positions is not null))
                    {
                        var expected = visit ?? expectedSelection ?? new SelectionGridCell(1, 1);
                        if (!SelectedAt(window, profile, expected, image.FrameSequence, panelGeneration, runtimeState))
                            throw new StalePanelException("读取详情时目标驱动盘的选中位置发生变化。") { SelectionLost = true };
                    }
                    if (panelGeneration != window.CaptureGeneration)
                        throw new StalePanelException("截图环境变化，重新确认当前驱动盘。");
                    if (similarCandidate is not null) acceptReason = "aligned_text_confirmed_full_roi";
                    var bitmapWatch = Stopwatch.StartNew();
                    var acceptedImage = image.ToBitmap();
                    bitmapWatch.Stop();
                    frameToBitmapMilliseconds += bitmapWatch.Elapsed.TotalMilliseconds;
                    bitmapCreatedCount++;
                    frameLoop.Stop();
                    frameLoopMilliseconds += frameLoop.Elapsed.TotalMilliseconds;
                    var finalAcceptReason = stabilityDecision.Source == PanelStabilitySource.TextCore
                        ? acceptReason.Replace("stable", "text_core_stable", StringComparison.Ordinal)
                        : acceptReason;
                    if (adaptiveEarlyEvidence)
                    {
                        finalAcceptReason = panelTiming.EffectivePostScrollPanelAcceptMode == PostScrollPanelAcceptMode.AdaptiveAfterScroll
                            ? "adaptive_after_scroll"
                            : "adaptive_early_full_roi";
                    }

                    var waitMilliseconds = (double)(window.ActiveMilliseconds - start);
                    var targetVerificationKind = onlyDisc ? TargetVerificationKind.SingleDisc
                        : TargetVerificationKind.ChangedText;
#if SCANNER_201_OBSERVE
                    runtimeState.Observe201?.SafeRecordInnerSampleAccepted(
                        obsCell201, waitMilliseconds, visibleCount, finalAcceptReason,
                        targetVerificationKind.ToString(), panelGeneration, blankReported);
#endif
                    var normalEarlyBaseline = image is BgraCapturedFrame bgraAccepted
                        && rois.Count == PanelEarlyCapture201.RequiredRoiCount
                        ? PanelEarlyCapture201.ExtractBaseline(bgraAccepted, rois, panelGeneration, wasEarlyCaptured: false)
                        : null;
                    return new PanelCapture(acceptedImage, visibleCount, waitMilliseconds, usedFallback: false, acceptedProbeSignatures, frameCount, changeMilliseconds, selectionChangeMilliseconds, fullRoiMilliseconds, stableMilliseconds, textCoreStableMilliseconds, stabilityDecision.SourceName, stabilityDecision.Reason, captureMilliseconds, signatureMilliseconds, visibleRoiMilliseconds, frameLoopMilliseconds, frameToBitmapMilliseconds, bitmapCreatedCount, changedMinimumAcceptMs, requiredStableFrames, panelTiming.SampleCount, panelTiming.Reason, finalAcceptReason, panelTiming.EffectivePanelAcceptMode, panelTiming.EffectivePostScrollPanelAcceptMode, panelTiming.PanelFloorMode, panelTiming.PanelMinAcceptFloorMs, panelTiming.SameRowPanelFloorMs, panelTiming.PostScrollPanelFloorMs, panelFloorReason, CalculateFloorWaitLimitedMilliseconds(changedMinimumAcceptMs, changeMilliseconds, fullRoiMilliseconds, stableMilliseconds), waitMilliseconds - changedMinimumAcceptMs, roiCompleteFrames, selectedStableFrames, directSelection ? 2 : selectionEvidenceGate.StableFrames, targetVerificationKind, acceptGateReason)
                    {
                        Generation = panelGeneration, InitialWaitMs = initialWaitMs, SharedReads = sharedReads, SawBlank = blankReported, SlowReported = slowReported,
                        AcquireMs = Math.Max(0, window.AcquireMilliseconds - initialAcquire),
                        EarlyBaseline = normalEarlyBaseline
                    };
                }

            }
            else
            {
                roiCompleteFrames = 0;
                similarCandidate = null;
            }

            frameLoop.Stop();
            frameLoopMilliseconds += frameLoop.Elapsed.TotalMilliseconds;
            await window.DelayAsync(interval, token);
        }

        var timeoutException = new PanelCaptureTimeoutException(
            lastVisibleCount,
            rois.Count,
            lastRoiVisibility.FirstMissingRoi,
            lastRoiVisibility.FirstMissingProbe,
            acceptGateReason,
            sawPanelChange,
            selectionChanged,
            Math.Max(stableProbeFrames, textCoreStableProbeFrames),
            requiredStableFrames,
            frameCount);
        scanLog.WriteEvent(
            "PANEL_CAPTURE_TIMEOUT",
            $"visibleRois={timeoutException.VisibleRois}/{timeoutException.TotalRois}, firstMissingRoi={timeoutException.FirstMissingRoi ?? "none"}, referenceLuma={FormatOptionalInt(timeoutException.ReferenceLuma)}, candidateLuma={FormatOptionalInt(timeoutException.CandidateLuma)}, lumaDelta={FormatOptionalInt(timeoutException.LumaDelta)}, allowedLumaDelta={FormatOptionalInt(timeoutException.AllowedLumaDelta)}, edgeDensityPermille={FormatOptionalInt(timeoutException.EdgeDensityPermille)}, minimumEdgeDensityPermille={FormatOptionalInt(timeoutException.MinimumEdgeDensityPermille)}, acceptGateReason={timeoutException.AcceptGateReason}, sawPanelChange={timeoutException.SawPanelChange}, selectionChanged={timeoutException.SelectionChanged}, stableFrames={timeoutException.StableFrames}/{timeoutException.RequiredStableFrames}, frameCount={timeoutException.FrameCount}, captureMode={window.ActiveCaptureMode}");
#if SCANNER_201_OBSERVE
        runtimeState.Observe201?.SafeFailCell(obsCell201, $"timeout:{timeoutException.AcceptGateReason}", window.CaptureGeneration);
#endif
        throw timeoutException;
    }

    private static bool SelectedAt(IPanelWindow window, ScanProfile profile, SelectionGridCell expected,
        long sequence, int generation, ScanRuntimeState runtime)
    {
        var start = Stopwatch.GetTimestamp();
        var grid = window.ToScreenRectangle(profile.Rectangle("listGridRect"));
        var crop = window.CropCurrent(grid, sequence, generation);
        using var current = crop ?? window.CaptureStaticFrame(grid);
        var selected = SelectionAnchorDetector.FindUnique(current,
            SelectionAnchorGeometry.FromProfile(profile, window.ClientScreenRect, grid),
            profile.VisualProbes?.SelectionAnchor ?? new SelectionAnchorPolicy());
        runtime.GridChecks++;
        if (crop is not null) runtime.GridCrops++;
        runtime.GridTime += Stopwatch.GetElapsedTime(start);
        return window.CaptureGeneration == generation && selected is { Unique: true } &&
            selected.Row == expected.Row && selected.Column == expected.Column;
    }

    // Only reject a shift if the same displacement explains every field.
    // Check the most changed field first and reuse the sample buffer.
    private static bool PanelMovedWithoutEdit(CapturedFrame frame, Rectangle[] fields,
        ImageSignature[] previous, ImageSignature[] current)
    {
        if (previous.Length != fields.Length || current.Length != fields.Length) return false;
        int largest = PanelChangeTolerance, first = -1;
        for (var i = 0; i < fields.Length; i++)
        {
            var distance = SignatureDistance(previous[i], current[i]);
            if (distance > largest) (largest, first) = (distance, i);
        }
        if (first < 0) return false;
        var samples = new int[SignatureColumns * SignatureRows];
        var radius = Math.Clamp((int)Math.Round(frame.Width * 0.009), 5, 7);
        for (var dx = -radius; dx <= radius; dx++)
        {
            if (dx == 0) continue;
            for (int index = 0; index < fields.Length; index++)
            {
                var i = (first + index) % fields.Length;
                var rect = fields[i];
                rect.Offset(dx, 0);
                if (SignatureDistance(previous[i], CreateSignature(frame, rect, samples)) > PanelChangeTolerance)
                    break;
                if (index + 1 == fields.Length) return true;
            }
        }
        return false;
    }

    internal static CvRect[] BuildRois(IPanelWindow window, ScanProfile profile, Rectangle panelRect)
    {
        return profile.OrderedRoiKeys()
            .Select(key =>
            {
                var rect = window.ToScreenRectangle(profile.Rectangle(key));
                return new CvRect(rect.X - panelRect.X, rect.Y - panelRect.Y, rect.Width, rect.Height);
            })
            .ToArray();
    }

    internal sealed record VisibleRoiEvaluation(
        int Count,
        string? FirstMissingRoi,
        RowPresenceProbeResult? FirstMissingProbe,
        bool ValidBoundary,
        string InvalidReason);

    internal static VisibleRoiEvaluation EvaluateVariableRoiLayout(
        IReadOnlyList<bool> presence,
        IReadOnlyList<string> roiKeys,
        IReadOnlyList<RowPresenceProbeResult?>? probes = null)
    {
        const int requiredCoreRois = 4;
        if (presence.Count < requiredCoreRois || roiKeys.Count != presence.Count)
        {
            return new VisibleRoiEvaluation(0, roiKeys.FirstOrDefault(), null, false, "invalid_roi_layout");
        }

        for (var index = 0; index < requiredCoreRois; index++)
        {
            if (!presence[index])
            {
                return new VisibleRoiEvaluation(
                    index,
                    roiKeys[index],
                    probes?.ElementAtOrDefault(index),
                    false,
                    "required_core_missing");
            }
        }

        var readableCount = requiredCoreRois;
        var boundaryFound = false;
        string? firstMissing = null;
        RowPresenceProbeResult? firstMissingProbe = null;
        for (var index = requiredCoreRois; index + 1 < presence.Count; index += 2)
        {
            var namePresent = presence[index];
            var valuePresent = presence[index + 1];
            if (namePresent != valuePresent)
            {
                var missingIndex = namePresent ? index + 1 : index;
                return new VisibleRoiEvaluation(
                    readableCount,
                    roiKeys[missingIndex],
                    probes?.ElementAtOrDefault(missingIndex),
                    false,
                    "incomplete_substat_pair");
            }

            if (!namePresent)
            {
                boundaryFound = true;
                firstMissing ??= roiKeys[index];
                firstMissingProbe ??= probes?.ElementAtOrDefault(index);
                continue;
            }

            if (boundaryFound)
            {
                return new VisibleRoiEvaluation(
                    readableCount,
                    firstMissing,
                    firstMissingProbe,
                    false,
                    "substat_gap");
            }

            readableCount += 2;
        }

        return new VisibleRoiEvaluation(readableCount, firstMissing, firstMissingProbe, true, "");
    }

    internal static int RequiredRoiBoundaryFrames(int visibleCount, int totalCount, int configuredStableFrames) =>
        visibleCount == totalCount ? 1 : Math.Max(3, configuredStableFrames);

    private static VisibleRoiEvaluation EvaluateVisibleRois(
        CapturedFrame image,
        IReadOnlyList<CvRect> rois,
        IReadOnlyList<string> roiKeys,
        System.Drawing.Point statOffset,
        RowPresenceProbePolicy policy)
    {
        var referenceRoi = rois.Count > 2 ? rois[2] : rois[0];
        var presence = new bool[rois.Count];
        var probes = new RowPresenceProbeResult?[rois.Count];
        for (var index = 0; index < rois.Count; index++)
        {
            RowPresenceProbeResult? probe = index <= 3
                ? null
                : VisualProbeEvaluator.EvaluateRelativeTextRowPresence(image, referenceRoi, rois[index], statOffset, policy);
            probes[index] = probe;
            presence[index] = probe is null || probe.Value.Present;
        }

        return EvaluateVariableRoiLayout(presence, roiKeys, probes);
    }

    private static double CalculateFloorWaitLimitedMilliseconds(
        int minimumAcceptMilliseconds,
        double? changeMilliseconds,
        double? fullRoiMilliseconds,
        double? stableMilliseconds)
    {
        var readyMilliseconds = new[] { changeMilliseconds, fullRoiMilliseconds, stableMilliseconds }
            .Where(value => value is > 0)
            .Select(value => value!.Value)
            .DefaultIfEmpty(0)
            .Max();
        return Math.Max(0, minimumAcceptMilliseconds - readyMilliseconds);
    }

    private sealed record FirstPairCommit(int Column, string Rarity, PanelCapture Capture);

    private sealed record FirstPairWitnessCandidate(
        int VisualRow,
        int Column,
        System.Drawing.Point Point);

    internal sealed class FirstPairBootstrapResult : IDisposable
    {
        public FirstPairBootstrapResult(
            PanelCapture first,
            PanelCapture second,
            ImageSignature[] currentPanelSignatures,
            string currentPanelLabel)
        {
            First = first;
            Second = second;
            CurrentPanelSignatures = currentPanelSignatures;
            CurrentPanelLabel = currentPanelLabel;
        }

        public PanelCapture First { get; }
        public PanelCapture Second { get; }
        public ImageSignature[] CurrentPanelSignatures { get; }
        public string CurrentPanelLabel { get; }

        public void Dispose()
        {
            First.Dispose();
            Second.Dispose();
        }
    }

    internal sealed class PanelCapture : IDisposable
    {
        private bool _imageTaken;

        internal int Generation { get; init; }
        internal S12EarlyBaseline? EarlyBaseline { get; init; }
        internal S12EarlyCaptureProof? EarlyCaptureProof { get; init; }
        public double InitialWaitMs { get; init; }
        public double AcquireMs { get; init; }
        public int SharedReads { get; init; }
        public bool SawBlank { get; init; }
        public bool SlowReported { get; init; }

        public PanelCapture(
            Bitmap image,
            int visibleRoiCount,
            double waitMilliseconds,
            bool usedFallback,
            ImageSignature[] probeSignatures,
            int frameCount,
            double? changeMilliseconds,
            double? selectionChangeMilliseconds,
            double? fullRoiMilliseconds,
            double? stableMilliseconds,
            double? panelTextStableMilliseconds,
            string panelStableSource,
            string panelStabilityReason,
            double captureMilliseconds,
            double signatureMilliseconds,
            double visibleRoiMilliseconds,
            double frameLoopMilliseconds,
            double frameToBitmapMilliseconds,
            int bitmapCreatedCount,
            int minimumAcceptMilliseconds,
            int requiredStableFrames,
            int adaptiveSampleCount,
            string adaptiveReason,
            string acceptReason,
            PanelAcceptMode panelAcceptMode,
            PostScrollPanelAcceptMode postScrollPanelAcceptMode,
            PanelFloorMode panelFloorMode,
            int panelMinAcceptFloorMs,
            int sameRowPanelFloorMs,
            int postScrollPanelFloorMs,
            string panelFloorReason,
            double floorWaitLimitedMilliseconds,
            double panelAcceptElapsedVsFloorMilliseconds,
            int roiCompleteFrames,
            int selectedStableFrames,
            int targetSelectionStableFrames,
            TargetVerificationKind targetVerificationKind,
            string acceptGateReason)
        {
            Image = image;
            VisibleRoiCount = visibleRoiCount;
            WaitMilliseconds = waitMilliseconds;
            UsedFallback = usedFallback;
            ProbeSignatures = probeSignatures;
            FrameCount = frameCount;
            ChangeMilliseconds = changeMilliseconds;
            SelectionChangeMilliseconds = selectionChangeMilliseconds;
            FullRoiMilliseconds = fullRoiMilliseconds;
            StableMilliseconds = stableMilliseconds;
            PanelTextStableMilliseconds = panelTextStableMilliseconds;
            PanelStableSource = panelStableSource;
            PanelStabilityReason = panelStabilityReason;
            CaptureMilliseconds = captureMilliseconds;
            SignatureMilliseconds = signatureMilliseconds;
            VisibleRoiMilliseconds = visibleRoiMilliseconds;
            FrameLoopMilliseconds = frameLoopMilliseconds;
            FrameToBitmapMilliseconds = frameToBitmapMilliseconds;
            BitmapCreatedCount = bitmapCreatedCount;
            MinimumAcceptMilliseconds = minimumAcceptMilliseconds;
            RequiredStableFrames = requiredStableFrames;
            AdaptiveSampleCount = adaptiveSampleCount;
            AdaptiveReason = adaptiveReason;
            AcceptReason = acceptReason;
            PanelAcceptMode = panelAcceptMode;
            PostScrollPanelAcceptMode = postScrollPanelAcceptMode;
            PanelFloorMode = panelFloorMode;
            PanelMinAcceptFloorMs = panelMinAcceptFloorMs;
            SameRowPanelFloorMs = sameRowPanelFloorMs;
            PostScrollPanelFloorMs = postScrollPanelFloorMs;
            PanelFloorReason = panelFloorReason;
            FloorWaitLimitedMilliseconds = floorWaitLimitedMilliseconds;
            PanelAcceptElapsedVsFloorMilliseconds = panelAcceptElapsedVsFloorMilliseconds;
            RoiCompleteFrames = roiCompleteFrames;
            SelectedStableFrames = selectedStableFrames;
            TargetSelectionStableFrames = targetSelectionStableFrames;
            TargetVerificationKind = targetVerificationKind;
            AcceptGateReason = acceptGateReason;
        }

        public Bitmap Image { get; }
        public int VisibleRoiCount { get; }
        public double WaitMilliseconds { get; }
        public bool UsedFallback { get; }
        public ImageSignature[] ProbeSignatures { get; }
        public int FrameCount { get; }
        public double? ChangeMilliseconds { get; }
        public double? SelectionChangeMilliseconds { get; }
        public double? FullRoiMilliseconds { get; }
        public double? StableMilliseconds { get; }
        public double? PanelTextStableMilliseconds { get; }
        public string PanelStableSource { get; }
        public string PanelStabilityReason { get; }
        public double CaptureMilliseconds { get; }
        public double SignatureMilliseconds { get; }
        public double VisibleRoiMilliseconds { get; }
        public double FrameLoopMilliseconds { get; }
        public double FrameToBitmapMilliseconds { get; }
        public int BitmapCreatedCount { get; }
        public int MinimumAcceptMilliseconds { get; }
        public int RequiredStableFrames { get; }
        public int AdaptiveSampleCount { get; }
        public string AdaptiveReason { get; }
        public string AcceptReason { get; }
        public PanelAcceptMode PanelAcceptMode { get; }
        public PostScrollPanelAcceptMode PostScrollPanelAcceptMode { get; }
        public PanelFloorMode PanelFloorMode { get; }
        public int PanelMinAcceptFloorMs { get; }
        public int SameRowPanelFloorMs { get; }
        public int PostScrollPanelFloorMs { get; }
        public string PanelFloorReason { get; }
        public double FloorWaitLimitedMilliseconds { get; }
        public double PanelAcceptElapsedVsFloorMilliseconds { get; }
        public int RoiCompleteFrames { get; }
        public int SelectedStableFrames { get; }
        public int TargetSelectionStableFrames { get; }
        public TargetVerificationKind TargetVerificationKind { get; private set; }
        internal void ConfirmRoundTrip() => TargetVerificationKind = TargetVerificationKind.IdenticalNeighborRoundTrip;
        public string AcceptGateReason { get; }

        public Bitmap TakeImage()
        {
            _imageTaken = true;
            return Image;
        }

        public void Dispose()
        {
            if (!_imageTaken)
            {
                Image.Dispose();
            }
        }
    }

    private sealed class StalePanelException : TimeoutException
    {
        internal bool SelectionLost { get; init; }
        internal bool GraceElapsed { get; init; }
        public StalePanelException(string message)
            : base(message)
        {
        }
    }

    private sealed class PanelCaptureTimeoutException : TimeoutException
    {
        public PanelCaptureTimeoutException(
            int visibleRois,
            int totalRois,
            string? firstMissingRoi,
            RowPresenceProbeResult? firstMissingProbe,
            string acceptGateReason,
            bool sawPanelChange,
            bool selectionChanged,
            int stableFrames,
            int requiredStableFrames,
            int frameCount)
            : base("详情面板截图等待超时。")
        {
            VisibleRois = visibleRois;
            TotalRois = totalRois;
            FirstMissingRoi = firstMissingRoi;
            ReferenceLuma = firstMissingProbe?.ReferenceLuma;
            CandidateLuma = firstMissingProbe?.CandidateLuma;
            LumaDelta = firstMissingProbe?.LumaDelta;
            AllowedLumaDelta = firstMissingProbe?.AllowedLumaDelta;
            EdgeDensityPermille = firstMissingProbe?.EdgeDensityPermille;
            MinimumEdgeDensityPermille = firstMissingProbe?.MinimumEdgeDensityPermille;
            AcceptGateReason = acceptGateReason;
            SawPanelChange = sawPanelChange;
            SelectionChanged = selectionChanged;
            StableFrames = stableFrames;
            RequiredStableFrames = requiredStableFrames;
            FrameCount = frameCount;
        }

        public int VisibleRois { get; }
        public int TotalRois { get; }
        public string? FirstMissingRoi { get; }
        public int? ReferenceLuma { get; }
        public int? CandidateLuma { get; }
        public int? LumaDelta { get; }
        public int? AllowedLumaDelta { get; }
        public int? EdgeDensityPermille { get; }
        public int? MinimumEdgeDensityPermille { get; }
        public string AcceptGateReason { get; }
        public bool SawPanelChange { get; }
        public bool SelectionChanged { get; }
        public int StableFrames { get; }
        public int RequiredStableFrames { get; }
        public int FrameCount { get; }
    }

    private sealed class PanelCellCaptureException : TimeoutException, IScannerFailureException
    {
        public PanelCellCaptureException(
            int pass,
            int visualRow,
            int column,
            int maxColumns,
            int? logicalRow,
            int attempts,
            IPanelWindow window,
            string visualProfileId,
            Exception innerException)
            : base($"详情面板截图等待超时：logicalRow={logicalRow?.ToString() ?? "unknown"}, visualRow={visualRow}, col={column}/{maxColumns}。", innerException)
        {
            Pass = pass;
            VisualRow = visualRow;
            Column = column;
            MaxColumns = maxColumns;
            LogicalRow = logicalRow;
            var timeout = innerException as PanelCaptureTimeoutException;
            DiagnosticDetails = ScanDiagnosticDetails.PanelCapture(
                logicalRow,
                visualRow,
                column,
                maxColumns,
                timeout?.VisibleRois ?? 0,
                timeout?.TotalRois ?? 0,
                timeout?.FirstMissingRoi,
                timeout?.ReferenceLuma,
                timeout?.CandidateLuma,
                timeout?.LumaDelta,
                timeout?.AllowedLumaDelta,
                timeout?.EdgeDensityPermille,
                timeout?.MinimumEdgeDensityPermille,
                timeout?.AcceptGateReason ?? "unknown",
                timeout?.SawPanelChange ?? false,
                timeout?.SelectionChanged ?? false,
                timeout?.StableFrames ?? 0,
                timeout?.RequiredStableFrames ?? 0,
                attempts,
                timeout?.FrameCount ?? 0,
                window.ClientScreenRect.Width,
                window.ClientScreenRect.Height,
                window.Dpi,
                window.ActiveCaptureMode,
                visualProfileId);
        }

        public int Pass { get; }
        public int VisualRow { get; }
        public int Column { get; }
        public int MaxColumns { get; }
        public int? LogicalRow { get; }
        public IReadOnlyDictionary<string, object?> DiagnosticDetails { get; }
        public string Code => "panel_capture_timeout";
        public string Title => "驱动盘详情读取超时";
        public string Remedy => "请保持游戏前台且无遮挡后重试；持续发生时请打开日志。";
        public bool Retryable => true;
    }

    private enum RowScanResult
    {
        Completed,
        Stop
    }
}
