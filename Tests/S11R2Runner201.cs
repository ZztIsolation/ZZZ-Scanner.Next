using System.Drawing;
using System.Diagnostics;
using System.Text.Json;
using ZZZScannerNext.Cleaning;
using ZZZScannerNext.Core;
using ZZZScannerNext.Ocr;
using ZZZScannerNext.Scanning;

namespace ZZZScannerNext.RegressionTests;

internal static partial class S11PanelEval201
{
    private sealed record R2ModeResult(
        string Mode,
        bool Triggered,
        int? SelectedFrameIndex,
        double? SelectedElapsedMs,
        string Reason,
        double? MinIoU,
        double? MaxOldStrokeResidual,
        int? ChangedRoisVsBefore,
        bool Deliverable,
        bool PrefixIndependent,
        string Status);

    private sealed record R2CaseResult(
        string Name,
        double? EarliestMs,
        int FrameCount,
        R2ModeResult[] Modes);

    private sealed class PixelTraceDocument
    {
        public string BuildStamp { get; set; } = "";
        public string ClockOrigin { get; set; } = "";
        public PixelTracePolicy PixelTrace { get; set; } = new();
        public PixelTraceBounds BoundsAndHealth { get; set; } = new();
        public PixelTraceSummary SessionSummary { get; set; } = new();
        public PixelTraceCell[] Cells { get; set; } = [];
    }

    private sealed class PixelTracePolicy
    {
        public bool Enabled { get; set; }
        public string? RootRelative { get; set; }
        public int? PanelWidth { get; set; }
        public int? PanelHeight { get; set; }
        public PixelTraceRoi[] Rois { get; set; } = [];
        public int FilesQueued { get; set; }
        public int FilesWritten { get; set; }
        public int DroppedFrames { get; set; }
        public int WriteFailures { get; set; }
        public bool DrainTimedOut { get; set; }
    }

    private sealed class PixelTraceBounds
    {
        public int FirstLogicalRow { get; set; }
        public int RecordedCells { get; set; }
        public bool OverflowedCells { get; set; }
        public int DroppedCells { get; set; }
        public int DroppedFramesTotal { get; set; }
        public bool DisabledByError { get; set; }
        public int ObserverErrorCount { get; set; }
    }

    private sealed class PixelTraceSummary
    {
        public string Status { get; set; } = "";
        public int Visited { get; set; }
        public int Queued { get; set; }
        public int Completed { get; set; }
        public int Failed { get; set; }
        public int Filtered { get; set; }
    }

    private sealed class PixelTraceRoi
    {
        public int Index { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    private sealed class PixelTraceCell
    {
        public int ClickOrdinal { get; set; }
        public int? LogicalRow { get; set; }
        public int Column { get; set; }
        public string BranchReason { get; set; } = "";
        public int CaptureGenerationStart { get; set; }
        public int CaptureGenerationEnd { get; set; }
        public double InitialWaitMs { get; set; }
        public string? PixelBeforeFile { get; set; }
        public bool InnerSampleAccepted { get; set; }
        public double? InnerAcceptedPostSettleMs { get; set; }
        public int? InnerAcceptedVisibleRoiCount { get; set; }
        public string EnqueueStatus { get; set; } = "";
        public int? EnqueuedItemIndex { get; set; }
        public bool FrameOverflowed { get; set; }
        public ObservedPixelFrame[] Frames { get; set; } = [];
    }

    private sealed class ObservedPixelFrame
    {
        public int FrameOrdinal { get; set; }
        public double PostSettleElapsedMs { get; set; }
        public int CaptureGeneration { get; set; }
        public bool IsNewFrame { get; set; }
        public long FrameSequence { get; set; }
        public bool IsDistinctNewFrame { get; set; }
        public int VisibleRoiCount { get; set; }
        public bool ValidRoiBoundary { get; set; }
        public string? PixelFile { get; set; }
    }

    private sealed class PixelOcrSummary
    {
        public int Attempts { get; set; }
        public int CleanFailed { get; set; }
        public int ExactMatchesToExport { get; set; }
        public int FieldMismatchItems { get; set; }
        public int FastAssistHits { get; set; }
        public int FastAssistFields { get; set; }
        public int PpOcrRegions { get; set; }
        public int HealthDisabledItems { get; set; }
        public double TotalOcrCleanMs { get; set; }
        public List<string> MismatchFieldNames { get; } = [];
    }

    public static int RunR2PixelTrace(string observationPath, string expectedExportPath, string outputDirectory)
    {
        if (!File.Exists(observationPath))
            throw new FileNotFoundException("S0.5 pixel observation not found.", observationPath);
        if (!File.Exists(expectedExportPath))
            throw new FileNotFoundException("S0.5 P0 export not found.", expectedExportPath);
        if (!Directory.Exists(outputDirectory))
            throw new DirectoryNotFoundException("S1.1 R2 live replay output must be new.");
        string reportPath = Path.Combine(outputDirectory, "s11-r2-live-replay.json");
        if (File.Exists(reportPath)) throw new IOException("R2 live replay report already exists.");

        var trace = JsonSerializer.Deserialize<PixelTraceDocument>(File.ReadAllText(observationPath), JsonDefaults.Read)
            ?? throw new InvalidDataException("Invalid pixel observation JSON.");
        if (trace.BuildStamp != "2.0.1-s04-observe" || trace.ClockOrigin != "post_settle_active_ms" ||
            !trace.PixelTrace.Enabled || trace.PixelTrace.PanelWidth != 450 || trace.PixelTrace.PanelHeight != 517 ||
            trace.PixelTrace.Rois.Length != RequiredRoiCount || trace.PixelTrace.FilesQueued != trace.PixelTrace.FilesWritten ||
            trace.PixelTrace.DroppedFrames != 0 || trace.PixelTrace.WriteFailures != 0 || trace.PixelTrace.DrainTimedOut ||
            trace.BoundsAndHealth.DisabledByError || trace.BoundsAndHealth.ObserverErrorCount != 0 ||
            trace.BoundsAndHealth.OverflowedCells || trace.BoundsAndHealth.DroppedCells != 0 || trace.BoundsAndHealth.DroppedFramesTotal != 0)
            throw new InvalidDataException("Pixel observation is incomplete or outside the expected observer build.");

        var observationDirectory = Path.GetDirectoryName(Path.GetFullPath(observationPath))!;
        var pixelRootRelative = trace.PixelTrace.RootRelative
            ?? throw new InvalidDataException("Pixel root pointer is missing.");
        if (Path.IsPathRooted(pixelRootRelative))
            throw new InvalidDataException("Pixel root pointer must be relative.");
        var pixelRoot = Path.GetFullPath(Path.Combine(observationDirectory,
            pixelRootRelative.Replace('/', Path.DirectorySeparatorChar)));
        var evidenceRoot = Path.GetFullPath(Path.Combine(observationDirectory, "..", "..", ".."));
        if (!StringComparer.OrdinalIgnoreCase.Equals(
                Path.GetDirectoryName(pixelRoot)?.TrimEnd(Path.DirectorySeparatorChar),
                evidenceRoot.TrimEnd(Path.DirectorySeparatorChar)))
            throw new InvalidDataException("Pixel root must be a sibling of the scan evidence folder.");
        if (!Directory.Exists(pixelRoot)) throw new DirectoryNotFoundException("Pixel trace root is missing.");
        if (trace.SessionSummary.Queued <= 0 || trace.SessionSummary.Queued != trace.SessionSummary.Completed || trace.SessionSummary.Failed != 0 ||
            trace.SessionSummary.Filtered != 0)
            throw new InvalidDataException("P0 export session is not a complete unfiltered sample.");
        var expectedItems = JsonSerializer.Deserialize<DriveDiscExport[]>(File.ReadAllText(expectedExportPath), JsonDefaults.Read)
            ?? throw new InvalidDataException("Could not read the P0 export.");
        if (expectedItems.Length != trace.SessionSummary.Completed)
            throw new InvalidDataException("P0 export count does not match the observation session.");
        Rectangle[] rois = trace.PixelTrace.Rois.OrderBy(r => r.Index)
            .Select(r => new Rectangle(r.X, r.Y, r.Width, r.Height)).ToArray();
        if (trace.PixelTrace.Rois.Select(r => r.Index).Order().Where((v, i) => v != i + 1).Any())
            throw new InvalidDataException("Pixel ROI indexes are not complete and ordered.");

        string[] modes = ["P1", "P2", "W", "A", "B", "C"];
        var perCell = new List<object>();
        var eligibleRoiCounts = new Dictionary<int, int>();
        var summaries = modes.ToDictionary(m => m, _ => new List<(double SavedMs, string Reason, bool Triggered)>(), StringComparer.Ordinal);
        var pixelOcrSummary = modes.ToDictionary(m => m, _ => new PixelOcrSummary(), StringComparer.Ordinal);
        var wiki = WikiData.Load();
        var cleaner = new DriveDiscCleaner(wiki);
        using var recognizer = new PaddleOcrRecognizer(AppPaths.ModelFile, AppPaths.CharacterDictFile, 3);
        var requiredFastOcrLabels = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["mainStat"] = wiki.StatRules.SlotMainStats.Values
                .SelectMany(s => s)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToArray()
        };
        FastOcrTemplateIndex.TryValidateFastModeIndex("", out var indexFile, out var indexMessage);
        if (string.IsNullOrWhiteSpace(indexFile)) throw new InvalidDataException("Strict template route is unavailable.");
        string[] roiKeys = ["name", "level", "mainStat", "mainStatValue", "subStat1", "subStatValue1",
            "subStat2", "subStatValue2", "subStat3", "subStatValue3", "subStat4", "subStatValue4"];
        FastOcrAssistEngine? CreateAssist() => FastOcrAssistEngine.TryCreate(
            indexFile, roiKeys, "local-1920x1080-current", ProfileRoutingMode.Strict, requiredFastOcrLabels, _ => { });
        var assists = modes.ToDictionary(mode => mode, _ => CreateAssist(), StringComparer.Ordinal);
        if (assists.Values.Any(x => x is null)) throw new InvalidDataException("One or more independent strict template routes are unavailable.");
        string warmupPath = ResolvePixelPath(pixelRoot, trace.Cells.First(c => c.PixelBeforeFile is not null).PixelBeforeFile!);
        using (var warmupImage = new Bitmap(warmupPath))
        {
            foreach (var assist in assists.Values)
                _ = RunReal54Ocr(warmupImage, rois, 0, expectedItems[0].Rarity, recognizer, assist, cleaner);
        }
        var validBranches = new HashSet<string>(StringComparer.Ordinal)
        {
            "same_row_continuous_observe",
            "post_scroll_second_cell_eligible_observe"
        };

        foreach (var cell in trace.Cells.Where(c => validBranches.Contains(c.BranchReason)
                     && c.PixelBeforeFile is not null && c.InnerSampleAccepted
                     && c.InnerAcceptedPostSettleMs.HasValue && c.EnqueuedItemIndex.HasValue))
        {
            string beforePath = ResolvePixelPath(pixelRoot, cell.PixelBeforeFile!);
            using var beforeBitmap = new Bitmap(beforePath);
            var before = ExtractAllRoiFeatures(beforeBitmap, rois);
            var inputs = new List<FrameInput>(cell.Frames.Length);
            long lastDistinctSequence = 0;
            foreach (var frame in cell.Frames)
            {
                RoiFeatures[] features;
                if (frame.PixelFile is null)
                {
                    features = [];
                }
                else
                {
                    string framePath = ResolvePixelPath(pixelRoot, frame.PixelFile);
                    using var bitmap = new Bitmap(framePath);
                    features = ExtractAllRoiFeatures(bitmap, rois);
                }
                bool gap = frame.IsDistinctNewFrame && lastDistinctSequence > 0
                    && frame.FrameSequence > lastDistinctSequence + 1;
                inputs.Add(new FrameInput(
                    frame.FrameOrdinal,
                    cell.InitialWaitMs + frame.PostSettleElapsedMs,
                    frame.IsDistinctNewFrame,
                    frame.FrameSequence,
                    frame.CaptureGeneration,
                    gap,
                    frame.VisibleRoiCount,
                    frame.ValidRoiBoundary,
                    features));
                if (frame.IsDistinctNewFrame) lastDistinctSequence = frame.FrameSequence;
            }

            int visible = cell.InnerAcceptedVisibleRoiCount ?? 0;
            eligibleRoiCounts[visible] = eligibleRoiCounts.GetValueOrDefault(visible) + 1;
            double p0Ms = cell.InitialWaitMs + cell.InnerAcceptedPostSettleMs.GetValueOrDefault();
            var decisions = new Dictionary<string, AlgorithmDecision>(StringComparer.Ordinal)
            {
                ["P1"] = EvaluateP1PrefixOnly(before, inputs, cell.CaptureGenerationStart, hasTargetAndViewportEvidence: false),
                ["P2"] = EvaluateP2PrefixOnly(before, inputs, cell.CaptureGenerationStart, hasTargetAndViewportEvidence: false),
                ["W"] = EvaluateR2(before, inputs, cell.CaptureGenerationStart, "W"),
                ["A"] = EvaluateR2(before, inputs, cell.CaptureGenerationStart, "A"),
                ["B"] = EvaluateR2(before, inputs, cell.CaptureGenerationStart, "B"),
                ["C"] = EvaluateR2(before, inputs, cell.CaptureGenerationStart, "C")
            };
            int? expectedIndex = cell.EnqueuedItemIndex;
            if (expectedIndex is int itemIndex && itemIndex >= 1 && itemIndex <= expectedItems.Length)
            {
                var expected = expectedItems[itemIndex - 1];
                foreach (var (mode, decision) in decisions)
                {
                    if (!decision.Triggered || decision.SelectedFrameIndex is not int selectedFrameIndex) continue;
                    var selectedMeta = cell.Frames.SingleOrDefault(f => f.FrameOrdinal == selectedFrameIndex);
                    if (selectedMeta?.PixelFile is null) continue;
                    using var selectedBitmap = new Bitmap(ResolvePixelPath(pixelRoot, selectedMeta.PixelFile));
                    var ocr = RunReal54Ocr(selectedBitmap, rois, itemIndex, expected.Rarity, recognizer, assists[mode], cleaner);
                    var differences = CompareDiscFieldsPrivacySafe(ocr.CleanedDisc, expected);
                    var stats = pixelOcrSummary[mode];
                    stats.Attempts++;
                    stats.CleanFailed += ocr.CleanSucceeded ? 0 : 1;
                    stats.ExactMatchesToExport += differences.Length == 0 ? 1 : 0;
                    stats.FieldMismatchItems += differences.Length == 0 ? 0 : 1;
                    stats.FastAssistHits += ocr.FastAssistHits;
                    stats.FastAssistFields += ocr.FastAssistTotal;
                    stats.PpOcrRegions += ocr.PpOcrRois;
                    stats.HealthDisabledItems += ocr.HealthDisabledFallback ? 1 : 0;
                    stats.TotalOcrCleanMs += ocr.TotalOcrCleanMs;
                    stats.MismatchFieldNames.AddRange(differences.Select(field => $"{mode}:{field}"));
                }
            }
            foreach (var (mode, decision) in decisions)
            {
                summaries[mode].Add((decision.Triggered && decision.SelectedElapsedMs is double t
                    ? p0Ms - t : 0.0, decision.FallbackOrReason, decision.Triggered));
            }
            perCell.Add(new
            {
                cell.ClickOrdinal,
                cell.LogicalRow,
                cell.Column,
                cell.BranchReason,
                visibleRois = visible,
                sampleCount = inputs.Count,
                p0AcceptedMs = Math.Round(p0Ms, 2),
                modes = decisions.ToDictionary(
                    pair => pair.Key,
                    pair => new
                    {
                        pair.Value.Triggered,
                        pair.Value.SelectedFrameIndex,
                        pair.Value.SelectedElapsedMs,
                        earlierThanP0Ms = pair.Value.Triggered && pair.Value.SelectedElapsedMs is double selected
                            ? Math.Round(p0Ms - selected, 2) : 0.0,
                        pair.Value.FallbackOrReason,
                        pair.Value.Deliverable
                    }, StringComparer.Ordinal)
            });
        }

        var modeSummary = modes.ToDictionary(mode => mode, mode =>
        {
            var rows = summaries[mode];
            var positive = rows.Where(x => x.Triggered && x.SavedMs > 0).Select(x => x.SavedMs).Order().ToArray();
            double P50() => positive.Length == 0 ? 0.0 : Math.Round(positive[(int)Math.Ceiling(positive.Length * 0.5) - 1], 2);
            return new
            {
                attempted = rows.Count,
                triggered = rows.Count(x => x.Triggered),
                missedOrFallback = rows.Count(x => !x.Triggered),
                medianEarlyAmongTriggersMs = P50(),
                meanNetEarlyAllEligibleMs = rows.Count == 0 ? 0.0 : Math.Round(rows.Sum(x => x.SavedMs) / rows.Count, 2),
                fallbackReasons = rows.Where(x => !x.Triggered).GroupBy(x => x.Reason)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal)
            };
        }, StringComparer.Ordinal);

        var report = new
        {
            datasetRole = "real_current_inventory_shadow_observation_readability_only",
            deliverability = "all_decisions_non_deliverable_missing_OCR_and_counterfactual_ground_truth",
            clock = "initialWaitMs + postSettleElapsedMs; relative difference to P0 uses the same cell clock",
            eligibleCells = perCell.Count,
            visibleRoiCounts = eligibleRoiCounts,
            modes = modeSummary,
            candidateFrameOcrAgainstSameRunP0Export = pixelOcrSummary.ToDictionary(
                pair => pair.Key,
                pair => new
                {
                    attempts = pair.Value.Attempts,
                    cleanFailed = pair.Value.CleanFailed,
                    exactMatchesToP0Export = pair.Value.ExactMatchesToExport,
                    fieldMismatchItems = pair.Value.FieldMismatchItems,
                    fastAssistHits = pair.Value.FastAssistHits,
                    fastAssistFields = pair.Value.FastAssistFields,
                    ppOcrRegions = pair.Value.PpOcrRegions,
                    healthDisabledItems = pair.Value.HealthDisabledItems,
                    totalOcrCleanMs = Math.Round(pair.Value.TotalOcrCleanMs, 2),
                    mismatchFieldNames = pair.Value.MismatchFieldNames.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
                }, StringComparer.Ordinal),
            perCell
        };
        File.WriteAllText(reportPath, JsonSerializer.Serialize(report, JsonDefaults.Write));
        Console.WriteLine($"s11_r2_live_replay.completed=true; eligible={perCell.Count}; deliverable=false; pixelTraceFiles={trace.PixelTrace.FilesWritten}");
        return 0;
    }

    private static string ResolvePixelPath(string root, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new InvalidDataException("Pixel trace path must be relative.");
        string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Pixel trace path escapes its root.");
        return fullPath;
    }

    public static int RunR2(string manifestPath, string outputDirectory)
    {
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException("S1.1 R2 geometry manifest not found.", manifestPath);
        if (!Directory.Exists(outputDirectory))
            throw new DirectoryNotFoundException("R2 output directory must be created by caller.");

        string reportPath = Path.Combine(outputDirectory, "s11-r2-report.json");
        if (File.Exists(reportPath))
            throw new IOException("R2 report already exists.");

        var manifest = JsonSerializer.Deserialize<TraceManifest>(File.ReadAllText(manifestPath), JsonDefaults.Read)
            ?? throw new InvalidDataException("Invalid geometry manifest.");
        if (!manifest.Success || manifest.Rois.Length != RequiredRoiCount ||
            manifest.ClientWidth != 1920 || manifest.ClientHeight != 1080)
            throw new InvalidDataException("Unexpected geometry manifest.");

        Rectangle[] rois = manifest.Rois
            .Select(r => new Rectangle(r.X, r.Y, r.Width, r.Height))
            .ToArray();
        var cases = R2Cases(rois, 450, 517).ToArray();
        if (cases.Length != 52 || cases.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != cases.Length)
            throw new InvalidDataException("R2 scenario inventory or names are invalid.");

        string[] modes = ["W", "A", "B", "C"];
        var results = new List<R2CaseResult>(cases.Length);
        foreach (var testCase in cases)
        {
            var modeResults = new List<R2ModeResult>(modes.Length);
            foreach (string mode in modes)
            {
                var decision = EvaluateR2(testCase.Before, testCase.Frames, 1, mode);
                bool prefixIndependent = true;
                if (decision.Triggered && decision.SelectedFrameIndex is int selectedIndex)
                {
                    int selectedPosition = Array.FindIndex(testCase.Frames, f => f.FrameIndex == selectedIndex);
                    if (selectedPosition < 0)
                        throw new InvalidDataException($"R2 selected a missing frame in {testCase.Name}.");
                    var prefix = testCase.Frames.Take(selectedPosition + 1).ToArray();
                    var poisonedFuture = prefix.Concat(testCase.Frames.Skip(selectedPosition + 1)
                        .Select(f => f with { Features = testCase.Before })).ToArray();
                    var truncatedDecision = EvaluateR2(testCase.Before, prefix, 1, mode);
                    var poisonedDecision = EvaluateR2(testCase.Before, poisonedFuture, 1, mode);
                    prefixIndependent = SameR2Selection(decision, truncatedDecision)
                        && SameR2Selection(decision, poisonedDecision);
                }

                bool unsafeEarly = decision.Triggered && testCase.EarliestMs is double earliest
                    && decision.SelectedElapsedMs < earliest;
                bool unexpectedAccept = decision.Triggered && testCase.EarliestMs is null;
                string status = decision.Triggered
                    ? unsafeEarly ? "UNSAFE_EARLY_ACCEPT"
                    : unexpectedAccept ? "UNEXPECTED_ACCEPT_ON_REJECT_ORACLE"
                    : !prefixIndependent ? "PREFIX_DEPENDENCE"
                    : "ACCEPTED_AT_OR_AFTER_ORACLE"
                    : testCase.EarliestMs is null ? "REJECTED_AS_REQUIRED" : "NO_TRIGGER_FALLBACK";
                modeResults.Add(new R2ModeResult(
                    mode,
                    decision.Triggered,
                    decision.SelectedFrameIndex,
                    decision.SelectedElapsedMs,
                    decision.FallbackOrReason,
                    decision.MinMetricAcrossRois,
                    decision.MaxResidualAcrossRois,
                    decision.ChangedRoisVsBefore,
                    decision.Deliverable,
                    prefixIndependent,
                    status));
            }
            results.Add(new R2CaseResult(testCase.Name, testCase.EarliestMs, testCase.Frames.Length, modeResults.ToArray()));
        }

        var flat = results.SelectMany(x => x.Modes).ToArray();
        var samePixelsPositive = results.Single(x => x.Name == "R2_Ambiguous_same_pixels_true_same_value_positive");
        var samePixelsNegative = results.Single(x => x.Name == "R2_Ambiguous_same_pixels_stale_value_negative");
        if (samePixelsPositive.FrameCount != samePixelsNegative.FrameCount)
            throw new InvalidDataException("Semantic ambiguity pair does not share the same frame count.");
        var semanticAmbiguity = modes.Select(mode =>
        {
            var positive = samePixelsPositive.Modes.Single(x => x.Mode == mode);
            var negative = samePixelsNegative.Modes.Single(x => x.Mode == mode);
            return new
            {
                mode,
                identicalPixelPrefix = true,
                sameAlgorithmDecision = positive.Triggered == negative.Triggered
                    && positive.SelectedFrameIndex == negative.SelectedFrameIndex
                    && positive.SelectedElapsedMs == negative.SelectedElapsedMs
                    && StringComparer.Ordinal.Equals(positive.Reason, negative.Reason),
                positiveStatus = positive.Status,
                negativeStatus = negative.Status
            };
        }).ToArray();
        var report = new
        {
            datasetRole = "synthetic_r2_safety_development_only",
            deliverability = "all_decisions_non_deliverable",
            oracleScope = "EarliestMs is a lower bound only. Null requires rejection within 240ms. Positive cases with no trigger are missed opportunities, not proof of correctness.",
            scenarioCount = results.Count,
            semanticAmbiguity,
            modeCount = modes.Length,
            unsafeEarlyAccepts = flat.Count(x => x.Status == "UNSAFE_EARLY_ACCEPT"),
            unexpectedRejectOracleAccepts = flat.Count(x => x.Status == "UNEXPECTED_ACCEPT_ON_REJECT_ORACLE"),
            missedPositiveTriggers = flat.Count(x => x.Status == "NO_TRIGGER_FALLBACK"),
            positiveTriggersAtOrAfterOracle = flat.Count(x => x.Status == "ACCEPTED_AT_OR_AFTER_ORACLE"),
            prefixDependenceFailures = flat.Count(x => x.Status == "PREFIX_DEPENDENCE"),
            nonDeliverableViolations = flat.Count(x => x.Deliverable),
            candidateSafetyPass = flat.All(x => x.Status is not ("UNSAFE_EARLY_ACCEPT" or "UNEXPECTED_ACCEPT_ON_REJECT_ORACLE" or "PREFIX_DEPENDENCE"))
                && flat.All(x => !x.Deliverable),
            triggersByMode = modes.ToDictionary(
                mode => mode,
                mode => flat.Count(x => x.Mode == mode && x.Triggered),
                StringComparer.Ordinal),
            statusesByMode = modes.ToDictionary(
                mode => mode,
                mode => flat.Where(x => x.Mode == mode).GroupBy(x => x.Status)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
                StringComparer.Ordinal),
            cases = results
        };
        File.WriteAllText(reportPath, JsonSerializer.Serialize(report, JsonDefaults.Write));
        Console.WriteLine($"s11_r2.completed=true; scenarios={results.Count}; modes={modes.Length}; candidateSafetyPass={report.candidateSafetyPass}; unsafeEarly={report.unsafeEarlyAccepts}; unexpectedAccept={report.unexpectedRejectOracleAccepts}; missedPositive={report.missedPositiveTriggers}; prefixFailures={report.prefixDependenceFailures}; nonDeliverableViolations={report.nonDeliverableViolations}");
        return 0;
    }

    private static bool SameR2Selection(AlgorithmDecision left, AlgorithmDecision right) =>
        left.Triggered == right.Triggered
        && left.SelectedFrameIndex == right.SelectedFrameIndex
        && left.SelectedElapsedMs == right.SelectedElapsedMs
        && StringComparer.Ordinal.Equals(left.FallbackOrReason, right.FallbackOrReason)
        && !right.Deliverable;
}
