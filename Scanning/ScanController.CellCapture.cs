using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Core;
using ZZZScannerNext.Ocr;
using CvRect = System.Drawing.Rectangle;

namespace ZZZScannerNext.Scanning;

public sealed partial class ScanController
{
    internal static bool ReachedItemLimit(int maxItems, int queued) => maxItems > 0 && queued >= maxItems;

    private static async Task<RowScanResult> ScanVisualRowAsync(
        GameWindow window,
        ScanProfile profile,
        BlockingCollection<DiscCapture> queue,
        ScanOptions options,
        ScanRuntimeState runtimeState,
        Counters counters,
        IProgress<ScanProgress> progress,
        ScanLog scanLog,
        PointF offset,
        PointF step,
        Rectangle panelRect,
        CvRect[] rois,
        System.Drawing.Point statOffset,
        int pass,
        int row,
        bool isBottom,
        int maxColumns,
        int? logicalRow,
        bool treatBlankAsEnd,
        Rectangle panelChangeProbeRect,
        CancellationToken token,
        bool enforceSafeBand = false,
        int visibleTopLogicalRow = 1,
        int maxVisibleTop = 1,
        bool afterScroll = false,
        bool postScrollFirstCell = false,
        int startColumn = 1,
        RowDetailFingerprintBuilder? rowFingerprint = null,
        BufferedRowCapture? bufferedRow = null)
    {
        if (ReachedItemLimit(options.MaxItems, counters.Queued)) return RowScanResult.Stop;
        var currentY = offset.Y + step.Y * row;
        startColumn = Math.Clamp(startColumn, 1, maxColumns);
        if (startColumn > 1)
        {
            var refreshColumn = startColumn - 1;
            var refresh = new PointF(offset.X + step.X * refreshColumn, currentY);
            var refreshPoint = window.ToScreenPoint(refresh);
            scanLog.WriteEvent("ROW_RESUME_SELECTION_REFRESH", $"pass={pass}, logicalRow={logicalRow?.ToString() ?? "unknown"}, visualRow={row}, startColumn={startColumn}, refreshColumn={refreshColumn}, point={refreshPoint}, visibleTopLogicalRow={visibleTopLogicalRow}, state={ViewportStateLabel(visibleTopLogicalRow, maxVisibleTop)}");
            window.MoveCursor(refreshPoint);
            window.LeftClickCurrent();
            await Task.Delay(Math.Max(80, profile.ClickDelayMs), token);
        }

        var (previousPanelSignatures, previousEarlyBaseline) = CaptureCurrentPanelBaseline(window, panelRect, panelChangeProbeRect, rois);
        var panelContext = new PanelContext(window, profile, panelRect, rois, statOffset, panelChangeProbeRect, runtimeState, scanLog);
        var postScrollFirstCellPending = postScrollFirstCell;
        var resamplingColumn = 0;
        var bootstrappedColumns = new HashSet<int>();
        for (var col = startColumn; col <= maxColumns; col++)
        {
            token.ThrowIfCancellationRequested();
            if (bootstrappedColumns.Remove(col))
            {
                scanLog.WriteEvent("FIRST_PAIR_CONSUMED_CELL_SKIPPED", $"pass={pass}, logicalRow={logicalRow?.ToString() ?? "unknown"}, visualRow={row}, col={col}/{maxColumns}");
                continue;
            }

            if (bufferedRow is null && ReachedItemLimit(options.MaxItems, counters.Queued))
            {
                scanLog.Write($"End: max items reached. MaxItems={options.MaxItems}, queued={counters.Queued}.");
                Report(progress, counters, $"已达到读取上限：{options.MaxItems}");
                return RowScanResult.Stop;
            }

            if (enforceSafeBand && !IsSafeBandClick(row, visibleTopLogicalRow, maxVisibleTop, logicalRow ?? -1))
            {
                scanLog.WriteEvent("EDGE_CLICK_BLOCKED", $"pass={pass}, logicalRow={logicalRow?.ToString() ?? "unknown"}, visualRow={row}, col={col}/{maxColumns}, visibleTopLogicalRow={visibleTopLogicalRow}, maxVisibleTop={maxVisibleTop}, state={ViewportStateLabel(visibleTopLogicalRow, maxVisibleTop)}");
                throw NavigationFailure($"安全带保护阻止点击：逻辑行 {logicalRow} 当前位于视觉第 {row} 行。");
            }

            var ocrBacklogBeforeClick = CurrentOcrBacklog(counters);
            var throttleDecision = runtimeState.OcrThrottle?.Observe(ocrBacklogBeforeClick);
            var adaptiveThrottleMs = throttleDecision?.DelayMilliseconds ?? 0;
            if (throttleDecision?.Changed == true)
            {
                scanLog.WriteEvent("ADAPTIVE_OCR_THROTTLE", $"backlog={ocrBacklogBeforeClick}, delayMs={adaptiveThrottleMs}, highThreshold={throttleDecision.HighBacklogThreshold}, lowThreshold={throttleDecision.LowBacklogThreshold}");
            }

            if (adaptiveThrottleMs > 0)
            {
                await Task.Delay(adaptiveThrottleMs, token);
            }

            var sw = Stopwatch.StartNew();
            var currentPostScrollFirstCell = postScrollFirstCellPending;
            var current = new PointF(offset.X + step.X * col, currentY);
            var clickPoint = window.ToScreenPoint(current);
            var gridCellHash = rowFingerprint is null
                ? 0UL
                : CaptureGridCellFingerprint(window, clickPoint, step);
            var viewportKnown = logicalRow.HasValue && maxVisibleTop > 1;
            var visibleTopText = viewportKnown ? visibleTopLogicalRow.ToString() : "unknown";
            var viewportStateText = viewportKnown ? ViewportStateLabel(visibleTopLogicalRow, maxVisibleTop) : "unknown";
            scanLog.WriteEvent("CELL_MOVE", $"pass={pass}, logicalRow={logicalRow?.ToString() ?? "unknown"}, visualRow={row}, col={col}/{maxColumns}, visibleTopLogicalRow={visibleTopText}, state={viewportStateText}, point={clickPoint}, normalized=({current.X:F5},{current.Y:F5}), queued={counters.Queued}, visited={counters.Visited}");
            var moveStart = Stopwatch.GetTimestamp();
            var resampling = resamplingColumn == col;
            if (!resampling) window.MoveCursor(clickPoint);
            else
            {
                // A second cursor move could steal the pointer from the user.
                (previousPanelSignatures, previousEarlyBaseline) = CaptureCurrentPanelBaseline(window, panelRect, panelChangeProbeRect, rois);
                scanLog.WriteEvent("CELL_PROBE_RESTART", $"logicalRow={logicalRow}, column={col}");
            }
            var moveMs = Stopwatch.GetElapsedTime(moveStart).TotalMilliseconds;

            var rarityProbeWatch = Stopwatch.StartNew();
            var checkLevel = false;
            // Use one desktop read for the colour patch and the pre-click selection border.
            // Any intervening cursor move or bootstrap invalidates this baseline.
            var selectionProbeRect = SelectionProbeRect(window, clickPoint);
            var cellPatch = CellPatch(window, clickPoint);
            var combined = Rectangle.Union(selectionProbeRect, cellPatch);
            ImageSignature? selectionBaseline = null;
            RarityProbe rarityProbe;
            GameWindow.InputFrame inputFrame = default;
            var probeStart = Stopwatch.GetTimestamp();
            var probeGeneration = window.CaptureGeneration;
            using (var frame = window.CaptureStaticFrame(combined))
            {
                if (frame.IsNewFrame)
                    inputFrame = new(frame.FrameSequence, probeGeneration, probeStart);
                var patch = RelativeIntersection(cellPatch, combined, frame.Size);
                rarityProbe = DetectRarity(profile, patch.Size, (x, y) => frame.GetPixel(patch.X + x, patch.Y + y));
                if (rarityProbe.Rarity is not null && combined == selectionProbeRect && counters.Queued > 0
                    && options.Rarities.Contains(rarityProbe.Rarity))
                    selectionBaseline = new ImageSignature(0, SelectionVisualProbe.CreateSamples(frame), true);
            }
            if (rarityProbe.Rarity is null)
            {
                // Distinguish an unrecognised card from an empty tail. Hover can
                // cover the colour sample, so inspect it again with the cursor away.
                var grid = window.ToScreenRectangle(profile.Rectangle("listGridRect"));
                window.MoveCursor(ListNeutralPoint(window, grid));
                var candidate = new CellObservation();
                var generation = window.CaptureGeneration;
                for (var trial = 0; trial < 4; trial++)
                {
                    await Task.Delay(trial == 0 ? 60 : 45, token);
                    using var patchFrame = window.CaptureStaticFrame(CellPatch(window, clickPoint));
                    if (runtimeState.Continuity is { } qualityPosition &&
                        !await qualityPosition.StillCurrentAsync(patchFrame.FrameSequence, generation, token, "quality"))
                    {
                        candidate = new CellObservation();
                        generation = window.CaptureGeneration;
                        continue;
                    }
                    using var patch = patchFrame.ToBitmap();
                    if (generation != window.CaptureGeneration)
                    {
                        generation = window.CaptureGeneration;
                        candidate = new CellObservation();
                    }
                    rarityProbe = DetectRarity(profile, patch);
                    candidate.Observe(rarityProbe.Rarity, CellObservation.HasCardFeatures(patch));
                    if (candidate.Rarity is not null || (treatBlankAsEnd && candidate.Empty)) break;
                }
                scanLog.WriteEvent("CELL_RECHECK", $"logicalRow={logicalRow}, col={col}, rarity={candidate.Rarity ?? "unknown"}, empty={candidate.Empty}");
                checkLevel = candidate.Rarity is null && candidate.Occupied && runtimeState.QualityRecognizer is not null;
                if (!checkLevel && candidate.Rarity is null && (!treatBlankAsEnd || !candidate.Empty))
                    throw NavigationFailure($"第 {logicalRow} 行第 {col} 列的物品品质未能确认。");
                window.MoveCursor(clickPoint);
                inputFrame = default;
                probeGeneration = generation;
                rarityProbe = rarityProbe with { Rarity = candidate.Rarity };
            }
            rarityProbeWatch.Stop();

            var rarity = checkLevel ? "pending" : rarityProbe.Rarity;
            if (rarity is null || options.ShowDebugImages || counters.Visited % 50 == 0)
            {
                scanLog.Write($"Probe pass={pass}, logicalRow={logicalRow?.ToString() ?? "unknown"}, visualRow={row}, col={col}/{maxColumns}, point={clickPoint}, rarity={rarity ?? "null"}, best={ColorText(rarityProbe.BestColor)}, bestMatch={rarityProbe.BestCandidate}, score={rarityProbe.BestScore}, secondScore={rarityProbe.SecondScore}, margin={rarityProbe.Margin}, fullScan={rarityProbe.FullScan}, bottom={isBottom}");
            }
            if (rarity is null)
            {
                if (treatBlankAsEnd)
                {
                    // A hole followed by a visible card is not the end of the list.
                    for (var next = col + 1; next <= maxColumns; next++)
                    {
                        var nextPoint = window.ToScreenPoint(new PointF(offset.X + step.X * next, currentY));
                        using var patch = window.Capture(CellPatch(window, nextPoint));
                        if (CellObservation.HasCardFeatures(patch) || DetectRarity(profile, patch).Rarity is not null)
                            throw NavigationFailure("末行空格后仍有物品，无法确认列表末尾。");
                    }
                    scanLog.Write($"End: blank cell at pass={pass}, visualRow={row}, col={col}. This is treated as list end after retry.");
                    Report(progress, counters, $"第 {pass} 轮第 {row} 行第 {col} 列未检测到驱动盘卡片，扫描结束。详情见本次输出目录的 scan.log。");
                    return RowScanResult.Stop;
                }

                throw NavigationFailure($"预期存在驱动盘，但第 {logicalRow} 行第 {col} 列未检测到品质颜色。可能发生漏扫或列表未稳定。");
            }

            if (bufferedRow is null)
            {
                if (logicalRow is null || counters.VisitedPositions.Add((logicalRow.Value, col)))
                    counters.Visited++;
            }

            var selectedForExport = CellObservation.ShouldCapture(rarity, options.Rarities);
            // Even a unanimous patch can be the wrong colour. Exclusion counts
            // towards coverage, so confirm it via the independent level cap.
            if (!selectedForExport && runtimeState.Positions is not null)
            {
                checkLevel = true;
                rarity = "pending";
                selectedForExport = true;
            }
            if (runtimeState.Continuity is { } position &&
                !await position.StillCurrentAsync(inputFrame.Sequence, probeGeneration, token))
            {
                if (resampling) throw NavigationFailure("列表反复移动，无法确认品质。");
                resamplingColumn = col;
                window.MoveCursor(clickPoint);
                col--;
                continue;
            }
            if (!selectedForExport && !window.ProbeStillValid(inputFrame, probeGeneration))
            {
                if (resampling) throw NavigationFailure("目标位置反复变化，无法确认物品品质。");
                resamplingColumn = col;
                col--;
                continue;
            }
            if (!selectedForExport)
            {
                rowFingerprint?.AddGridCell(col, rarity, gridCellHash);
                if (bufferedRow is null)
                {
                    counters.Filtered++;
                    scanLog.WriteEvent("ITEM_FILTERED", $"logicalRow={logicalRow}, column={col}, rarity={rarity}");
                    Report(progress, counters, $"跳过 {rarity} 级驱动盘。");
                }
                else
                {
                    bufferedRow.AddSkipped(col, rarity);
                }

                continue;
            }

            var firstQueuedItem = bufferedRow is null && selectedForExport && counters.Queued == 0 && counters.Filtered == 0;
            var secondColumn = col + 1;
            if (!checkLevel && bufferedRow is null && firstQueuedItem && secondColumn <= maxColumns)
            {
                var secondClientPoint = new PointF(offset.X + step.X * secondColumn, currentY);
                var secondClickPoint = window.ToScreenPoint(secondClientPoint);
                string? secondRarity = null;
                for (var trial = 0; trial < 2 && secondRarity is null; trial++)
                {
                    if (trial > 0) await Task.Delay(25, token);
                    var epoch = window.CaptureGeneration;
                    using var frame = window.CaptureStaticFrame(CellPatch(window, secondClickPoint));
                    if (runtimeState.Continuity is { } secondPosition &&
                        !await secondPosition.StillCurrentAsync(frame.FrameSequence, epoch, token, "quality")) continue;
                    secondRarity = DetectRarity(profile, frame.Size, frame.GetPixel).Rarity;
                }
                if (secondRarity is not null && options.Rarities.Contains(secondRarity))
                {
                    using var bootstrap = IsConfirmedPair(counters.Inventory.Confirmed, logicalRow, row, col, maxColumns)
                        ? await CaptureConfirmedPairAsync(window, profile, panelRect, rois, statOffset, panelChangeProbeRect,
                            runtimeState, scanLog, clickPoint, secondClickPoint, token)
                        : await CaptureFirstPairAsync(
                        window,
                        profile,
                        panelRect,
                        rois,
                        statOffset,
                        panelChangeProbeRect,
                        runtimeState,
                        scanLog,
                        offset,
                        step,
                        pass,
                        row,
                        col,
                        secondColumn,
                        maxColumns,
                        logicalRow,
                        visibleTopText,
                        viewportStateText,
                        token);

                    if (runtimeState.Continuity is { } afterPair &&
                        !await afterPair.StillCurrentAsync(0, bootstrap.First.Generation, token))
                    {
                        if (resampling) throw NavigationFailure("列表反复移动，无法确认首对驱动盘。");
                        resamplingColumn = col;
                        window.MoveCursor(clickPoint);
                        col--;
                        continue;
                    }
                    panelContext.Remember(new(clickPoint, new(row, col)), bootstrap.First);
                    panelContext.Remember(new(secondClickPoint, new(row, secondColumn)), bootstrap.Second);
                    var pair = new[]
                    {
                        new FirstPairCommit(col, rarity, bootstrap.First),
                        new FirstPairCommit(secondColumn, secondRarity, bootstrap.Second)
                    };
                    var commitCount = options.MaxItems > 0
                        ? Math.Min(pair.Length, options.MaxItems - counters.Queued)
                        : pair.Length;
                    for (var pairIndex = 0; pairIndex < commitCount; pairIndex++)
                    {
                        var commit = pair[pairIndex];
                        if (pairIndex > 0 && (logicalRow is null || counters.VisitedPositions.Add((logicalRow.Value, commit.Column))))
                        {
                            Interlocked.Increment(ref counters.Visited);
                        }

                        ObserveAcceptedPanel(runtimeState, commit.Capture, scanLog, postScrollFirstCell: false);
                        var pairPanelImage = commit.Capture.Image;
                        var pairCaptureRois = rois.Take(commit.Capture.VisibleRoiCount).ToArray();
                        rowFingerprint?.AddDetailPanel(commit.Column, commit.Rarity, pairPanelImage, pairCaptureRois);
                        var pairItemIndex = counters.ReserveIndex(token);
                        var pairDebugImage = options.ShowDebugImages ? (Bitmap)pairPanelImage.Clone() : null;
                        try
                        {
                            queue.Add(new DiscCapture(
                                pairItemIndex,
                                commit.Rarity,
                                pairPanelImage,
                                pairCaptureRois,
                                commit.Capture.TargetVerificationKind,
                                runtimeState.Positions?.Capture(logicalRow, row, commit.Column),
                                runtimeState.Positions is null ? null : pairItemIndex + counters.Filtered), token);
                            commit.Capture.TakeImage();
                            runtimeState.LastQueuedPanel = commit.Capture.ProbeSignatures;
                            runtimeState.LastPanelEpoch = commit.Capture.Generation;

                            Report(progress, counters, options.ShowDebugImages ? $"首对识别入队 #{pairItemIndex}。" : "", debugImage: pairDebugImage);
                        }
                        catch
                        {
                            pairDebugImage?.Dispose();
                            throw;
                        }
                    }

                    previousPanelSignatures = bootstrap.CurrentPanelSignatures;
                    previousEarlyBaseline = null;
                    postScrollFirstCellPending = false;
                    if (commitCount > 1)
                    {
                        bootstrappedColumns.Add(secondColumn);
                    }

                    scanLog.WriteEvent(
                        "FIRST_PAIR_COMMIT",
                        $"pass={pass}, logicalRow={logicalRow?.ToString() ?? "unknown"}, visualRow={row}, firstCol={col}, secondCol={secondColumn}, committed={commitCount}, queued={counters.Queued}, currentPanel={bootstrap.CurrentPanelLabel}");
                    continue;
                }
            }

            if (firstQueuedItem)
            {
                scanLog.WriteEvent(
                    "FIRST_CELL_BASELINE_CAPTURED",
                    $"pass={pass}, logicalRow={logicalRow?.ToString() ?? "unknown"}, visualRow={row}, col={col}/{maxColumns}, visibleTopLogicalRow={visibleTopText}, state={viewportStateText}, probes={previousPanelSignatures?.Length ?? 0}");
            }

            scanLog.WriteEvent("CELL_CLICK", $"pass={pass}, logicalRow={logicalRow?.ToString() ?? "unknown"}, visualRow={row}, col={col}/{maxColumns}, visibleTopLogicalRow={visibleTopText}, state={viewportStateText}, point={clickPoint}");
            var selectionProbeWatch = Stopwatch.StartNew();
            var beforeSelectionSignature = selectionBaseline ?? CaptureSelectionSignature(window, selectionProbeRect);
            selectionProbeWatch.Stop();
            var clickStart = Stopwatch.GetTimestamp();
#if SCANNER_201_OBSERVE
            CapturedFrame? pixelTraceBeforeFrame = null;
            var pixelTraceObserver = runtimeState.Observe201;
            if (pixelTraceObserver?.PixelTraceEnabled == true
                && (logicalRow is int traceRow ? traceRow >= pixelTraceObserver.FirstLogicalRow : pixelTraceObserver.FirstLogicalRow <= 1))
            {
                try { pixelTraceBeforeFrame = window.CaptureFrame(panelRect); }
                catch { /* Pixel tracing is diagnostic and must not change scan behavior. */ }
            }
            using (pixelTraceBeforeFrame)
            {
                if (!window.TryClickProbedCell(selectionBaseline.HasValue ? inputFrame : default, probeGeneration))
                {
                    if (resampling) throw NavigationFailure("目标位置反复变化，未点击当前物品。");
                    resamplingColumn = col;
                    col--;
                    continue;
                }
                if (pixelTraceBeforeFrame is not null)
                    pixelTraceObserver?.SafeRecordBeforeFrame(logicalRow, pixelTraceBeforeFrame, probeGeneration);
            }
#else
            if (!window.TryClickProbedCell(selectionBaseline.HasValue ? inputFrame : default, probeGeneration))
            {
                if (resampling) throw NavigationFailure("目标位置反复变化，未点击当前物品。");
                resamplingColumn = col;
                col--;
                continue;
            }
#endif
            var clickMs = Stopwatch.GetElapsedTime(clickStart).TotalMilliseconds;
            var clicked = window.ActiveMilliseconds;
            var sceneAdaptivePanelFloorEligible = !afterScroll && !currentPostScrollFirstCell && row != 2;
            PanelLocation? selectionRefreshPoint = null;
            var refreshCol = col > 1
                ? col - 1
                : col < maxColumns
                    ? col + 1
                    : 0;
            if (refreshCol > 0)
            {
                var refresh = new PointF(offset.X + step.X * refreshCol, currentY);
                selectionRefreshPoint = new(window.ToScreenPoint(refresh), new(row, refreshCol));
            }
            else
            {
                var refreshRow = row > 1
                    ? row - 1
                    : row < Math.Max(1, profile.VisibleRows)
                        ? row + 1
                        : 0;
                var refreshLogicalRow = logicalRow is null || refreshRow <= 0
                    ? -1
                    : logicalRow.Value + refreshRow - row;
                var refreshRowSafe = refreshRow > 0
                    && (!enforceSafeBand
                        || !viewportKnown
                        || IsSafeBandClick(refreshRow, visibleTopLogicalRow, maxVisibleTop, refreshLogicalRow));
                if (refreshRowSafe)
                {
                    var refresh = new PointF(offset.X + step.X, offset.Y + step.Y * refreshRow);
                    selectionRefreshPoint = new(window.ToScreenPoint(refresh), new(refreshRow, 1));
                }
            }

            var onlyDisc = firstQueuedItem && InventoryCountState.IsSingleTarget(counters.Inventory.Confirmed, logicalRow, col, maxColumns);
            if (onlyDisc)
            {
                await ConfirmDirectSelectionAsync(window, profile, 1, window.CaptureGeneration, token, allowRestart: true);
                selectionRefreshPoint = null;
                previousPanelSignatures = null;
                previousEarlyBaseline = null;
                scanLog.WriteEvent("SINGLE_DISC_SELECTED", "logicalRow=1, column=1, stableFrames=2");
            }

#if SCANNER_201_OBSERVE
            runtimeState.Observe201?.SafeSetPendingCellContext(afterScroll, currentPostScrollFirstCell, resampling);
#endif
            var allowEarlyCapture = PanelEarlyCapture201.IsCellEligibleForEarlyCapture(
                counters.Queued, resampling, checkLevel, bufferedRow is not null);
            using var panelCapture = await CaptureStablePanelWithRetryAsync(panelContext,
                new PanelTarget(clickPoint, selectionRefreshPoint, pass, row, col, maxColumns, logicalRow),
                new ClickEvidence(previousPanelSignatures, selectionProbeRect, beforeSelectionSignature, previousEarlyBaseline, allowEarlyCapture, resampling),
                token, currentPostScrollFirstCell, sceneAdaptivePanelFloorEligible, firstQueuedItem, onlyDisc);
            var clickToReadyMs = window.ActiveMilliseconds - clicked;
            runtimeState.LastPanelEpoch = panelCapture.Generation;
            if (checkLevel)
            {
                var recognizer = runtimeState.QualityRecognizer!;
                var level = window.ToScreenRectangle(profile.Rectangle("level"));
                var localLevel = ToLocalRectangle(level, panelRect, panelCapture.Image.Size);
                var generation = panelCapture.Generation;
                var readings = new CellObservation.QualityReadings();
                var selectionLost = false;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (attempt > 0) await Task.Delay(45, token);
                    using var levelFrame = attempt == 0 ? null : window.CaptureStaticFrame(level);
                    if (levelFrame is not null && !SelectedAt(window, profile, new(row, col), levelFrame.FrameSequence, generation, runtimeState))
                    {
                        selectionLost = true;
                        break;
                    }
                    if (levelFrame is not null && runtimeState.Continuity is { } levelPosition
                        && !await levelPosition.StillCurrentAsync(levelFrame.FrameSequence, generation, token, "quality"))
                    {
                        readings = default;
                        continue;
                    }
                    using var fresh = levelFrame?.ToBitmap();
                    if (window.CaptureGeneration != generation)
                    {
                        break;
                    }
                    OcrResult reading;
                    var readStart = Stopwatch.GetTimestamp();
                    try
                    {
                        reading = fresh is null ? recognizer.Recognize(panelCapture.Image, [localLevel]).FirstOrDefault()
                            : recognizer.Recognize(fresh, [new Rectangle(Point.Empty, fresh.Size)]).FirstOrDefault();
                    }
                    catch (Exception ex) when (IsolatedOcr.Recoverable(ex))
                    {
                        scanLog.WriteEvent("CELL_QUALITY_RETRY", $"row={logicalRow}, col={col}, error={ex.GetType().Name}");
                        continue;
                    }
                    finally
                    {
                        runtimeState.QualityReads++;
                        runtimeState.QualityTime += Stopwatch.GetElapsedTime(readStart);
                    }
                    if (!readings.Observe(reading, out var confirmed)) continue;
                    if (confirmed is null)
                    {
                        // After one retry, isolate contradictory OCR as a
                        // pending item if the grid position itself is trusted.
                        selectionLost = !resampling;
                        break;
                    }
                    rarity = confirmed;
                    break;
                }
                if (selectionLost || generation != window.CaptureGeneration)
                {
                    if (resampling) throw NavigationFailure("核验品质时无法确认同一件驱动盘。");
                    // A resumed session must prove selection and content again.
                    resamplingColumn = col;
                    window.MoveCursor(clickPoint);
                    col--;
                    continue;
                }
                // A verified panel with uncertain rarity gets its own ordered failure, never a guessed grade.
                selectedForExport = CellObservation.ShouldCapture(rarity, options.Rarities);
                scanLog.WriteEvent(rarity == "pending" ? "CELL_QUALITY_UNRESOLVED" : "CELL_QUALITY_RECOVERED",
                    $"row={logicalRow}, col={col}, rarity={rarity}, source=level_cap");
            }
            var panelImage = panelCapture.Image;
            var captureRois = rois.Take(panelCapture.VisibleRoiCount).ToArray();
            panelContext.Remember(new(clickPoint, new(row, col)), panelCapture);
            previousPanelSignatures = panelCapture.ProbeSignatures;
            previousEarlyBaseline = panelCapture.EarlyBaseline;
            ObserveAcceptedPanel(runtimeState, panelCapture, scanLog, currentPostScrollFirstCell);
            rowFingerprint?.AddDetailPanel(col, rarity, panelImage, captureRois);
            if (!selectedForExport)
            {
#if SCANNER_201_OBSERVE
                runtimeState.Observe201?.SafeRecordOuterEnqueueStatus("filtered");
#endif
                if (bufferedRow is null)
                {
                    counters.Filtered++;
                    scanLog.WriteEvent("ITEM_FILTERED", $"logicalRow={logicalRow}, column={col}, rarity={rarity}");
                    Report(progress, counters, $"跳过 {rarity} 级驱动盘。");
                }
                else
                {
                    bufferedRow.AddSkipped(col, rarity);
                }

                postScrollFirstCellPending = false;
                continue;
            }

            if (bufferedRow is not null)
            {
                bufferedRow.AddCapture(
                    col,
                    rarity,
                    panelImage,
                    captureRois,
                    panelCapture.TargetVerificationKind);
                panelCapture.TakeImage();
                postScrollFirstCellPending = false;
                scanLog.WriteEvent("EDGE_CLICK_BUFFERED_CELL", $"pass={pass}, logicalRow={logicalRow?.ToString() ?? "unknown"}, visualRow={row}, col={col}/{maxColumns}, rarity={rarity}, rowHashColumns={rowFingerprint?.Count ?? 0}");
                continue;
            }

            var ocrBacklogBeforeEnqueue = CurrentOcrBacklog(counters);
            var enqueueWait = Stopwatch.StartNew();
            var itemIndex = counters.ReserveIndex(token);
            var debugImage = options.ShowDebugImages ? (Bitmap)panelImage.Clone() : null;
            try
            {
                queue.Add(new DiscCapture(
                    itemIndex,
                    rarity,
                    panelImage,
                    captureRois,
                    panelCapture.TargetVerificationKind,
                    runtimeState.Positions?.Capture(logicalRow, row, col),
                    runtimeState.Positions is null ? null : itemIndex + counters.Filtered), token);
                panelCapture.TakeImage();
                enqueueWait.Stop();
#if SCANNER_201_OBSERVE
                runtimeState.Observe201?.SafeRecordOuterEnqueueStatus("enqueued", itemIndex);
#endif
                runtimeState.LastQueuedPanel = panelCapture.ProbeSignatures;

                if (enqueueWait.ElapsedMilliseconds >= 120)
                {
                    scanLog.Write($"OCR queue backpressure: waited {enqueueWait.ElapsedMilliseconds}ms to enqueue #{itemIndex}, queueCount={queue.Count}.");
                }

                if (panelCapture.EarlyCaptureProof is { } earlyProof)
                {
                    scanLog.WriteEvent("PANEL_EARLY_CAPTURE_CONFIRMED", earlyProof.FormatEventDetail());
                }
                scanLog.WriteEvent("CELL_TIMING", $"index={itemIndex}, pass={pass}, logicalRow={logicalRow?.ToString() ?? "unknown"}, visualRow={row}, col={col}/{maxColumns}, afterScroll={afterScroll}, postScrollFirstCell={currentPostScrollFirstCell}, panelWaitMs={panelCapture.WaitMilliseconds:F1}, enqueueWaitMs={enqueueWait.Elapsed.TotalMilliseconds:F1}, fallback={panelCapture.UsedFallback}, visibleRois={panelCapture.VisibleRoiCount}/{rois.Length}, totalMs={sw.ElapsedMilliseconds}, panelFrames={panelCapture.FrameCount}, changeMs={FormatOptionalMs(panelCapture.ChangeMilliseconds)}, selectionChangeMs={FormatOptionalMs(panelCapture.SelectionChangeMilliseconds)}, fullRoiMs={FormatOptionalMs(panelCapture.FullRoiMilliseconds)}, stableMs={FormatOptionalMs(panelCapture.StableMilliseconds)}, panelTextStableMs={FormatOptionalMs(panelCapture.PanelTextStableMilliseconds)}, panelStableSource={panelCapture.PanelStableSource}, panelStabilityReason={panelCapture.PanelStabilityReason}, targetSelectionStableFrames={panelCapture.TargetSelectionStableFrames}, targetVerificationKind={panelCapture.TargetVerificationKind}, rarityProbeMs={rarityProbeWatch.Elapsed.TotalMilliseconds:F1}, selectionProbeMs={selectionProbeWatch.Elapsed.TotalMilliseconds:F1}, captureMs={panelCapture.CaptureMilliseconds:F1}, signatureMs={panelCapture.SignatureMilliseconds:F1}, visibleRoiMs={panelCapture.VisibleRoiMilliseconds:F1}, frameLoopMs={panelCapture.FrameLoopMilliseconds:F1}, frameToBitmapMs={panelCapture.FrameToBitmapMilliseconds:F1}, bitmapCreatedCount={panelCapture.BitmapCreatedCount}, quickAccept=False, quickRejectReason=disabled, adaptiveThrottleMs={adaptiveThrottleMs}, ocrBacklogBeforeEnqueue={ocrBacklogBeforeEnqueue}, adaptivePanelMinMs={panelCapture.MinimumAcceptMilliseconds}, adaptivePanelSamples={panelCapture.AdaptiveSampleCount}, adaptivePanelReason={panelCapture.AdaptiveReason}, panelAcceptMode={panelCapture.PanelAcceptMode}, postScrollAcceptMode={panelCapture.PostScrollPanelAcceptMode}, panelMinFloorMs={panelCapture.PanelMinAcceptFloorMs}, roiCompleteFrames={panelCapture.RoiCompleteFrames}, selectedStableFrames={panelCapture.SelectedStableFrames}, acceptGateReason={panelCapture.AcceptGateReason}, panelFloorMode={panelCapture.PanelFloorMode}, sameRowPanelFloorMs={panelCapture.SameRowPanelFloorMs}, postScrollPanelFloorMs={panelCapture.PostScrollPanelFloorMs}, panelFloorReason={panelCapture.PanelFloorReason}, floorWaitLimitedMs={panelCapture.FloorWaitLimitedMilliseconds:F1}, panelAcceptElapsedVsFloorMs={panelCapture.PanelAcceptElapsedVsFloorMilliseconds:F1}, scrollTickDelayMs={runtimeState.EffectiveScrollTickDelayMs}, accept={panelCapture.AcceptReason}, moveMs={moveMs:F2}, clickMs={clickMs:F2}, clickToReadyMs={clickToReadyMs}, initialWaitMs={panelCapture.InitialWaitMs:F2}, frameWaitMs={panelCapture.AcquireMs:F2}, sharedReads={panelCapture.SharedReads}");
                postScrollFirstCellPending = false;
                var queueMessage = options.ShowDebugImages || itemIndex % 25 == 0
                    ? $"入队 #{itemIndex}：{rarity}，{captureRois.Length} 个文本区域，用时 {sw.ElapsedMilliseconds}ms。"
                    : "";
                Report(progress, counters, queueMessage, debugImage: debugImage);
            }
            catch
            {
                debugImage?.Dispose();
                throw;
            }
        }

        // Check here as well: the last column may have satisfied the task
        // without another iteration to catch it before the next wheel input.
        return ReachedItemLimit(options.MaxItems, counters.Queued) ? RowScanResult.Stop : RowScanResult.Completed;
    }

    private static RowScanResult CommitBufferedRow(
        BufferedRowCapture bufferedRow,
        BlockingCollection<DiscCapture> queue,
        ScanOptions options,
        Counters counters,
        IProgress<ScanProgress> progress,
        ScanLog scanLog,
        int logicalRow,
        CancellationToken token)
    {
        foreach (var cell in bufferedRow.Cells.OrderBy(cell => cell.Column))
        {
            token.ThrowIfCancellationRequested();
            if (ReachedItemLimit(options.MaxItems, counters.Queued))
            {
                scanLog.Write($"End: max items reached while committing buffered row. MaxItems={options.MaxItems}, queued={counters.Queued}.");
                return RowScanResult.Stop;
            }

            Interlocked.Increment(ref counters.Visited);
            if (!cell.HasCapture)
            {
                counters.Filtered++;
                Report(progress, counters, $"跳过 {cell.Rarity} 级驱动盘。");
                continue;
            }

            var itemIndex = counters.ReserveIndex(token);
            var image = cell.TakeImage();
            var enqueued = false;
            try
            {
                queue.Add(new DiscCapture(
                    itemIndex,
                    cell.Rarity,
                    image,
                    cell.Rois,
                    cell.TargetVerificationKind), token);
                enqueued = true;
            }
            finally
            {
                if (!enqueued)
                {
                    image.Dispose();
                }
            }

            scanLog.WriteEvent("EDGE_CLICK_BUFFER_COMMIT", $"logicalRow={logicalRow}, col={cell.Column}, index={itemIndex}, rarity={cell.Rarity}, queued={counters.Queued}, visited={counters.Visited}");
            Report(progress, counters, options.ShowDebugImages ? $"缓冲行入队 #{itemIndex}。" : "");
        }

        // Check here as well: the last column may have satisfied the task
        // without another iteration to catch it before the next wheel input.
        return ReachedItemLimit(options.MaxItems, counters.Queued) ? RowScanResult.Stop : RowScanResult.Completed;
    }
}
