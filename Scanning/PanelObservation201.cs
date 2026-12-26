#if SCANNER_201_OBSERVE
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using ZZZScannerNext.Core;

namespace ZZZScannerNext.Scanning;

/// <summary>
/// S0.4 compile-isolated, default-OFF, bounded, fault-isolated diagnostic observer.
/// Records real 1.0.54 panel capture sampling points without altering any decision,
/// wait, input, queue, export, or exception semantics.
/// Separates inner sample acceptance from outer adoption/enqueue and labels clock origin
/// explicitly as post-settle ActiveMilliseconds (distinct from clickToReadyMs).
/// </summary>
internal sealed class PanelObservation201Sink
{
    public const string BuildStamp = "2.0.1-s04-observe";
    public const string ClockOriginLabel = "post_settle_active_ms";
    public const string TraceEnvVarName = "ZZZ_SCANNER_S04_TRACE";
    public const string FirstRowEnvVarName = "ZZZ_SCANNER_S04_FIRST_ROW";
    public const string PixelTraceRootEnvVarName = "ZZZ_SCANNER_S11_PIXEL_TRACE_ROOT";
    public const string ObservationFileName = "s04-observation.json";
    public const int DefaultMaxCells = 64;
    public const int MaxAllowedCells = 256;
    public const int DefaultMaxFramesPerCell = 48;

    private readonly List<ObservedCell201> _cells = [];
    private ObservedCell201? _activeCell;
    private int _clickOrdinal;
    private int? _lastAdoptedVisibleRois;
    private int? _lastAdoptedRow;
    private int? _lastAdoptedColumn;
    private int? _lastAdoptedGeneration;
    private PendingCellContext201 _pendingContext;
    private string? _pixelTraceRoot;
    private BlockingCollection<PixelTraceWrite>? _pixelTraceQueue;
    private Task? _pixelTraceWriter;
    private int _pixelTraceBeforeOrdinal;
    private int _pixelTraceFilesQueued;
    private int _pixelTraceFilesWritten;
    private int _pixelTraceDroppedFrames;
    private int _pixelTraceWriteFailures;
    private int _pixelTraceDrainTimedOut;
    private string? _pendingPixelBeforeFile;
    private int? _pendingPixelBeforeGeneration;
    private Size? _pixelTracePanelSize;
    private Rectangle[]? _pixelTraceLocalRois;

    public PanelObservation201Sink(
        int maxCells = DefaultMaxCells,
        int maxFramesPerCell = DefaultMaxFramesPerCell,
        int requestedPanelMinFloorMs = 120,
        int actualPanelMinFloorMs = 120,
        bool fastModeRequested = true,
        bool fastModeActive = true,
        string requestedCaptureMode = "dxgi",
        int requestedSameRowFloorMs = 120,
        int actualSameRowFloorMs = 120,
        int requestedPostScrollFloorMs = 120,
        int actualPostScrollFloorMs = 120,
        string requestedPanelAcceptMode = "Safe",
        string actualPanelAcceptMode = "Safe",
        string requestedPanelFloorMode = "Static",
        string actualPanelFloorMode = "Static",
        int firstLogicalRow = 1,
        string? pixelTraceRoot = null)
    {
        MaxCells = Math.Clamp(maxCells, 1, MaxAllowedCells);
        MaxFramesPerCell = Math.Clamp(maxFramesPerCell, 1, 128);
        FirstLogicalRow = Math.Max(1, firstLogicalRow);
        RequestedPanelMinFloorMs = requestedPanelMinFloorMs;
        ActualPanelMinFloorMs = actualPanelMinFloorMs;
        FastModeRequested = fastModeRequested;
        FastModeActive = fastModeActive;
        RequestedCaptureMode = requestedCaptureMode;
        RequestedSameRowFloorMs = requestedSameRowFloorMs;
        ActualSameRowFloorMs = actualSameRowFloorMs;
        RequestedPostScrollFloorMs = requestedPostScrollFloorMs;
        ActualPostScrollFloorMs = actualPostScrollFloorMs;
        RequestedPanelAcceptMode = requestedPanelAcceptMode;
        ActualPanelAcceptMode = actualPanelAcceptMode;
        RequestedPanelFloorMode = requestedPanelFloorMode;
        ActualPanelFloorMode = actualPanelFloorMode;
        TryEnablePixelTrace(pixelTraceRoot);
    }

    public static PanelObservation201Sink? TryCreateFromEnvironment(
        int requestedPanelMinFloorMs,
        int actualPanelMinFloorMs,
        int requestedSameRowFloorMs,
        int actualSameRowFloorMs,
        int requestedPostScrollFloorMs,
        int actualPostScrollFloorMs,
        string requestedPanelAcceptMode,
        string actualPanelAcceptMode,
        string requestedPanelFloorMode,
        string actualPanelFloorMode,
        bool fastModeRequested,
        bool fastModeActive,
        string requestedCaptureMode)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(TraceEnvVarName), "1", StringComparison.Ordinal))
            return null;

        int firstRow = 1;
        var rawFirstRow = Environment.GetEnvironmentVariable(FirstRowEnvVarName);
        if (int.TryParse(rawFirstRow, out var parsedFirstRow) && parsedFirstRow >= 1)
            firstRow = parsedFirstRow;

        return new PanelObservation201Sink(
            maxCells: MaxAllowedCells,
            maxFramesPerCell: DefaultMaxFramesPerCell,
            requestedPanelMinFloorMs: requestedPanelMinFloorMs,
            actualPanelMinFloorMs: actualPanelMinFloorMs,
            fastModeRequested: fastModeRequested,
            fastModeActive: fastModeActive,
            requestedCaptureMode: requestedCaptureMode,
            requestedSameRowFloorMs: requestedSameRowFloorMs,
            actualSameRowFloorMs: actualSameRowFloorMs,
            requestedPostScrollFloorMs: requestedPostScrollFloorMs,
            actualPostScrollFloorMs: actualPostScrollFloorMs,
            requestedPanelAcceptMode: requestedPanelAcceptMode,
            actualPanelAcceptMode: actualPanelAcceptMode,
            requestedPanelFloorMode: requestedPanelFloorMode,
            actualPanelFloorMode: actualPanelFloorMode,
            firstLogicalRow: firstRow,
            pixelTraceRoot: Environment.GetEnvironmentVariable(PixelTraceRootEnvVarName));
    }

    public int MaxCells { get; }
    public int MaxFramesPerCell { get; }
    public int FirstLogicalRow { get; }
    public int SkippedBeforeFirstRow { get; private set; }
    public int RequestedPanelMinFloorMs { get; }
    public int ActualPanelMinFloorMs { get; }
    public int RequestedSameRowFloorMs { get; }
    public int ActualSameRowFloorMs { get; }
    public int RequestedPostScrollFloorMs { get; }
    public int ActualPostScrollFloorMs { get; }
    public string RequestedPanelAcceptMode { get; }
    public string ActualPanelAcceptMode { get; }
    public string RequestedPanelFloorMode { get; }
    public string ActualPanelFloorMode { get; }
    public bool FastModeRequested { get; }
    public bool FastModeActive { get; }
    public string RequestedCaptureMode { get; }
    public string StrategyName { get; set; } = "observe-only-p0";
    public int StrategyTriggeredCount { get; set; }
    public bool OverflowedCells { get; private set; }
    public int DroppedCells { get; private set; }
    public int OverflowedFramesTotal { get; private set; }
    public int DroppedFramesTotal { get; private set; }
    public int ObserverErrorCount { get; private set; }
    public bool DisabledByError { get; private set; }
    public string? LastObserverError { get; private set; }
    public bool PixelTraceEnabled => _pixelTraceRoot is not null && _pixelTraceQueue is not null;

    public void SafeSetPixelTraceGeometry(Size panelSize, IReadOnlyList<Rectangle> localRois)
    {
        if (!PixelTraceEnabled || DisabledByError) return;
        try
        {
            if (panelSize.Width <= 0 || panelSize.Height <= 0 || localRois.Count != 12)
                throw new InvalidDataException("invalid_trace_geometry");
            var local = localRois.ToArray();
            if (local.Any(r => r.Width <= 0 || r.Height <= 0 || Rectangle.Intersect(r, new Rectangle(Point.Empty, panelSize)) != r))
                throw new InvalidDataException("out_of_bounds_trace_roi");
            if (_pixelTracePanelSize is Size existingSize && existingSize != panelSize)
                throw new InvalidDataException("trace_panel_size_changed");
            if (_pixelTraceLocalRois is { } existingRois && !existingRois.SequenceEqual(local))
                throw new InvalidDataException("trace_roi_geometry_changed");
            _pixelTracePanelSize = panelSize;
            _pixelTraceLocalRois = local;
        }
        catch (Exception ex) { DisableOnError(ex); }
    }

    public void SafeRecordBeforeFrame(int? logicalRow, CapturedFrame frame, int captureGeneration)
    {
        if (!PixelTraceEnabled || DisabledByError ||
            (FirstLogicalRow > 1 && (!logicalRow.HasValue || logicalRow.Value < FirstLogicalRow))) return;
        try
        {
            int ordinal = Interlocked.Increment(ref _pixelTraceBeforeOrdinal);
            var relative = Path.Combine("before", $"pre-{ordinal:D6}.png");
            _pendingPixelBeforeFile = TryQueuePixel(frame, relative, out _);
            _pendingPixelBeforeGeneration = _pendingPixelBeforeFile is null ? null : captureGeneration;
        }
        catch (Exception ex) { DisableOnError(ex); }
    }
    public IReadOnlyList<ObservedCell201> Cells => _cells;

    internal Action<int>? FaultHookOnFrame { get; set; }

    internal readonly record struct PendingCellContext201(
        bool AfterScroll,
        bool PostScrollFirstCell,
        bool Resampling);

    public void SafeSetPendingCellContext(bool afterScroll, bool postScrollFirstCell, bool resampling = false)
    {
        if (DisabledByError) return;
        try
        {
            _pendingContext = new PendingCellContext201(afterScroll, postScrollFirstCell, resampling);
        }
        catch (Exception ex) { DisableOnError(ex); }
    }

    public ObservedCell201? SafeBeginCell(
        int? logicalRow,
        int visualRow,
        int column,
        bool postScrollFirstCell,
        bool isRevisitOrDirect,
        int captureGeneration,
        string activeCaptureMode,
        int actualMinAcceptMs,
        double initialWaitMs,
        int totalRois)
    {
        if (DisabledByError) return null;
        try
        {
            _clickOrdinal++;
            var ctx = isRevisitOrDirect ? default : _pendingContext;
            if (!isRevisitOrDirect) _pendingContext = default;

            if (FirstLogicalRow > 1 && (!logicalRow.HasValue || logicalRow.Value < FirstLogicalRow))
            {
                SkippedBeforeFirstRow++;
                _activeCell = null;
                InvalidatePredecessor();
                return null;
            }

            bool afterScroll = !isRevisitOrDirect && (ctx.AfterScroll || postScrollFirstCell);
            bool isContinuousSameRowNext = !isRevisitOrDirect
                && !ctx.Resampling
                && logicalRow.HasValue
                && _lastAdoptedRow == logicalRow.Value
                && _lastAdoptedColumn == column - 1
                && _lastAdoptedGeneration == captureGeneration;
            bool isPostScrollSecondCell = afterScroll && !postScrollFirstCell && column == 2;
            bool eligibleSameRowAfterScrollSecond = isPostScrollSecondCell && isContinuousSameRowNext;
            string branchReason = isRevisitOrDirect
                ? "revisit_or_direct_p0_only"
                : postScrollFirstCell
                    ? "post_scroll_first_cell_p0_only"
                    : eligibleSameRowAfterScrollSecond
                        ? "post_scroll_second_cell_eligible_observe"
                        : isPostScrollSecondCell
                            ? "post_scroll_second_cell_disrupted"
                            : isContinuousSameRowNext
                                ? "same_row_continuous_observe"
                                : "non_continuous_or_first_p0_only";

            if (_cells.Count >= MaxCells)
            {
                OverflowedCells = true;
                DroppedCells++;
                _activeCell = null;
                return null;
            }

            var cell = new ObservedCell201
            {
                ClickOrdinal = _clickOrdinal,
                LogicalRow = logicalRow,
                VisualRow = visualRow,
                Column = column,
                IsRevisitOrDirectSample = isRevisitOrDirect,
                AfterScroll = afterScroll,
                PostScrollFirstCell = postScrollFirstCell,
                IsPostScrollSecondCell = isPostScrollSecondCell,
                EligibleSameRowAfterScrollSecond = eligibleSameRowAfterScrollSecond,
                BranchReason = branchReason,
                ClockOrigin = ClockOriginLabel,
                CaptureGenerationStart = captureGeneration,
                ActiveCaptureMode = activeCaptureMode,
                RequestedMinFloorMs = RequestedPanelMinFloorMs,
                ActualMinAcceptMs = actualMinAcceptMs,
                InitialWaitMs = Math.Round(initialWaitMs, 2),
                PreFirstSampleUnknown = initialWaitMs > 0.0,
                TotalRois = totalRois,
                PriorAdoptedVisibleRoiCount = _lastAdoptedVisibleRois
            };
            if (PixelTraceEnabled)
            {
                cell.PixelBeforeFile = _pendingPixelBeforeFile;
                cell.PixelBeforeCaptureGeneration = _pendingPixelBeforeGeneration;
                _pendingPixelBeforeFile = null;
                _pendingPixelBeforeGeneration = null;
            }
            _cells.Add(cell);
            _activeCell = cell;
            return cell;
        }
        catch (Exception ex) { DisableOnError(ex); return null; }
    }

    public void SafeRecordFrame(
        ObservedCell201? cell,
        int frameOrdinal,
        double postSettleElapsedMs,
        CapturedFrame frame,
        int captureGeneration,
        bool isDistinctNewFrame,
        bool hasPanelSignal,
        bool sawPanelChange,
        int? panelChangeDistance,
        bool selectionChanged,
        bool selectionStable,
        int selectionStableFrames,
        int visibleRoiCount,
        bool validRoiBoundary,
        string roiInvalidReason,
        int roiCompleteFrames,
        int requiredRoiBoundaryFrames,
        int textCoreStableFrames,
        int panelStableFrames,
        string acceptGateReason)
    {
        if (DisabledByError || cell is null) return;
        try
        {
            FaultHookOnFrame?.Invoke(frameOrdinal);

            if (cell.FirstSamplePostSettleMs is null)
            {
                cell.FirstSamplePostSettleMs = Math.Round(postSettleElapsedMs, 2);
                cell.PreFirstSampleUnknown = cell.InitialWaitMs > 0.0 || postSettleElapsedMs > 0.0;
            }

            if (cell.Frames.Count >= MaxFramesPerCell)
            {
                if (!cell.FrameOverflowed)
                {
                    cell.FrameOverflowed = true;
                    OverflowedFramesTotal++;
                }
                cell.DroppedFrames++;
                DroppedFramesTotal++;
                return;
            }

            double pixelCloneMs = 0.0;
            string? pixelFile = PixelTraceEnabled
                ? TryQueuePixel(frame,
                    Path.Combine("cells", $"click-{cell.ClickOrdinal:D5}", $"frame-{frameOrdinal:D3}.png"),
                    out pixelCloneMs)
                : null;
            cell.Frames.Add(new ObservedFrame201(
                frameOrdinal,
                Math.Round(postSettleElapsedMs, 2),
                frame.BackendName,
                captureGeneration,
                frame.IsNewFrame,
                frame.FrameSequence,
                isDistinctNewFrame,
                hasPanelSignal,
                sawPanelChange,
                panelChangeDistance,
                selectionChanged,
                selectionStable,
                selectionStableFrames,
                visibleRoiCount,
                validRoiBoundary,
                roiInvalidReason,
                roiCompleteFrames,
                requiredRoiBoundaryFrames,
                textCoreStableFrames,
                panelStableFrames,
                SampleMeanLuma(frame),
                acceptGateReason,
                pixelFile,
                Math.Round(pixelCloneMs, 3)));
        }
        catch (Exception ex) { DisableOnError(ex); }
    }

    /// <summary>
    /// Records only that the inner CaptureStablePanelAsync returned a sample.
    /// Does NOT claim outer adoption or queue commit, and does NOT advance same-row predecessor state.
    /// </summary>
    public void SafeRecordInnerSampleAccepted(
        ObservedCell201? cell,
        double innerAcceptedPostSettleMs,
        int visibleRoiCount,
        string acceptReason,
        string targetVerificationKind,
        int captureGenerationEnd,
        bool sawBlank)
    {
        if (DisabledByError || cell is null) return;
        try
        {
            cell.InnerAcceptedPostSettleMs = Math.Round(innerAcceptedPostSettleMs, 2);
            cell.InnerAcceptedVisibleRoiCount = visibleRoiCount;
            cell.InnerAcceptReason = acceptReason;
            cell.InnerTargetKind = targetVerificationKind;
            cell.CaptureGenerationEnd = captureGenerationEnd;
            cell.SawBlank = sawBlank;
            cell.InnerSampleAccepted = true;
            cell.LayoutTransition = cell.PriorAdoptedVisibleRoiCount.HasValue
                ? $"{cell.PriorAdoptedVisibleRoiCount.Value}->{visibleRoiCount}"
                : $"unknown->{visibleRoiCount}";
        }
        catch (Exception ex) { DisableOnError(ex); }
    }

    public void SafeRecordOuterDiscarded(string reason)
    {
        if (DisabledByError) return;
        try
        {
            InvalidatePredecessor();
            if (_activeCell is not null)
            {
                _activeCell.OuterAdoptionStatus = $"discarded:{reason}";
                _activeCell.FallbackOrFailureReason = reason;
            }
        }
        catch (Exception ex) { DisableOnError(ex); }
    }

    /// <summary>
    /// Called at the exit of CaptureStablePanelWithRetryAsync once outer adoption is known.
    /// Only a clean non-recovered, non-revisit adoption advances continuous same-row predecessor state.
    /// Never overwrites a previous cell when the current cell was dropped due to capacity overflow.
    /// </summary>
    public void SafeRecordOuterAdopted(
        int? logicalRow,
        int column,
        int visibleRoiCount,
        int captureGeneration,
        bool recoveredViaRevisit,
        bool onlyDisc)
    {
        if (DisabledByError) return;
        try
        {
            if (_activeCell is not null)
            {
                _activeCell.OuterAdoptionStatus = recoveredViaRevisit
                    ? "adopted_after_revisit"
                    : onlyDisc ? "adopted_single_disc" : "adopted_direct";
            }

            if (_activeCell is null || recoveredViaRevisit || onlyDisc || !logicalRow.HasValue
                || (FirstLogicalRow > 1 && logicalRow.Value < FirstLogicalRow))
            {
                InvalidatePredecessor();
            }
            else
            {
                _lastAdoptedRow = logicalRow.Value;
                _lastAdoptedColumn = column;
                _lastAdoptedGeneration = captureGeneration;
                _lastAdoptedVisibleRois = visibleRoiCount;
            }
        }
        catch (Exception ex) { DisableOnError(ex); }
    }

    public void SafeRecordOuterEnqueueStatus(string status, int? enqueuedItemIndex = null)
    {
        if (DisabledByError) return;
        try
        {
            if (_activeCell is not null)
            {
                _activeCell.EnqueueStatus = status;
                if (enqueuedItemIndex.HasValue) _activeCell.EnqueuedItemIndex = enqueuedItemIndex.Value;
            }
            if (status != "enqueued") InvalidatePredecessor();
        }
        catch (Exception ex) { DisableOnError(ex); }
    }

    /// <summary>
    /// Exports privacy-safe observation telemetry (no images, no OCR text, no personal paths)
    /// into outputDir/s04-observation.json using FileMode.CreateNew. Any error is isolated.
    /// </summary>
    public bool SafeExportToDirectory(
        string outputDir,
        string sessionStatus,
        string terminationCode,
        bool partial,
        int visited,
        int queued,
        int completed,
        int failed,
        int filtered,
        long elapsedMs)
    {
        try
        {
            CompletePixelTraceQueue();
            string? pixelTraceRootRelative = null;
            if (_pixelTraceRoot is not null)
            {
                var relative = Path.GetRelativePath(outputDir, _pixelTraceRoot);
                if (!Path.IsPathFullyQualified(relative))
                    pixelTraceRootRelative = relative.Replace(Path.DirectorySeparatorChar, '/');
            }
            var payload = new
            {
                buildStamp = BuildStamp,
                clockOrigin = ClockOriginLabel,
                envFlag = $"{TraceEnvVarName}=1",
                strategyName = StrategyName,
                strategyTriggeredCount = StrategyTriggeredCount,
                requestedPolicy = new
                {
                    fastMode = FastModeRequested,
                    captureMode = RequestedCaptureMode,
                    panelMinFloorMs = RequestedPanelMinFloorMs,
                    sameRowFloorMs = RequestedSameRowFloorMs,
                    postScrollFloorMs = RequestedPostScrollFloorMs,
                    panelAcceptMode = RequestedPanelAcceptMode,
                    panelFloorMode = RequestedPanelFloorMode
                },
                actualPolicy = new
                {
                    fastModeActive = FastModeActive,
                    panelMinFloorMs = ActualPanelMinFloorMs,
                    sameRowFloorMs = ActualSameRowFloorMs,
                    postScrollFloorMs = ActualPostScrollFloorMs,
                    panelAcceptMode = ActualPanelAcceptMode,
                    panelFloorMode = ActualPanelFloorMode
                },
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
                    maxCells = MaxCells,
                    maxFramesPerCell = MaxFramesPerCell,
                    firstLogicalRow = FirstLogicalRow,
                    skippedBeforeFirstRow = SkippedBeforeFirstRow,
                    recordedCells = _cells.Count,
                    overflowedCells = OverflowedCells,
                    droppedCells = DroppedCells,
                    overflowedFramesTotal = OverflowedFramesTotal,
                    droppedFramesTotal = DroppedFramesTotal,
                    disabledByError = DisabledByError,
                    observerErrorCount = ObserverErrorCount,
                    lastObserverError = LastObserverError
                },
                pixelTrace = new
                {
                    enabled = PixelTraceEnabled,
                    rootRelative = pixelTraceRootRelative,
                    panelWidth = _pixelTracePanelSize?.Width,
                    panelHeight = _pixelTracePanelSize?.Height,
                    rois = _pixelTraceLocalRois?.Select((r, i) => new { index = i + 1, x = r.X, y = r.Y, width = r.Width, height = r.Height }).ToArray(),
                    filesQueued = Volatile.Read(ref _pixelTraceFilesQueued),
                    filesWritten = Volatile.Read(ref _pixelTraceFilesWritten),
                    droppedFrames = Volatile.Read(ref _pixelTraceDroppedFrames),
                    writeFailures = Volatile.Read(ref _pixelTraceWriteFailures),
                    drainTimedOut = Volatile.Read(ref _pixelTraceDrainTimedOut) != 0
                },
                cells = _cells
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

    public void SafeFailCell(ObservedCell201? cell, string reason, int captureGenerationEnd)
    {
        if (DisabledByError) return;
        try
        {
            InvalidatePredecessor();
            if (cell is not null)
            {
                cell.FallbackOrFailureReason = reason;
                cell.CaptureGenerationEnd = captureGenerationEnd;
                cell.InnerSampleAccepted = false;
                cell.OuterAdoptionStatus = $"failed:{reason}";
            }
        }
        catch (Exception ex) { DisableOnError(ex); }
    }

    private void InvalidatePredecessor()
    {
        _lastAdoptedRow = null;
        _lastAdoptedColumn = null;
        _lastAdoptedGeneration = null;
        _lastAdoptedVisibleRois = null;
    }

    private void DisableOnError(Exception ex)
    {
        DisabledByError = true;
        ObserverErrorCount++;
        LastObserverError = ex.GetType().Name;
        InvalidatePredecessor();
    }

    private void TryEnablePixelTrace(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return;
        try
        {
            if (!Path.IsPathFullyQualified(root)) return;
            var full = Path.GetFullPath(root);
            if (!Directory.Exists(full) || Directory.EnumerateFileSystemEntries(full).Any()) return;
            _pixelTraceRoot = full;
            _pixelTraceQueue = new BlockingCollection<PixelTraceWrite>(boundedCapacity: 64);
            _pixelTraceWriter = Task.Run(WritePixelTraceQueue);
        }
        catch
        {
            _pixelTraceRoot = null;
            _pixelTraceQueue = null;
            _pixelTraceWriter = null;
        }
    }

    private string? TryQueuePixel(CapturedFrame frame, string relativePath, out double copyMilliseconds)
    {
        copyMilliseconds = 0.0;
        var queue = _pixelTraceQueue;
        if (queue is null) return null;
        Bitmap? bitmap = null;
        try
        {
            var timer = Stopwatch.StartNew();
            bitmap = frame.ToBitmap();
            timer.Stop();
            copyMilliseconds = timer.Elapsed.TotalMilliseconds;
            var normalized = relativePath.Replace(Path.DirectorySeparatorChar, '/');
            if (!queue.TryAdd(new PixelTraceWrite(normalized, bitmap)))
            {
                bitmap.Dispose();
                Interlocked.Increment(ref _pixelTraceDroppedFrames);
                return null;
            }
            bitmap = null;
            Interlocked.Increment(ref _pixelTraceFilesQueued);
            return normalized;
        }
        catch
        {
            bitmap?.Dispose();
            Interlocked.Increment(ref _pixelTraceDroppedFrames);
            return null;
        }
    }

    private void WritePixelTraceQueue()
    {
        var queue = _pixelTraceQueue;
        var root = _pixelTraceRoot;
        if (queue is null || root is null) return;
        foreach (var item in queue.GetConsumingEnumerable())
        {
            try
            {
                var path = Path.Combine(root, item.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                item.Image.Save(stream, ImageFormat.Png);
                Interlocked.Increment(ref _pixelTraceFilesWritten);
            }
            catch
            {
                Interlocked.Increment(ref _pixelTraceWriteFailures);
            }
            finally { item.Image.Dispose(); }
        }
    }

    private void CompletePixelTraceQueue()
    {
        var queue = _pixelTraceQueue;
        var writer = _pixelTraceWriter;
        if (queue is null || writer is null) return;
        try
        {
            if (!queue.IsAddingCompleted) queue.CompleteAdding();
            if (!writer.Wait(TimeSpan.FromSeconds(60)))
                Interlocked.Exchange(ref _pixelTraceDrainTimedOut, 1);
        }
        catch
        {
            Interlocked.Exchange(ref _pixelTraceDrainTimedOut, 1);
        }
    }

    private sealed record PixelTraceWrite(string RelativePath, Bitmap Image);

    private static double SampleMeanLuma(CapturedFrame frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0) return 0.0;
        const int grid = 8;
        double sum = 0.0;
        int count = 0;
        for (int gy = 0; gy < grid; gy++)
        {
            int y = Math.Clamp((gy * 2 + 1) * frame.Height / (grid * 2), 0, frame.Height - 1);
            for (int gx = 0; gx < grid; gx++)
            {
                int x = Math.Clamp((gx * 2 + 1) * frame.Width / (grid * 2), 0, frame.Width - 1);
                var c = frame.GetPixel(x, y);
                sum += (c.R * 299 + c.G * 587 + c.B * 114) / 1000.0;
                count++;
            }
        }
        return count > 0 ? Math.Round(sum / count, 2) : 0.0;
    }
}

internal sealed class ObservedCell201
{
    public int ClickOrdinal { get; init; }
    public int? LogicalRow { get; init; }
    public int VisualRow { get; init; }
    public int Column { get; init; }
    public bool IsRevisitOrDirectSample { get; init; }
    public bool AfterScroll { get; init; }
    public bool PostScrollFirstCell { get; init; }
    public bool IsPostScrollSecondCell { get; init; }
    public bool EligibleSameRowAfterScrollSecond { get; init; }
    public string BranchReason { get; init; } = "";
    public string ClockOrigin { get; init; } = PanelObservation201Sink.ClockOriginLabel;
    public int CaptureGenerationStart { get; init; }
    public int CaptureGenerationEnd { get; set; }
    public string ActiveCaptureMode { get; init; } = "";
    public int RequestedMinFloorMs { get; init; }
    public int ActualMinAcceptMs { get; init; }
    public double InitialWaitMs { get; init; }
    public double? FirstSamplePostSettleMs { get; set; }
    public bool PreFirstSampleUnknown { get; set; }
    public int TotalRois { get; init; }
    public int? PriorAdoptedVisibleRoiCount { get; init; }
    public int? InnerAcceptedVisibleRoiCount { get; set; }
    public string LayoutTransition { get; set; } = "unknown";
    public double? InnerAcceptedPostSettleMs { get; set; }
    public string? InnerAcceptReason { get; set; }
    public string? InnerTargetKind { get; set; }
    public bool SawBlank { get; set; }
    public bool InnerSampleAccepted { get; set; }
    public string OuterAdoptionStatus { get; set; } = "unknown";
    public string EnqueueStatus { get; set; } = "unknown";
    public int? EnqueuedItemIndex { get; set; }
    public string? FallbackOrFailureReason { get; set; }
    public bool FrameOverflowed { get; set; }
    public int DroppedFrames { get; set; }
    public List<ObservedFrame201> Frames { get; } = [];
    public string? PixelBeforeFile { get; set; }
    public int? PixelBeforeCaptureGeneration { get; set; }
}

internal sealed record ObservedFrame201(
    int FrameOrdinal,
    double PostSettleElapsedMs,
    string FrameBackend,
    int CaptureGeneration,
    bool IsNewFrame,
    long FrameSequence,
    bool IsDistinctNewFrame,
    bool HasPanelSignal,
    bool SawPanelChange,
    int? PanelChangeDistance,
    bool SelectionChanged,
    bool SelectionStable,
    int SelectionStableFrames,
    int VisibleRoiCount,
    bool ValidRoiBoundary,
    string RoiInvalidReason,
    int RoiCompleteFrames,
    int RequiredRoiBoundaryFrames,
    int TextCoreStableFrames,
    int PanelStableFrames,
    double MeanLuma,
    string AcceptGateReason,
    string? PixelFile,
    double PixelCloneMs);
#endif
