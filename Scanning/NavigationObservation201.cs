#if SCANNER_201_OBSERVE
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using ZZZScannerNext.Core;

namespace ZZZScannerNext.Scanning;

internal sealed class NavigationObservation201Sink
{
    public const string BuildStamp = "2.0.1-s04-observe";
    public const string TraceEnvVarName = "ZZZ_SCANNER_S21_NAV_TRACE";
    public const string ObservationFileName = "s21-nav-observation.json";
    public const string ReleasePhaseName = "Release";
    public const int DefaultMaxScrolls = 256;
    public const int MaxAllowedScrolls = 256;
    public const int DefaultMaxSamplesPerScroll = 64;
    public const int MaxAllowedSamplesPerScroll = 256;
    public const int MaxPreWheelFailures = 64;

    private readonly List<ObservedScroll201> _scrolls = [];
    private readonly List<ObservedPreWheelFailure201> _preWheelFailures = [];
    private int _scrollOrdinal;

    public NavigationObservation201Sink(
        int maxScrolls = DefaultMaxScrolls,
        int maxSamplesPerScroll = DefaultMaxSamplesPerScroll)
    {
        MaxScrolls = Math.Clamp(maxScrolls, 1, MaxAllowedScrolls);
        MaxSamplesPerScroll = Math.Clamp(maxSamplesPerScroll, 1, MaxAllowedSamplesPerScroll);
    }

    public static NavigationObservation201Sink? TryCreateFromEnvironment()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(TraceEnvVarName), "1", StringComparison.Ordinal))
            return null;
        return new NavigationObservation201Sink(DefaultMaxScrolls, DefaultMaxSamplesPerScroll);
    }

    public int MaxScrolls { get; }
    public int MaxSamplesPerScroll { get; }
    public bool OverflowedScrolls { get; private set; }
    public int DroppedScrolls { get; private set; }
    public int OverflowedSamplesTotal { get; private set; }
    public int DroppedSamplesTotal { get; private set; }
    public bool PreWheelFailuresOverflowed { get; private set; }
    public int DroppedPreWheelFailures { get; private set; }
    public int ObserverErrorCount { get; private set; }
    public bool DisabledByError { get; private set; }
    public string? LastObserverError { get; private set; }
    public IReadOnlyList<ObservedScroll201> Scrolls => _scrolls;
    public IReadOnlyList<ObservedPreWheelFailure201> PreWheelFailures => _preWheelFailures;

    internal Action<int>? FaultHookOnSample { get; set; }
    public ObservedScroll201? LastBegunScroll { get; private set; }

    public void ClearLastBegun()
    {
        LastBegunScroll = null;
    }

    public ObservedScroll201? BeginScroll(
        int? iteration,
        int fromTop,
        int requestedToTop,
        int maxVisibleTop,
        bool allowTwoRows,
        bool observeEnd,
        bool probeEnd,
        int scrollTickDelayMs,
        int settleBudgetMs,
        int quietWindowMs,
        double scrollbarPixelsPerRow,
        SelectionAnchorObservation? beforeAnchor,
        ScanController.ScrollbarThumbProbe beforeScrollbar,
        int captureGenerationStart,
        string activeCaptureMode,
        string activeFrameBackend)
    {
        LastBegunScroll = null;
        if (DisabledByError) return null;
        try
        {
            _scrollOrdinal++;
            if (_scrolls.Count >= MaxScrolls)
            {
                OverflowedScrolls = true;
                DroppedScrolls++;
                return null;
            }

            var scroll = new ObservedScroll201
            {
                ScrollOrdinal = _scrollOrdinal,
                Iteration = iteration,
                FromTop = fromTop,
                RequestedToTop = requestedToTop,
                MaxVisibleTop = maxVisibleTop,
                AllowTwoRows = allowTwoRows,
                ObserveEnd = observeEnd,
                ProbeEnd = probeEnd,
                ScrollTickDelayMs = scrollTickDelayMs,
                SettleBudgetMs = settleBudgetMs,
                QuietWindowMs = quietWindowMs,
                ScrollbarPixelsPerRow = Math.Round(scrollbarPixelsPerRow, 4),
                BeforeAnchor = new ObservedNavAnchor201(
                    beforeAnchor?.Verdict.ToString() ?? SelectionAnchorVerdict.None.ToString(),
                    beforeAnchor?.Row,
                    beforeAnchor?.Column,
                    beforeAnchor?.BestScore,
                    beforeAnchor?.SecondScore),
                BeforeScrollbar = new ObservedNavScrollbar201(
                    beforeScrollbar.Found,
                    beforeScrollbar.StartY,
                    beforeScrollbar.EndY,
                    beforeScrollbar.CenterY,
                    beforeScrollbar.FrameSequence),
                CaptureGenerationStart = captureGenerationStart,
                ActiveCaptureMode = activeCaptureMode,
                ActiveFrameBackend = activeFrameBackend,
                WallWatch = Stopwatch.StartNew(),
                FullWallWatch = Stopwatch.StartNew()
            };
            _scrolls.Add(scroll);
            LastBegunScroll = scroll;
            return scroll;
        }
        catch (Exception ex)
        {
            DisableOnError(ex);
            return null;
        }
    }

    public void SafeRecordPreWheelFailure(int iteration, int fromTop, string reason, int captureGeneration)
    {
        if (DisabledByError) return;
        try
        {
            if (_preWheelFailures.Count >= MaxPreWheelFailures)
            {
                PreWheelFailuresOverflowed = true;
                DroppedPreWheelFailures++;
                return;
            }
            _preWheelFailures.Add(new ObservedPreWheelFailure201
            {
                Iteration = iteration,
                FromTop = fromTop,
                Reason = reason ?? "",
                CaptureGeneration = captureGeneration
            });
        }
        catch (Exception ex)
        {
            DisableOnError(ex);
        }
    }

    public void SafeRecordAbort(ObservedScroll201? scroll, string abortReason)
    {
        if (DisabledByError || scroll is null) return;
        try
        {
            scroll.AbortReason = abortReason ?? "";
            scroll.Aborted = true;
            if (!scroll.CommitRecorded)
            {
                scroll.Committed = false;
                if (!scroll.ToTop.HasValue) scroll.ToTop = scroll.FromTop;
            }
        }
        catch (Exception ex)
        {
            DisableOnError(ex);
        }
    }

    public void RecordCoordinatorResult(
        ObservedScroll201? scroll,
        string coordinatorOutcome,
        string coordinatorDecision,
        double settleElapsedMs)
    {
        if (DisabledByError || scroll is null) return;
        try
        {
            scroll.CoordinatorOutcome = coordinatorOutcome;
            scroll.CoordinatorDecision = coordinatorDecision;
            scroll.SettleElapsedMs = Math.Round(settleElapsedMs, 2);
        }
        catch (Exception ex)
        {
            DisableOnError(ex);
        }
    }

    public void AttachReleaseWatch(ObservedScroll201? scroll, Stopwatch releaseWatch)
    {
        if (DisabledByError || scroll is null || releaseWatch is null) return;
        try
        {
            scroll.ReleaseWatch = releaseWatch;
        }
        catch (Exception ex)
        {
            DisableOnError(ex);
        }
    }

    public void MarkReleaseConfirmed(ObservedScroll201? scroll)
    {
        if (DisabledByError || scroll is null) return;
        try
        {
            scroll.ReleaseConfirmed = true;
        }
        catch (Exception ex)
        {
            DisableOnError(ex);
        }
    }

    public void CompleteFromState(
        ObservedScroll201? scroll,
        bool twoRowsConfirmed,
        bool releaseConflictSeen,
        bool delayedConfirmed,
        bool unsafeShift,
        int captureGenerationEnd,
        double wheelWaitMs)
    {
        if (DisabledByError || scroll is null || scroll.Completed) return;
        try
        {
            scroll.ReleaseWatch?.Stop();
            CompleteScroll(
                scroll,
                scroll.CoordinatorOutcome,
                scroll.CoordinatorDecision,
                scroll.ReleaseConfirmed,
                twoRowsConfirmed,
                releaseConflictSeen,
                delayedConfirmed,
                unsafeShift,
                captureGenerationEnd,
                wheelWaitMs,
                scroll.SettleElapsedMs,
                scroll.ReleaseWatch?.Elapsed.TotalMilliseconds ?? 0.0);
        }
        catch (Exception ex)
        {
            DisableOnError(ex);
        }
    }

    public void RecordSample(
        ObservedScroll201? scroll,
        string phase,
        int tick,
        int sampleOrdinal,
        double elapsedMs,
        long frameSequence,
        int captureGeneration,
        RowAdvanceDecision structuralDecision,
        RowScrollObservation observation,
        SelectionAnchorObservation? anchor,
        ScanController.ScrollbarThumbProbe scrollbar,
        int? scrollbarDelta,
        bool thumbFresh)
    {
        if (DisabledByError || scroll is null) return;
        try
        {
            FaultHookOnSample?.Invoke(sampleOrdinal);

            if (scroll.Samples.Count >= MaxSamplesPerScroll)
            {
                if (!scroll.SampleOverflowed)
                {
                    scroll.SampleOverflowed = true;
                    OverflowedSamplesTotal++;
                }
                scroll.DroppedSamples++;
                DroppedSamplesTotal++;
                return;
            }

            scroll.Samples.Add(new ObservedScrollSample201
            {
                Phase = phase,
                Tick = tick,
                SampleOrdinal = sampleOrdinal,
                ElapsedMs = Math.Round(elapsedMs, 2),
                IsFresh = observation.IsNewFrame,
                FrameSequence = frameSequence,
                CaptureGeneration = captureGeneration,
                CaptureInterrupted = observation.CaptureInterrupted,
                FrameDistance = observation.FrameDistance,
                MovedDistance = observation.Evidence.MovedDistance,
                Stable = observation.Stable,
                AnchorVerdict = anchor?.Verdict.ToString() ?? SelectionAnchorVerdict.None.ToString(),
                AnchorRow = anchor?.Row,
                AnchorColumn = anchor?.Column,
                AnchorRowsAdvanced = observation.AnchorRowsAdvanced,
                NoMoveScore = observation.Evidence.NoMoveScore,
                OneRowScore = observation.Evidence.OneRowScore,
                TwoRowScore = observation.Evidence.TwoRowScore,
                StructuralDecision = structuralDecision.ToString(),
                ReconciledDecision = observation.Evidence.Decision.ToString(),
                DecisionReason = observation.Evidence.Reason ?? "",
                ScrollbarFound = scrollbar.Found,
                ScrollbarDelta = scrollbarDelta,
                ThumbFresh = thumbFresh
            });
        }
        catch (Exception ex)
        {
            DisableOnError(ex);
        }
    }

    public void CompleteScroll(
        ObservedScroll201? scroll,
        string coordinatorOutcome,
        string coordinatorDecision,
        bool releaseConfirmed,
        bool twoRowsConfirmed,
        bool releaseConflictSeen,
        bool delayedConfirmed,
        bool unsafeShift,
        int captureGenerationEnd,
        double wheelWaitMs,
        double settleElapsedMs,
        double releaseMs,
        double? totalScrollWallMs = null)
    {
        if (DisabledByError || scroll is null || scroll.Completed) return;
        try
        {
            scroll.WallWatch?.Stop();
            scroll.ReleaseWatch?.Stop();
            scroll.CoordinatorOutcome = coordinatorOutcome;
            scroll.CoordinatorDecision = coordinatorDecision;
            scroll.ReleaseConfirmed = releaseConfirmed || scroll.ReleaseConfirmed;
            scroll.TwoRowsConfirmed = twoRowsConfirmed;
            scroll.ReleaseConflictSeen = releaseConflictSeen;
            scroll.DelayedConfirmed = delayedConfirmed;
            scroll.UnsafeShift = unsafeShift;
            scroll.CaptureGenerationEnd = captureGenerationEnd;
            scroll.WheelWaitMs = Math.Round(wheelWaitMs, 2);
            scroll.SettleElapsedMs = Math.Round(settleElapsedMs, 2);
            scroll.ReleaseMs = Math.Round(releaseMs, 2);
            scroll.TotalScrollWallMs = Math.Round(
                totalScrollWallMs ?? scroll.WallWatch?.Elapsed.TotalMilliseconds ?? 0.0, 2);
            scroll.TotalScrollWithHandoffMs = scroll.TotalScrollWallMs;
            scroll.Completed = true;
        }
        catch (Exception ex)
        {
            DisableOnError(ex);
        }
    }

    public void RecordHandoffAndCommit(
        ObservedScroll201? scroll,
        bool success,
        int rowsAdvanced,
        string proof,
        int handoffAttempts,
        double handoffMs,
        int? toTop,
        IReadOnlyCollection<int> scannedRowsBefore,
        IReadOnlyCollection<int> scannedRowsAfter,
        bool committed = false,
        double? totalScrollWithHandoffMs = null)
    {
        if (DisabledByError || scroll is null || scroll.CommitRecorded) return;
        try
        {
            ArgumentNullException.ThrowIfNull(scannedRowsBefore);
            ArgumentNullException.ThrowIfNull(scannedRowsAfter);

            var beforeSet = new HashSet<int>(scannedRowsBefore);
            var afterSet = new HashSet<int>(scannedRowsAfter);
            scroll.Success = success;
            scroll.RowsAdvanced = rowsAdvanced;
            scroll.Proof = proof;
            scroll.HandoffAttempts = handoffAttempts;
            scroll.HandoffMs = Math.Round(handoffMs, 2);
            scroll.ToTop = toTop;
            scroll.Committed = committed;
            scroll.ScannedRowsBeforeCount = scannedRowsBefore.Count;
            scroll.ScannedRowsAfterCount = scannedRowsAfter.Count;
            scroll.NewlyCoveredLogicalRows = afterSet
                .Where(row => !beforeSet.Contains(row))
                .OrderBy(row => row)
                .ToList();

            var missing = new List<int>();
            var leavingCount = Math.Clamp(rowsAdvanced, 0, 16);
            for (var i = 0; i < leavingCount; i++)
            {
                var r = scroll.FromTop + i;
                if (!afterSet.Contains(r)) missing.Add(r);
            }
            scroll.MissingRowsInScrollSpan = missing;
            scroll.UnscannedGapDetected = missing.Count > 0;

            scroll.FullWallWatch?.Stop();
            scroll.TotalScrollWithHandoffMs = Math.Round(
                totalScrollWithHandoffMs
                    ?? scroll.FullWallWatch?.Elapsed.TotalMilliseconds
                    ?? (scroll.TotalScrollWallMs + scroll.HandoffMs),
                2);
            scroll.CommitRecorded = true;
        }
        catch (Exception ex)
        {
            DisableOnError(ex);
        }
    }

    public bool ExportToDirectory(
        string outputDir,
        string sessionStatus = "completed",
        string terminationCode = "",
        bool partial = false,
        int visited = 0,
        int queued = 0,
        int completed = 0,
        int failed = 0,
        int filtered = 0,
        long elapsedMs = 0)
    {
        try
        {
            var payload = new
            {
                buildStamp = BuildStamp,
                envFlag = $"{TraceEnvVarName}=1",
                sessionSummary = new
                {
                    status = sessionStatus,
                    terminationCode,
                    partial,
                    visited,
                    queued,
                    completed,
                    failed,
                    filtered,
                    elapsedMs
                },
                boundsAndHealth = new
                {
                    maxScrolls = MaxScrolls,
                    maxSamplesPerScroll = MaxSamplesPerScroll,
                    maxPreWheelFailures = MaxPreWheelFailures,
                    recordedScrolls = _scrolls.Count,
                    overflowedScrolls = OverflowedScrolls,
                    droppedScrolls = DroppedScrolls,
                    overflowedSamplesTotal = OverflowedSamplesTotal,
                    droppedSamplesTotal = DroppedSamplesTotal,
                    recordedPreWheelFailures = _preWheelFailures.Count,
                    preWheelFailuresOverflowed = PreWheelFailuresOverflowed,
                    droppedPreWheelFailures = DroppedPreWheelFailures,
                    disabledByError = DisabledByError,
                    observerErrorCount = ObserverErrorCount,
                    lastObserverError = LastObserverError
                },
                preWheelFailures = _preWheelFailures,
                scrolls = _scrolls
            };
            var path = Path.Combine(outputDir, ObservationFileName);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(stream, payload, JsonDefaults.Write);
            return true;
        }
        catch (Exception ex)
        {
            DisableOnError(ex);
            return false;
        }
    }

    private void DisableOnError(Exception ex)
    {
        DisabledByError = true;
        ObserverErrorCount++;
        LastObserverError = ex.GetType().Name;
    }
}

internal sealed class ObservedNavAnchor201(string verdict, int? row, int? column, int? best, int? second)
{
    public string Verdict { get; } = verdict;

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? Row { get; } = row;

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? Column { get; } = column;

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? Best { get; } = best;

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? Second { get; } = second;
}

internal sealed class ObservedNavScrollbar201(bool found, int startY, int endY, int centerY, long frameSequence)
{
    public bool Found { get; } = found;
    public int StartY { get; } = startY;
    public int EndY { get; } = endY;
    public int CenterY { get; } = centerY;
    public long FrameSequence { get; } = frameSequence;
}

internal sealed class ObservedPreWheelFailure201
{
    public int Iteration { get; init; }
    public int FromTop { get; init; }
    public string Reason { get; init; } = "";
    public int CaptureGeneration { get; init; }
}

internal sealed class ObservedScroll201
{
    public int ScrollOrdinal { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? Iteration { get; init; }

    public int FromTop { get; init; }
    public int RequestedToTop { get; init; }
    public int MaxVisibleTop { get; init; }
    public bool AllowTwoRows { get; init; }
    public bool ObserveEnd { get; init; }
    public bool ProbeEnd { get; init; }
    public int ScrollTickDelayMs { get; init; }
    public int SettleBudgetMs { get; init; }
    public int QuietWindowMs { get; init; }
    public double ScrollbarPixelsPerRow { get; init; }
    public required ObservedNavAnchor201 BeforeAnchor { get; init; }
    public required ObservedNavScrollbar201 BeforeScrollbar { get; init; }
    public int CaptureGenerationStart { get; init; }
    public string ActiveCaptureMode { get; init; } = "";
    public string ActiveFrameBackend { get; init; } = "";
    public string CoordinatorOutcome { get; set; } = "";
    public string CoordinatorDecision { get; set; } = "";
    public bool ReleaseConfirmed { get; set; }
    public bool TwoRowsConfirmed { get; set; }
    public bool ReleaseConflictSeen { get; set; }
    public bool DelayedConfirmed { get; set; }
    public bool UnsafeShift { get; set; }
    public bool Success { get; set; }
    public int RowsAdvanced { get; set; }
    public string Proof { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? AbortReason { get; set; }

    public bool Aborted { get; set; }
    public bool Committed { get; set; }
    public int CaptureGenerationEnd { get; set; }
    public double WheelWaitMs { get; set; }
    public double SettleElapsedMs { get; set; }
    public double ReleaseMs { get; set; }
    public int HandoffAttempts { get; set; }
    public double HandoffMs { get; set; }
    public double TotalScrollWallMs { get; set; }
    public double TotalScrollWithHandoffMs { get; set; }
    public int ScannedRowsBeforeCount { get; set; }
    public int ScannedRowsAfterCount { get; set; }
    public List<int> NewlyCoveredLogicalRows { get; set; } = [];
    public bool UnscannedGapDetected { get; set; }
    public List<int> MissingRowsInScrollSpan { get; set; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? ToTop { get; set; }

    public bool Completed { get; set; }
    public bool CommitRecorded { get; set; }
    public bool SampleOverflowed { get; set; }
    public int DroppedSamples { get; set; }
    public List<ObservedScrollSample201> Samples { get; } = [];

    [JsonIgnore]
    public Stopwatch? WallWatch { get; init; }

    [JsonIgnore]
    public Stopwatch? FullWallWatch { get; init; }

    [JsonIgnore]
    public Stopwatch? ReleaseWatch { get; set; }
}

internal sealed class ObservedScrollSample201
{
    public string Phase { get; init; } = "";
    public int Tick { get; init; }
    public int SampleOrdinal { get; init; }
    public double ElapsedMs { get; init; }
    public bool IsFresh { get; init; }
    public long FrameSequence { get; init; }
    public int CaptureGeneration { get; init; }
    public bool CaptureInterrupted { get; init; }
    public int FrameDistance { get; init; }
    public int MovedDistance { get; init; }
    public bool Stable { get; init; }
    public string AnchorVerdict { get; init; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? AnchorRow { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? AnchorColumn { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? AnchorRowsAdvanced { get; init; }

    public int NoMoveScore { get; init; }
    public int OneRowScore { get; init; }
    public int TwoRowScore { get; init; }
    public string StructuralDecision { get; init; } = "";
    public string ReconciledDecision { get; init; } = "";
    public string DecisionReason { get; init; } = "";
    public bool ScrollbarFound { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? ScrollbarDelta { get; init; }

    public bool ThumbFresh { get; init; }
}
#endif
