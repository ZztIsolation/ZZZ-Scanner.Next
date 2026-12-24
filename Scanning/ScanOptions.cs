namespace ZZZScannerNext.Scanning;

public enum ScanTraversalMode
{
    FromProfile,
    OverlapSignaturePage,
    SafeBandViewport,
    CalibratedPage,
    LegacyThirdRow
}

public enum CaptureMode
{
    Gdi,
    Dxgi
}

public enum RowAdvanceMode
{
    WheelVerified,
    NativeEdgeClick
}

public enum PanelStabilityMode
{
    Panel,
    TextCore,
    Auto
}

public enum ScrollAcceptMode
{
    Safe,
    EarlyOneRow
}

public enum PanelAcceptMode
{
    Safe,
    AdaptiveEarlyFullRoi
}

internal enum TargetVerificationKind
{
    ChangedText,
    IdenticalNeighborRoundTrip,
    SingleDisc
}

internal static class TargetVerificationPolicy
{
    public static bool AllowsAdjacentIdentical(TargetVerificationKind kind) =>
        kind == TargetVerificationKind.IdenticalNeighborRoundTrip;
}

public enum PostScrollPanelAcceptMode
{
    Safe,
    AdaptiveAfterScroll
}

public enum PanelFloorMode
{
    Static,
    SceneAdaptive
}

public enum OverlapConflictMode
{
    Strict,
    Recheck,
    Recover
}

public enum VisualProfileClientKind
{
    Auto,
    Local,
    Cloud,
    Unknown
}

public enum ProfileRoutingMode
{
    Strict,
    Family,
    Compatible,
    Auto
}

public static class ScanModeDefaults
{
    public static ScrollAcceptMode ScrollAccept(bool fastMode) => ScrollAcceptMode.Safe;

    public static PanelAcceptMode PanelAccept(bool fastMode) => PanelAcceptMode.Safe;

    public static OverlapConflictMode OverlapConflict(bool fastMode) =>
        fastMode ? OverlapConflictMode.Recover : OverlapConflictMode.Recheck;

    public static void ApplyFastSafety(ScanOptions options)
    {
        if (!options.FastMode)
        {
            return;
        }

        options.PanelStabilityMode = PanelStabilityMode.TextCore;
        options.ScrollAcceptMode = ScrollAcceptMode.Safe;
        options.PanelAcceptMode = PanelAcceptMode.Safe;
        options.PostScrollPanelAcceptMode = PostScrollPanelAcceptMode.Safe;
        options.PanelMinAcceptFloorMs = 120;
        options.SameRowPanelMinAcceptFloorMs = 120;
        options.PostScrollPanelMinAcceptFloorMs = 120;
    }
}

public sealed class ScanOptions
{
    internal bool LegacyWebRowAdvanceOverridden { get; set; }
    public SelectionAnchorMode? SelectionAnchorMode { get; set; }
    public bool AnchorForceActive { get; set; }
    public int DebugInventoryCountDelta { get; set; }
    internal bool DebugUnknownCount { get; set; }
    public const string DefaultProfileName = "ZZZ背包驱动盘-16比9";
    public const string FastProfileName = "ZZZ背包驱动盘-16比9-fast";

    public string ProcessName { get; set; } = "ZenlessZoneZero";
    public string ProfileName { get; set; } = DefaultProfileName;
    public ScanTraversalMode TraversalMode { get; set; } = ScanTraversalMode.FromProfile;
    public RowAdvanceMode? RowAdvanceMode { get; set; }
    public int MaxItems { get; set; } = 0;
    public HashSet<string> Rarities { get; } = new(StringComparer.OrdinalIgnoreCase) { "S" };
    public bool BringToFront { get; set; } = true;
    public bool ShowDebugImages { get; set; }
    public bool StopAtNonLevel15 { get; set; } = true;
    public bool HighSpeedOcr { get; set; } = true;
    public bool OcrShadowDataset { get; set; }
    public bool FastOcrShadow { get; set; }
    public bool FastOcrAssist { get; set; }
    public bool FastMode { get; set; }
    public bool? AdaptiveTiming { get; set; }
    public CaptureMode CaptureMode { get; set; } = CaptureMode.Gdi;
    public PanelStabilityMode PanelStabilityMode { get; set; } = PanelStabilityMode.Panel;
    public ScrollAcceptMode ScrollAcceptMode { get; set; } = ScrollAcceptMode.Safe;
    public PanelAcceptMode PanelAcceptMode { get; set; } = PanelAcceptMode.Safe;
    public PostScrollPanelAcceptMode PostScrollPanelAcceptMode { get; set; } = PostScrollPanelAcceptMode.Safe;
    public PanelFloorMode PanelFloorMode { get; set; } = PanelFloorMode.Static;
    public int PanelMinAcceptFloorMs { get; set; } = 120;
    public int SameRowPanelMinAcceptFloorMs { get; set; } = 105;
    public int PostScrollPanelMinAcceptFloorMs { get; set; } = 110;
    public int ScrollTickDelayOverrideMs { get; set; }
    public OverlapConflictMode OverlapConflictMode { get; set; } = OverlapConflictMode.Recheck;
    public string FastOcrTemplateIndexFile { get; set; } = "";
    public string VisualProfileId { get; set; } = "auto";
    public string VisualQualityLabel { get; set; } = "current";
    public VisualProfileClientKind VisualProfileClient { get; set; } = VisualProfileClientKind.Auto;
    public bool CollectVisualProfile { get; set; }
    public ProfileRoutingMode ProfileRouting { get; set; } = ProfileRoutingMode.Strict;
    public int OcrBatchSize { get; set; } = 1;
    public int OcrWorkerCount { get; set; } = 0;
    public int OcrQueueCapacity { get; set; } = 48;
    public int OcrIntraOpThreads { get; set; } = 3;
}

public sealed class ScanProgress
{
    public string Message { get; init; } = "";
    public DriveDiscExport? Item { get; init; }
    public Bitmap? DebugImage { get; init; }
    public int Visited { get; init; }
    public int Queued { get; init; }
    public int Completed { get; init; }
    public int Failed { get; init; }
}

public sealed class ScanSessionResult
{
    internal ScanOutcome Outcome { get; init; }
    internal bool InventoryComplete => Outcome.InventoryComplete && Failed == 0
        && Completed == Items.Count && Queued == Completed;
    public string OutputDirectory { get; init; } = "";
    public string ExportFile { get; init; } = "";
    public List<DriveDiscExport> Items { get; init; } = new();
    public int Visited { get; init; }
    public int Queued { get; init; }
    public int Completed { get; init; }
    public int Failed { get; init; }
    public bool Partial { get; init; }
    public string TerminationCode { get; init; } = "";
    public ScanSessionDiagnostics? Diagnostics { get; init; }
}

public sealed class ScanRunCommand
{
    public SelectionAnchorMode? SelectionAnchorMode { get; set; }
    public bool AnchorForceActive { get; set; }
    public int DebugInventoryCountDelta { get; set; }
    internal bool DebugUnknownCount { get; set; }
    public string ProcessName { get; set; } = "ZenlessZoneZero";
    public string ProfileName { get; set; } = ScanOptions.DefaultProfileName;
    public ScanTraversalMode TraversalMode { get; set; } = ScanTraversalMode.FromProfile;
    public RowAdvanceMode? RowAdvanceMode { get; set; }
    public int MaxItems { get; set; } = 120;
    public bool BringToFront { get; set; } = true;
    public bool StopAtNonLevel15 { get; set; } = true;
    public bool HighSpeedOcr { get; set; } = true;
    public bool OcrShadowDataset { get; set; }
    public bool FastOcrShadow { get; set; }
    public bool FastOcrAssist { get; set; }
    public bool FastMode { get; set; }
    public bool? AdaptiveTiming { get; set; }
    public CaptureMode CaptureMode { get; set; } = CaptureMode.Gdi;
    public PanelStabilityMode PanelStabilityMode { get; set; } = PanelStabilityMode.Panel;
    public ScrollAcceptMode ScrollAcceptMode { get; set; } = ScrollAcceptMode.Safe;
    public PanelAcceptMode PanelAcceptMode { get; set; } = PanelAcceptMode.Safe;
    public PostScrollPanelAcceptMode PostScrollPanelAcceptMode { get; set; } = PostScrollPanelAcceptMode.Safe;
    public PanelFloorMode PanelFloorMode { get; set; } = PanelFloorMode.Static;
    public int PanelMinAcceptFloorMs { get; set; } = 120;
    public int SameRowPanelMinAcceptFloorMs { get; set; } = 105;
    public int PostScrollPanelMinAcceptFloorMs { get; set; } = 110;
    public int ScrollTickDelayOverrideMs { get; set; }
    public OverlapConflictMode OverlapConflictMode { get; set; } = OverlapConflictMode.Recheck;
    public string FastOcrTemplateIndexFile { get; set; } = "";
    public string VisualProfileId { get; set; } = "auto";
    public string VisualQualityLabel { get; set; } = "current";
    public VisualProfileClientKind VisualProfileClient { get; set; } = VisualProfileClientKind.Auto;
    public bool CollectVisualProfile { get; set; }
    public ProfileRoutingMode ProfileRouting { get; set; } = ProfileRoutingMode.Strict;
    public int OcrBatchSize { get; set; } = 1;
    public int OcrWorkerCount { get; set; } = 0;
    public int OcrQueueCapacity { get; set; } = 48;
    public int OcrIntraOpThreads { get; set; } = 3;
    public string[] Rarities { get; set; } = ["S"];
}

public sealed class ScanRunResult
{
    public bool Partial { get; set; }
    public bool TraversalComplete { get; set; }
    public bool TaskComplete { get; set; }
    public string TerminationCode { get; set; } = "";
    public bool Success { get; set; }
    public string Status { get; set; } = "";
    public string OutputDirectory { get; set; } = "";
    public string ExportFile { get; set; } = "";
    public int Items { get; set; }
    public int Visited { get; set; }
    public int Queued { get; set; }
    public int Completed { get; set; }
    public int Failed { get; set; }
    public string Error { get; set; } = "";
}

public sealed class EdgeScrollProbeResult
{
    public bool Success { get; set; }
    public string OutputDirectory { get; set; } = "";
    public int RequestedRuns { get; set; }
    public int ChangedRuns { get; set; }
    public int BottomRuns { get; set; }
    public int FailedRuns { get; set; }
    public int? InventoryCount { get; set; }
    public int ClientWidth { get; set; }
    public int ClientHeight { get; set; }
    public int Dpi { get; set; }
    public string CaptureMode { get; set; } = "";
}

internal enum ScanEarlyStopDisposition
{
    None,
    DrainQueuedOcr,
    DiscardQueuedOcr
}

internal static class ScanEarlyStopPolicy
{
    public static ScanEarlyStopDisposition Resolve(
        bool captureCompleted,
        bool hasFailure,
        bool cancellationRequested,
        bool hasStopReason)
    {
        if (cancellationRequested || hasStopReason && !hasFailure)
            return ScanEarlyStopDisposition.DiscardQueuedOcr;
        if (captureCompleted) return ScanEarlyStopDisposition.None;
        return hasFailure ? ScanEarlyStopDisposition.DrainQueuedOcr : ScanEarlyStopDisposition.DiscardQueuedOcr;
    }
}

internal sealed record ScanTerminalSnapshot(
    string OutputDirectory,
    string ExportFile,
    int Items,
    int Visited,
    int Queued,
    int Completed,
    int Failed,
    bool Partial,
    string TerminationCode, bool TraversalComplete = false);

internal static class ScanRunResultFactory
{
    public static ScanRunResult FromSession(ScanSessionResult session) => new()
    {
        Success = session.Outcome.TaskComplete,
        TaskComplete = session.Outcome.TaskComplete,
        Status = session.Outcome.Status,
        Partial = session.Outcome.Partial,
        TraversalComplete = session.Outcome.TraversalComplete,
        TerminationCode = session.Outcome.Code,
        OutputDirectory = session.OutputDirectory,
        ExportFile = session.ExportFile,
        Items = session.Items.Count,
        Visited = session.Visited,
        Queued = session.Queued,
        Completed = session.Completed,
        Failed = session.Failed
    };

    public static ScanRunResult FromFailure(Exception exception, string fallbackOutputDirectory)
    {
        var terminal = (exception as ScanSessionDiagnosticException)?.TerminalSnapshot;
        return new ScanRunResult
        {
            Success = false,
            Status = "failed",
            Partial = true,
            TraversalComplete = terminal?.TraversalComplete ?? false,
            TerminationCode = terminal?.TerminationCode ?? "scan_failed",
            OutputDirectory = terminal?.OutputDirectory ?? fallbackOutputDirectory,
            ExportFile = terminal?.ExportFile ?? "",
            Items = terminal?.Items ?? 0,
            Visited = terminal?.Visited ?? 0,
            Queued = terminal?.Queued ?? 0,
            Completed = terminal?.Completed ?? 0,
            Failed = terminal?.Failed ?? 0,
            Error = exception.ToString()
        };
    }
}
