using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Core;
using ZZZScannerNext.Ocr;
using CvRect = System.Drawing.Rectangle;
using OcrBatchInput = ZZZScannerNext.Ocr.PaddleOcrRecognizer.OcrBatchInput;

namespace ZZZScannerNext.Scanning;

public sealed partial class ScanController
{
    private const int PanelChangeTolerance = 8;
    private const int PanelStrongChangeTolerance = PanelChangeTolerance * 2;
    private const int PanelStableTolerance = 4;
    private const double MinReliablePanelChangeMs = 25.0;
    private const int ListMovementTolerance = 6;
    private const int ListStableTolerance = 4;
    private const int ScrollMaxSmallTicks = 6;
    private const int VerifiedScrollTransactionLimit = 2;
    private const int VerifiedScrollDetentBurstCount = 1;
    private const int VerifiedScrollDetentBurstIntervalMs = 20;
    private const int VerifiedScrollHoverSettleMilliseconds = 40;
    private const int VerifiedScrollReleaseSamples = 12;
    private const int VerifiedScrollReleaseStableFrames = 2;
    private const int SignatureColumns = 8;
    private const int SignatureRows = 4;
    private const int NativeEdgeClickTimeoutMilliseconds = 800;
    private const int NativeEdgeClickNoMoveDecisionMilliseconds = 300;
    private const int NativeEdgeClickStableFrames = 2;

    private readonly ScanProfileFile _profiles;
    private readonly WikiData _wikiData;

    public ScanController(ScanProfileFile profiles, WikiData wikiData)
    {
        _profiles = profiles;
        _wikiData = wikiData;
    }

    private const string ActiveInputMutexName = @"Local\ZZZScannerNext.ActiveInput";

    // Each browser connection can launch its own process. The named handle
    // exists for exactly one scan, even when continuations switch threads.
    internal static IDisposable ReserveInput() => ReserveInput(ActiveInputMutexName);

    internal static IDisposable ReserveInput(string name) => ReserveInput(
        () =>
        {
            var marker = new Mutex(false, name, out bool created);
            if (created) return marker;
            marker.Dispose();
            return null;
        });

    internal static IDisposable ReserveInput(Func<IDisposable?> tryAcquire)
    {
        try
        {
            if (tryAcquire() is { } reservation) return reservation;
        }
        catch (UnauthorizedAccessException)
        {
            // An elevated scanner holding the session mutex denies access to
            // a non-elevated caller; treat that identically to scan_busy.
        }
        throw new ScannerFailureException("scan_busy", "正在扫描驱动盘",
            "已有扫描任务正在操作游戏。", "请等待当前扫描结束后重试。");
    }

    public async Task<ScanSessionResult> ScanAsync(
        ScanOptions options,
        IProgress<ScanProgress> progress,
        CancellationToken cancellationToken, Action<string>? directoryCreated = null,
        Func<bool>? claimTerminal = null)
    {
        using var inputReservation = ReserveInput();
        var requestedFastMode = options.FastMode;
#if SCANNER_201_OBSERVE
        var requestedMinFloorMs201 = options.PanelMinAcceptFloorMs;
        var requestedSameRowFloorMs201 = options.SameRowPanelMinAcceptFloorMs;
        var requestedPostScrollFloorMs201 = options.PostScrollPanelMinAcceptFloorMs;
        var requestedPanelAccept201 = options.PanelAcceptMode.ToString();
        var requestedPanelFloor201 = options.PanelFloorMode.ToString();
        var requestedCapture201 = options.CaptureMode.ToString().ToLowerInvariant();
#endif
        ScanModeDefaults.ApplyFastSafety(options);
        var fastModeActive = false;
        var fastModeMessage = "";
        var profileName = options.ProfileName;
        if (requestedFastMode)
        {
            if (string.IsNullOrWhiteSpace(profileName) || string.Equals(profileName, ScanOptions.DefaultProfileName, StringComparison.OrdinalIgnoreCase))
            {
                profileName = ScanOptions.FastProfileName;
            }

            if (FastOcrTemplateIndex.TryValidateFastModeIndex(options.FastOcrTemplateIndexFile, out var resolvedIndexFile, out var validationMessage))
            {
                options.FastOcrAssist = true;
                options.FastOcrTemplateIndexFile = resolvedIndexFile;
                fastModeActive = true;
                fastModeMessage = validationMessage;
            }
            else
            {
                options.FastOcrAssist = false;
                if (string.Equals(profileName, ScanOptions.FastProfileName, StringComparison.OrdinalIgnoreCase))
                {
                    profileName = ScanOptions.DefaultProfileName;
                }

                fastModeMessage = validationMessage;
            }
        }

        var profile = _profiles.Find(profileName);
        if (profile is null
            && requestedFastMode
            && fastModeActive
            && string.Equals(profileName, ScanOptions.FastProfileName, StringComparison.OrdinalIgnoreCase))
        {
            options.FastOcrAssist = false;
            fastModeActive = false;
            fastModeMessage = $"fast scan profile not found: {ScanOptions.FastProfileName}";
            profileName = ScanOptions.DefaultProfileName;
            profile = _profiles.ResolveRequired(profileName);
        }

        profile ??= _profiles.ResolveRequired(profileName);

        var outputDir = AppPaths.CreateScanDirectory();
        var sessionClock = Stopwatch.StartNew();
        directoryCreated?.Invoke(outputDir);
        using var scanLog = new ScanLog(Path.Combine(outputDir, "scan.log"));
        var results = new ConcurrentBag<DriveDiscExport>();
        var ocrWorkerCount = ResolveOcrWorkerCount(options);
        var ocrIntraOpThreads = ResolveOcrIntraOpThreads(options, ocrWorkerCount);
        var requestedQueueCapacity = Math.Max(1, options.OcrQueueCapacity);
        var queueCapacity = Math.Max(ocrWorkerCount * Math.Max(1, options.OcrBatchSize) * 4, requestedQueueCapacity);
        if (options.StopAtNonLevel15)
        {
            queueCapacity = Math.Min(queueCapacity, Math.Max(ocrWorkerCount * Math.Max(1, options.OcrBatchSize) * 2, requestedQueueCapacity));
        }
        using var queue = new BlockingCollection<DiscCapture>(boundedCapacity: queueCapacity);
        using var ocrResults = new BlockingCollection<OcrWorkResult>(boundedCapacity: queueCapacity);
        using var outstanding = new SemaphoreSlim(queueCapacity, queueCapacity);
        var counters = new Counters { UserCancellation = cancellationToken, Outstanding = outstanding };
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var traversalMode = ResolveTraversalMode(options, profile);
        var rowAdvanceMode = ResolveRowAdvanceMode(options, profile);
        options.RowAdvanceMode = rowAdvanceMode;
        if (rowAdvanceMode == RowAdvanceMode.NativeEdgeClick
            && traversalMode != ScanTraversalMode.OverlapSignaturePage)
        {
            throw new ArgumentException("NativeEdgeClick row advance requires OverlapSignaturePage traversal.");
        }
        var duplicateGuard = new DuplicateGuard(Math.Max(1, profile.DuplicateRowThreshold));
        var runtimeState = CreateRuntime(options, profile, queueCapacity);
        runtimeState.FastModeActive = fastModeActive;
#if SCANNER_201_OBSERVE
        runtimeState.Observe201 = PanelObservation201Sink.TryCreateFromEnvironment(
            requestedMinFloorMs201,
            runtimeState.PanelMinAcceptFloorMs,
            requestedSameRowFloorMs201,
            runtimeState.SameRowPanelMinAcceptFloorMs,
            requestedPostScrollFloorMs201,
            runtimeState.PostScrollPanelMinAcceptFloorMs,
            requestedPanelAccept201,
            runtimeState.PanelAcceptMode.ToString(),
            requestedPanelFloor201,
            runtimeState.PanelFloorMode.ToString(),
            requestedFastMode,
            fastModeActive,
            requestedCapture201);
        runtimeState.NavObserve201 = NavigationObservation201Sink.TryCreateFromEnvironment();
#endif
#if SCANNER_202_OBSERVE
        runtimeState.NavObserve202 = NavigationObservation202Sink.TryCreateFromEnvironment();
        scanLog.AlignmentEnabled = runtimeState.NavObserve202 != null;
#endif
        var adaptiveTimingActive = runtimeState.AdaptiveTimingActive;
        runtimeState.Anchor = ResolveSelectionAnchor(options, profile, scanLog);
        if (rowAdvanceMode != RowAdvanceMode.WheelVerified && runtimeState.Anchor.Enabled)
        {
            scanLog.WriteEvent("SELECTION_ANCHOR_IGNORED", "reason=row_advance_mode_not_wheel");
            runtimeState.Anchor = runtimeState.Anchor with { Mode = SelectionAnchorMode.Off };
        }
        if (options.LegacyWebRowAdvanceOverridden)
            scanLog.WriteEvent("ROW_ADVANCE_MODE_OVERRIDDEN", "from=NativeEdgeClick, to=WheelVerified, reason=game_behavior_changed");
        if (rowAdvanceMode == RowAdvanceMode.NativeEdgeClick)
            scanLog.WriteEvent("EDGE_CLICK_GAME_BEHAVIOR_WARNING", "reason=last_row_click_no_longer_scrolls_since_2026_11");
#if SCANNER_202_OBSERVE
        scanLog.WriteEvent("SCAN_PROCESS", $"pid={Environment.ProcessId}" + (", candidate=" + NavigationObservation202Sink.BuildStamp));
#elif SCANNER_202_TRIAL
        scanLog.WriteEvent("SCAN_PROCESS", $"pid={Environment.ProcessId}, candidate=2.0.2-grid-trial");
#elif SCANNER_201_OBSERVE
        scanLog.WriteEvent("SCAN_PROCESS", $"pid={Environment.ProcessId}, candidate=2.0.1-s04-observe");
#else
        scanLog.WriteEvent("SCAN_PROCESS", $"pid={Environment.ProcessId}, candidate=2.0.2");
#endif
        scanLog.Write($"SelectionAnchorMode={runtimeState.Anchor.Mode}, SelectionAnchorSource={runtimeState.Anchor.Source}");

        scanLog.Write($"AppVersion={AppInfo.Version}, AssemblyVersion={AppInfo.AssemblyVersion}, FileVersion={AppInfo.FileVersion}, ExecutablePath={AppInfo.ExecutablePath}, ExecutableLastWriteTime={AppInfo.ExecutableLastWriteTime?.ToString("O") ?? "unknown"}, RuntimeDirectory={AppInfo.BaseDirectory}");
        scanLog.Write($"Start scan. Profile={profile.Name}, Traversal={traversalMode}, RowAdvanceMode={rowAdvanceMode}, Process={options.ProcessName}, MaxItems={options.MaxItems}, Rarities={string.Join(",", options.Rarities)}, BringToFront={options.BringToFront}, StopAtNonLevel15={options.StopAtNonLevel15}, HighSpeedOcr={options.HighSpeedOcr}, OcrShadowDataset={options.OcrShadowDataset}, FastOcrShadow={options.FastOcrShadow}, FastOcrAssist={options.FastOcrAssist}, FastModeRequested={requestedFastMode}, FastModeActive={fastModeActive}, AdaptiveTimingRequested={options.AdaptiveTiming?.ToString() ?? "auto"}, AdaptiveTimingActive={adaptiveTimingActive}, PanelStabilityMode={options.PanelStabilityMode}, ScrollAcceptMode={options.ScrollAcceptMode}, PanelAcceptMode={options.PanelAcceptMode}, PostScrollPanelAcceptMode={options.PostScrollPanelAcceptMode}, PanelFloorMode={options.PanelFloorMode}, PanelMinAcceptFloorMs={Math.Clamp(options.PanelMinAcceptFloorMs, 90, 120)}, SameRowPanelMinAcceptFloorMs={Math.Clamp(options.SameRowPanelMinAcceptFloorMs, 100, 120)}, PostScrollPanelMinAcceptFloorMs={Math.Clamp(options.PostScrollPanelMinAcceptFloorMs, 100, 120)}, ScrollTickDelayOverrideMs={(options.ScrollTickDelayOverrideMs <= 0 ? 0 : Math.Clamp(options.ScrollTickDelayOverrideMs, 50, 80))}, EffectiveScrollTickDelayMs={runtimeState.EffectiveScrollTickDelayMs}, OverlapConflictMode={options.OverlapConflictMode}, CaptureModeRequested={options.CaptureMode}, CollectVisualProfile={options.CollectVisualProfile}, VisualProfileId={options.VisualProfileId}, VisualProfileClient={options.VisualProfileClient}, VisualQualityLabel={options.VisualQualityLabel}, ProfileRouting={options.ProfileRouting}, OcrWorkers={ocrWorkerCount}, OcrBatchSize={options.OcrBatchSize}, OcrQueueCapacity={queueCapacity}, OcrIntraOpThreads={ocrIntraOpThreads}");
        if (options.CollectVisualProfile)
        {
            scanLog.Write($"VISUAL_PROFILE_COLLECTION_PROTOCOL client={options.VisualProfileClient}, requestedProfile={options.VisualProfileId}, quality={options.VisualQualityLabel}, capture={options.CaptureMode}, fastOcrAssist={options.FastOcrAssist}, panelAccept={options.PanelAcceptMode}, scrollAccept={options.ScrollAcceptMode}, maxItems={options.MaxItems}");
        }
        if (options.PanelStabilityMode == PanelStabilityMode.Auto)
        {
            scanLog.Write($"Panel stability auto enabled. WarmupItems={PanelStabilitySelector.DefaultWarmupItems}, TextCoreGainMs={PanelStabilitySelector.MinimumTextCoreGainMilliseconds}.");
        }
        if (adaptiveTimingActive)
        {
            scanLog.Write($"Adaptive timing enabled for this scan only. WarmupItems={AdaptiveTimingState.DefaultWarmupItems}, OcrThrottleHigh={Math.Ceiling(queueCapacity * 0.60):F0}, OcrThrottleLow={Math.Floor(queueCapacity * 0.25):F0}.");
        }
        if (requestedFastMode)
        {
            scanLog.Write($"Fast mode {(fastModeActive ? "enabled" : "disabled")}. {fastModeMessage}");
        }
        using var ocrDiagnostics = new OcrDiagnosticsWriter(Path.Combine(outputDir, "ocr_diagnostics.csv"));
        using var ocrShadowDataset = options.OcrShadowDataset
            ? new OcrShadowDatasetWriter(outputDir, profile.OrderedRoiKeys())
            : null;
        if (ocrShadowDataset is not null)
        {
            scanLog.Write($"OCR shadow dataset enabled. Csv={Path.Combine(outputDir, "ocr_shadow.csv")}");
        }
        using var fastOcrShadow = options.FastOcrShadow
            ? FastOcrShadowRecorder.TryCreate(outputDir, options.FastOcrTemplateIndexFile, profile.OrderedRoiKeys(), scanLog.Write)
            : null;
        if (fastOcrShadow is not null)
        {
            scanLog.Write($"Fast OCR shadow enabled. Index={fastOcrShadow.IndexFile}, Templates={fastOcrShadow.TemplateCount}, Csv={Path.Combine(outputDir, "ocr_fast_shadow.csv")}");
        }
        FastOcrAssistEngine? fastOcrAssist = null;
        FastOcrAssistRecorder? fastOcrAssistRecorder = null;
        await using var resourceMonitor = ResourceMonitor.Start(
            Path.Combine(outputDir, "resource.csv"),
            options.ProcessName,
            () => new ResourceCounterSnapshot(
                Volatile.Read(ref counters.Visited),
                Volatile.Read(ref counters.Queued),
                Volatile.Read(ref counters.Completed),
                Volatile.Read(ref counters.Failed)),
            scanLog.Write);
        Exception? pendingException = null;
        Exception? ocrException = null;
        ScanSessionDiagnostics? sessionDiagnostics = null;
        var captureCompleted = false;
        var drainingQueuedOcrAfterFailure = false;

        try
        {
            Report(progress, counters, $"加载窗口：{options.ProcessName}");
            using var window = GameWindow.Find(options.ProcessName);
            if (options.BringToFront)
            {
                window.BringToFront();
            }

            window.FocusStatus = message => Report(progress, counters, message);
            await window.CalibrateAsync(linked.Token);
            window.ConfigureCaptureMode(options.CaptureMode, scanLog.Write);

            Report(progress, counters, $"窗口客户区：{window.ClientScreenRect.Width} x {window.ClientScreenRect.Height}，DPI：{window.Dpi}，坐标倍率：{window.CoordinateScale:F2}");
            scanLog.Write($"Window client={window.ClientScreenRect}, dpi={window.Dpi}, scale={window.CoordinateScale:F2}, captureModeActive={window.ActiveCaptureMode}");
            var visualProfile = RuntimeVisualProfile.Create(
                options.ProcessName,
                options.VisualProfileId,
                options.VisualQualityLabel,
                options.VisualProfileClient,
                options.CaptureMode,
                window);
            visualProfile.ProfileRoutingDecision = options.ProfileRouting.ToString().ToLowerInvariant();
            runtimeState.VisualProfileId = visualProfile.ProfileId;
            visualProfile.Save(outputDir);
            scanLog.Write($"VISUAL_PROFILE_SELECTED id={visualProfile.ProfileId}, trainingProfile={visualProfile.TrainingProfileId}, profileFamily={visualProfile.ProfileFamilyId}, geometryStatus={visualProfile.ProfileGeometryStatus}, requested_label={visualProfile.RequestedProfileId}, detected_profile={visualProfile.DetectedProfileId}, detected_geometry={visualProfile.GeometryKey}, clientKind={visualProfile.ClientKind}, quality={visualProfile.QualityLabel}, size={visualProfile.ClientWidth}x{visualProfile.ClientHeight}, dpi={visualProfile.Dpi}, captureRequested={visualProfile.CaptureModeRequested}, captureActive={visualProfile.CaptureModeActive}, frameBackend={visualProfile.CaptureFrameBackend}, profileRouting={options.ProfileRouting}");
            if (!visualProfile.ProfileId.Equals(visualProfile.DetectedProfileId, StringComparison.OrdinalIgnoreCase))
            {
                scanLog.Write($"VISUAL_PROFILE_LABEL_GEOMETRY_MISMATCH requested_label={visualProfile.ProfileId}, detected_profile={visualProfile.DetectedProfileId}, detected_geometry={visualProfile.GeometryKey}");
            }

            using var inventoryRecognizer = new PaddleOcrRecognizer(AppPaths.ModelFile, AppPaths.CharacterDictFile, ocrIntraOpThreads);
            Task[] ocrWorkers = [];
            var resultConsumer = Task.CompletedTask;

            try
            {
                var preflight = await PrepareBackpackAsync(
                    window,
                    profile,
                    inventoryRecognizer,
                    visualProfile.ProfileId,
                    progress,
                    counters,
                    scanLog,
                    linked.Token,
                    allowUnknown: traversalMode == ScanTraversalMode.OverlapSignaturePage
                        && rowAdvanceMode == RowAdvanceMode.WheelVerified && runtimeState.Anchor.Verify,
                    maskCount: options.DebugUnknownCount);
                if (visualProfile.ClientWidth != window.ClientScreenRect.Width || visualProfile.ClientHeight != window.ClientScreenRect.Height
                    || visualProfile.Dpi != window.Dpi || visualProfile.CaptureModeActive != window.ActiveCaptureMode
                    || visualProfile.CaptureFrameBackend != window.ActiveFrameBackend)
                {
                    visualProfile = RuntimeVisualProfile.Create(options.ProcessName, options.VisualProfileId,
                        options.VisualQualityLabel, options.VisualProfileClient, options.CaptureMode, window);
                    visualProfile.ProfileRoutingDecision = options.ProfileRouting.ToString().ToLowerInvariant();
                    runtimeState.VisualProfileId = visualProfile.ProfileId;
                    visualProfile.Save(outputDir);
                    scanLog.WriteEvent("VISUAL_PROFILE_RECALIBRATED", $"geometry={visualProfile.GeometryKey}, capture={window.ActiveCaptureMode}");
                }
                var transformClass = VisualProbeEvaluator.TransformClassName(preflight.Anchor.TransformClass);
                sessionDiagnostics = new ScanSessionDiagnostics
                {
                    ClientWidth = visualProfile.ClientWidth,
                    ClientHeight = visualProfile.ClientHeight,
                    Dpi = visualProfile.Dpi,
                    CaptureMode = visualProfile.CaptureModeActive,
                    VisualProfileId = visualProfile.ProfileId,
                    PreflightState = "accepted",
                    VisualTransformClass = transformClass,
                    AnchorScore = preflight.Anchor.Score,
                    GridScore = preflight.GridStructureScore,
                    WarehouseHeaderDetected = preflight.HeaderDetected,
                    HeaderScore = preflight.HeaderScore,
                    GridStructureScore = preflight.GridStructureScore,
                    LayoutScore = preflight.LayoutScore,
                    InventoryCountDetected = preflight.InventoryCount.HasValue,
                    CountConsensusFrames = preflight.CountConsensusFrames,
                    HueDelta = preflight.Anchor.HueDelta,
                    SaturationDeltaPct = preflight.Anchor.SaturationDeltaPercent,
                    ValueDeltaPct = preflight.Anchor.ValueDeltaPercent
                };

                var shiftedVisualEnvironment = preflight.Anchor.TransformClass != VisualTransformClass.Neutral;
                runtimeState.ShiftedVisualEnvironment = shiftedVisualEnvironment;
                if (shiftedVisualEnvironment && options.FastOcrAssist)
                {
                    options.FastOcrAssist = false;
                    scanLog.Write($"Fast OCR assist disabled for shifted visual environment. visualTransformClass={transformClass}; PP-OCR remains authoritative.");
                }

                if (options.FastOcrAssist)
                {
                    var requiredFastOcrLabels = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["mainStat"] = _wikiData.StatRules.SlotMainStats.Values
                            .SelectMany(stats => stats)
                            .Where(stat => !string.IsNullOrWhiteSpace(stat))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .OrderBy(stat => stat, StringComparer.OrdinalIgnoreCase)
                            .ToArray()
                    };
                    fastOcrAssist = FastOcrAssistEngine.TryCreate(
                        options.FastOcrTemplateIndexFile,
                        profile.OrderedRoiKeys(),
                        visualProfile.ProfileId,
                        options.ProfileRouting,
                        requiredFastOcrLabels,
                        scanLog.Write);
                    runtimeState.FastOcrAssist = fastOcrAssist;
                    fastOcrAssistRecorder = fastOcrAssist?.CreateRecorder(outputDir);
                    if (fastOcrAssist is not null)
                    {
                        scanLog.Write($"Fast OCR assist enabled. Index={fastOcrAssist.IndexFile}, Templates={fastOcrAssist.TemplateCount}, VisualProfile={fastOcrAssist.VisualProfileId}, ProfileRouting={fastOcrAssist.ProfileRoutingMode}, Csv={Path.Combine(outputDir, "ocr_fast_assist.csv")}");
                    }
                }

                var warehousePolicy = (profile.VisualProbes ?? new VisualProbeOptions()).WarehousePreflight ?? new WarehousePreflightPolicy();
                var contextGuard = new WarehouseContextGuard(
                    window,
                    preflight.MonitorPlan,
                    warehousePolicy,
                    inventoryRecognizer,
                    scanLog);
                runtimeState.QualityRecognizer = inventoryRecognizer;
                window.ConfigureInputGuard(contextGuard.EnsureHealthy, contextGuard.Invalidate);
                if (preflight.InventoryCount != 0)
                    window.LeftClick(window.ToScreenPoint(profile.Point("driveDiscTab")));
                await Task.Delay(profile.ClickDelayMs, linked.Token);
                var verified = runtimeState.Anchor.Verify && rowAdvanceMode == RowAdvanceMode.WheelVerified
                    && traversalMode == ScanTraversalMode.OverlapSignaturePage;
                int? count = preflight.InventoryCount is int header
                    ? (header == 0 ? 0 : Math.Max(1, header + options.DebugInventoryCountDelta)) : null;
                var inventory = counters.Inventory = new InventoryCountState(preflight.InventoryCount, count);
                if (options.DebugInventoryCountDelta != 0)
                    scanLog.WriteEvent("DEBUG_INVENTORY_COUNT_DELTA", $"delta={options.DebugInventoryCountDelta}, actual={preflight.InventoryCount}");
                var capacity = profile.VisibleRows * profile.VisibleColumns;
                if (verified && count == 0)
                {
                    inventory.ConfirmEmpty();
                    counters.TraversalComplete = true;
                    scanLog.Write("Traversal: overlap-signature-page. inventoryCount=0, totalRows=0");
                    scanLog.WriteEvent("INVENTORY_END_OBSERVED", "totalRows=0, lastRowColumns=0, count=0");
                    scanLog.Write("End: overlap-signature-page completed. visited=0, expectedInventory=0, queued=0, completed=0, failed=0.");
                }
                else if (verified)
                {
                    runtimeState.Positions = new VerifiedInventoryTraversal(profile.VisibleColumns);
                    runtimeState.Continuity = new ViewportContinuity(window, profile, scanLog, count)
#if !SCANNER_201_OBSERVE && !SCANNER_202_OBSERVE
                        { GridNavigation = true }
#endif
                        ;
                    // Never skip reset on the strength of a small OCR number alone.
                    var shortPage = await TryCountSingleViewportAsync(window, profile, scanLog, linked.Token);
                    if (shortPage.HasValue)
                        inventory.ConfirmSingle(shortPage, false, capacity, verifiedTop: true, verifiedBottom: true);
                }
                if (inventory.Confirmed != 0)
                    await ResetListToTopAsync(window, profile, progress, counters, scanLog, linked.Token,
                        runtimeState.Anchor.Verify, verified ? inventory.Confirmed : count, runtimeState.Continuity);
                if (verified && !inventory.Confirmed.HasValue && !CaptureScrollbarThumbProbe(window, profile).Found)
                {
                    var shortPage = await ReadVisiblePrefixAsync(window, profile, 1, scanLog, linked.Token);
                    inventory.ConfirmSingle(shortPage, CaptureScrollbarThumbProbe(window, profile).Found,
                        capacity, verifiedTop: true);
                }
                if (!inventory.Confirmed.HasValue && !count.HasValue && !options.DebugUnknownCount)
                {
                    var retry = await ReadInventoryCountConsensusAsync(window, preflight.MonitorPlan, inventoryRecognizer,
                        warehousePolicy, scanLog, linked.Token);
                    if (retry.InventoryCount is > 0) inventory.UpdateEstimate(retry.InventoryCount.Value);
                    else if (!retry.PageStable) throw NavigationFailure("回顶后无法确认驱动盘仓库。");
                }
                count = inventory.Confirmed ?? inventory.Estimate;
                Report(progress, counters, inventory.Confirmed == 0 ? "当前仓库中没有驱动盘。" : "已定位到驱动盘列表顶部。");

                ocrWorkers = StartOcrWorkers(queue, ocrResults, outputDir, options, scanLog, ocrWorkerCount, ocrIntraOpThreads, counters, ocrDiagnostics, ocrShadowDataset, fastOcrShadow, fastOcrAssist, fastOcrAssistRecorder, shiftedVisualEnvironment);
                foreach (var worker in ocrWorkers)
                {
                    // A fatal worker failure must release a producer blocked on a full input queue.
                    _ = worker.ContinueWith(_ => linked.Cancel(), CancellationToken.None,
                        TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
                resultConsumer = Task.Run(() =>
                {
                    try
                    {
                        ConsumeOcrResults(ocrResults, results, counters, outputDir, progress, scanLog, duplicateGuard, options, linked);
                    }
                    catch
                    {
                        // Unblock the bounded producers if a sink (log, disk, progress) fails.
                        linked.Cancel();
                        foreach (var _ in ocrResults.GetConsumingEnumerable()) { }
                        throw;
                    }
                });
                if (inventory.Confirmed != 0)
                    await ProduceCapturesAsync(window, profile, queue, options, runtimeState, counters, progress, scanLog,
                        count, traversalMode, linked.Token);
                captureCompleted = true;
                Report(progress, counters, "截图采集完成，后台 OCR 正在收尾。");
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                scanLog.Write("Scan canceled.");
                Report(progress, counters, "扫描已停止。");
            }
            catch (Exception ex)
            {
                pendingException = ex;
                if (ex is IScannerFailureException scannerFailure)
                {
                    Interlocked.CompareExchange(ref counters.StopReason, scannerFailure.Code, null);
                }
                scanLog.Write("Scan failed:");
                scanLog.Write(ex.ToString());
                Report(progress, counters, $"扫描失败：{ex.Message}");
            }
            finally
            {
                queue.CompleteAdding();
                try
                {
                    scanLog.WriteEvent("CAPTURE_QUEUE_CLOSED", $"complete={captureCompleted}, queued={counters.Queued}, completed={counters.Completed}, failed={counters.Failed}");
                    var earlyStopDisposition = ScanEarlyStopPolicy.Resolve(
                        captureCompleted,
                        pendingException is not null,
                        cancellationToken.IsCancellationRequested,
                        !string.IsNullOrWhiteSpace(Volatile.Read(ref counters.StopReason)));
                    if (earlyStopDisposition == ScanEarlyStopDisposition.DrainQueuedOcr)
                    {
                        drainingQueuedOcrAfterFailure = true;
                        var backlog = CurrentOcrBacklog(counters);
                        scanLog.WriteEvent(
                            "OCR_DRAIN_START",
                            $"reason=capture_failure, queued={counters.Queued}, completed={counters.Completed}, failed={counters.Failed}, backlog={backlog}");
                    }
                    else if (earlyStopDisposition == ScanEarlyStopDisposition.DiscardQueuedOcr)
                    {
                        // A worker failure cancels the producer, but the ordered
                        // consumer must still flush the results it already owns.
                        if (cancellationToken.IsCancellationRequested)
                            Interlocked.CompareExchange(ref counters.StopAfterIndex, Math.Max(1, Volatile.Read(ref counters.Queued)), 0);
                        var discarded = DisposeQueuedCaptures(queue);
                        if (discarded > 0)
                        {
                            scanLog.Write($"Discarded {discarded} queued captures after early stop.");
                        }

                        linked.Cancel();
                    }
                }
                finally
                {
                    // Even a throwing progress callback or a failed log write
                    // must not strand a worker or dispose its queues underneath it.
                    ocrException = await DrainOcrAsync(ocrWorkers, resultConsumer, queue, ocrResults, counters, scanLog);
                }
            }

            if (drainingQueuedOcrAfterFailure)
            {
                var remaining = CurrentOcrBacklog(counters);
                scanLog.WriteEvent(
                    "OCR_DRAIN_DONE",
                    $"queued={counters.Queued}, completed={counters.Completed}, failed={counters.Failed}, remaining={remaining}, discarded=0");
            }

            scanLog.WriteEvent("VERIFICATION_COST",
                $"gridChecks={runtimeState.GridChecks}, reused={runtimeState.GridCrops}, gridMs={runtimeState.GridTime.TotalMilliseconds:F2}, qualityReads={runtimeState.QualityReads}, qualityOcrMs={runtimeState.QualityTime.TotalMilliseconds:F2}");
            if (options.CaptureMode == CaptureMode.Dxgi || window.DxgiCachedFrameCount > 0 || window.DxgiStallCount > 0)
            {
                scanLog.WriteEvent(
                    "CAPTURE_DXGI_STATS",
                    $"active={window.ActiveCaptureMode}, dxgi_cached_frame_count={window.DxgiCachedFrameCount}, dxgi_stall_count={window.DxgiStallCount}");
            }

            linked.Cancel();
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                pendingException ??= ex;
            scanLog.Write("Scan session failed before terminal export:");
            scanLog.Write(ex.ToString());
        }
        finally
        {
            fastOcrAssistRecorder?.Dispose();
        }

        var ordered = results.OrderBy(x => x.Index).ToList();
        var failureCode = pendingException is IScannerFailureException scannerError ? scannerError.Code
            : pendingException is not null ? "scan_failed" : ocrException is not null ? "ocr_worker_failed" : null;
        // Choose the owner before the first irreversible export operation.
        var canceled = claimTerminal?.Invoke() == false || cancellationToken.IsCancellationRequested;
        var outcome = ScanOutcome.Decide(failureCode ?? counters.StopReason, canceled,
            captureCompleted, counters.TraversalComplete, counters.Queued, counters.Completed, counters.Failed,
            options.MaxItems, counters.StopAfterIndex, options.StopAtNonLevel15,
            coverageVerified: counters.HasVerifiedCoverage);
        var terminationCode = outcome.Code;
        var partial = outcome.Partial;
        var exportFile = Path.Combine(outputDir, partial ? "export.partial.json" : "export.json");
        scanLog.WriteEvent("EXPORT_START", $"items={ordered.Count}, partial={partial}");
        try
        {
            ScanCheckpoint.SaveAtomic(exportFile, ordered);
        }
        catch (Exception ex)
        {
            scanLog.WriteEvent("EXPORT_FAILED", $"items={ordered.Count}, error={ex.GetType().Name}");
            throw new ScanSessionDiagnosticException(new ScannerFailureException("export_failed",
                "保存失败", "无法写入导出文件。", "请检查磁盘空间和目录权限，尝试从扫描记录恢复。", innerException: ex),
                sessionDiagnostics, new ScanTerminalSnapshot(outputDir, "", 0, counters.Visited, counters.Queued,
                    counters.Completed, counters.Failed, true, "export_failed", counters.TraversalComplete));
        }
        // Include the export in resource sampling while keeping the terminal event last.
        await resourceMonitor.StopAsync();
        scanLog.WriteEvent(
            "SCAN_TERMINAL",
            $"visited={counters.Visited}, queued={counters.Queued}, completed={counters.Completed}, failed={counters.Failed}, partial={partial}, terminationCode={terminationCode}, exportFile={Path.GetFileName(exportFile)}");
        try
        {
            var summary = new
            {
                status = outcome.Status, terminationCode, partial, outcome.TaskComplete, outcome.TraversalComplete, outcome.InventoryComplete,
                initialCount = counters.Inventory.Initial, estimatedCount = counters.Inventory.Estimate,
                confirmedCount = counters.Inventory.Confirmed, countCorrected = counters.Inventory.Corrected,
                counters.Visited, counters.Filtered, counters.Queued, counters.Completed, counters.Failed,
                counters.Missing, counters.Retries, counters.Recovered, counters.StopAfterIndex,
                uncommitted = Math.Max(0, counters.Queued - counters.Completed - counters.Failed - counters.Missing),
                exportFile = Path.GetFileName(exportFile), items = ordered.Count,
                elapsedMs = sessionClock.ElapsedMilliseconds
            };
            File.WriteAllText(Path.Combine(outputDir, "scan-summary.json"), JsonSerializer.Serialize(summary, JsonDefaults.Write));
        }
        catch (Exception error) when (ScanCheckpoint.StorageError(error))
        {
            scanLog.WriteEvent("SUMMARY_WRITE_FAILED", $"error={error.GetType().Name}");
        }
#if SCANNER_201_OBSERVE
        runtimeState.Observe201?.SafeExportToDirectory(
            outputDir,
            outcome.Status,
            terminationCode,
            partial,
            counters.Visited,
            counters.Queued,
            counters.Completed,
            counters.Failed,
            counters.Filtered,
            sessionClock.ElapsedMilliseconds);
        runtimeState.NavObserve201?.ExportToDirectory(
            outputDir,
            outcome.Status,
            terminationCode,
            partial,
            counters.Visited,
            counters.Queued,
            counters.Completed,
            counters.Failed,
            counters.Filtered,
            sessionClock.ElapsedMilliseconds);
#endif
#if SCANNER_202_OBSERVE
        runtimeState.NavObserve202?.ExportToDirectory(outputDir, outcome.Status, sessionClock.ElapsedMilliseconds);
#endif
        var terminalSnapshot = new ScanTerminalSnapshot(
            outputDir,
            exportFile,
            ordered.Count,
            counters.Visited,
            counters.Queued,
            counters.Completed,
            counters.Failed,
            partial,
            terminationCode, counters.TraversalComplete);

        if (pendingException is not null && !canceled)
        {
            pendingException = new ScanSessionDiagnosticException(pendingException, sessionDiagnostics, terminalSnapshot);

            ExceptionDispatchInfo.Capture(pendingException).Throw();
        }

        if (ocrException is not null && !canceled)
        {
            throw new ScanSessionDiagnosticException(new ScannerFailureException(
                "ocr_worker_failed",
                "OCR 识别进程失败",
                "后台 OCR 工作线程发生异常。",
                "请重新扫描；如果持续发生，请打开日志并提供诊断信息。",
                innerException: ocrException), sessionDiagnostics, terminalSnapshot);
        }

        Report(progress, counters, outcome.Message(ordered.Count, counters.Failed));
        return new ScanSessionResult
        {
            Outcome = outcome,
            OutputDirectory = outputDir,
            ExportFile = exportFile,
            Items = ordered,
            Visited = counters.Visited,
            Queued = counters.Queued,
            Completed = counters.Completed,
            Failed = counters.Failed,
            Partial = partial,
            TerminationCode = terminationCode,
            Diagnostics = sessionDiagnostics
        };
    }

    public async Task<EdgeScrollProbeResult> ProbeNativeEdgeScrollAsync(
        ScanOptions options,
        int runs,
        CancellationToken token)
    {
        using var inputReservation = ReserveInput();
        runs = Math.Clamp(runs, 1, 100);
        var profile = _profiles.ResolveRequired(options.ProfileName);
        var outputDir = AppPaths.CreateScanDirectory();
        using var scanLog = new ScanLog(Path.Combine(outputDir, "scan.log"));
        using var window = GameWindow.Find(options.ProcessName);
        if (options.BringToFront)
        {
            window.BringToFront();
        }

        await window.CalibrateAsync(token);
        window.ConfigureCaptureMode(options.CaptureMode, scanLog.Write);
        using var inventoryRecognizer = new PaddleOcrRecognizer(AppPaths.ModelFile, AppPaths.CharacterDictFile, 1);
        var progress = new Progress<ScanProgress>(_ => { });
        var counters = new Counters();
        var preflight = await PrepareBackpackAsync(
            window,
            profile,
            inventoryRecognizer,
            "edge-scroll-probe",
            progress,
            counters,
            scanLog,
            token);
        var warehousePolicy = (profile.VisualProbes ?? new VisualProbeOptions()).WarehousePreflight ?? new WarehousePreflightPolicy();
        var contextGuard = new WarehouseContextGuard(
            window,
            preflight.MonitorPlan,
            warehousePolicy,
            inventoryRecognizer,
            scanLog);
        window.ConfigureInputGuard(contextGuard.EnsureHealthy, contextGuard.Invalidate);
        window.LeftClick(window.ToScreenPoint(profile.Point("driveDiscTab")));
        await Task.Delay(profile.ClickDelayMs, token);

        var offset = profile.Point("driveDiscOffset");
        var step = profile.Point("driveDiscStep");
        var columns = Math.Max(1, profile.VisibleColumns);
        var visibleRows = Math.Max(1, profile.VisibleRows);
        var totalRows = preflight.InventoryCount is > 0
            ? Math.Max(1, (int)Math.Ceiling(preflight.InventoryCount.Value / (double)columns))
            : (int?)null;
        var maxVisibleTop = totalRows.HasValue
            ? Math.Max(1, totalRows.Value - visibleRows + 1)
            : int.MaxValue;
        var listGridRect = ProfileRectangleOrFallback(
            window,
            profile,
            "listGridRect",
            BuildListGridFallback(window, profile, visibleRows, columns));
        var rowSignatureRects = BuildVisualRowSignatureRects(listGridRect, visibleRows);
        var changedRuns = 0;
        var bottomRuns = 0;
        var failedRuns = 0;
        scanLog.WriteEvent(
            "EDGE_CLICK_PROBE_START",
            $"runs={runs}, inventoryCount={preflight.InventoryCount?.ToString() ?? "unknown"}, totalRows={totalRows?.ToString() ?? "unknown"}, visibleRows={visibleRows}, columns={columns}, captureMode={window.ActiveCaptureMode}, client={window.ClientScreenRect.Width}x{window.ClientScreenRect.Height}, dpi={window.Dpi}");

        for (var run = 1; run <= runs; run++)
        {
            token.ThrowIfCancellationRequested();
            await ResetListToTopAsync(window, profile, progress, counters, scanLog, token);
            await WaitForListStableAsync(window, profile, listGridRect, scanLog, token);
            var armClientPoint = new PointF(
                offset.X + step.X * columns,
                offset.Y + step.Y * 3);
            var armPoint = window.ToScreenPoint(armClientPoint);
            window.MoveCursor(armPoint);
            window.LeftClickCurrent();
            await Task.Delay(Math.Max(80, profile.ClickDelayMs), token);
            await WaitForListStableAsync(window, profile, listGridRect, scanLog, token);
            scanLog.WriteEvent(
                "EDGE_CLICK_PROBE_ARM",
                $"run={run}/{runs}, visualRow=3, column={columns}, point={armPoint}, reason=match_scan_pre_advance_selection");
            var result = await AdvanceNativeEdgeClickAsync(
                window,
                profile,
                listGridRect,
                rowSignatureRects,
                offset,
                step,
                visibleTopLogicalRow: 1,
                maxVisibleTop,
                preflight.InventoryCount ?? 0,
                scannedRows: 0,
                scanLog,
                token);
            var decision = NativeEdgeClickPolicy.ResolveSettle(result);
            if (decision == NativeEdgeClickDecision.AdvanceAssumedOne)
            {
                changedRuns++;
            }
            else if (decision == NativeEdgeClickDecision.HashFallback && totalRows is <= 4)
            {
                bottomRuns++;
            }
            else
            {
                failedRuns++;
            }

            scanLog.WriteEvent(
                "EDGE_CLICK_PROBE_RESULT",
                $"run={run}/{runs}, decision={decision}, settled={result.Settled}, changed={result.Changed}, movementDistance={result.MovementDistance}, stableFrames={result.StableFrames}, samples={result.Samples}, elapsedMs={result.ElapsedMilliseconds:F1}, expectedMovement={totalRows is > 4}, reason={result.Reason}");
        }

        var probeResult = new EdgeScrollProbeResult
        {
            Success = failedRuns == 0 && changedRuns + bottomRuns == runs,
            OutputDirectory = outputDir,
            RequestedRuns = runs,
            ChangedRuns = changedRuns,
            BottomRuns = bottomRuns,
            FailedRuns = failedRuns,
            InventoryCount = preflight.InventoryCount,
            ClientWidth = window.ClientScreenRect.Width,
            ClientHeight = window.ClientScreenRect.Height,
            Dpi = window.Dpi,
            CaptureMode = window.ActiveCaptureMode.ToString()
        };
        scanLog.WriteEvent(
            "EDGE_CLICK_PROBE_DONE",
            $"success={probeResult.Success}, runs={runs}, changed={changedRuns}, bottom={bottomRuns}, failed={failedRuns}");
        return probeResult;
    }

    private async Task<VisualPreflightResult> PrepareBackpackAsync(
        GameWindow window, ScanProfile profile, PaddleOcrRecognizer inventoryRecognizer,
        string visualProfileId, IProgress<ScanProgress> progress, Counters counters, ScanLog scanLog, CancellationToken token,
        bool allowUnknown = false, bool maskCount = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (window.IsForeground && window.GeometryMatches)
            {
                var result = await ObserveWarehouseAsync(window, profile, inventoryRecognizer, visualProfileId,
                    progress, counters, scanLog, token, allowUnknown, maskCount);
                if (result is { } ready && window.IsForeground && window.GeometryMatches) return ready;
            }
            if (attempt >= 2) throw new ScannerFailureException("warehouse_context_lost", "游戏窗口不稳定",
                "未能确认游戏窗口位置。", "请切回游戏并保持窗口位置不变。");
            var previous = window.ClientScreenRect;
            await window.CalibrateAsync(token);
            var rebuild = GameWindow.NeedsCaptureRebuild(previous, window.ClientScreenRect, window.ActiveCaptureMode);
            if (rebuild) window.ConfigureCaptureMode(CaptureMode.Dxgi, scanLog.Write);
            scanLog.WriteEvent("WINDOW_RECALIBRATED",
                $"client={window.ClientScreenRect}, dpi={window.Dpi}, rebuilt={rebuild}, capture={window.ActiveCaptureMode}");
        }
    }

    private async Task<VisualPreflightResult?> ObserveWarehouseAsync(
        GameWindow window,
        ScanProfile profile,
        PaddleOcrRecognizer inventoryRecognizer,
        string visualProfileId,
        IProgress<ScanProgress> progress,
        Counters counters,
        ScanLog scanLog,
        CancellationToken token, bool allowUnknown, bool maskCount)
    {
        Report(progress, counters, "等待背包驱动盘界面。");
        var visualOptions = profile.VisualProbes ?? new VisualProbeOptions();
        var warehousePolicy = visualOptions.WarehousePreflight ?? new WarehousePreflightPolicy();
        var aspectRatio = window.ClientScreenRect.Height <= 0
            ? 0
            : window.ClientScreenRect.Width / (double)window.ClientScreenRect.Height;
        if (Math.Abs(aspectRatio - (16d / 9d)) > 0.03)
        {
            throw VisualPreflightException.Create(
                "unsupported_display_layout",
                "游戏客户区不是受支持的 16:9 布局，本次没有继续点击或滚动。",
                default,
                headerDetected: false,
                headerScore: 0,
                gridStructureScore: 0,
                layoutScore: 0,
                inventoryCountDetected: false,
                countConsensusFrames: 0,
                stableFrames: 0,
                warehousePolicy.RequiredStableFrames,
                window,
                visualProfileId);
        }

        var headerRect = window.ToScreenRectangle(profile.Rectangle("inventoryCount"));
        var listGridRect = ProfileRectangleOrFallback(
            window,
            profile,
            "listGridRect",
            BuildListGridFallback(window, profile, Math.Max(1, profile.VisibleRows), Math.Max(1, profile.VisibleColumns)));
        var detailPanelRect = window.ToScreenRectangle(profile.Rectangle("detailPanel"));
        var headerSearch = Rectangle.Inflate(headerRect, headerRect.Width / 16, headerRect.Height / 3);
        var probeBounds = Rectangle.Union(Rectangle.Union(headerSearch, listGridRect), detailPanelRect);
        probeBounds = Rectangle.Intersect(window.ClientScreenRect, probeBounds);
        var driveDiscOffset = window.ToScreenPoint(profile.Point("driveDiscOffset"));
        var driveDiscStepNormalized = profile.Point("driveDiscStep");
        var driveDiscStep = window.ToClientSize(new SizeF(driveDiscStepNormalized.X, driveDiscStepNormalized.Y));
        var requiredStableFrames = Math.Max(1, warehousePolicy.RequiredStableFrames);
        var poll = TimeSpan.FromMilliseconds(Math.Clamp(warehousePolicy.PollMilliseconds, 100, 1000));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Max(1, profile.WaitForBackpackSeconds));
        var recovery = BuildRecovery(window, profile, probeBounds);
        var generation = window.CaptureGeneration;
        var gate = new VisualPreflightGate(requiredStableFrames);
        var emptyFrames = 0;
        var lastHealth = new CaptureHealthResult(false, 0, 0, 0, 100, 0, 0);
        var lastHeader = new WarehouseHeaderProbeResult(false, 0, 4, 0, null, null, false, string.Empty);
        var lastStructure = new WarehouseStructureProbeResult(0, 0, 0, 0, 0, 0, 0);

        while (DateTime.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();
            if (!window.IsForeground || !window.GeometryMatches) return null;
            using var frame = window.Capture(probeBounds);
            if (generation != window.CaptureGeneration) return null;
            lastHealth = WarehousePreflightEvaluator.EvaluateCaptureHealth(frame);
            var localHeaderRect = ToLocalRectangle(headerRect, probeBounds, frame.Size);
            var localListGridRect = ToLocalRectangle(listGridRect, probeBounds, frame.Size);
            var localDetailPanelRect = ToLocalRectangle(detailPanelRect, probeBounds, frame.Size);
            lastHeader = lastHealth.Passed
                ? ReadWarehouseHeader(frame, localHeaderRect, inventoryRecognizer, warehousePolicy, scanLog)
                : new WarehouseHeaderProbeResult(false, 0, 4, 0, null, null, false, string.Empty);
            lastStructure = lastHealth.Passed
                ? WarehousePreflightEvaluator.EvaluateStructure(
                    frame,
                    localListGridRect,
                    localDetailPanelRect,
                    new Point(driveDiscOffset.X - probeBounds.Left, driveDiscOffset.Y - probeBounds.Top),
                    driveDiscStep)
                : new WarehouseStructureProbeResult(0, 0, 0, 0, 0, 0, 0);
            var emptyCandidate = allowUnknown && !maskCount && lastHealth.Passed && lastHeader.HeaderDetected
                && lastHeader.TitleEditDistance == 0 && lastHeader.InventoryCount == 0
                && lastHeader.Confidence >= warehousePolicy.ExactTitleMinimumConfidence;
            if (emptyCandidate)
            {
                using var emptyGrid = frame.Clone(localListGridRect, frame.PixelFormat);
                emptyCandidate = ReadVisiblePrefix(emptyGrid, window.ClientScreenRect, listGridRect, profile, 1) == 0
                    && !CaptureScrollbarThumbProbe(window, profile).Found;
                if (emptyCandidate && ++emptyFrames >= 3 && generation == window.CaptureGeneration)
                {
                    scanLog.WriteEvent("EMPTY_GRID_CONFIRMED", $"samples={emptyFrames}");
                    return new VisualPreflightResult(new ChromaticProbeResult(false, 0, 0, 0, 0, 0, 0, 0, 0,
                        Color.Empty, VisualTransformClass.Unknown, 0, 0), true, lastHeader.HeaderScore,
                        lastStructure.GridStructureScore, lastStructure.LayoutScore, 0, lastHeader.InventoryCapacity,
                        emptyFrames, CreateWarehouseMonitorPlan(window, profile));
                }
                if (emptyCandidate) { await Task.Delay(poll, token); continue; }
            }
            emptyFrames = 0;
            var gridPassed = lastStructure.GridStructureScore >= warehousePolicy.GridMinimumScore;
            var layoutPassed = lastStructure.LayoutScore >= warehousePolicy.LayoutMinimumScore;
            var pageConfirmed = lastHealth.Passed && recovery.CheckPage(frame, localHeaderRect, ref lastHeader,
                lastStructure, warehousePolicy, inventoryRecognizer, scanLog.Write);
            var accepted = gate.Observe(lastHealth.Passed, pageConfirmed, gridPassed, layoutPassed);
            if (pageConfirmed && !lastHeader.HeaderDetected)
                scanLog.WriteEvent("WAREHOUSE_DETAIL_CONFIRMED", "source=disc_name_slot_level_main_stat");
            scanLog.WriteEvent(
                "VISUAL_PREFLIGHT",
                $"captureHealthy={lastHealth.Passed}, captureScore={lastHealth.Score}, meanLuma={lastHealth.MeanLuminance}, lumaStdDev={lastHealth.LuminanceStandardDeviation}, darkPct={lastHealth.DarkPixelPercent}, brightPct={lastHealth.BrightPixelPercent}, edgeDensityPermille={lastHealth.EdgeDensityPermille}, headerDetected={lastHeader.HeaderDetected}, headerScore={lastHeader.HeaderScore}, titleEditDistance={lastHeader.TitleEditDistance}, headerConfidence={lastHeader.Confidence:F3}, normalizedRetry={lastHeader.UsedNormalizedImage}, inventoryCountDetected={lastHeader.InventoryCountDetected}, gridCells={lastStructure.RecognizedGridCells}/6, gridStructureScore={lastStructure.GridStructureScore}, gridEdgeDensityPermille={lastStructure.GridEdgeDensityPermille}, layoutScore={lastStructure.LayoutScore}, layoutEdgeDensityPermille={lastStructure.LayoutEdgeDensityPermille}, verticalLineScore={lastStructure.VerticalLineScore}, horizontalLineScore={lastStructure.HorizontalLineScore}, stableFrames={gate.StableFrames}/{requiredStableFrames}, capture={window.ActiveCaptureMode}");

            if (accepted)
            {
                scanLog.Write($"Warehouse page confirmed without input. headerScore={lastHeader.HeaderScore}, gridStructureScore={lastStructure.GridStructureScore}, layoutScore={lastStructure.LayoutScore}.");
                var monitorPlan = CreateWarehouseMonitorPlan(window, profile);
                var consensus = await ReadInventoryCountConsensusAsync(
                    window,
                    monitorPlan,
                    inventoryRecognizer,
                    warehousePolicy,
                    scanLog,
                    token, maskCount);
                if (!window.IsForeground || !window.GeometryMatches || generation != window.CaptureGeneration) return null;
                if (consensus.InventoryCount == 0)
                {
                    if (!allowUnknown) throw InventoryCountOcrFailure("无法核实仓库数量。");
                    // Do not infer an empty inventory from a zero OCR vote alone.
                    consensus = consensus with { InventoryCount = null, PageStable = true };
                }
                if (!consensus.InventoryCount.HasValue && (!allowUnknown || !consensus.PageStable))
                {
                    throw InventoryCountOcrFailure(
                        "已确认驱动盘仓库，但仓库数量未能在独立画面中形成一致结果；本次没有继续点击或滚动。",
                        ScanDiagnosticDetails.Preflight(
                            "inventory_count_ocr_failed",
                            "unknown",
                            anchorScore: 0,
                            lastStructure.GridStructureScore,
                            lastHeader.HeaderDetected,
                            lastHeader.HeaderScore,
                            lastStructure.GridStructureScore,
                            lastStructure.LayoutScore,
                            inventoryCountDetected: false,
                            consensus.ConsensusFrames,
                            hueDelta: 0,
                            saturationDeltaPct: 0,
                            valueDeltaPct: 0,
                            gate.StableFrames,
                            requiredStableFrames,
                            window.ClientScreenRect.Width,
                            window.ClientScreenRect.Height,
                            window.Dpi,
                            window.ActiveCaptureMode,
                            visualProfileId));
                }

                if (!consensus.InventoryCount.HasValue)
                {
                    scanLog.WriteEvent("INVENTORY_COUNT_UNKNOWN", $"verifiedPage=True, simulated={maskCount}");
                    Report(progress, counters, "暂时读不到总数，将逐行扫描并核对列表末尾。");
                }

                var backpackPolicy = visualOptions.BackpackReady ?? new ChromaticProbePolicy();
                var center = window.ToScreenPoint(profile.Point("dismantleButton"));
                var radiusX = Math.Max(4, (int)Math.Round(backpackPolicy.Radius * window.ClientScreenRect.Width / (double)profile.StandardScreen[0]));
                var radiusY = Math.Max(4, (int)Math.Round(backpackPolicy.Radius * window.ClientScreenRect.Height / (double)profile.StandardScreen[1]));
                var anchorRect = Rectangle.Intersect(
                    window.ClientScreenRect,
                    Rectangle.FromLTRB(center.X - radiusX, center.Y - radiusY, center.X + radiusX + 1, center.Y + radiusY + 1));
                using var anchorImage = window.Capture(anchorRect);
                var anchor = VisualProbeEvaluator.EvaluateChromaticAnchor(anchorImage, profile.Color("dismantleButton"), backpackPolicy);
                scanLog.Write($"Post-confirmation color diagnostic. passed={anchor.Passed}, score={anchor.Score}, transform={VisualProbeEvaluator.TransformClassName(anchor.TransformClass)}. This result does not affect warehouse readiness.");
                return new VisualPreflightResult(
                    anchor,
                    lastHeader.HeaderDetected,
                    lastHeader.HeaderScore,
                    lastStructure.GridStructureScore,
                    lastStructure.LayoutScore,
                    consensus.InventoryCount,
                    consensus.InventoryCapacity,
                    consensus.ConsensusFrames,
                    monitorPlan);
            }

            await Task.Delay(poll, token);
        }

        var structuralEvidence = lastStructure.GridStructureScore >= warehousePolicy.GridMinimumScore
            || lastStructure.LayoutScore >= warehousePolicy.LayoutMinimumScore;
        var partialWarehouseEvidence = lastHeader.HeaderDetected || structuralEvidence;
        var reason = !lastHealth.Passed
            ? "capture_unavailable"
            : partialWarehouseEvidence
                ? "inventory_screen_unreadable"
                : "inventory_screen_not_detected";
        scanLog.Write($"Visual preflight failed. reason={reason}, captureScore={lastHealth.Score}, headerScore={lastHeader.HeaderScore}, gridStructureScore={lastStructure.GridStructureScore}, layoutScore={lastStructure.LayoutScore}, stableFrames={gate.StableFrames}/{requiredStableFrames}.");
        throw VisualPreflightException.Create(
            reason,
            "未能安全确认驱动盘仓库界面。请保持游戏可见并确认仓库布局正常；本次没有继续点击或滚动。",
            default,
            lastHeader.HeaderDetected,
            lastHeader.HeaderScore,
            lastStructure.GridStructureScore,
            lastStructure.LayoutScore,
            lastHeader.InventoryCountDetected,
            countConsensusFrames: 0,
            gate.StableFrames,
            requiredStableFrames,
            window,
            visualProfileId);
    }

    private static async Task ResetListToTopAsync(
        GameWindow window,
        ScanProfile profile,
        IProgress<ScanProgress> progress,
        Counters counters,
        ScanLog scanLog,
        CancellationToken token,
        bool verifyAnchorStart = false,
        int? inventoryCount = null, ViewportContinuity? continuity = null)
    {
        Report(progress, counters, "正在将驱动盘列表拉到最上方。");
        if (verifyAnchorStart && inventoryCount is > 0 && inventoryCount <= profile.VisibleRows * profile.VisibleColumns)
        {
            scanLog.WriteEvent("RESET_TOP_CONFIRMED", "reason=single_viewport_inventory, wheelTicks=0");
            return;
        }
        var scrollTop = window.ToScreenPoint(profile.Point("scrollBarTop"));
        var scrollBottom = window.ToScreenPoint(profile.Point("scrollBarBottom"));
        var wheelPoint = window.ToScreenPoint(profile.Point("listWheelArea"));
        var expectedColor = profile.Color("scrollBar");
        var maximumWheelTicks = Math.Min(
            Math.Max(0, profile.ResetToTopWheelTicks),
            ScrollTopResetCoordinator.MaximumWheelTicks);
        window.MoveCursor(wheelPoint);
        var resetDelay = Math.Clamp(profile.ResetToTopWheelDelayMs, 20, 80);
        var fallbackResetAction = "not_run";
        var lastResetThumb = default(ScrollbarThumbProbe);
        var resetAttempt = 1;

        void Trace(ScrollTopResetTrace trace)
        {
            switch (trace.Kind)
            {
                case ScrollTopResetTraceKind.Probe:
                    scanLog.WriteEvent(
                        "RESET_TOP_COLOR_PROBE",
                        $"phase={trace.Phase}, batch={trace.Batch}, sample={trace.Sample}/{ScrollTopResetCoordinator.ProbeSampleCount}, tick={trace.WheelTicks}/{maximumWheelTicks}, actual={ColorText(trace.ActualColor)}, expected={ColorText(trace.ExpectedColor)}, delta=({Math.Abs(trace.ActualColor.R - trace.ExpectedColor.R)},{Math.Abs(trace.ActualColor.G - trace.ExpectedColor.G)},{Math.Abs(trace.ActualColor.B - trace.ExpectedColor.B)}), tolerance={trace.Tolerance}, matched={trace.Matched}, matchReason={trace.MatchReason}, stableMatches={trace.StableMatches}/{ScrollTopResetCoordinator.RequiredStableMatches}, thumbFound={lastResetThumb.Found}, thumbX={lastResetThumb.CenterX}, thumb={lastResetThumb.StartY}-{lastResetThumb.EndY}, elapsedMs={trace.ElapsedMilliseconds}");
                    break;
                case ScrollTopResetTraceKind.Wheel:
                    scanLog.WriteEvent(
                        "RESET_WHEEL",
                        $"batch={trace.Batch}, tick={trace.WheelTicks}/{maximumWheelTicks}, delta=120, cursor={wheelPoint}, elapsedMs={trace.ElapsedMilliseconds}");
                    break;
                case ScrollTopResetTraceKind.Settle:
                    scanLog.WriteEvent(
                        "RESET_TOP_SETTLE",
                        $"phase={trace.Phase}, batch={trace.Batch}, tick={trace.WheelTicks}/{maximumWheelTicks}, delayMs={trace.DelayMilliseconds}, elapsedMs={trace.ElapsedMilliseconds}");
                    break;
                case ScrollTopResetTraceKind.Click:
                    if (fallbackResetAction.StartsWith("thumb_drag", StringComparison.Ordinal))
                    {
                        scanLog.WriteEvent(
                            "RESET_TOP_THUMB_DRAG",
                            $"{fallbackResetAction}, attempt={trace.TopClicks}, tick={trace.WheelTicks}/{maximumWheelTicks}, elapsedMs={trace.ElapsedMilliseconds}");
                    }
                    else
                    {
                        scanLog.WriteEvent(
                            "RESET_TOP_CLICK",
                            $"point={scrollTop}, click={trace.TopClicks}, tick={trace.WheelTicks}/{maximumWheelTicks}, action={fallbackResetAction}, elapsedMs={trace.ElapsedMilliseconds}");
                    }
                    break;
                case ScrollTopResetTraceKind.Confirmed:
                    scanLog.WriteEvent(
                        verifyAnchorStart ? "RESET_TOP_COARSE_CONFIRMED" : "RESET_TOP_CONFIRMED",
                        $"phase={trace.Phase}, batch={trace.Batch}, tick={trace.WheelTicks}/{maximumWheelTicks}, clicks={trace.TopClicks}, actual={ColorText(trace.ActualColor)}, expected={ColorText(trace.ExpectedColor)}, stableMatches={trace.StableMatches}/{ScrollTopResetCoordinator.RequiredStableMatches}, elapsedMs={trace.ElapsedMilliseconds}");
                    break;
                case ScrollTopResetTraceKind.Failed:
                    scanLog.WriteEvent(
                        verifyAnchorStart && resetAttempt == 1 ? "RESET_TOP_ATTEMPT_FAILED" : "RESET_TOP_FAILED",
                        $"reason=scroll_top_color_unconfirmed, phase={trace.Phase}, batch={trace.Batch}, tick={trace.WheelTicks}/{maximumWheelTicks}, clicks={trace.TopClicks}, actual={ColorText(trace.ActualColor)}, expected={ColorText(trace.ExpectedColor)}, tolerance={trace.Tolerance}, elapsedMs={trace.ElapsedMilliseconds}");
                    break;
            }
        }

        // Bounded track clicks above the thumb replace coarse thumb drags for deep
        // inventories; the coordinator and anchor verification still confirm the top.
        if (verifyAnchorStart && (!inventoryCount.HasValue || inventoryCount > profile.VisibleRows * profile.VisibleColumns))
        {
            var trackGeneration = window.CaptureGeneration;
            var stalledTrackClicks = 0;
            for (int click = 0; click < ScrollbarTrackResetPolicy.MaxTrackClicks; click++)
            {
                token.ThrowIfCancellationRequested();
                var before = CaptureScrollbarThumbProbe(window, profile);
                if (trackGeneration != window.CaptureGeneration || !before.Found
                    || before.StartY <= scrollTop.Y + 1
                    || ScrollbarTrackResetPolicy.NeedsNearTopWheel(before.Found, before.StartY, scrollTop.Y))
                    break;
                if (!ScrollbarTrackResetPolicy.CanClickTrackAboveThumb(
                        before.Found, before.StartY, before.EndY, scrollTop.Y, scrollBottom.Y))
                    break;
                window.LeftClick(scrollTop, durationMs: ScrollbarTrackResetPolicy.TrackClickDurationMs);
                await Task.Delay(ScrollbarTrackResetPolicy.TrackClickSettleMs, token);
                var after = CaptureScrollbarThumbProbe(window, profile);
                var trackProgress = ScrollbarTrackResetPolicy.EvaluateTrackClickProgress(
                    before.StartY, after.Found, after.StartY, trackGeneration == window.CaptureGeneration,
                    scrollTop.Y, ref stalledTrackClicks);
                scanLog.WriteEvent(
                    "RESET_TOP_TRACK_CLICK",
                    $"click={click + 1}/{ScrollbarTrackResetPolicy.MaxTrackClicks}, before={before.StartY}, after={(after.Found ? after.StartY.ToString() : "none")}, progress={trackProgress}, stalled={stalledTrackClicks}, sameGeneration={trackGeneration == window.CaptureGeneration}");
                if (trackProgress is ScrollbarTrackClickProgress.Abort or ScrollbarTrackClickProgress.Stalled
                    or ScrollbarTrackClickProgress.ReachedNearTop)
                    break;
            }

            window.MoveCursor(wheelPoint);
            var nearTopInitial = CaptureScrollbarThumbProbe(window, profile);
            var lastNearTopStart = nearTopInitial.Found ? nearTopInitial.StartY : -1;
            for (int tick = 1; tick <= ScrollbarTrackResetPolicy.MaxNearTopWheelTicks; tick++)
            {
                token.ThrowIfCancellationRequested();
                if (trackGeneration != window.CaptureGeneration) break;
                var beforeWheel = tick == 1 ? nearTopInitial : CaptureScrollbarThumbProbe(window, profile);
                if (trackGeneration != window.CaptureGeneration) break;
                if (!ScrollbarTrackResetPolicy.NeedsNearTopWheel(beforeWheel.Found, beforeWheel.StartY, scrollTop.Y))
                    break;
                window.MouseWheel(120);
                await Task.Delay(ScrollbarTrackResetPolicy.NearTopWheelDelayMs, token);
                if (tick % ScrollbarTrackResetPolicy.NearTopCheckStride != 0
                    && tick < ScrollbarTrackResetPolicy.MaxNearTopWheelTicks)
                    continue;
                var afterWheel = CaptureScrollbarThumbProbe(window, profile);
                if (trackGeneration != window.CaptureGeneration || !afterWheel.Found
                    || afterWheel.StartY > beforeWheel.StartY
                    || (lastNearTopStart >= 0 && afterWheel.StartY >= lastNearTopStart))
                    break;
                lastNearTopStart = afterWheel.StartY;
                scanLog.WriteEvent(
                    "RESET_TOP_NEAR_TOP_WHEEL",
                    $"tick={tick}/{ScrollbarTrackResetPolicy.MaxNearTopWheelTicks}, before={beforeWheel.StartY}, after={afterWheel.StartY}, delayMs={ScrollbarTrackResetPolicy.NearTopWheelDelayMs}");
                if (afterWheel.StartY <= scrollTop.Y + 1) break;
            }
        }
        ScrollTopResetResult result = default;
        var resetEpoch = window.CaptureGeneration;
        var lastResetThumbSequence = -1L;
        var lastResetThumbFresh = true;
        for (; resetAttempt <= (verifyAnchorStart ? 2 : 1); resetAttempt++)
        {
            window.MoveCursor(wheelPoint);
            var attemptDelay = resetAttempt > 1 ? Math.Max(resetDelay, 300) : resetDelay;
            if (resetAttempt > 1) scanLog.WriteEvent("RESET_TOP_BOUNDED_RETRY", $"attempt={resetAttempt}/2, previousTicks={result.WheelTicks}, totalTickLimit={maximumWheelTicks * 2}, wheelDelayMs={attemptDelay}");
            result = await ScrollTopResetCoordinator.RunAsync(
                maximumWheelTicks,
                attemptDelay,
                profile.ClickDelayMs,
                expectedColor,
                profile.ColorTolerance,
                () =>
                {
                    lastResetThumb = CaptureScrollbarThumbProbe(window, profile);
                    if (resetEpoch != window.CaptureGeneration)
                    {
                        resetEpoch = window.CaptureGeneration;
                        lastResetThumbSequence = -1;
                        lastResetThumbFresh = false;
                        return Color.Empty;
                    }
                    lastResetThumbFresh = FrameFreshness.IsDistinctNewFrame(lastResetThumb.IsNewFrame, lastResetThumb.FrameSequence, lastResetThumbSequence);
                    if (lastResetThumbFresh)
                    {
                        lastResetThumbSequence = lastResetThumb.FrameSequence;
                    }

                    return window.GetPixel(scrollTop);
                },
                () => window.MouseWheel(120),
                () =>
                {
                    var cbGen = window.CaptureGeneration;
                    var thumb = CaptureScrollbarThumbProbe(window, profile);
                    if (window.CaptureGeneration != cbGen)
                    {
                        fallbackResetAction = "aborted_generation_changed";
                        return;
                    }
                    if (ScrollbarTrackResetPolicy.CanClickTrackAboveThumb(
                            thumb.Found, thumb.StartY, thumb.EndY, scrollTop.Y, scrollBottom.Y))
                    {
                        fallbackResetAction = $"track_click, thumb={thumb.StartY}-{thumb.EndY}";
                        window.LeftClick(scrollTop, durationMs: ScrollbarTrackResetPolicy.TrackClickDurationMs);
                    }
                    else if (thumb.Found)
                    {
                        fallbackResetAction = "near_top_slow_wheel";
                        window.MoveCursor(wheelPoint);
                        for (int tick = 0; tick < 2; tick++)
                        {
                            token.ThrowIfCancellationRequested();
                            if (window.CaptureGeneration != cbGen) break;
                            window.MouseWheel(120);
                            if (tick == 0) Thread.Sleep(ScrollbarTrackResetPolicy.NearTopWheelDelayMs);
                        }
                    }
                    else
                    {
                        fallbackResetAction = "track_click_no_thumb";
                        window.LeftClick(scrollTop, durationMs: 30);
                    }

                    window.MoveCursor(wheelPoint);
                },
                Trace,
                token,
                captureTopPosition: () =>
                    lastResetThumb.Found
                    && (!verifyAnchorStart || Math.Abs(lastResetThumb.StartY - scrollTop.Y) <= 1)
                    && ScrollbarTopResetPlanner.IsAtTop(
                        scrollTop.Y,
                        scrollBottom.Y,
                        lastResetThumb.StartY,
                        lastResetThumb.EndY),
                isLastSampleFresh: () => lastResetThumbFresh);
            if (result.Confirmed && verifyAnchorStart && !await ConfirmTopWithSelectionAnchorAsync(window, profile, scanLog, token, continuity))
                result = result with { Confirmed = false };
            if (result.Confirmed) break;
        }
        if (!result.Confirmed)
        {
            throw NavigationFailure(
                "驱动盘列表顶部颜色探针在有界滚轮和顶部点击后仍未确认。为避免继续上滑或从错误位置扫描，本次已停止。",
                new Dictionary<string, object?>
                {
                    ["phase"] = "reset_to_top",
                    ["acceptGateReason"] = "scroll_top_color_unconfirmed",
                    ["wheelTicks"] = result.WheelTicks,
                    ["topClicks"] = result.TopClicks,
                    ["fallbackResetAction"] = fallbackResetAction,
                    ["probeSamples"] = result.ProbeSamples,
                    ["actualColor"] = ColorText(result.LastActualColor),
                    ["expectedColor"] = ColorText(expectedColor),
                    ["colorTolerance"] = profile.ColorTolerance,
                    ["elapsedMs"] = result.ElapsedMilliseconds
                });
        }

        scanLog.Write($"Reset confirmed the scrollbar thumb at the top via {result.Phase}; wheelTicks={result.WheelTicks}, clicks={result.TopClicks}, elapsedMs={result.ElapsedMilliseconds}.");
    }

    private static async Task ProduceCapturesAsync(
        GameWindow window,
        ScanProfile profile,
        BlockingCollection<DiscCapture> queue,
        ScanOptions options,
        ScanRuntimeState runtimeState,
        Counters counters,
        IProgress<ScanProgress> progress,
        ScanLog scanLog,
        int? inventoryCount,
        ScanTraversalMode traversalMode,
        CancellationToken token)
    {
        if (traversalMode == ScanTraversalMode.OverlapSignaturePage)
        {
            if (inventoryCount is null && (runtimeState.Positions is null || !runtimeState.Anchor.Verify))
                throw InventoryCountOcrFailure("未识别到数量，无法在当前模式确认列表末尾。");
            await ProduceCapturesOverlapSignaturePageAsync(window, profile, queue, options, runtimeState,
                counters, progress, scanLog, inventoryCount, token);
            return;
        }

        if (traversalMode == ScanTraversalMode.SafeBandViewport && inventoryCount is > 0)
        {
            await ProduceCapturesSafeBandViewportAsync(window, profile, queue, options, runtimeState, counters, progress, scanLog, inventoryCount.Value, token);
            return;
        }

        if (traversalMode == ScanTraversalMode.SafeBandViewport)
        {
            scanLog.Write("SafeBandViewport requires an inventory count. Inventory count OCR failed; refusing to fall back to LegacyThirdRow.");
            Report(progress, counters, "仓库数量 OCR 失败，安全带扫描无法计算总行数。");
            throw InventoryCountOcrFailure("仓库数量 OCR 失败，安全带扫描无法计算总行数。请确认数量区域可见后重试。");
        }

        if (traversalMode == ScanTraversalMode.CalibratedPage && inventoryCount is > 0)
        {
            await ProduceCapturesCalibratedPageAsync(window, profile, queue, options, runtimeState, counters, progress, scanLog, inventoryCount.Value, token);
            return;
        }

        if (traversalMode == ScanTraversalMode.CalibratedPage)
        {
            scanLog.Write("CalibratedPage requires an inventory count. Inventory count OCR failed; refusing to fall back to LegacyThirdRow.");
            Report(progress, counters, "仓库数量 OCR 失败，校准翻页无法计算总行数。");
            throw InventoryCountOcrFailure("仓库数量 OCR 失败，校准翻页无法计算总行数。请确认数量区域可见后重试。");
        }

        await ProduceCapturesLegacyThirdRowAsync(window, profile, queue, options, runtimeState, counters, progress, scanLog, inventoryCount, token);
        counters.TraversalComplete = counters.CoversCount(inventoryCount);
    }

    private static async Task ProduceCapturesOverlapSignaturePageAsync(
        GameWindow window,
        ScanProfile profile,
        BlockingCollection<DiscCapture> queue,
        ScanOptions options,
        ScanRuntimeState runtimeState,
        Counters counters,
        IProgress<ScanProgress> progress,
        ScanLog scanLog,
        int? inventoryCount,
        CancellationToken token)
    {
        var offset = profile.Point("driveDiscOffset");
        var step = profile.Point("driveDiscStep");
        var columns = Math.Max(1, profile.VisibleColumns);
        const int visibleRows = 4;
        var inventory = counters.Inventory;
        var verifyEnd = runtimeState.Positions is not null;
        var singlePage = verifyEnd && inventory.Confirmed.HasValue;
        // Until bottom is proven, scan the safe rows only. In particular, never click row 4
        // just because the header predicted it would be the last one.
        var unknown = verifyEnd && !inventory.Confirmed.HasValue;
        var limit = Math.Max(1, profile.VisualProbes.WarehousePreflight.MaximumInventoryCapacity);
        var totalRows = unknown ? (limit + columns - 1) / columns + 1
            : Math.Max(1, (int)Math.Ceiling(inventoryCount!.Value / (double)columns));
        var lastRowColumns = inventoryCount is int known && known % columns != 0 ? known % columns : columns;
        var maxVisibleTop = Math.Max(1, totalRows - visibleRows + 1);
        var panelRect = window.ToScreenRectangle(profile.Rectangle("detailPanel"));
        var panelChangeProbeRect = ProfileRectangleOrFallback(window, profile, "panelChangeProbeRect", panelRect);
        var listGridRect = ProfileRectangleOrFallback(window, profile, "listGridRect", BuildListGridFallback(window, profile, visibleRows, columns));
        var rowSignatureRects = BuildVisualRowSignatureRects(listGridRect, visibleRows);
        var rois = BuildRois(window, profile, panelRect);
        var statOffset = window.ToScreenPoint(profile.Point("statBackgroundOffset"), clientToScreen: false);
        var scannedLogicalRows = new HashSet<int>();
        var pendingRowStartColumns = new Dictionary<int, int>();
        var deferredRowCounts = new Dictionary<int, int>();
        var nativeEdgeClick = options.RowAdvanceMode == RowAdvanceMode.NativeEdgeClick;
        string? lastNativeMiddleRowHash = null;

        Task<RowScanResult> ScanObservedBottomRowAsync(int top)
        {
            var logicalRow = top + 3;
            return ScanVisualRowAsync(window, profile, queue, options, runtimeState, counters, progress, scanLog,
                offset, step, panelRect, rois, statOffset, pass: logicalRow, row: 4,
                isBottom: true, maxColumns: columns, logicalRow: logicalRow, treatBlankAsEnd: true,
                panelChangeProbeRect, token, enforceSafeBand: false, visibleTopLogicalRow: top,
                maxVisibleTop: top, afterScroll: false, postScrollFirstCell: false);
        }

        void RecordEnd()
        {
            scanLog.WriteEvent("INVENTORY_END_OBSERVED",
                $"totalRows={totalRows}, lastRowColumns={lastRowColumns}, count={inventory.Confirmed}, estimate={inventory.Estimate}, corrected={inventory.Corrected}");
            if (inventory.Corrected)
                Report(progress, counters, $"已核对仓库末尾，共 {inventory.Confirmed} 件。");
        }
        if (verifyEnd && !unknown) RecordEnd();
        if (unknown) scanLog.Write($"Traversal: overlap-signature-page. inventoryCount={inventory.Estimate?.ToString() ?? "unknown"}, columns={columns}, end=verified_track_and_anchor");
        else scanLog.Write($"Traversal: overlap-signature-page. inventoryCount={inventoryCount}, totalRows={totalRows}, visibleRows={visibleRows}, columns={columns}, lastRowColumns={lastRowColumns}, maxVisibleTop={maxVisibleTop}, listGrid={listGridRect}, panelProbe={panelChangeProbeRect}, scrollTickDelta={profile.ScrollTickDelta}.");

        var visibleTopLogicalRow = 1;
        var lastScrollChangedViewport = false;
        RowVisualSignature[]? settledRows = null;
        var guardIterations = Math.Max(totalRows * 4, 16);
        bool gridPairs = runtimeState.Continuity?.GridNavigation == true;
#if SCANNER_202_TRIAL
        gridPairs &= Environment.GetEnvironmentVariable("ZZZ_SCANNER_202_DOUBLE") == "1";
#endif
        int stableGridSteps = 0;
        int gridGeneration = window.CaptureGeneration;
        if (runtimeState.Continuity?.GridNavigation == true)
            scanLog.WriteEvent("GRID_MODE", $"pairs={gridPairs}");
        for (var iteration = 1; scannedLogicalRows.Count < totalRows && iteration <= guardIterations; iteration++)
        {
            token.ThrowIfCancellationRequested();
            if (ReachedItemLimit(options.MaxItems, counters.Queued)) return;
            if (unknown && visibleTopLogicalRow >= maxVisibleTop)
                throw NavigationFailure("已达到最大扫描范围，仍未确认列表末尾。");
            var currentRows = settledRows ?? await WaitForListStableAsync(window, profile, listGridRect, scanLog, token, rowSignatureRects);
            settledRows = null;
            if (runtimeState.Continuity is { } continuity)
            {
                if (iteration == 1 && !unknown)
                    continuity.Remember(1, currentRows, default, shortPage: true); // Short inventory with no scrollbar.
                if (!await continuity.CheckAsync(visibleTopLogicalRow, currentRows, "entry", token))
                {
                    currentRows = CaptureRowSignatures(window, rowSignatureRects);
                    if (!await continuity.CheckAsync(visibleTopLogicalRow, currentRows, "reentry", token))
                        throw NavigationFailure("进入下一屏时画面反复变化。");
                }
            }
            else window.SetResumeCheck(() => SameViewport(currentRows, CaptureRowSignatures(window, rowSignatureRects)));
            LogOverlapViewport(scanLog, iteration, visibleTopLogicalRow, maxVisibleTop, totalRows, currentRows);

            var scannedThisViewport = false;
            var resumeHere = false;
            foreach (var candidate in BuildOverlapScanCandidates(visibleTopLogicalRow, maxVisibleTop, totalRows, visibleRows, scannedLogicalRows))
            {
                token.ThrowIfCancellationRequested();
                var logicalRow = candidate.LogicalRow;
                var visualRow = candidate.VisualRow;
                var viewportState = ViewportStateLabel(visibleTopLogicalRow, maxVisibleTop);
                var maxColumns = logicalRow == totalRows ? lastRowColumns : columns;
                var startColumn = pendingRowStartColumns.TryGetValue(logicalRow, out var pendingStartColumn)
                    ? Math.Clamp(pendingStartColumn, 1, maxColumns)
                    : 1;
                scanLog.WriteEvent("OVERLAP_ROW_CANDIDATE", $"iteration={iteration}, logicalRow={logicalRow}, visualRow={visualRow}, visibleTopLogicalRow={visibleTopLogicalRow}, state={viewportState}, rowHash={currentRows[Math.Clamp(visualRow - 1, 0, currentRows.Length - 1)].Hash:X16}, maxColumns={maxColumns}, startColumn={startColumn}");
                Report(progress, counters, unknown ? (inventory.Estimate > counters.Visited
                    ? $"正在扫描第 {logicalRow} 行，预计共 {inventory.Estimate} 件。" : $"正在扫描第 {logicalRow} 行。") :
                    $"重叠签名扫描：逻辑行 {logicalRow}/{totalRows}，视觉第 {visualRow} 行，{viewportState}。");

                var rowFingerprint = nativeEdgeClick && visualRow == 3
                    ? new RowDetailFingerprintBuilder()
                    : null;
                RowScanResult rowResult;
                try
                {
                    rowResult = await ScanVisualRowAsync(
                        window,
                        profile,
                        queue,
                        options,
                        runtimeState,
                        counters,
                        progress,
                        scanLog,
                        offset,
                        step,
                        panelRect,
                        rois,
                        statOffset,
                        logicalRow,
                        visualRow,
                        isBottom: logicalRow == totalRows,
                        maxColumns,
                        logicalRow,
                        treatBlankAsEnd: false,
                        panelChangeProbeRect,
                        token,
                        enforceSafeBand: false,
                        visibleTopLogicalRow: visibleTopLogicalRow,
                        maxVisibleTop: maxVisibleTop,
                        afterScroll: lastScrollChangedViewport,
                        postScrollFirstCell: lastScrollChangedViewport,
                        startColumn: startColumn,
                        rowFingerprint: rowFingerprint);
                }
                catch (PanelCellCaptureException ex) when (
                    options.OverlapConflictMode == OverlapConflictMode.Recover
                    && visualRow > 2
                    && logicalRow < totalRows
                    && deferredRowCounts.GetValueOrDefault(logicalRow) < 2)
                {
                    var resumeColumn = Math.Clamp(ex.Column, 1, maxColumns);
                    pendingRowStartColumns[logicalRow] = resumeColumn;
                    deferredRowCounts[logicalRow] = deferredRowCounts.GetValueOrDefault(logicalRow) + 1;
                    // At the bottom the next viewport may never exist. Retry
                    // once after revalidating this one, then allow normal deferral.
                    resumeHere = unknown && (deferredRowCounts[logicalRow] == 1 ||
                        runtimeState.Continuity?.GridNavigation == true && options.MaxItems > 0 &&
                        options.Rarities.Count == 3 && options.MaxItems <= logicalRow * columns);
                    scannedThisViewport = true;
                    lastScrollChangedViewport = false;
                    scanLog.WriteEvent("OVERLAP_ROW_DEFERRED_AFTER_PANEL_TIMEOUT", $"iteration={iteration}, logicalRow={logicalRow}, visualRow={visualRow}, resumeColumn={resumeColumn}, maxColumns={maxColumns}, deferCount={deferredRowCounts[logicalRow]}, visibleTopLogicalRow={visibleTopLogicalRow}, state={viewportState}, reason={ex.InnerException?.Message ?? ex.Message}, scannedRows={scannedLogicalRows.Count}/{totalRows}");
                    break;
                }

                lastScrollChangedViewport = false;
                if (rowResult == RowScanResult.Stop) return;

                scannedLogicalRows.Add(logicalRow);
                pendingRowStartColumns.Remove(logicalRow);
                deferredRowCounts.Remove(logicalRow);
                scannedThisViewport = true;
                scanLog.WriteEvent("OVERLAP_ROW_SCANNED", $"iteration={iteration}, logicalRow={logicalRow}, visualRow={visualRow}, scannedRows={scannedLogicalRows.Count}/{(unknown ? "?" : totalRows.ToString())}");
                if (rowFingerprint is not null)
                {
                    if (rowFingerprint.Count != maxColumns)
                    {
                        throw NavigationFailure($"原生底行点击模式无法建立完整的视觉第 3 行指纹：logicalRow={logicalRow}, captured={rowFingerprint.Count}, expected={maxColumns}。");
                    }

                    lastNativeMiddleRowHash = rowFingerprint.Complete();
                    scanLog.WriteEvent("EDGE_CLICK_ROW_HASH", $"phase=baseline, iteration={iteration}, logicalRow={logicalRow}, visualRow={visualRow}, columns={rowFingerprint.Count}, rowHash={lastNativeMiddleRowHash}");
                }
            }

            if (resumeHere) continue;
            if (scannedLogicalRows.Count >= totalRows)
            {
                break;
            }

            if (visibleTopLogicalRow >= maxVisibleTop)
            {
                var missing = Enumerable.Range(1, totalRows).Where(row => !scannedLogicalRows.Contains(row)).Take(8).ToArray();
                throw NavigationFailure($"重叠签名扫描到达底部但仍有逻辑行未扫：{string.Join(",", missing)}。为避免漏扫，本次停止。");
            }

            var beforeTop = visibleTopLogicalRow;
            if (nativeEdgeClick)
            {
                var edgeClick = await AdvanceNativeEdgeClickAsync(
                    window,
                    profile,
                    listGridRect,
                    rowSignatureRects,
                    offset,
                    step,
                    visibleTopLogicalRow,
                    maxVisibleTop,
                    inventoryCount!.Value,
                    scannedLogicalRows.Count,
                    scanLog,
                    token);
                var edgeDecision = NativeEdgeClickPolicy.ResolveSettle(edgeClick);
                if (edgeDecision == NativeEdgeClickDecision.AdvanceAssumedOne)
                {
                    visibleTopLogicalRow = Math.Min(maxVisibleTop, visibleTopLogicalRow + 1);
                    await ArmNativeEdgeFollowupSelectionAsync(
                        window,
                        profile,
                        listGridRect,
                        offset,
                        step,
                        columns,
                        visibleTopLogicalRow,
                        scanLog,
                        token);
                    lastScrollChangedViewport = true;
                    scanLog.WriteEvent("EDGE_CLICK_CHANGED", $"iteration={iteration}, fromTop={beforeTop}, toTop={visibleTopLogicalRow}, targetPoint={edgeClick.TargetPoint}, assumedRows=1, movementDistance={edgeClick.MovementDistance}, stableFrames={edgeClick.StableFrames}, samples={edgeClick.Samples}, elapsedMs={edgeClick.ElapsedMilliseconds:F1}, beforeListHash={edgeClick.BeforeListHash}, afterListHash={edgeClick.AfterListHash}, previousRowHash={lastNativeMiddleRowHash ?? "unknown"}, currentRowHash=unknown, inventoryCount={inventoryCount}, scannedRows={scannedLogicalRows.Count}/{totalRows}, reason=native_edge_click_changed_assume_one");
                    scanLog.WriteEvent("OVERLAP_SCROLL_ACCEPTED", $"iteration={iteration}, fromTop={beforeTop}, toTop={visibleTopLogicalRow}, rowsAdvanced=1, decision=AssumedOne, reason=native_edge_click_changed_assume_one, scannedThisViewport={scannedThisViewport}, scannedRows={scannedLogicalRows.Count}/{totalRows}");
                    continue;
                }

                if (edgeDecision == NativeEdgeClickDecision.Stop)
                {
                    scanLog.WriteEvent("EDGE_CLICK_STOP", $"iteration={iteration}, visibleTopLogicalRow={visibleTopLogicalRow}, targetPoint={edgeClick.TargetPoint}, movementDistance={edgeClick.MovementDistance}, stableFrames={edgeClick.StableFrames}, samples={edgeClick.Samples}, elapsedMs={edgeClick.ElapsedMilliseconds:F1}, beforeListHash={edgeClick.BeforeListHash}, afterListHash={edgeClick.AfterListHash}, previousRowHash={lastNativeMiddleRowHash ?? "unknown"}, currentRowHash=unknown, inventoryCount={inventoryCount}, scannedRows={scannedLogicalRows.Count}/{totalRows}, reason={edgeClick.Reason}");
                    throw NavigationFailure($"底行点击后列表未在 {NativeEdgeClickTimeoutMilliseconds}ms 内稳定：{edgeClick.Reason}。");
                }

                if (string.IsNullOrWhiteSpace(lastNativeMiddleRowHash))
                {
                    scanLog.WriteEvent("EDGE_CLICK_STOP", $"iteration={iteration}, visibleTopLogicalRow={visibleTopLogicalRow}, targetPoint={edgeClick.TargetPoint}, movementDistance={edgeClick.MovementDistance}, stableFrames={edgeClick.StableFrames}, beforeListHash={edgeClick.BeforeListHash}, afterListHash={edgeClick.AfterListHash}, previousRowHash=unknown, currentRowHash=unknown, inventoryCount={inventoryCount}, scannedRows={scannedLogicalRows.Count}/{totalRows}, reason=missing_previous_row_hash");
                    throw NavigationFailure("底行点击未观察到列表变化，且缺少上一视觉第 3 行指纹，无法判断是否到底。");
                }

                await ArmNativeEdgeFollowupSelectionAsync(
                    window,
                    profile,
                    listGridRect,
                    offset,
                    step,
                    columns,
                    visibleTopLogicalRow,
                    scanLog,
                    token);

                using var bufferedRow = new BufferedRowCapture();
                var fallbackFingerprint = new RowDetailFingerprintBuilder();
                var fallbackLogicalRow = visibleTopLogicalRow + 3;
                RowScanResult fallbackResult;
                try
                {
                    fallbackResult = await ScanVisualRowAsync(
                        window,
                        profile,
                        queue,
                        options,
                        runtimeState,
                        counters,
                        progress,
                        scanLog,
                        offset,
                        step,
                        panelRect,
                        rois,
                        statOffset,
                        pass: fallbackLogicalRow,
                        row: 3,
                        isBottom: false,
                        maxColumns: columns,
                        logicalRow: fallbackLogicalRow,
                        treatBlankAsEnd: false,
                        panelChangeProbeRect,
                        token,
                        enforceSafeBand: false,
                        visibleTopLogicalRow: visibleTopLogicalRow + 1,
                        maxVisibleTop: maxVisibleTop,
                        afterScroll: true,
                        postScrollFirstCell: true,
                        rowFingerprint: fallbackFingerprint,
                        bufferedRow: bufferedRow);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var failureCode = ex is IScannerFailureException scannerFailure
                        ? scannerFailure.Code
                        : ex.GetType().Name;
                    scanLog.WriteEvent("EDGE_CLICK_STOP", $"iteration={iteration}, visibleTopLogicalRow={visibleTopLogicalRow}, targetPoint={edgeClick.TargetPoint}, movementDistance={edgeClick.MovementDistance}, stableFrames={edgeClick.StableFrames}, beforeListHash={edgeClick.BeforeListHash}, afterListHash={edgeClick.AfterListHash}, previousRowHash={lastNativeMiddleRowHash}, currentRowHash=incomplete, inventoryCount={inventoryCount}, scannedRows={scannedLogicalRows.Count}/{totalRows}, reason=hash_fallback_capture_failed, failureCode={failureCode}");
                    throw;
                }
                if (fallbackResult != RowScanResult.Completed || fallbackFingerprint.Count != columns)
                {
                    scanLog.WriteEvent("EDGE_CLICK_STOP", $"iteration={iteration}, visibleTopLogicalRow={visibleTopLogicalRow}, targetPoint={edgeClick.TargetPoint}, movementDistance={edgeClick.MovementDistance}, stableFrames={edgeClick.StableFrames}, beforeListHash={edgeClick.BeforeListHash}, afterListHash={edgeClick.AfterListHash}, previousRowHash={lastNativeMiddleRowHash}, currentRowHash=incomplete, inventoryCount={inventoryCount}, scannedRows={scannedLogicalRows.Count}/{totalRows}, reason=incomplete_hash_fallback, captured={fallbackFingerprint.Count}, expected={columns}");
                    throw NavigationFailure("底行点击行哈希兜底未能捕获完整的视觉第 3 行。");
                }

                var fallbackHash = fallbackFingerprint.Complete();
                var previousMiddleRowHash = lastNativeMiddleRowHash;
                var fallbackDecision = NativeEdgeClickPolicy.ResolveFallback(previousMiddleRowHash, fallbackHash);
                scanLog.WriteEvent("EDGE_CLICK_HASH_FALLBACK", $"iteration={iteration}, visibleTopLogicalRow={visibleTopLogicalRow}, targetPoint={edgeClick.TargetPoint}, movementDistance={edgeClick.MovementDistance}, stableFrames={edgeClick.StableFrames}, beforeListHash={edgeClick.BeforeListHash}, afterListHash={edgeClick.AfterListHash}, previousRowHash={previousMiddleRowHash}, currentRowHash={fallbackHash}, inventoryCount={inventoryCount}, scannedRows={scannedLogicalRows.Count}/{totalRows}, capturedColumns={fallbackFingerprint.Count}, decision={fallbackDecision}");
                if (fallbackDecision == NativeEdgeClickDecision.AdvanceAssumedOne)
                {
                    visibleTopLogicalRow = Math.Min(maxVisibleTop, visibleTopLogicalRow + 1);
                    var bufferedLogicalRow = visibleTopLogicalRow + 2;
                    var commitResult = CommitBufferedRow(
                        bufferedRow,
                        queue,
                        options,
                        counters,
                        progress,
                        scanLog,
                        bufferedLogicalRow,
                        token);
                    scannedLogicalRows.Add(bufferedLogicalRow);
                    lastNativeMiddleRowHash = fallbackHash;
                    lastScrollChangedViewport = false;
                    scanLog.WriteEvent("EDGE_CLICK_CHANGED", $"iteration={iteration}, fromTop={beforeTop}, toTop={visibleTopLogicalRow}, targetPoint={edgeClick.TargetPoint}, assumedRows=1, movementDistance={edgeClick.MovementDistance}, stableFrames={edgeClick.StableFrames}, beforeListHash={edgeClick.BeforeListHash}, afterListHash={edgeClick.AfterListHash}, previousRowHash={previousMiddleRowHash}, currentRowHash={fallbackHash}, inventoryCount={inventoryCount}, reason=native_edge_click_hash_changed_assume_one, bufferedLogicalRow={bufferedLogicalRow}, scannedRows={scannedLogicalRows.Count}/{totalRows}");
                    scanLog.WriteEvent("OVERLAP_SCROLL_ACCEPTED", $"iteration={iteration}, fromTop={beforeTop}, toTop={visibleTopLogicalRow}, rowsAdvanced=1, decision=AssumedOne, reason=native_edge_click_hash_changed_assume_one, scannedThisViewport=True, scannedRows={scannedLogicalRows.Count}/{totalRows}");
                    if (commitResult == RowScanResult.Stop)
                    {
                        return;
                    }

                    continue;
                }

                if (fallbackDecision != NativeEdgeClickDecision.Bottom)
                {
                    scanLog.WriteEvent("EDGE_CLICK_STOP", $"iteration={iteration}, visibleTopLogicalRow={visibleTopLogicalRow}, targetPoint={edgeClick.TargetPoint}, movementDistance={edgeClick.MovementDistance}, stableFrames={edgeClick.StableFrames}, beforeListHash={edgeClick.BeforeListHash}, afterListHash={edgeClick.AfterListHash}, previousRowHash={previousMiddleRowHash}, currentRowHash={fallbackHash}, inventoryCount={inventoryCount}, scannedRows={scannedLogicalRows.Count}/{totalRows}, reason=invalid_hash_fallback");
                    throw NavigationFailure("底行点击行哈希兜底没有得到可提交结论。");
                }

                scanLog.WriteEvent("EDGE_CLICK_BOTTOM_DETECTED", $"iteration={iteration}, visibleTopLogicalRow={visibleTopLogicalRow}, targetPoint={edgeClick.TargetPoint}, movementDistance={edgeClick.MovementDistance}, stableFrames={edgeClick.StableFrames}, beforeListHash={edgeClick.BeforeListHash}, afterListHash={edgeClick.AfterListHash}, previousRowHash={previousMiddleRowHash}, currentRowHash={fallbackHash}, inventoryCount={inventoryCount}, visited={counters.Visited}, scannedRows={scannedLogicalRows.Count}/{totalRows}");
                RowScanResult bottomResult;
                try
                {
                    bottomResult = await ScanObservedBottomRowAsync(visibleTopLogicalRow);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var failureCode = ex is IScannerFailureException scannerFailure
                        ? scannerFailure.Code
                        : ex.GetType().Name;
                    scanLog.WriteEvent("EDGE_CLICK_STOP", $"iteration={iteration}, visibleTopLogicalRow={visibleTopLogicalRow}, targetPoint={edgeClick.TargetPoint}, movementDistance={edgeClick.MovementDistance}, stableFrames={edgeClick.StableFrames}, beforeListHash={edgeClick.BeforeListHash}, afterListHash={edgeClick.AfterListHash}, previousRowHash={previousMiddleRowHash}, currentRowHash={fallbackHash}, inventoryCount={inventoryCount}, scannedRows={scannedLogicalRows.Count}/{totalRows}, reason=observed_bottom_capture_failed, failureCode={failureCode}");
                    throw;
                }
                counters.TraversalComplete = counters.CoversCount(inventoryCount);
                if ((options.MaxItems <= 0 || counters.Queued < options.MaxItems)
                    && counters.Visited != inventoryCount)
                {
                    Interlocked.CompareExchange(
                        ref counters.StopReason,
                        "inventory_count_mismatch_at_observed_bottom",
                        null);
                    scanLog.WriteEvent("EDGE_CLICK_STOP", $"iteration={iteration}, visibleTopLogicalRow={visibleTopLogicalRow}, targetPoint={edgeClick.TargetPoint}, movementDistance={edgeClick.MovementDistance}, stableFrames={edgeClick.StableFrames}, beforeListHash={edgeClick.BeforeListHash}, afterListHash={edgeClick.AfterListHash}, previousRowHash={previousMiddleRowHash}, currentRowHash={fallbackHash}, reason=inventory_count_mismatch_at_observed_bottom, inventoryCount={inventoryCount}, scannedRows={scannedLogicalRows.Count}/{totalRows}, visited={counters.Visited}, queued={counters.Queued}, bottomResult={bottomResult}");
                }

                return;
            }

#if SCANNER_201_OBSERVE
            var navObserver201 = runtimeState.NavObserve201;
            HashSet<int>? navScannedBefore201 = navObserver201 is not null ? new HashSet<int>(scannedLogicalRows) : null;
            var navHandoffMs201 = 0.0;
            var navHandoffAttempts201 = 0;
            var navCommitted201 = false;
#endif
#if SCANNER_202_OBSERVE
            using var navObserver202 = runtimeState.NavObserve202?.Begin(iteration, visibleTopLogicalRow, token);
            navObserver202?.RecordCoverage(scannedLogicalRows);
#endif
            var scroll = await ScrollVerifiedRowAsync(
                window,
                profile,
                options.ScrollAcceptMode,
                listGridRect,
                rowSignatureRects,
                visibleTopLogicalRow,
                maxVisibleTop,
                allowTwoRows: runtimeState.Anchor.Mode == SelectionAnchorMode.Verify
                    && CanRecoverOverlap(scannedLogicalRows, visibleTopLogicalRow, maxVisibleTop, totalRows),
                scanLog,
                options.ScrollTickDelayOverrideMs,
                token,
                runtimeState.Anchor, observeEnd: unknown, extraSettleMs: runtimeState.Pacing.ChangeGraceMs,
                continuity: runtimeState.Continuity, pace: runtimeState.Pacing.Pace,
                speed201EnvironmentEligible: runtimeState.IsSpeed201EnvironmentEligible(window)
#if SCANNER_201_OBSERVE
                , navObserve201: navObserver201, navIteration: iteration
#endif
#if SCANNER_202_OBSERVE
                , navObserve202: navObserver202
#endif
                , pendingOffset: Enumerable.Range(0, 4).FirstOrDefault(
                    i => !scannedLogicalRows.Contains(visibleTopLogicalRow + i), -1)
                , gridPairs: gridPairs, estimatedCount: inventory.Estimate,
                gridStability: (gridGeneration, stableGridSteps));
#if SCANNER_201_OBSERVE
            try
            {
#endif
            int handoffGeneration = window.CaptureGeneration;
            if (scroll.AfterRows is { } released)
            {
                if (runtimeState.Continuity is { } next)
                {
                    if (scroll.Proof == RowShiftProof.Bottom)
                    {
                        if (scroll.GridOriginConfirmed)
                        {
                            scanLog.WriteEvent("VIEWPORT_CONFIRMED", $"phase=bottom, top={visibleTopLogicalRow}, retry=0, proof=grid_origin");
                        }
                        else if (!await next.CheckAsync(visibleTopLogicalRow, released, "bottom", token, scroll.Thumb))
                            released = CaptureRowSignatures(window, rowSignatureRects);
                    }
                    else if (!next.GridNavigation) next.Remember(visibleTopLogicalRow + scroll.RowsAdvanced, released, scroll.Thumb);
                }
                else window.SetResumeCheck(() => SameViewport(released, CaptureRowSignatures(window, rowSignatureRects)));
#if SCANNER_201_OBSERVE
                if (navObserver201 is not null)
                {
                    var navHandoffWatch201 = Stopwatch.StartNew();
                    var navHandoff201 = new ViewportHandoff(released, scroll.ExpectedSelection);
                    try
                    {
                        settledRows = await WaitForListStableAsync(window, profile, listGridRect, scanLog, token, rowSignatureRects, navHandoff201);
                    }
                    finally
                    {
                        navHandoffWatch201.Stop();
                        navHandoffMs201 += navHandoffWatch201.Elapsed.TotalMilliseconds;
                        navHandoffAttempts201 += navHandoff201.Attempts;
                    }
                }
                else
                {
                    settledRows = await ConfirmHandoffAsync(window, profile, listGridRect, rowSignatureRects,
                        released, scroll.ExpectedSelection, scanLog, token);
                }
#else
                settledRows = await ConfirmHandoffAsync(window, profile, listGridRect, rowSignatureRects,
                    released, scroll.ExpectedSelection, scanLog, token);
#endif
            }
            if (scroll.Proof == RowShiftProof.Bottom)
            {
#if SCANNER_202_OBSERVE
                navObserver202?.Complete(scroll, committed: false, finalTop: visibleTopLogicalRow);
#endif
                if (unknown)
                {
                    if (runtimeState.Continuity is null || settledRows is null)
                        throw NavigationFailure("无法核对末行位置。");
                    if (scroll.GridOriginConfirmed && handoffGeneration == window.CaptureGeneration)
                        runtimeState.Continuity.Remember(visibleTopLogicalRow, settledRows, scroll.Thumb);
                    runtimeState.Continuity.BeginTailCheck(scroll.Thumb, window.ScrollRecovery.ObservedPitch(window.CaptureGeneration),
                        scroll.GridOriginConfirmed && handoffGeneration == window.CaptureGeneration ? scroll.AfterRows : null);
                    var tail = await ReadVisiblePrefixAsync(window, profile, 4, scanLog, token, runtimeState.Continuity, visibleTopLogicalRow);
                    if (!await runtimeState.Continuity.CheckAsync(visibleTopLogicalRow, null, "tail", token))
                    {
                        tail = await ReadVisiblePrefixAsync(window, profile, 4, scanLog, token, runtimeState.Continuity, visibleTopLogicalRow);
                        if (!await runtimeState.Continuity.CheckAsync(visibleTopLogicalRow, null, "tail", token))
                            throw NavigationFailure("末行位置反复变化，无法确认末行数量。");
                    }
                    if (runtimeState.Continuity.GridNavigation &&
                        (handoffGeneration != window.CaptureGeneration || !scroll.AcceptsTail(tail, columns, inventory.Initial, counters.Visited)))
                        throw NavigationFailure("尚无法确认最后一行，已保留本次结果。");
                    if (!inventory.ConfirmTail(scannedLogicalRows, visibleTopLogicalRow, columns, counters.Visited, tail))
                        throw NavigationFailure("无法确认已扫行或仓库末行，已保留本次结果。");
                    totalRows = visibleTopLogicalRow + 3;
                    maxVisibleTop = visibleTopLogicalRow;
                    lastRowColumns = tail!.Value;
                    inventoryCount = inventory.Confirmed;
                    RecordEnd();
                    unknown = false;
                    lastScrollChangedViewport = false;
                    continue;
                }
                await ScanObservedBottomRowAsync(visibleTopLogicalRow);
                counters.TraversalComplete = counters.CoversCount(inventoryCount);
                if (counters.Visited != inventoryCount)
                    Interlocked.CompareExchange(ref counters.StopReason, "inventory_count_mismatch_at_observed_bottom", null);
                return;
            }
            if (!scroll.Success)
            {
#if SCANNER_202_OBSERVE
                navObserver202?.Complete(scroll, committed: false, finalTop: visibleTopLogicalRow);
#endif
                scanLog.SaveNavigationFailure(window, listGridRect, visibleTopLogicalRow);
                throw NavigationFailure($"重叠签名扫描滚动失败：{scroll.Message}", scroll.DiagnosticDetails);
            }

            var signatureEvidence = scroll.Evidence;
            var rowsAdvanced = scroll.RowsAdvanced;
            if (runtimeState.Continuity is { GridNavigation: true } && settledRows == null)
                throw NavigationFailure("滚动后未能确认列表。");
            visibleTopLogicalRow = await CommitVerifiedScrollAsync(window, profile, scroll,
                scannedLogicalRows, visibleTopLogicalRow, maxVisibleTop, totalRows, rowSignatureRects,
                runtimeState.Positions, scanLog, token,
                runtimeState.Continuity?.GridNavigation == true ? handoffGeneration : null);
            if (runtimeState.Continuity is { GridNavigation: true } confirmed)
            {
                confirmed.Remember(visibleTopLogicalRow, settledRows!, scroll.Thumb);
                stableGridSteps = gridGeneration != handoffGeneration || scroll.CoolDown ? 0 : stableGridSteps + 1;
                gridGeneration = handoffGeneration;
            }
#if SCANNER_201_OBSERVE
            navCommitted201 = true;
#endif
#if SCANNER_202_OBSERVE
            navObserver202?.Complete(scroll, committed: true, finalTop: visibleTopLogicalRow);
#endif
            lastScrollChangedViewport = true;
            scanLog.WriteEvent("OVERLAP_SCROLL_ACCEPTED", $"iteration={iteration}, fromTop={beforeTop}, toTop={visibleTopLogicalRow}, rowsAdvanced={rowsAdvanced}, decision={signatureEvidence.Decision}, signatureBestRows={signatureEvidence.BestRows}, signatureBestScore={signatureEvidence.BestScore}, signatureSecondScore={signatureEvidence.SecondScore}, signatureMargin={signatureEvidence.Margin}, reason={signatureEvidence.Reason}, scannedThisViewport={scannedThisViewport}, scannedRows={scannedLogicalRows.Count}/{totalRows}");
            runtimeState.ProfileHealth.ObserveOverlap(false, scanLog.Write);
#if SCANNER_201_OBSERVE
            }
            finally
            {
                navObserver201?.RecordHandoffAndCommit(
                    navObserver201.LastBegunScroll,
                    scroll.Success,
                    scroll.RowsAdvanced,
                    scroll.Proof.ToString(),
                    navHandoffAttempts201,
                    navHandoffMs201,
                    visibleTopLogicalRow,
                    navScannedBefore201 ?? scannedLogicalRows,
                    scannedLogicalRows,
                    navCommitted201);
            }
#endif
        }

        if (scannedLogicalRows.Count < totalRows)
        {
            var missing = Enumerable.Range(1, totalRows).Where(row => !scannedLogicalRows.Contains(row)).Take(8).ToArray();
            throw NavigationFailure($"重叠签名扫描达到保护上限仍未完成：scannedRows={scannedLogicalRows.Count}/{totalRows}, missing={string.Join(",", missing)}。");
        }

        if (unknown || counters.Visited != inventoryCount
            || verifyEnd && (!inventory.Covers(counters.VisitedPositions, columns)
                || counters.Visited != counters.Queued + counters.Filtered || !runtimeState.Positions!.Trusted))
            throw NavigationFailure("扫描位置数与仓库数量不一致，已保留本次结果。");
        // After actually visiting the final row, a second view is available.
        // A transient missing tile must not grant removal of the omitted disc.
        if (verifyEnd && (lastRowColumns < columns || singlePage || runtimeState.Continuity?.GridNavigation == true))
        {
            var finalCount = await ReadVisiblePrefixAsync(window, profile, singlePage ? 1 : 4,
                scanLog, token, runtimeState.Continuity, visibleTopLogicalRow);
            if (finalCount != (singlePage ? inventoryCount : lastRowColumns))
                throw NavigationFailure("末行数量与扫描时不一致，已保留已识别的驱动盘。");
        }
        if (runtimeState.Continuity is { } finalPosition)
            await finalPosition.CheckAsync(visibleTopLogicalRow, null, "complete", token);
        counters.TraversalComplete = true;
        scanLog.Write($"End: overlap-signature-page completed. visited={counters.Visited}, expectedInventory={inventoryCount}, queued={counters.Queued}, completed={counters.Completed}, failed={counters.Failed}.");
        Report(progress, counters, $"已完成重叠签名扫描：访问 {counters.Visited}/{inventoryCount}。");
    }

    internal static async Task<int> CommitVerifiedScrollAsync(INavigationWindow window, ScanProfile profile,
        ScrollRowsResult scroll, IReadOnlySet<int> scannedLogicalRows, int visibleTopLogicalRow,
        int maxVisibleTop, int totalRows, IReadOnlyList<Rectangle> rowSignatureRects,
        VerifiedInventoryTraversal? positions, ScanLog scanLog, CancellationToken token, int? expectedGeneration = null)
    {
        if (!scroll.Success) throw NavigationFailure(scroll.Message, scroll.DiagnosticDetails);
        var rowsAdvanced = scroll.RowsAdvanced;
        token.ThrowIfCancellationRequested();
        if (expectedGeneration.HasValue && (expectedGeneration != window.CaptureGeneration ||
            rowsAdvanced is not (1 or 2) || visibleTopLogicalRow + rowsAdvanced > maxVisibleTop ||
            Enumerable.Range(visibleTopLogicalRow, rowsAdvanced + 1).Any(row => !scannedLogicalRows.Contains(row))))
            throw NavigationFailure("滚动后仍有未核对的行或画面已变化。");
        if (rowsAdvanced == 2 && scroll.Proof == RowShiftProof.TwoRows
            && CanRecoverOverlap(scannedLogicalRows, visibleTopLogicalRow, maxVisibleTop, totalRows)
            && scroll.AfterRows is { } confirmedRows)
        {
            // The recovered shift also requires a delayed sample before updating coverage.
            var generation = window.CaptureGeneration;
            await window.DelayAsync(Math.Max(60, profile.LoadPollMs), token);
            if (!SameViewport(confirmedRows, CaptureRowSignatures(window, rowSignatureRects))
                || generation != window.CaptureGeneration)
                throw NavigationFailure("滚动后列表位置再次变化，已保留已识别的驱动盘。");
            token.ThrowIfCancellationRequested();
            positions?.RecoverTwoRows(visibleTopLogicalRow);
            scanLog.WriteEvent("OVERLAP_SCROLL_TWO_ROW_COVERAGE_ACCEPTED",
                $"fromTop={visibleTopLogicalRow}, toTop={visibleTopLogicalRow + 2}, firstPending={visibleTopLogicalRow + 3}, coveredThrough={visibleTopLogicalRow + 2}");
        }
        else if (rowsAdvanced == 1)
            positions?.Advance(visibleTopLogicalRow, rowsAdvanced,
                scroll.Proof is RowShiftProof.Anchor or RowShiftProof.Overlap);
        else
            throw NavigationFailure("无法确认滚动后所有待扫描行仍在画面内。", scroll.DiagnosticDetails);

        return Math.Min(maxVisibleTop, visibleTopLogicalRow + rowsAdvanced);
    }

    private static async Task ProduceCapturesSafeBandViewportAsync(
        GameWindow window,
        ScanProfile profile,
        BlockingCollection<DiscCapture> queue,
        ScanOptions options,
        ScanRuntimeState runtimeState,
        Counters counters,
        IProgress<ScanProgress> progress,
        ScanLog scanLog,
        int inventoryCount,
        CancellationToken token)
    {
        var offset = profile.Point("driveDiscOffset");
        var step = profile.Point("driveDiscStep");
        var columns = Math.Max(1, profile.VisibleColumns);
        const int visibleRows = 4;
        var totalRows = Math.Max(1, (int)Math.Ceiling(inventoryCount / (double)columns));
        var lastRowColumns = inventoryCount % columns == 0 ? columns : inventoryCount % columns;
        var maxVisibleTop = Math.Max(1, totalRows - visibleRows + 1);
        var panelRect = window.ToScreenRectangle(profile.Rectangle("detailPanel"));
        var panelChangeProbeRect = ProfileRectangleOrFallback(window, profile, "panelChangeProbeRect", panelRect);
        var listGridRect = ProfileRectangleOrFallback(window, profile, "listGridRect", BuildListGridFallback(window, profile, visibleRows, columns));
        var rowSignatureRects = BuildVisualRowSignatureRects(listGridRect, visibleRows);
        var rois = BuildRois(window, profile, panelRect);
        var statOffset = window.ToScreenPoint(profile.Point("statBackgroundOffset"), clientToScreen: false);

        scanLog.Write($"Traversal: safe-band viewport. inventoryCount={inventoryCount}, totalRows={totalRows}, visibleRows={visibleRows}, columns={columns}, lastRowColumns={lastRowColumns}, maxVisibleTop={maxVisibleTop}, listGrid={listGridRect}, panelProbe={panelChangeProbeRect}, scrollTickDelta={profile.ScrollTickDelta}.");

        var visibleTopLogicalRow = 1;
        for (var logicalRow = 1; logicalRow <= totalRows; logicalRow++)
        {
            token.ThrowIfCancellationRequested();
            var moveResult = await MoveLogicalRowIntoSafeBandAsync(
                window,
                profile,
                options.ScrollAcceptMode,
                listGridRect,
                rowSignatureRects,
                visibleTopLogicalRow,
                maxVisibleTop,
                totalRows,
                logicalRow,
                scanLog,
                options.ScrollTickDelayOverrideMs,
                token, runtimeState.Anchor);
            visibleTopLogicalRow = moveResult.VisibleTopLogicalRow;

            var visualRow = logicalRow - visibleTopLogicalRow + 1;
            var viewportState = ViewportStateLabel(visibleTopLogicalRow, maxVisibleTop);
            var maxColumns = logicalRow == totalRows ? lastRowColumns : columns;
            scanLog.WriteEvent("VIEWPORT_STATE", $"targetLogicalRow={logicalRow}, visualRow={visualRow}, visibleTopLogicalRow={visibleTopLogicalRow}, maxVisibleTop={maxVisibleTop}, state={viewportState}, columns={maxColumns}, visited={counters.Visited}, queued={counters.Queued}");
            Report(progress, counters, $"安全带扫描：逻辑行 {logicalRow}/{totalRows}，视觉第 {visualRow} 行，{viewportState}。");

            var rowResult = await ScanVisualRowAsync(
                window,
                profile,
                queue,
                options,
                runtimeState,
                counters,
                progress,
                scanLog,
                offset,
                step,
                panelRect,
                rois,
                statOffset,
                logicalRow,
                visualRow,
                isBottom: logicalRow == totalRows,
                maxColumns,
                logicalRow,
                treatBlankAsEnd: false,
                panelChangeProbeRect,
                token,
                enforceSafeBand: true,
                visibleTopLogicalRow: visibleTopLogicalRow,
                maxVisibleTop: maxVisibleTop,
                afterScroll: moveResult.Scrolled,
                postScrollFirstCell: moveResult.Scrolled
                );
            if (rowResult == RowScanResult.Stop)
            {
                return;
            }
        }

        counters.TraversalComplete = counters.CoversCount(inventoryCount);
        scanLog.Write($"End: safe-band viewport completed. visited={counters.Visited}, expectedInventory={inventoryCount}, queued={counters.Queued}, completed={counters.Completed}, failed={counters.Failed}.");
        Report(progress, counters, $"已到达安全带扫描末尾：访问 {counters.Visited}/{inventoryCount}。");
    }

    private static async Task ProduceCapturesCalibratedPageAsync(
        GameWindow window,
        ScanProfile profile,
        BlockingCollection<DiscCapture> queue,
        ScanOptions options,
        ScanRuntimeState runtimeState,
        Counters counters,
        IProgress<ScanProgress> progress,
        ScanLog scanLog,
        int inventoryCount,
        CancellationToken token)
    {
        var offset = profile.Point("driveDiscOffset");
        var step = profile.Point("driveDiscStep");
        var columns = Math.Max(1, profile.VisibleColumns);
        var visibleRows = Math.Max(1, profile.VisibleRows);
        var totalRows = Math.Max(1, (int)Math.Ceiling(inventoryCount / (double)columns));
        var lastRowColumns = inventoryCount % columns == 0 ? columns : inventoryCount % columns;
        var panelRect = window.ToScreenRectangle(profile.Rectangle("detailPanel"));
        var panelChangeProbeRect = ProfileRectangleOrFallback(window, profile, "panelChangeProbeRect", panelRect);
        var listGridRect = ProfileRectangleOrFallback(window, profile, "listGridRect", BuildListGridFallback(window, profile, visibleRows, columns));
        var rowAlignProbeRect = ProfileRectangleOrFallback(window, profile, "rowAlignProbeRect", listGridRect);
        var rois = BuildRois(window, profile, panelRect);
        var statOffset = window.ToScreenPoint(profile.Point("statBackgroundOffset"), clientToScreen: false);
        var calibration = new ScrollCalibrationState(CaptureSignature(window, rowAlignProbeRect));

        scanLog.Write($"Traversal: calibrated-page. inventoryCount={inventoryCount}, totalRows={totalRows}, visibleRows={visibleRows}, columns={columns}, lastRowColumns={lastRowColumns}, listGrid={listGridRect}, rowProbe={rowAlignProbeRect}, panelProbe={panelChangeProbeRect}, scrollTickDelta={profile.ScrollTickDelta}, maxTicksPerRow={profile.ScrollMaxTicksPerRow}, calibrationRows={profile.CalibrationRows}.");
        await WaitForListStableAsync(window, profile, listGridRect, scanLog, token);

        var scannedRows = 0;
        var startVisualRow = 1;
        var page = 1;
        while (scannedRows < totalRows)
        {
            token.ThrowIfCancellationRequested();
            var rowsThisPage = Math.Min(visibleRows - startVisualRow + 1, totalRows - scannedRows);
            var firstLogicalRow = scannedRows + 1;
            var lastLogicalRow = scannedRows + rowsThisPage;
            scanLog.Write($"Page {page}: scan visual rows {startVisualRow}-{startVisualRow + rowsThisPage - 1}, logical rows {firstLogicalRow}-{lastLogicalRow}, visited={counters.Visited}, queued={counters.Queued}, completed={counters.Completed}, failed={counters.Failed}.");
            Report(progress, counters, $"扫描第 {page} 页：逻辑行 {firstLogicalRow}-{lastLogicalRow}。");

            await WaitForListStableAsync(window, profile, listGridRect, scanLog, token);

            for (var i = 0; i < rowsThisPage; i++)
            {
                var logicalRow = scannedRows + 1;
                var visualRow = startVisualRow + i;
                var maxColumns = logicalRow == totalRows ? lastRowColumns : columns;
                var rowResult = await ScanVisualRowAsync(
                    window,
                    profile,
                    queue,
                    options,
                    runtimeState,
                    counters,
                    progress,
                    scanLog,
                    offset,
                    step,
                    panelRect,
                    rois,
                    statOffset,
                    page,
                    visualRow,
                    isBottom: logicalRow == totalRows,
                    maxColumns,
                    logicalRow,
                    treatBlankAsEnd: false,
                    panelChangeProbeRect,
                    token
                    );
                if (rowResult == RowScanResult.Stop)
                {
                    return;
                }

                scannedRows++;
            }

            if (scannedRows >= totalRows)
            {
                break;
            }

            var remainingRows = totalRows - scannedRows;
            var scrollRows = Math.Min(visibleRows, remainingRows);
            startVisualRow = visibleRows - scrollRows + 1;
            scanLog.Write($"Scroll page {page}: rows={scrollRows}, nextStartVisualRow={startVisualRow}, remainingRows={remainingRows}.");
            Report(progress, counters, $"翻页 {scrollRows} 行，准备扫描下一页。");

            var scrollResult = await ScrollRowsWithRetryAsync(window, profile, listGridRect, rowAlignProbeRect, calibration, scrollRows, scanLog, token);
            if (!scrollResult.Success)
            {
                throw NavigationFailure($"滚动失败：{scrollResult.Message}");
            }

            page++;
        }

        counters.TraversalComplete = counters.CoversCount(inventoryCount);
        scanLog.Write($"End: calibrated-page completed. visited={counters.Visited}, expectedInventory={inventoryCount}, queued={counters.Queued}, completed={counters.Completed}, failed={counters.Failed}.");
        Report(progress, counters, $"已到达计算末尾：访问 {counters.Visited}/{inventoryCount}。");
    }

    private static async Task ProduceCapturesLegacyThirdRowAsync(
        GameWindow window,
        ScanProfile profile,
        BlockingCollection<DiscCapture> queue,
        ScanOptions options,
        ScanRuntimeState runtimeState,
        Counters counters,
        IProgress<ScanProgress> progress,
        ScanLog scanLog,
        int? inventoryCount,
        CancellationToken token)
    {
        var offset = profile.Point("driveDiscOffset");
        var step = profile.Point("driveDiscStep");
        var panelRect = window.ToScreenRectangle(profile.Rectangle("detailPanel"));
        var panelChangeProbeRect = ProfileRectangleOrFallback(window, profile, "panelChangeProbeRect", panelRect);
        var listGridRect = ProfileRectangleOrFallback(window, profile, "listGridRect", BuildListGridFallback(window, profile, 4, Math.Max(1, profile.VisibleColumns)));
        var rois = BuildRois(window, profile, panelRect);
        var statOffset = window.ToScreenPoint(profile.Point("statBackgroundOffset"), clientToScreen: false);
        var totalRows = inventoryCount is > 0 ? (int)Math.Ceiling(inventoryCount.Value / 9d) : (int?)null;
        var maxScrollRows = Math.Max(0, (totalRows ?? 69) - 4);
        scanLog.Write($"Traversal: legacy third-row mode. inventoryCount={inventoryCount?.ToString() ?? "unknown"}, totalRows={totalRows?.ToString() ?? "unknown"}, maxScrollRows={maxScrollRows}, listGrid={listGridRect}, wheelDelta={profile.ScrollWheelDelta}.");

        var pass = 0;
        var atBottom = false;
        var scrollRows = 0;
        for (var row = 1; row <= 4; row++)
        {
            token.ThrowIfCancellationRequested();
            pass++;
            var bottomBefore = atBottom;
            scanLog.Write($"Pass {pass}: scan visual row {row}, bottomBefore={bottomBefore}, queued={counters.Queued}, completed={counters.Completed}, failed={counters.Failed}");
            Report(progress, counters, $"扫描第 {pass} 轮：可视第 {row} 行{(bottomBefore ? "，已到底" : "")}。");

            var rowResult = await ScanVisualRowAsync(
                window,
                profile,
                queue,
                options,
                runtimeState,
                counters,
                progress,
                scanLog,
                offset,
                step,
                panelRect,
                rois,
                statOffset,
                pass,
                row,
                bottomBefore,
                Math.Max(1, profile.VisibleColumns),
                logicalRow: null,
                treatBlankAsEnd: true,
                panelChangeProbeRect,
                token
                );
            if (rowResult == RowScanResult.Stop)
            {
                return;
            }

            if (row == 3)
            {
                if (!atBottom && scrollRows < maxScrollRows)
                {
                    var before = CaptureSignature(window, listGridRect);
                    scanLog.Write($"Scroll: legacy third-row wheel after pass {pass}, delta={profile.ScrollWheelDelta}.");
                    scanLog.WriteEvent("LEGACY_WHEEL", $"afterPass={pass}, visualRow={row}, delta={profile.ScrollWheelDelta}");
                    window.MouseWheel(profile.ScrollWheelDelta);
                    await Task.Delay(profile.WheelDelayMs, token);
                    var after = CaptureSignature(window, listGridRect);
                    var distance = SignatureDistance(before, after);
                    atBottom = distance <= ListStableTolerance;
                    scanLog.WriteEvent("LEGACY_BOTTOM_MOTION", $"afterPass={pass}, signatureDistance={distance}, atBottom={atBottom}");
                    if (!atBottom)
                    {
                        scrollRows++;
                        row--;
                    }
                }
                else
                {
                    atBottom = true;
                    scanLog.Write("Bottom reached after visual row 3; scanning final visual row 4 next.");
                }
            }
        }

        scanLog.Write("End: legacy visual row loop completed.");
        Report(progress, counters, "滚动条已到底，扫描结束。");
    }

    private static ScanTraversalMode ResolveTraversalMode(ScanOptions options, ScanProfile profile)
    {
        if (options.TraversalMode != ScanTraversalMode.FromProfile)
        {
            return options.TraversalMode;
        }

        return Enum.TryParse<ScanTraversalMode>(profile.TraversalMode, ignoreCase: true, out var parsed) && parsed != ScanTraversalMode.FromProfile
            ? parsed
            : ScanTraversalMode.SafeBandViewport;
    }

    private static RowAdvanceMode ResolveRowAdvanceMode(ScanOptions options, ScanProfile profile)
    {
        if (options.RowAdvanceMode.HasValue)
        {
            return options.RowAdvanceMode.Value;
        }

        var normalized = (profile.RowAdvanceMode ?? "").Replace("-", "", StringComparison.OrdinalIgnoreCase);
        return Enum.TryParse<RowAdvanceMode>(normalized, ignoreCase: true, out var parsed)
            ? parsed
            : RowAdvanceMode.WheelVerified;
    }

    private static async Task<NativeEdgeClickSettleResult> AdvanceNativeEdgeClickAsync(
        GameWindow window,
        ScanProfile profile,
        Rectangle listGridRect,
        IReadOnlyList<Rectangle> rowSignatureRects,
        PointF offset,
        PointF step,
        int visibleTopLogicalRow,
        int maxVisibleTop,
        int inventoryCount,
        int scannedRows,
        ScanLog scanLog,
        CancellationToken token)
    {
        if (rowSignatureRects.Count < 4)
        {
            return new NativeEdgeClickSettleResult(
                false,
                false,
                0,
                0,
                0,
                0,
                "edge_row_geometry_missing",
                Point.Empty,
                "unknown",
                "unknown");
        }

        var targetClientPoint = new PointF(offset.X + step.X, offset.Y + step.Y * 4);
        var targetPoint = window.ToScreenPoint(targetClientPoint);
        window.MoveCursor(targetPoint);
        var rarity = DetectRarityAround(window, profile, targetPoint).Rarity;
        if (rarity is null)
        {
            await Task.Delay(25, token);
            rarity = DetectRarityAround(window, profile, targetPoint).Rarity;
        }

        if (rarity is null)
        {
            return new NativeEdgeClickSettleResult(
                false,
                false,
                0,
                0,
                0,
                0,
                "edge_target_missing",
                targetPoint,
                "unknown",
                "unknown");
        }

        var beforeRows = CaptureRowSignatures(window, rowSignatureRects);
        var beforeListHash = FormatNativeEdgeListHash(beforeRows);
        var previousRows = beforeRows;
        var watch = Stopwatch.StartNew();
        var samples = 0;
        var stableFrames = 0;
        var movementDistance = 0;
        var sawMovement = false;
        var pollMilliseconds = Math.Max(10, profile.LoadPollMs);
        scanLog.WriteEvent(
            "EDGE_CLICK_START",
            $"visibleTopLogicalRow={visibleTopLogicalRow}, maxVisibleTop={maxVisibleTop}, targetVisualRow=4, targetColumn=1, targetPoint={targetPoint}, targetRarity={rarity}, stableFrames=0, movementDistance=0, beforeListHash={beforeListHash}, afterListHash=pending, previousRowHash=unknown, currentRowHash=unknown, inventoryCount={inventoryCount}, scannedRows={scannedRows}, timeoutMs={NativeEdgeClickTimeoutMilliseconds}");
        window.LeftClickCurrent();

        while (watch.ElapsedMilliseconds < NativeEdgeClickTimeoutMilliseconds)
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(pollMilliseconds, token);
            samples++;
            var currentRows = CaptureRowSignatures(window, rowSignatureRects);
            var currentMovementDistance = AverageSignatureDistance(
                beforeRows,
                currentRows,
                [(0, 0), (1, 1), (2, 2)]);
            movementDistance = Math.Max(movementDistance, currentMovementDistance);
            var frameDistance = AverageSignatureDistance(
                previousRows,
                currentRows,
                [(0, 0), (1, 1), (2, 2)]);
            previousRows = currentRows;
            sawMovement |= currentMovementDistance > ListMovementTolerance;
            stableFrames = frameDistance <= ListStableTolerance
                ? stableFrames + 1
                : 0;
            var mayDecideNoMove = watch.ElapsedMilliseconds >= NativeEdgeClickNoMoveDecisionMilliseconds;
            if (stableFrames >= NativeEdgeClickStableFrames && (sawMovement || mayDecideNoMove))
            {
                watch.Stop();
                var result = new NativeEdgeClickSettleResult(
                    true,
                    sawMovement,
                    movementDistance,
                    stableFrames,
                    samples,
                    watch.Elapsed.TotalMilliseconds,
                    sawMovement ? "native_edge_click_changed_assume_one" : "native_edge_click_stable_unchanged",
                    targetPoint,
                    beforeListHash,
                    FormatNativeEdgeListHash(currentRows));
                scanLog.WriteEvent(
                    "EDGE_CLICK_SETTLED",
                    $"visibleTopLogicalRow={visibleTopLogicalRow}, targetPoint={targetPoint}, settled=True, changed={result.Changed}, movementDistance={result.MovementDistance}, frameDistance={frameDistance}, stableFrames={result.StableFrames}, samples={result.Samples}, elapsedMs={result.ElapsedMilliseconds:F1}, beforeListHash={result.BeforeListHash}, afterListHash={result.AfterListHash}, previousRowHash=unknown, currentRowHash=unknown, inventoryCount={inventoryCount}, scannedRows={scannedRows}, reason={result.Reason}");
                return result;
            }
        }

        watch.Stop();
        return new NativeEdgeClickSettleResult(
            false,
            sawMovement,
            movementDistance,
            stableFrames,
            samples,
            watch.Elapsed.TotalMilliseconds,
            "native_edge_click_settle_timeout",
            targetPoint,
            beforeListHash,
            FormatNativeEdgeListHash(previousRows));
    }

    private static async Task ArmNativeEdgeFollowupSelectionAsync(
        GameWindow window,
        ScanProfile profile,
        Rectangle listGridRect,
        PointF offset,
        PointF step,
        int columns,
        int visibleTopLogicalRow,
        ScanLog scanLog,
        CancellationToken token)
    {
        var armClientPoint = new PointF(
            offset.X + step.X * Math.Max(1, columns),
            offset.Y + step.Y * 2);
        var armPoint = window.ToScreenPoint(armClientPoint);
        window.MoveCursor(armPoint);
        window.LeftClickCurrent();
        await Task.Delay(Math.Max(80, profile.ClickDelayMs), token);
        await WaitForListStableAsync(window, profile, listGridRect, scanLog, token);
        scanLog.WriteEvent(
            "EDGE_CLICK_SELECTION_ARMED",
            $"visibleTopLogicalRow={visibleTopLogicalRow}, visualRow=2, column={columns}, point={armPoint}, reason=move_selection_away_from_advanced_row");
    }

    private static string FormatNativeEdgeListHash(IEnumerable<RowVisualSignature> signatures) =>
        string.Join("-", signatures.Take(3).Select(signature => signature.Hash.ToString("X16")));

    private static int ResolveOcrWorkerCount(ScanOptions options)
    {
        if (options.OcrWorkerCount > 0)
        {
            return Math.Clamp(options.OcrWorkerCount, 1, 4);
        }

        return options.HighSpeedOcr ? Math.Min(2, Math.Max(1, Environment.ProcessorCount / 4)) : 1;
    }

    private static int ResolveOcrIntraOpThreads(ScanOptions options, int workerCount)
    {
        var requested = Math.Clamp(options.OcrIntraOpThreads, 1, 8);
        if (options.HighSpeedOcr && workerCount <= 1)
        {
            return Math.Clamp(Math.Max(requested, Environment.ProcessorCount / 2), 1, 8);
        }

        if (workerCount <= 1)
        {
            return requested;
        }

        return Math.Max(1, Math.Min(requested, Math.Max(2, Environment.ProcessorCount / Math.Max(1, workerCount * 2))));
    }

    private static Rectangle ProfileRectangleOrFallback(GameWindow window, ScanProfile profile, string key, Rectangle fallback)
    {
        return profile.HasRectangle(key) ? window.ToScreenRectangle(profile.Rectangle(key)) : fallback;
    }

    private static Rectangle BuildListGridFallback(GameWindow window, ScanProfile profile, int visibleRows, int columns)
    {
        var offset = profile.Point("driveDiscOffset");
        var step = profile.Point("driveDiscStep");
        var left = offset.X + step.X - step.X * 0.9f;
        var top = offset.Y + step.Y - step.Y * 0.72f;
        var width = step.X * columns + step.X * 0.55f;
        var height = step.Y * visibleRows;
        return window.ToScreenRectangle(new RectangleF(left, top, width, height));
    }

    private static async Task<SafeBandMoveResult> MoveLogicalRowIntoSafeBandAsync(
        GameWindow window,
        ScanProfile profile,
        ScrollAcceptMode scrollAcceptMode,
        Rectangle listGridRect,
        IReadOnlyList<Rectangle> rowSignatureRects,
        int visibleTopLogicalRow,
        int maxVisibleTop,
        int totalRows,
        int logicalRow,
        ScanLog scanLog,
        int scrollTickDelayOverrideMs,
        CancellationToken token,
        SelectionAnchorSettings? anchor = null)
    {
        var desiredTop = ChooseSafeVisibleTop(logicalRow, totalRows, maxVisibleTop);
        var scrolled = false;
        while (visibleTopLogicalRow < desiredTop)
        {
            var result = await ScrollVerifiedRowAsync(
                window,
                profile,
                scrollAcceptMode,
                listGridRect,
                rowSignatureRects,
                visibleTopLogicalRow,
                maxVisibleTop,
                allowTwoRows: false,
                scanLog,
                scrollTickDelayOverrideMs,
                token, anchor, speed201EnvironmentEligible: false);
            if (!result.Success)
            {
                throw NavigationFailure($"安全带逐行滚动失败：{result.Message}", result.DiagnosticDetails);
            }

            if (result.RowsAdvanced != 1)
                throw NavigationFailure("安全带滚动未确认单行位移。", result.DiagnosticDetails);
            if (result.AfterRows is { } expected)
                await ConfirmHandoffAsync(window, profile, listGridRect, rowSignatureRects, expected,
                    result.ExpectedSelection, scanLog, token);
            visibleTopLogicalRow++;
            scrolled = true;
        }

        var visualRow = logicalRow - visibleTopLogicalRow + 1;
        if (!IsSafeBandClick(visualRow, visibleTopLogicalRow, maxVisibleTop, logicalRow))
        {
            scanLog.WriteEvent("EDGE_CLICK_BLOCKED", $"logicalRow={logicalRow}, visualRow={visualRow}, visibleTopLogicalRow={visibleTopLogicalRow}, maxVisibleTop={maxVisibleTop}, state={ViewportStateLabel(visibleTopLogicalRow, maxVisibleTop)}");
            throw NavigationFailure($"安全带保护阻止点击：逻辑行 {logicalRow} 当前位于视觉第 {visualRow} 行。");
        }

        return new SafeBandMoveResult(visibleTopLogicalRow, scrolled);
    }

    private static int ChooseSafeVisibleTop(int logicalRow, int totalRows, int maxVisibleTop)
    {
        if (logicalRow <= 3)
        {
            return 1;
        }

        if (logicalRow == totalRows)
        {
            return maxVisibleTop;
        }

        return Math.Clamp(logicalRow - 2, 1, maxVisibleTop);
    }

    private static bool IsSafeBandClick(int visualRow, int visibleTopLogicalRow, int maxVisibleTop, int logicalRow)
    {
        if (visualRow == 3)
        {
            return true;
        }

        var atTop = visibleTopLogicalRow == 1;
        var atBottom = visibleTopLogicalRow == maxVisibleTop;
        return (visualRow == 1 && atTop && logicalRow == 1)
            || (visualRow == 2 && atTop && logicalRow == 2)
            || (visualRow == 4 && atBottom);
    }

    internal static bool CanRecoverOverlap(IReadOnlySet<int> scanned, int top, int maxTop, int totalRows) =>
        top >= 1 && top + 2 <= maxTop && scanned.Contains(top + 2)
        && VerifyOverlapGapCoverage(scanned, top, 2, 4, totalRows).Safe;

    internal static IEnumerable<OverlapRowCandidate> BuildOverlapScanCandidates(
        int visibleTopLogicalRow,
        int maxVisibleTop,
        int totalRows,
        int visibleRows,
        ISet<int> scannedLogicalRows)
    {
        var atTop = visibleTopLogicalRow == 1;
        var atBottom = visibleTopLogicalRow == maxVisibleTop;
        var preferredVisualRows = atTop && atBottom
            ? new[] { 1, 2, 3, 4 }
            : atTop
            ? new[] { 1, 2, 3 }
            : atBottom
                ? new[] { 2, 3, 4 }
                : new[] { 2, 3 };

        foreach (var visualRow in preferredVisualRows)
        {
            if (visualRow < 1 || visualRow > visibleRows)
            {
                continue;
            }

            var logicalRow = visibleTopLogicalRow + visualRow - 1;
            if (logicalRow < 1 || logicalRow > totalRows || scannedLogicalRows.Contains(logicalRow))
            {
                continue;
            }

            yield return new OverlapRowCandidate(logicalRow, visualRow);
        }
    }

    private static OverlapGapCoverage VerifyOverlapGapCoverage(
        IReadOnlySet<int> scannedLogicalRows,
        int beforeTop,
        int rowsAdvanced,
        int visibleRows,
        int totalRows)
    {
        if (rowsAdvanced <= 1)
        {
            return new OverlapGapCoverage(true, [], []);
        }

        var leavingRows = Enumerable.Range(beforeTop, Math.Min(rowsAdvanced, visibleRows))
            .Where(row => row >= 1 && row <= totalRows)
            .ToArray();
        var missingRows = leavingRows
            .Where(row => !scannedLogicalRows.Contains(row))
            .ToArray();
        return new OverlapGapCoverage(missingRows.Length == 0, leavingRows, missingRows);
    }

    private static void LogOverlapViewport(
        ScanLog scanLog,
        int iteration,
        int visibleTopLogicalRow,
        int maxVisibleTop,
        int totalRows,
        IReadOnlyList<RowVisualSignature> rowSignatures)
    {
        var state = ViewportStateLabel(visibleTopLogicalRow, maxVisibleTop);
        var rows = string.Join(",", rowSignatures.Select((signature, index) =>
        {
            var visualRow = index + 1;
            var logicalRow = visibleTopLogicalRow + index;
            var inRange = logicalRow <= totalRows;
            return $"v{visualRow}:l{(inRange ? logicalRow.ToString() : "NA")}:{signature.Hash:X16}";
        }));
        scanLog.WriteEvent("OVERLAP_VIEWPORT", $"iteration={iteration}, visibleTopLogicalRow={visibleTopLogicalRow}, state={state}, rows=[{rows}]");
    }

    private static string ViewportStateLabel(int visibleTopLogicalRow, int maxVisibleTop)
    {
        if (visibleTopLogicalRow == 1 && visibleTopLogicalRow == maxVisibleTop)
        {
            return "TopAndBottom";
        }

        if (visibleTopLogicalRow == 1)
        {
            return "Top";
        }

        return visibleTopLogicalRow == maxVisibleTop ? "Bottom" : "Middle";
    }

    internal static Rectangle[] BuildVisualRowSignatureRects(Rectangle listGridRect, int visibleRows)
    {
        var rects = new Rectangle[Math.Max(1, visibleRows)];
        var rowHeight = listGridRect.Height / (double)rects.Length;
        for (var i = 0; i < rects.Length; i++)
        {
            var top = listGridRect.Top + (int)Math.Round(rowHeight * i);
            var bottom = listGridRect.Top + (int)Math.Round(rowHeight * (i + 1));
            rects[i] = Rectangle.FromLTRB(
                listGridRect.Left + 8,
                top + 6,
                listGridRect.Right - 8,
                Math.Max(top + 7, bottom - 6));
        }

        return rects;
    }

    private static System.Drawing.Point ListNeutralPoint(IPanelWindow window, Rectangle listGridRect)
    {
        var bounds = window.ClientScreenRect;
        return new System.Drawing.Point(
            Math.Clamp(listGridRect.Right + 24, bounds.Left + 1, bounds.Right - 2),
            Math.Clamp(listGridRect.Top + (listGridRect.Height / 2), bounds.Top + 1, bounds.Bottom - 2));
    }

    internal static Rectangle SelectionProbeRect(IPanelWindow window, System.Drawing.Point clickPoint)
    {
        var bounds = window.ClientScreenRect;
        const int halfWidth = 72;
        const int halfHeight = 84;
        var left = Math.Clamp(clickPoint.X - halfWidth, bounds.Left, Math.Max(bounds.Left, bounds.Right - 1));
        var top = Math.Clamp(clickPoint.Y - halfHeight, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - 1));
        var right = Math.Clamp(clickPoint.X + halfWidth, left + 1, bounds.Right);
        var bottom = Math.Clamp(clickPoint.Y + halfHeight, top + 1, bounds.Bottom);
        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    internal static bool SameViewport(RowVisualSignature[] before, RowVisualSignature[] after, bool fixedThumb = false)
    {
        if (before.Length == 0 || before.Length != after.Length) return false;
        var distances = before.Zip(after, ViewportContinuity.StationaryDistance).ToArray();
        return (distances.Max() <= RowAdvanceEvaluator.MatchTolerance
            && distances.Average() <= RowAdvanceEvaluator.MovementTolerance)
            || (fixedThumb && ViewportContinuity.StationaryRows(distances, fixedThumb));
    }

    internal static RowVisualSignature[] CaptureRowSignatures(IPanelWindow window, IReadOnlyList<Rectangle> rowSignatureRects)
    {
        if (rowSignatureRects.Count == 0) return [];

        var bounds = rowSignatureRects[0];
        for (var i = 1; i < rowSignatureRects.Count; i++)
        {
            bounds = Rectangle.Union(bounds, rowSignatureRects[i]);
        }

        using var image = window.CaptureStaticFrame(bounds);
        return ReadRowSignatures(image, bounds, rowSignatureRects);
    }

    internal static RowVisualSignature[] ReadRowSignatures(CapturedFrame image, Rectangle bounds,
        IReadOnlyList<Rectangle> rowSignatureRects)
    {
        var signatures = new RowVisualSignature[rowSignatureRects.Count];
        for (var i = 0; i < signatures.Length; i++)
        {
            var rect = rowSignatureRects[i];
            signatures[i] = RowVisualSignatureExtractor.Create(image, new Rectangle(rect.Left - bounds.Left, rect.Top - bounds.Top, rect.Width, rect.Height));
        }

        return signatures;
    }

    // Environment.TickCount64 may report the same value for successive presents.
    // Keep the production wait clock untouched and timestamp observations separately.
    private static long FrameMilliseconds(IPanelWindow window) => window is INavigationWindow nav
        ? (long)(nav.Timestamp * (1000d / Stopwatch.Frequency)) : window.ActiveMilliseconds;

    private static ViewportSignatures CaptureViewportSignatures(IPanelWindow window, Rectangle listGridRect, IReadOnlyList<Rectangle> rowSignatureRects,
        ScanProfile? anchorProfile = null, int? anchorColumn = null, bool staticSample = false
#if SCANNER_202_OBSERVE
        , ObservedScroll202? observe = null, bool release = false, bool moving = false
#else
        , bool measureGrid = false, bool moving = false
#endif
        )
    {
        var bounds = anchorProfile is null ? listGridRect : Rectangle.Intersect(Rectangle.Inflate(listGridRect,
            Math.Max(1, (int)Math.Ceiling(anchorProfile.VisualProbes.SelectionAnchor.CaptureInflatePixels * window.ClientScreenRect.Width / 1920.0)), 0), window.ClientScreenRect);
#if !SCANNER_202_OBSERVE
        // A temporary static GDI fallback has no DXGI sequence. Never arm a
        // grid gesture on that image and then compare it to a DXGI release.
        if (measureGrid) staticSample = false;
#endif
        using var image = staticSample ? window.CaptureStaticFrame(bounds) : window.CaptureFrame(bounds);
        var rows = ReadRowSignatures(image, bounds, rowSignatureRects);
        var geometry = anchorProfile is null ? default : SelectionAnchorGeometry.FromProfile(anchorProfile, window.ClientScreenRect, bounds);
        var view = new ViewportSignatures(
            CreateSignature(image, new Rectangle(listGridRect.X - bounds.X, listGridRect.Y - bounds.Y, listGridRect.Width, listGridRect.Height)),
            rows,
            anchorProfile is null ? null : SelectionAnchorDetector.FindUnique(image,
                geometry, anchorProfile.VisualProbes.SelectionAnchor, anchorColumn),
            anchorProfile is null ? null : CaptureAnchorRowSignatures(image,
                geometry, listGridRect.X - bounds.X, listGridRect.Width),
            image.IsNewFrame,
            image.FrameSequence);
#if SCANNER_202_OBSERVE
        if (observe != null && anchorProfile != null)
            observe.Snapshot(image, geometry, anchorProfile.VisualProbes.SelectionAnchor,
                anchorColumn ?? view.Anchor?.Column, release, window.CaptureGeneration, FrameMilliseconds(window), moving);
#else
        if (measureGrid && image.IsNewFrame && anchorProfile != null &&
            (anchorColumn ?? view.Anchor?.Column) is int column)
        {
            long ms = FrameMilliseconds(window);
            view = view with { Measurement = NavigationVision202.Measure(image, geometry, column,
                anchorProfile.VisualProbes.SelectionAnchor, image.FrameSequence == 0 ? ms + 1 : image.FrameSequence,
                window.CaptureGeneration, ms, moving, view.Anchor) with { Backend = image.BackendName } };
        }
#endif
        return view;
    }

    private static RowScrollVerification VerifyOneRowDown(IReadOnlyList<RowVisualSignature> beforeRows, IReadOnlyList<RowVisualSignature> afterRows)
    {
        var noMove = AverageSignatureDistance(beforeRows, afterRows, [(0, 0), (1, 1), (2, 2), (3, 3)]);
        var oneRow = AverageSignatureDistance(beforeRows, afterRows, [(1, 0), (2, 1), (3, 2)]);
        var twoRows = AverageSignatureDistance(beforeRows, afterRows, [(2, 0), (3, 1)]);
        return new RowScrollVerification(oneRow, noMove, twoRows);
    }

    private static int ScrollTickDelay(ScanProfile profile)
    {
        return Math.Max(Math.Max(1, profile.MinScrollTickDelayMs), profile.ScrollTickDelayMs);
    }

    private static int EffectiveScrollTickDelay(ScanProfile profile, int overrideMilliseconds)
    {
        return overrideMilliseconds > 0
            ? Math.Clamp(overrideMilliseconds, 50, 80)
            : ScrollTickDelay(profile);
    }

    private static int ScrollSmallTickLimit(ScanProfile profile)
    {
        return Math.Max(1, Math.Min(ScrollMaxSmallTicks, Math.Abs(-120 / Math.Max(1, Math.Abs(profile.ScrollTickDelta))) + 2));
    }

    private static int ScrollSingleTickDelay(ScanProfile profile)
    {
        return ScrollTickDelay(profile);
    }

    private static string FormatOptionalMs(double? value)
    {
        return value.HasValue ? value.Value.ToString("F1") : "NA";
    }

    private static string FormatOptionalInt(int? value)
    {
        return value.HasValue ? value.Value.ToString() : "NA";
    }

    private static int AverageSignatureDistance(IReadOnlyList<RowVisualSignature> beforeRows, IReadOnlyList<RowVisualSignature> afterRows, IReadOnlyList<(int Before, int After)> pairs)
    {
        var sum = 0;
        var count = 0;
        foreach (var pair in pairs)
        {
            if (pair.Before < beforeRows.Count && pair.After < afterRows.Count)
            {
                sum += RowVisualSignatureExtractor.Distance(beforeRows[pair.Before], afterRows[pair.After]);
                count++;
            }
        }

        return count == 0 ? int.MaxValue : sum / count;
    }

    private static async Task<ScrollRowsResult> ScrollRowsWithRetryAsync(
        GameWindow window,
        ScanProfile profile,
        Rectangle listGridRect,
        Rectangle rowAlignProbeRect,
        ScrollCalibrationState calibration,
        int rows,
        ScanLog scanLog,
        CancellationToken token)
    {
        var first = await ScrollRowsAsync(window, profile, listGridRect, rowAlignProbeRect, calibration, rows, scanLog, token);
        if (first.Success)
        {
            return first;
        }

        scanLog.Write($"Scroll retry: rows={rows}, firstFailure={first.Message}");
        await Task.Delay(ScrollTickDelay(profile), token);
        var second = await ScrollRowsAsync(window, profile, listGridRect, rowAlignProbeRect, calibration, rows, scanLog, token);
        if (!second.Success)
        {
            scanLog.Write($"Scroll failed after retry: rows={rows}, secondFailure={second.Message}");
        }

        return second;
    }

    private static async Task<ScrollRowsResult> ScrollRowsAsync(
        GameWindow window,
        ScanProfile profile,
        Rectangle listGridRect,
        Rectangle rowAlignProbeRect,
        ScrollCalibrationState calibration,
        int rows,
        ScanLog scanLog,
        CancellationToken token)
    {
        if (rows <= 0)
        {
            return ScrollRowsResult.Ok("no rows requested");
        }

        window.MoveCursor(window.ToScreenPoint(profile.Point("listWheelArea")));
        scanLog.WriteEvent("SCROLL_ROWS_START", $"rows={rows}, calibratedRows={calibration.CalibratedRows}, avgTicks={calibration.AverageTicksPerRow:F2}, listGrid={listGridRect}, rowProbe={rowAlignProbeRect}");
        if (calibration.CalibratedRows >= Math.Max(1, profile.CalibrationRows) && rows > 1 && calibration.AverageTicksPerRow > 0)
        {
            var ticks = Math.Max(1, (int)Math.Round(calibration.AverageTicksPerRow * rows));
            var before = CaptureSignature(window, listGridRect);
            for (var i = 0; i < ticks; i++)
            {
                token.ThrowIfCancellationRequested();
                scanLog.WriteEvent("WHEEL_TICK", $"mode=fast, requestedRows={rows}, tick={i + 1}/{ticks}, delta={profile.ScrollTickDelta}, avgTicks={calibration.AverageTicksPerRow:F2}");
                window.MouseWheel(profile.ScrollTickDelta);
                await Task.Delay(Math.Min(20, Math.Max(1, profile.ScrollTickDelayMs / 4)), token);
            }

            await Task.Delay(Math.Max(40, profile.ScrollTickDelayMs), token);
            var after = CaptureSignature(window, listGridRect);
            var movedDistance = SignatureDistance(before, after);
            await WaitForListStableAsync(window, profile, listGridRect, scanLog, token);
            scanLog.Write($"Scroll fast: rows={rows}, ticks={ticks}, avg={calibration.AverageTicksPerRow:F2}, movedDistance={movedDistance}.");
            return movedDistance > ListMovementTolerance
                ? ScrollRowsResult.Ok($"fast rows={rows}, ticks={ticks}")
                : ScrollRowsResult.Fail($"fast scroll did not move list enough, distance={movedDistance}");
        }

        for (var i = 0; i < rows; i++)
        {
            var result = await ScrollOneRowAsync(window, profile, listGridRect, rowAlignProbeRect, calibration, scanLog, token);
            if (!result.Success)
            {
                return result;
            }
        }

        return ScrollRowsResult.Ok($"slow rows={rows}");
    }

    private static async Task<ScrollRowsResult> ScrollOneRowAsync(
        GameWindow window,
        ScanProfile profile,
        Rectangle listGridRect,
        Rectangle rowAlignProbeRect,
        ScrollCalibrationState calibration,
        ScanLog scanLog,
        CancellationToken token)
    {
        var beforeGrid = CaptureSignature(window, listGridRect);
        var beforeAlign = CaptureSignature(window, rowAlignProbeRect);
        var maxTicks = Math.Max(1, profile.ScrollMaxTicksPerRow);
        scanLog.WriteEvent("SCROLL_ONE_ROW_START", $"maxTicks={maxTicks}, delta={profile.ScrollTickDelta}, calibratedRows={calibration.CalibratedRows}, avgTicks={calibration.AverageTicksPerRow:F2}, beforeGrid={beforeGrid.Hash:X16}, beforeAlign={beforeAlign.Hash:X16}");
        for (var tick = 1; tick <= maxTicks; tick++)
        {
            token.ThrowIfCancellationRequested();
            scanLog.WriteEvent("WHEEL_TICK", $"mode=calibrate-one-row, tick={tick}/{maxTicks}, delta={profile.ScrollTickDelta}");
            window.MouseWheel(profile.ScrollTickDelta);
            await Task.Delay(Math.Max(1, profile.ScrollTickDelayMs), token);

            var currentGrid = CaptureSignature(window, listGridRect);
            var currentAlign = CaptureSignature(window, rowAlignProbeRect);
            var gridDistance = SignatureDistance(beforeGrid, currentGrid);
            var alignDistance = SignatureDistance(beforeAlign, currentAlign);
            if (gridDistance > ListMovementTolerance || alignDistance > ListMovementTolerance)
            {
                await WaitForListStableAsync(window, profile, listGridRect, scanLog, token);
                calibration.Record(tick);
                scanLog.WriteEvent("SCROLL_ONE_ROW_DONE", $"ticks={tick}, gridDistance={gridDistance}, alignDistance={alignDistance}, afterGrid={currentGrid.Hash:X16}, afterAlign={currentAlign.Hash:X16}, avg={calibration.AverageTicksPerRow:F2}, calibratedRows={calibration.CalibratedRows}");
                scanLog.Write($"Scroll one row: ticks={tick}, gridDistance={gridDistance}, alignDistance={alignDistance}, avg={calibration.AverageTicksPerRow:F2}, calibratedRows={calibration.CalibratedRows}.");
                return ScrollRowsResult.Ok($"one row ticks={tick}");
            }
        }

        scanLog.WriteEvent("SCROLL_ONE_ROW_FAIL", $"maxTicks={maxTicks}, delta={profile.ScrollTickDelta}");
        return ScrollRowsResult.Fail($"list did not move after {maxTicks} wheel ticks");
    }

    private static WarehouseHeaderProbeResult ReadWarehouseHeader(
        Bitmap source,
        Rectangle headerRect,
        PaddleOcrRecognizer recognizer,
        WarehousePreflightPolicy policy,
        ScanLog scanLog)
    {
        headerRect = ClampRectangle(headerRect, source.Size);
        if (headerRect.IsEmpty)
        {
            return new WarehouseHeaderProbeResult(false, 0, 4, 0, null, null, false, string.Empty);
        }

        try
        {
            using var header = source.Clone(headerRect, source.PixelFormat);
            var rawOcr = recognizer.Recognize(header, [new CvRect(0, 0, header.Width, header.Height)]);
            var raw = rawOcr.Count > 0
                ? WarehousePreflightEvaluator.EvaluateHeader(rawOcr[0].Text, rawOcr[0].Score, policy)
                : WarehousePreflightEvaluator.EvaluateHeader(string.Empty, 0, policy);
            if (raw.HeaderDetected && raw.InventoryCountDetected)
            {
                scanLog.Write($"Warehouse header OCR raw accepted. text='{SanitizeLogValue(raw.NormalizedText)}', confidence={raw.Confidence:F3}, headerScore={raw.HeaderScore}, inventoryCountDetected=True.");
                return raw;
            }

            using var normalizedImage = VisualProbeEvaluator.NormalizeLuminance(header);
            var normalizedOcr = recognizer.Recognize(normalizedImage, [new CvRect(0, 0, normalizedImage.Width, normalizedImage.Height)]);
            var normalized = normalizedOcr.Count > 0
                ? WarehousePreflightEvaluator.EvaluateHeader(normalizedOcr[0].Text, normalizedOcr[0].Score, policy, usedNormalizedImage: true)
                : WarehousePreflightEvaluator.EvaluateHeader(string.Empty, 0, policy, usedNormalizedImage: true);
            var selected = WarehouseRecovery.MergeReadings(raw, normalized);
            scanLog.Write($"Warehouse header OCR evaluated. rawText='{SanitizeLogValue(raw.NormalizedText)}', rawConfidence={raw.Confidence:F3}, normalizedText='{SanitizeLogValue(normalized.NormalizedText)}', normalizedConfidence={normalized.Confidence:F3}, selected={(selected.UsedNormalizedImage ? "normalized" : "raw")}, headerDetected={selected.HeaderDetected}, headerScore={selected.HeaderScore}, inventoryCountDetected={selected.InventoryCountDetected}.");
            return selected;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            scanLog.Write($"Warehouse header OCR exception: {ex.GetType().Name}: {SanitizeLogValue(ex.Message)}");
            return new WarehouseHeaderProbeResult(false, 0, 4, 0, null, null, false, string.Empty);
        }
    }

    private static async Task<InventoryCountConsensusResult> ReadInventoryCountConsensusAsync(
        GameWindow window,
        WarehouseMonitorPlan plan,
        PaddleOcrRecognizer recognizer,
        WarehousePreflightPolicy policy,
        ScanLog scanLog,
        CancellationToken token, bool maskCount = false)
    {
        var required = Math.Clamp(policy.CountConsensusFrames, 2, 3);
        var maximumAttempts = Math.Clamp(policy.CountMaximumAttempts, required, 5);
        var poll = TimeSpan.FromMilliseconds(Math.Clamp(policy.PollMilliseconds, 100, 1000));
        var votes = new InventoryVotes(required);
        var bestConsensus = 0;
        var confirmedPages = 0;
        var lastWrong = false;
        var limit = maximumAttempts;
        for (var attempt = 1; attempt <= limit; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (!window.IsForeground || !window.GeometryMatches) break;
            var probe = CaptureWarehouseStrongProbe(window, plan, recognizer, policy, scanLog);
            var result = probe.Header;
            var wrong = WarehouseRecovery.WrongCategory(result.NormalizedText);
            if (wrong && lastWrong) return default;
            lastWrong = wrong;
            var healthy = probe.Passed && !wrong;
            if (!healthy)
            {
                votes = new InventoryVotes(required);
                bestConsensus = 0;
                // A late bad frame needs two fresh page confirmations, not
                // permission to reuse the count from before the interruption.
                if (confirmedPages > 0) limit = Math.Min(maximumAttempts + required, Math.Max(limit, attempt + required));
            }
            confirmedPages = healthy ? confirmedPages + 1 : 0;
            if (!maskCount && healthy && result.Confidence >= policy.ExactTitleMinimumConfidence
                && result.InventoryCount is int current && result.InventoryCapacity is int capacity)
            {
                var accepted = votes.Add(current, capacity, !result.HeaderDetected || result.SeparateCount);
                bestConsensus = votes.Best;
                scanLog.WriteEvent("INVENTORY_COUNT_CONSENSUS", $"attempt={attempt}/{limit}, accepted={accepted}, consensusFrames={votes.Best}, detail={!result.HeaderDetected}, separateCount={result.SeparateCount}");
                if (accepted) return new InventoryCountConsensusResult(current, capacity, votes.Best, attempt);
            }
            else
            {
                scanLog.WriteEvent("INVENTORY_COUNT_CONSENSUS", $"attempt={attempt}/{limit}, accepted=False, countDetected={result.InventoryCountDetected}, consensusFrames={bestConsensus}/{required}, normalizedRetry={result.UsedNormalizedImage}, headerScore={result.HeaderScore}");
            }

            if (attempt < limit)
            {
                await Task.Delay(poll, token);
            }
        }

        return new InventoryCountConsensusResult(null, null, bestConsensus, limit, confirmedPages >= 2);
    }

    private WarehouseRecovery BuildRecovery(GameWindow window, ScanProfile profile, Rectangle bounds) =>
        new(_wikiData, new[] { "name", "level", "mainStat" }
            .Select(key => ToLocalRectangle(window.ToScreenRectangle(profile.Rectangle(key)), bounds, bounds.Size)).ToArray());

    private WarehouseMonitorPlan CreateWarehouseMonitorPlan(GameWindow window, ScanProfile profile)
    {
        var headerRect = window.ToScreenRectangle(profile.Rectangle("inventoryCount"));
        var listGridRect = ProfileRectangleOrFallback(
            window,
            profile,
            "listGridRect",
            BuildListGridFallback(window, profile, Math.Max(1, profile.VisibleRows), Math.Max(1, profile.VisibleColumns)));
        var detailRect = window.ToScreenRectangle(profile.Rectangle("detailPanel"));
        var confirmationBounds = Rectangle.Intersect(
            window.ClientScreenRect,
            Rectangle.Union(Rectangle.Union(Rectangle.Inflate(headerRect, headerRect.Width / 16, headerRect.Height / 3), listGridRect), detailRect));
        var driveDiscOffset = window.ToScreenPoint(profile.Point("driveDiscOffset"));
        var driveDiscStepNormalized = profile.Point("driveDiscStep");
        var driveDiscStep = window.ToClientSize(new SizeF(driveDiscStepNormalized.X, driveDiscStepNormalized.Y));
        using var headerImage = window.Capture(headerRect);
        var baseline = WarehousePreflightEvaluator.CreateMonitorSignature(
            headerImage,
            [new Rectangle(Point.Empty, headerImage.Size)]);
        return new WarehouseMonitorPlan(
            headerRect,
            baseline,
            confirmationBounds,
            ToLocalRectangle(headerRect, confirmationBounds, confirmationBounds.Size),
            ToLocalRectangle(listGridRect, confirmationBounds, confirmationBounds.Size),
            ToLocalRectangle(detailRect, confirmationBounds, confirmationBounds.Size),
            new Point(driveDiscOffset.X - confirmationBounds.Left, driveDiscOffset.Y - confirmationBounds.Top),
            driveDiscStep, BuildRecovery(window, profile, confirmationBounds));
    }

    private static WarehouseFastProbe CaptureWarehouseFastProbe(
        GameWindow window,
        WarehouseMonitorPlan plan,
        WarehouseMonitorSignature baseline,
        GameWindow.InputFrame frame)
    {
        var crop = frame.CanUse(window.CaptureGeneration, Stopwatch.GetElapsedTime(frame.Started).TotalMilliseconds)
            ? window.CropCurrent(plan.FastScreenBounds, frame.Sequence, frame.Generation) : null;
        using var image = crop ?? window.CaptureStaticFrame(plan.FastScreenBounds);
        var health = WarehousePreflightEvaluator.EvaluateCaptureHealth(image);
        var signature = health.Passed
            ? WarehousePreflightEvaluator.CreateMonitorSignature(
                image,
                [new Rectangle(Point.Empty, image.Size)])
            : new WarehouseMonitorSignature([]);
        var score = health.Passed
            ? WarehousePreflightEvaluator.CompareMonitorSignature(baseline, signature)
            : 0;
        return new WarehouseFastProbe(health.Passed, score, health, signature);
    }

    private static WarehouseStrongProbe CaptureWarehouseStrongProbe(
        GameWindow window,
        WarehouseMonitorPlan plan,
        PaddleOcrRecognizer recognizer,
        WarehousePreflightPolicy policy,
        ScanLog scanLog)
    {
        using var image = window.Capture(plan.ConfirmationScreenBounds);
        var health = WarehousePreflightEvaluator.EvaluateCaptureHealth(image);
        var header = health.Passed
            ? ReadWarehouseHeader(image, plan.ConfirmationHeaderRect, recognizer, policy, scanLog)
            : default;
        var structure = health.Passed
            ? WarehousePreflightEvaluator.EvaluateStructure(
                image,
                plan.ConfirmationListGridRect,
                plan.ConfirmationDetailPanelRect,
                plan.ConfirmationDriveDiscOffset,
                plan.DriveDiscStep)
            : default;
        var pageConfirmed = health.Passed && plan.Recovery.CheckPage(image, plan.ConfirmationHeaderRect,
            ref header, structure, policy, recognizer, scanLog.Write);
        var headerSignature = health.Passed
            ? WarehousePreflightEvaluator.CreateMonitorSignature(image, [plan.ConfirmationHeaderRect])
            : new WarehouseMonitorSignature([]);
        return new WarehouseStrongProbe(
            pageConfirmed,
            health,
            header,
            structure,
            headerSignature);
    }

    private static Rectangle ToLocalRectangle(Rectangle screenRect, Rectangle captureBounds, Size imageSize) =>
        RelativeIntersection(screenRect, captureBounds, imageSize);

    private static Rectangle CellPatch(GameWindow window, Point center)
    {
        var radius = Math.Clamp((int)Math.Round(36d * window.ClientScreenRect.Height / 1080), 16, 96);
        return new Rectangle(center.X - radius, center.Y - radius, radius * 2 + 1, radius * 2 + 1);
    }

    private static RarityProbe DetectRarityAround(GameWindow window, ScanProfile profile, System.Drawing.Point center)
    {
        using var image = window.Capture(CellPatch(window, center));
        return DetectRarity(profile, image);
    }

    private static RarityProbe DetectRarity(ScanProfile profile, Bitmap image) =>
        DetectRarity(profile, image.Size, image.GetPixel);

    private static RarityProbe DetectRarity(ScanProfile profile, Size size, Func<int, int, Color> pixel)
    {
        var candidates = new[]
        {
            new VisualRarityCandidate("S", profile.Color("rarityS")),
            new VisualRarityCandidate("A", profile.Color("rarityA")),
            new VisualRarityCandidate("B", profile.Color("rarityB")),
        };

        var rarityPolicy = (profile.VisualProbes ?? new VisualProbeOptions()).Rarity ?? new RarityProbePolicy();
        var best = ProbeBestRarity(size, pixel, candidates, FixedRaritySamplePoints(size.Width, size.Height), rarityPolicy);
        if (best.Rarity is not null)
        {
            return best with { FullScan = false };
        }

        best = ProbeBestRarity(size, pixel, candidates, CenterRaritySamplePoints(size.Width, size.Height), rarityPolicy);
        if (best.Rarity is not null)
        {
            return best with { FullScan = false };
        }

        return ProbeBestRarity(size, pixel, candidates, FullRaritySamplePoints(size.Width, size.Height), rarityPolicy) with { FullScan = true };
    }

    private static RarityProbe ProbeBestRarity(
        Size size, Func<int, int, Color> pixel,
        IReadOnlyList<VisualRarityCandidate> candidates,
        IEnumerable<System.Drawing.Point> points,
        RarityProbePolicy policy)
    {
        var result = VisualProbeEvaluator.EvaluateRarity(size, pixel, candidates, points, policy);
        return new RarityProbe(result.Rarity, result.BestColor, result.BestCandidate, result.BestScore, result.SecondScore, result.Margin, FullScan: false);
    }

    private static IEnumerable<System.Drawing.Point> FixedRaritySamplePoints(int width, int height)
    {
        var cx = width / 2;
        var cy = height / 2;
        var inner = Math.Max(4, Math.Min(width, height) / 5);
        yield return new System.Drawing.Point(cx, cy);
        yield return new System.Drawing.Point(cx - inner, cy);
        yield return new System.Drawing.Point(cx + inner, cy);
        yield return new System.Drawing.Point(cx, cy - inner);
        yield return new System.Drawing.Point(cx, cy + inner);
        yield return new System.Drawing.Point(cx - inner, cy - inner);
        yield return new System.Drawing.Point(cx + inner, cy - inner);
        yield return new System.Drawing.Point(cx - inner, cy + inner);
        yield return new System.Drawing.Point(cx + inner, cy + inner);
    }

    private static IEnumerable<System.Drawing.Point> CenterRaritySamplePoints(int width, int height)
    {
        var cx = width / 2;
        var cy = height / 2;
        for (var y = cy - 12; y <= cy + 12; y += 4)
        {
            for (var x = cx - 12; x <= cx + 12; x += 4)
            {
                yield return new System.Drawing.Point(x, y);
            }
        }
    }

    private static IEnumerable<System.Drawing.Point> FullRaritySamplePoints(int width, int height)
    {
        for (var y = 0; y < height; y += 2)
        {
            for (var x = 0; x < width; x += 2)
            {
                yield return new System.Drawing.Point(x, y);
            }
        }
    }

    private static string ColorText(Color color)
    {
        return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    internal static ImageSignature[] CaptureCurrentPanelSignatures(
        IPanelWindow window,
        Rectangle panelRect,
        Rectangle panelChangeProbeRect,
        IReadOnlyList<CvRect> rois)
    {
        var probeScreenRect = PanelProbeScreenRect(panelRect, panelChangeProbeRect);
        using var image = window.CaptureFrame(probeScreenRect);
        var probeRects = BuildPanelChangeProbeRectsForProbe(probeScreenRect, panelRect, rois);
        return CreateSignatures(image, probeRects);
    }

    internal static (ImageSignature[] Signatures, S12EarlyBaseline? EarlyBaseline) CaptureCurrentPanelBaseline(
        IPanelWindow window,
        Rectangle panelRect,
        Rectangle panelChangeProbeRect,
        IReadOnlyList<CvRect> rois)
    {
        var generation = window.CaptureGeneration;
        var probeScreenRect = PanelProbeScreenRect(panelRect, panelChangeProbeRect);
        var captureRect = rois.Count == PanelEarlyCapture201.RequiredRoiCount
            ? panelRect
            : probeScreenRect;
        using var image = window.CaptureFrame(captureRect);
        var probeRects = captureRect == panelRect
            ? TranslateProbeRectsToPanel(
                BuildPanelChangeProbeRectsForProbe(probeScreenRect, panelRect, rois),
                probeScreenRect, panelRect)
            : BuildPanelChangeProbeRectsForProbe(probeScreenRect, panelRect, rois);
        var signatures = CreateSignatures(image, probeRects);
        var earlyBaseline = image is BgraCapturedFrame bgra
            && captureRect == panelRect
            && rois.Count == PanelEarlyCapture201.RequiredRoiCount
            && generation == window.CaptureGeneration
            ? PanelEarlyCapture201.ExtractBaseline(bgra, rois, generation, wasEarlyCaptured: false)
            : null;
        return (signatures, earlyBaseline);
    }

    private static ImageSignature CaptureSignature(GameWindow window, Rectangle rect)
    {
        using var image = window.CaptureFrame(rect);
        return CreateSignature(image, new Rectangle(System.Drawing.Point.Empty, image.Size));
    }

    private static ulong CaptureGridCellFingerprint(GameWindow window, Point clickPoint, PointF step)
    {
        var bounds = window.ClientScreenRect;
        var halfWidth = Math.Clamp((int)Math.Round(Math.Abs(step.X) * 0.22), 16, 32);
        var halfHeight = Math.Clamp((int)Math.Round(Math.Abs(step.Y) * 0.22), 20, 40);
        var rect = Rectangle.Intersect(
            Rectangle.FromLTRB(
                clickPoint.X - halfWidth,
                clickPoint.Y - halfHeight,
                clickPoint.X + halfWidth,
                clickPoint.Y + halfHeight),
            bounds);
        using var image = window.CaptureFrame(rect);
        return RowVisualSignatureExtractor.Create(
            image,
            new Rectangle(Point.Empty, image.Size)).Hash;
    }

    private static ImageSignature CaptureScreenSignature(Rectangle rect)
    {
        using var image = new Bitmap(rect.Width, rect.Height);
        using (var graphics = Graphics.FromImage(image))
        {
            graphics.CopyFromScreen(rect.Location, System.Drawing.Point.Empty, image.Size);
        }

        return CreateSignature(image, new Rectangle(System.Drawing.Point.Empty, image.Size));
    }

    internal static ImageSignature CaptureSelectionSignature(IPanelWindow window, Rectangle rect) =>
        new(0, window.CaptureSelectionSamples(rect), EmphasizeLocalizedChanges: true);

    private static Rectangle[] BuildPanelChangeProbeRectsForProbe(Rectangle probeScreenRect, Rectangle panelRect, IReadOnlyList<CvRect> rois)
    {
        var imageSize = new System.Drawing.Size(probeScreenRect.Width, probeScreenRect.Height);
        var rects = new List<Rectangle>(Math.Max(1, rois.Count));

        foreach (var roi in rois)
        {
            var roiScreenRect = new Rectangle(panelRect.Left + roi.X, panelRect.Top + roi.Y, roi.Width, roi.Height);
            var intersection = Rectangle.Intersect(roiScreenRect, probeScreenRect);
            if (intersection.IsEmpty)
            {
                continue;
            }

            rects.Add(ClampRectangle(new Rectangle(
                intersection.Left - probeScreenRect.Left,
                intersection.Top - probeScreenRect.Top,
                intersection.Width,
                intersection.Height), imageSize));
        }

        if (rects.Count == 0)
        {
            rects.Add(new Rectangle(System.Drawing.Point.Empty, imageSize));
        }

        return rects.ToArray();
    }

    private static Rectangle PanelProbeScreenRect(Rectangle panelRect, Rectangle panelChangeProbeRect)
    {
        var probe = Rectangle.Intersect(panelRect, panelChangeProbeRect);
        return probe.IsEmpty ? panelRect : probe;
    }

    private static Rectangle[] TranslateProbeRectsToPanel(IReadOnlyList<Rectangle> probeRects, Rectangle probeScreenRect, Rectangle panelRect)
    {
        var imageSize = new System.Drawing.Size(panelRect.Width, panelRect.Height);
        var dx = probeScreenRect.Left - panelRect.Left;
        var dy = probeScreenRect.Top - panelRect.Top;
        var translated = new Rectangle[probeRects.Count];
        for (var i = 0; i < translated.Length; i++)
        {
            var rect = probeRects[i];
            translated[i] = ClampRectangle(new Rectangle(rect.Left + dx, rect.Top + dy, rect.Width, rect.Height), imageSize);
        }

        return translated;
    }

    private static Rectangle[] BuildPanelStableProbeRects(Rectangle panelRect, IReadOnlyList<CvRect> rois)
    {
        var imageSize = new System.Drawing.Size(panelRect.Width, panelRect.Height);
        var stableRoiCount = Math.Min(rois.Count, 4);
        var rects = new List<Rectangle>(stableRoiCount);

        for (var i = 0; i < stableRoiCount; i++)
        {
            var roi = rois[i];
            rects.Add(ClampRectangle(new Rectangle(roi.X, roi.Y, roi.Width, roi.Height), imageSize));
        }

        return rects.ToArray();
    }

    private static Rectangle[] BuildTextCoreStableProbeRects(Rectangle panelRect, IReadOnlyList<CvRect> rois)
    {
        var imageSize = new System.Drawing.Size(panelRect.Width, panelRect.Height);
        var rects = new List<Rectangle>(rois.Count);

        foreach (var roi in rois)
        {
            var cropX = (int)Math.Round(roi.Width * 0.06);
            var cropY = (int)Math.Round(roi.Height * 0.18);
            var left = roi.X + cropX;
            var top = roi.Y + cropY;
            var width = Math.Max(4, roi.Width - cropX * 2);
            var height = Math.Max(4, roi.Height - cropY * 2);

            rects.Add(ClampRectangle(new Rectangle(left, top, width, height), imageSize));
        }

        return rects.ToArray();
    }

    private static ImageSignature[] CreateSignatures(CapturedFrame image, IReadOnlyList<Rectangle> rects, ImageSignature[]? reuse = null)
    {
        var signatures = reuse ?? new ImageSignature[rects.Count];
        for (var i = 0; i < signatures.Length; i++)
        {
            signatures[i] = CreateSignature(image, rects[i], reuse?[i].Samples);
        }

        return signatures;
    }

    private static bool AreProbesStable(IReadOnlyList<ImageSignature> previousSignatures, IReadOnlyList<ImageSignature> currentSignatures)
    {
        var count = Math.Min(previousSignatures.Count, currentSignatures.Count);
        for (var i = 0; i < count; i++)
        {
            if (SignatureDistance(previousSignatures[i], currentSignatures[i]) > PanelStableTolerance)
            {
                return false;
            }
        }

        return count > 0;
    }

    private static int ProbeChangeDistance(IReadOnlyList<ImageSignature> previousSignatures, IReadOnlyList<ImageSignature> currentSignatures)
    {
        var count = Math.Min(previousSignatures.Count, currentSignatures.Count);
        if (count == 0 || previousSignatures.Count != currentSignatures.Count)
        {
            return int.MaxValue;
        }

        var maxDistance = 0;
        for (var i = 0; i < count; i++)
        {
            maxDistance = Math.Max(maxDistance, SignatureDistance(previousSignatures[i], currentSignatures[i]));
        }

        return maxDistance;
    }

    private static ImageSignature CreateSignature(Bitmap image, Rectangle rect)
    {
        rect = ClampRectangle(rect, image.Size);
        var samples = new int[SignatureColumns * SignatureRows];
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offset;
        var index = 0;

        for (var row = 0; row < SignatureRows; row++)
        {
            var y = rect.Top + Math.Min(rect.Height - 1, (int)Math.Round((row + 0.5) * rect.Height / SignatureRows));
            for (var col = 0; col < SignatureColumns; col++)
            {
                var x = rect.Left + Math.Min(rect.Width - 1, (int)Math.Round((col + 0.5) * rect.Width / SignatureColumns));
                var color = image.GetPixel(x, y);
                var luma = (color.R * 299 + color.G * 587 + color.B * 114) / 1000;
                samples[index++] = luma;
                hash ^= color.R;
                hash *= prime;
                hash ^= color.G;
                hash *= prime;
                hash ^= color.B;
                hash *= prime;
            }
        }

        return new ImageSignature(hash, samples);
    }

    private static ImageSignature CreateSignature(CapturedFrame image, Rectangle rect, int[]? buffer = null)
    {
        rect = ClampRectangle(rect, image.Size);
        var samples = buffer ?? new int[SignatureColumns * SignatureRows];
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offset;
        var index = 0;

        for (var row = 0; row < SignatureRows; row++)
        {
            var y = rect.Top + Math.Min(rect.Height - 1, (int)Math.Round((row + 0.5) * rect.Height / SignatureRows));
            for (var col = 0; col < SignatureColumns; col++)
            {
                var x = rect.Left + Math.Min(rect.Width - 1, (int)Math.Round((col + 0.5) * rect.Width / SignatureColumns));
                var color = image.GetPixel(x, y);
                var luma = (color.R * 299 + color.G * 587 + color.B * 114) / 1000;
                samples[index++] = luma;
                hash ^= color.R;
                hash *= prime;
                hash ^= color.G;
                hash *= prime;
                hash ^= color.B;
                hash *= prime;
            }
        }

        return new ImageSignature(hash, samples);
    }

    private static int SignatureDistance(ImageSignature left, ImageSignature right)
    {
        if (left.Samples.Length == 0 || right.Samples.Length == 0)
        {
            return left.Hash == right.Hash ? 0 : int.MaxValue;
        }

        return left.EmphasizeLocalizedChanges || right.EmphasizeLocalizedChanges
            ? SelectionVisualProbe.MeasureLocalizedMovement(left.Samples, right.Samples)
            : VisualProbeEvaluator.MeasureLuminanceMovement(left.Samples, right.Samples);
    }

    private static Rectangle RelativeIntersection(Rectangle childScreenRect, Rectangle parentScreenRect, System.Drawing.Size imageSize)
    {
        var intersect = Rectangle.Intersect(childScreenRect, parentScreenRect);
        if (intersect.IsEmpty)
        {
            return new Rectangle(System.Drawing.Point.Empty, imageSize);
        }

        return ClampRectangle(new Rectangle(
            intersect.Left - parentScreenRect.Left,
            intersect.Top - parentScreenRect.Top,
            intersect.Width,
            intersect.Height), imageSize);
    }

    private static async Task<Exception?> DrainOcrAsync(Task[] workers, Task consumer,
        BlockingCollection<DiscCapture> input, BlockingCollection<OcrWorkResult> output,
        Counters counters, ScanLog log)
    {
        var done = Task.WhenAll(workers);
        Exception? failure = null;
        try
        {
            while (!done.IsCompleted)
            {
                try { await done.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (TimeoutException)
                {
                    if (done.IsCompleted) break; // Re-throw a worker timeout via await done.
                    try { log.WriteEvent("OCR_DRAIN_WAIT", $"workers={workers.Count(x => !x.IsCompleted)}, queued={counters.Queued}, completed={counters.Completed}, failed={counters.Failed}"); }
                    catch (Exception ex) when (ScanCheckpoint.StorageError(ex)) { }
                }
            }
            await done;
        }
        catch (Exception ex)
        {
            failure = ex;
            log.Write($"OCR worker failed: {ex}");
        }
        finally
        {
            output.CompleteAdding();
            try
            {
                var abandoned = DisposeQueuedCaptures(input);
                if (abandoned != 0) log.WriteEvent("OCR_QUEUE_DISCARDED", $"count={abandoned}");
                log.WriteEvent("OCR_WORKERS_DONE", $"workers={workers.Length}, error={failure is not null}");
            }
            finally { await consumer; }
        }
        log.WriteEvent("OCR_CONSUMER_DONE", $"queued={counters.Queued}, completed={counters.Completed}, failed={counters.Failed}");
        return failure;
    }

    private Task[] StartOcrWorkers(
        BlockingCollection<DiscCapture> queue,
        BlockingCollection<OcrWorkResult> ocrResults,
        string outputDir,
        ScanOptions options,
        ScanLog scanLog,
        int workerCount,
        int ocrIntraOpThreads,
        Counters counters,
        OcrDiagnosticsWriter diagnostics,
        OcrShadowDatasetWriter? shadowDataset,
        FastOcrShadowRecorder? fastOcrShadow,
        FastOcrAssistEngine? fastOcrAssist,
        FastOcrAssistRecorder? fastOcrAssistRecorder,
        bool normalizedRetryEnabled)
    {
        return Enumerable.Range(1, workerCount)
            .Select(workerId => Task.Run(() => ConsumeOcrWorker(queue, ocrResults, outputDir, options, scanLog, workerId, ocrIntraOpThreads, counters, diagnostics, shadowDataset, fastOcrShadow, fastOcrAssist, fastOcrAssistRecorder, normalizedRetryEnabled)))
            .ToArray();
    }

    internal sealed class OcrWorkerEngine(int threads) : IDisposable
    {
        public PaddleOcrRecognizer Recognizer { get; private set; } = Create(threads);
        private static PaddleOcrRecognizer Create(int count) => new(AppPaths.ModelFile, AppPaths.CharacterDictFile, count);
        public PaddleOcrRecognizer Rebuild()
        {
            var next = Create(threads);
            Recognizer.Dispose();
            return Recognizer = next;
        }
        public void Dispose() => Recognizer.Dispose();
    }

    private static readonly Lazy<StatRules> StopRules = new(() => WikiData.Load().StatRules);

    internal static OcrWorkResult ConfirmLevelStop(DiscCapture capture, IReadOnlyList<OcrResult> text,
        DriveDiscLevel level, OcrResult check, StatRules? rules = null)
    {
        if (level.Current >= 15 || !level.Matches(capture.Rarity) || check.Score < .85f
            || text.Count < 2 || DriveDiscLevel.Parse(text[1].Text) != level
            || DriveDiscLevel.Parse(check.Text) != level
            || DriveDiscCleaner.ConflictsWithLevel(text, capture.Rarity, level, rules ?? StopRules.Value))
            throw new InvalidDataException("非满级停止前复核不一致。");
        return new OcrWorkResult(capture.Index, null, capture.TargetVerificationKind,
            BuildOcrDetail(capture, text), null, capture.Position, StopLevel: level, StopOrdinal: capture.ExpectedOrdinal);
    }

    internal void ConsumeOcrWorker(
        BlockingCollection<DiscCapture> queue,
        BlockingCollection<OcrWorkResult> ocrResults,
        string outputDir,
        ScanOptions options,
        ScanLog scanLog,
        int workerId,
        int ocrIntraOpThreads,
        Counters counters,
        OcrDiagnosticsWriter diagnostics,
        OcrShadowDatasetWriter? shadowDataset,
        FastOcrShadowRecorder? fastOcrShadow,
        FastOcrAssistEngine? fastOcrAssist,
        FastOcrAssistRecorder? fastOcrAssistRecorder,
        bool normalizedRetryEnabled)
    {
        using var engine = new OcrWorkerEngine(ocrIntraOpThreads);
        int healthEpoch = 0;
        var cleaner = new DriveDiscCleaner(_wikiData);
        scanLog.Write($"OCR worker {workerId} started. IntraOpThreads={ocrIntraOpThreads}.");
        while (TryTakeBatch(queue, options.OcrBatchSize, out var batch))
        {
            try
            {
                if (counters.StopOcr)
                {
                    scanLog.Write($"OCR worker {workerId} discarded batch after stop signal. BatchSize={batch.Count}.");
                    break;
                }

                var requested = Volatile.Read(ref counters.HealthEpoch);
                var checkHealth = requested != healthEpoch;
                healthEpoch = requested;
                var recognizer = engine.Recognizer;
                var inputWatch = Stopwatch.StartNew();
                var plans = new FastOcrAssistPlan?[batch.Count];
                PaddleOcrRecognizer.OcrBatchDiagnostics? metrics = null;
                var cleanWatch = new Stopwatch();
                var elapsed = Stopwatch.StartNew();

                PaddleOcrRecognizer.OcrBatchRecognition Recognize()
                {
                    var inputs = new OcrBatchInput[batch.Count];
                    for (var i = 0; i < batch.Count; i++)
                    {
                        var capture = batch[i];
                        try { if (!checkHealth && capture.Rarity != "pending") plans[i] = fastOcrAssist?.Plan(capture.Index, capture.Rarity, capture.Image, capture.Rois); }
                        catch (Exception ex) when (IsolatedOcr.Recoverable(ex))
                        {
                            scanLog.WriteEvent("OCR_ASSIST_BYPASS", $"index={capture.Index}, error={ex.GetType().Name}");
                        }
                        inputs[i] = new OcrBatchInput(capture.Image, plans[i]?.PpOcrRois ?? capture.Rois);
                    }
                    inputWatch.Stop();
                    var recognition = recognizer.RecognizeBatchDetailed(inputs);
                    metrics = recognition.Diagnostics;
                    cleanWatch.Start();
                    return recognition;
                }

                OcrWorkResult Clean(int i, IReadOnlyList<OcrResult> text, bool assisted)
                {
                    var capture = batch[i];
                    if (text.Count != capture.Rois.Length || text.Count is < 4 or > 12 || text.Count % 2 != 0)
                        throw new InvalidDataException("识别字段数量与截图不一致。");
                    if (capture.Rarity == "pending")
                        throw new InvalidDataException("无法确认物品品质。");
                    if (!options.Rarities.Contains(capture.Rarity))
                        throw new InvalidDataException("识别队列中出现未选中的品质。");
                    if (options.StopAtNonLevel15 && DriveDiscLevel.Parse(text[1].Text) is { Current: < 15 } level
                        && level.Matches(capture.Rarity))
                    {
                        // The stop disc is not exported. Confirm its level on the
                        // saved image even if an unrelated stat failed to read.
                        using var crop = capture.Image.Clone(capture.Rois[1], capture.Image.PixelFormat);
                        using var scaled = new Bitmap(crop, crop.Width * 2, crop.Height * 2);
                        var check = recognizer.Recognize(scaled, [new Rectangle(Point.Empty, scaled.Size)]).FirstOrDefault();
                        return ConfirmLevelStop(capture, text, level, check, _wikiData.StatRules);
                    }
                    var export = cleaner.Clean(capture.Index, capture.Rarity, text);
                    if (assisted) TryWriteFastOcrAssist(fastOcrAssistRecorder, plans[i], text, scanLog);
                    TryWriteOcrShadowDataset(shadowDataset, capture, text, export, scanLog);
                    TryWriteFastOcrShadow(fastOcrShadow, capture, text, export, scanLog);
                    return OcrWorkResult.Success(capture.Index, export, capture.TargetVerificationKind, null, capture.Position);
                }

                OcrWorkResult Read(PaddleOcrRecognizer.OcrBatchRecognition batchResult, int i)
                {
                    var raw = batchResult.Results[i];
                    if (raw.Count != (plans[i]?.PpOcrRois.Length ?? batch[i].Rois.Length))
                        throw new InvalidDataException("批量识别返回的字段不完整。");
                    return Clean(i, plans[i]?.Merge(raw) ?? raw, true);
                }

                OcrWorkResult Retry(int i, Exception cause)
                {
                    var capture = batch[i];
                    Interlocked.Increment(ref counters.Retries);
                    scanLog.WriteEvent("OCR_SINGLE_RETRY", $"index={capture.Index}, batchSize={batch.Count}, error={cause.GetType().Name}");
                    IReadOnlyList<OcrResult>? text = null;
                    try
                    {
                        // Retry the saved image with every field, without templates or another game click.
                        text = recognizer.Recognize(capture.Image, capture.Rois);
                        var result = Clean(i, text, false);
                        Interlocked.Increment(ref counters.Recovered);
                        scanLog.WriteEvent("OCR_SINGLE_RECOVERED", $"index={capture.Index}, source=full_panel");
                        return result;
                    }
                    catch (Exception error) when (IsolatedOcr.Recoverable(error))
                    {
                        if (text is not null && capture.Rarity != "pending" && (error is InvalidDataException || normalizedRetryEnabled || NeedsNormalizedOcrRetry(text)))
                        {
                            try
                            {
                                using var image = VisualProbeEvaluator.NormalizeLuminance(capture.Image);
                                var result = Clean(i, recognizer.Recognize(image, capture.Rois), false);
                                Interlocked.Increment(ref counters.Recovered);
                                scanLog.WriteEvent("OCR_SINGLE_RECOVERED", $"index={capture.Index}, source=normalized_panel");
                                return result;
                            }
                            catch (Exception normalized) when (IsolatedOcr.Recoverable(normalized))
                            {
                                scanLog.WriteEvent("OCR_LUMINANCE_RETRY_REJECTED", $"index={capture.Index}, error={normalized.GetType().Name}");
                            }
                        }
                        if (error is Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
                        {
                            // A broken inference session is distinct from an unreadable item.
                            recognizer = engine.Rebuild();
                            scanLog.WriteEvent("OCR_ENGINE_RESTART", $"worker={workerId}, index={capture.Index}");
                            try
                            {
                                var result = Clean(i, recognizer.Recognize(capture.Image, capture.Rois), false);
                                Interlocked.Increment(ref counters.Recovered);
                                return result;
                            }
                            catch (Microsoft.ML.OnnxRuntime.OnnxRuntimeException ex)
                            {
                                throw new InvalidOperationException("重新初始化后识别引擎仍然不可用。", ex);
                            }
                            catch (Exception ex) when (IsolatedOcr.Recoverable(ex))
                            {
                                scanLog.WriteEvent("OCR_RESTART_ITEM_ERROR", $"index={capture.Index}, error={ex.GetType().Name}");
                            }
                        }
                        byte[]? imageBytes = null;
                        try
                        {
                            using var encoded = new MemoryStream();
                            capture.Image.Save(encoded, System.Drawing.Imaging.ImageFormat.Png);
                            imageBytes = encoded.ToArray();
                        }
                        catch (Exception ex) when (IsolatedOcr.Recoverable(ex))
                        {
                            scanLog.WriteEvent("OCR_DIAGNOSTICS_ERROR", $"index={capture.Index}, error={ex.GetType().Name}");
                        }
                        return OcrWorkResult.Failure(capture.Index, capture.TargetVerificationKind,
                            text is null ? BuildBatchErrorDetail(capture, error) : BuildErrorDetail(capture, text, error),
                            error.Message, capture.Position) with { FailureImage = imageBytes };
                    }
                }

                // A missing sequence number must fault the worker and release
                // a blocked producer, never leave a permanent hole in the sorter.
                int published = 0;
                void Publish(OcrWorkResult result)
                {
                    if (result.Index != batch[published].Index)
                        throw new InvalidDataException("OCR 返回的序号与采集记录不符。");
                    ocrResults.Add(result);
                    published++;
                }
                var retries = IsolatedOcr.Run<PaddleOcrRecognizer.OcrBatchRecognition, OcrWorkResult>(
                    batch.Count, Recognize, Read, Retry, Publish, () => counters.StopOcr);
                if (published != batch.Count && !counters.StopOcr)
                    throw new InvalidDataException("OCR 未返回完整批次。");
                cleanWatch.Stop();
                try
                {
                    var backlog = CurrentOcrBacklog(counters);
                    metrics ??= new PaddleOcrRecognizer.OcrBatchDiagnostics(batch.Sum(c => c.Rois.Length),
                        0, 0, 0, 0, 0, elapsed.Elapsed.TotalMilliseconds);
                    diagnostics.Write(workerId, batch.Count, metrics, inputWatch.Elapsed.TotalMilliseconds,
                        cleanWatch.Elapsed.TotalMilliseconds, retries, backlog,
                        plans.Sum(x => x?.FastMatchMs ?? 0), plans.Sum(x => x?.FastAcceptedCount ?? 0),
                        plans.Sum(x => x?.FastRejectedCount ?? 0), metrics.RoiCount);
                }
                catch (IOException error)
                {
                    scanLog.WriteEvent("OCR_DIAGNOSTICS_ERROR", $"worker={workerId}, error={error.GetType().Name}");
                }
            }
            finally
            {
                foreach (var capture in batch)
                {
                    capture.Dispose();
                }
            }
        }

        scanLog.Write($"OCR worker {workerId} stopped.");
    }

    private static bool TryTakeBatch(BlockingCollection<DiscCapture> queue, int maxBatchSize, out List<DiscCapture> batch)
    {
        batch = new List<DiscCapture>(Math.Max(1, maxBatchSize));
        try
        {
            batch.Add(queue.Take());
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        while (batch.Count < maxBatchSize && queue.TryTake(out var next, millisecondsTimeout: 3))
        {
            batch.Add(next);
        }

        return true;
    }

    private static int DisposeQueuedCaptures(BlockingCollection<DiscCapture> queue)
    {
        var count = 0;
        while (queue.TryTake(out var capture))
        {
            capture.Dispose();
            count++;
        }

        return count;
    }

    private static string BuildOcrDetail(DiscCapture capture, IReadOnlyList<OcrResult> ocr)
    {
        var lines = new List<string>
        {
            $"Index: {capture.Index}",
            $"Rarity: {capture.Rarity}",
            $"Rois: {capture.Rois.Length}",
            $"OcrResults: {ocr.Count}",
            "OCR:",
        };
        lines.AddRange(ocr.Select((item, index) => $"{index:D2}: {item.Score:P1} {item.Text}"));
        return string.Join(Environment.NewLine, lines);
    }

    private static void TryWriteOcrShadowDataset(
        OcrShadowDatasetWriter? shadowDataset,
        DiscCapture capture,
        IReadOnlyList<OcrResult> ocr,
        DriveDiscExport export,
        ScanLog scanLog)
    {
        if (shadowDataset is null)
        {
            return;
        }

        try
        {
            shadowDataset.Write(capture.Index, capture.Rarity, capture.Image, capture.Rois, ocr, export);
        }
        catch (Exception ex)
        {
            scanLog.Write($"OCR shadow dataset write failed for index={capture.Index}: {ex.Message}");
        }
    }

    private static void TryWriteFastOcrShadow(
        FastOcrShadowRecorder? fastOcrShadow,
        DiscCapture capture,
        IReadOnlyList<OcrResult> ocr,
        DriveDiscExport export,
        ScanLog scanLog)
    {
        if (fastOcrShadow is null)
        {
            return;
        }

        try
        {
            fastOcrShadow.Write(capture.Index, capture.Rarity, capture.Image, capture.Rois, ocr, export);
        }
        catch (Exception ex)
        {
            scanLog.Write($"Fast OCR shadow write failed for index={capture.Index}: {ex.Message}");
        }
    }

    private static void TryWriteFastOcrAssist(
        FastOcrAssistRecorder? fastOcrAssistRecorder,
        FastOcrAssistPlan? assistPlan,
        IReadOnlyList<OcrResult> ocr,
        ScanLog scanLog)
    {
        if (fastOcrAssistRecorder is null || assistPlan is null)
        {
            return;
        }

        try
        {
            fastOcrAssistRecorder.Write(assistPlan.Decisions, ocr);
        }
        catch (Exception ex)
        {
            scanLog.Write($"Fast OCR assist write failed: {ex.Message}");
        }
    }

    private static string BuildErrorDetail(DiscCapture capture, IReadOnlyList<OcrResult> ocr, Exception ex)
    {
        var lines = new List<string>
        {
            BuildOcrDetail(capture, ocr),
            "Exception:",
            ex.ToString()
        };
        return string.Join(Environment.NewLine, lines);
    }

    private static string BuildExportDetail(DriveDiscExport export)
    {
        return JsonSerializer.Serialize(export, JsonDefaults.Write);
    }

    private static string BuildBatchErrorDetail(DiscCapture capture, Exception ex)
    {
        return string.Join(Environment.NewLine, [
            $"Index: {capture.Index}",
            $"Rarity: {capture.Rarity}",
            $"Rois: {capture.Rois.Length}",
            "Batch OCR exception:",
            ex.ToString()
        ]);
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        TimeSpan timeout,
        TimeSpan interval,
        int confirm,
        CancellationToken token)
    {
        var start = DateTime.UtcNow;
        var count = 0;
        while (DateTime.UtcNow - start < timeout)
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(interval, token);
            if (condition())
            {
                count++;
                if (count >= confirm)
                {
                    return;
                }
            }
            else
            {
                count = 0;
            }
        }

        throw new TimeoutException("等待界面加载超时。");
    }

    private static int CurrentOcrBacklog(Counters counters)
    {
        return Math.Max(
            0,
            Volatile.Read(ref counters.Queued)
            - Volatile.Read(ref counters.Completed)
            - Volatile.Read(ref counters.Failed));
    }

    private static ScannerFailureException InventoryCountOcrFailure(
        string message,
        IReadOnlyDictionary<string, object?>? details = null) => new(
        "inventory_count_ocr_failed",
        "仓库数量识别失败",
        message,
        "请确认游戏为 16:9 窗口模式、左上角驱动仓库数量完整可见，并关闭 HDR、显卡滤镜或 FPS 监控叠层后重试。",
        details);

    private static ScannerFailureException NavigationFailure(
        string message,
        IReadOnlyDictionary<string, object?>? details = null) => new(
        "scan_navigation_failed",
        "驱动盘列表滚动失败",
        message,
        "请保持游戏前台且不要操作鼠标滚轮，然后重新扫描。",
        details);

    private static void Report(IProgress<ScanProgress> progress, Counters counters, string message, DriveDiscExport? item = null, Bitmap? debugImage = null)
    {
        progress.Report(new ScanProgress
        {
            Message = string.IsNullOrWhiteSpace(message) ? "" : $"[{DateTime.Now:HH:mm:ss}] {message}",
            Item = item,
            DebugImage = debugImage,
            Visited = counters.Visited,
            Queued = counters.Queued,
            Completed = counters.Completed,
            Failed = counters.Failed
        });
    }

    internal sealed class DiscCapture : IDisposable
    {
        public int Index { get; }
        public string Rarity { get; }
        public Bitmap Image { get; }
        public CvRect[] Rois { get; }
        public TargetVerificationKind TargetVerificationKind { get; }
        public VerifiedInventoryPosition? Position { get; }
        // Producer-owned count at enqueue time. OCR can lag several rows behind.
        public int? ExpectedOrdinal { get; }

        public DiscCapture(
            int index,
            string rarity,
            Bitmap image,
            CvRect[] rois,
            TargetVerificationKind targetVerificationKind,
            VerifiedInventoryPosition? position = null, int? expectedOrdinal = null)
        {
            ExpectedOrdinal = expectedOrdinal;
            Index = index;
            Rarity = rarity;
            Image = image;
            Rois = rois;
            TargetVerificationKind = targetVerificationKind;
            Position = position;
        }

        public void Dispose()
        {
            Image.Dispose();
        }
    }

    internal static ScanRuntimeState CreateRuntime(ScanOptions options, ScanProfile profile, int queueCapacity)
    {
        var adaptiveTimingActive = options.AdaptiveTiming ?? options.FastMode;
        var panelStability = new PanelStabilitySelector(options.PanelStabilityMode);
        return new ScanRuntimeState(
            adaptiveTimingActive,
            adaptiveTimingActive ? new AdaptiveTimingState() : null,
            adaptiveTimingActive ? new AdaptiveOcrThrottle(queueCapacity) : null,
            panelStability,
            new PanelProbeHealth(),
            new ProfileHealthGate(),
            options.PanelAcceptMode,
            options.PostScrollPanelAcceptMode,
            options.PanelFloorMode,
            Math.Clamp(options.PanelMinAcceptFloorMs, 90, 120),
            Math.Clamp(options.SameRowPanelMinAcceptFloorMs, 100, 120),
            Math.Clamp(options.PostScrollPanelMinAcceptFloorMs, 100, 120),
            EffectiveScrollTickDelay(profile, options.ScrollTickDelayOverrideMs));
    }

    internal sealed record ScanRuntimeState(
        bool AdaptiveTimingActive,
        AdaptiveTimingState? AdaptiveTiming,
        AdaptiveOcrThrottle? OcrThrottle,
        PanelStabilitySelector PanelStability,
        PanelProbeHealth PanelProbeHealth,
        ProfileHealthGate ProfileHealth,
        PanelAcceptMode PanelAcceptMode,
        PostScrollPanelAcceptMode PostScrollPanelAcceptMode,
        PanelFloorMode PanelFloorMode,
        int PanelMinAcceptFloorMs,
        int SameRowPanelMinAcceptFloorMs,
        int PostScrollPanelMinAcceptFloorMs,
        int EffectiveScrollTickDelayMs)
    {
        public string VisualProfileId { get; set; } = "";
        public bool FastModeActive { get; set; }
        public bool ShiftedVisualEnvironment { get; set; }
        public FastOcrAssistEngine? FastOcrAssist { get; set; }
        internal bool IsSpeed201EnvironmentEligible(IPanelWindow window) =>
            Speed201EnvironmentGate.IsEligible(
                FastModeActive,
                string.Equals(window.ActiveCaptureMode, "dxgi", StringComparison.OrdinalIgnoreCase),
                window.ActiveFrameBackend,
                window.ClientScreenRect.Width,
                window.ClientScreenRect.Height,
                window.Dpi,
                VisualProfileId,
                ShiftedVisualEnvironment,
                ProfileHealth.ForceSafePanel,
                PanelProbeHealth.ForceSafe,
                FastOcrAssist?.DisabledByHealth == true);
        public SelectionAnchorSettings Anchor { get; set; } = new(SelectionAnchorMode.Off, "default", new(), false);
        public VerifiedInventoryTraversal? Positions { get; set; }
        public ViewportContinuity? Continuity { get; set; }
        public PanelGeometry? Layout { get; set; }
        public ImageSignature[]? LastQueuedPanel { get; set; }
        public int? LastPanelEpoch { get; set; }
        public ScanPacingPolicy Pacing { get; } = new();
        public PaddleOcrRecognizer? QualityRecognizer { get; set; }
        public int GridChecks, GridCrops;
        public int QualityReads { get; set; }
        public TimeSpan GridTime;
        public TimeSpan QualityTime { get; set; }
#if SCANNER_201_OBSERVE
        public PanelObservation201Sink? Observe201 { get; set; }
        public NavigationObservation201Sink? NavObserve201 { get; set; }
#endif
#if SCANNER_202_OBSERVE
        public NavigationObservation202Sink? NavObserve202 { get; set; }
#endif
    }

    private static bool NeedsNormalizedOcrRetry(IReadOnlyList<OcrResult> ocr)
    {
        return ocr.Any(result => string.IsNullOrWhiteSpace(result.Text) || result.Score < 0.45f);
    }

    private static string SanitizeLogValue(string value)
    {
        return value.Replace('\r', ' ').Replace('\n', ' ').Replace(',', ';');
    }

    internal enum PanelStabilitySource
    {
        Panel,
        TextCore
    }

    internal sealed record PanelStabilityDecision(PanelStabilitySource Source, string SourceName, string Reason);

    internal sealed class PanelProbeHealth
    {
        private const int WarmupItems = 12;
        private const int ZeroChangeLimit = 3;
        private int _items;
        private int _zeroChangeItems;
        private bool _logged;

        public bool ForceSafe { get; private set; }

        public void Observe(double? changeMilliseconds, PanelAcceptMode effectivePanelAcceptMode, Action<string> log)
        {
            if (ForceSafe || _items >= WarmupItems)
            {
                return;
            }

            if (effectivePanelAcceptMode != PanelAcceptMode.AdaptiveEarlyFullRoi)
            {
                return;
            }

            _items++;
            if (changeMilliseconds is <= 0.1)
            {
                _zeroChangeItems++;
            }

            if (_zeroChangeItems < ZeroChangeLimit)
            {
                return;
            }

            ForceSafe = true;
            if (!_logged)
            {
                _logged = true;
                log($"PANEL_PROBE_DEGRADED_SAFE_MODE warmupItems={_items}, zeroChangeItems={_zeroChangeItems}, threshold={ZeroChangeLimit}, action=force_panel_accept_safe_for_scan");
                log($"PROFILE_HEALTH_DEGRADED source=panel_probe, warmupItems={_items}, zeroChangeItems={_zeroChangeItems}, threshold={ZeroChangeLimit}, action=force_panel_accept_safe_for_scan");
            }
        }
    }

    internal sealed class ProfileHealthGate
    {
        private const int PanelWarmupItems = 12;
        private const int OverlapWarmupScrolls = 12;
        private const double PanelWaitAverageThresholdMs = 260;
        private const double CaptureAverageThresholdMs = 90;
        private const double AmbiguousOverlapThresholdRate = 0.50;

        private int _panelItems;
        private double _panelWaitTotalMs;
        private double _captureTotalMs;
        private int _overlapScrolls;
        private int _overlapAmbiguous;
        private bool _panelLogged;
        private bool _overlapLogged;

        public bool ForceSafePanel { get; private set; }

        public void ObservePanel(double panelWaitMilliseconds, double captureMilliseconds, Action<string> log)
        {
            if (_panelItems >= PanelWarmupItems)
            {
                return;
            }

            _panelItems++;
            _panelWaitTotalMs += panelWaitMilliseconds;
            _captureTotalMs += captureMilliseconds;
            if (_panelItems < PanelWarmupItems)
            {
                return;
            }

            var panelWaitAverage = _panelWaitTotalMs / _panelItems;
            var captureAverage = _captureTotalMs / _panelItems;
            if (panelWaitAverage > PanelWaitAverageThresholdMs || captureAverage > CaptureAverageThresholdMs)
            {
                ForceSafePanel = true;
                if (!_panelLogged)
                {
                    _panelLogged = true;
                    log($"PROFILE_HEALTH_DEGRADED source=panel_capture, warmupItems={_panelItems}, panelWaitAvgMs={panelWaitAverage:F1}, captureAvgMs={captureAverage:F1}, panelWaitThresholdMs={PanelWaitAverageThresholdMs:F1}, captureThresholdMs={CaptureAverageThresholdMs:F1}, action=force_panel_accept_safe_for_scan");
                }
            }
            else
            {
                log($"PROFILE_HEALTH_OK source=panel_capture, warmupItems={_panelItems}, panelWaitAvgMs={panelWaitAverage:F1}, captureAvgMs={captureAverage:F1}, panelWaitThresholdMs={PanelWaitAverageThresholdMs:F1}, captureThresholdMs={CaptureAverageThresholdMs:F1}");
            }
        }

        public void ObserveOverlap(bool ambiguous, Action<string> log)
        {
            if (_overlapScrolls >= OverlapWarmupScrolls)
            {
                return;
            }

            _overlapScrolls++;
            if (ambiguous)
            {
                _overlapAmbiguous++;
            }

            if (_overlapScrolls < OverlapWarmupScrolls)
            {
                return;
            }

            var rate = _overlapAmbiguous / (double)_overlapScrolls;
            if (rate > AmbiguousOverlapThresholdRate)
            {
                ForceSafePanel = true;
                if (!_overlapLogged)
                {
                    _overlapLogged = true;
                    log($"PROFILE_HEALTH_DEGRADED source=overlap_signature, warmupScrolls={_overlapScrolls}, ambiguous={_overlapAmbiguous}, ambiguousRate={rate:F3}, threshold={AmbiguousOverlapThresholdRate:F3}, action=force_panel_accept_safe_for_scan");
                }
            }
            else
            {
                log($"PROFILE_HEALTH_OK source=overlap_signature, warmupScrolls={_overlapScrolls}, ambiguous={_overlapAmbiguous}, ambiguousRate={rate:F3}, threshold={AmbiguousOverlapThresholdRate:F3}");
            }
        }
    }

    internal sealed class PanelStabilitySelector
    {
        public const int DefaultWarmupItems = 12;
        public const int MinimumTextCoreGainMilliseconds = 15;

        private readonly PanelStabilityMode _requestedMode;
        private readonly int _warmupItems;
        private readonly List<PanelStabilitySample> _samples = new();
        private bool _safetyFallback;

        public PanelStabilitySelector(PanelStabilityMode requestedMode, int warmupItems = DefaultWarmupItems)
        {
            _requestedMode = requestedMode;
            _warmupItems = Math.Max(1, warmupItems);
        }

        public PanelStabilityDecision Resolve()
        {
            if (_requestedMode == PanelStabilityMode.Panel)
            {
                return new PanelStabilityDecision(PanelStabilitySource.Panel, "panel", "configured_panel");
            }

            if (_requestedMode == PanelStabilityMode.TextCore)
            {
                return new PanelStabilityDecision(PanelStabilitySource.TextCore, "text-core", "configured_text_core");
            }

            if (_safetyFallback)
            {
                return new PanelStabilityDecision(PanelStabilitySource.Panel, "panel", "panel_fallback_safety");
            }

            if (_samples.Count < _warmupItems)
            {
                return new PanelStabilityDecision(PanelStabilitySource.Panel, "panel", "panel_fallback_warmup");
            }

            var panelAverage = _samples.Average(sample => sample.PanelStableMilliseconds);
            var textAverage = _samples.Average(sample => sample.TextCoreStableMilliseconds);
            var panelP90 = Percentile(_samples.Select(sample => sample.PanelStableMilliseconds), 0.90);
            var textP90 = Percentile(_samples.Select(sample => sample.TextCoreStableMilliseconds), 0.90);
            if (textAverage + MinimumTextCoreGainMilliseconds < panelAverage && textP90 <= panelP90)
            {
                return new PanelStabilityDecision(PanelStabilitySource.TextCore, "text-core", "text_core_selected");
            }

            return new PanelStabilityDecision(PanelStabilitySource.Panel, "panel", "panel_fallback_no_gain");
        }

        public void Observe(double? panelStableMilliseconds, double? textCoreStableMilliseconds, string sourceName, string reason)
        {
            if (_requestedMode != PanelStabilityMode.Auto)
            {
                return;
            }

            if (reason == "panel_fallback_safety")
            {
                _safetyFallback = true;
                return;
            }

            if (string.Equals(sourceName, "text-core", StringComparison.OrdinalIgnoreCase)
                && (panelStableMilliseconds is null || panelStableMilliseconds <= 0))
            {
                return;
            }

            if (panelStableMilliseconds is not > 0 || textCoreStableMilliseconds is not > 0)
            {
                return;
            }

            _samples.Add(new PanelStabilitySample(panelStableMilliseconds.Value, textCoreStableMilliseconds.Value));
            if (_samples.Count > 96)
            {
                _samples.RemoveAt(0);
            }
        }

        public void MarkSafetyFallback()
        {
            if (_requestedMode == PanelStabilityMode.Auto)
            {
                _safetyFallback = true;
            }
        }

        private static double Percentile(IEnumerable<double> values, double percentile)
        {
            var sorted = values
                .Where(value => !double.IsNaN(value) && !double.IsInfinity(value))
                .OrderBy(value => value)
                .ToArray();
            if (sorted.Length == 0)
            {
                return 0;
            }

            var index = Math.Clamp((int)Math.Ceiling(sorted.Length * percentile) - 1, 0, sorted.Length - 1);
            return sorted[index];
        }

        private readonly record struct PanelStabilitySample(double PanelStableMilliseconds, double TextCoreStableMilliseconds);
    }

    internal readonly record struct OverlapRowCandidate(int LogicalRow, int VisualRow);

    private readonly record struct RarityProbe(
        string? Rarity,
        Color BestColor,
        string BestCandidate,
        int BestScore,
        int SecondScore,
        int Margin,
        bool FullScan);

    internal sealed partial class ScanLog : IDisposable
    {
        private readonly object _sync = new();
        private readonly StreamWriter _writer;
        private readonly string _directory;
        private int _eventId;

        public ScanLog(string path)
        {
            _directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            _writer = new StreamWriter(path, append: false) { AutoFlush = false };
        }

        public void SaveNavigationFailure(GameWindow window, Rectangle grid, int top)
        {
            try
            {
                var name = $"navigation-failure-top-{top}.png";
                if (SaveListSnapshot(window, grid, name, logAnchorEvent: false))
                {
                    WriteEvent("NAVIGATION_FAILURE_FRAME", $"file={name}, visibleTopLogicalRow={top}");
                }
            }
            catch (Exception ex) { WriteEvent("NAVIGATION_FAILURE_FRAME_UNAVAILABLE", $"reason={ex.GetType().Name}"); }
        }

        public bool SaveListSnapshot(INavigationWindow window, Rectangle grid, string name, bool logAnchorEvent = true)
        {
            try
            {
                using var image = window.Capture(grid);
                image.Save(Path.Combine(_directory, name), System.Drawing.Imaging.ImageFormat.Png);
                if (logAnchorEvent)
                {
                    WriteEvent("ANCHOR_BASELINE_SNAPSHOT", $"file={name}");
                }
                return true;
            }
            catch (Exception ex)
            {
                WriteEvent("ANCHOR_BASELINE_SNAPSHOT_UNAVAILABLE", $"file={name}, reason={ex.GetType().Name}");
                return false;
            }
        }

        public void Write(string message)
        {
            lock (_sync)
            {
                _writer.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}");
                _writer.Flush();
            }
        }

        public void WriteEvent(string kind, string message)
        {
            lock (_sync)
            {
                _eventId++;
                _writer.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] EVENT #{_eventId:000000} {kind}: {message}");
                if (_eventId % 64 == 0)
                {
                    _writer.Flush();
                }
            }
        }

        public void Dispose()
        {
            _writer.Flush();
            _writer.Dispose();
#if SCANNER_202_OBSERVE
            WriteAlignmentReport();
#endif
        }
    }

    private sealed class ScrollCalibrationState
    {
        public ScrollCalibrationState(ImageSignature initialSignature)
        {
            InitialSignature = initialSignature;
        }

        public ImageSignature InitialSignature { get; }
        public int CalibratedRows { get; private set; }
        public double AverageTicksPerRow { get; private set; }

        public void Record(int ticks)
        {
            CalibratedRows++;
            AverageTicksPerRow = ((AverageTicksPerRow * (CalibratedRows - 1)) + ticks) / CalibratedRows;
        }
    }

    private sealed class WarehouseContextGuard
    {
        private readonly object _sync = new();
        private readonly GameWindow _window;
        private readonly WarehouseMonitorPlan _plan;
        private readonly WarehousePreflightPolicy _policy;
        private readonly PaddleOcrRecognizer _recognizer;
        private readonly ScanLog _scanLog;
        private readonly WarehouseInputGuardState _state;
        private WarehouseFastProbe _lastFastProbe;
        private WarehouseStrongProbe _lastStrongProbe;

        public WarehouseContextGuard(
            GameWindow window,
            WarehouseMonitorPlan plan,
            WarehousePreflightPolicy policy,
            PaddleOcrRecognizer recognizer,
            ScanLog scanLog)
        {
            _window = window;
            _plan = plan;
            _policy = policy;
            _recognizer = recognizer;
            _scanLog = scanLog;
            PollMilliseconds = Math.Clamp(policy.MonitorPollMilliseconds, 100, 1000);
            RequiredFailureFrames = Math.Clamp(policy.MonitorFailureFrames, 2, 5);
            MinimumScore = Math.Clamp(policy.MonitorMinimumScore, 1, 100);
            _state = new WarehouseInputGuardState(
                Math.Clamp(policy.MonitorMaximumAgeMilliseconds, 100, 2000),
                RequiredFailureFrames,
                plan.FastBaseline);
            _lastFastProbe = new WarehouseFastProbe(true, 100, default, plan.FastBaseline);
        }

        public int PollMilliseconds { get; }
        public int RequiredFailureFrames { get; }
        public int MinimumScore { get; }

        private bool _forceConfirmation;
        public void Invalidate() => _forceConfirmation = true;

        public void EnsureHealthy(GameWindow.InputFrame frame)
        {
            lock (_sync)
            {
                if (!_forceConfirmation && _state.IsFresh())
                {
                    return;
                }

                _lastFastProbe = CaptureWarehouseFastProbe(_window, _plan, _state.FastBaseline, frame);
                if (!_forceConfirmation && _state.AcceptFast(
                    _lastFastProbe.CaptureHealthy,
                    _lastFastProbe.Score,
                    MinimumScore))
                {
                    return;
                }

                _scanLog.WriteEvent(
                    "WAREHOUSE_INPUT_GUARD_FAST",
                    $"passed=False, score={_lastFastProbe.Score}, requiredScore={MinimumScore}, captureHealthy={_lastFastProbe.CaptureHealthy}, captureScore={_lastFastProbe.Health.Score}");
                _state.BeginStrongConfirmation();
                while (true)
                {
                    _lastStrongProbe = CaptureWarehouseStrongProbe(
                        _window,
                        _plan,
                        _recognizer,
                        _policy,
                        _scanLog);
                    if (_state.AcceptStrong(
                        _lastStrongProbe.Passed,
                        _lastStrongProbe.HeaderSignature))
                    {
                        _forceConfirmation = false;
                        _scanLog.WriteEvent(
                            "WAREHOUSE_INPUT_GUARD_CONFIRM",
                            $"passed=True, confirmationFailures=0/{RequiredFailureFrames}, captureHealthy={_lastStrongProbe.Health.Passed}, headerDetected={_lastStrongProbe.Header.HeaderDetected}, headerScore={_lastStrongProbe.Header.HeaderScore}, gridStructureScore={_lastStrongProbe.Structure.GridStructureScore}, layoutScore={_lastStrongProbe.Structure.LayoutScore}, baselineRebuilt=True");
                        return;
                    }

                    _scanLog.WriteEvent(
                        "WAREHOUSE_INPUT_GUARD_CONFIRM",
                        $"passed=False, confirmationFailures={_state.StrongFailures}/{RequiredFailureFrames}, captureHealthy={_lastStrongProbe.Health.Passed}, headerDetected={_lastStrongProbe.Header.HeaderDetected}, headerScore={_lastStrongProbe.Header.HeaderScore}, gridStructureScore={_lastStrongProbe.Structure.GridStructureScore}, layoutScore={_lastStrongProbe.Structure.LayoutScore}");
                    if (_state.ShouldBlock)
                    {
                        _scanLog.Write($"Warehouse input guard blocked input after {_state.StrongFailures} strong confirmation failures.");
                        throw CreateFailureCore();
                    }

                    Thread.Sleep(PollMilliseconds);
                }
            }
        }

        private ScannerFailureException CreateFailureCore()
        {
            var details = new Dictionary<string, object?>
            {
                ["preflightState"] = "warehouse_context_lost",
                ["fastScore"] = Math.Clamp(_lastFastProbe.Score, 0, 100),
                ["headerScore"] = Math.Clamp(_lastStrongProbe.Header.HeaderScore, 0, 100),
                ["gridStructureScore"] = Math.Clamp(_lastStrongProbe.Structure.GridStructureScore, 0, 100),
                ["layoutScore"] = Math.Clamp(_lastStrongProbe.Structure.LayoutScore, 0, 100),
                ["confirmationFailures"] = _state.StrongFailures,
                ["stableFrames"] = 0,
                ["requiredStableFrames"] = RequiredFailureFrames,
                ["captureMode"] = _window.ActiveCaptureMode,
                ["clientWidth"] = _window.ClientScreenRect.Width,
                ["clientHeight"] = _window.ClientScreenRect.Height,
                ["dpi"] = _window.Dpi
            };
            return new ScannerFailureException(
                "warehouse_context_lost",
                "无法确认驱动盘仓库界面",
                "扫描期间无法继续确认驱动盘仓库界面，已在下一次输入前停止。",
                "请确保游戏可见、未被遮挡并停留在背包中的驱动盘页面后重试。",
                details);
        }
    }

    internal sealed class WarehouseInputGuardState
    {
        private readonly long _maximumAgeTicks;
        private readonly int _requiredStrongFailures;
        private long _lastHealthyTimestamp;

        public WarehouseInputGuardState(
            int maximumAgeMilliseconds,
            int requiredStrongFailures,
            WarehouseMonitorSignature fastBaseline)
        {
            _maximumAgeTicks = (long)Math.Ceiling(
                Math.Max(1, maximumAgeMilliseconds) / 1000d * Stopwatch.Frequency);
            _requiredStrongFailures = Math.Max(1, requiredStrongFailures);
            _lastHealthyTimestamp = Stopwatch.GetTimestamp();
            FastBaseline = fastBaseline;
        }

        public WarehouseMonitorSignature FastBaseline { get; private set; }
        public int StrongFailures { get; private set; }
        public bool ShouldBlock => StrongFailures >= _requiredStrongFailures;

        public bool IsFresh() => Stopwatch.GetTimestamp() - _lastHealthyTimestamp <= _maximumAgeTicks;

        public bool AcceptFast(bool captureHealthy, int score, int minimumScore)
        {
            if (!captureHealthy || score < minimumScore)
            {
                return false;
            }

            MarkHealthy();
            return true;
        }

        public bool AcceptStrong(bool passed, WarehouseMonitorSignature headerSignature)
        {
            if (!passed)
            {
                StrongFailures++;
                return false;
            }

            FastBaseline = headerSignature;
            MarkHealthy();
            return true;
        }

        private void MarkHealthy()
        {
            StrongFailures = 0;
            _lastHealthyTimestamp = Stopwatch.GetTimestamp();
        }

        public void BeginStrongConfirmation()
        {
            StrongFailures = 0;
        }

    }

    private readonly record struct InventoryCountConsensusResult(
        int? InventoryCount,
        int? InventoryCapacity,
        int ConsensusFrames,
        int Attempts,
        bool PageStable = false);

    private readonly record struct WarehouseFastProbe(
        bool CaptureHealthy,
        int Score,
        CaptureHealthResult Health,
        WarehouseMonitorSignature Signature);

    private readonly record struct WarehouseStrongProbe(
        bool Passed,
        CaptureHealthResult Health,
        WarehouseHeaderProbeResult Header,
        WarehouseStructureProbeResult Structure,
        WarehouseMonitorSignature HeaderSignature);

    internal readonly record struct ImageSignature(
        ulong Hash,
        int[] Samples,
        bool EmphasizeLocalizedChanges = false,
        byte[]? Text = null, int Generation = -1);

    private readonly record struct ViewportSignatures(ImageSignature Grid, RowVisualSignature[] Rows, SelectionAnchorObservation? Anchor = null,
        RowVisualSignature[]? AnchorRows = null, bool IsNewFrame = true, long FrameSequence = 0)
    {
        public NavigationVision202.Frame? Measurement { get; init; }
    }

    private readonly record struct SafeBandMoveResult(int VisibleTopLogicalRow, bool Scrolled);

    private readonly record struct RowScrollVerification(int OneRowScore, int NoMoveScore, int TwoRowScore);

    private readonly record struct OverlapGapCoverage(bool Safe, int[] CoveredRows, int[] MissingRows);

    internal readonly record struct ScrollbarThumbProbe(
        bool Found,
        int StartY,
        int EndY,
        int CenterX,
        int CenterY,
        bool IsNewFrame = true,
        long FrameSequence = 0, bool SameFrame = false);

    private static Rectangle ScrollbarProbeBounds(IPanelWindow window, ScanProfile profile)
    {
        var top = window.ToScreenPoint(profile.Point("scrollBarTop"));
        var bottom = window.ToScreenPoint(profile.Point("scrollBarBottom"));
        return new Rectangle(top.X - 2, Math.Min(top.Y, bottom.Y), 5, Math.Abs(top.Y - bottom.Y) + 1);
    }

    private static ScrollbarThumbProbe CaptureScrollbarThumbProbe(IPanelWindow window, ScanProfile profile, long viewportSequence = 0, int generation = -1)
    {
        var bounds = ScrollbarProbeBounds(window, profile);
        var expected = profile.Color("scrollBar");
        var tolerance = Math.Max(0, profile.ColorTolerance);
        var crop = window.CropCurrent(bounds, viewportSequence, generation);
        using var image = crop ?? window.CaptureStaticFrame(bounds);
        // A matched crop can only confirm the corresponding fresh viewport once.
        var fresh = image.IsNewFrame || (viewportSequence > 0 && image.FrameSequence == viewportSequence
            && generation == window.CaptureGeneration && crop is not null);
        return ReadScrollbarThumb(image, bounds, expected, tolerance, fresh) with { SameFrame = crop is not null };
    }

    internal static ScrollbarThumbProbe ReadScrollbarThumb(CapturedFrame image, Rectangle bounds,
        Color expected, int tolerance, bool fresh, Point imageOffset = default)
    {
        // Run markers refer to pixels in the crop. Screen Y may legitimately be -1.
        int bestStart = -1, bestEnd = -1;
        var bestCenterX = bounds.Left + bounds.Width / 2;
        var currentStart = -1;
        var currentXCounts = new int[bounds.Width];

        void CompleteRun(int endY)
        {
            if (currentStart < 0)
            {
                return;
            }

            if (bestStart < 0 || endY - currentStart > bestEnd - bestStart)
            {
                bestStart = currentStart;
                bestEnd = endY;
                long weightedX = 0;
                var matchedPixels = 0;
                for (var x = 0; x < currentXCounts.Length; x++)
                {
                    weightedX += (long)x * currentXCounts[x];
                    matchedPixels += currentXCounts[x];
                }

                bestCenterX = bounds.Left + (matchedPixels > 0
                    ? (int)Math.Round(weightedX / (double)matchedPixels, MidpointRounding.AwayFromZero)
                    : bounds.Width / 2);
            }

            currentStart = -1;
            Array.Clear(currentXCounts);
        }

        for (var localY = 0; localY < bounds.Height; localY++)
        {
            var matched = false;
            for (var localX = 0; localX < bounds.Width; localX++)
            {
                if (image.GetPixel(imageOffset.X + localX, imageOffset.Y + localY).IsCloseTo(expected, tolerance))
                {
                    matched = true;
                    currentXCounts[localX]++;
                }
            }

            if (matched)
            {
                currentStart = currentStart < 0 ? localY : currentStart;
            }
            else
            {
                CompleteRun(localY - 1);
            }
        }

        CompleteRun(bounds.Height - 1);
        return bestStart < 0
            ? new ScrollbarThumbProbe(false, 0, 0, 0, 0, fresh, image.FrameSequence)
            : new ScrollbarThumbProbe(true, bounds.Top + bestStart, bounds.Top + bestEnd, bestCenterX,
                bounds.Top + (bestStart + bestEnd) / 2, fresh, image.FrameSequence);
    }

    private static int? ScrollbarDelta(ScrollbarThumbProbe before, ScrollbarThumbProbe after) =>
        before.Found && after.Found ? after.CenterY - before.CenterY : null;

    private static double ScrollbarPixelsPerLogicalRow(
        IPanelWindow window,
        ScanProfile profile,
        ScrollbarThumbProbe thumb,
        int maxVisibleTop)
    {
        if (!thumb.Found || maxVisibleTop <= 1)
        {
            return 0;
        }

        var top = window.ToScreenPoint(profile.Point("scrollBarTop"));
        var bottom = window.ToScreenPoint(profile.Point("scrollBarBottom"));
        var thumbHeight = Math.Max(1, thumb.EndY - thumb.StartY + 1);
        var halfThumb = (thumbHeight - 1) / 2.0;
        var minimumCenter = Math.Min(top.Y, bottom.Y) + halfThumb;
        var maximumCenter = Math.Max(top.Y, bottom.Y) - halfThumb;
        return Math.Max(0, maximumCenter - minimumCenter) / (maxVisibleTop - 1);
    }

}
