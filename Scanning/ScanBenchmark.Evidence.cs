using System.Text.RegularExpressions;

namespace ZZZScannerNext.Scanning;

public static partial class ScanBenchmark
{
    // Order is the order in which the evidence became mandatory.
    internal enum EvidenceLevel { Unknown, Legacy, Coverage, Positions, Details, Inventory, Returns, LevelPosition, Viewport, VerifiedTwoRow, EarlyPanel }
    private static readonly Lazy<Dictionary<string, string>> VersionRules = new(() =>
    {
        using var stream = typeof(ScanBenchmark).Assembly.GetManifestResourceStream("rc-evidence-versions.json")
            ?? throw new InvalidDataException("Missing scanner evidence versions.");
        return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    });

    internal static EvidenceLevel ReadEvidenceLevel(string detail)
    {
        var tokens = Regex.Matches(detail, @"\bcandidate=([^\s,]*)");
        if (tokens.Count != 1) return EvidenceLevel.Unknown;
        foreach (var (name, pattern) in VersionRules.Value)
            if (Regex.IsMatch(tokens[0].Groups[1].Value, @"\A(?:" + pattern + @")\z"))
                return Enum.Parse<EvidenceLevel>(name, ignoreCase: true);
        return EvidenceLevel.Unknown;
    }

    private static bool ValidTraversal(string[] lines, IReadOnlyList<ScanEvent> events, string traversal, bool verify)
    {
        var starts = lines.Where(l => l.Contains("Start scan.")).ToArray();
        if (starts.Length != 1 || lines.Count(l => TraversalRegex.IsMatch(l)) != 1
            || lines.Count(l => Regex.IsMatch(l, @"\bSelectionAnchorMode=(Verify|Shadow|Off|Strict)\b")) != 1)
            return false;
        string? expected = traversal switch
        {
            "overlap-signature-page" => "OverlapSignaturePage",
            "calibrated-page" => "CalibratedPage",
            "safe-band" => "SafeBandViewport",
            "legacy" => "LegacyThirdRow",
            _ => null
        };
        if (expected == null || starts[0].Contains("Traversal=") && !starts[0].Contains($"Traversal={expected},"))
            return false;
        if (!verify && events.Any(e => e.Kind == "ITEM_POSITION_VERIFIED")) return false;
        return traversal == "overlap-signature-page"
            || !events.Any(e => e.Kind.StartsWith("OVERLAP_", StringComparison.Ordinal)
                || e.Kind is "INVENTORY_END_OBSERVED" or "VIEWPORT_CONFIRMED" or "ITEM_POSITION_VERIFIED");
    }

    private static bool TimingMatchesSummary(string[] lines, ScanReport report)
    {
        var terminal = lines.Where(l => l.Contains(" SCAN_TERMINAL:")).ToArray();
        if (terminal.Length != 1 || ParseLineTime(terminal[0]) is not DateTime end
            || report.StartTime is not DateTime start || end <= start || report.EndTime != end) return false;
        var ms = (end - start).TotalMilliseconds;
        var file = Path.Combine(report.ScanDirectory, "scan-summary.json");
        if (!File.Exists(file)) return false;
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(file));
            return json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && json.RootElement.TryGetProperty("elapsedMs", out var duration)
                && duration.ValueKind == System.Text.Json.JsonValueKind.Number
                && duration.TryGetInt64(out var elapsed) && elapsed > 0
                && Math.Abs(elapsed - ms) <= Math.Max(250, ms * 0.01);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string TimingExclusion(string[] lines, ScanReport report, out string? backend)
    {
        backend = null;
        if (report.DurationSeconds is not > 0 || report.CompletedPerSecond is not > 0) return "invalid_time";
        if (!TimingMatchesSummary(lines, report)) return "duration_unconfirmed";
        var start = lines.Where(l => l.Contains("Start scan.")).ToArray();
        if (start.Length != 1 || !start[0].Contains("FastModeActive=True,")
            || lines.Any(l => l.Contains("Fast mode disabled."))) return "fast_mode_unconfirmed";
        if (lines.Any(l => l.Contains("Capture backend fallback"))) return "backend_fallback";
        var requested = Regex.Match(start[0], @"CaptureModeRequested=(Dxgi|Gdi)\b", RegexOptions.IgnoreCase);
        var mode = requested.Groups[1].Value.ToLowerInvariant();
        var windows = lines.Where(l => l.Contains("Window client=")).ToArray();
        if (!requested.Success || windows.Length != 1 || !windows[0].Contains($"captureModeActive={mode}")
            || !lines.Any(l => l.Contains($"Capture backend active: {mode}."))
            || lines.Any(l => l.Contains("Capture backend active:") && !l.Contains($"Capture backend active: {mode}.")))
            return "backend_unconfirmed";
        var final = lines.Where(l => l.Contains(" CAPTURE_DXGI_STATS:")).ToArray();
        if ((mode == "dxgi" && final.Length != 1) || final.Any(l => !l.Contains($"active={mode},")))
            return "backend_end_unconfirmed";
        backend = mode;
        return "";
    }

    // Only committed OCR results have position events. In-flight clicks at a
    // level stop are allowed but cannot fill a hole in the committed prefix.
    private static bool ValidatePrefix(IReadOnlyList<ScanEvent> events,
        IReadOnlyDictionary<int, (int Row, int Column)> positions, int completed, bool detailed, bool requireReturns, bool requireLevelPosition, bool allowEarlyPanel)
    {
        if (completed < 0 || positions.Count != completed) return false;
        int targets = 0, verified = 0, previous = 0;
        var filtered = new HashSet<int>();
        var checkedCells = new HashSet<(int Row, int Column)>();
        var fastCells = new HashSet<(int Row, int Column)>();
        var earlyChecked = new Dictionary<(int Row, int Column), (string Mode, int Fields)>();
        var earlyCells = new Dictionary<(int Row, int Column), (string Mode, int Fields)>();
        var returns = new HashSet<(int Row, int Column)>();
        bool pairDetails = false;
        int? stopOrdinal = null;
        var pair = new List<int>();
        int? pairGeneration = null;
        foreach (var e in events)
        {
            switch (e.Kind)
            {
                case "ITEM_TARGET_VERIFICATION":
                    if (!TryReadEventInt(e, "index", out var target) || target != ++targets) return false;
                    if (requireReturns && e.Detail.Contains("kind=IdenticalNeighborRoundTrip", StringComparison.Ordinal)
                        && (!positions.TryGetValue(target, out var location) || !returns.Remove(location))) return false;
                    break;
                case "PANEL_RETURN_CONFIRMED" when requireReturns:
                    if (!TryReadEventInt(e, "logicalRow", out int rr) || rr <= 0
                        || !TryReadEventInt(e, "column", out int rc) || rc is < 1 or > 9
                        || !TryReadEventInt(e, "generation", out var epoch) || epoch < 0) return false;
                    returns.Add((rr, rc));
                    break;
                case "PAIR_DETAILS_CONFIRMED" when requireReturns:
                    if (pairDetails
                        || !TryReadEventInt(e, "generation", out var session) || session != pairGeneration
                        || !TryReadEventInt(e, "rounds", out var rounds) || rounds is not (2 or 3)
                        || pair.Count != 2 * rounds || pair.Where((col, i) => col != i % 2 + 1).Any()) return false;
                    pairDetails = true;
                    returns.Add((1, 1));
                    returns.Add((1, 2));
                    break;
                case "LEVEL_STOP_CONFIRMED" when requireLevelPosition:
                    if (stopOrdinal.HasValue || !TryReadEventInt(e, "logicalRow", out int sr) || sr < 1
                        || !TryReadEventInt(e, "column", out int sc) || sc is < 1 or > 9
                        || !TryReadEventInt(e, "index", out int si) || si != completed + 1
                        || !TryReadEventInt(e, "level", out int lv) || lv is < 0 or >= 15
                        || !TryReadEventInt(e, "max", out int cap) || cap is not (9 or 12 or 15) || lv > cap
                        || !Regex.IsMatch(e.Detail, @"\bkind=(ChangedText|SingleDisc|IdenticalNeighborRoundTrip)\b")
                        || e.Detail.Contains("kind=IdenticalNeighborRoundTrip") && !returns.Remove((sr, sc))) return false;
                    stopOrdinal = (sr - 1) * 9 + sc;
                    break;
                case "ITEM_POSITION_VERIFIED":
                    if (!TryReadEventInt(e, "index", out var index) || index != ++verified) return false;
                    break;
                case "ITEM_FILTERED":
                    if (!TryReadEventInt(e, "logicalRow", out var r) || r <= 0 ||
                        !TryReadEventInt(e, "column", out var c) || c is < 1 or > 9 ||
                        !filtered.Add((r - 1) * 9 + c)) return false;
                    break;
                case "PAIR_SELECTION_CONFIRMED":
                    if (pairDetails || !TryReadEventInt(e, "column", out var column)
                        || !TryReadEventInt(e, "generation", out var generation)
                        || !TryReadEventInt(e, "stableFrames", out var stable) || stable < 2
                        || (pairGeneration ??= generation) != generation) return false;
                    pair.Add(column);
                    break;
                case "PANEL_DETAIL_CHECK":
                    if (!e.Detail.Contains("accepted=True", StringComparison.Ordinal)) break;
                    if (!ValidDetail(e, detailed)) return false;
                    if (detailed && (!TryReadEventInt(e, "logicalRow", out var dr) ||
                        !TryReadEventInt(e, "column", out var dc) || !checkedCells.Add((dr, dc)))) return false;
                    break;
                case "CELL_TIMING" when detailed && e.Detail.Contains("accept=aligned_text_", StringComparison.Ordinal):
                    var m = Regex.Match(e.Detail, @"\bcol=(\d+)/");
                    if (!TryReadEventInt(e, "logicalRow", out var row) || !m.Success ||
                        !int.TryParse(m.Groups[1].Value, out var col) || !fastCells.Add((row, col))) return false;
                    break;
                case "PANEL_EARLY_CAPTURE_CONFIRMED":
                    if (!allowEarlyPanel) return false;
                    if (!TryReadEventInt(e, "logicalRow", out var er) || er <= 0
                        || !TryReadEventInt(e, "column", out var ec) || ec is < 1 or > 9
                        || !TryReadEventInt(e, "fields", out var eFields) || eFields is not (10 or 12)
                        || !TryReadEventInt(e, "darkTroughFrame", out var darkFrame)
                        || !TryReadEventInt(e, "firstFrame", out var firstEarlyFrame)
                        || !TryReadEventInt(e, "secondFrame", out var secondEarlyFrame) || secondEarlyFrame <= firstEarlyFrame
                        || !TryReadEventInt(e, "changedRois", out var changedRois) || changedRois < 2
                        || !TryReadEventInt(e, "minContrast", out var minContrast)
                        || !TryReadEventInt(e, "generation", out var earlyGen) || earlyGen < 0) return false;
                    string earlyMode;
                    if (HasExactEventField(e, "mode", "direct_swap"))
                    {
                        earlyMode = "direct_swap";
                        if (darkFrame != 0 || firstEarlyFrame <= 0
                            || !TryReadEventInt(e, "thirdFrame", out var thirdEarlyFrame) || thirdEarlyFrame <= secondEarlyFrame
                            || minContrast < 180) return false;
                    }
                    else
                    {
                        if (e.Detail.Contains("mode=", StringComparison.Ordinal) && !HasExactEventField(e, "mode", "dark_trough"))
                            return false;
                        earlyMode = "dark_trough";
                        if (darkFrame <= 0 || firstEarlyFrame <= darkFrame || minContrast < 140) return false;
                        if (e.Detail.Contains("thirdFrame=", StringComparison.Ordinal)
                            && (!TryReadEventInt(e, "thirdFrame", out var tf) || tf != 0)) return false;
                    }
                    if (!earlyChecked.TryAdd((er, ec), (earlyMode, eFields))) return false;
                    break;
                case "CELL_TIMING" when e.Detail.Contains("accept=s12_early_", StringComparison.Ordinal)
                    || e.Detail.Contains("accept=s12_direct_", StringComparison.Ordinal):
                    if (!allowEarlyPanel) return false;
                    (string Mode, int Fields)? expectedEarly =
                        HasExactEventField(e, "accept", "s12_early_12roi") ? ("dark_trough", 12)
                        : HasExactEventField(e, "accept", "s12_early_10roi") ? ("dark_trough", 10)
                        : HasExactEventField(e, "accept", "s12_direct_12roi") ? ("direct_swap", 12)
                        : HasExactEventField(e, "accept", "s12_direct_10roi") ? ("direct_swap", 10)
                        : null;
                    if (expectedEarly is not { } exp) return false;
                    if (!HasExactEventField(e, "visibleRois", $"{exp.Fields}/12")) return false;
                    var em = Regex.Match(e.Detail, @"\bcol=(\d+)/");
                    if (!TryReadEventInt(e, "logicalRow", out var eRow) || eRow <= 0
                        || !em.Success || !int.TryParse(em.Groups[1].Value, out var eCol) || eCol is < 1 or > 9
                        || !earlyCells.TryAdd((eRow, eCol), exp)) return false;
                    break;
            }
        }
        if (requireReturns && pair.Count > 0 && !pairDetails) return false;
        if (earlyChecked.Count != earlyCells.Count
            || earlyChecked.Any(kv => !earlyCells.TryGetValue(kv.Key, out var actual) || actual != kv.Value)) return false;
        if (targets != completed || verified != completed || !checkedCells.SetEquals(fastCells)
            || !requireReturns && pair.Count != 0 && !pair.SequenceEqual(new[] { 1, 2, 1, 2 })) return false;
        for (int i = 1; i <= completed; i++)
        {
            if (!positions.TryGetValue(i, out var cell)) return false;
            var ordinal = (cell.Row - 1) * 9 + cell.Column;
            while (filtered.Remove(previous + 1)) previous++;
            if (ordinal != ++previous) return false;
        }
        while (filtered.Remove(previous + 1)) previous++;
        return !requireLevelPosition || stopOrdinal == previous + 1;
    }

    private static bool ValidDetail(ScanEvent e, bool detailed)
    {
        if (!e.Detail.Contains("onTarget=True", StringComparison.Ordinal)
            || !TryReadEventInt(e, "changedFields", out var changed) || changed <= 0
            || !TryReadEventInt(e, "distance", out var distance) || distance <= 0
            || !TryReadEventInt(e, "fields", out var fields) || fields is not (10 or 12)) return false;
        return !detailed || (e.Detail.Contains("sameSession=True", StringComparison.Ordinal)
            && TryReadEventInt(e, "generation", out var epoch) && epoch >= 0
            && TryReadEventInt(e, "firstDistance", out var firstDistance) && firstDistance is > 0 and <= 8
            && TryReadEventInt(e, "firstFrame", out var first) && first > 0
            && TryReadEventInt(e, "secondFrame", out var second) && second > first);
    }
}
