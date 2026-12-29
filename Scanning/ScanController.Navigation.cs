using System.Diagnostics;
using System.Drawing;

namespace ZZZScannerNext.Scanning;

internal enum RowShiftProof { Legacy, Anchor, Overlap, TwoRows, Bottom }

internal sealed class ActiveScanClock(Func<long> milliseconds)
{
    private long paused;
    public long Now => milliseconds() - paused;
    public void Exclude(long duration) => paused += Math.Max(0, duration);
}

// Reuse the first stable list frame after release. If it conflicts, wait for
// two matching observations before committing any logical position.
internal sealed class ViewportHandoff(RowVisualSignature[] released, SelectionGridCell? expected)
{
    public SelectionGridCell? Expected => expected;
    public int Attempts { get; private set; }
    private int? generation;
    private int matches;

    public bool Accept(RowVisualSignature[] rows, SelectionAnchorObservation? anchor, int epoch)
    {
        Attempts++;
        if (generation != epoch) matches = 0;
        generation = epoch;
        if (released.Any(r => r.NormalizedLuminance.Length == 0) ||
            !ScanController.SameViewport(released, rows) ||
            expected is { } cell && (anchor is not { Unique: true } actual
                || actual.Row != cell.Row || actual.Column != cell.Column))
        {
            matches = 0;
            return false;
        }
        return ++matches >= (Attempts == 1 ? 1 : 2);
    }
}

public sealed partial class ScanController
{
    internal readonly record struct ScrollRowsResult(
        bool Success,
        string Message,
        int RowsAdvanced = 0,
        RowShiftProof Proof = RowShiftProof.Legacy,
        RowVisualSignature[]? AfterRows = null,
        RowAdvanceEvidence Evidence = default,
        IReadOnlyDictionary<string, object?>? DiagnosticDetails = null,
        SelectionGridCell? ExpectedSelection = null, ScrollbarThumbProbe Thumb = default)
    {
        internal bool ObservedEndReturn { get; init; }
        internal bool GridOriginConfirmed { get; init; }
        internal bool CoolDown { get; init; }
        // A fully occupied fourth row cannot distinguish a swallowed wheel from the end.
        internal bool AcceptsTail(int? occupied, int columns, int? headerCount, int visited) =>
            Proof == RowShiftProof.Bottom && occupied > 0 && occupied <= columns &&
            (occupied < columns || ObservedEndReturn && !(headerCount > visited + columns));
        public static ScrollRowsResult Ok(
            string message,
            int rowsAdvanced = 0,
            RowVisualSignature[]? afterRows = null,
            RowAdvanceEvidence evidence = default,
            IReadOnlyDictionary<string, object?>? diagnosticDetails = null,
            RowShiftProof proof = RowShiftProof.Legacy, SelectionGridCell? expected = null, ScrollbarThumbProbe thumb = default) =>
            new(true, message, rowsAdvanced, proof, afterRows, evidence, diagnosticDetails, expected, thumb);

        public static ScrollRowsResult Fail(
            string message,
            RowAdvanceEvidence evidence = default,
            IReadOnlyDictionary<string, object?>? diagnosticDetails = null) =>
            new(false, message, Evidence: evidence, DiagnosticDetails: diagnosticDetails);

        public static ScrollRowsResult Bottom(RowVisualSignature[] rows, ScrollbarThumbProbe thumb) =>
            new(false, "已确认仓库末尾", Proof: RowShiftProof.Bottom, AfterRows: rows, Thumb: thumb);
    }

    internal static Task<RowVisualSignature[]> ConfirmHandoffAsync(INavigationWindow window, ScanProfile profile,
        Rectangle grid, IReadOnlyList<Rectangle> rows, RowVisualSignature[] expected, SelectionGridCell? selected,
        ScanLog log, CancellationToken token) =>
        WaitForListStableAsync(window, profile, grid, log, token, rows, new ViewportHandoff(expected, selected));

    private static async Task<RowVisualSignature[]> WaitForListStableAsync(INavigationWindow window, ScanProfile profile,
        Rectangle listGridRect, ScanLog scanLog, CancellationToken token, IReadOnlyList<Rectangle>? rows = null,
        ViewportHandoff? handoff = null)
    {
        var timeout = TimeSpan.FromMilliseconds(Math.Max(
            Math.Max(1, profile.MinListStableTimeoutMs),
            Math.Min(profile.LoadTimeoutMs, Math.Max(1, profile.ListStableTimeoutMs))));
        var interval = TimeSpan.FromMilliseconds(Math.Max(15, profile.LoadPollMs));
        var start = window.ActiveMilliseconds;
        var stableFrames = 0;
        var requiredStableFrames = Math.Max(1, profile.ListStableConfirmFrames);
        ImageSignature previous;
        long lastFrameSequence;
        var generation = window.CaptureGeneration;
        int restarts = 0;
        using (var initialFrame = window.CaptureStaticFrame(listGridRect))
        {
            previous = CreateSignature(initialFrame, new Rectangle(System.Drawing.Point.Empty, initialFrame.Size));
            lastFrameSequence = initialFrame.FrameSequence;
        }

        var extended = false;
        while (window.ActiveMilliseconds - start < timeout.TotalMilliseconds + 350)
        {
            if (!extended && window.ActiveMilliseconds - start >= timeout.TotalMilliseconds)
            {
                extended = true;
                window.MoveCursor(ListNeutralPoint(window, listGridRect));
                scanLog.WriteEvent("LIST_STABLE_RECOVERY", "action=neutral_resample");
            }
            token.ThrowIfCancellationRequested();
            await window.DelayAsync((int)interval.TotalMilliseconds, token);
            using var frame = window.CaptureStaticFrame(listGridRect);
            var current = CreateSignature(frame, new Rectangle(System.Drawing.Point.Empty, frame.Size));
            var currentSequence = frame.FrameSequence;
            if (generation != window.CaptureGeneration)
            {
                if (++restarts > 3) break;
                generation = window.CaptureGeneration;
                start = window.ActiveMilliseconds;
                stableFrames = 0;
                extended = false;
                previous = current;
                lastFrameSequence = currentSequence;
                scanLog.WriteEvent("LIST_STABILITY_RESET", $"generation={generation}");
                continue;
            }
            var isFresh = FrameFreshness.IsDistinctNewFrame(frame, lastFrameSequence);

            if (!isFresh)
            {
                continue;
            }

            lastFrameSequence = currentSequence;
            if (SignatureDistance(previous, current) <= ListStableTolerance)
            {
                stableFrames++;
                if (stableFrames >= requiredStableFrames)
                {
                    var actual = rows is null ? [] : ReadRowSignatures(frame, listGridRect, rows);
                    if (handoff is null) return actual;
                    SelectionAnchorObservation? selected = handoff.Expected is { } cell
                        ? SelectionAnchorDetector.FindUnique(frame, SelectionAnchorGeometry.FromProfile(profile,
                            window.ClientScreenRect, listGridRect), profile.VisualProbes.SelectionAnchor, cell.Column)
                        : null;
                    if (handoff.Expected is { } target && selected is not { Unique: true })
                    {
                        // The grid crop can clip the outer border at the first or last column.
                        var wider = CaptureViewportSignatures(window, listGridRect, rows!, profile, target.Column, staticSample: true);
                        if (window.CaptureGeneration != generation) continue;
                        selected = wider.Anchor;
                        actual = wider.Rows;
                    }
                    if (handoff.Accept(actual, selected, generation)) return actual;
                    if (handoff.Attempts == 1)
                        scanLog.WriteEvent("VIEWPORT_RECHECK", $"generation={generation}, expected={handoff.Expected}");
                    stableFrames = 0;
                }
            }
            else
            {
                stableFrames = 0;
            }

            previous = current;
        }

        if (handoff is not null)
        {
            scanLog.WriteEvent("VIEWPORT_HANDOFF_FAILED", $"samples={handoff.Attempts}");
            throw NavigationFailure("滚动后列表位置再次变化，已保存确认过的物品。");
        }
        throw NavigationFailure("列表仍在移动，无法确认当前驱动盘位置。");
    }

    private static bool CanTrackAnchor(SelectionAnchorObservation? anchor) =>
        anchor is { Unique: true, Row: >= 2 and <= 3 };

    private static async Task<(ViewportSignatures Viewport, ScrollbarThumbProbe Thumb, ScrollRowsResult? Failure)>
        ReadScrollOriginAsync(INavigationWindow window, ScanProfile profile, Rectangle listGridRect,
            IReadOnlyList<Rectangle> rowSignatureRects, Point neutralPoint, int pollMilliseconds, int visibleTopLogicalRow,
            SelectionAnchorSettings anchor, bool observeEnd, ViewportContinuity? continuity, ScanLog scanLog, CancellationToken token
#if SCANNER_201_OBSERVE
            , NavigationObservation201Sink? navObserve201, int? navIteration
#elif SCANNER_202_OBSERVE
            , ObservedScroll202? navObserve202
#endif
            )
    {
        ViewportSignatures beforeViewport;
        SelectionGridCell? confirmedBaselineExpected = null;
        if (anchor.Enabled)
        {
            var baseline = await ConfirmAnchorBaselineAsync(window, profile, listGridRect, rowSignatureRects,
                neutralPoint, pollMilliseconds, visibleTopLogicalRow, anchor.ForceActive, scanLog, token, continuity
#if SCANNER_202_OBSERVE
                , navObserve202
#endif
                );
            if (!baseline.Success)
            {
                scanLog.WriteEvent(
                    "WHEEL_ANCHOR_CONFLICT",
                    $"fromTop={visibleTopLogicalRow}, reason=anchor_baseline_unconfirmed, expected={baseline.Expected?.ToString() ?? "unknown"}, message={baseline.Message}");
#if SCANNER_201_OBSERVE
                navObserve201?.SafeRecordPreWheelFailure(navIteration ?? -1, visibleTopLogicalRow, "anchor_baseline_unconfirmed", window.CaptureGeneration);
#endif
                return (default, default, ScrollRowsResult.Fail(
                    $"selection anchor baseline unconfirmed: {baseline.Message}",
                    diagnosticDetails: new Dictionary<string, object?>
                    {
                        ["reason"] = "anchor_baseline_unconfirmed",
                        ["expected"] = baseline.Expected?.ToString(),
                        ["attempts"] = baseline.Attempts,
                        ["waitMilliseconds"] = baseline.WaitMilliseconds
                    }));
            }

            beforeViewport = baseline.Viewport;
            confirmedBaselineExpected = baseline.Expected;
        }
        else
        {
            beforeViewport = CaptureViewportSignatures(window, listGridRect, rowSignatureRects, null);
        }
        var baselineAnchor = beforeViewport.Anchor;
        var anchorUsable = CanTrackAnchor(baselineAnchor);
        if (anchor.Enabled)
        {
            scanLog.WriteEvent("WHEEL_ANCHOR_BASELINE_STATE", $"fromTop={visibleTopLogicalRow}, usable={anchorUsable}, expected={confirmedBaselineExpected?.ToString() ?? "unknown"}, {baselineAnchor?.Describe()}");
            if (!anchorUsable)
            {
                scanLog.WriteEvent("WHEEL_ANCHOR_FALLBACK", $"fromTop={visibleTopLogicalRow}, reason=baseline_unavailable, mode={anchor.Mode}");
                if (observeEnd || anchor.Mode == SelectionAnchorMode.Strict)
                {
#if SCANNER_201_OBSERVE
                    navObserve201?.SafeRecordPreWheelFailure(navIteration ?? -1, visibleTopLogicalRow, "baseline_unavailable", window.CaptureGeneration);
#endif
                    return (default, default, ScrollRowsResult.Fail("selection anchor unavailable before wheel input"));
                }
            }
        }
        var beforeScrollbar = CaptureScrollbarThumbProbe(window, profile);
        if (continuity is not null && !await continuity.CheckAsync(visibleTopLogicalRow, beforeViewport.Rows,
            "before_wheel", token, beforeScrollbar))
        {
            beforeViewport = CaptureViewportSignatures(window, listGridRect, rowSignatureRects, profile,
                confirmedBaselineExpected?.Column, staticSample: true
#if SCANNER_202_OBSERVE
                , observe: navObserve202
#else
                , measureGrid: continuity.GridNavigation
#endif
                );
            beforeScrollbar = CaptureScrollbarThumbProbe(window, profile);
            if (baselineAnchor is null || beforeViewport.Anchor is not { Unique: true } restored || restored.Row != baselineAnchor.Row
                || restored.Column != baselineAnchor.Column ||
                !await continuity.CheckAsync(visibleTopLogicalRow, beforeViewport.Rows, "before_wheel", token, beforeScrollbar))
            {
#if SCANNER_201_OBSERVE
                navObserve201?.SafeRecordPreWheelFailure(navIteration ?? -1, visibleTopLogicalRow, "before_wheel", window.CaptureGeneration);
#endif
                return (default, default, ScrollRowsResult.Fail("滚动前的列表位置反复变化。"));
            }
        }
        return (beforeViewport, beforeScrollbar, null);
    }

    internal static async Task<ScrollRowsResult> ScrollVerifiedRowAsync(
        INavigationWindow window,
        ScanProfile profile,
        ScrollAcceptMode scrollAcceptMode,
        Rectangle listGridRect,
        IReadOnlyList<Rectangle> rowSignatureRects,
        int visibleTopLogicalRow,
        int maxVisibleTop,
        bool allowTwoRows,
        ScanLog scanLog,
        int scrollTickDelayOverrideMs,
        CancellationToken token,
        SelectionAnchorSettings? anchor = null, bool observeEnd = false, int extraSettleMs = 0,
        ViewportContinuity? continuity = null, ScanPace pace = ScanPace.Normal,
        bool speed201EnvironmentEligible = true
#if SCANNER_201_OBSERVE
        , NavigationObservation201Sink? navObserve201 = null, int? navIteration = null
#endif
#if SCANNER_202_OBSERVE
        , ObservedScroll202? navObserve202 = null
#endif
        , int? pendingOffset = null, bool gridPairs = false, int? estimatedCount = null,
        (int Generation, int Steps) gridStability = default
        )
    {
#if SCANNER_201_OBSERVE
        navObserve201?.ClearLastBegun();
#endif
        if (visibleTopLogicalRow >= maxVisibleTop)
        {
            return ScrollRowsResult.Fail($"already at bottom visibleTopLogicalRow={visibleTopLogicalRow}");
        }

        // The game consumes standard wheel detents reliably. Fractional -30 pulses can be
        // animated without being committed by the list after the 2026-07 game update.
        var delta = profile.ScrollWheelDelta != 0 ? profile.ScrollWheelDelta : profile.ScrollTickDelta;
        var targetTop = visibleTopLogicalRow + 1;
        const string direction = "down";
        const string startEvent = "ROW_SCROLL_START";
        const string tickEvent = "ROW_SCROLL_TICK";
        const string doneEvent = "ROW_SCROLL_DONE";
        var maxTicks = Math.Min(VerifiedScrollTransactionLimit, ScrollSmallTickLimit(profile));
        var wheelPoint = window.ToScreenPoint(profile.Point("listWheelArea"));
        var neutralPoint = ListNeutralPoint(window, listGridRect);
        var effectiveScrollTickDelayMs = EffectiveScrollTickDelay(profile, scrollTickDelayOverrideMs);
        var pollMilliseconds = Math.Max(10, profile.LoadPollMs);
        window.MoveCursor(neutralPoint);
        anchor ??= ResolveSelectionAnchor(new ScanOptions(), profile, scanLog);
        var anchorTracking = anchor.Enabled;
        var (beforeViewport, beforeScrollbar, failure) = await ReadScrollOriginAsync(window, profile, listGridRect,
            rowSignatureRects, neutralPoint, pollMilliseconds, visibleTopLogicalRow, anchor, observeEnd, continuity, scanLog, token
#if SCANNER_201_OBSERVE
            , navObserve201, navIteration
#elif SCANNER_202_OBSERVE
            , navObserve202
#endif
            );
        if (failure is { } error) return error;
        var beforeGrid = beforeViewport.Grid;
        var beforeRows = beforeViewport.Rows;
        var baselineAnchor = beforeViewport.Anchor;
        bool anchorUsable = anchorTracking && CanTrackAnchor(baselineAnchor);
        bool anchorActive = anchorUsable && anchor.Verify;
        var latestThumb = default(ScrollbarThumbProbe);
        // A watchdog row limit must never calibrate scrollbar travel.
        var scrollbarPixelsPerRow = observeEnd ? window.ScrollRecovery.ObservedPitch(window.CaptureGeneration)
            : ScrollbarPixelsPerLogicalRow(window, profile, beforeScrollbar, maxVisibleTop);
        var scrollBottomY = window.ToScreenPoint(profile.Point("scrollBarBottom")).Y;
        var probeEnd = observeEnd && anchorActive && ObservedInventory.AtTrackEnd(beforeScrollbar.Found,
            beforeScrollbar.StartY, beforeScrollbar.EndY, scrollBottomY);
        if (probeEnd) maxTicks = 1;
#if SCANNER_202_OBSERVE || SCANNER_201_OBSERVE
        var useGrid = false;
#else
        var useGrid = continuity?.GridNavigation == true;
#endif
        if (useGrid && (!anchorActive || beforeViewport.Measurement is not { } origin ||
            !GridEvidence202.Aligned(origin) || origin.Generation != window.CaptureGeneration || pendingOffset is not (2 or 3)))
            return ScrollRowsResult.Fail("无法确认滚动原点或待扫描行。");
        if (useGrid) allowTwoRows &= gridPairs && pendingOffset == 3 && baselineAnchor?.Row == 3;
        var movingFrames = new List<NavigationVision202.Frame>();
        int furthest = 0;
        bool backwards = false, observedMovement = false;
        bool withheld = false;
        bool interruptedTrack = false, invalidFrameOrder = false;
        long lastGridSequence = beforeViewport.FrameSequence;
        // The baseline may have been reacquired after a focus change. Old
        // steady steps cannot authorize a second detent on the new window.
        var requestTwoRows = useGrid
            ? FixedTwoRowScrollPolicy.CanRequestGridPair(
                allowTwoRows && gridStability.Generation == beforeViewport.Measurement!.Generation,
                speed201EnvironmentEligible && window.ActiveCaptureMode == "dxgi", probeEnd,
                pace, visibleTopLogicalRow, estimatedCount, gridStability.Steps, baselineAnchor!.Row)
            : FixedTwoRowScrollPolicy.CanRequestTwoRows(
                allowTwoRows, anchorActive, probeEnd, window.ActiveCaptureMode == "dxgi", pace,
                visibleTopLogicalRow, maxVisibleTop, baselineAnchor, beforeScrollbar, scrollbarPixelsPerRow,
                scrollBottomY, environmentEligible: speed201EnvironmentEligible);
        var trackDuringHold = useGrid && !probeEnd && !GridEvidence202.CanSeparateSteps(beforeViewport.Measurement!);
        if (requestTwoRows && trackDuringHold)
        {
            requestTwoRows = false;
            scanLog.WriteEvent("GRID_SINGLE_STEP", $"top={visibleTopLogicalRow}, reason=ambiguous_overlap");
        }
        if (requestTwoRows)
        {
            targetTop = Math.Min(maxVisibleTop, visibleTopLogicalRow + 2);
        }
        var latestViewport = beforeViewport;
        var previousObservedGrid = beforeGrid;
        var lastObservedFrameSequence = beforeViewport.FrameSequence;
        var captureGeneration = window.CaptureGeneration;
        var budget = RowScrollCoordinator.EffectiveSettleBudget(anchorActive
            ? window.ScrollRecovery.SettleBudget(captureGeneration) + extraSettleMs : 500);
        if (requestTwoRows)
        {
            budget = RowScrollCoordinator.EffectiveSettleBudget(
                Math.Max(budget, FixedTwoRowScrollPolicy.MinTwoRowSettleBudgetMs));
        }
        var plannedDetents = FixedTwoRowScrollPolicy.DetentsForTick(requestTwoRows, 1);
        var plannedIntervalMs = plannedDetents > 1
            ? FixedTwoRowScrollPolicy.TwoRowDetentIntervalMs
            : VerifiedScrollDetentBurstIntervalMs;
        var quietWindow = ScrollRecovery.QuietWindow(window.ActiveCaptureMode == "gdi");
        var overshoot = new OvershootRecovery();
        var twoRowsConfirmed = false;
        var recoveryGeneration = captureGeneration;
        var unsafeShift = false;
        var releaseConflictSeen = false;
        var delayed = new DelayedRowConfirmation();
        var delayedConfirmed = false;
        var totalWatch = Stopwatch.StartNew();
        var wallStart = window.Timestamp;
        long holdUntil = 0;
        var wheelWaitMilliseconds = 0.0;
        var signatureMilliseconds = 0.0;
        double? anchorFirstUniqueMilliseconds = null;
        double? gridStableMilliseconds = null;
        var releaseLimit = anchorTracking ? anchor.Policy.ReleaseMaxSamples : VerifiedScrollReleaseSamples;
        var settleStartedTicks = new HashSet<int>();
        scanLog.WriteEvent(startEvent, $"direction={direction}, fromTop={visibleTopLogicalRow}, toTop={targetTop}, maxVisibleTop={maxVisibleTop}, delta={delta}, inputMode=standard_detent_hold, detentsPerTick={plannedDetents}, detentIntervalMs={plannedIntervalMs}, hoverSettleMs={VerifiedScrollHoverSettleMilliseconds}, releaseSamples={releaseLimit}, settleBudgetMs={budget}, quietWindowMs={quietWindow}, configuredScrollWheelDelta={profile.ScrollWheelDelta}, configuredScrollTickDelta={profile.ScrollTickDelta}, maxTicks={maxTicks}, samplesPerTick={RowScrollCoordinator.MaximumSamplesPerTick}, scrollTickDelayMs={effectiveScrollTickDelayMs}, wheelPoint={wheelPoint}, neutralPoint={neutralPoint}");
#if SCANNER_202_OBSERVE
        navObserve202?.Start(targetTop - visibleTopLogicalRow, allowTwoRows, captureGeneration,
            beforeViewport.FrameSequence, baselineAnchor, window.ActiveFrameBackend);
#endif
#if SCANNER_201_OBSERVE
        var navScroll201 = navObserve201?.BeginScroll(
            navIteration, visibleTopLogicalRow, targetTop, maxVisibleTop, allowTwoRows, observeEnd, probeEnd,
            effectiveScrollTickDelayMs, budget, quietWindow, scrollbarPixelsPerRow,
            baselineAnchor, beforeScrollbar, captureGeneration, window.ActiveCaptureMode, window.ActiveFrameBackend);
        var navCompleted201 = false;
        void CompleteNavScroll201()
        {
            if (navCompleted201) return;
            navCompleted201 = true;
            totalWatch.Stop();
            navObserve201?.CompleteFromState(
                navScroll201, twoRowsConfirmed, releaseConflictSeen, delayedConfirmed, unsafeShift,
                window.CaptureGeneration, wheelWaitMilliseconds);
        }
        try
        {
#endif

        bool StillAtOrigin()
        {
            var fresh = CaptureViewportSignatures(window, listGridRect, rowSignatureRects, profile, baselineAnchor!.Column, staticSample: true
#if !SCANNER_202_OBSERVE
                , measureGrid: useGrid
#endif
                );
            if (useGrid)
            {
                if (fresh.Measurement is not { } sample || beforeViewport.Measurement is not { } start ||
                    sample.Generation != recoveryGeneration || start.Generation != sample.Generation || sample.Backend != start.Backend ||
                    sample.Sequence <= start.Sequence || sample.TimeMs <= start.TimeMs || backwards || observedMovement ||
                    fresh.Anchor is not { Unique: true } current || current.Row != baselineAnchor.Row ||
                    current.Column != baselineAnchor.Column || !SameViewport(beforeViewport.AnchorRows!, fresh.AnchorRows!))
                    return false;
                var reading = GridEvidence202.Observe(sample.Sequence, sample.Generation, sample.TimeMs, true, true,
                    GridEvidence202.MeasurePair(start, sample), baselineAnchor.Row!.Value, baselineAnchor.Column!.Value,
                    current.Row, current.Column, false, pendingOffset, false, null, null);
                return reading.Candidate == NavigationCandidate202.NoMove;
            }
            var thumb = CaptureScrollbarThumbProbe(window, profile);
            return fresh.Anchor is { Unique: true } selected && selected.Row == baselineAnchor.Row
                && selected.Column == baselineAnchor.Column && SameViewport(beforeViewport.AnchorRows!, fresh.AnchorRows!)
                && ScrollbarDelta(beforeScrollbar, thumb) == 0;
        }

        async Task DispatchWheelAsync(int tick, CancellationToken cancellationToken)
        {
            window.MoveCursor(wheelPoint);
            await window.DelayAsync(VerifiedScrollHoverSettleMilliseconds, cancellationToken);
            if (tick > 1 && anchorActive)
            {
                if (!StillAtOrigin() || window.CaptureGeneration != recoveryGeneration)
                {
                    scanLog.WriteEvent("ROW_SCROLL_RETRY_WITHHELD", $"fromTop={visibleTopLogicalRow}");
                    return;
                }
            }
            var tickDetents = FixedTwoRowScrollPolicy.DetentsForTick(requestTwoRows, tick);
            var detentIntervalMs = tickDetents > 1
                ? FixedTwoRowScrollPolicy.TwoRowDetentIntervalMs
                : VerifiedScrollDetentBurstIntervalMs;
            scanLog.WriteEvent(tickEvent, $"direction={direction}, fromTop={visibleTopLogicalRow}, toTop={targetTop}, tick={tick}/{maxTicks}, delta={delta}, detents={tickDetents}, intervalMs={detentIntervalMs}");
            for (var detent = 1; detent <= tickDetents; detent++)
            {
                Func<bool>? authorize = tick > 1 && anchorActive ? StillAtOrigin : null;
                if (useGrid)
                    authorize = () => !withheld && !cancellationToken.IsCancellationRequested &&
                        window.CaptureGeneration == recoveryGeneration && (tick == 1 || StillAtOrigin());
                var sent = window.TryMouseWheel(delta, authorize);
#if SCANNER_202_OBSERVE
                navObserve202?.Wheel(tick, detent, delta, FrameMilliseconds(window), sent);
#endif
                if (!sent)
                {
                    withheld = true;
                    scanLog.WriteEvent("ROW_SCROLL_RETRY_WITHHELD", $"fromTop={visibleTopLogicalRow}, reason=dispatch_position_changed");
                    return;
                }
                if (useGrid && tick > 1) movingFrames.Clear();
                if (anchorActive)
                {
                    // While a gesture is in flight, resume only on the original view or
                    // a provable one-row transition. The coordinator still has to settle it.
                    window.SetResumeCheck(() =>
                    {
                        var now = CaptureViewportSignatures(window, listGridRect, rowSignatureRects, profile,
                            baselineAnchor!.Column, staticSample: true);
                        if (now.Anchor is not { Unique: true } selected || selected.Column != baselineAnchor.Column)
                            return false;
                        if (selected.Row == baselineAnchor.Row) return SameViewport(beforeRows, now.Rows)
                            && ViewportContinuity.ThumbMatches(beforeScrollbar, CaptureScrollbarThumbProbe(window, profile));
                        var match = EvaluateAnchorStructure(beforeViewport, now);
                        var travel = ScrollbarDelta(beforeScrollbar, CaptureScrollbarThumbProbe(window, profile));
                        return selected.Row == baselineAnchor.Row - 1 && travel is > 0 && scrollbarPixelsPerRow >= 2
                            && Math.Abs(travel.Value / scrollbarPixelsPerRow - 1) <= .25
                            && match.OneRowScore <= RowAdvanceEvaluator.MatchTolerance
                            && match.OneRowScore < Math.Min(match.NoMoveScore, match.TwoRowScore);
                    });
                }
                if (detent < tickDetents)
                {
                    await window.DelayAsync(detentIntervalMs, cancellationToken);
                }
            }

            // Keep the cursor over the list while the game consumes the wheel gesture.
            // Moving it away immediately can leave the new smooth-scrolling list below
            // its snap threshold and make it spring back to the previous row.
            var wait = Stopwatch.StartNew();
            // Repeated rows can look stationary again by the end of the hold.
            // Start observing earlier without shortening the wheel hold.
            holdUntil = window.ActiveMilliseconds + effectiveScrollTickDelayMs;
            await window.DelayAsync(trackDuringHold ? Math.Min(pollMilliseconds, effectiveScrollTickDelayMs)
                : effectiveScrollTickDelayMs, cancellationToken);
            wait.Stop();
            wheelWaitMilliseconds += VerifiedScrollHoverSettleMilliseconds
                + wait.Elapsed.TotalMilliseconds
                + Math.Max(0, tickDetents - 1) * detentIntervalMs;
        }

        async Task<RowScrollObservation> ObserveMovementAsync(int tick, int sample, RowScrollPhase phase, CancellationToken cancellationToken)
        {
            if (phase == RowScrollPhase.Settle || sample > 1)
            {
                await window.DelayAsync(pollMilliseconds, cancellationToken);
            }

            var signatureWatch = Stopwatch.StartNew();
            latestViewport = CaptureViewportSignatures(window, listGridRect, rowSignatureRects,
                anchorTracking ? profile : null, anchorUsable ? baselineAnchor!.Column : null
#if SCANNER_202_OBSERVE
                , observe: navObserve202, moving: true
#else
                // A short stretch at the end can occur after the motion estimator's
                // sample budget. Keep measuring until this bounded probe finishes.
                , measureGrid: useGrid && (probeEnd || movingFrames.Count <= NavigationMotion202.MaxFrames), moving: true
#endif
                );
            signatureWatch.Stop();
            signatureMilliseconds += signatureWatch.Elapsed.TotalMilliseconds;
            var isFresh = FrameFreshness.IsDistinctNewFrame(latestViewport.IsNewFrame, latestViewport.FrameSequence, lastObservedFrameSequence);
            var movedDistance = SignatureDistance(beforeGrid, latestViewport.Grid);
            var frameDistance = SignatureDistance(previousObservedGrid, latestViewport.Grid);
            if (isFresh)
            {
                previousObservedGrid = latestViewport.Grid;
                lastObservedFrameSequence = latestViewport.FrameSequence;
            }
            var verification = VerifyOneRowDown(beforeRows, latestViewport.Rows);
            var structuralEvidence = RowAdvanceEvaluator.Evaluate(
                verification.NoMoveScore,
                verification.OneRowScore,
                verification.TwoRowScore,
                movedDistance);
            var structuralObservation = new RowScrollObservation(structuralEvidence, frameDistance, IsNewFrame: isFresh);
            var checkQuietThumb = anchorActive && phase == RowScrollPhase.Settle
                && window.Since(wallStart) >= budget && structuralObservation.Stable
                && latestViewport.Anchor is { Unique: true } && latestViewport.Anchor.Row == baselineAnchor!.Row;
            var scrollbar = checkQuietThumb || (!anchorActive && (structuralObservation.Stable || sample == 1))
                ? CaptureScrollbarThumbProbe(window, profile)
                : default;
            if (captureGeneration != window.CaptureGeneration)
            {
                captureGeneration = window.CaptureGeneration;
                scanLog.WriteEvent("ROW_SCROLL_CAPTURE_RESET", $"phase={phase}, generation={captureGeneration}");
                var interrupted = structuralObservation with { CaptureInterrupted = true };
#if SCANNER_201_OBSERVE
                navObserve201?.RecordSample(navScroll201, phase.ToString(), tick, sample,
                    totalWatch.Elapsed.TotalMilliseconds, latestViewport.FrameSequence, captureGeneration,
                    structuralEvidence.Decision, interrupted, latestViewport.Anchor, scrollbar,
                    ScrollbarDelta(beforeScrollbar, scrollbar), scrollbar.Found && scrollbar.IsNewFrame);
#endif
#if SCANNER_202_OBSERVE
                navObserve202?.Record("Reset", tick, sample, FrameMilliseconds(window),
                    latestViewport.FrameSequence, captureGeneration, interrupted, latestViewport.Anchor, null, structuralEvidence);
#endif
                return interrupted;
            }
            var directionalScrollbarDelta = ScrollbarDelta(beforeScrollbar, scrollbar);
            var evidence = directionalScrollbarDelta is int pixelDelta
                ? RowAdvanceEvaluator.ReconcileScrollbarPosition(structuralEvidence, pixelDelta, scrollbarPixelsPerRow)
                : structuralEvidence;
            var estimatedScrollbarRows = directionalScrollbarDelta is int overshotPixelDelta && scrollbarPixelsPerRow >= 1
                ? Math.Max(0, overshotPixelDelta) / scrollbarPixelsPerRow
                : (double?)null;
            if (estimatedScrollbarRows > 1.5)
            {
                evidence = evidence with
                {
                    Decision = RowAdvanceDecision.TwoRows,
                    BestRows = Math.Max(2, (int)Math.Round(estimatedScrollbarRows.Value, MidpointRounding.AwayFromZero)),
                    Strong = true,
                    Reason = "scrollbar_overshot_above_single_row_limit"
                };
            }

            var anchorStructuralEvidence = anchorUsable ? EvaluateAnchorStructure(beforeViewport, latestViewport) : structuralEvidence;
            if (anchorActive) evidence = SelectionAnchorAdvancePolicy.Reconcile(
                anchorStructuralEvidence, latestViewport.Anchor!, baselineAnchor!.Row!.Value);

            if (isFresh && anchorUsable && anchorFirstUniqueMilliseconds is null
                && latestViewport.Anchor is { Unique: true })
            {
                var shift = baselineAnchor!.Row - latestViewport.Anchor.Row;
                if (shift == 1 || (requestTwoRows && shift == 2))
                {
                    anchorFirstUniqueMilliseconds = totalWatch.Elapsed.TotalMilliseconds;
                }
            }

            if (isFresh && frameDistance <= RowScrollCoordinator.StableFrameTolerance
                && evidence.Decision == RowAdvanceDecision.TwoRows && evidence.Strong) unsafeShift = true;
            var observation = new RowScrollObservation(evidence, frameDistance, directionalScrollbarDelta,
                anchorActive && latestViewport.Anchor!.Unique ? baselineAnchor!.Row - latestViewport.Anchor.Row : null,
                isFresh);
            if (useGrid && !probeEnd)
                observation = observation with { ScrollbarPixelDelta = null, GridTracking = true };
            if (useGrid && !isFresh) interruptedTrack = true;
            if (useGrid && isFresh)
            {
                if ((latestViewport.FrameSequence == 0) != (lastGridSequence == 0) ||
                    lastGridSequence != 0 && latestViewport.FrameSequence <= lastGridSequence)
                    invalidFrameOrder = true;
                lastGridSequence = Math.Max(lastGridSequence, latestViewport.FrameSequence);
                if (latestViewport.Measurement is { } step)
                    movingFrames.Add(latestViewport.FrameSequence == 0
                        ? step with { Sequence = beforeViewport.Measurement!.Sequence + movingFrames.Count + 1 }
                        : step);
                if (latestViewport.Anchor is { Unique: true, Row: int row } selected
                    && selected.Column == baselineAnchor!.Column)
                {
                    int distance = baselineAnchor.Row!.Value - row;
                    observedMovement |= distance > 0;
                    if (observation.Stable)
                    {
                        backwards |= distance < furthest;
                        furthest = Math.Max(furthest, distance);
                    }
                }
            }
            if (isFresh && gridStableMilliseconds is null
                && observation.Stable
                && evidence.Decision is RowAdvanceDecision.OneRow or RowAdvanceDecision.TwoRows)
            {
                gridStableMilliseconds = totalWatch.Elapsed.TotalMilliseconds;
            }
            if (anchorTracking) scanLog.WriteEvent("WHEEL_ANCHOR_SAMPLE", $"fromTop={visibleTopLogicalRow}, phase={phase}, isNewFrame={isFresh}, {latestViewport.Anchor?.Describe()}, structuralDecision={anchorStructuralEvidence.Decision}, structuralStrong={anchorStructuralEvidence.Strong}, legacyStructuralDecision={structuralEvidence.Decision}");
            var sampleLimit = phase == RowScrollPhase.FastProbe
                ? RowScrollCoordinator.MaximumSamplesPerTick.ToString()
                : "settle";
            scanLog.WriteEvent("ROW_SCROLL_EVIDENCE", $"direction={direction}, phase={phase}, fromTop={visibleTopLogicalRow}, requestedToTop={targetTop}, tick={tick}/{maxTicks}, sample={sample}/{sampleLimit}, isNewFrame={isFresh}, decision={evidence.Decision}, bestRows={evidence.BestRows}, bestScore={evidence.BestScore}, secondScore={evidence.SecondScore}, margin={evidence.Margin}, strong={evidence.Strong}, movedDistance={evidence.MovedDistance}, frameDistance={frameDistance}, stable={observation.Stable}, scrollbarFound={scrollbar.Found}, scrollbarCenter={scrollbar.CenterY}, scrollbarDelta={ScrollbarDelta(beforeScrollbar, scrollbar)}, directionalScrollbarDelta={directionalScrollbarDelta}, scrollbarPixelsPerRow={scrollbarPixelsPerRow:F3}, scrollbarRun={scrollbar.StartY}-{scrollbar.EndY}, scores=0:{evidence.NoMoveScore}|1:{evidence.OneRowScore}|2:{evidence.TwoRowScore}, reason={evidence.Reason}");
#if SCANNER_201_OBSERVE
            navObserve201?.RecordSample(navScroll201, phase.ToString(), tick, sample,
                totalWatch.Elapsed.TotalMilliseconds, latestViewport.FrameSequence, captureGeneration,
                structuralEvidence.Decision, observation, latestViewport.Anchor, scrollbar,
                directionalScrollbarDelta, scrollbar.Found && scrollbar.IsNewFrame);
#endif
#if SCANNER_202_OBSERVE
            navObserve202?.Record(phase.ToString(), tick, sample, FrameMilliseconds(window),
                latestViewport.FrameSequence, captureGeneration, observation, latestViewport.Anchor,
                directionalScrollbarDelta, structuralEvidence);
#endif
            return observation;
        }

        void RecordMovement(RowScrollCoordinatorTrace trace)
        {
            var traceEvidence = trace.Observation.Evidence;
            if (trace.Action.StartsWith("enter_settle", StringComparison.Ordinal) && settleStartedTicks.Add(trace.Tick))
            {
                scanLog.WriteEvent("ROW_SCROLL_SETTLE_START", $"direction={direction}, fromTop={visibleTopLogicalRow}, requestedToTop={targetTop}, tick={trace.Tick}/{maxTicks}, triggerDecision={traceEvidence.Decision}, triggerAction={trace.Action}, frameDistance={trace.Observation.FrameDistance}, timeoutMs={budget}, quietWindowMs={quietWindow}, recoveryMs={(anchorActive ? 300 : 0)}, pollMs={pollMilliseconds}, reason={traceEvidence.Reason}");
            }

            if (trace.Action == "accept_settled")
            {
                scanLog.WriteEvent("ROW_SCROLL_SETTLE_ACCEPT", $"direction={direction}, fromTop={visibleTopLogicalRow}, requestedToTop={targetTop}, tick={trace.Tick}/{maxTicks}, sample={trace.Sample}, decision={traceEvidence.Decision}, bestScore={traceEvidence.BestScore}, margin={traceEvidence.Margin}, movedDistance={traceEvidence.MovedDistance}, frameDistance={trace.Observation.FrameDistance}, reason={traceEvidence.Reason}");
            }
            else if (trace.Action == "stop_ambiguous")
            {
                scanLog.WriteEvent("ROW_SCROLL_SETTLE_TIMEOUT", $"direction={direction}, fromTop={visibleTopLogicalRow}, requestedToTop={targetTop}, tick={trace.Tick}/{maxTicks}, sample={trace.Sample}, decision={traceEvidence.Decision}, bestScore={traceEvidence.BestScore}, margin={traceEvidence.Margin}, movedDistance={traceEvidence.MovedDistance}, frameDistance={trace.Observation.FrameDistance}, timeoutMs={budget}, quietWindowMs={quietWindow}, recoveryMs={(anchorActive ? 300 : 0)}, reason={traceEvidence.Reason}");
            }
            else if (trace.Action == "retry_after_full_no_move_window")
            {
                scanLog.WriteEvent("ROW_SCROLL_SECOND_TRANSACTION_ALLOWED", $"direction={direction}, fromTop={visibleTopLogicalRow}, requestedToTop={targetTop}, tick={trace.Tick}/{maxTicks}, sample={trace.Sample}, decision={traceEvidence.Decision}, movedDistance={traceEvidence.MovedDistance}, frameDistance={trace.Observation.FrameDistance}, scrollbarDelta={trace.Observation.ScrollbarPixelDelta}, stableNoMoveFrames=3, timeoutMs={budget}, quietWindowMs={quietWindow}, recoveryMs={(anchorActive ? 300 : 0)}, reason={traceEvidence.Reason}");
            }

            if (trace.Observation.ConfirmedZeroMovement)
            {
                scanLog.WriteEvent("ROW_SCROLL_NO_MOVE_CONFIRMED", $"direction={direction}, phase={trace.Phase}, fromTop={visibleTopLogicalRow}, requestedToTop={targetTop}, tick={trace.Tick}/{maxTicks}, sample={trace.Sample}, action={trace.Action}, bestScore={traceEvidence.BestScore}, margin={traceEvidence.Margin}, movedDistance={traceEvidence.MovedDistance}, frameDistance={trace.Observation.FrameDistance}, reason={traceEvidence.Reason}");
            }
        }

        var result = await RowScrollCoordinator.RunAsync(maxTicks, scrollAcceptMode, pollMilliseconds,
            DispatchWheelAsync, ObserveMovementAsync, RecordMovement,
            token, budget, anchorActive ? 300 : 0, quietWindow, () => window.ActiveMilliseconds, endProbe: probeEnd, allowSettledTwoRows: requestTwoRows);
#if SCANNER_201_OBSERVE
        navObserve201?.RecordCoordinatorResult(navScroll201, result.Outcome.ToString(), result.Evidence.Decision.ToString(), result.SettleElapsedMilliseconds);
#endif

        var remaining = holdUntil - window.ActiveMilliseconds;
        if (trackDuringHold && !withheld && remaining > 0)
            await window.DelayAsync((int)remaining, token);
        if (useGrid && (withheld || invalidFrameOrder || window.CaptureGeneration != recoveryGeneration))
            return ScrollRowsResult.Fail("滚动时窗口发生变化，已停止输入。");
        var settleTimeoutProvisional = RowScrollReleasePolicy.TryCreateSettleTimeoutProvisional(
            result,
            out var provisionalEvidence);
        var anchorShift = latestViewport.Anchor is { Unique: true } ? baselineAnchor!.Row - latestViewport.Anchor.Row : null;
        var anchorRescue = anchorActive && !result.Observation.CaptureInterrupted && result.Observation.IsNewFrame && latestViewport.IsNewFrame
            && (anchorShift == 1 || (requestTwoRows && allowTwoRows && anchorShift == 2));
        var provisionalAccepted = result.Accepted || settleTimeoutProvisional || anchorRescue;
        if (anchorRescue && !result.Accepted && !settleTimeoutProvisional)
            scanLog.WriteEvent("WHEEL_ANCHOR_RESCUE", $"fromTop={visibleTopLogicalRow}, reason={result.Evidence.Reason}");
        if (settleTimeoutProvisional)
        {
            scanLog.WriteEvent("ROW_SCROLL_SETTLE_RELEASE_VERIFY", $"direction={direction}, fromTop={visibleTopLogicalRow}, requestedToTop={targetTop}, tick={result.Tick}/{maxTicks}, sample={result.Sample}, provisionalDecision={provisionalEvidence.Decision}, bestRows={provisionalEvidence.BestRows}, bestScore={provisionalEvidence.BestScore}, secondScore={provisionalEvidence.SecondScore}, margin={provisionalEvidence.Margin}, movedDistance={provisionalEvidence.MovedDistance}, frameDistance={result.Observation.FrameDistance}, reason={provisionalEvidence.Reason}");
        }

        var finalObservation = result.Observation;
        var releaseConfirmed = false;
        var releaseLegacyEvidence = result.Evidence;
        var legacyReleaseStable = 0;
        var anchorReleaseStable = 0;
        var anchorReleaseTracker = new SelectionAnchorReleaseTracker();
        int? releasedAnchorRows = null;
        RowAdvanceDecision? legacyReleaseDecision = null;
        var releaseAnchorConflict = false;
        var releaseFallback = false;
        var bottomStableFrames = 0;
        int? observedThumbDelta = null;
        var freshReleaseSamples = 0;
        var releaseStableFrames = 0;
        var releaseWatch = Stopwatch.StartNew();
#if SCANNER_201_OBSERVE
        navObserve201?.AttachReleaseWatch(navScroll201, releaseWatch);
#endif
        var releaseStart = window.ActiveMilliseconds;
        var endProbeStopped = probeEnd && result.Outcome == RowScrollCoordinatorOutcome.NoMovementStop;
        var decisionStream = useGrid ? new NavigationRecovery202(requiredStableFrames: anchor.Policy.RequiredStableFrames) : null;
        NavigationMotion202? motion = null;
        long? lastMotionConfirmation = null;
        int endMatches = 0, gridSamples = 0;
        bool settlingAtTarget = false;
        long lastReleaseMs = -1;
        bool EndConfirmed() => endProbeStopped && (!useGrid || endMatches >= 2) &&
            ObservedInventory.ConfirmEnd(probeEnd, releasedAnchorRows, anchorReleaseStable,
                bottomStableFrames, anchor.Policy.RequiredStableFrames, releaseConflictSeen || recoveryGeneration != window.CaptureGeneration);
        window.MoveCursor(neutralPoint);
        if (provisionalAccepted || anchorTracking)
        {
            RowAdvanceDecision? releaseDecision = null;
            var previousReleaseGrid = latestViewport.Grid;
            var lastReleaseFrameSequence = lastObservedFrameSequence;
            var releaseBudget = Math.Clamp(budget + 100, 600, 800);
            var overlapMatches = 0;
            bool waitingForAlignment = false;
            var thumbSequence = beforeScrollbar.FrameSequence;
            for (var releaseSample = 1; releaseSample <= 96 && ScrollRecovery.ContinueRelease(
                     window.ActiveMilliseconds - releaseStart, freshReleaseSamples, waitingForAlignment ? 96 : releaseLimit,
                     waitingForAlignment ? 2000 : releaseBudget); releaseSample++)
            {
                // DXGI waits for the next desktop present. Keep the spaced second
                // confirmation and never count the pre-release frame twice.
                if (releaseSample > 1 || window.ActiveFrameBackend != "dxgi-raw" || !provisionalAccepted || probeEnd)
                    await window.DelayAsync(pollMilliseconds, token);
                var signatureWatch = Stopwatch.StartNew();
                var releasedViewport = CaptureViewportSignatures(window, listGridRect, rowSignatureRects,
                    anchorTracking ? profile : null, anchorUsable ? baselineAnchor!.Column : null,
                    // Use the same backend throughout a grid decision. Skip cached presents below.
                    staticSample: !useGrid && (endProbeStopped
                        || window.ActiveMilliseconds - releaseStart >= 250 && result.Observation.IsNewFrame && provisionalAccepted)
#if SCANNER_202_OBSERVE
                    , observe: navObserve202, release: true
#else
                    , measureGrid: useGrid
#endif
                    );
                signatureWatch.Stop();
                signatureMilliseconds += signatureWatch.Elapsed.TotalMilliseconds;
                var isFresh = FrameFreshness.IsDistinctNewFrame(releasedViewport.IsNewFrame, releasedViewport.FrameSequence, lastReleaseFrameSequence);
                if (!isFresh)
                {
                    // A cached read before the first present is not an observation.
                    // A gap after settling has started still cancels the speed allowance.
                    settlingAtTarget = false;
#if SCANNER_202_OBSERVE
                    navObserve202?.Record("Cached", result.Tick, releaseSample, FrameMilliseconds(window),
                        releasedViewport.FrameSequence, captureGeneration, new(default, 0, IsNewFrame: false),
                        releasedViewport.Anchor, null, default);
#endif
                    continue;
                }

                var releaseScrollbar = CaptureScrollbarThumbProbe(window, profile, releasedViewport.FrameSequence, captureGeneration);
                if (window.CaptureGeneration != captureGeneration)
                {
                    // Never combine confirmations across a backend rebuild or a focus change.
                    captureGeneration = window.CaptureGeneration;
#if SCANNER_202_OBSERVE
                    navObserve202?.Record("Reset", result.Tick, releaseSample, FrameMilliseconds(window),
                        releasedViewport.FrameSequence, captureGeneration, new(default, 0, CaptureInterrupted: true),
                        releasedViewport.Anchor, null, default);
#endif
                    releaseStableFrames = legacyReleaseStable = overlapMatches = bottomStableFrames = anchorReleaseStable = 0;
                    releaseStart = window.ActiveMilliseconds;
                    freshReleaseSamples = 0;
                    thumbSequence = -1;
                    delayedConfirmed = twoRowsConfirmed = false;
                    anchorReleaseTracker = new SelectionAnchorReleaseTracker();
                    previousReleaseGrid = releasedViewport.Grid;
                    lastReleaseFrameSequence = releasedViewport.FrameSequence;
                    continue;
                }
                freshReleaseSamples++;
                lastReleaseFrameSequence = releasedViewport.FrameSequence;
                var movedDistance = SignatureDistance(beforeGrid, releasedViewport.Grid);
                var frameDistance = SignatureDistance(previousReleaseGrid, releasedViewport.Grid);
                previousReleaseGrid = releasedViewport.Grid;
                latestViewport = releasedViewport;
                latestThumb = releaseScrollbar;
                var verification = VerifyOneRowDown(beforeRows, releasedViewport.Rows);
                var releaseStructuralEvidence = RowAdvanceEvaluator.Evaluate(
                    verification.NoMoveScore,
                    verification.OneRowScore,
                    verification.TwoRowScore,
                    movedDistance);
                var trackBottom = window.ToScreenPoint(profile.Point("scrollBarBottom")).Y;
                var thumbFresh = FrameFreshness.IsDistinctNewFrame(releaseScrollbar.IsNewFrame, releaseScrollbar.FrameSequence, thumbSequence);
                if (thumbFresh) thumbSequence = releaseScrollbar.FrameSequence;
                bottomStableFrames = thumbFresh && (observeEnd
                    ? ObservedInventory.AtTrackEnd(releaseScrollbar.Found, releaseScrollbar.StartY, releaseScrollbar.EndY, trackBottom)
                        && ScrollbarDelta(beforeScrollbar, releaseScrollbar) == 0
                    : releaseScrollbar.Found && releaseScrollbar.EndY >= trackBottom - Math.Max(2, window.ClientScreenRect.Height / 270))
                    ? bottomStableFrames + 1 : 0;
                var releaseScrollbarDelta = ScrollbarDelta(beforeScrollbar, releaseScrollbar);
                observedThumbDelta = thumbFresh ? releaseScrollbarDelta : null;
                var releaseEvidence = releaseScrollbarDelta is int releasePixelDelta
                    ? RowAdvanceEvaluator.ReconcileScrollbarPosition(releaseStructuralEvidence, releasePixelDelta, scrollbarPixelsPerRow)
                    : releaseStructuralEvidence;
                releaseLegacyEvidence = releaseEvidence;
                var stableFrame = frameDistance <= RowScrollCoordinator.StableFrameTolerance;
                if (stableFrame && releaseEvidence.Decision is RowAdvanceDecision.OneRow or RowAdvanceDecision.TwoRows)
                    legacyReleaseStable = legacyReleaseDecision == releaseEvidence.Decision ? legacyReleaseStable + 1 : 1;
                else legacyReleaseStable = 0;
                legacyReleaseDecision = releaseEvidence.Decision;
                if (anchorUsable)
                {
                    var observed = releasedViewport.Anchor!;
                    var pitch = EvaluateAnchorStructure(beforeViewport, releasedViewport);
                    var anchored = SelectionAnchorAdvancePolicy.Reconcile(pitch, observed, baselineAnchor!.Row!.Value);
                    anchorReleaseTracker.Observe(observed, anchored, stableFrame, isFresh);
                    anchorReleaseStable = anchorReleaseTracker.StableFrames;
                    releasedAnchorRows = observed.Unique ? baselineAnchor.Row - observed.Row : null;
                    releaseAnchorConflict = anchored.Reason is "anchor_structure_conflict" or "anchor_grid_movement_conflict" or "anchor_impossible_shift";
                    scanLog.WriteEvent("WHEEL_ANCHOR_RELEASE", $"fromTop={visibleTopLogicalRow}, sample={freshReleaseSamples}, {observed.Describe()}, anchorRowsAdvanced={releasedAnchorRows?.ToString() ?? "unknown"}, stableFrames={anchorReleaseStable}, decision={anchored.Decision}, reason={anchored.Reason}");
                    if (anchorActive)
                    {
                        releaseConflictSeen |= stableFrame && releaseAnchorConflict;
                        if (releaseConflictSeen)
                            delayedConfirmed = delayed.Observe(stableFrame, releasedAnchorRows, anchored.Reason,
                                observed.Column == baselineAnchor.Column, observedThumbDelta, scrollbarPixelsPerRow,
                                releaseStructuralEvidence, recoveryGeneration == captureGeneration && !result.Observation.CaptureInterrupted);
                        unsafeShift |= stableFrame && (releasedAnchorRows is < 0 or > 1
                            || (pitch.Strong && pitch.Decision == RowAdvanceDecision.TwoRows));
                        if (allowTwoRows && !useGrid && recoveryGeneration == captureGeneration)
                        {
                            twoRowsConfirmed = overshoot.Observe(baselineAnchor, observed, anchored,
                                beforeViewport.AnchorRows!, releasedViewport.AnchorRows!, stableFrame,
                                thumbFresh, releaseScrollbarDelta, scrollbarPixelsPerRow, releaseConflictSeen);
                        }
                        overlapMatches = !observed.Unique && stableFrame && ScrollRecovery.CanConfirmOverlap(
                            pitch, releaseLegacyEvidence, releaseScrollbarDelta, thumbFresh, releaseConflictSeen)
                            ? overlapMatches + 1 : 0;
                        releaseEvidence = anchored;
                    }
                }
                finalObservation = new RowScrollObservation(releaseEvidence, frameDistance, anchorActive ? null : releaseScrollbarDelta, releasedAnchorRows, isFresh);

                if (finalObservation.Stable
                    && releaseEvidence.Decision is RowAdvanceDecision.OneRow or RowAdvanceDecision.TwoRows)
                {
                    if (releaseDecision == releaseEvidence.Decision)
                    {
                        releaseStableFrames++;
                    }
                    else
                    {
                        releaseDecision = releaseEvidence.Decision;
                        releaseStableFrames = 1;
                    }
                }
                else
                {
                    releaseDecision = null;
                    releaseStableFrames = 0;
                }

                scanLog.WriteEvent("ROW_SCROLL_RELEASE_EVIDENCE", $"direction={direction}, fromTop={visibleTopLogicalRow}, requestedToTop={targetTop}, sample={freshReleaseSamples}/{releaseLimit}, provisionalDecision={provisionalEvidence.Decision}, decision={releaseEvidence.Decision}, bestRows={releaseEvidence.BestRows}, bestScore={releaseEvidence.BestScore}, secondScore={releaseEvidence.SecondScore}, margin={releaseEvidence.Margin}, movedDistance={releaseEvidence.MovedDistance}, frameDistance={frameDistance}, stable={finalObservation.Stable}, stableMatches={releaseStableFrames}/{VerifiedScrollReleaseStableFrames}, scrollbarFound={releaseScrollbar.Found}, scrollbarCenter={releaseScrollbar.CenterY}, directionalScrollbarDelta={releaseScrollbarDelta}, scrollbarPixelsPerRow={scrollbarPixelsPerRow:F3}, scores=0:{releaseEvidence.NoMoveScore}|1:{releaseEvidence.OneRowScore}|2:{releaseEvidence.TwoRowScore}, reason={releaseEvidence.Reason}");
#if SCANNER_201_OBSERVE
                navObserve201?.RecordSample(navScroll201, NavigationObservation201Sink.ReleasePhaseName, result.Tick,
                    freshReleaseSamples, totalWatch.Elapsed.TotalMilliseconds, releasedViewport.FrameSequence,
                    captureGeneration, releaseStructuralEvidence.Decision, finalObservation, releasedViewport.Anchor,
                    releaseScrollbar, releaseScrollbarDelta, thumbFresh);
#endif
#if SCANNER_202_OBSERVE
                navObserve202?.Record("Release", result.Tick, releaseSample, FrameMilliseconds(window),
                    releasedViewport.FrameSequence, captureGeneration, finalObservation, releasedViewport.Anchor,
                    releaseScrollbarDelta, releaseStructuralEvidence);
#endif
                if (unsafeShift && !allowTwoRows) break;
                if (unsafeShift && !twoRowsConfirmed && !useGrid) continue;
                if (useGrid)
                {
                    if (window.CaptureGeneration != recoveryGeneration || backwards || furthest > (allowTwoRows ? 2 : 1) ||
                        (releasedViewport.FrameSequence == 0) != (lastGridSequence == 0) ||
                        lastGridSequence != 0 && releasedViewport.FrameSequence <= lastGridSequence ||
                        beforeViewport.Measurement is not { } start || releasedViewport.Measurement is not { } end ||
                        start.Generation != end.Generation || start.Backend != end.Backend ||
                        start.TimeMs >= end.TimeMs || start.Sequence >= end.Sequence || end.TimeMs <= lastReleaseMs)
                        return ScrollRowsResult.Fail("滚动期间的画面记录不连续或列表发生回弹。");
                    var pair = GridEvidence202.MeasurePair(start, end);
                    lastGridSequence = releasedViewport.FrameSequence;
                    lastReleaseMs = end.TimeMs;
                    if (!interruptedTrack) motion ??= NavigationMotion202.Assess(start, movingFrames);
                    if (freshReleaseSamples == 1)
                        scanLog.WriteEvent("GRID_MEASUREMENT", $"top={visibleTopLogicalRow}, trajectory={motion?.Status}, shift={motion?.Track?.Pixels}, border={motion?.Track?.Net}, content={pair.ContentRows}, distributed={pair.DistributedRows}, regions={string.Join('/', pair.RegionRows!)}, firstFreshAttempt={releaseSample}");
                    // A stationary hover at the end is provisional. A delayed step after
                    // release must pass the same two-frame decision as any other step.
                    // Only a return to the original slot can be a short end stretch.
                    bool checkOrigin = endProbeStopped && releasedAnchorRows == 0;
                    var reading = GridEvidence202.Observe(end.Sequence, end.Generation, end.TimeMs, isFresh,
                        stableFrame, pair, baselineAnchor!.Row!.Value, baselineAnchor.Column!.Value,
                        releasedViewport.Anchor is { Unique: true } match ? match.Row : null,
                        releasedViewport.Anchor?.Column, allowTwoRows, pendingOffset, observedMovement,
                        checkOrigin ? null : motion, lastMotionConfirmation);
                    if (reading.Candidate is NavigationCandidate202.OneRow or NavigationCandidate202.TwoRows &&
                        furthest > releasedAnchorRows)
                        reading = reading with { Candidate = NavigationCandidate202.Rebound, Reason = "pre_release_shift_conflict" };
                    if (freshReleaseSamples == 1)
                        settlingAtTarget = result.Accepted && !probeEnd && !interruptedTrack &&
                            !stableFrame && reading.Candidate == NavigationCandidate202.Partial &&
                            releasedAnchorRows == plannedDetents && releaseEvidence.AcceptedRows == plannedDetents;
                    if (window.ActiveMilliseconds - releaseStart > NavigationMotion202.MaxGapMs)
                        settlingAtTarget = false;
                    observedMovement |= releasedAnchorRows > 0;
                    lastMotionConfirmation = reading.Reason == "motion_cross_check" ? end.TimeMs : null;
                    endMatches = checkOrigin && reading.Candidate == NavigationCandidate202.NoMove ? endMatches + 1 : 0;
                    if (endMatches > 0)
                    {
                        if (EndConfirmed()) break;
                        continue;
                    }
                    var verdict = decisionStream!.Observe(reading);
                    gridSamples++;
                    scanLog.WriteEvent("GRID_DECISION", $"top={visibleTopLogicalRow}, sample={gridSamples}, action={verdict.Action}, candidate={reading.Candidate}, observation={reading.Reason}, reason={verdict.Reason}");
                    if (verdict.Action == NavigationAction202.Observe) continue;
                    if (verdict.Action != NavigationAction202.Commit || verdict.Rows != releasedAnchorRows ||
                        releaseEvidence.AcceptedRows != verdict.Rows || anchorReleaseStable < anchor.Policy.RequiredStableFrames ||
                        releaseConflictSeen)
                        return ScrollRowsResult.Fail("网格与选中位置未能共同确认移动距离。");
                    if (verdict.Rows == 2)
                    {
                        if (!allowTwoRows || !OvershootRecovery.OverlapMatches(beforeViewport.AnchorRows!, releasedViewport.AnchorRows!))
                            return ScrollRowsResult.Fail("未能确认双行滚动后的重叠位置。");
                        twoRowsConfirmed = true;
                        finalObservation = finalObservation with
                        {
                            Evidence = releaseEvidence with { Reason = "verified_two_row_recovery" }
                        };
                    }
                    provisionalAccepted = releaseConfirmed = true;
                    break;
                }
                if (EndConfirmed()) break;
                // A selection border can reach the next row while all rows
                // are still between slots. Do not click or issue a second tick.
                if (continuity is not null && anchorActive && releasedAnchorRows == 1
                    && releaseEvidence.Decision == RowAdvanceDecision.OneRow && stableFrame)
                {
                    var alignment = ReleaseAlignment.Evaluate(releaseEvidence.OneRowScore, releaseScrollbarDelta,
                        scrollbarPixelsPerRow, observedThumbDelta, releaseStructuralEvidence);
#if SCANNER_202_OBSERVE
                    scanLog.ObserveAlignment(visibleTopLogicalRow, freshReleaseSamples, captureGeneration,
                        releasedViewport.FrameSequence, window.ActiveMilliseconds - releaseStart,
                        releaseStructuralEvidence, releaseEvidence, releaseStableFrames, alignment,
                        waitingForAlignment ? 96 : releaseLimit, waitingForAlignment ? 2000 : releaseBudget);
#endif
                    if (!alignment.Accepted)
                    {
                        if (!waitingForAlignment)
                            scanLog.WriteEvent("VIEWPORT_WAIT_ALIGNMENT", $"fromTop={visibleTopLogicalRow}, score={releaseEvidence.OneRowScore}, travel={releaseScrollbarDelta}, pitch={scrollbarPixelsPerRow:F2}");
                        waitingForAlignment = true;
                        releaseStableFrames = 0;
                        continue;
                    }
                }
                if (releaseStableFrames >= VerifiedScrollReleaseStableFrames
                    && (!anchorActive || anchorReleaseStable >= anchor.Policy.RequiredStableFrames))
                {
                    if (twoRowsConfirmed && releasedAnchorRows == 2)
                    {
                        provisionalAccepted = true;
                        finalObservation = finalObservation with
                        {
                            Evidence = releaseEvidence with { Reason = "verified_two_row_recovery" }
                        };
                    }
                    if (!provisionalAccepted && anchorActive && releasedAnchorRows == 1
                        && result.Outcome == RowScrollCoordinatorOutcome.AmbiguousStop
                        && (!releaseConflictSeen || delayedConfirmed && recoveryGeneration == window.CaptureGeneration))
                    {
                        provisionalAccepted = true;
                        if (delayedConfirmed)
                        {
                            await window.DelayAsync(Math.Max(60, profile.LoadPollMs), token);
                            if (!SameViewport(latestViewport.Rows, CaptureRowSignatures(window, rowSignatureRects))
                                || recoveryGeneration != window.CaptureGeneration)
                                return ScrollRowsResult.Fail("延迟滚动后列表再次移动。");
                        }
                        scanLog.WriteEvent("WHEEL_ANCHOR_RESCUE", $"fromTop={visibleTopLogicalRow}, reason=late_stable_release, delayed={delayedConfirmed}");
                    }
                    if (waitingForAlignment)
                        scanLog.WriteEvent("VIEWPORT_ALIGNED", $"fromTop={visibleTopLogicalRow}, score={releaseEvidence.OneRowScore}, travel={releaseScrollbarDelta}");
                    releaseConfirmed = true;
#if SCANNER_201_OBSERVE
                    navObserve201?.MarkReleaseConfirmed(navScroll201);
#endif
                    break;
                }
            }
            if (!useGrid && !waitingForAlignment && anchorActive && !unsafeShift && !releaseConfirmed && !releaseConflictSeen && overlapMatches >= 2
                && latestViewport.Anchor is { Unique: false } && anchor.Mode == SelectionAnchorMode.Verify
                && legacyReleaseStable >= VerifiedScrollReleaseStableFrames)
            {
                // Re-evaluate the same release frames. No new gesture or baseline is permitted here.
                releaseFallback = true;
                releaseConfirmed = true;
#if SCANNER_201_OBSERVE
                navObserve201?.MarkReleaseConfirmed(navScroll201);
#endif
                provisionalAccepted = true;
                finalObservation = finalObservation with
                {
                    Evidence = releaseLegacyEvidence with { Reason = "verified_overlap_one_row" }
                };
                scanLog.WriteEvent("WHEEL_ANCHOR_FALLBACK", $"fromTop={visibleTopLogicalRow}, reason=release_anchor_unavailable, legacyDecision={releaseLegacyEvidence.Decision}");
            }
        }

        if (anchor.Mode == SelectionAnchorMode.Shadow && anchorUsable)
        {
            var anchorReady = anchorReleaseStable >= anchor.Policy.RequiredStableFrames;
            var legacyRows = provisionalAccepted && releaseConfirmed ? finalObservation.Evidence.AcceptedRows : null;
            var agreement = anchorReady && legacyRows.HasValue ? (legacyRows == releasedAnchorRows ? "true" : "false") : "na";
            scanLog.WriteEvent("WHEEL_ANCHOR_SHADOW", $"fromTop={visibleTopLogicalRow}, agreement={agreement}, anchorRows={releasedAnchorRows?.ToString() ?? "unknown"}, legacyRows={legacyRows?.ToString() ?? "unknown"}, wouldRescue={anchorReady && releasedAnchorRows == 1 && !legacyRows.HasValue}");
        }
        if (unsafeShift && !(twoRowsConfirmed && releaseConfirmed && recoveryGeneration == window.CaptureGeneration
            && releasedAnchorRows == 2))
        {
            scanLog.WriteEvent("ROW_SCROLL_OVERSHOT_BLOCKED", $"fromTop={visibleTopLogicalRow}, reason=unsafe_shift");
            return ScrollRowsResult.Fail("滚动方向或行数异常，未继续发送滚轮。", evidence: finalObservation.Evidence);
        }
        if (anchorActive && releaseAnchorConflict)
            scanLog.WriteEvent("WHEEL_ANCHOR_CONFLICT", $"fromTop={visibleTopLogicalRow}, reason={finalObservation.Evidence.Reason}");
        if (anchorActive && result.Outcome == RowScrollCoordinatorOutcome.NoMovementStop && !releaseConfirmed
            && (observeEnd
                ? EndConfirmed()
                : SelectionAnchorAdvancePolicy.IsObservedBottom(result.Tick, anchorReleaseStable, releasedAnchorRows, bottomStableFrames, anchor.Policy.RequiredStableFrames)))
        {
            scanLog.WriteEvent("WHEEL_ANCHOR_BOTTOM_CONFIRMED", $"fromTop={visibleTopLogicalRow}, ticks={result.Tick}, anchorRows=0, bottomStableFrames={bottomStableFrames}, evidence=anchor_zero_and_thumb_at_track_end");
            var bottom = ScrollRowsResult.Bottom(latestViewport.Rows, latestThumb);
            if (useGrid && beforeViewport.Measurement is { } initial && latestViewport.Measurement is { } last)
            {
                bottom = bottom with
                {
                    ObservedEndReturn = NavigationMotion202.ReturnedAtEnd(initial, movingFrames, last),
                    GridOriginConfirmed = endMatches >= 2,
                    ExpectedSelection = new SelectionGridCell(baselineAnchor!.Row!.Value, baselineAnchor.Column!.Value)
                };
                scanLog.WriteEvent("GRID_END_RETURN", $"top={visibleTopLogicalRow}, observed={bottom.ObservedEndReturn}, gridMatches={endMatches}");
            }
            return bottom;
        }

        releaseWatch.Stop();
        totalWatch.Stop();

        var rawReleaseReason = finalObservation.Evidence.Reason;
        string? releaseSubReason = null;
        var evidence = result.Outcome == RowScrollCoordinatorOutcome.NoMovementStop && !releaseConfirmed
            ? result.Evidence with { Reason = "scroll_no_movement_after_max_ticks" }
            : finalObservation.Evidence;
        if (provisionalAccepted && !releaseConfirmed)
        {
            releaseSubReason = releaseAnchorConflict
                ? $"anchor_conflict:{rawReleaseReason}"
                : releasedAnchorRows == 0 || finalObservation.Evidence.Decision == RowAdvanceDecision.NoMove
                    ? "rebounded_to_zero"
                    : releasedAnchorRows == 1 && (!finalObservation.Stable || releaseStableFrames < VerifiedScrollReleaseStableFrames)
                        ? "still_settling_after_release"
                        : string.IsNullOrWhiteSpace(rawReleaseReason)
                            ? "unconfirmed"
                            : rawReleaseReason;
            evidence = evidence with
            {
                Decision = RowAdvanceDecision.Ambiguous,
                Reason = "cursor_release_unconfirmed"
            };
        }
        else if (provisionalAccepted && evidence.Decision != provisionalEvidence.Decision)
        {
            scanLog.WriteEvent("ROW_SCROLL_RELEASE_RECLASSIFIED", $"direction={direction}, fromTop={visibleTopLogicalRow}, requestedToTop={targetTop}, provisionalDecision={provisionalEvidence.Decision}, finalDecision={evidence.Decision}, movedDistance={evidence.MovedDistance}, frameDistance={finalObservation.FrameDistance}, scores=0:{evidence.NoMoveScore}|1:{evidence.OneRowScore}|2:{evidence.TwoRowScore}, reason={evidence.Reason}");
        }

        var observationPhase = provisionalAccepted ? "PostCursorRelease" : result.Phase.ToString();
        var details = ScanDiagnosticDetails.RowScroll(
            direction,
            result.Tick,
            maxTicks,
            result.Sample,
            evidence.Decision,
            evidence.NoMoveScore,
            evidence.OneRowScore,
            evidence.TwoRowScore,
            evidence.BestScore,
            evidence.SecondScore,
            evidence.Margin,
            evidence.MovedDistance,
            finalObservation.FrameDistance,
            observationPhase,
            result.SettleSamples,
            result.SettleElapsedMilliseconds,
            evidence.Reason);
        if (!string.IsNullOrWhiteSpace(releaseSubReason))
        {
            var enriched = new Dictionary<string, object?>(details)
            {
                ["releaseSubReason"] = releaseSubReason,
                ["releaseFreshSamples"] = freshReleaseSamples,
                ["releaseSampleLimit"] = releaseLimit
            };
            details = enriched;
        }
        scanLog.WriteEvent("ROW_SCROLL_TIMING", $"direction={direction}, phase={observationPhase}, fromTop={visibleTopLogicalRow}, toTop={targetTop}, tick={result.Tick}/{maxTicks}, scroll_tick_wait_ms={wheelWaitMilliseconds:F1}, list_stable_ms={Math.Max(0, totalWatch.Elapsed.TotalMilliseconds - wheelWaitMilliseconds - signatureMilliseconds):F1}, row_signature_ms={signatureMilliseconds:F1}, settle_samples={result.SettleSamples}, settle_elapsed_ms={result.SettleElapsedMilliseconds:F1}, post_scroll_viewport_ms={totalWatch.Elapsed.TotalMilliseconds:F1}, anchor_first_unique_ms={FormatOptionalMs(anchorFirstUniqueMilliseconds)}, grid_stable_ms={FormatOptionalMs(gridStableMilliseconds)}, release_ms={releaseWatch.Elapsed.TotalMilliseconds:F1}");

        if (!provisionalAccepted)
        {
            if (result.Outcome == RowScrollCoordinatorOutcome.NoMovementStop)
            {
                scanLog.WriteEvent("ROW_SCROLL_FAIL", $"direction={direction}, fromTop={visibleTopLogicalRow}, expectedToTop={targetTop}, ticks={result.Tick}/{maxTicks}, decision={evidence.Decision}, movedDistance={evidence.MovedDistance}, scores=0:{evidence.NoMoveScore}|1:{evidence.OneRowScore}|2:{evidence.TwoRowScore}, reason=scroll_no_movement_after_max_ticks");
                return ScrollRowsResult.Fail(
                    $"scroll produced no confirmed movement after {result.Tick} tick(s)",
                    evidence,
                    details);
            }

            scanLog.WriteEvent("ROW_SCROLL_AMBIGUOUS_STOP", $"direction={direction}, phase={result.Phase}, fromTop={visibleTopLogicalRow}, expectedToTop={targetTop}, tick={result.Tick}/{maxTicks}, sample={result.Sample}, settleSamples={result.SettleSamples}, settleElapsedMs={result.SettleElapsedMilliseconds:F1}, decision={evidence.Decision}, bestRows={evidence.BestRows}, bestScore={evidence.BestScore}, secondScore={evidence.SecondScore}, margin={evidence.Margin}, movedDistance={evidence.MovedDistance}, frameDistance={result.Observation.FrameDistance}, scores=0:{evidence.NoMoveScore}|1:{evidence.OneRowScore}|2:{evidence.TwoRowScore}, reason={evidence.Reason}");
            return ScrollRowsResult.Fail(
                $"scroll evidence remained ambiguous after {result.Sample} sample(s): {evidence.Reason}",
                evidence,
                details);
        }

        if (!releaseConfirmed)
        {
            scanLog.WriteEvent("ROW_SCROLL_RELEASE_UNCONFIRMED", $"direction={direction}, fromTop={visibleTopLogicalRow}, expectedToTop={targetTop}, provisionalDecision={provisionalEvidence.Decision}, decision={evidence.Decision}, movedDistance={evidence.MovedDistance}, frameDistance={finalObservation.FrameDistance}, scores=0:{evidence.NoMoveScore}|1:{evidence.OneRowScore}|2:{evidence.TwoRowScore}, freshSamples={freshReleaseSamples}/{releaseLimit}, anchorRows={releasedAnchorRows?.ToString() ?? "unknown"}, anchorStable={anchorReleaseStable}, releaseStable={releaseStableFrames}, subReason={releaseSubReason ?? "unknown"}, reason={evidence.Reason}");
            return ScrollRowsResult.Fail(
                $"scroll movement did not remain confirmed after releasing the list hover ({releaseSubReason ?? "unconfirmed"})",
                evidence,
                details);
        }

        var rowsAdvanced = evidence.AcceptedRows ?? 0;
        if (rowsAdvanced <= 0)
        {
            return ScrollRowsResult.Fail("row-scroll coordinator accepted a non-positive decision", evidence, details);
        }

        if (rowsAdvanced == 2 && (!allowTwoRows || !twoRowsConfirmed || releasedAnchorRows != 2))
        {
            scanLog.WriteEvent("ROW_SCROLL_OVERSHOT_BLOCKED", $"direction={direction}, fromTop={visibleTopLogicalRow}, requestedToTop={targetTop}, rowsAdvanced=2, tick={result.Tick}/{maxTicks}, sample={result.Sample}, bestScore={evidence.BestScore}, margin={evidence.Margin}, movedDistance={evidence.MovedDistance}, reason=strict_single_row_path");
            return ScrollRowsResult.Fail(
                "scroll advanced two rows while the current traversal requires exactly one row",
                evidence,
                details);
        }

        var estimatedTop = Math.Min(maxVisibleTop, visibleTopLogicalRow + rowsAdvanced);
        if (anchorActive && !releaseFallback)
        {
            window.ScrollRecovery.Record(captureGeneration, result.SettleElapsedMilliseconds);
            if (observeEnd && recoveryGeneration == window.CaptureGeneration
                && observedThumbDelta is > 0
                && ((rowsAdvanced == 1 && releasedAnchorRows == 1)
                    || (rowsAdvanced == 2 && twoRowsConfirmed && releasedAnchorRows == 2)))
                window.ScrollRecovery.RecordPitch(captureGeneration, observedThumbDelta.Value, rowsAdvanced);
        }
        if (anchorTracking && anchor.Verify)
            scanLog.WriteEvent("WHEEL_ANCHOR_DECISION", $"fromTop={visibleTopLogicalRow}, mode={anchor.Mode}, rowsAdvanced={rowsAdvanced}, source={(anchorActive && !releaseFallback ? "anchor" : "fallback")}, reason={evidence.Reason}");
        scanLog.WriteEvent(doneEvent, $"direction={direction}, phase={observationPhase}, fromTop={visibleTopLogicalRow}, estimatedToTop={estimatedTop}, requestedToTop={targetTop}, rowsAdvanced={rowsAdvanced}, tick={result.Tick}/{maxTicks}, sample={result.Sample}, settleSamples={result.SettleSamples}, settleElapsedMs={result.SettleElapsedMilliseconds:F1}, decision={evidence.Decision}, bestScore={evidence.BestScore}, margin={evidence.Margin}, movedDistance={evidence.MovedDistance}, frameDistance={finalObservation.FrameDistance}, reason={evidence.Reason}");
        return ScrollRowsResult.Ok(
            $"confirmed {direction} movement of {rowsAdvanced} row(s) from {visibleTopLogicalRow}",
            rowsAdvanced,
            latestViewport.Rows,
            evidence,
            details,
            rowsAdvanced == 2 ? RowShiftProof.TwoRows : releaseFallback ? RowShiftProof.Overlap
                : anchorActive && releasedAnchorRows == 1 ? RowShiftProof.Anchor : RowShiftProof.Legacy,
            anchorActive && !releaseFallback && latestViewport.Anchor is { Unique: true, Row: int ar, Column: int ac }
                ? new SelectionGridCell(ar, ac) : null, latestThumb)
            with { CoolDown = FixedTwoRowScrollPolicy.NeedsCooldown(result.Tick, requestTwoRows, rowsAdvanced,
                anchor.Policy.RequiredStableFrames, freshReleaseSamples, settlingAtTarget) };
#if SCANNER_201_OBSERVE
        }
        catch (Exception ex)
        {
            navObserve201?.SafeRecordAbort(navScroll201, ex.GetType().Name);
            throw;
        }
        finally
        {
            CompleteNavScroll201();
        }
#endif
    }
}
