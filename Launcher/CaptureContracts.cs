using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZZZScannerHelper;

internal static class CaptureManifestStatuses
{
    public const string Ready = "ready";
    public const string Updating = "updating";
    public const string Disabled = "disabled";

    public static bool IsValid(string? status) => status is Ready or Updating or Disabled;
}

internal static class CapturePhases
{
    public const string Preparing = "preparing";
    public const string WaitingLogin = "waiting_login";
    public const string Capturing = "capturing";
    public const string Live = "live";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string TimedOut = "timed_out";
    public const string Cancelled = "cancelled";

    public static bool IsActive(string? phase) =>
        phase is Preparing or WaitingLogin or Capturing or Live;

    public static bool IsTerminal(string? phase) =>
        phase is Succeeded or Failed or TimedOut or Cancelled or "canceled" or "stopped";
}

internal static class CaptureModes
{
    public const string Once = "once";
    public const string Live = "live";

    public static bool TryNormalize(string? value, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            normalized = Once;
            return true;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case Once:
                normalized = Once;
                return true;
            case Live:
                normalized = Live;
                return true;
            default:
                normalized = "";
                return false;
        }
    }
}

internal static class CaptureRegions
{
    public const string Auto = "auto";
    public const string CN = "CN";
    public const string Asia = "Asia";
    public const string America = "America";
    public const string Europe = "Europe";
    public const string TW = "TW";

    public static bool TryNormalize(string? value, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            normalized = Auto;
            return true;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "auto":
                normalized = Auto;
                return true;
            case "cn":
                normalized = CN;
                return true;
            case "asia":
                normalized = Asia;
                return true;
            case "america":
                normalized = America;
                return true;
            case "europe":
                normalized = Europe;
                return true;
            case "tw":
                normalized = TW;
                return true;
            default:
                normalized = "";
                return false;
        }
    }
}

internal sealed class CaptureManifest
{
    public int SchemaVersion { get; set; }
    public string LauncherMinVersion { get; set; } = "";
    public string EngineVersion { get; set; } = "";
    public string SupportedGameVersion { get; set; } = "";
    public string Status { get; set; } = "";
    public string StatusMessage { get; set; } = "";
    public CaptureSupport? Support { get; set; }
    public CapturePackage? Package { get; set; }
    public CaptureDatamine? Datamine { get; set; }
    public CaptureDatamine? Nap { get; set; }
    public List<int>? Ports { get; set; }
}

internal sealed class CaptureSupport
{
    public string Os { get; set; } = "windows";
    public List<string> Architectures { get; set; } = [];
    public int MinWindowsBuild { get; set; }
}

internal sealed class CapturePackage
{
    public string Id { get; set; } = "";
    public List<string> PackageUrls { get; set; } = [];
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public long ExpandedSize { get; set; }
    public string Entry { get; set; } = "zzz-capture-engine.exe";
}

internal sealed class CaptureDatamine
{
    public string Version { get; set; } = "";
    public List<string> Urls { get; set; } = [];
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
}

internal sealed class CaptureInstallReceipt
{
    public string EngineVersion { get; set; } = "";
    public string PackageId { get; set; } = "";
    public string PackageSha256 { get; set; } = "";
    public string Entry { get; set; } = "";
    public List<CaptureInstalledFile> Files { get; set; } = [];
    public string? DatamineVersion { get; set; }
    public string? DatamineSha256 { get; set; }
    public string? DatamineFile { get; set; }
    public long? DatamineSize { get; set; }
    public string? NapVersion { get; set; }
    public string? NapSha256 { get; set; }
    public string? NapFile { get; set; }
    public long? NapSize { get; set; }
}

internal sealed class CaptureInstalledFile
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
}

internal sealed class CaptureActiveEngineRecord
{
    public string EngineVersion { get; set; } = "";
    public string SupportedGameVersion { get; set; } = "";
    public string PackageId { get; set; } = "";
    public string Entry { get; set; } = "";
    public string? DatamineFile { get; set; }
    public string? NapFile { get; set; }
}

internal sealed record CaptureSystemInfo(
    bool IsWindows,
    int WindowsBuild,
    Architecture OsArchitecture,
    Architecture ProcessArchitecture);

internal sealed record CaptureSystemSupportResult(
    bool Supported,
    string? UnsupportedCode,
    string? UnsupportedReason);

internal sealed class CaptureState
{
    public bool Supported { get; set; }
    public string? UnsupportedReason { get; set; }
    public int? WindowsBuild { get; set; }
    public string? InstalledVersion { get; set; }
    public string? SupportedGameVersion { get; set; }
    public string? ManifestStatus { get; set; }
    public string ManifestMessage { get; set; } = "";
    public CaptureTaskState? ActiveTask { get; set; }
}

internal sealed class CaptureTaskState
{
    public string TaskId { get; set; } = "";
    public string Mode { get; set; } = CaptureModes.Once;
    public string Region { get; set; } = CaptureRegions.Auto;
    public string Phase { get; set; } = CapturePhases.Preparing;
    public string Message { get; set; } = "";
    public string? Backend { get; set; }
    public bool ImmediateTraffic { get; set; }
    public long PacketCount { get; set; }
    public JsonElement? Counts { get; set; }
    public JsonElement? Integrity { get; set; }
    public long Seq { get; set; }
    public long SnapshotSeq { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class CaptureEngineStatus
{
    public int ProtocolVersion { get; set; }
    public string TaskId { get; set; } = "";
    public long Seq { get; set; }
    public string Phase { get; set; } = "";
    public string? Message { get; set; }
    public string? Detail { get; set; }
    public string? Mode { get; set; }
    public string? Region { get; set; }
    public string? Backend { get; set; }
    public bool ImmediateTraffic { get; set; }
    public long PacketCount { get; set; }
    public JsonElement? Counts { get; set; }
    public JsonElement? Integrity { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public long SnapshotSeq { get; set; }
    public string? SnapshotFile { get; set; }
    public string? SnapshotSha256 { get; set; }
    public long? SnapshotBytes { get; set; }
    public JsonElement? Error { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? Code { get; set; }
    public JsonElement? Stats { get; set; }
    public JsonElement? Summary { get; set; }
}

internal sealed class CaptureEnsureProgress
{
    public string RequestId { get; set; } = "";
    public string Stage { get; set; } = "";
    public string Message { get; set; } = "";
    public string? EngineVersion { get; set; }
    public string? PackageId { get; set; }
    public string? Url { get; set; }
    public long? BytesDownloaded { get; set; }
    public long? TotalBytes { get; set; }
    public double? Percent { get; set; }
    public double? BytesPerSecond { get; set; }
    public int? Attempt { get; set; }
    public int? MaxAttempts { get; set; }
}

internal sealed class CaptureReadyResponse
{
    public string RequestId { get; set; } = "";
    public bool Ready { get; set; }
    public bool Supported { get; set; }
    public string? UnsupportedReason { get; set; }
    public string? EngineVersion { get; set; }
    public string? InstalledVersion { get; set; }
    public string? SupportedGameVersion { get; set; }
    public string? ManifestStatus { get; set; }
    public string ManifestMessage { get; set; } = "";
    public CaptureState Capture { get; set; } = new();
}

internal sealed class CaptureStartedResponse
{
    public string RequestId { get; set; } = "";
    public string TaskId { get; set; } = "";
    public string Mode { get; set; } = CaptureModes.Once;
    public string Region { get; set; } = CaptureRegions.Auto;
    public DateTimeOffset StartedAt { get; set; }
}

internal sealed class CaptureStoppedResponse
{
    public string RequestId { get; set; } = "";
    public string TaskId { get; set; } = "";
    public string Reason { get; set; } = "";
}

internal sealed class CaptureStatusEvent
{
    public string TaskId { get; set; } = "";
    public string Mode { get; set; } = CaptureModes.Once;
    public string Region { get; set; } = CaptureRegions.Auto;
    public string Phase { get; set; } = "";
    public string Message { get; set; } = "";
    public string? Detail { get; set; }
    public string? Backend { get; set; }
    public bool ImmediateTraffic { get; set; }
    public long PacketCount { get; set; }
    public JsonElement? Counts { get; set; }
    public JsonElement? Integrity { get; set; }
    public long Seq { get; set; }
    public long SnapshotSeq { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public JsonElement? Stats { get; set; }
    public JsonElement? Summary { get; set; }
}

internal sealed class CaptureSnapshotEvent
{
    public string TaskId { get; set; } = "";
    public string Mode { get; set; } = CaptureModes.Once;
    public string Region { get; set; } = CaptureRegions.Auto;
    public string Phase { get; set; } = "";
    public long Seq { get; set; }
    public long SnapshotSeq { get; set; }
    public string SnapshotSha256 { get; set; } = "";
    public long SnapshotBytes { get; set; }
    public DateTimeOffset CapturedAt { get; set; }
    public JsonElement? Counts { get; set; }
    public JsonElement? Integrity { get; set; }
    public JsonElement Snapshot { get; set; }
}

internal sealed class CaptureStatusResultResponse
{
    public string RequestId { get; set; } = "";
    public CaptureState Capture { get; set; } = new();
    public CaptureSnapshotEvent? LatestSnapshot { get; set; }
}

internal sealed class CaptureErrorMessage
{
    public string RequestId { get; set; } = "";
    public string? TaskId { get; set; }
    public string Code { get; set; } = "capture_failed";
    public string Phase { get; set; } = "capture";
    public string Title { get; set; } = "抓包发生错误";
    public string Message { get; set; } = "";
    public string Remedy { get; set; } = "请重试；如果问题持续，请打开日志。";
    public bool Retryable { get; set; }
    public List<HelperErrorAction> Actions { get; set; } = [];
    public string DiagnosticId { get; set; } = "";
    public Dictionary<string, string> Details { get; set; } = [];
}

internal sealed record CaptureProcessLaunchRequest(
    string ExecutablePath,
    string Arguments,
    string WorkingDirectory,
    string TaskDirectory,
    string TaskId,
    string Mode,
    string Region,
    string? DataminePath,
    bool UseShellExecute,
    string Verb,
    string? NapPath = null,
    IReadOnlyList<int>? Ports = null);

internal interface ICaptureProcessHandle : IDisposable
{
    int? ProcessId { get; }
    bool TryGetHasExited(out bool hasExited);
    bool TryGetExitCode(out int exitCode);
    Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken token);
}

internal interface ICaptureProcessLauncher
{
    ICaptureProcessHandle Start(CaptureProcessLaunchRequest request);
}

internal sealed class CaptureManagerOptions
{
    public string? CaptureRoot { get; init; }
    public Func<Uri>? ResolveManifestUrl { get; init; }
    public HttpClient? HttpClient { get; init; }
    public Func<CaptureSystemInfo>? SystemInfoProvider { get; init; }
    public ICaptureProcessLauncher? ProcessLauncher { get; init; }
    public Func<DateTimeOffset>? Clock { get; init; }
    public TimeSpan LeaseInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan StatusPollInterval { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan GracefulStopTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan TaskRetentionAge { get; init; } = TimeSpan.FromHours(24);
    public int MaxRetainedTaskDirectories { get; init; } = 3;
    public Version? HelperVersionOverride { get; init; }
}

internal sealed class CaptureFailureException : Exception
{
    public CaptureFailureException(
        string code,
        string phase,
        string title,
        string message,
        string remedy,
        bool retryable,
        Dictionary<string, string>? details = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        Phase = phase;
        Title = title;
        Remedy = remedy;
        Retryable = retryable;
        Details = details ?? [];
    }

    public string Code { get; }
    public string Phase { get; }
    public string Title { get; }
    public string Remedy { get; }
    public bool Retryable { get; }
    public Dictionary<string, string> Details { get; }
}

[JsonSerializable(typeof(CaptureManifest))]
[JsonSerializable(typeof(CaptureSupport))]
[JsonSerializable(typeof(CapturePackage))]
[JsonSerializable(typeof(CaptureDatamine))]
[JsonSerializable(typeof(CaptureInstallReceipt))]
[JsonSerializable(typeof(CaptureInstalledFile))]
[JsonSerializable(typeof(CaptureActiveEngineRecord))]
[JsonSerializable(typeof(CaptureEngineStatus))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = false)]
internal sealed partial class CaptureJsonContext : JsonSerializerContext
{
}
