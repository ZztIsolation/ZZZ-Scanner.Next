using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Core;

namespace ZZZScannerNext.Scanning;

public static partial class ScanBenchmark
{
    private const double RecommendationBaselineCompletedPerSecond = 3.593;
    private const double RecommendationMinimumP10CompletedPerSecond = 3.65;
    private const double RecommendationMinimumAverageGainPercent = 5.0;

    private static readonly Regex EventRegex = new(
        @"^\[(?<timestamp>[^\]]+)\].*EVENT #\d+ (?<kind>[A-Z_]+): (?<detail>.*)$",
        RegexOptions.Compiled);

    private static readonly Regex CellClickRegex = new(
        @"col=(?<col>\d+)/(?<max>\d+)",
        RegexOptions.Compiled);

    private static readonly Regex SafeBandPositionRegex = new(
        @"logicalRow=(?<logical>\d+).*?visualRow=(?<visual>\d+).*?visibleTopLogicalRow=(?<top>\d+).*?state=(?<state>[A-Za-z]+)",
        RegexOptions.Compiled);

    private static readonly Regex CellTimingRegex = new(
        @"CELL_TIMING: index=(?<index>\d+).*?(?:afterScroll=(?<afterScroll>True|False), postScrollFirstCell=(?<postScrollFirst>True|False), )?panelWaitMs=(?<panel>[\d.]+), enqueueWaitMs=(?<enqueue>[\d.]+), fallback=(?<fallback>True|False), visibleRois=(?<visible>\d+)/(?<total>\d+), totalMs=(?<cellTotal>[\d.]+)(?:, panelFrames=(?<frames>\d+), changeMs=(?<change>[\d.]+|NA)(?:, selectionChangeMs=(?<selection>[\d.]+|NA))?, fullRoiMs=(?<fullRoi>[\d.]+|NA), stableMs=(?<stable>[\d.]+|NA)(?:, panelTextStableMs=(?<textStable>[\d.]+|NA), panelStableSource=(?<stableSource>[^,]+), panelStabilityReason=(?<stabilityReason>[^,]+)(?:, targetSelectionStableFrames=(?<targetSelectionStableFrames>\d+), targetVerificationKind=(?<targetVerificationKind>[^,]+))?, rarityProbeMs=(?<rarityProbe>[\d.]+), selectionProbeMs=(?<selectionProbe>[\d.]+))?(?:, captureMs=(?<capture>[\d.]+), signatureMs=(?<signature>[\d.]+), visibleRoiMs=(?<visibleRoi>[\d.]+), frameLoopMs=(?<frameLoop>[\d.]+)(?:, frameToBitmapMs=(?<frameToBitmap>[\d.]+), bitmapCreatedCount=(?<bitmapCreated>\d+))?(?:, quickAccept=(?<quickAccept>True|False), quickRejectReason=(?<quickReject>[^,]+))?(?:, adaptiveThrottleMs=(?<throttle>[\d.]+), ocrBacklogBeforeEnqueue=(?<backlog>\d+), adaptivePanelMinMs=(?<panelMin>\d+), adaptivePanelSamples=(?<panelSamples>\d+), adaptivePanelReason=(?<panelReason>[^,]+)(?:, panelAcceptMode=(?<panelAcceptMode>[^,]+)(?:, postScrollAcceptMode=(?<postScrollAcceptMode>[^,]+), panelMinFloorMs=(?<panelMinFloor>\d+))?, roiCompleteFrames=(?<roiCompleteFrames>\d+), selectedStableFrames=(?<selectedStableFrames>\d+), acceptGateReason=(?<acceptGateReason>[^,]+)(?:, panelFloorMode=(?<panelFloorMode>[^,]+), sameRowPanelFloorMs=(?<sameRowPanelFloor>\d+), postScrollPanelFloorMs=(?<postScrollPanelFloor>\d+), panelFloorReason=(?<panelFloorReason>[^,]+), floorWaitLimitedMs=(?<floorWaitLimited>[\d.]+), panelAcceptElapsedVsFloorMs=(?<acceptElapsedVsFloor>[-\d.]+), scrollTickDelayMs=(?<scrollTickDelay>\d+))?)?)?)?)?",
        RegexOptions.Compiled);

    private static readonly Regex ScrollTimingRegex = new(
        @"ROW_SCROLL_TIMING: .*?scroll_tick_wait_ms=(?<tick>[\d.]+), list_stable_ms=(?<stable>[\d.]+), row_signature_ms=(?<row>[\d.]+)(?:, settle_samples=(?<settleSamples>\d+), settle_elapsed_ms=(?<settle>[\d.]+))?, post_scroll_viewport_ms=(?<viewport>[\d.]+)",
        RegexOptions.Compiled);

    private static readonly Regex StartRegex = new(
        @"Start scan\..*?OcrWorkers=(?<workers>\d+), OcrBatchSize=(?<batch>\d+), OcrQueueCapacity=(?<queue>\d+), OcrIntraOpThreads=(?<intra>\d+)",
        RegexOptions.Compiled);

    private static readonly Regex MaxItemsRegex = new(
        @"Start scan\..*?MaxItems=(?<max>\d+)",
        RegexOptions.Compiled);

    private static readonly Regex RowAdvanceModeRegex = new(
        @"Start scan\..*?RowAdvanceMode=(?<mode>[a-zA-Z0-9_-]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TraversalRegex = new(
        @"Traversal:\s*(?<mode>[a-zA-Z0-9_-]+)",
        RegexOptions.Compiled);

    private static readonly Regex OverlapTraversalRegex = new(
        @"Traversal:\s*overlap-signature-page\..*?totalRows=(?<total>\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex OverlapCompletedRegex = new(
        @"End:\s*overlap-signature-page completed\..*?visited=(?<visited>\d+).*?queued=(?<queued>\d+).*?completed=(?<completed>\d+).*?failed=(?<failed>\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CounterRegex = new(
        @"visited=(?<visited>\d+), queued=(?<queued>\d+), completed=(?<completed>\d+), failed=(?<failed>\d+)",
        RegexOptions.Compiled);

    private static readonly Regex TerminalDetailRegex = new(
        @"^visited=(?<visited>\d+), queued=(?<queued>\d+), completed=(?<completed>\d+), failed=(?<failed>\d+), partial=(?<partial>True|False), terminationCode=(?<termination>[^,]*), exportFile=(?<export>.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CellTimingIndexRegex = new(
        @"CELL_TIMING: index=(?<index>\d+)",
        RegexOptions.Compiled);

    public static int Run(string scanDirectory, string? baselineDirectory)
    {
        if (!Directory.Exists(scanDirectory))
        {
            Console.Error.WriteLine($"Scan directory not found: {scanDirectory}");
            return 2;
        }

        if (baselineDirectory is not null && !Directory.Exists(baselineDirectory))
        {
            Console.Error.WriteLine($"Baseline scan directory not found: {baselineDirectory}");
            return 2;
        }

        var current = Analyze(scanDirectory);
        if (!current.Valid)
        {
            Console.Error.WriteLine(current.ErrorMessage);
            return 2;
        }

        ScanReport? baseline = null;
        if (baselineDirectory is not null)
        {
            baseline = Analyze(baselineDirectory);
            if (!baseline.Valid)
            {
                Console.Error.WriteLine(baseline.ErrorMessage);
                return 2;
            }
        }

        WriteReport("current", current);
        if (baseline is not null)
        {
            WriteReport("baseline", baseline);
            WriteDeltaReport(current, baseline);
        }

        WriteDiagnosis(current);
        return IsCorrectnessPass(current) ? 0 : 1;
    }

    public static int RunStabilitySuite(string scanParent)
    {
        if (!Directory.Exists(scanParent))
        {
            Console.Error.WriteLine($"Scan parent not found: {scanParent}");
            return 2;
        }

        var scanDirectories = EnumerateScanDirectories(scanParent).ToArray();
        if (scanDirectories.Length == 0)
        {
            Console.Error.WriteLine($"No scan.log files found under: {scanParent}");
            return 2;
        }

        var reports = new List<ScanReport>();
        foreach (var scanDirectory in scanDirectories)
        {
            var report = Analyze(scanDirectory);
            if (!report.Valid)
            {
                Write("suite", $"scan_{NormalizeMetricName(Path.GetFileName(scanDirectory))}_valid", "false");
                continue;
            }

            reports.Add(report);
            var scanName = NormalizeMetricName(Path.GetFileName(scanDirectory));
            Write("suite", $"scan_{scanName}_completed_per_sec", report.CompletedPerSecond);
            Write("suite", $"scan_{scanName}_correctness", IsCorrectnessPass(report) ? "pass" : "fail");
            Write("suite", $"scan_{scanName}_failed", report.LastFailed);
            Write("suite", $"scan_{scanName}_duplicates", report.ExportDuplicateItemCount);
            Write("suite", $"scan_{scanName}_incomplete_roi", report.IncompleteRoiCount);
            Write("suite", $"scan_{scanName}_overshot", report.RowScrollOvershotCount);
        }

        var correctnessFailCount = reports.Count(report => !IsCorrectnessPass(report));
        var completedPerSecondValues = reports.Select(report => report.CompletedPerSecond).ToArray();
        var completedPerSecondStats = Stats.From(completedPerSecondValues.Where(value => value is not null).Select(value => value!.Value));
        var completedPerSecondP10 = Percentile(completedPerSecondValues, 0.10);
        double? speedVsBaselinePercent = completedPerSecondStats.Average is not null
            ? (completedPerSecondStats.Average.Value - RecommendationBaselineCompletedPerSecond) * 100.0 / RecommendationBaselineCompletedPerSecond
            : null;
        var rejectReason = BuildSuiteRejectReason(reports.Count, correctnessFailCount, completedPerSecondP10, speedVsBaselinePercent);
        var timings = reports.Where(r => r.TimingBackend != null).ToArray();
        if (timings.Length != reports.Count || timings.Select(r => r.TimingBackend).Distinct().Count() > 1)
            rejectReason = rejectReason == "none" ? "timing_not_comparable" : rejectReason + ",timing_not_comparable";
        int invalidCount = scanDirectories.Length - reports.Count;
        if (invalidCount > 0)
            rejectReason = rejectReason == "none" ? "invalid_samples" : rejectReason + ",invalid_samples";
        var recommendedCandidate = string.Equals(rejectReason, "none", StringComparison.OrdinalIgnoreCase);

        Write("suite", "scan_parent", scanParent);
        Write("suite", "input_count", scanDirectories.Length);
        Write("suite", "invalid_count", invalidCount);
        Write("suite", "timing_eligible_count", timings.Length);
        foreach (var report in reports.Where(r => r.TimingBackend == null))
            Write("suite", $"scan_{NormalizeMetricName(Path.GetFileName(report.ScanDirectory))}_timing_exclusion", report.TimingExclusion);
        Write("suite", "exit_scope", "correctness_only");
        Write("suite", "scan_count", reports.Count);
        Write("suite", "correctness_pass_count", reports.Count(IsCorrectnessPass));
        Write("suite", "correctness_fail_count", correctnessFailCount);
        Write("suite", "wheel_anchor_baseline_sum", reports.Sum(report => report.WheelAnchorBaselineCount));
        Write("suite", "wheel_anchor_one_row_sum", reports.Sum(report => report.WheelAnchorOneRowCount));
        Write("suite", "wheel_anchor_fallback_sum", reports.Sum(report => report.WheelAnchorFallbackCount));
        Write("suite", "wheel_anchor_conflict_sum", reports.Sum(report => report.WheelAnchorConflictCount));
        Write("suite", "wheel_anchor_arm_sum", reports.Sum(report => report.WheelAnchorArmCount));
        Write("suite", "wheel_anchor_rescue_sum", reports.Sum(report => report.WheelAnchorRescueCount));
        WriteSuiteStats("completed_per_sec", completedPerSecondValues);
        WriteSuiteStats("panel_wait_ms_avg", reports.Select(report => report.PanelWait.Average));
        WriteSuiteStats("post_scroll_first_panel_wait_ms_avg", reports.Select(report => report.PostScrollFirstPanelWait.Average));
        WriteSuiteStats("scroll_ms_avg", reports.Select(report => report.ScrollDuration.Average));
        Write("suite", "failed_sum", reports.Sum(report => report.LastFailed ?? 0));
        Write("suite", "export_duplicate_items_sum", reports.Sum(report => report.ExportDuplicateItemCount));
        Write("suite", "slot_out_of_range_sum", reports.Sum(report => report.SlotOutOfRangeCount));
        Write("suite", "slot_mainstat_violation_sum", reports.Sum(report => report.SlotMainStatViolationCount));
        Write("suite", "slot_fixed_value_violation_sum", reports.Sum(report => report.SlotFixedValueViolationCount));
        Write("suite", "incomplete_roi_sum", reports.Sum(report => report.IncompleteRoiCount));
        Write("suite", "row_scroll_overshot_sum", reports.Sum(report => report.RowScrollOvershotCount));
        Write("suite", "row_scroll_no_move_sum", reports.Sum(report => report.RowScrollNoMoveCount));
        Write("suite", "row_scroll_ambiguous_sum", reports.Sum(report => report.RowScrollAmbiguousCount));
        Write("suite", "row_scroll_settle_accept_sum", reports.Sum(report => report.RowScrollSettleAcceptCount));
        Write("suite", "row_scroll_settle_timeout_sum", reports.Sum(report => report.RowScrollSettleTimeoutCount));
        Write("suite", "row_scroll_partial_move_continue_sum", reports.Sum(report => report.RowScrollPartialMoveContinueCount));
        Write("suite", "row_scroll_false_advance_sum", reports.Sum(report => report.RowScrollFalseAdvanceCount));
        Write("suite", "panel_target_evidence_sum", reports.Sum(report => report.PanelTargetEvidenceCount));
        Write("suite", "panel_neighbor_roundtrip_sum", reports.Sum(report => report.PanelNeighborRoundTripCount));
        Write("suite", "ocr_drain_inconsistent_sum", reports.Count(report => !report.OcrDrainConsistent));
        Write("suite", "overlap_conflict_sum", reports.Sum(report => report.OverlapConflictCount));
        Write("suite", "overlap_conflict_recheck_sum", reports.Sum(report => report.OverlapConflictRecheckCount));
        Write("suite", "overlap_conflict_recovered_sum", reports.Sum(report => report.OverlapConflictRecoveredCount));
        Write("suite", "overlap_ambiguous_accept_sum", reports.Sum(report => report.OverlapAmbiguousAcceptCount));
        Write("suite", "overlap_confirmed_two_row_accept_sum", reports.Sum(report => report.OverlapConfirmedTwoRowAcceptCount));
        Write("suite", "overlap_hard_stop_sum", reports.Sum(report => report.OverlapHardStopCount));
        Write("suite", "missing_logical_rows_sum", reports.Sum(report => report.OverlapMissingLogicalRowsCount));
        Write("suite", "edge_click_changed_sum", reports.Sum(report => report.NativeEdgeClickChangedCount));
        Write("suite", "edge_click_hash_fallback_sum", reports.Sum(report => report.NativeEdgeClickHashFallbackCount));
        Write("suite", "edge_click_bottom_sum", reports.Sum(report => report.NativeEdgeClickBottomCount));
        Write("suite", "edge_click_stop_sum", reports.Sum(report => report.NativeEdgeClickStopCount));
        Write("suite", "native_edge_wheel_tick_conflict_sum", reports.Sum(report => report.NativeEdgeWheelTickConflictCount));
        Write("suite", "full_scan_complete_count", reports.Count(report => report.FullScanComplete));
        Write("suite", "quick_accept_sum", reports.Sum(report => report.QuickAcceptCount));
        Write("suite", "fallback_sum", reports.Sum(report => report.EffectiveFallbackCount));
        Write("suite", "recommendation_baseline_completed_per_sec", RecommendationBaselineCompletedPerSecond);
        Write("suite", "speed_vs_baseline_percent", speedVsBaselinePercent);
        Write("suite", "recommended_candidate", recommendedCandidate.ToString().ToLowerInvariant());
        Write("suite", "reject_reason", rejectReason);
        return reports.Count == 0 ? 2 : correctnessFailCount == 0 && invalidCount == 0 ? 0 : 1;
    }

    private static IEnumerable<string> EnumerateScanDirectories(string scanParent)
    {
        if (File.Exists(Path.Combine(scanParent, "scan.log")))
        {
            yield return scanParent;
            yield break;
        }

        foreach (var directory in Directory.EnumerateDirectories(scanParent)
                     .Where(directory => new[] { "scan.log", "scan-summary.json", "scan-once-result.json",
                         "export.json", "export.partial.json" }.Any(file => File.Exists(Path.Combine(directory, file))))
                     .OrderBy(directory => directory, StringComparer.OrdinalIgnoreCase))
        {
            yield return directory;
        }
    }

    private static ScanReport Analyze(string scanDirectory)
    {
        var logFile = Path.Combine(scanDirectory, "scan.log");
        if (!File.Exists(logFile))
        {
            return ScanReport.Invalid(scanDirectory, $"scan.log not found: {logFile}");
        }

        var lines = File.ReadAllLines(logFile);
        var events = ParseEvents(lines);
        var cellTimings = ParseCellTimings(lines);
        var scrollTimings = ParseScrollTimings(lines);
        var ocrRows = ReadCsv(Path.Combine(scanDirectory, "ocr_diagnostics.csv"));
        var fastAssistRows = ReadCsv(Path.Combine(scanDirectory, "ocr_fast_assist.csv"));
        var resourceRows = ReadCsv(Path.Combine(scanDirectory, "resource.csv"));
        var ocrPerItemTotal = ReadOcrMillisecondsPerItem(ocrRows);
        var fastMatchMsPerItem = ReadColumnPerItem(ocrRows, "fast_match_ms");
        var fastAcceptedPerItem = ReadColumnPerItem(ocrRows, "fast_accepted_count");
        var fastRejectedPerItem = ReadColumnPerItem(ocrRows, "fast_rejected_count");
        var ppOcrRoiPerItem = ReadColumnPerItem(ocrRows, "ppocr_roi_count");
        var intervals = BuildClickIntervals(events);
        var clickPositions = ParseClickPositions(events);
        var scrollDurations = BuildScrollDurations(events);
        var terminal = ParseScanTerminal(events);
        var lastCounters = ParseLastCounters(lines);
        var resourceCounters = ParseResourceCounters(resourceRows);
        var scanOnceCounters = ParseScanOnceCounters(Path.Combine(scanDirectory, "scan-once-result.json"));
        var visualProfile = RuntimeVisualProfile.LoadOrLegacy(scanDirectory);
        var startSettings = ParseStartSettings(lines);
        var traversal = ParseTraversal(lines);
        var overlapSummary = ParseOverlapTraversalSummary(lines, events);
        var exportFile = ResolveExportFile(scanDirectory, terminal?.ExportFile);
        var verifiedIdenticalNeighborIndices = events
            .Where(item => item.Kind == "ITEM_TARGET_VERIFICATION"
                && item.Detail.Contains("kind=IdenticalNeighborRoundTrip", StringComparison.OrdinalIgnoreCase)
                && TryReadEventInt(item, "index", out _))
            .Select(item =>
            {
                TryReadEventInt(item, "index", out var index);
                return index;
            })
            .ToHashSet();
        var positions = ReadAnchorVerifiedPositions(lines, events);
        var skipped = events.Where(e => e.Kind == "OCR_ITEM_SKIPPED")
            .Select(e => TryReadEventInt(e, "index", out var index) ? index : -1).ToHashSet();
        var exportStats = ReadExportStats(exportFile, verifiedIdenticalNeighborIndices, positions, skipped);
        var invalidRoiTimeoutCount = events.Count(item => item.Kind == "PANEL_CAPTURE_TIMEOUT"
            && (item.Detail.Contains("acceptGateReason=required_core_missing", StringComparison.OrdinalIgnoreCase)
                || item.Detail.Contains("acceptGateReason=incomplete_substat_pair", StringComparison.OrdinalIgnoreCase)
                || item.Detail.Contains("acceptGateReason=substat_gap", StringComparison.OrdinalIgnoreCase)
                || item.Detail.Contains("acceptGateReason=invalid_roi_layout", StringComparison.OrdinalIgnoreCase)));
        var non15FileCount = Directory.EnumerateFiles(scanDirectory, "*.non15.txt").Count();
        var inferredPartial = terminal?.Partial
            ?? string.Equals(Path.GetFileName(exportFile), "export.partial.json", StringComparison.OrdinalIgnoreCase);
        var inferredTerminationCode = terminal?.TerminationCode
            ?? (non15FileCount > 0 ? "non_level_15_stop" : "");
        var captureEndTime = ParseCaptureEndTime(lines);
        var overlapMode = string.Equals(traversal, "overlap-signature-page", StringComparison.OrdinalIgnoreCase);
        var sameRowClick = Stats.From(intervals.Where(x => !x.AfterScroll).Select(x => x.Milliseconds));
        var afterScrollClick = Stats.From(intervals.Where(x => x.AfterScroll).Select(x => x.Milliseconds));

        var report = new ScanReport(scanDirectory)
        {
            Valid = true,
            StartTime = ParseStartTime(lines),
            EndTime = ParseEndTime(lines),
            StopReason = ParseStopReason(lines),
            Partial = inferredPartial,
            TerminationCode = inferredTerminationCode,
            ExportFileName = Path.GetFileName(exportFile),
            CaptureEndTime = captureEndTime,
            OcrWorkers = startSettings?.Workers,
            OcrBatchSizeSetting = startSettings?.BatchSize,
            OcrQueueCapacity = startSettings?.QueueCapacity,
            OcrIntraOpThreads = startSettings?.IntraOpThreads,
            MaxItemsSetting = ParseMaxItems(lines),
            ProfileId = visualProfile.ProfileId,
            TrainingProfileId = visualProfile.TrainingProfileId,
            ProfileFamilyId = visualProfile.ProfileFamilyId,
            ProfileGeometryStatus = visualProfile.ProfileGeometryStatus,
            RequestedProfileId = visualProfile.RequestedProfileId,
            DetectedProfileId = visualProfile.DetectedProfileId,
            ProfileDetectedGeometry = visualProfile.GeometryKey,
            ProfileRoute = ParseProfileRoute(lines),
            FastAcceptByProfileFamily = ParseFastAcceptByProfileFamily(fastAssistRows),
            FastExactProfileAcceptCount = CountFastExactProfileAccepts(fastAssistRows),
            HealthFallbackCount = lines.Count(line => line.Contains("PROFILE_HEALTH_DEGRADED", StringComparison.Ordinal)),
            CanonicalCropSucceededCount = CountBool(fastAssistRows, "canonical_crop_succeeded", expected: true),
            CanonicalCropFallbackCount = CountBool(fastAssistRows, "canonical_crop_fallback", expected: true),
            CanonicalCropDecisionCount = CountRowsWithColumn(fastAssistRows, "canonical_crop_fallback"),
            Traversal = traversal,
            RowAdvanceMode = ParseRowAdvanceMode(lines),
            SelectionAnchorMode = lines.Select(line => Regex.Match(line, @"SelectionAnchorMode=(\w+)")).FirstOrDefault(match => match.Success)?.Groups[1].Value ?? "Off",
            WheelAnchorConflictCount = events.Count(x => x.Kind == "WHEEL_ANCHOR_CONFLICT"),
            WheelAnchorFallbackCount = events.Count(x => x.Kind == "WHEEL_ANCHOR_FALLBACK"),
            WheelAnchorDisagreementCount = events.Count(x => x.Kind == "WHEEL_ANCHOR_SHADOW" && x.Detail.Contains("agreement=false", StringComparison.Ordinal)),
            WheelAnchorAcceptedCount = events.Count(x => x.Kind == "WHEEL_ANCHOR_DECISION"
                && (x.Detail.Contains("rowsAdvanced=1", StringComparison.Ordinal)
                    || x.Detail.Contains("reason=verified_two_row_recovery", StringComparison.Ordinal))),
            WheelAnchorOneRowCount = events.Count(x => x.Kind == "WHEEL_ANCHOR_DECISION"
                && x.Detail.Contains("source=anchor", StringComparison.Ordinal)
                && x.Detail.Contains("rowsAdvanced=1", StringComparison.Ordinal)),
            WheelAnchorArmCount = events.Count(x => x.Kind == "WHEEL_ANCHOR_ARM"),
            WheelAnchorRescueCount = events.Count(x => x.Kind == "WHEEL_ANCHOR_RESCUE"),
            WheelAnchorBaselineCount = events.Count(x => x.Kind == "WHEEL_ANCHOR_BASELINE"),
            WheelAnchorBottomCount = events.Count(x => x.Kind == "WHEEL_ANCHOR_BOTTOM_CONFIRMED"),
            WheelAnchorUnavailableCount = events.Count(x => x.Kind == "WHEEL_ANCHOR_BASELINE" && x.Detail.Contains("usable=False", StringComparison.Ordinal)),
            SelectionAnchorPolicyInvalid = events.Any(x => x.Kind == "SELECTION_ANCHOR_IGNORED" && x.Detail.Contains("invalid_selection_anchor_policy", StringComparison.Ordinal)),
            WheelAnchorDetect = Stats.From(events.Where(x => x.Kind is "WHEEL_ANCHOR_BASELINE" or "WHEEL_ANCHOR_SAMPLE" or "WHEEL_ANCHOR_RELEASE")
                .Select(x => ReadEventDouble(x, "detectMs")).Where(x => x.HasValue).Select(x => x!.Value)),
            WheelAnchorReleaseSamples = Stats.From(events.Where(x => x.Kind == "WHEEL_ANCHOR_RELEASE")
                .GroupBy(x => TryReadEventInt(x, "fromTop", out var top) ? top : -1)
                .Select(group => group.Max(x => ReadEventDouble(x, "sample") ?? 0))),
            RowScrollDoneCount = events.Count(x => x.Kind == "ROW_SCROLL_DONE"),
            ExportItemCount = exportStats.ItemCount,
            ExportDuplicateGroupCount = exportStats.DuplicateGroupCount,
            ExportDuplicateItemCount = exportStats.DuplicateItemCount,
            ExportVerifiedAdjacentDuplicateCount = exportStats.VerifiedAdjacentDuplicateCount,
            ExportVerifiedPositionDuplicateCount = exportStats.VerifiedPositionDuplicateCount,
            ExportUnverifiedDuplicateCount = exportStats.UnverifiedDuplicateCount,
            SlotOutOfRangeCount = exportStats.SlotOutOfRangeCount,
            SlotMainStatViolationCount = exportStats.SlotMainStatViolationCount,
            SlotFixedValueViolationCount = exportStats.SlotFixedValueViolationCount,
            ErrorFileCount = Directory.EnumerateFiles(scanDirectory, "*.error.txt").Count(),
            Non15FileCount = non15FileCount,
            CellTimingCount = cellTimings.Count,
            CellTimingFallbackCount = cellTimings.Count(x => x.Fallback),
            CellTimingFallbackLogCount = lines.Count(line => line.Contains("Panel probes stayed unchanged", StringComparison.Ordinal)),
            SelectionOnlyAcceptCount = lines.Count(line => line.Contains("accept=selection_changed_stable_full_roi", StringComparison.Ordinal)),
            PostScrollSelectionOnlyBlockedCount = events.Count(x => x.Kind == "PANEL_SELECTION_ONLY_BLOCKED"
                && x.Detail.Contains("post_scroll_panel_change_required=True", StringComparison.OrdinalIgnoreCase)),
            WeakPanelChangeBlockedCount = events.Count(x => x.Kind == "PANEL_WEAK_CHANGE_BLOCKED"),
            PanelStablePanelCount = cellTimings.Count(x => string.Equals(x.StableSource, "panel", StringComparison.OrdinalIgnoreCase)),
            PanelStableTextCoreCount = cellTimings.Count(x => string.Equals(x.StableSource, "text-core", StringComparison.OrdinalIgnoreCase)),
            VisualRow2ClickCount = clickPositions.Count(x => x.VisualRow == 2),
            UnsafeVisualRow2ClickCount = clickPositions.Count(x => x.VisualRow == 2 && !IsAllowedVisualRow2Click(x, overlapMode)),
            OverlapViewportCount = events.Count(x => x.Kind == "OVERLAP_VIEWPORT"),
            OverlapRowScannedCount = events.Count(x => x.Kind == "OVERLAP_ROW_SCANNED"),
            OverlapScrollAcceptedCount = events.Count(x => x.Kind == "OVERLAP_SCROLL_ACCEPTED"),
            OverlapConflictCount = events.Count(x => x.Kind == "OVERLAP_SCROLL_SIGNATURE_MISMATCH"),
            OverlapConflictRecheckCount = events.Count(x => x.Kind == "OVERLAP_SCROLL_SIGNATURE_RECHECK_FRAME"),
            OverlapConflictRecoveredCount = events.Count(x => x.Kind == "OVERLAP_SCROLL_SIGNATURE_RECHECK_RECOVERED"),
            OverlapAmbiguousAcceptCount = events.Count(x => x.Kind == "OVERLAP_SCROLL_SIGNATURE_AMBIGUOUS_ACCEPTED"),
            OverlapConfirmedTwoRowAcceptCount = events.Count(x => x.Kind == "OVERLAP_SCROLL_TWO_ROW_COVERAGE_ACCEPTED"),
            OverlapHardStopCount = events.Count(x => x.Kind == "OVERLAP_SCROLL_CONFLICT_HARD_STOP"),
            TotalLogicalRows = overlapSummary.TotalRows,
            OverlapScannedLogicalRowsCount = overlapSummary.ScannedRows,
            OverlapMissingLogicalRowsCount = overlapSummary.MissingRows,
            TraversalComplete = overlapSummary.FullScanComplete,
            HasTerminal = terminal is not null,
            RowScrollOvershotCount = events.Count(x => x.Kind is "ROW_SCROLL_OVERSHOT" or "ROW_SCROLL_OVERSHOT_BLOCKED"),
            RowScrollRecoveryAcceptedCount = events.Count(x => x.Kind == "ROW_SCROLL_RECOVERY_ACCEPTED"),
            RowScrollRecoveryFailCount = events.Count(x => x.Kind == "ROW_SCROLL_RECOVERY_FAIL"),
            RowScrollStrictStopCount = events.Count(x => x.Kind == "ROW_SCROLL_STRICT_STOP"),
            RowScrollNoMoveCount = events.Count(x => x.Kind == "ROW_SCROLL_NO_MOVE_CONFIRMED"),
            RowScrollAmbiguousCount = events.Count(x => x.Kind == "ROW_SCROLL_AMBIGUOUS_STOP"),
            RowScrollSettleStartCount = events.Count(x => x.Kind == "ROW_SCROLL_SETTLE_START"),
            RowScrollSettleAcceptCount = events.Count(x => x.Kind == "ROW_SCROLL_SETTLE_ACCEPT"),
            RowScrollSettleTimeoutCount = events.Count(x => x.Kind == "ROW_SCROLL_SETTLE_TIMEOUT"),
            RowScrollPartialMoveContinueCount = events.Count(x => x.Kind == "ROW_SCROLL_PARTIAL_MOVE_CONTINUE"),
            RowScrollFalseAdvanceCount = events.Count(x =>
                x.Kind is "ROW_SCROLL_DONE" or "ROW_SCROLL_RECOVERED" or "OVERLAP_SCROLL_ACCEPTED"
                && (x.Detail.Contains("decision=NoMove", StringComparison.OrdinalIgnoreCase)
                    || x.Detail.Contains("decision=Ambiguous", StringComparison.OrdinalIgnoreCase)
                    || x.Detail.Contains("rowsAdvanced=0", StringComparison.OrdinalIgnoreCase))),
            NonUnitRowScrollDoneCount = events.Count(x => x.Kind == "ROW_SCROLL_DONE"
                && (!TryReadEventInt(x, "rowsAdvanced", out var rowsAdvanced) || rowsAdvanced != 1)),
            VerifiedTwoRowScrollCount = CountVerifiedTwoRowScrolls(events),
            EarlyPanelCaptureCount = events.Count(x => x.Kind == "PANEL_EARLY_CAPTURE_CONFIRMED"),
            EarlyPanelDirectSwapCount = events.Count(x => x.Kind == "PANEL_EARLY_CAPTURE_CONFIRMED" && HasExactEventField(x, "mode", "direct_swap")),
            PanelTargetEvidenceCount = events.Count(x => x.Kind == "PANEL_TARGET_EVIDENCE"),
            PanelNeighborRoundTripCount = events.Count(x => x.Kind == "PANEL_RETURN_CONFIRMED" || x.Kind == "PANEL_NEIGHBOR_ROUNDTRIP"
                && x.Detail.Contains("phase=target_ready", StringComparison.OrdinalIgnoreCase)),
            TargetVerificationEventCount = events.Count(x => x.Kind == "ITEM_TARGET_VERIFICATION"),
            TargetVerificationUnknownCount = events.Count(x => x.Kind == "ITEM_TARGET_VERIFICATION"
                && !x.Detail.Contains("kind=ChangedText", StringComparison.OrdinalIgnoreCase)
                && !x.Detail.Contains("kind=SingleDisc", StringComparison.OrdinalIgnoreCase)
                && !x.Detail.Contains("kind=IdenticalNeighborRoundTrip", StringComparison.OrdinalIgnoreCase)),
            TargetSelectionEvidenceMissingCount = cellTimings.Count(x => x.TargetSelectionStableFrames is null),
            TargetSelectionUnderStableCount = cellTimings.Count(x => x.TargetSelectionStableFrames is < 2),
            OcrDrainStartCount = events.Count(x => x.Kind == "OCR_DRAIN_START"),
            OcrDrainDoneCount = events.Count(x => x.Kind == "OCR_DRAIN_DONE"),
            OcrDrainRemainingCount = SumEventInt(events, "OCR_DRAIN_DONE", "remaining"),
            OcrDrainDiscardedCount = SumEventInt(events, "OCR_DRAIN_DONE", "discarded"),
            EdgeClickBlockedCount = events.Count(x => x.Kind == "EDGE_CLICK_BLOCKED"),
            NativeEdgeClickStartCount = events.Count(x => x.Kind == "EDGE_CLICK_START"),
            NativeEdgeClickSettledCount = events.Count(x => x.Kind == "EDGE_CLICK_SETTLED"),
            NativeEdgeClickChangedCount = events.Count(x => x.Kind == "EDGE_CLICK_CHANGED"),
            NativeEdgeClickHashFallbackCount = events.Count(x => x.Kind == "EDGE_CLICK_HASH_FALLBACK"),
            NativeEdgeClickBottomCount = events.Count(x => x.Kind == "EDGE_CLICK_BOTTOM_DETECTED"),
            NativeEdgeClickStopCount = events.Count(x => x.Kind == "EDGE_CLICK_STOP"),
            NativeEdgeClickBufferCommitCount = events.Count(x => x.Kind == "EDGE_CLICK_BUFFER_COMMIT"),
            NativeEdgeWheelTickConflictCount = string.Equals(ParseRowAdvanceMode(lines), "NativeEdgeClick", StringComparison.OrdinalIgnoreCase)
                ? events.Count(x => x.Kind == "ROW_SCROLL_TICK")
                : 0,
            MinVisibleRois = cellTimings.Count > 0 ? cellTimings.Min(x => x.VisibleRois) : null,
            IncompleteRoiCount = cellTimings.Count(x => !IsCompleteVariableRoiLayout(x.VisibleRois, x.TotalRois))
                + invalidRoiTimeoutCount,
            LastVisited = terminal?.Counters.Visited ?? scanOnceCounters?.Visited ?? lastCounters?.Visited ?? resourceCounters?.Visited,
            LastQueued = terminal?.Counters.Queued ?? scanOnceCounters?.Queued ?? lastCounters?.Queued ?? resourceCounters?.Queued,
            LastCompleted = terminal?.Counters.Completed ?? scanOnceCounters?.Completed ?? lastCounters?.Completed ?? resourceCounters?.Completed,
            LastFailed = terminal?.Counters.Failed ?? scanOnceCounters?.Failed ?? lastCounters?.Failed ?? resourceCounters?.Failed,
            ClickSameRow = sameRowClick,
            ClickAfterScroll = afterScrollClick,
            AfterScrollExtra = Stats.From(sameRowClick.Average is null
                ? Enumerable.Empty<double>()
                : intervals.Where(x => x.AfterScroll).Select(x => Math.Max(0, x.Milliseconds - sameRowClick.Average.Value))),
            ClickAll = Stats.From(intervals.Select(x => x.Milliseconds)),
            ScrollDuration = Stats.From(scrollDurations),
            PanelWait = Stats.From(cellTimings.Select(x => x.PanelWaitMs)),
            SameRowPanelWait = Stats.From(cellTimings.Where(x => !x.PostScrollFirstCell).Select(x => x.PanelWaitMs)),
            PostScrollFirstPanelWait = Stats.From(cellTimings.Where(x => x.PostScrollFirstCell).Select(x => x.PanelWaitMs)),
            PostScrollFirstCellTotal = Stats.From(cellTimings.Where(x => x.PostScrollFirstCell).Select(x => x.TotalMs)),
            PanelFrames = Stats.From(cellTimings.Where(x => x.PanelFrames is not null).Select(x => x.PanelFrames!.Value)),
            PanelFramesAfterWarmup = Stats.From(cellTimings.Where(x => x.PanelFrames is not null && x.AdaptivePanelMinMs is not null).Skip(AdaptiveTimingState.DefaultWarmupItems).Select(x => x.PanelFrames!.Value)),
            PanelChange = Stats.From(cellTimings.Where(x => x.ChangeMs is not null).Select(x => x.ChangeMs!.Value)),
            SelectionChange = Stats.From(cellTimings.Where(x => x.SelectionChangeMs is not null).Select(x => x.SelectionChangeMs!.Value)),
            PanelFullRoi = Stats.From(cellTimings.Where(x => x.FullRoiMs is not null).Select(x => x.FullRoiMs!.Value)),
            RoiCompleteFrames = Stats.From(cellTimings.Where(x => x.RoiCompleteFrames is not null).Select(x => x.RoiCompleteFrames!.Value)),
            SelectedStableFrames = Stats.From(cellTimings.Where(x => x.SelectedStableFrames is not null).Select(x => x.SelectedStableFrames!.Value)),
            PanelStable = Stats.From(cellTimings.Where(x => x.StableMs is not null).Select(x => x.StableMs!.Value)),
            PanelTextStable = Stats.From(cellTimings.Where(x => x.TextStableMs is not null).Select(x => x.TextStableMs!.Value)),
            TargetSelectionStableFrames = Stats.From(cellTimings.Where(x => x.TargetSelectionStableFrames is not null).Select(x => x.TargetSelectionStableFrames!.Value)),
            RarityProbe = Stats.From(cellTimings.Where(x => x.RarityProbeMs is not null).Select(x => x.RarityProbeMs!.Value)),
            SelectionProbe = Stats.From(cellTimings.Where(x => x.SelectionProbeMs is not null).Select(x => x.SelectionProbeMs!.Value)),
            PanelCapture = Stats.From(cellTimings.Where(x => x.CaptureMs is not null).Select(x => x.CaptureMs!.Value)),
            PanelSignature = Stats.From(cellTimings.Where(x => x.SignatureMs is not null).Select(x => x.SignatureMs!.Value)),
            VisibleRoi = Stats.From(cellTimings.Where(x => x.VisibleRoiMs is not null).Select(x => x.VisibleRoiMs!.Value)),
            FrameLoop = Stats.From(cellTimings.Where(x => x.FrameLoopMs is not null).Select(x => x.FrameLoopMs!.Value)),
            FrameToBitmap = Stats.From(cellTimings.Where(x => x.FrameToBitmapMs is not null).Select(x => x.FrameToBitmapMs!.Value)),
            BitmapCreatedCount = Stats.From(cellTimings.Where(x => x.BitmapCreatedCount is not null).Select(x => x.BitmapCreatedCount!.Value)),
            AdaptiveThrottle = Stats.From(cellTimings.Where(x => x.AdaptiveThrottleMs is not null).Select(x => x.AdaptiveThrottleMs!.Value)),
            OcrBacklogBeforeEnqueue = Stats.From(cellTimings.Where(x => x.OcrBacklogBeforeEnqueue is not null).Select(x => x.OcrBacklogBeforeEnqueue!.Value)),
            AdaptivePanelMin = Stats.From(cellTimings.Where(x => x.AdaptivePanelMinMs is not null).Select(x => x.AdaptivePanelMinMs!.Value)),
            PanelMinAcceptFloor = Stats.From(cellTimings.Where(x => x.PanelMinFloorMs is not null).Select(x => x.PanelMinFloorMs!.Value)),
            SameRowPanelFloor = Stats.From(cellTimings.Where(x => x.SameRowPanelFloorMs is not null).Select(x => x.SameRowPanelFloorMs!.Value)),
            PostScrollPanelFloor = Stats.From(cellTimings.Where(x => x.PostScrollPanelFloorMs is not null).Select(x => x.PostScrollPanelFloorMs!.Value)),
            FloorWaitLimited = Stats.From(cellTimings.Where(x => x.FloorWaitLimitedMs is not null).Select(x => x.FloorWaitLimitedMs!.Value)),
            PanelAcceptElapsedVsFloor = Stats.From(cellTimings.Where(x => x.PanelAcceptElapsedVsFloorMs is not null).Select(x => x.PanelAcceptElapsedVsFloorMs!.Value)),
            ScrollTickDelay = Stats.From(cellTimings.Where(x => x.ScrollTickDelayMs is not null).Select(x => x.ScrollTickDelayMs!.Value)),
            ScrollTickWait = Stats.From(scrollTimings.Select(x => x.ScrollTickWaitMs)),
            ScrollListStable = Stats.From(scrollTimings.Select(x => x.ListStableMs)),
            RowScrollSettle = Stats.From(scrollTimings.Where(x => x.SettleMs is not null).Select(x => x.SettleMs!.Value)),
            RowSignature = Stats.From(scrollTimings.Select(x => x.RowSignatureMs)),
            PostScrollViewport = Stats.From(scrollTimings.Select(x => x.PostScrollViewportMs)),
            CellTotal = Stats.From(cellTimings.Select(x => x.TotalMs)),
            EnqueueWait = Stats.From(cellTimings.Select(x => x.EnqueueWaitMs)),
            FallbackPanelWait = Stats.From(cellTimings.Where(x => x.Fallback).Select(x => x.PanelWaitMs)),
            NormalPanelWait = Stats.From(cellTimings.Where(x => !x.Fallback).Select(x => x.PanelWaitMs)),
            OcrBatchSize = Stats.From(ReadColumn(ocrRows, "batch_size")),
            OcrBitmapToMat = Stats.From(ReadColumn(ocrRows, "bitmap_to_mat_ms")),
            OcrPreprocess = Stats.From(ReadColumn(ocrRows, "preprocess_ms")),
            OcrInference = Stats.From(ReadColumn(ocrRows, "inference_ms")),
            OcrDecode = Stats.From(ReadColumn(ocrRows, "decode_ms")),
            OcrTotal = Stats.From(ReadColumn(ocrRows, "total_ms")),
            OcrTotalPerItem = Stats.From(ocrPerItemTotal),
            OcrClean = Stats.From(ReadColumn(ocrRows, "clean_ms")),
            OcrBacklog = Stats.From(ReadColumn(ocrRows, "queued_completed_backlog")),
            FastMatchMsPerItem = Stats.From(fastMatchMsPerItem),
            FastAcceptedPerItem = Stats.From(fastAcceptedPerItem),
            FastRejectedPerItem = Stats.From(fastRejectedPerItem),
            PpOcrRoiPerItem = Stats.From(ppOcrRoiPerItem),
            FastOcrFeatureMs = Stats.From(ReadColumn(fastAssistRows, "feature_ms")),
            ScannerCpu = Stats.From(ReadColumn(resourceRows, "scanner_cpu_percent")),
            ResourceBacklog = Stats.From(ReadColumn(resourceRows, "ocr_backlog"))
        };
        report.FullScanExpected = report.MaxItemsSetting == 0
            && string.Equals(report.Traversal, "overlap-signature-page", StringComparison.OrdinalIgnoreCase);
        var processes = events.Where(e => e.Kind == "SCAN_PROCESS").ToArray();
        var levelOfProof = processes.Length == 1 ? ReadEvidenceLevel(processes[0].Detail) : EvidenceLevel.Unknown;
        report.EvidenceLevel = levelOfProof;
        var modern = levelOfProof >= EvidenceLevel.Coverage;
        if (modern)
            report.PositionEvidenceValid = ValidTraversal(lines, events, traversal, report.AnchorVerify);
        if (overlapMode && report.AnchorVerify && levelOfProof >= EvidenceLevel.Positions)
        {
            report.PositionEvidenceValid &= ValidatePrefix(events, positions, report.LastCompleted ?? -1,
                levelOfProof >= EvidenceLevel.Details, levelOfProof >= EvidenceLevel.Returns,
                report.TerminationCode == "non_level_15_stop" && levelOfProof >= EvidenceLevel.LevelPosition,
                levelOfProof >= EvidenceLevel.EarlyPanel);
        }
        // 1.0.53 already logged positions but did not require a candidate stamp.
        if (processes.Length > 0 || File.Exists(Path.Combine(scanDirectory, "scan-summary.json"))
            || events.Any(e => e.Kind is "INVENTORY_END_OBSERVED" or "PANEL_DETAIL_CHECK" or "LEVEL_STOP_CONFIRMED" or "PANEL_EARLY_CAPTURE_CONFIRMED"))
            report.PositionEvidenceValid &= levelOfProof != EvidenceLevel.Unknown;
        report.HasTerminal &= events.Count(e => e.Kind == "SCAN_TERMINAL") == 1;
        var expectedFile = report.Partial == true ? "export.partial.json" : "export.json";
        report.ExportConsistent = report.HasTerminal && terminal?.ExportFile == expectedFile
            && report.ExportFileName == expectedFile && report.ExportItemCount.HasValue
            && report.ExportItemCount == report.LastCompleted && exportStats.IndicesValid;
        var clean = report.ExportConsistent && report.LastFailed == 0 && skipped.Count == 0 && report.ErrorFileCount == 0
            && report.SlotSafetyPass && report.ExportUnverifiedDuplicateCount == 0 && report.TargetVerificationConsistent;
        var stopIndex = report.LastCompleted.GetValueOrDefault() + 1;
        var stopPrecondition = lines.Any(line => line.Contains("Start scan.") && line.Contains("StopAtNonLevel15=True"));
        report.ValidLevelStop = clean && report.Partial == true && report.TerminationCode == "non_level_15_stop"
            && stopPrecondition && report.LastQueued >= stopIndex && report.Non15FileCount == 1
            && File.Exists(Path.Combine(scanDirectory, $"{stopIndex:0000}.non15.txt"))
            && (!modern || events.Any(e => e.Kind == "LEVEL_STOP_CONFIRMED"
                && TryReadEventInt(e, "index", out var stop) && stop == stopIndex
                && TryReadEventInt(e, "level", out var level) && level is >= 0 and < 15))
            && report.OverlapHardStopCount == 0 && report.RowScrollFalseAdvanceCount == 0;
        var completed = clean && report.Partial == false && report.LastQueued == report.LastCompleted
            && report.TerminationCode is "" or "scan_complete" or "item_limit_reached";
        report.FullScanComplete = report.TraversalComplete && completed
            && (!modern || !report.AnchorVerify || ValidateCoverage(events, positions, report));
        report.EffectiveFullScanComplete = report.FullScanComplete;
        report.TaskComplete = report.ValidLevelStop || (completed && (report.FullScanExpected
            ? report.FullScanComplete : !modern || report.FullScanComplete
                || report.MaxItemsSetting > 0 && report.LastQueued == report.MaxItemsSetting
                || !overlapMode));
        report.QuickAcceptCount = cellTimings.Count(x => x.QuickAccept == true);
        report.Recovery = MeasureRecovery(events);
        report.QuickRejectCount = cellTimings.Count(x => x.QuickAccept == false && x.QuickRejectReason != "disabled");
        report.AcceptGateReasons = cellTimings
            .Where(x => !string.IsNullOrWhiteSpace(x.AcceptGateReason))
            .GroupBy(x => x.AcceptGateReason!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        report.PostScrollAdaptiveAcceptCount = cellTimings.Count(x => x.PostScrollFirstCell && string.Equals(x.PostScrollAcceptMode, "AdaptiveAfterScroll", StringComparison.OrdinalIgnoreCase));
        report.PostScrollSafeAcceptCount = cellTimings.Count(x => x.PostScrollFirstCell && string.Equals(x.PostScrollAcceptMode, "Safe", StringComparison.OrdinalIgnoreCase));
        report.BeforeMinAcceptGateCount = cellTimings.Count(x => string.Equals(x.AcceptGateReason, "before_min_accept", StringComparison.OrdinalIgnoreCase));
        report.FloorWaitLimitedCount = cellTimings.Count(x => x.FloorWaitLimitedMs is > 0.5);
        report.PanelFloorModes = cellTimings
            .Where(x => !string.IsNullOrWhiteSpace(x.PanelFloorMode))
            .GroupBy(x => x.PanelFloorMode!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

        report.DurationSeconds = report.StartTime is not null && report.EndTime is not null
            ? Math.Max(0, (report.EndTime.Value - report.StartTime.Value).TotalSeconds)
            : null;
        report.CaptureDurationSeconds = report.StartTime is not null && report.CaptureEndTime is not null
            ? Math.Max(0, (report.CaptureEndTime.Value - report.StartTime.Value).TotalSeconds)
            : null;
        report.CellTimingPerSecond = Rate(report.CellTimingCount, report.DurationSeconds);
        report.CaptureCellTimingPerSecond = Rate(report.CellTimingCount, report.CaptureDurationSeconds);
        report.CaptureQueuedPerSecond = Rate(report.LastQueued, report.CaptureDurationSeconds);
        report.CompletedPerSecond = Rate(report.LastCompleted, report.DurationSeconds);
        report.TimingExclusion = TimingExclusion(lines, report, out var timingBackend);
        report.TimingBackend = timingBackend;
        report.QueuedPerSecond = Rate(report.LastQueued, report.DurationSeconds);
        report.CaptureLimited = IsCaptureLimited(report);

        return report;
    }

    private sealed class RecoveryMetrics
    {
        public Dictionary<string, int> Counts { get; } = new();
        public Dictionary<string, Stats> Stages { get; } = new();
    }

    private static RecoveryMetrics MeasureRecovery(IReadOnlyList<ScanEvent> events)
    {
        var result = new RecoveryMetrics();
        var retries = new List<double>();
        var transitions = new List<double>();
        var retryStarts = new Dictionary<(int Row, int Column), DateTime>();
        DateTime? row = null;
        static (int, int)? Address(ScanEvent e)
        {
            var m = Regex.Match(e.Detail, @"\bcol=(\d+)/");
            return TryReadEventInt(e, "logicalRow", out var r) && m.Success
                && int.TryParse(m.Groups[1].Value, out var c) ? (r, c) : null;
        }
        var observedNoMove = false;
        int transactions = 0, movedAfterWait = 0;
        foreach (var e in events)
        {
            switch (e.Kind)
            {
                case "PANEL_STALE_RETRY" or "PANEL_CAPTURE_RETRY" or "PANEL_SESSION_RETRY":
                    if (Address(e) is { } cell) retryStarts.TryAdd(cell, e.Timestamp);
                    break;
                case "CELL_TIMING" when retryStarts.Count > 0:
                    if (Address(e) is { } completed && retryStarts.Remove(completed, out var retry))
                        retries.Add((e.Timestamp - retry).TotalMilliseconds);
                    break;
                case "OVERLAP_ROW_SCANNED" or "OVERLAP_ROW_DEFERRED_AFTER_PANEL_TIMEOUT": row = e.Timestamp; break;
                case "ROW_SCROLL_START": observedNoMove = false; break;
                case "ROW_SCROLL_NO_MOVE_CONFIRMED" when !observedNoMove:
                    observedNoMove = true;
                    transactions++;
                    break;
                case "OVERLAP_SCROLL_ACCEPTED":
                    if (row.HasValue) transitions.Add((e.Timestamp - row.Value).TotalMilliseconds);
                    if (observedNoMove) movedAfterWait++;
                    row = null;
                    observedNoMove = false;
                    break;
            }
        }
        result.Counts["unfinished_panel_retries"] = retryStarts.Count;
        result.Counts["scroll_transactions_with_no_move_sample"] = transactions;
        result.Counts["scroll_moved_after_wait"] = movedAfterWait;
        foreach (var key in new[] { "PANEL_STALE_RETRY", "PANEL_CAPTURE_RETRY", "PANEL_BLANK_RETRY",
            "PANEL_SESSION_RETRY", "PANEL_SELECTION_REFRESH_TIMEOUT", "ROW_RESUME_SELECTION_REFRESH", "SCAN_PACING", "PANEL_DETAIL_SHADOW", "PANEL_DETAIL_CHECK" })
            result.Counts[key.ToLowerInvariant() + "_count"] = events.Count(x => x.Kind == key);
        result.Counts["panel_detail_accepted_count"] = events.Count(e => e.Kind == "PANEL_DETAIL_CHECK"
            && e.Detail.Contains("accepted=True", StringComparison.Ordinal));
        var checkpoints = events.Where(e => e.Kind == "SCAN_CHECKPOINT").ToArray();
        result.Stages["snapshot_ms"] = Stats.From(checkpoints.Select(e => ReadEventDouble(e, "snapshotMs")).OfType<double>());
        result.Stages["journal_total_ms"] = Stats.From(checkpoints.TakeLast(1).Select(e => ReadEventDouble(e, "journalTotalMs")).OfType<double>());
        result.Stages["retry_to_cell_done_ms"] = Stats.From(retries);
        result.Stages["row_done_to_handoff_ms"] = Stats.From(transitions);
        var timings = events.Where(x => x.Kind == "CELL_TIMING").ToArray();
        foreach (var (key, name) in new[] { ("moveMs", "move_ms"), ("clickMs", "click_ms"),
            ("clickToReadyMs", "click_to_ready_ms"), ("initialWaitMs", "initial_wait_ms"),
            ("frameWaitMs", "dxgi_acquire_ms"), ("sharedReads", "shared_selection_reads") })
            result.Stages[name] = Stats.From(timings.Select(x => ReadEventDouble(x, key)).OfType<double>());
        return result;
    }

    private static List<ScanEvent> ParseEvents(IEnumerable<string> lines)
    {
        var events = new List<ScanEvent>();
        foreach (var line in lines)
        {
            var match = EventRegex.Match(line);
            if (!match.Success)
            {
                continue;
            }

            if (!DateTime.TryParse(match.Groups["timestamp"].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var timestamp))
            {
                continue;
            }

            events.Add(new ScanEvent(timestamp, match.Groups["kind"].Value, match.Groups["detail"].Value));
        }

        return events;
    }

    private static int SumEventInt(IReadOnlyList<ScanEvent> events, string kind, string key)
    {
        var regex = new Regex($@"(?:^|,\s*){Regex.Escape(key)}=(?<value>\d+)(?:,|$)", RegexOptions.IgnoreCase);
        return events
            .Where(item => string.Equals(item.Kind, kind, StringComparison.Ordinal))
            .Select(item => regex.Match(item.Detail))
            .Where(match => match.Success)
            .Sum(match => ParseInt(match.Groups["value"].Value));
    }

    private static string ParseRowAdvanceMode(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            var match = RowAdvanceModeRegex.Match(line);
            if (match.Success)
            {
                return match.Groups["mode"].Value;
            }
        }

        return "unknown";
    }

    private static bool TryReadEventInt(ScanEvent item, string key, out int value)
    {
        var match = Regex.Match(
            item.Detail,
            $@"(?:^|,\s*){Regex.Escape(key)}=(?<value>-?\d+)(?:,|$)",
            RegexOptions.IgnoreCase);
        value = match.Success ? ParseInt(match.Groups["value"].Value) : 0;
        return match.Success;
    }

    private static double? ReadEventDouble(ScanEvent item, string key)
    {
        var match = Regex.Match(item.Detail, $@"(?:^|,\s*){Regex.Escape(key)}=(-?[\d.]+)(?:,|$)");
        return match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value : null;
    }

    private static List<CellTiming> ParseCellTimings(IEnumerable<string> lines)
    {
        var timings = new List<CellTiming>();
        foreach (var line in lines)
        {
            var match = CellTimingRegex.Match(line);
            if (!match.Success)
            {
                continue;
            }

            timings.Add(new CellTiming(
                ParseInt(match.Groups["index"].Value),
                ParseDouble(match.Groups["panel"].Value),
                ParseDouble(match.Groups["enqueue"].Value),
                bool.Parse(match.Groups["fallback"].Value),
                ParseInt(match.Groups["visible"].Value),
                ParseInt(match.Groups["total"].Value),
                ParseDouble(match.Groups["cellTotal"].Value),
                ParseOptionalBool(match.Groups["afterScroll"].Value) == true,
                ParseOptionalBool(match.Groups["postScrollFirst"].Value) == true,
                ParseOptionalDouble(match.Groups["frames"].Value),
                ParseOptionalDouble(match.Groups["change"].Value),
                ParseOptionalDouble(match.Groups["selection"].Value),
                ParseOptionalDouble(match.Groups["fullRoi"].Value),
                ParseOptionalDouble(match.Groups["stable"].Value),
                ParseOptionalDouble(match.Groups["textStable"].Value),
                match.Groups["stableSource"].Success ? match.Groups["stableSource"].Value : null,
                match.Groups["stabilityReason"].Success ? match.Groups["stabilityReason"].Value : null,
                ParseOptionalDouble(match.Groups["targetSelectionStableFrames"].Value),
                match.Groups["targetVerificationKind"].Success ? match.Groups["targetVerificationKind"].Value : null,
                ParseOptionalDouble(match.Groups["rarityProbe"].Value),
                ParseOptionalDouble(match.Groups["selectionProbe"].Value),
                ParseOptionalDouble(match.Groups["capture"].Value),
                ParseOptionalDouble(match.Groups["signature"].Value),
                ParseOptionalDouble(match.Groups["visibleRoi"].Value),
                ParseOptionalDouble(match.Groups["frameLoop"].Value),
                ParseOptionalDouble(match.Groups["frameToBitmap"].Value),
                ParseOptionalDouble(match.Groups["bitmapCreated"].Value),
                ParseOptionalBool(match.Groups["quickAccept"].Value),
                match.Groups["quickReject"].Success ? match.Groups["quickReject"].Value : null,
                ParseOptionalDouble(match.Groups["throttle"].Value),
                ParseOptionalDouble(match.Groups["backlog"].Value),
                ParseOptionalDouble(match.Groups["panelMin"].Value),
                match.Groups["panelAcceptMode"].Success ? match.Groups["panelAcceptMode"].Value : null,
                match.Groups["postScrollAcceptMode"].Success ? match.Groups["postScrollAcceptMode"].Value : null,
                ParseOptionalDouble(match.Groups["panelMinFloor"].Value),
                ParseOptionalDouble(match.Groups["roiCompleteFrames"].Value),
                ParseOptionalDouble(match.Groups["selectedStableFrames"].Value),
                match.Groups["acceptGateReason"].Success ? match.Groups["acceptGateReason"].Value : null,
                match.Groups["panelFloorMode"].Success ? match.Groups["panelFloorMode"].Value : null,
                ParseOptionalDouble(match.Groups["sameRowPanelFloor"].Value),
                ParseOptionalDouble(match.Groups["postScrollPanelFloor"].Value),
                match.Groups["panelFloorReason"].Success ? match.Groups["panelFloorReason"].Value : null,
                ParseOptionalDouble(match.Groups["floorWaitLimited"].Value),
                ParseOptionalDouble(match.Groups["acceptElapsedVsFloor"].Value),
                ParseOptionalDouble(match.Groups["scrollTickDelay"].Value)));
        }

        return timings;
    }

    private static List<ScrollTiming> ParseScrollTimings(IEnumerable<string> lines)
    {
        var timings = new List<ScrollTiming>();
        foreach (var line in lines)
        {
            var match = ScrollTimingRegex.Match(line);
            if (!match.Success)
            {
                continue;
            }

            timings.Add(new ScrollTiming(
                ParseDouble(match.Groups["tick"].Value),
                ParseDouble(match.Groups["stable"].Value),
                ParseDouble(match.Groups["row"].Value),
                ParseOptionalDouble(match.Groups["settle"].Value),
                ParseDouble(match.Groups["viewport"].Value)));
        }

        return timings;
    }

    private static List<ClickInterval> BuildClickIntervals(IReadOnlyList<ScanEvent> events)
    {
        var intervals = new List<ClickInterval>();
        for (var i = 0; i < events.Count; i++)
        {
            var item = events[i];
            if (item.Kind != "CELL_CLICK" || !CellClickRegex.IsMatch(item.Detail))
            {
                continue;
            }

            var afterScroll = false;
            for (var j = i + 1; j < events.Count; j++)
            {
                if (events[j].Kind == "ROW_SCROLL_START")
                {
                    afterScroll = true;
                }

                if (events[j].Kind == "CELL_MOVE")
                {
                    intervals.Add(new ClickInterval((events[j].Timestamp - item.Timestamp).TotalMilliseconds, afterScroll));
                    break;
                }
            }
        }

        return intervals;
    }

    private static List<ClickPosition> ParseClickPositions(IReadOnlyList<ScanEvent> events)
    {
        var positions = new List<ClickPosition>();
        foreach (var item in events)
        {
            if (item.Kind != "CELL_CLICK")
            {
                continue;
            }

            var match = SafeBandPositionRegex.Match(item.Detail);
            if (!match.Success)
            {
                continue;
            }

            positions.Add(new ClickPosition(
                ParseInt(match.Groups["logical"].Value),
                ParseInt(match.Groups["visual"].Value),
                ParseInt(match.Groups["top"].Value),
                match.Groups["state"].Value));
        }

        return positions;
    }

    private static bool IsAllowedVisualRow2Click(ClickPosition position, bool overlapMode)
    {
        if (overlapMode && position.VisualRow == 2 && position.LogicalRow == position.VisibleTopLogicalRow + 1)
        {
            return true;
        }

        return position.VisualRow == 2
            && position.LogicalRow == 2
            && position.VisibleTopLogicalRow == 1
            && position.State is "Top" or "TopAndBottom";
    }

    private static List<double> BuildScrollDurations(IReadOnlyList<ScanEvent> events)
    {
        var durations = new List<double>();
        for (var i = 0; i < events.Count; i++)
        {
            if (events[i].Kind != "ROW_SCROLL_START")
            {
                continue;
            }

            for (var j = i + 1; j < events.Count; j++)
            {
                if (events[j].Kind is "ROW_SCROLL_DONE" or "ROW_SCROLL_VERIFY")
                {
                    durations.Add((events[j].Timestamp - events[i].Timestamp).TotalMilliseconds);
                    break;
                }
            }
        }

        return durations;
    }

    private static IReadOnlyList<Dictionary<string, string>> ReadCsv(string file)
    {
        if (!File.Exists(file))
        {
            return Array.Empty<Dictionary<string, string>>();
        }

        var lines = File.ReadAllLines(file);
        if (lines.Length < 2)
        {
            return Array.Empty<Dictionary<string, string>>();
        }

        var headers = lines[0].Split(',');
        var rows = new List<Dictionary<string, string>>();
        for (var i = 1; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
            {
                continue;
            }

            var values = lines[i].Split(',');
            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var c = 0; c < Math.Min(headers.Length, values.Length); c++)
            {
                row[headers[c]] = values[c];
            }

            rows.Add(row);
        }

        return rows;
    }

    private static IEnumerable<double> ReadColumn(IReadOnlyList<Dictionary<string, string>> rows, string column)
    {
        foreach (var row in rows)
        {
            if (row.TryGetValue(column, out var value)
                && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                yield return parsed;
            }
        }
    }

    private static IEnumerable<double> ReadOcrMillisecondsPerItem(IReadOnlyList<Dictionary<string, string>> rows)
    {
        foreach (var row in rows)
        {
            if (!row.TryGetValue("total_ms", out var totalValue)
                || !double.TryParse(totalValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var totalMs)
                || !row.TryGetValue("batch_size", out var batchValue)
                || !double.TryParse(batchValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var batchSize)
                || batchSize <= 0)
            {
                continue;
            }

            yield return totalMs / batchSize;
        }
    }

    private static IEnumerable<double> ReadColumnPerItem(IReadOnlyList<Dictionary<string, string>> rows, string column)
    {
        foreach (var row in rows)
        {
            if (!row.TryGetValue(column, out var value)
                || !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                || !row.TryGetValue("batch_size", out var batchValue)
                || !double.TryParse(batchValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var batchSize)
                || batchSize <= 0)
            {
                continue;
            }

            yield return parsed / batchSize;
        }
    }

    private static DateTime? ParseStartTime(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            if (line.Contains("Start scan.", StringComparison.Ordinal))
            {
                return ParseLineTime(line);
            }
        }

        return null;
    }

    private static DateTime? ParseEndTime(IReadOnlyList<string> lines)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var time = ParseLineTime(lines[i]);
            if (time is not null)
            {
                return time;
            }
        }

        return null;
    }

    private static DateTime? ParseLineTime(string line)
    {
        var end = line.IndexOf(']');
        if (end <= 1 || line[0] != '[')
        {
            return null;
        }

        return DateTime.TryParse(line.Substring(1, end - 1), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var timestamp)
            ? timestamp
            : null;
    }

    private static string ParseStopReason(IReadOnlyList<string> lines)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (line.Contains("Scan canceled.", StringComparison.Ordinal)
                || line.Contains("Stop at #", StringComparison.Ordinal)
                || line.Contains("Scan failed:", StringComparison.Ordinal)
                || line.Contains("End:", StringComparison.Ordinal))
            {
                var close = line.IndexOf("] ", StringComparison.Ordinal);
                return close >= 0 ? line[(close + 2)..] : line;
            }
        }

        return "unknown";
    }

    private static StartSettings? ParseStartSettings(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            var match = StartRegex.Match(line);
            if (match.Success)
            {
                return new StartSettings(
                    ParseInt(match.Groups["workers"].Value),
                    ParseInt(match.Groups["batch"].Value),
                    ParseInt(match.Groups["queue"].Value),
                    ParseInt(match.Groups["intra"].Value));
            }
        }

        return null;
    }

    private static int? ParseMaxItems(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            var match = MaxItemsRegex.Match(line);
            if (match.Success)
            {
                return ParseInt(match.Groups["max"].Value);
            }
        }

        return null;
    }

    private static string ParseTraversal(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            var match = TraversalRegex.Match(line);
            if (match.Success)
            {
                return match.Groups["mode"].Value;
            }
        }

        return "unknown";
    }

    private static OverlapTraversalSummary ParseOverlapTraversalSummary(IReadOnlyList<string> lines, IReadOnlyList<ScanEvent> events)
    {
        int? totalRows = null;
        var completed = false;
        foreach (var line in lines)
        {
            if (totalRows is null)
            {
                var traversalMatch = OverlapTraversalRegex.Match(line);
                if (traversalMatch.Success)
                {
                    totalRows = ParseInt(traversalMatch.Groups["total"].Value);
                }
            }

            if (OverlapCompletedRegex.IsMatch(line))
            {
                completed = true;
            }
        }

        var observed = events.Where(e => e.Kind == "INVENTORY_END_OBSERVED").ToList();
        if (observed.Count == 1 && TryReadEventInt(observed[0], "totalRows", out var actualRows))
            totalRows = actualRows;
        var scanned = new HashSet<int>();
        var consistent = observed.Count <= 1;
        foreach (var e in events.Where(e => e.Kind == "OVERLAP_ROW_SCANNED"))
            if (!TryReadEventInt(e, "logicalRow", out var row) || row < 1 || row > totalRows || !scanned.Add(row))
                consistent = false;
        int missing = totalRows is null ? 0 : Math.Max(0, totalRows.Value - scanned.Count);
        return new OverlapTraversalSummary(totalRows, scanned.Count, missing,
            completed && consistent && (totalRows > 0 || totalRows == 0 && events.Any(e => e.Kind == "EMPTY_GRID_CONFIRMED")) && missing == 0);
    }

    private static bool ValidateCoverage(IReadOnlyList<ScanEvent> events,
        IReadOnlyDictionary<int, (int Row, int Column)> positions, ScanReport report)
    {
        var end = events.Where(e => e.Kind == "INVENTORY_END_OBSERVED").ToArray();
        if (end.Length != 1 || !TryReadEventInt(end[0], "count", out var total) || total != report.LastVisited)
            return false;
        if (total == 0) return report.TotalLogicalRows == 0 && report.LastCompleted == 0
            && positions.Count == 0 && events.Any(e => e.Kind == "EMPTY_GRID_CONFIRMED"
                && TryReadEventInt(e, "samples", out var samples) && samples >= 3)
            && !events.Any(e => e.Kind is "CELL_CLICK" or "ITEM_FILTERED" or "ROW_SCROLL_TICK");
        if (events.Any(e => e.Kind == "ITEM_TARGET_VERIFICATION" && e.Detail.Contains("kind=SingleDisc"))
            && (total != 1 || !events.Any(e => e.Kind == "SINGLE_DISC_SELECTED"))) return false;
        if (total < 1
            || !TryReadEventInt(end[0], "lastRowColumns", out var tail) || tail is < 1 or > 9
            || (report.TotalLogicalRows - 1) * 9 + tail != total || positions.Count != report.LastCompleted)
            return false;
        var covered = new HashSet<int>();
        int previous = 0;
        for (int i = 1; i <= positions.Count; i++)
        {
            if (!positions.TryGetValue(i, out var cell)) return false;
            int ordinal = (cell.Row - 1) * 9 + cell.Column;
            if (ordinal <= previous || ordinal > total || !covered.Add(ordinal)) return false;
            previous = ordinal;
        }
        foreach (var e in events.Where(e => e.Kind == "ITEM_FILTERED"))
            if (!TryReadEventInt(e, "logicalRow", out var row) || row < 1
                || !TryReadEventInt(e, "column", out var col) || col is < 1 or > 9
                || (row - 1) * 9 + col > total || !covered.Add((row - 1) * 9 + col)) return false;
        return covered.Count == total;
    }

    private static DateTime? ParseCaptureEndTime(IReadOnlyList<string> lines)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (line.Contains("End:", StringComparison.Ordinal)
                || CellTimingIndexRegex.IsMatch(line))
            {
                return ParseLineTime(line);
            }
        }

        return null;
    }

    private static IReadOnlyDictionary<int, (int Row, int Column)> ReadAnchorVerifiedPositions(string[] lines, IReadOnlyList<ScanEvent> events)
    {
        var empty = new Dictionary<int, (int Row, int Column)>();
        if (!lines.Any(line => Regex.IsMatch(line, @"SelectionAnchorMode=(Verify|Strict)\b"))
            || events.Any(e => e.Kind is "WHEEL_ANCHOR_CONFLICT" or "ROW_SCROLL_OVERSHOT_BLOCKED")) return empty;
        var verifiedTargets = events.Where(e => e.Kind == "ITEM_TARGET_VERIFICATION"
                && (e.Detail.Contains("kind=ChangedText", StringComparison.Ordinal)
                    || e.Detail.Contains("kind=SingleDisc", StringComparison.Ordinal)
                    || e.Detail.Contains("kind=IdenticalNeighborRoundTrip", StringComparison.Ordinal)))
            .Select(e => TryReadEventInt(e, "index", out var i) ? i : 0).ToHashSet();
        var positions = new Dictionary<int, (int Row, int Column)>();
        var used = new HashSet<(int Row, int Column)>();
        var currentTop = 1;
        var anchorTop = 0;
        var wheelTop = 0;
        var advance = 1;
        var covered = false;
        var fallback = false;
        foreach (var e in events)
        {
            if (e.Kind == "WHEEL_ANCHOR_FALLBACK")
            {
                if (fallback || !e.Detail.Contains("reason=release_anchor_unavailable")
                    || !TryReadEventInt(e, "fromTop", out var top) || top != currentTop) return empty;
                fallback = true;
            }
            if (e.Kind == "WHEEL_ANCHOR_DECISION")
            {
                var verified = fallback
                    ? e.Detail.Contains("source=fallback") && e.Detail.Contains("reason=verified_overlap_one_row")
                        && e.Detail.Contains("rowsAdvanced=1")
                    : e.Detail.Contains("source=anchor", StringComparison.Ordinal);
                fallback = false;
                if (!verified
                    || !TryReadEventInt(e, "rowsAdvanced", out advance) || advance is < 1 or > 2
                    || (advance == 2 && !e.Detail.Contains("reason=verified_two_row_recovery", StringComparison.Ordinal))
                    || !TryReadEventInt(e, "fromTop", out anchorTop) || anchorTop != currentTop) return empty;
            }
            else if (e.Kind == "ROW_SCROLL_DONE")
            {
                if (!TryReadEventInt(e, "fromTop", out wheelTop) || wheelTop != currentTop || anchorTop != currentTop
                    || !TryReadEventInt(e, "rowsAdvanced", out var moved) || moved != advance) return empty;
                covered = false;
            }
            else if (e.Kind == "OVERLAP_SCROLL_TWO_ROW_COVERAGE_ACCEPTED")
            {
                if (advance != 2 || wheelTop != currentTop || !TryReadEventInt(e, "fromTop", out var from)
                    || from != currentTop || !TryReadEventInt(e, "coveredThrough", out var last) || last != from + 2)
                    return empty;
                covered = true;
            }
            else if (e.Kind == "OVERLAP_SCROLL_ACCEPTED")
            {
                if (!TryReadEventInt(e, "fromTop", out var from) || !TryReadEventInt(e, "toTop", out var to)
                    || from != currentTop || to != currentTop + advance || anchorTop != currentTop || wheelTop != currentTop
                    || (advance == 2 && !covered)) return empty;
                currentTop = to;
            }
            else if (e.Kind == "CELL_TIMING" && TryReadEventInt(e, "index", out var index)
                && TryReadEventInt(e, "logicalRow", out var row) && TryReadEventInt(e, "visualRow", out var visual))
            {
                var column = Regex.Match(e.Detail, @"\bcol=(\d+)/(\d+)");
                if (!column.Success) return empty;
                var col = int.Parse(column.Groups[1].Value, CultureInfo.InvariantCulture);
                var columns = int.Parse(column.Groups[2].Value, CultureInfo.InvariantCulture);
                if (row - visual + 1 != currentTop || visual is < 1 or > 4 || col < 1 || col > columns
                    || positions.ContainsKey(index) || !used.Add((row, col))) return empty;
                if (verifiedTargets.Contains(index)) positions[index] = (row, col);
            }
        }
        // First-pair transactions do not emit CELL_TIMING for their two captures. New scanners
        // also carry immutable, producer-verified positions through OCR and emit them here.
        var explicitIndices = new HashSet<int>();
        foreach (var e in events.Where(e => e.Kind == "ITEM_POSITION_VERIFIED"))
        {
            if (!TryReadEventInt(e, "index", out var index) || index < 1 || !explicitIndices.Add(index)
                || !verifiedTargets.Contains(index) || !TryReadEventInt(e, "logicalRow", out var row)
                || !TryReadEventInt(e, "column", out var col) || row < 1 || row > currentTop + 3 || col is < 1 or > 9) return empty;
            if (positions.TryGetValue(index, out var prior))
            {
                if (prior != (row, col)) return empty;
            }
            else if (!used.Add((row, col))) return empty;
            positions[index] = (row, col);
        }
        return fallback ? empty : positions;
    }

    private static ExportStats ReadExportStats(string exportFile, IReadOnlySet<int> verifiedIdenticalNeighborIndices,
        IReadOnlyDictionary<int, (int Row, int Column)> verifiedPositions, IReadOnlySet<int> skipped)
    {
        if (!File.Exists(exportFile))
        {
            return new ExportStats(null, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        try
        {
            var rules = WikiData.Load().StatRules;
            using var document = JsonDocument.Parse(File.ReadAllText(exportFile));
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return new ExportStats(null, 0, 0, 0, 0, 0, 0, 0, 0);
            }

            var previousIndex = 0;
            var indicesValid = true;
            var itemCount = 0;
            var fingerprints = new Dictionary<string, int>(StringComparer.Ordinal);
            var firstIndices = new Dictionary<string, int>(StringComparer.Ordinal);
            string? previousFingerprint = null;
            var verifiedAdjacentDuplicates = 0;
            var verifiedPositionDuplicates = 0;
            var unverifiedDuplicates = 0;
            var slotOutOfRange = 0;
            var slotMainStatViolation = 0;
            var slotFixedValueViolation = 0;
            foreach (var item in document.RootElement.EnumerateArray())
            {
                itemCount++;
                var export = item.Deserialize<DriveDiscExport>(JsonDefaults.Read);
                if (export is null) return default;
                var index = export.Index;
                var expected = previousIndex + 1;
                while (skipped.Contains(expected)) expected++;
                indicesValid &= index == expected && new DriveDiscLevel(export.Level, export.MaxLevel).Matches(export.Rarity)
                    && !string.IsNullOrWhiteSpace(export.Name) && export.SubStats is not null;
                var fingerprint = ExportFingerprint(item);
                var alreadySeen = fingerprints.ContainsKey(fingerprint);
                if (alreadySeen)
                {
                    var adjacent = index == previousIndex + 1 && string.Equals(previousFingerprint, fingerprint, StringComparison.Ordinal);
                    var verifiedAdjacent = adjacent && verifiedIdenticalNeighborIndices.Contains(index);
                    if (verifiedAdjacent)
                    {
                        verifiedAdjacentDuplicates++;
                    }
                    // Adjacent identical items need neighbor round-trip evidence even with a verified position.
                    else if (!adjacent
                        && verifiedPositions.TryGetValue(index, out var position)
                        && verifiedPositions.TryGetValue(firstIndices[fingerprint], out var firstPosition)
                        && position != firstPosition)
                    {
                        verifiedPositionDuplicates++;
                    }
                    else
                    {
                        unverifiedDuplicates++;
                    }
                }

                fingerprints[fingerprint] = fingerprints.TryGetValue(fingerprint, out var count) ? count + 1 : 1;
                firstIndices.TryAdd(fingerprint, index);
                previousIndex = index;
                previousFingerprint = fingerprint;
                if (export is not null)
                {
                    var issues = DriveDiscSlotSafety.Validate(export, rules);
                    if (issues.Any(issue => issue.Code == DriveDiscSlotSafety.SlotOutOfRange))
                    {
                        slotOutOfRange++;
                    }

                    if (issues.Any(issue => issue.Code == DriveDiscSlotSafety.SlotMainStatViolation
                        || issue.Code == DriveDiscSlotSafety.MissingMainStat))
                    {
                        slotMainStatViolation++;
                    }

                    if (issues.Any(issue => issue.Code == DriveDiscSlotSafety.SlotFixedValueViolation))
                    {
                        slotFixedValueViolation++;
                    }
                }
            }

            var duplicateGroups = fingerprints.Values.Count(count => count > 1);
            var duplicateItems = fingerprints.Values.Where(count => count > 1).Sum();
            return new ExportStats(
                itemCount,
                duplicateGroups,
                duplicateItems,
                verifiedAdjacentDuplicates,
                verifiedPositionDuplicates,
                unverifiedDuplicates,
                slotOutOfRange,
                slotMainStatViolation,
                slotFixedValueViolation, indicesValid);
        }
        catch
        {
            return new ExportStats(null, 0, 0, 0, 0, 0, 0, 0, 0);
        }
    }

    internal static bool IsCompleteVariableRoiLayout(int visibleRois, int totalRois)
    {
        const int requiredCoreRois = 4;
        return totalRois >= requiredCoreRois
            && visibleRois >= requiredCoreRois
            && visibleRois <= totalRois
            && (visibleRois - requiredCoreRois) % 2 == 0;
    }

    private static string ResolveExportFile(string scanDirectory, string? terminalExportFile)
    {
        if (!string.IsNullOrWhiteSpace(terminalExportFile))
        {
            return Path.Combine(scanDirectory, Path.GetFileName(terminalExportFile));
        }

        var complete = Path.Combine(scanDirectory, "export.json");
        return File.Exists(complete)
            ? complete
            : Path.Combine(scanDirectory, "export.partial.json");
    }

    private static string ExportFingerprint(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Object => "{" + string.Join(",", element.EnumerateObject()
                .Where(property => !string.Equals(property.Name, "序号", StringComparison.Ordinal))
                .OrderBy(property => property.Name, StringComparer.Ordinal)
                .Select(property => $"{property.Name}:{ExportFingerprint(property.Value)}")) + "}",
            JsonValueKind.Array => "[" + string.Join(",", element.EnumerateArray().Select(ExportFingerprint)) + "]",
            JsonValueKind.String => "s:" + (element.GetString() ?? ""),
            JsonValueKind.Number => "n:" + element.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => "null",
            _ => element.GetRawText()
        };
    }

    private static CounterSnapshot? ParseLastCounters(IReadOnlyList<string> lines)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var match = CounterRegex.Match(lines[i]);
            if (match.Success)
            {
                return new CounterSnapshot(
                    ParseInt(match.Groups["visited"].Value),
                    ParseInt(match.Groups["queued"].Value),
                    ParseInt(match.Groups["completed"].Value),
                    ParseInt(match.Groups["failed"].Value));
            }
        }

        return null;
    }

    private static ScanTerminalSnapshot? ParseScanTerminal(IReadOnlyList<ScanEvent> events)
    {
        for (var i = events.Count - 1; i >= 0; i--)
        {
            if (!string.Equals(events[i].Kind, "SCAN_TERMINAL", StringComparison.Ordinal))
            {
                continue;
            }

            var match = TerminalDetailRegex.Match(events[i].Detail);
            if (!match.Success)
            {
                continue;
            }

            return new ScanTerminalSnapshot(
                new CounterSnapshot(
                    ParseInt(match.Groups["visited"].Value),
                    ParseInt(match.Groups["queued"].Value),
                    ParseInt(match.Groups["completed"].Value),
                    ParseInt(match.Groups["failed"].Value)),
                bool.Parse(match.Groups["partial"].Value),
                match.Groups["termination"].Value,
                match.Groups["export"].Value.Trim());
        }

        return null;
    }

    private static CounterSnapshot? ParseScanOnceCounters(string resultFile)
    {
        if (!File.Exists(resultFile))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(resultFile));
            var root = document.RootElement;
            return new CounterSnapshot(
                ReadJsonInt(root, "Visited"),
                ReadJsonInt(root, "Queued"),
                ReadJsonInt(root, "Completed"),
                ReadJsonInt(root, "Failed"));
        }
        catch
        {
            return null;
        }
    }

    private static int ReadJsonInt(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.TryGetInt32(out var value)
            ? value
            : 0;
    }

    private static CounterSnapshot? ParseResourceCounters(IReadOnlyList<Dictionary<string, string>> rows)
    {
        if (rows.Count == 0)
        {
            return null;
        }

        var last = rows[^1];
        return new CounterSnapshot(
            ReadInt(last, "visited"),
            ReadInt(last, "queued"),
            ReadInt(last, "completed"),
            ReadInt(last, "failed"));
    }

    private static string ParseProfileRoute(IEnumerable<string> lines)
    {
        var routes = lines
            .Where(line => line.Contains("FAST_OCR_PROFILE_ROUTE", StringComparison.Ordinal))
            .Select(line => Regex.Match(line, @"route=(?<route>[^,\s]+)"))
            .Where(match => match.Success)
            .Select(match => match.Groups["route"].Value)
            .GroupBy(route => route, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => $"{NormalizeMetricName(group.Key)}:{group.Count()}");
        var summary = string.Join("+", routes);
        return string.IsNullOrWhiteSpace(summary) ? "none" : summary;
    }

    private static string ParseFastAcceptByProfileFamily(IReadOnlyList<Dictionary<string, string>> rows)
    {
        var groups = rows
            .Where(row => row.TryGetValue("source", out var source)
                && source.Equals("fast", StringComparison.OrdinalIgnoreCase))
            .Select(row => row.TryGetValue("source_family_id", out var family) && !string.IsNullOrWhiteSpace(family)
                ? family
                : "unknown")
            .GroupBy(family => family, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => $"{NormalizeMetricName(group.Key)}:{group.Count()}");
        var summary = string.Join("+", groups);
        return string.IsNullOrWhiteSpace(summary) ? "none" : summary;
    }

    private static int CountRowsWithColumn(IReadOnlyList<Dictionary<string, string>> rows, string column)
    {
        return rows.Count(row => row.ContainsKey(column));
    }

    private static int CountFastExactProfileAccepts(IReadOnlyList<Dictionary<string, string>> rows)
    {
        return rows.Count(row => row.TryGetValue("source", out var source)
            && source.Equals("fast", StringComparison.OrdinalIgnoreCase)
            && row.TryGetValue("reason", out var reason)
            && reason.StartsWith("profile_exact:", StringComparison.OrdinalIgnoreCase));
    }

    private static int CountBool(IReadOnlyList<Dictionary<string, string>> rows, string column, bool expected)
    {
        return rows.Count(row => row.TryGetValue(column, out var value)
            && bool.TryParse(value, out var parsed)
            && parsed == expected);
    }

    private static void WriteReport(string prefix, ScanReport report)
    {
        Write(prefix, "scan_dir", report.ScanDirectory);
        Write(prefix, "scan_name", Path.GetFileName(report.ScanDirectory));
        Write(prefix, "duration_sec", report.DurationSeconds);
        Write(prefix, "capture_duration_sec", report.CaptureDurationSeconds);
        Write(prefix, "cell_timing_per_sec", report.CellTimingPerSecond);
        Write(prefix, "capture_cell_timing_per_sec", report.CaptureCellTimingPerSecond);
        Write(prefix, "queued_per_sec", report.QueuedPerSecond);
        Write(prefix, "capture_queued_per_sec", report.CaptureQueuedPerSecond);
        Write(prefix, "completed_per_sec", report.CompletedPerSecond);
        Write(prefix, "capture_limited", report.CaptureLimited.ToString(CultureInfo.InvariantCulture).ToLowerInvariant());
        Write(prefix, "stop_reason", report.StopReason);
        Write(prefix, "partial", report.Partial);
        Write(prefix, "termination_code", report.TerminationCode);
        Write(prefix, "export_file", report.ExportFileName);
        Write(prefix, "traversal", report.Traversal);
        Write(prefix, "row_advance_mode", report.RowAdvanceMode);
        Write(prefix, "ocr_workers", report.OcrWorkers);
        Write(prefix, "ocr_batch_setting", report.OcrBatchSizeSetting);
        Write(prefix, "ocr_queue_capacity", report.OcrQueueCapacity);
        Write(prefix, "ocr_intra_op_threads", report.OcrIntraOpThreads);
        Write(prefix, "max_items_setting", report.MaxItemsSetting);
        Write(prefix, "profile_id", report.ProfileId);
        Write(prefix, "training_profile_id", report.TrainingProfileId);
        Write(prefix, "profile_family_id", report.ProfileFamilyId);
        Write(prefix, "profile_geometry_status", report.ProfileGeometryStatus);
        Write(prefix, "profile_requested_id", report.RequestedProfileId);
        Write(prefix, "profile_detected_id", report.DetectedProfileId);
        Write(prefix, "profile_detected_geometry", report.ProfileDetectedGeometry);
        Write(prefix, "profile_route", report.ProfileRoute);
        Write(prefix, "fast_accept_by_profile_family", report.FastAcceptByProfileFamily);
        Write(prefix, "fast_exact_profile_accept_count", report.FastExactProfileAcceptCount);
        Write(prefix, "health_fallback_count", report.HealthFallbackCount);
        Write(prefix, "canonical_crop_succeeded_count", report.CanonicalCropSucceededCount);
        Write(prefix, "canonical_crop_fallback_count", report.CanonicalCropFallbackCount);
        Write(prefix, "canonical_crop_fallback_rate", PercentValue(report.CanonicalCropFallbackCount, report.CanonicalCropDecisionCount));
        Write(prefix, "export_items", report.ExportItemCount);
        Write(prefix, "export_matches_completed", ExportMatchesCompleted(report));
        Write(prefix, "export_duplicate_groups", report.ExportDuplicateGroupCount);
        Write(prefix, "export_duplicate_items", report.ExportDuplicateItemCount);
        Write(prefix, "export_verified_adjacent_duplicates", report.ExportVerifiedAdjacentDuplicateCount);
        Write(prefix, "export_verified_position_duplicates", report.ExportVerifiedPositionDuplicateCount);
        Write(prefix, "export_unverified_duplicates", report.ExportUnverifiedDuplicateCount);
        Write(prefix, "slot_out_of_range_count", report.SlotOutOfRangeCount);
        Write(prefix, "slot_mainstat_violation_count", report.SlotMainStatViolationCount);
        Write(prefix, "slot_fixed_value_violation_count", report.SlotFixedValueViolationCount);
        Write(prefix, "slot_safety_pass", report.SlotSafetyPass.ToString(CultureInfo.InvariantCulture).ToLowerInvariant());
        Write(prefix, "error_files", report.ErrorFileCount);
        Write(prefix, "non15_files", report.Non15FileCount);
        Write(prefix, "last_visited", report.LastVisited);
        Write(prefix, "last_queued", report.LastQueued);
        Write(prefix, "last_completed", report.LastCompleted);
        Write(prefix, "last_failed", report.LastFailed);
        Write(prefix, "cell_timing_count", report.CellTimingCount);
        Write(prefix, "fallback_count", report.EffectiveFallbackCount);
        Write(prefix, "fallback_rate_percent", Percent(report.EffectiveFallbackCount, Math.Max(report.CellTimingCount, report.ClickAll.Count)));
        Write(prefix, "selection_only_accept_count", report.SelectionOnlyAcceptCount);
        Write(prefix, "post_scroll_selection_only_blocked_count", report.PostScrollSelectionOnlyBlockedCount);
        Write(prefix, "weak_panel_change_blocked_count", report.WeakPanelChangeBlockedCount);
        Write(prefix, "quick_accept_count", report.QuickAcceptCount);
        foreach (var (key, count) in report.Recovery.Counts)
            Write(prefix, key, count);
        foreach (var (key, stats) in report.Recovery.Stages)
            WriteStats(prefix, key, stats);
        Write(prefix, "quick_reject_count", report.QuickRejectCount);
        Write(prefix, "quick_accept_rate_percent", Percent(report.QuickAcceptCount, Math.Max(1, report.QuickAcceptCount + report.QuickRejectCount)));
        Write(prefix, "panel_stable_source_panel_count", report.PanelStablePanelCount);
        Write(prefix, "panel_stable_source_text_core_count", report.PanelStableTextCoreCount);
        Write(prefix, "panel_stable_text_core_rate_percent", Percent(report.PanelStableTextCoreCount, Math.Max(1, report.PanelStablePanelCount + report.PanelStableTextCoreCount)));
        Write(prefix, "post_scroll_adaptive_accept_count", report.PostScrollAdaptiveAcceptCount);
        Write(prefix, "post_scroll_safe_accept_count", report.PostScrollSafeAcceptCount);
        Write(prefix, "before_min_accept_count", report.BeforeMinAcceptGateCount);
        Write(prefix, "floor_wait_limited_count", report.FloorWaitLimitedCount);
        Write(prefix, "panel_floor_mode", string.Join("+", report.PanelFloorModes.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => $"{NormalizeMetricName(pair.Key)}:{pair.Value}")));
        Write(prefix, "visual_row2_clicks", report.VisualRow2ClickCount);
        Write(prefix, "unsafe_visual_row2_clicks", report.UnsafeVisualRow2ClickCount);
        Write(prefix, "overlap_viewport_count", report.OverlapViewportCount);
        Write(prefix, "overlap_row_scanned_count", report.OverlapRowScannedCount);
        Write(prefix, "overlap_scroll_accepted_count", report.OverlapScrollAcceptedCount);
        Write(prefix, "overlap_conflict_count", report.OverlapConflictCount);
        Write(prefix, "overlap_conflict_recheck_count", report.OverlapConflictRecheckCount);
        Write(prefix, "overlap_conflict_recovered_count", report.OverlapConflictRecoveredCount);
        Write(prefix, "overlap_ambiguous_accept_count", report.OverlapAmbiguousAcceptCount);
        Write(prefix, "overlap_confirmed_two_row_accept_count", report.OverlapConfirmedTwoRowAcceptCount);
        Write(prefix, "overlap_hard_stop_count", report.OverlapHardStopCount);
        Write(prefix, "full_scan_expected", report.FullScanExpected.ToString(CultureInfo.InvariantCulture).ToLowerInvariant());
        Write(prefix, "traversal_complete", report.TraversalComplete.ToString().ToLowerInvariant());
        Write(prefix, "terminal_recorded", report.HasTerminal.ToString().ToLowerInvariant());
        Write(prefix, "full_scan_complete", report.FullScanComplete.ToString(CultureInfo.InvariantCulture).ToLowerInvariant());
        Write(prefix, "effective_full_scan_complete", report.EffectiveFullScanComplete.ToString(CultureInfo.InvariantCulture).ToLowerInvariant());
        Write(prefix, "missing_logical_rows_count", report.OverlapMissingLogicalRowsCount);
        Write(prefix, "scanned_logical_rows_count", report.OverlapScannedLogicalRowsCount);
        Write(prefix, "total_rows", report.TotalLogicalRows);
        Write(prefix, "row_scroll_overshot_count", report.RowScrollOvershotCount);
        Write(prefix, "row_scroll_recovery_accepted_count", report.RowScrollRecoveryAcceptedCount);
        Write(prefix, "row_scroll_recovery_fail_count", report.RowScrollRecoveryFailCount);
        Write(prefix, "row_scroll_strict_stop_count", report.RowScrollStrictStopCount);
        Write(prefix, "row_scroll_no_move_count", report.RowScrollNoMoveCount);
        Write(prefix, "row_scroll_ambiguous_count", report.RowScrollAmbiguousCount);
        Write(prefix, "row_scroll_settle_start_count", report.RowScrollSettleStartCount);
        Write(prefix, "row_scroll_settle_accept_count", report.RowScrollSettleAcceptCount);
        Write(prefix, "row_scroll_settle_timeout_count", report.RowScrollSettleTimeoutCount);
        Write(prefix, "row_scroll_partial_move_continue_count", report.RowScrollPartialMoveContinueCount);
        Write(prefix, "row_scroll_false_advance_count", report.RowScrollFalseAdvanceCount);
        Write(prefix, "row_scroll_non_unit_done_count", report.NonUnitRowScrollDoneCount);
        Write(prefix, "verified_two_row_scroll_count", report.VerifiedTwoRowScrollCount);
        Write(prefix, "early_panel_capture_count", report.EarlyPanelCaptureCount);
        Write(prefix, "early_panel_direct_swap_count", report.EarlyPanelDirectSwapCount);
        Write(prefix, "panel_target_evidence_count", report.PanelTargetEvidenceCount);
        Write(prefix, "panel_neighbor_roundtrip_count", report.PanelNeighborRoundTripCount);
        Write(prefix, "target_verification_event_count", report.TargetVerificationEventCount);
        Write(prefix, "target_verification_unknown_count", report.TargetVerificationUnknownCount);
        Write(prefix, "target_selection_evidence_missing_count", report.TargetSelectionEvidenceMissingCount);
        Write(prefix, "target_selection_under_stable_count", report.TargetSelectionUnderStableCount);
        Write(prefix, "ocr_drain_start_count", report.OcrDrainStartCount);
        Write(prefix, "ocr_drain_done_count", report.OcrDrainDoneCount);
        Write(prefix, "ocr_drain_remaining_count", report.OcrDrainRemainingCount);
        Write(prefix, "ocr_drain_discarded_count", report.OcrDrainDiscardedCount);
        Write(prefix, "edge_click_blocked_count", report.EdgeClickBlockedCount);
        Write(prefix, "native_edge_click_start_count", report.NativeEdgeClickStartCount);
        Write(prefix, "native_edge_click_settled_count", report.NativeEdgeClickSettledCount);
        Write(prefix, "native_edge_click_changed_count", report.NativeEdgeClickChangedCount);
        Write(prefix, "native_edge_click_hash_fallback_count", report.NativeEdgeClickHashFallbackCount);
        Write(prefix, "native_edge_click_bottom_count", report.NativeEdgeClickBottomCount);
        Write(prefix, "native_edge_click_stop_count", report.NativeEdgeClickStopCount);
        Write(prefix, "native_edge_click_buffer_commit_count", report.NativeEdgeClickBufferCommitCount);
        Write(prefix, "native_edge_wheel_tick_conflict_count", report.NativeEdgeWheelTickConflictCount);
        Write(prefix, "min_visible_rois", report.MinVisibleRois);
        Write(prefix, "incomplete_roi_count", report.IncompleteRoiCount);

        WriteStats(prefix, "same_row_click_ms", report.ClickSameRow);
        WriteStats(prefix, "after_scroll_click_ms", report.ClickAfterScroll);
        WriteStats(prefix, "after_scroll_extra_ms", report.AfterScrollExtra);
        WriteStats(prefix, "all_click_ms", report.ClickAll);
        WriteStats(prefix, "scroll_ms", report.ScrollDuration);
        WriteStats(prefix, "panel_wait_ms", report.PanelWait);
        WriteStats(prefix, "same_row_panel_wait_ms", report.SameRowPanelWait);
        WriteStats(prefix, "post_scroll_first_panel_wait_ms", report.PostScrollFirstPanelWait);
        WriteStats(prefix, "post_scroll_first_cell_total_ms", report.PostScrollFirstCellTotal);
        WriteStats(prefix, "panel_frames", report.PanelFrames);
        WriteStats(prefix, "panel_frames_after_warmup", report.PanelFramesAfterWarmup);
        WriteStats(prefix, "panel_change_ms", report.PanelChange);
        WriteStats(prefix, "selection_change_ms", report.SelectionChange);
        WriteStats(prefix, "panel_roi_ms", report.PanelFullRoi);
        WriteStats(prefix, "roi_complete_frames", report.RoiCompleteFrames);
        WriteStats(prefix, "selected_stable_frames", report.SelectedStableFrames);
        WriteStats(prefix, "panel_stable_ms", report.PanelStable);
        WriteStats(prefix, "panel_text_stable_ms", report.PanelTextStable);
        WriteStats(prefix, "target_selection_stable_frames", report.TargetSelectionStableFrames);
        WriteStats(prefix, "rarity_probe_ms", report.RarityProbe);
        WriteStats(prefix, "selection_probe_ms", report.SelectionProbe);
        WriteStats(prefix, "capture_ms", report.PanelCapture);
        WriteStats(prefix, "frame_capture_ms", report.PanelCapture);
        WriteStats(prefix, "panel_signature_ms", report.PanelSignature);
        WriteStats(prefix, "visible_roi_ms", report.VisibleRoi);
        WriteStats(prefix, "frame_loop_ms", report.FrameLoop);
        WriteStats(prefix, "frame_to_bitmap_ms", report.FrameToBitmap);
        WriteStats(prefix, "bitmap_created_count", report.BitmapCreatedCount);
        WriteStats(prefix, "adaptive_throttle_ms", report.AdaptiveThrottle);
        WriteStats(prefix, "ocr_backlog_before_enqueue", report.OcrBacklogBeforeEnqueue);
        WriteStats(prefix, "adaptive_panel_min_ms", report.AdaptivePanelMin);
        WriteStats(prefix, "panel_min_floor_ms", report.PanelMinAcceptFloor);
        WriteStats(prefix, "same_row_panel_floor_ms", report.SameRowPanelFloor);
        WriteStats(prefix, "post_scroll_panel_floor_ms", report.PostScrollPanelFloor);
        WriteStats(prefix, "floor_wait_limited_ms", report.FloorWaitLimited);
        WriteStats(prefix, "panel_accept_elapsed_vs_floor_ms", report.PanelAcceptElapsedVsFloor);
        WriteStats(prefix, "scroll_tick_delay_ms", report.ScrollTickDelay);
        WriteStats(prefix, "scroll_tick_wait_ms", report.ScrollTickWait);
        WriteStats(prefix, "scroll_list_stable_ms", report.ScrollListStable);
        WriteStats(prefix, "row_scroll_settle_ms", report.RowScrollSettle);
        WriteStats(prefix, "row_signature_ms", report.RowSignature);
        WriteStats(prefix, "post_scroll_viewport_ms", report.PostScrollViewport);
        WriteStats(prefix, "cell_total_ms", report.CellTotal);
        WriteStats(prefix, "enqueue_wait_ms", report.EnqueueWait);
        WriteStats(prefix, "fallback_panel_wait_ms", report.FallbackPanelWait);
        WriteStats(prefix, "normal_panel_wait_ms", report.NormalPanelWait);
        WriteStats(prefix, "ocr_batch_size", report.OcrBatchSize);
        WriteStats(prefix, "ocr_bitmap_to_mat_ms", report.OcrBitmapToMat);
        WriteStats(prefix, "ocr_preprocess_ms", report.OcrPreprocess);
        WriteStats(prefix, "ocr_inference_ms", report.OcrInference);
        WriteStats(prefix, "ocr_decode_ms", report.OcrDecode);
        WriteStats(prefix, "ocr_total_ms", report.OcrTotal);
        WriteStats(prefix, "ocr_total_ms_per_item", report.OcrTotalPerItem);
        WriteStats(prefix, "ocr_clean_ms", report.OcrClean);
        WriteStats(prefix, "ocr_backlog", report.OcrBacklog);
        WriteStats(prefix, "fast_match_ms_per_item", report.FastMatchMsPerItem);
        WriteStats(prefix, "fast_accepted_per_item", report.FastAcceptedPerItem);
        WriteStats(prefix, "fast_rejected_per_item", report.FastRejectedPerItem);
        WriteStats(prefix, "ppocr_roi_per_item", report.PpOcrRoiPerItem);
        WriteStats(prefix, "v6_feature_ms", report.FastOcrFeatureMs);
        WriteStats(prefix, "scanner_cpu_percent", report.ScannerCpu);
        WriteStats(prefix, "resource_ocr_backlog", report.ResourceBacklog);
        foreach (var (reason, count) in report.AcceptGateReasons.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            Write(prefix, $"accept_gate_reason_{NormalizeMetricName(reason)}_count", count);
        }
    }

    private static void WriteDeltaReport(ScanReport current, ScanReport baseline)
    {
        WriteDelta("same_row_click_delta_percent", current.ClickSameRow.Average, baseline.ClickSameRow.Average);
        WriteDelta("after_scroll_click_delta_percent", current.ClickAfterScroll.Average, baseline.ClickAfterScroll.Average);
        WriteDelta("after_scroll_extra_delta_percent", current.AfterScrollExtra.Average, baseline.AfterScrollExtra.Average);
        WriteDelta("all_click_delta_percent", current.ClickAll.Average, baseline.ClickAll.Average);
        WriteDelta("cell_timing_per_sec_delta_percent", current.CellTimingPerSecond, baseline.CellTimingPerSecond);
        WriteDelta("capture_cell_timing_per_sec_delta_percent", current.CaptureCellTimingPerSecond, baseline.CaptureCellTimingPerSecond);
        WriteDelta("queued_per_sec_delta_percent", current.QueuedPerSecond, baseline.QueuedPerSecond);
        WriteDelta("capture_queued_per_sec_delta_percent", current.CaptureQueuedPerSecond, baseline.CaptureQueuedPerSecond);
        WriteDelta("panel_wait_delta_percent", current.PanelWait.Average, baseline.PanelWait.Average);
        WriteDelta("same_row_panel_wait_delta_percent", current.SameRowPanelWait.Average, baseline.SameRowPanelWait.Average);
        WriteDelta("post_scroll_first_panel_wait_delta_percent", current.PostScrollFirstPanelWait.Average, baseline.PostScrollFirstPanelWait.Average);
        WriteDelta("post_scroll_first_cell_total_delta_percent", current.PostScrollFirstCellTotal.Average, baseline.PostScrollFirstCellTotal.Average);
        WriteDelta("panel_frames_delta_percent", current.PanelFrames.Average, baseline.PanelFrames.Average);
        WriteDelta("panel_frames_after_warmup_delta_percent", current.PanelFramesAfterWarmup.Average, baseline.PanelFramesAfterWarmup.Average);
        WriteDelta("panel_change_delta_percent", current.PanelChange.Average, baseline.PanelChange.Average);
        WriteDelta("selection_change_delta_percent", current.SelectionChange.Average, baseline.SelectionChange.Average);
        WriteDelta("panel_roi_delta_percent", current.PanelFullRoi.Average, baseline.PanelFullRoi.Average);
        WriteDelta("roi_complete_frames_delta_percent", current.RoiCompleteFrames.Average, baseline.RoiCompleteFrames.Average);
        WriteDelta("selected_stable_frames_delta_percent", current.SelectedStableFrames.Average, baseline.SelectedStableFrames.Average);
        WriteDelta("panel_stable_delta_percent", current.PanelStable.Average, baseline.PanelStable.Average);
        WriteDelta("panel_text_stable_delta_percent", current.PanelTextStable.Average, baseline.PanelTextStable.Average);
        WriteDelta("rarity_probe_delta_percent", current.RarityProbe.Average, baseline.RarityProbe.Average);
        WriteDelta("selection_probe_delta_percent", current.SelectionProbe.Average, baseline.SelectionProbe.Average);
        WriteDelta("capture_ms_delta_percent", current.PanelCapture.Average, baseline.PanelCapture.Average);
        WriteDelta("frame_to_bitmap_ms_delta_percent", current.FrameToBitmap.Average, baseline.FrameToBitmap.Average);
        WriteDelta("panel_signature_delta_percent", current.PanelSignature.Average, baseline.PanelSignature.Average);
        WriteDelta("visible_roi_delta_percent", current.VisibleRoi.Average, baseline.VisibleRoi.Average);
        WriteDelta("scroll_list_stable_delta_percent", current.ScrollListStable.Average, baseline.ScrollListStable.Average);
        WriteDelta("row_scroll_settle_delta_percent", current.RowScrollSettle.Average, baseline.RowScrollSettle.Average);
        WriteDelta("row_signature_delta_percent", current.RowSignature.Average, baseline.RowSignature.Average);
        WriteDelta("ocr_total_delta_percent", current.OcrTotal.Average, baseline.OcrTotal.Average);
        WriteDelta("ocr_total_per_item_delta_percent", current.OcrTotalPerItem.Average, baseline.OcrTotalPerItem.Average);
        WriteDelta("ppocr_roi_per_item_delta_percent", current.PpOcrRoiPerItem.Average, baseline.PpOcrRoiPerItem.Average);
        WriteDelta("fast_accepted_per_item_delta_percent", current.FastAcceptedPerItem.Average, baseline.FastAcceptedPerItem.Average);
        WriteDelta("fallback_rate_delta_percent",
            PercentValue(current.EffectiveFallbackCount, Math.Max(current.CellTimingCount, current.ClickAll.Count)),
            PercentValue(baseline.EffectiveFallbackCount, Math.Max(baseline.CellTimingCount, baseline.ClickAll.Count)));
    }

    private static void WriteDiagnosis(ScanReport report)
    {
        Write("current", "selection_anchor_mode", report.SelectionAnchorMode);
        Write("current", "wheel_anchor_one_row_count", report.WheelAnchorOneRowCount);
        Write("current", "wheel_anchor_fallback_count", report.WheelAnchorFallbackCount);
        Write("current", "wheel_anchor_conflict_count", report.WheelAnchorConflictCount);
        Write("current", "wheel_anchor_arm_count", report.WheelAnchorArmCount);
        Write("current", "wheel_anchor_rescue_count", report.WheelAnchorRescueCount);
        Write("current", "wheel_anchor_bottom_confirmed_count", report.WheelAnchorBottomCount);
        Write("current", "wheel_anchor_baseline_count", report.WheelAnchorBaselineCount);
        Write("current", "wheel_anchor_unavailable_count", report.WheelAnchorUnavailableCount);
        WriteStats("current", "wheel_anchor_detect_ms", report.WheelAnchorDetect);
        WriteStats("current", "wheel_anchor_release_samples", report.WheelAnchorReleaseSamples);
        Write("acceptance", "wheel_anchor_detect_budget", !report.WheelAnchorDetect.HasData ? "skip" : report.WheelAnchorDetect.P90 <= 2 ? "pass" : "risk");
        Write("acceptance", "wheel_anchor_arm_rate", report.WheelAnchorBaselineCount == 0 ? "skip"
            : report.WheelAnchorArmCount * 10 <= report.WheelAnchorBaselineCount ? "pass" : "risk");
        Write("acceptance", "selection_anchor_policy_valid", report.SelectionAnchorPolicyInvalid ? "risk" : "pass");
        Write("acceptance", "wheel_anchor_accepts_explained", !report.AnchorVerify ? "skip" : report.AnchorAcceptsExplained ? "pass" : "fail");
        Write("acceptance", "wheel_anchor_no_conflict", report.WheelAnchorConflictCount == 0 ? "pass" : "fail");
        Write("acceptance", "wheel_anchor_shadow_agreement", !report.AnchorShadow ? "skip" : report.WheelAnchorDisagreementCount == 0 ? "pass" : "fail");
        Write("acceptance", "wheel_anchor_no_fallback", !report.AnchorVerify ? "skip" : report.WheelAnchorFallbackCount == 0 ? "pass" : report.AnchorStrict ? "fail" : "risk");
        var panelHigh = report.PanelWait.HasData && report.PanelWait.Average >= 180;
        var scrollHigh = report.ClickAfterScroll.HasData
            && report.ClickSameRow.HasData
            && report.ClickAfterScroll.Average >= report.ClickSameRow.Average * 2.0;
        var backlogHigh = report.ResourceBacklog.HasData
            && report.OcrWorkers is > 0
            && report.ResourceBacklog.Maximum >= report.OcrWorkers.Value * 2;
        var ocrHigh = report.OcrTotal.HasData && report.OcrBacklog.HasData && report.OcrBacklog.Maximum >= 4;

        Write("diagnosis", "panel_wait", panelHigh ? "high: tune panel settle/poll/fallback next" : "ok");
        Write("diagnosis", "scroll_wait", scrollHigh ? "high: tune list stable wait carefully" : "ok");
        Write("diagnosis", "ocr", backlogHigh || ocrHigh ? "high: review ocr_diagnostics.csv and OCR settings" : "ok");
        Write("diagnosis", "roi_integrity", report.IncompleteRoiCount > 0 ? "risk: incomplete ROI captures present" : "ok");
        Write("diagnosis", "safe_band", report.UnsafeVisualRow2ClickCount > 0 ? "risk: middle visual row 2 clicks present" : "ok");
        Write("acceptance", "no_incomplete_roi", report.IncompleteRoiCount == 0 ? "pass" : "fail");
        Write("acceptance", "no_error_files", report.ErrorFileCount == 0 ? "pass" : "fail");
        Write("acceptance", "export_consistency", report.ExportConsistent ? "pass" : "fail");
        Write("acceptance", "no_export_duplicates", report.ExportUnverifiedDuplicateCount == 0 ? "pass" : "fail");
        Write("acceptance", "slot_safety", report.SlotSafetyPass ? "pass" : "fail");
        Write("acceptance", "backlog_not_saturated", IsBacklogSaturated(report) ? "risk" : "pass");
        Write("acceptance", "no_unsafe_visual_row2", report.UnsafeVisualRow2ClickCount == 0 ? "pass" : "fail");
        Write("acceptance", "overlap_rows_complete", string.Equals(report.Traversal, "overlap-signature-page", StringComparison.OrdinalIgnoreCase) && report.OverlapRowScannedCount > 0 && report.LastQueued == report.ExportItemCount ? "pass" : "skip");
        Write("acceptance", "overlap_no_hard_stop", report.OverlapHardStopCount == 0 ? "pass" : "fail");
        var nativeEdgeActive = string.Equals(report.RowAdvanceMode, "NativeEdgeClick", StringComparison.OrdinalIgnoreCase);
        Write("acceptance", "native_edge_no_stop", !nativeEdgeActive ? "skip" : report.NativeEdgeClickStopCount == 0 ? "pass" : "fail");
        Write("acceptance", "native_edge_no_wheel_tick", !nativeEdgeActive ? "skip" : report.NativeEdgeWheelTickConflictCount == 0 ? "pass" : "fail");
        var validNonLevel15Stop = report.ValidLevelStop;
        Write("acceptance", "overlap_no_missing_rows", !report.FullScanExpected || validNonLevel15Stop ? "skip" : report.OverlapMissingLogicalRowsCount == 0 ? "pass" : "fail");
        Write("acceptance", "task_complete", report.TaskComplete ? "pass" : "fail");
        Write("acceptance", "full_scan_complete", !report.FullScanExpected || validNonLevel15Stop ? "skip" : report.FullScanComplete ? "pass" : "fail");
        Write("acceptance", "strict_one_way_scroll", IsStrictScrollPass(report)
                ? "pass"
                : "fail");
        Write("acceptance", "scroll_overshot_recovered", report.RowScrollRecoveryFailCount == 0 && report.RowScrollOvershotCount <= report.RowScrollRecoveryAcceptedCount ? "pass" : "risk");
        Write("acceptance", "no_false_scroll_advance", report.RowScrollFalseAdvanceCount == 0 ? "pass" : "fail");
        Write("acceptance", "target_verification_consistency", report.TargetVerificationConsistent ? "pass" : "fail");
        Write("acceptance", "panel_minimum_floor", report.PanelMinimumFloorPass ? "pass" : "fail");
        Write("acceptance", "ocr_drain_consistency", report.OcrDrainStartCount == 0 ? "skip" : report.OcrDrainConsistent && ExportMatchesCompleted(report) != false ? "pass" : "fail");
    }

    private static void WriteStats(string prefix, string name, Stats stats)
    {
        Write(prefix, $"{name}_count", stats.Count);
        Write(prefix, $"{name}_avg", stats.Average);
        Write(prefix, $"{name}_p50", stats.P50);
        Write(prefix, $"{name}_p90", stats.P90);
        Write(prefix, $"{name}_min", stats.Minimum);
        Write(prefix, $"{name}_max", stats.Maximum);
    }

    private static string NormalizeMetricName(string value)
    {
        var chars = value
            .Select(ch => char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '_')
            .ToArray();
        var normalized = Regex.Replace(new string(chars), "_+", "_").Trim('_');
        return string.IsNullOrWhiteSpace(normalized) ? "unknown" : normalized;
    }

    private static void Write(string prefix, string name, object? value)
    {
        var formatted = value switch
        {
            null => "N/A",
            double d => double.IsNaN(d) ? "N/A" : d.ToString("F3", CultureInfo.InvariantCulture),
            float f => float.IsNaN(f) ? "N/A" : f.ToString("F3", CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "N/A"
        };

        Console.WriteLine($"{prefix}.{name}={formatted}");
    }

    private static void WriteDelta(string name, double? current, double? baseline)
    {
        if (current is null || baseline is null || Math.Abs(baseline.Value) < 0.000001)
        {
            Console.WriteLine($"delta.{name}=N/A");
            return;
        }

        var delta = (current.Value - baseline.Value) * 100.0 / baseline.Value;
        Console.WriteLine($"delta.{name}={delta.ToString("F3", CultureInfo.InvariantCulture)}");
    }

    private static double? Percent(int numerator, int denominator)
    {
        return denominator > 0 ? numerator * 100.0 / denominator : null;
    }

    private static double? PercentValue(int numerator, int denominator)
    {
        return denominator > 0 ? numerator * 100.0 / denominator : null;
    }

    private static int ParseInt(string value)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
    }

    private static double ParseDouble(string value)
    {
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
    }

    private static double? ParseOptionalDouble(string value)
    {
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static bool? ParseOptionalBool(string value)
    {
        return bool.TryParse(value, out var parsed) ? parsed : null;
    }

    private static int ReadInt(IReadOnlyDictionary<string, string> row, string column)
    {
        return row.TryGetValue(column, out var value)
            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0;
    }

    private static double? Rate(int? count, double? seconds)
    {
        return count is not null && seconds is > 0.000001 ? count.Value / seconds.Value : null;
    }

    private static bool ExportMatchesCompleted(ScanReport report) => report.ExportConsistent;

    private static void WriteSuiteStats(string metric, IEnumerable<double?> values)
    {
        var stats = Stats.From(values.Where(value => value is not null).Select(value => value!.Value));
        Write("suite", $"{metric}_count", stats.Count);
        Write("suite", $"{metric}_min", stats.Minimum);
        Write("suite", $"{metric}_p10", Percentile(values, 0.10));
        Write("suite", $"{metric}_avg", stats.Average);
        Write("suite", $"{metric}_p90", stats.P90);
        Write("suite", $"{metric}_max", stats.Maximum);
    }

    private static string BuildSuiteRejectReason(
        int scanCount,
        int correctnessFailCount,
        double? completedPerSecondP10,
        double? speedVsBaselinePercent)
    {
        var reasons = new List<string>();
        if (scanCount == 0)
        {
            reasons.Add("no_valid_scans");
        }

        if (correctnessFailCount > 0)
        {
            reasons.Add("correctness_failed");
        }

        if (completedPerSecondP10 is null || completedPerSecondP10.Value < RecommendationMinimumP10CompletedPerSecond)
        {
            reasons.Add("p10_below_3_65");
        }

        if (speedVsBaselinePercent is null || speedVsBaselinePercent.Value < RecommendationMinimumAverageGainPercent)
        {
            reasons.Add("avg_gain_below_5_percent");
        }

        return reasons.Count == 0 ? "none" : string.Join(",", reasons);
    }

    private static double? Percentile(IEnumerable<double?> values, double percentile)
    {
        var sorted = values
            .Where(value => value is not null && !double.IsNaN(value.Value) && !double.IsInfinity(value.Value))
            .Select(value => value!.Value)
            .OrderBy(value => value)
            .ToArray();
        if (sorted.Length == 0)
        {
            return null;
        }

        var index = Math.Clamp((int)(sorted.Length * percentile), 0, sorted.Length - 1);
        return sorted[index];
    }

    private static bool HasExactEventField(ScanEvent e, string key, string value) =>
        Regex.IsMatch(e.Detail, $@"(?:^|,\s*){Regex.Escape(key)}={Regex.Escape(value)}(?:,|$)", RegexOptions.CultureInvariant);

    private static int CountVerifiedTwoRowScrolls(IReadOnlyList<ScanEvent> events)
    {
        var count = 0;
        var stage = 0; // 0=idle, 1=decided, 2=done, 3=covered
        var expectedFrom = -1;
        foreach (var e in events)
        {
            switch (e.Kind)
            {
                case "ROW_SCROLL_START":
                case "ROW_SCROLL_TICK":
                case "WHEEL_ANCHOR_FALLBACK":
                case "WHEEL_ANCHOR_BOTTOM_CONFIRMED":
                    stage = 0;
                    break;
                case "WHEEL_ANCHOR_DECISION":
                    if (TryReadEventInt(e, "fromTop", out var decFrom)
                        && TryReadEventInt(e, "rowsAdvanced", out var decRows) && decRows == 2
                        && HasExactEventField(e, "source", "anchor")
                        && HasExactEventField(e, "reason", "verified_two_row_recovery"))
                    {
                        stage = 1;
                        expectedFrom = decFrom;
                    }
                    else
                    {
                        stage = 0;
                    }
                    break;
                case "ROW_SCROLL_DONE":
                    if (stage == 1
                        && TryReadEventInt(e, "fromTop", out var doneFrom) && doneFrom == expectedFrom
                        && TryReadEventInt(e, "rowsAdvanced", out var doneRows) && doneRows == 2
                        && HasExactEventField(e, "reason", "verified_two_row_recovery"))
                    {
                        stage = 2;
                    }
                    else
                    {
                        stage = 0;
                    }
                    break;
                case "OVERLAP_SCROLL_TWO_ROW_COVERAGE_ACCEPTED":
                    if (stage == 2
                        && TryReadEventInt(e, "fromTop", out var covFrom) && covFrom == expectedFrom
                        && TryReadEventInt(e, "coveredThrough", out var coveredThrough) && coveredThrough == expectedFrom + 2)
                    {
                        stage = 3;
                    }
                    else
                    {
                        stage = 0;
                    }
                    break;
                case "OVERLAP_SCROLL_ACCEPTED":
                    if (stage == 3
                        && TryReadEventInt(e, "fromTop", out var accFrom) && accFrom == expectedFrom
                        && TryReadEventInt(e, "toTop", out var accTo) && accTo == expectedFrom + 2
                        && TryReadEventInt(e, "rowsAdvanced", out var accRows) && accRows == 2)
                    {
                        count++;
                    }
                    stage = 0;
                    break;
            }
        }
        return count;
    }

    private static bool IsStrictScrollPass(ScanReport report)
    {
        var basePass = report.RowScrollOvershotCount == 0
            && report.RowScrollRecoveryAcceptedCount == 0
            && report.RowScrollStrictStopCount == 0
            && report.RowScrollFalseAdvanceCount == 0;
        if (!basePass)
        {
            return false;
        }

        if (report.EvidenceLevel < EvidenceLevel.VerifiedTwoRow)
        {
            return report.NonUnitRowScrollDoneCount == 0
                && report.OverlapConfirmedTwoRowAcceptCount == 0;
        }

        if (report.NonUnitRowScrollDoneCount == 0 && report.OverlapConfirmedTwoRowAcceptCount == 0)
        {
            return true;
        }

        return report.AnchorVerify
            && report.WheelAnchorConflictCount == 0
            && report.VerifiedTwoRowScrollCount == report.NonUnitRowScrollDoneCount
            && report.VerifiedTwoRowScrollCount == report.OverlapConfirmedTwoRowAcceptCount;
    }

    private static bool IsCorrectnessPass(ScanReport report)
    {
        if (!report.Valid)
        {
            return false;
        }

        var exportMatchesCompleted = ExportMatchesCompleted(report);
        var validNonLevel15Stop = report.ValidLevelStop;
        return report.LastFailed == 0
            && report.WheelAnchorConflictCount == 0
            && (!report.AnchorShadow || report.WheelAnchorDisagreementCount == 0)
            && (!report.AnchorStrict || report.WheelAnchorFallbackCount == 0)
            && (!report.AnchorVerify || report.AnchorAcceptsExplained)
            && report.ErrorFileCount == 0
            && report.ExportUnverifiedDuplicateCount == 0
            && report.SlotSafetyPass
            && report.IncompleteRoiCount == 0
            && report.QuickAcceptCount == 0
            && report.RowScrollRecoveryFailCount == 0
            && IsStrictScrollPass(report)
            && report.TargetVerificationConsistent
            && report.PanelMinimumFloorPass
            && report.OcrDrainConsistent
            && report.NativeEdgeClickStopCount == 0
            && report.NativeEdgeWheelTickConflictCount == 0
            && report.UnsafeVisualRow2ClickCount == 0
            && report.OverlapHardStopCount == 0
            && (report.Partial != true || validNonLevel15Stop)
            && report.TaskComplete
            && exportMatchesCompleted != false;
    }

    private static bool IsBacklogSaturated(ScanReport report)
    {
        if (!report.OcrBacklog.HasData || report.OcrQueueCapacity is null || report.OcrBacklog.Maximum is null)
        {
            return false;
        }

        return report.OcrBacklog.Maximum.Value >= Math.Max(1, report.OcrQueueCapacity.Value - 1);
    }

    private static bool IsCaptureLimited(ScanReport report)
    {
        if (report.CaptureQueuedPerSecond is null || report.CompletedPerSecond is null)
        {
            return false;
        }

        var backlogMax = report.OcrBacklog.Maximum ?? report.ResourceBacklog.Maximum ?? 0;
        return backlogMax <= 4
            && report.CompletedPerSecond.Value >= report.CaptureQueuedPerSecond.Value * 0.90;
    }

    private sealed class ScanReport
    {
        public string? TimingBackend { get; set; }
        public string TimingExclusion { get; set; } = "";
        public string SelectionAnchorMode { get; set; } = "Off";
        public int WheelAnchorConflictCount { get; set; }
        public int WheelAnchorFallbackCount { get; set; }
        public int WheelAnchorDisagreementCount { get; set; }
        public int WheelAnchorAcceptedCount { get; set; }
        public int WheelAnchorOneRowCount { get; set; }
        public int WheelAnchorArmCount { get; set; }
        public int WheelAnchorRescueCount { get; set; }
        public int WheelAnchorBaselineCount { get; set; }
        public int WheelAnchorBottomCount { get; set; }
        public int WheelAnchorUnavailableCount { get; set; }
        public bool SelectionAnchorPolicyInvalid { get; set; }
        public Stats WheelAnchorDetect { get; set; }
        public Stats WheelAnchorReleaseSamples { get; set; }
        public int RowScrollDoneCount { get; set; }
        public bool AnchorStrict => string.Equals(SelectionAnchorMode, "Strict", StringComparison.OrdinalIgnoreCase);
        public bool AnchorShadow => string.Equals(SelectionAnchorMode, "Shadow", StringComparison.OrdinalIgnoreCase);
        public bool AnchorVerify => AnchorStrict || string.Equals(SelectionAnchorMode, "Verify", StringComparison.OrdinalIgnoreCase);
        public bool AnchorAcceptsExplained => WheelAnchorAcceptedCount == RowScrollDoneCount
            && (!string.Equals(Traversal, "overlap-signature-page", StringComparison.OrdinalIgnoreCase) || RowScrollDoneCount == OverlapScrollAcceptedCount);
        public ScanReport(string scanDirectory)
        {
            ScanDirectory = scanDirectory;
        }

        public string ScanDirectory { get; }
        public bool Valid { get; init; }
        public string ErrorMessage { get; init; } = "";
        public DateTime? StartTime { get; set; }
        public DateTime? EndTime { get; set; }
        public DateTime? CaptureEndTime { get; set; }
        public double? DurationSeconds { get; set; }
        public double? CaptureDurationSeconds { get; set; }
        public double? CellTimingPerSecond { get; set; }
        public double? CaptureCellTimingPerSecond { get; set; }
        public double? QueuedPerSecond { get; set; }
        public double? CaptureQueuedPerSecond { get; set; }
        public double? CompletedPerSecond { get; set; }
        public bool CaptureLimited { get; set; }
        public string StopReason { get; set; } = "";
        public bool? Partial { get; set; }
        public string TerminationCode { get; set; } = "";
        public string ExportFileName { get; set; } = "";
        public string Traversal { get; set; } = "unknown";
        public string RowAdvanceMode { get; set; } = "unknown";
        public int? OcrWorkers { get; set; }
        public int? OcrBatchSizeSetting { get; set; }
        public int? OcrQueueCapacity { get; set; }
        public int? OcrIntraOpThreads { get; set; }
        public int? MaxItemsSetting { get; set; }
        public string ProfileId { get; set; } = "";
        public string TrainingProfileId { get; set; } = "";
        public string ProfileFamilyId { get; set; } = "";
        public string ProfileGeometryStatus { get; set; } = "";
        public string RequestedProfileId { get; set; } = "";
        public string DetectedProfileId { get; set; } = "";
        public string ProfileDetectedGeometry { get; set; } = "";
        public string ProfileRoute { get; set; } = "";
        public string FastAcceptByProfileFamily { get; set; } = "";
        public int FastExactProfileAcceptCount { get; set; }
        public int HealthFallbackCount { get; set; }
        public int CanonicalCropSucceededCount { get; set; }
        public int CanonicalCropFallbackCount { get; set; }
        public int CanonicalCropDecisionCount { get; set; }
        public int? ExportItemCount { get; set; }
        public int ExportDuplicateGroupCount { get; set; }
        public int ExportDuplicateItemCount { get; set; }
        public int ExportVerifiedAdjacentDuplicateCount { get; set; }
        public int ExportVerifiedPositionDuplicateCount { get; set; }
        public int ExportUnverifiedDuplicateCount { get; set; }
        public int SlotOutOfRangeCount { get; set; }
        public int SlotMainStatViolationCount { get; set; }
        public int SlotFixedValueViolationCount { get; set; }
        public bool SlotSafetyPass => SlotOutOfRangeCount == 0
            && SlotMainStatViolationCount == 0
            && SlotFixedValueViolationCount == 0;
        public int ErrorFileCount { get; set; }
        public int Non15FileCount { get; set; }
        public int CellTimingCount { get; set; }
        public int CellTimingFallbackCount { get; set; }
        public int CellTimingFallbackLogCount { get; set; }
        public int EffectiveFallbackCount => CellTimingCount > 0 ? CellTimingFallbackCount : CellTimingFallbackLogCount;
        public int SelectionOnlyAcceptCount { get; set; }
        public int PostScrollSelectionOnlyBlockedCount { get; set; }
        public int WeakPanelChangeBlockedCount { get; set; }
        public int QuickAcceptCount { get; set; }
        public RecoveryMetrics Recovery { get; set; } = new();
        public int QuickRejectCount { get; set; }
        public int PanelStablePanelCount { get; set; }
        public int PanelStableTextCoreCount { get; set; }
        public int PostScrollAdaptiveAcceptCount { get; set; }
        public int PostScrollSafeAcceptCount { get; set; }
        public int BeforeMinAcceptGateCount { get; set; }
        public int FloorWaitLimitedCount { get; set; }
        public int VisualRow2ClickCount { get; set; }
        public int UnsafeVisualRow2ClickCount { get; set; }
        public int OverlapViewportCount { get; set; }
        public int OverlapRowScannedCount { get; set; }
        public int OverlapScrollAcceptedCount { get; set; }
        public int OverlapConflictCount { get; set; }
        public int OverlapConflictRecheckCount { get; set; }
        public int OverlapConflictRecoveredCount { get; set; }
        public int OverlapAmbiguousAcceptCount { get; set; }
        public int OverlapConfirmedTwoRowAcceptCount { get; set; }
        public int OverlapHardStopCount { get; set; }
        public int? TotalLogicalRows { get; set; }
        public int OverlapScannedLogicalRowsCount { get; set; }
        public int OverlapMissingLogicalRowsCount { get; set; }
        public bool FullScanExpected { get; set; }
        public bool TraversalComplete { get; set; }
        public bool HasTerminal { get; set; }
        public bool ValidLevelStop { get; set; }
        public bool ExportConsistent { get; set; }
        public bool TaskComplete { get; set; }
        public bool FullScanComplete { get; set; }
        public bool EffectiveFullScanComplete { get; set; }
        public int RowScrollOvershotCount { get; set; }
        public int RowScrollRecoveryAcceptedCount { get; set; }
        public int RowScrollRecoveryFailCount { get; set; }
        public int RowScrollStrictStopCount { get; set; }
        public int RowScrollNoMoveCount { get; set; }
        public int RowScrollAmbiguousCount { get; set; }
        public int RowScrollSettleStartCount { get; set; }
        public int RowScrollSettleAcceptCount { get; set; }
        public int RowScrollSettleTimeoutCount { get; set; }
        public int RowScrollPartialMoveContinueCount { get; set; }
        public int RowScrollFalseAdvanceCount { get; set; }
        public int NonUnitRowScrollDoneCount { get; set; }
        public int VerifiedTwoRowScrollCount { get; set; }
        public int EarlyPanelCaptureCount { get; set; }
        public int EarlyPanelDirectSwapCount { get; set; }
        public EvidenceLevel EvidenceLevel { get; set; }
        public int PanelTargetEvidenceCount { get; set; }
        public int PanelNeighborRoundTripCount { get; set; }
        public int TargetVerificationEventCount { get; set; }
        public int TargetVerificationUnknownCount { get; set; }
        public int TargetSelectionEvidenceMissingCount { get; set; }
        public int TargetSelectionUnderStableCount { get; set; }
        public bool PositionEvidenceValid { get; set; } = true;
        public bool TargetVerificationConsistent => PositionEvidenceValid && (TargetVerificationEventCount == 0
            || (TargetVerificationUnknownCount == 0
                && TargetSelectionEvidenceMissingCount == 0
                && TargetSelectionUnderStableCount == 0
                && LastCompleted == TargetVerificationEventCount));
        public int OcrDrainStartCount { get; set; }
        public int OcrDrainDoneCount { get; set; }
        public int OcrDrainRemainingCount { get; set; }
        public int OcrDrainDiscardedCount { get; set; }
        public bool OcrDrainConsistent => OcrDrainStartCount == 0
            || (OcrDrainDoneCount == OcrDrainStartCount
                && OcrDrainRemainingCount == 0
                && OcrDrainDiscardedCount == 0);
        public int EdgeClickBlockedCount { get; set; }
        public int NativeEdgeClickStartCount { get; set; }
        public int NativeEdgeClickSettledCount { get; set; }
        public int NativeEdgeClickChangedCount { get; set; }
        public int NativeEdgeClickHashFallbackCount { get; set; }
        public int NativeEdgeClickBottomCount { get; set; }
        public int NativeEdgeClickStopCount { get; set; }
        public int NativeEdgeClickBufferCommitCount { get; set; }
        public int NativeEdgeWheelTickConflictCount { get; set; }
        public int? MinVisibleRois { get; set; }
        public int IncompleteRoiCount { get; set; }
        public int? LastVisited { get; set; }
        public int? LastQueued { get; set; }
        public int? LastCompleted { get; set; }
        public int? LastFailed { get; set; }
        public Stats ClickSameRow { get; set; }
        public Stats ClickAfterScroll { get; set; }
        public Stats AfterScrollExtra { get; set; }
        public Stats ClickAll { get; set; }
        public Stats ScrollDuration { get; set; }
        public Stats PanelWait { get; set; }
        public Stats SameRowPanelWait { get; set; }
        public Stats PostScrollFirstPanelWait { get; set; }
        public Stats PostScrollFirstCellTotal { get; set; }
        public Stats PanelFrames { get; set; }
        public Stats PanelFramesAfterWarmup { get; set; }
        public Stats PanelChange { get; set; }
        public Stats SelectionChange { get; set; }
        public Stats PanelFullRoi { get; set; }
        public Stats RoiCompleteFrames { get; set; }
        public Stats SelectedStableFrames { get; set; }
        public Stats PanelStable { get; set; }
        public Stats PanelTextStable { get; set; }
        public Stats TargetSelectionStableFrames { get; set; }
        public Stats RarityProbe { get; set; }
        public Stats SelectionProbe { get; set; }
        public Stats PanelCapture { get; set; }
        public Stats PanelSignature { get; set; }
        public Stats VisibleRoi { get; set; }
        public Stats FrameLoop { get; set; }
        public Stats FrameToBitmap { get; set; }
        public Stats BitmapCreatedCount { get; set; }
        public Stats AdaptiveThrottle { get; set; }
        public Stats OcrBacklogBeforeEnqueue { get; set; }
        public Stats AdaptivePanelMin { get; set; }
        public bool PanelMinimumFloorPass => AdaptivePanelMin.Count == 0
            || AdaptivePanelMin.Minimum is >= 120;
        public Stats PanelMinAcceptFloor { get; set; }
        public Stats SameRowPanelFloor { get; set; }
        public Stats PostScrollPanelFloor { get; set; }
        public Stats FloorWaitLimited { get; set; }
        public Stats PanelAcceptElapsedVsFloor { get; set; }
        public Stats ScrollTickDelay { get; set; }
        public Stats ScrollTickWait { get; set; }
        public Stats ScrollListStable { get; set; }
        public Stats RowScrollSettle { get; set; }
        public Stats RowSignature { get; set; }
        public Stats PostScrollViewport { get; set; }
        public Stats CellTotal { get; set; }
        public Stats EnqueueWait { get; set; }
        public Stats FallbackPanelWait { get; set; }
        public Stats NormalPanelWait { get; set; }
        public Stats OcrBatchSize { get; set; }
        public Stats OcrBitmapToMat { get; set; }
        public Stats OcrPreprocess { get; set; }
        public Stats OcrInference { get; set; }
        public Stats OcrDecode { get; set; }
        public Stats OcrTotal { get; set; }
        public Stats OcrTotalPerItem { get; set; }
        public Stats OcrClean { get; set; }
        public Stats OcrBacklog { get; set; }
        public Stats FastMatchMsPerItem { get; set; }
        public Stats FastAcceptedPerItem { get; set; }
        public Stats FastRejectedPerItem { get; set; }
        public Stats PpOcrRoiPerItem { get; set; }
        public Stats FastOcrFeatureMs { get; set; }
        public Stats ScannerCpu { get; set; }
        public Stats ResourceBacklog { get; set; }
        public Dictionary<string, int> AcceptGateReasons { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> PanelFloorModes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public static ScanReport Invalid(string scanDirectory, string message)
        {
            return new ScanReport(scanDirectory)
            {
                Valid = false,
                ErrorMessage = message
            };
        }
    }

    private readonly record struct ScanEvent(DateTime Timestamp, string Kind, string Detail);

    private readonly record struct ClickInterval(double Milliseconds, bool AfterScroll);

    private readonly record struct ClickPosition(int LogicalRow, int VisualRow, int VisibleTopLogicalRow, string State);

    private readonly record struct CellTiming(int Index, double PanelWaitMs, double EnqueueWaitMs, bool Fallback, int VisibleRois, int TotalRois, double TotalMs, bool AfterScroll, bool PostScrollFirstCell, double? PanelFrames, double? ChangeMs, double? SelectionChangeMs, double? FullRoiMs, double? StableMs, double? TextStableMs, string? StableSource, string? StabilityReason, double? TargetSelectionStableFrames, string? TargetVerificationKind, double? RarityProbeMs, double? SelectionProbeMs, double? CaptureMs, double? SignatureMs, double? VisibleRoiMs, double? FrameLoopMs, double? FrameToBitmapMs, double? BitmapCreatedCount, bool? QuickAccept, string? QuickRejectReason, double? AdaptiveThrottleMs, double? OcrBacklogBeforeEnqueue, double? AdaptivePanelMinMs, string? PanelAcceptMode, string? PostScrollAcceptMode, double? PanelMinFloorMs, double? RoiCompleteFrames, double? SelectedStableFrames, string? AcceptGateReason, string? PanelFloorMode, double? SameRowPanelFloorMs, double? PostScrollPanelFloorMs, string? PanelFloorReason, double? FloorWaitLimitedMs, double? PanelAcceptElapsedVsFloorMs, double? ScrollTickDelayMs);

    private readonly record struct ScrollTiming(double ScrollTickWaitMs, double ListStableMs, double RowSignatureMs, double? SettleMs, double PostScrollViewportMs);

    private readonly record struct CounterSnapshot(int Visited, int Queued, int Completed, int Failed);

    private readonly record struct ScanTerminalSnapshot(
        CounterSnapshot Counters,
        bool Partial,
        string TerminationCode,
        string ExportFile);

    private readonly record struct StartSettings(int Workers, int BatchSize, int QueueCapacity, int IntraOpThreads);

    private readonly record struct ExportStats(
        int? ItemCount,
        int DuplicateGroupCount,
        int DuplicateItemCount,
        int VerifiedAdjacentDuplicateCount,
        int VerifiedPositionDuplicateCount,
        int UnverifiedDuplicateCount,
        int SlotOutOfRangeCount,
        int SlotMainStatViolationCount,
        int SlotFixedValueViolationCount, bool IndicesValid = false);

    private readonly record struct OverlapTraversalSummary(int? TotalRows, int ScannedRows, int MissingRows, bool FullScanComplete);

    private readonly record struct Stats(int Count, double? Average, double? P50, double? P90, double? Minimum, double? Maximum)
    {
        public bool HasData => Count > 0;

        public static Stats From(IEnumerable<double> values)
        {
            var sorted = values
                .Where(value => !double.IsNaN(value) && !double.IsInfinity(value))
                .OrderBy(value => value)
                .ToArray();
            if (sorted.Length == 0)
            {
                return new Stats(0, null, null, null, null, null);
            }

            return new Stats(
                sorted.Length,
                sorted.Average(),
                Percentile(sorted, 0.50),
                Percentile(sorted, 0.90),
                sorted[0],
                sorted[^1]);
        }

        private static double Percentile(IReadOnlyList<double> sorted, double percentile)
        {
            var index = Math.Clamp((int)(sorted.Count * percentile), 0, sorted.Count - 1);
            return sorted[index];
        }
    }
}
