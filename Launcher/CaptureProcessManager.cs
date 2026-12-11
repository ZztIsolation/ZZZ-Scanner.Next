using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ZZZScannerHelper;

internal sealed class CaptureProcessManager : IDisposable
{
    private const string CaptureDataRootEnvironmentVariable = "ZZZ_CAPTURE_DATA_ROOT";
    private const string ActiveEngineRecordFileName = "active-engine.json";
    private const string LeaseFileName = "lease";
    private const string CancelFileName = "cancel";
    private const string StatusFileName = "status.json";
    private const int DownloadMaxAttempts = 5;
    private const int DownloadProgressIntervalMs = 300;
    private const long DiskSafetyMargin = 100L * 1024 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly CaptureManagerOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly Func<Uri> _resolveManifestUrl;
    private readonly Func<CaptureSystemInfo> _systemInfoProvider;
    private readonly ICaptureProcessLauncher _processLauncher;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Version _helperVersion;
    private readonly SemaphoreSlim _ensureGate = new(1, 1);
    private readonly SemaphoreSlim _taskGate = new(1, 1);
    private readonly object _stateLock = new();

    private CaptureManifest? _manifest;
    private string? _installedVersion;
    private string? _installedSupportedGameVersion;
    private string? _installedEntryPath;
    private string? _installedDataminePath;
    private string? _installedNapPath;
    private CaptureTaskState? _activeTask;
    private CaptureTaskSession? _activeSession;
    private LingeringCaptureEngine? _lingeringEngine;
    private CaptureSnapshotEvent? _latestSnapshot;
    private bool _disposed;

    public CaptureProcessManager(CaptureManagerOptions? options = null)
    {
        _options = options ?? new CaptureManagerOptions();
        DataRoot = Path.GetFullPath(_options.CaptureRoot ?? DefaultCaptureDataRoot());
        CaptureRoot = Path.Combine(DataRoot, "capture");
        DownloadsRoot = Path.Combine(CaptureRoot, ".downloads");
        DatamineRoot = Path.Combine(CaptureRoot, ".datamine");
        NapRoot = Path.Combine(CaptureRoot, ".nap");
        TasksRoot = Path.Combine(DataRoot, "capture-tasks");

        if (_options.HttpClient is not null)
        {
            _http = _options.HttpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _http = HelperSecurity.CreateTrustedHttpClient();
            _ownsHttpClient = true;
        }

        _resolveManifestUrl = _options.ResolveManifestUrl
            ?? (() => throw new InvalidOperationException("Capture manifest URL resolver is not configured."));
        _systemInfoProvider = _options.SystemInfoProvider ?? CaptureSecurity.GetCurrentSystemInfo;
        _processLauncher = _options.ProcessLauncher ?? new WindowsCaptureProcessLauncher();
        _clock = _options.Clock ?? (() => DateTimeOffset.UtcNow);
        _helperVersion = _options.HelperVersionOverride ?? Version.Parse(Program.HelperVersion);

        LoadActiveEngineRecord();
    }

    public string DataRoot { get; }
    public string CaptureRoot { get; }
    public string DownloadsRoot { get; }
    public string DatamineRoot { get; }
    public string NapRoot { get; }
    public string TasksRoot { get; }

    public Func<CaptureStatusEvent, CancellationToken, Task>? OnStatus { get; set; }
    public Func<CaptureSnapshotEvent, CancellationToken, Task>? OnSnapshot { get; set; }
    public Func<CaptureErrorMessage, CancellationToken, Task>? OnError { get; set; }

    public bool IsCaptureActive
    {
        get
        {
            lock (_stateLock)
            {
                return _activeSession is not null || CapturePhases.IsActive(_activeTask?.Phase);
            }
        }
    }

    public static string DefaultCaptureDataRoot()
    {
        var configured = Environment.GetEnvironmentVariable(CaptureDataRootEnvironmentVariable);
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZZZ-Scanner")
            : configured;
    }

    public CaptureState CurrentState()
    {
        CaptureManifest? manifest;
        string? installedVersion;
        string? installedGameVersion;
        string? installedEntryPath;
        CaptureTaskState? activeTask;

        lock (_stateLock)
        {
            manifest = _manifest;
            installedVersion = _installedVersion;
            installedGameVersion = _installedSupportedGameVersion;
            installedEntryPath = _installedEntryPath;
            activeTask = CloneTaskState(_activeTask);
        }

        var systemInfo = _systemInfoProvider();
        var support = CaptureSecurity.EvaluateSystemSupport(systemInfo, manifest?.Support);
        var hasInstalledEntry = !string.IsNullOrWhiteSpace(installedEntryPath) && File.Exists(installedEntryPath);

        return new CaptureState
        {
            Supported = support.Supported,
            UnsupportedReason = support.UnsupportedReason,
            WindowsBuild = systemInfo.IsWindows ? systemInfo.WindowsBuild : null,
            InstalledVersion = hasInstalledEntry ? installedVersion : null,
            SupportedGameVersion = !string.IsNullOrWhiteSpace(manifest?.SupportedGameVersion)
                ? manifest.SupportedGameVersion
                : installedGameVersion,
            ManifestStatus = manifest?.Status,
            ManifestMessage = manifest?.StatusMessage ?? "",
            ActiveTask = activeTask,
        };
    }

    public CaptureStatusResultResponse GetStatusResult(string requestId)
    {
        CaptureSnapshotEvent? latest;
        lock (_stateLock)
        {
            latest = _latestSnapshot;
        }

        return new CaptureStatusResultResponse
        {
            RequestId = requestId,
            Capture = CurrentState(),
            LatestSnapshot = latest,
        };
    }

    public async Task<CaptureReadyResponse> EnsureCaptureAsync(
        string requestId,
        bool forceRepair,
        Func<CaptureEnsureProgress, CancellationToken, Task> report,
        CancellationToken token)
    {
        await _ensureGate.WaitAsync(token);
        try
        {
            var baseSupport = CaptureSecurity.EvaluateSystemSupport(_systemInfoProvider());
            if (!baseSupport.Supported)
            {
                return BuildReadyResponse(requestId, ready: false);
            }

            await report(new CaptureEnsureProgress
            {
                RequestId = requestId,
                Stage = "manifest",
                Message = "正在获取抓包引擎版本清单...",
            }, token);

            var manifestUrl = _resolveManifestUrl();
            CaptureManifest manifest;
            try
            {
                HelperSecurity.EnsureTrustedDownloadUri(manifestUrl, "capture manifest");
                manifest = await DownloadManifestAsync(manifestUrl, token)
                    ?? throw new InvalidDataException("Capture manifest is empty.");
                CaptureSecurity.ValidateManifest(manifest, manifestUrl, _helperVersion);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not CaptureFailureException)
            {
                if (ex is InvalidOperationException
                    && ex.Message.Contains("requires helper", StringComparison.OrdinalIgnoreCase))
                {
                    throw new CaptureFailureException(
                        "helper_update_required",
                        "manifest",
                        "需要更新扫描助手",
                        ex.Message,
                        "请先更新 Helper 到最新版本后再使用抓包功能。",
                        retryable: false,
                        innerException: ex);
                }

                throw new CaptureFailureException(
                    ex is HttpRequestException ? "capture_manifest_unreachable" : "capture_manifest_invalid",
                    "manifest",
                    ex is HttpRequestException ? "无法获取抓包引擎版本信息" : "抓包引擎版本信息无效",
                    ex.Message,
                    ex is HttpRequestException ? "请检查网络后重试。" : "请更新 Helper；如果问题持续，请打开日志。",
                    retryable: true,
                    innerException: ex);
            }

            lock (_stateLock)
            {
                _manifest = manifest;
            }

            var manifestSupport = CaptureSecurity.EvaluateSystemSupport(_systemInfoProvider(), manifest.Support);
            if (!manifestSupport.Supported)
            {
                return BuildReadyResponse(requestId, ready: false);
            }

            if (!string.Equals(manifest.Status, CaptureManifestStatuses.Ready, StringComparison.Ordinal))
            {
                return BuildReadyResponse(requestId, ready: false);
            }

            var package = manifest.Package
                ?? throw new CaptureFailureException(
                    "capture_manifest_invalid",
                    "manifest",
                    "抓包引擎清单缺少安装包信息",
                    "Capture manifest status is ready but package is missing.",
                    "请稍后重试或检查服务端抓包清单配置。",
                    retryable: true);

            EnsureWritableDirectory(CaptureRoot);
            EnsureWritableDirectory(DownloadsRoot);

            var installDir = HelperSecurity.ResolvePathWithinRoot(CaptureRoot, manifest.EngineVersion);
            var entryPath = HelperSecurity.ResolvePathWithinRoot(installDir, package.Entry);
            var packagePath = HelperSecurity.ResolvePathWithinRoot(
                DownloadsRoot,
                $"capture-{manifest.EngineVersion}-{package.Id}.zip");

            if (forceRepair)
            {
                if (IsCaptureActive)
                {
                    throw CreateCaptureBusyException("当前抓包任务正在运行，无法修复抓包引擎。");
                }

                ThrowIfLingeringEngineActive();

                SafeDeleteFile(packagePath);
                SafeDeleteFile(packagePath + ".download");
                SafeDeleteDirectory(installDir);
            }

            if (!forceRepair && File.Exists(entryPath))
            {
                var engineVerified = false;
                try
                {
                    await CaptureSecurity.VerifyInstalledEngineAsync(installDir, package, manifest.EngineVersion, token);
                    engineVerified = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await report(new CaptureEnsureProgress
                    {
                        RequestId = requestId,
                        Stage = "repair",
                        Message = $"抓包引擎完整性校验失败，正在自动修复：{ex.Message}",
                        EngineVersion = manifest.EngineVersion,
                        PackageId = package.Id,
                    }, token);
                }

                if (engineVerified)
                {
                    var expectedDataminePath = GetExpectedDataminePath(manifest.Datamine);
                    var expectedNapPath = GetExpectedNapPath(manifest.Nap);
                    var datamineReady = await IsInstalledDatamineValidAsync(manifest.Datamine, expectedDataminePath, token);
                    var napReady = await IsInstalledNapValidAsync(manifest.Nap, expectedNapPath, token);
                    var needsUpdate = !datamineReady
                        || !napReady
                        || !IsActiveEngineRecordCurrent(manifest, entryPath, expectedDataminePath, expectedNapPath);

                    if (needsUpdate)
                    {
                        if (IsCaptureActive)
                        {
                            throw CreateCaptureBusyException("当前抓包任务正在运行，无法更新抓包协议数据。");
                        }

                        ThrowIfLingeringEngineActive();
                        var dataminePath = await EnsureDatamineAsync(manifestUrl, manifest.Datamine, requestId, forceRepair: false, report, token);
                        var napPath = await EnsureNapAsync(manifestUrl, manifest.Nap, requestId, forceRepair: false, report, token);
                        CommitInstalledEngine(manifest, package, entryPath, dataminePath, napPath);
                    }

                    await report(new CaptureEnsureProgress
                    {
                        RequestId = requestId,
                        Stage = "ready",
                        Message = "抓包引擎已是最新版本。",
                        EngineVersion = manifest.EngineVersion,
                        PackageId = package.Id,
                        TotalBytes = package.Size,
                        BytesDownloaded = package.Size,
                        Percent = 100,
                    }, token);
                    return BuildReadyResponse(requestId, ready: true);
                }
            }

            if (IsCaptureActive)
            {
                throw CreateCaptureBusyException("当前抓包任务正在运行，无法更新或安装抓包引擎。");
            }

            ThrowIfLingeringEngineActive();

            var packageReady = false;
            if (File.Exists(packagePath))
            {
                try
                {
                    VerifyExpectedSize(packagePath, package.Size, "Capture package");
                    await CaptureSecurity.VerifyFileSha256Async(packagePath, package.Sha256, "Capture package checksum mismatch.", token);
                    packageReady = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    SafeDeleteFile(packagePath);
                    await report(new CaptureEnsureProgress
                    {
                        RequestId = requestId,
                        Stage = "download",
                        Message = $"本地抓包引擎安装包校验失败，正在重新下载：{ex.Message}",
                        EngineVersion = manifest.EngineVersion,
                        PackageId = package.Id,
                        TotalBytes = package.Size,
                    }, token);
                }
            }

            if (!packageReady)
            {
                EnsureDiskSpace(checked(package.Size + package.ExpandedSize + DiskSafetyMargin), DownloadsRoot);
                await report(new CaptureEnsureProgress
                {
                    RequestId = requestId,
                    Stage = "download",
                    Message = "正在下载抓包引擎...",
                    EngineVersion = manifest.EngineVersion,
                    PackageId = package.Id,
                    TotalBytes = package.Size,
                }, token);
                await DownloadAndVerifyArtifactAsync(
                    manifestUrl,
                    package.PackageUrls,
                    packagePath,
                    package.Size,
                    package.Sha256,
                    manifest.EngineVersion,
                    package.Id,
                    "capture package",
                    "正在下载抓包引擎...",
                    "抓包引擎下载完成。",
                    requestId,
                    report,
                    token,
                    corruptionCode: "capture_package_corrupt",
                    corruptionTitle: "抓包引擎安装包校验失败");
            }

            await report(new CaptureEnsureProgress
            {
                RequestId = requestId,
                Stage = "checksum",
                Message = "正在校验抓包引擎文件...",
                EngineVersion = manifest.EngineVersion,
                PackageId = package.Id,
                TotalBytes = package.Size,
            }, token);

            try
            {
                VerifyExpectedSize(packagePath, package.Size, "Capture package");
                await CaptureSecurity.VerifyFileSha256Async(packagePath, package.Sha256, "Capture package checksum mismatch.", token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                SafeDeleteFile(packagePath);
                throw new CaptureFailureException(
                    "capture_package_corrupt",
                    "checksum",
                    "抓包引擎安装包校验失败",
                    ex.Message,
                    "请重试下载；Helper 会自动清除损坏缓存后重新安装。",
                    retryable: true,
                    new Dictionary<string, string> { ["packageId"] = package.Id },
                    ex);
            }

            var tempDir = HelperSecurity.ResolvePathWithinRoot(CaptureRoot, manifest.EngineVersion + ".tmp");
            SafeDeleteDirectory(tempDir);
            Directory.CreateDirectory(tempDir);

            await report(new CaptureEnsureProgress
            {
                RequestId = requestId,
                Stage = "extract",
                Message = "正在安装抓包引擎...",
                EngineVersion = manifest.EngineVersion,
                PackageId = package.Id,
                TotalBytes = package.Size,
            }, token);

            try
            {
                var extractedFiles = await CaptureSecurity.ExtractZipSafeAsync(
                    packagePath,
                    tempDir,
                    package.Entry,
                    package.ExpandedSize,
                    token);
                var receipt = new CaptureInstallReceipt
                {
                    EngineVersion = manifest.EngineVersion,
                    PackageId = package.Id,
                    PackageSha256 = package.Sha256.ToLowerInvariant(),
                    Entry = package.Entry,
                    Files = extractedFiles,
                };
                var receiptPath = HelperSecurity.ResolvePathWithinRoot(tempDir, CaptureSecurity.InstallReceiptFileName);
                await WriteAtomicTextAsync(
                    receiptPath,
                    JsonSerializer.Serialize(receipt, CaptureJsonContext.Default.CaptureInstallReceipt),
                    token);
                await CaptureSecurity.VerifyInstalledEngineAsync(tempDir, package, manifest.EngineVersion, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not CaptureFailureException)
            {
                SafeDeleteDirectory(tempDir);
                throw new CaptureFailureException(
                    ex is InvalidDataException ? "capture_package_corrupt" : "capture_install_failed",
                    "install",
                    ex is InvalidDataException ? "抓包引擎安装包内容损坏或存在不安全路径" : "抓包引擎安装失败",
                    ex.Message,
                    "请选择重新下载并修复；Helper 会清除临时文件后重新安装。",
                    retryable: true,
                    new Dictionary<string, string> { ["packageId"] = package.Id },
                    ex);
            }

            SafeDeleteDirectory(installDir);
            Directory.Move(tempDir, installDir);
            SafeDeleteFile(packagePath);

            var installedDataminePath = await EnsureDatamineAsync(manifestUrl, manifest.Datamine, requestId, forceRepair, report, token);
            var installedNapPath = await EnsureNapAsync(manifestUrl, manifest.Nap, requestId, forceRepair, report, token);
            CommitInstalledEngine(manifest, package, entryPath, installedDataminePath, installedNapPath);
            PruneInactiveEngineVersions(manifest.EngineVersion);

            await report(new CaptureEnsureProgress
            {
                RequestId = requestId,
                Stage = "ready",
                Message = "抓包引擎准备完成。",
                EngineVersion = manifest.EngineVersion,
                PackageId = package.Id,
                TotalBytes = package.Size,
                BytesDownloaded = package.Size,
                Percent = 100,
            }, token);

            return BuildReadyResponse(requestId, ready: true);
        }
        finally
        {
            _ensureGate.Release();
        }
    }

    public async Task<CaptureStartedResponse> StartCaptureAsync(
        string requestId,
        string? mode,
        string? region,
        Func<bool> isOcrScanActive,
        CancellationToken token,
        Func<CaptureStartedResponse, CancellationToken, Task>? onStarted = null)
    {
        if (!CaptureModes.TryNormalize(mode, out var normalizedMode))
        {
            throw new CaptureFailureException(
                "invalid_capture_options",
                "capture",
                "抓包模式参数无效",
                $"不支持的抓包模式：{mode}。仅支持 once 或 live。",
                "请使用 once（单次抓包）或 live（实时监听）模式。",
                retryable: false);
        }

        if (!CaptureRegions.TryNormalize(region, out var normalizedRegion))
        {
            throw new CaptureFailureException(
                "invalid_capture_options",
                "capture",
                "游戏区服参数无效",
                $"不支持的游戏区服：{region}。仅支持 auto / CN / Asia / America / Europe / TW。",
                "请选择正确的区服或使用 auto 自动识别。",
                retryable: false);
        }

        await _taskGate.WaitAsync(token);
        try
        {
            CaptureManifest? manifest;
            string? installedVersion;
            string? executablePath;
            string? dataminePath;
            string? napPath;
            bool captureActive;
            LingeringCaptureEngine? lingering;

            lock (_stateLock)
            {
                manifest = _manifest;
                installedVersion = _installedVersion;
                executablePath = _installedEntryPath;
                dataminePath = _installedDataminePath;
                napPath = _installedNapPath;
                captureActive = _activeSession is not null || CapturePhases.IsActive(_activeTask?.Phase);
                lingering = PruneAndGetLingeringEngineLocked();
            }

            var support = CaptureSecurity.EvaluateSystemSupport(_systemInfoProvider(), manifest?.Support);
            if (!support.Supported)
            {
                throw new CaptureFailureException(
                    support.UnsupportedCode ?? "unsupported_os",
                    "preflight",
                    "当前系统不支持原生抓包",
                    support.UnsupportedReason ?? CaptureSecurity.UnsupportedWindowsBuildReason,
                    "请使用屏幕扫描（OCR）。",
                    retryable: false);
            }

            if (isOcrScanActive())
            {
                throw new CaptureFailureException(
                    "scanner_busy",
                    "capture",
                    "OCR 扫描正在进行",
                    "当前已有屏幕扫描（OCR）任务正在运行，无法同时启动抓包。",
                    "请先停止或等待当前 OCR 扫描完成，再启动抓包。",
                    retryable: true);
            }

            if (captureActive)
            {
                throw CreateCaptureBusyException("当前已有抓包任务正在进行，请勿重复启动。");
            }

            if (lingering is not null)
            {
                throw CreateLingeringEngineException(lingering);
            }

            if (manifest is null)
            {
                throw new CaptureFailureException(
                    "capture_not_ready",
                    "prepare",
                    "抓包引擎尚未准备",
                    "请先检查并准备抓包引擎（ensure_capture），再启动抓包。",
                    "请重新连接并执行抓包准备后重试。",
                    retryable: true);
            }

            if (!string.Equals(manifest.Status, CaptureManifestStatuses.Ready, StringComparison.Ordinal))
            {
                var statusMsg = string.IsNullOrWhiteSpace(manifest.StatusMessage)
                    ? $"当前抓包引擎状态为 {manifest.Status}，暂不可启动抓包。"
                    : manifest.StatusMessage;
                throw new CaptureFailureException(
                    "capture_manifest_not_ready",
                    "prepare",
                    "抓包引擎暂不可用",
                    statusMsg,
                    "请稍后重试或改用屏幕扫描（OCR）。",
                    retryable: string.Equals(manifest.Status, CaptureManifestStatuses.Updating, StringComparison.Ordinal),
                    new Dictionary<string, string>
                    {
                        ["manifestStatus"] = manifest.Status,
                    });
            }

            if (string.IsNullOrWhiteSpace(executablePath)
                || !File.Exists(executablePath)
                || !string.Equals(installedVersion, manifest.EngineVersion, StringComparison.Ordinal))
            {
                throw new CaptureFailureException(
                    "capture_not_installed",
                    "prepare",
                    "抓包引擎尚未安装",
                    "本地未安装与当前清单匹配的抓包引擎，请先准备抓包引擎。",
                    "请重新执行 ensure_capture 安装或修复抓包引擎。",
                    retryable: true);
            }

            if (manifest.Datamine is not null && (string.IsNullOrWhiteSpace(dataminePath) || !File.Exists(dataminePath)))
            {
                throw new CaptureFailureException(
                    "capture_not_installed",
                    "prepare",
                    "抓包协议数据文件缺失",
                    "抓包引擎所需的 datamine 文件缺失，请重新准备抓包引擎。",
                    "请重新执行 ensure_capture 修复抓包引擎。",
                    retryable: true);
            }

            if (manifest.Nap is not null && (string.IsNullOrWhiteSpace(napPath) || !File.Exists(napPath)))
            {
                throw new CaptureFailureException(
                    "capture_not_installed",
                    "prepare",
                    "抓包协议混淆表缺失",
                    "抓包引擎所需的 nap.json 文件缺失，请重新准备抓包引擎。",
                    "请重新执行 ensure_capture 修复抓包引擎。",
                    retryable: true);
            }

            EnsureWritableDirectory(TasksRoot);
            var taskId = Guid.NewGuid().ToString("D");
            var taskDir = HelperSecurity.ResolvePathWithinRoot(TasksRoot, taskId);
            Directory.CreateDirectory(taskDir);
            PruneTaskDirectories(excludeTaskId: taskId);

            var leasePath = HelperSecurity.ResolvePathWithinRoot(taskDir, LeaseFileName);
            await WriteAtomicTextAsync(leasePath, taskId, token);

            var activeDataminePath = manifest.Datamine is not null ? dataminePath : null;
            var activeNapPath = manifest.Nap is not null ? napPath : null;
            var activePorts = manifest.Ports is { Count: > 0 } ? manifest.Ports : null;
            var arguments = CaptureSecurity.BuildEngineArguments(
                taskDir,
                taskId,
                normalizedRegion,
                normalizedMode,
                activeDataminePath,
                activeNapPath,
                activePorts);
            var launchRequest = new CaptureProcessLaunchRequest(
                ExecutablePath: executablePath,
                Arguments: arguments,
                WorkingDirectory: Path.GetDirectoryName(executablePath) ?? CaptureRoot,
                TaskDirectory: taskDir,
                TaskId: taskId,
                Mode: normalizedMode,
                Region: normalizedRegion,
                DataminePath: activeDataminePath,
                UseShellExecute: true,
                Verb: "runas",
                NapPath: activeNapPath,
                Ports: activePorts);

            ICaptureProcessHandle processHandle;
            try
            {
                processHandle = _processLauncher.Start(launchRequest);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                SafeDeleteFile(leasePath);
                throw new CaptureFailureException(
                    "uac_rejected",
                    "launch",
                    "已取消管理员授权",
                    "你取消了 Windows 管理员权限授权，抓包引擎未启动，本地库存未发生变化。",
                    "抓包模式需要 Windows 管理员权限以启用原生 pktmon，请重新启动抓包并在 UAC 弹窗中点击“是”；也可改用屏幕扫描（OCR）。",
                    retryable: true,
                    innerException: ex);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode is 225 or 5 or 1260)
            {
                SafeDeleteFile(leasePath);
                throw new CaptureFailureException(
                    "capture_engine_blocked_by_av",
                    "launch",
                    "抓包程序可能被安全软件拦截",
                    $"系统拒绝运行抓包引擎（Win32 错误 {ex.NativeErrorCode}），通常是 Windows Defender、360 或火绒误拦截了未签名的提权抓包程序。",
                    "请检查安全软件拦截记录并将抓包引擎目录加入白名单后重试；如不想调整安全设置，可直接改用无需管理员权限的屏幕扫描（OCR）。",
                    retryable: true,
                    new Dictionary<string, string>
                    {
                        ["win32ErrorCode"] = ex.NativeErrorCode.ToString(),
                    },
                    innerException: ex);
            }
            catch (Exception ex) when (ex is not CaptureFailureException)
            {
                SafeDeleteFile(leasePath);
                throw new CaptureFailureException(
                    "capture_engine_start_failed",
                    "launch",
                    "无法启动抓包引擎",
                    ex.Message,
                    "请尝试修复抓包引擎后重试；如果问题持续，请打开日志目录。",
                    retryable: true,
                    innerException: ex);
            }

            var startedAt = _clock();
            var taskState = new CaptureTaskState
            {
                TaskId = taskId,
                Mode = normalizedMode,
                Region = normalizedRegion,
                Phase = CapturePhases.Preparing,
                Message = "正在启动抓包引擎...",
                Seq = 0,
                SnapshotSeq = 0,
                StartedAt = startedAt,
                UpdatedAt = startedAt,
            };

            var session = new CaptureTaskSession(taskId, taskDir, normalizedMode, normalizedRegion, startedAt, processHandle);
            lock (_stateLock)
            {
                _latestSnapshot = null;
                _activeTask = taskState;
                _activeSession = session;
            }

            HelperLog.Write($"CAPTURE_ENGINE_STARTED taskId={taskId} pid={processHandle.ProcessId?.ToString() ?? "unknown"} mode={normalizedMode} region={normalizedRegion}");

            var startedResponse = new CaptureStartedResponse
            {
                RequestId = requestId,
                TaskId = taskId,
                Mode = normalizedMode,
                Region = normalizedRegion,
                StartedAt = startedAt,
            };

            session.LeaseTask = Task.Run(() => RunLeaseLoopAsync(session), CancellationToken.None);
            if (onStarted is not null)
            {
                try
                {
                    await onStarted(startedResponse, token);
                }
                catch (OperationCanceledException)
                {
                    await StopSessionInternalAsync(session, "start_cancelled", CancellationToken.None);
                    throw;
                }
                catch (Exception ex)
                {
                    HelperLog.Write($"CAPTURE_STARTED_SEND_FAILED taskId={taskId} error={ex.Message}");
                }
            }

            session.MonitorTask = Task.Run(() => RunMonitorLoopAsync(session), CancellationToken.None);
            return startedResponse;
        }
        finally
        {
            _taskGate.Release();
        }
    }

    public async Task<CaptureStoppedResponse> StopCaptureAsync(
        string requestId,
        string? requestedTaskId = null,
        string reason = "user_requested",
        CancellationToken token = default)
    {
        await _taskGate.WaitAsync(token);
        try
        {
            CaptureTaskSession? session;
            lock (_stateLock)
            {
                session = _activeSession;
            }

            if (session is null)
            {
                return new CaptureStoppedResponse
                {
                    RequestId = requestId,
                    TaskId = requestedTaskId ?? "",
                    Reason = "not_running",
                };
            }

            if (!string.IsNullOrWhiteSpace(requestedTaskId)
                && !string.Equals(requestedTaskId, session.TaskId, StringComparison.Ordinal))
            {
                return new CaptureStoppedResponse
                {
                    RequestId = requestId,
                    TaskId = requestedTaskId,
                    Reason = "task_not_found",
                };
            }

            await StopSessionInternalAsync(session, reason, token);
            return new CaptureStoppedResponse
            {
                RequestId = requestId,
                TaskId = session.TaskId,
                Reason = reason,
            };
        }
        finally
        {
            _taskGate.Release();
        }
    }

    public async Task ShutdownAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await StopCaptureAsync("", requestedTaskId: null, reason: "helper_shutdown", CancellationToken.None);
        }
        catch (Exception ex)
        {
            HelperLog.Write($"CAPTURE_SHUTDOWN_FAILED error={ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            StopCaptureAsync("", requestedTaskId: null, reason: "helper_shutdown", CancellationToken.None)
                .Wait(TimeSpan.FromSeconds(8));
        }
        catch
        {
        }

        _disposed = true;
        lock (_stateLock)
        {
            _lingeringEngine?.Dispose();
            _lingeringEngine = null;
        }
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }

        _ensureGate.Dispose();
        _taskGate.Dispose();
    }

    private async Task StopSessionInternalAsync(CaptureTaskSession session, string reason, CancellationToken token)
    {
        session.MarkStopRequested();
        if (!session.TryClaimCleanup(CaptureTaskSession.CleanupOwnerStop))
        {
            // Monitor loop already claimed shutdown/disposal ownership; simply wait for it to finish.
            try { await session.MonitorTask; } catch { }
            try { await session.LeaseTask; } catch { }
            return;
        }

        var cancelPath = HelperSecurity.ResolvePathWithinRoot(session.TaskDir, CancelFileName);
        try
        {
            await WriteAtomicTextAsync(cancelPath, session.TaskId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            HelperLog.Write($"CAPTURE_CANCEL_WRITE_FAILED taskId={session.TaskId} error={ex.Message}");
        }

        var processExited = false;
        try
        {
            // Wait for actual OS process exit for the full GracefulStopTimeout window
            // rather than breaking early on TerminalTcs (which fires when status.json is written,
            // milliseconds before OS teardown completes).
            processExited = await session.ProcessHandle.WaitForExitAsync(_options.GracefulStopTimeout, token);
        }
        catch (OperationCanceledException)
        {
            if (session.ProcessHandle.TryGetHasExited(out var exitedNow))
            {
                processExited = exitedNow;
            }
        }
        catch (Exception ex)
        {
            HelperLog.Write($"CAPTURE_GRACEFUL_WAIT_FAILED taskId={session.TaskId} error={ex.Message}");
        }

        session.CancelLeaseSafe();
        session.CancelPollSafe();

        try { await session.LeaseTask; } catch { }
        try { await session.MonitorTask; } catch { }

        if (!processExited && session.ProcessHandle.TryGetHasExited(out var exitedAfterLoops))
        {
            processExited = exitedAfterLoops;
        }

        LingeringCaptureEngine? trackedLingering = null;
        if (!processExited)
        {
            var detached = session.DetachProcessHandle();
            if (detached is not null)
            {
                trackedLingering = new LingeringCaptureEngine(session.TaskId, detached, _clock());
                HelperLog.Write($"CAPTURE_ENGINE_STOP_LINGERING taskId={session.TaskId} pid={detached.ProcessId?.ToString() ?? "unknown"} reason={reason}");
            }
        }

        lock (_stateLock)
        {
            if (ReferenceEquals(_activeSession, session))
            {
                _activeSession = null;
                _activeTask = null;
            }

            if (trackedLingering is not null)
            {
                _lingeringEngine?.Dispose();
                _lingeringEngine = trackedLingering;
            }
        }

        session.Dispose();
        if (trackedLingering is not null)
        {
            _ = MonitorLingeringEngineExitAsync(trackedLingering);
        }

        HelperLog.Write($"CAPTURE_ENGINE_STOPPED taskId={session.TaskId} reason={reason} lingering={trackedLingering is not null}");
    }

    private async Task MonitorLingeringEngineExitAsync(LingeringCaptureEngine lingering)
    {
        var maxWait = TimeSpan.FromSeconds(20);
        try
        {
            var exitedFromWait = await lingering.ProcessHandle.WaitForExitAsync(maxWait, CancellationToken.None);
            if (!exitedFromWait && !lingering.ProcessHandle.TryGetHasExited(out _))
            {
                // If WaitForExitAsync returned early (e.g. Win32Exception) and we cannot query
                // process status, wait out the remainder of the 20s lease expiry window so
                // _lingeringEngine is cleared consistently with PruneAndGetLingeringEngineLocked.
                var remaining = maxWait - (_clock() - lingering.StoppedAt);
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining, CancellationToken.None);
                }
            }
        }
        catch
        {
        }
        finally
        {
            var shouldClear = false;
            lock (_stateLock)
            {
                if (ReferenceEquals(_lingeringEngine, lingering))
                {
                    var canQuery = lingering.ProcessHandle.TryGetHasExited(out var exited);
                    if ((canQuery && exited)
                        || (!canQuery && _clock() - lingering.StoppedAt >= maxWait))
                    {
                        _lingeringEngine = null;
                        shouldClear = true;
                    }
                }
            }

            if (shouldClear)
            {
                lingering.Dispose();
                HelperLog.Write($"CAPTURE_ENGINE_LINGERING_CLEARED taskId={lingering.TaskId}");
            }
        }
    }

    private async Task RunLeaseLoopAsync(CaptureTaskSession session)
    {
        var leasePath = HelperSecurity.ResolvePathWithinRoot(session.TaskDir, LeaseFileName);
        var interval = _options.LeaseInterval > TimeSpan.Zero ? _options.LeaseInterval : TimeSpan.FromMilliseconds(500);
        while (!session.LeaseCts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, session.LeaseCts.Token);
                if (session.LeaseCts.IsCancellationRequested)
                {
                    break;
                }

                await WriteAtomicTextAsync(leasePath, session.TaskId, session.LeaseCts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                HelperLog.Write($"CAPTURE_LEASE_RENEW_FAILED taskId={session.TaskId} error={ex.Message}");
            }
        }
    }

    private async Task RunMonitorLoopAsync(CaptureTaskSession session)
    {
        var statusPath = HelperSecurity.ResolvePathWithinRoot(session.TaskDir, StatusFileName);
        var interval = _options.StatusPollInterval > TimeSpan.Zero ? _options.StatusPollInterval : TimeSpan.FromMilliseconds(250);
        long lastSeq = 0;
        long lastSnapshotSeq = 0;
        long lastRejectedSnapshotSeq = 0;
        var reachedTerminal = false;

        try
        {
            while (!session.PollCts.IsCancellationRequested)
            {
                var pollOutcome = await PollStatusOnceAsync(
                    session,
                    statusPath,
                    lastSeq,
                    lastSnapshotSeq,
                    lastRejectedSnapshotSeq,
                    session.PollCts.Token);
                lastSeq = pollOutcome.LastSeq;
                lastSnapshotSeq = pollOutcome.LastSnapshotSeq;
                lastRejectedSnapshotSeq = pollOutcome.LastRejectedSnapshotSeq;

                if (pollOutcome.ReachedTerminal)
                {
                    reachedTerminal = true;
                    break;
                }

                if (session.ProcessHandle.TryGetHasExited(out var exited) && exited)
                {
                    var finalOutcome = await PollStatusOnceAsync(
                        session,
                        statusPath,
                        lastSeq,
                        lastSnapshotSeq,
                        lastRejectedSnapshotSeq,
                        CancellationToken.None);
                    lastSeq = finalOutcome.LastSeq;
                    lastSnapshotSeq = finalOutcome.LastSnapshotSeq;
                    lastRejectedSnapshotSeq = finalOutcome.LastRejectedSnapshotSeq;

                    if (finalOutcome.ReachedTerminal)
                    {
                        reachedTerminal = true;
                        break;
                    }

                    if (!session.StopRequested)
                    {
                        var exitCode = session.ProcessHandle.TryGetExitCode(out var code) ? code : -1;
                        var unsignedCode = unchecked((uint)exitCode);
                        var ex = new InvalidOperationException(
                            $"Capture engine exited unexpectedly with code 0x{unsignedCode:X8}.");
                        var diagnosticId = HelperLog.RecordException("capture_engine_exited", "capture", ex);
                        await EmitErrorAsync(new CaptureErrorMessage
                        {
                            TaskId = session.TaskId,
                            Code = "capture_engine_exited",
                            Phase = "capture",
                            Title = "抓包引擎意外退出",
                            Message = $"抓包过程中引擎进程已提前退出（退出码 0x{unsignedCode:X8}）。",
                            Remedy = "请重试抓包；如持续发生，请打开日志目录排查或改用屏幕扫描（OCR）。",
                            Retryable = true,
                            Actions =
                            [
                                new HelperErrorAction { Kind = "retry", Label = "重试" },
                                new HelperErrorAction { Kind = "open_logs", Label = "打开日志目录" },
                                new HelperErrorAction { Kind = "copy_diagnostics", Label = "复制诊断信息" },
                            ],
                            DiagnosticId = diagnosticId,
                            Details = new Dictionary<string, string>
                            {
                                ["exitCode"] = $"0x{unsignedCode:X8}",
                                ["taskId"] = session.TaskId,
                            },
                        }, CancellationToken.None);
                    }

                    reachedTerminal = true;
                    break;
                }

                try
                {
                    await Task.Delay(interval, session.PollCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!session.StopRequested)
            {
                await EmitErrorAsync(CaptureErrors.FromException(ex, "capture", taskId: session.TaskId), CancellationToken.None);
            }
        }
        finally
        {
            session.TerminalTcs.TrySetResult(reachedTerminal);
            session.CancelLeaseSafe();

            if (session.TryClaimCleanup(CaptureTaskSession.CleanupOwnerMonitor))
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_activeSession, session))
                    {
                        _activeSession = null;
                        _activeTask = null;
                    }
                }

                try { await session.LeaseTask; } catch { }
                session.Dispose();
            }
        }
    }

    private async Task<PollStatusOutcome> PollStatusOnceAsync(
        CaptureTaskSession session,
        string statusPath,
        long lastSeq,
        long lastSnapshotSeq,
        long lastRejectedSnapshotSeq,
        CancellationToken token)
    {
        if (!File.Exists(statusPath))
        {
            return new PollStatusOutcome(lastSeq, lastSnapshotSeq, lastRejectedSnapshotSeq, false);
        }

        byte[] rawBytes;
        try
        {
            rawBytes = await ReadSharedBytesAsync(statusPath, token);
        }
        catch (IOException)
        {
            return new PollStatusOutcome(lastSeq, lastSnapshotSeq, lastRejectedSnapshotSeq, false);
        }
        catch (UnauthorizedAccessException)
        {
            return new PollStatusOutcome(lastSeq, lastSnapshotSeq, lastRejectedSnapshotSeq, false);
        }

        if (rawBytes.Length == 0)
        {
            return new PollStatusOutcome(lastSeq, lastSnapshotSeq, lastRejectedSnapshotSeq, false);
        }

        CaptureEngineStatus? status;
        try
        {
            status = JsonSerializer.Deserialize(rawBytes, CaptureJsonContext.Default.CaptureEngineStatus);
        }
        catch (JsonException)
        {
            return new PollStatusOutcome(lastSeq, lastSnapshotSeq, lastRejectedSnapshotSeq, false);
        }

        if (status is null)
        {
            return new PollStatusOutcome(lastSeq, lastSnapshotSeq, lastRejectedSnapshotSeq, false);
        }

        if (status.ProtocolVersion != CaptureSecurity.SupportedEngineProtocolVersion)
        {
            HelperLog.Write($"CAPTURE_STATUS_REJECTED taskId={session.TaskId} reason=bad-protocol-version actual={status.ProtocolVersion}");
            return new PollStatusOutcome(lastSeq, lastSnapshotSeq, lastRejectedSnapshotSeq, false);
        }

        if (!string.Equals(status.TaskId, session.TaskId, StringComparison.Ordinal))
        {
            HelperLog.Write($"CAPTURE_STATUS_REJECTED taskId={session.TaskId} reason=task-id-mismatch actual={status.TaskId}");
            return new PollStatusOutcome(lastSeq, lastSnapshotSeq, lastRejectedSnapshotSeq, false);
        }

        if (status.Seq <= lastSeq)
        {
            if (status.Seq < lastSeq)
            {
                HelperLog.Write($"CAPTURE_STATUS_REJECTED taskId={session.TaskId} reason=seq-regression actual={status.Seq} last={lastSeq}");
            }

            return new PollStatusOutcome(lastSeq, lastSnapshotSeq, lastRejectedSnapshotSeq, false);
        }

        var phase = status.Phase?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(phase))
        {
            return new PollStatusOutcome(lastSeq, lastSnapshotSeq, lastRejectedSnapshotSeq, false);
        }

        lastSeq = status.Seq;
        var updatedAt = status.UpdatedAt ?? _clock();
        var effectiveRegion = !string.IsNullOrWhiteSpace(status.Region) ? status.Region : session.Region;
        var effectiveMode = !string.IsNullOrWhiteSpace(status.Mode) ? status.Mode : session.Mode;
        var statusMessage = !string.IsNullOrWhiteSpace(status.Message) ? status.Message : (status.Detail ?? "");

        lock (_stateLock)
        {
            if (_activeTask is not null && string.Equals(_activeTask.TaskId, session.TaskId, StringComparison.Ordinal))
            {
                _activeTask.Phase = phase;
                _activeTask.Message = statusMessage;
                _activeTask.Region = effectiveRegion;
                _activeTask.Mode = effectiveMode;
                _activeTask.Backend = !string.IsNullOrWhiteSpace(status.Backend) ? status.Backend : _activeTask.Backend;
                _activeTask.ImmediateTraffic = status.ImmediateTraffic;
                _activeTask.PacketCount = status.PacketCount;
                _activeTask.Counts = status.Counts?.Clone();
                _activeTask.Integrity = status.Integrity?.Clone();
                _activeTask.Seq = status.Seq;
                _activeTask.UpdatedAt = updatedAt;
            }
        }

        if (!session.StopRequested)
        {
            await EmitStatusAsync(new CaptureStatusEvent
            {
                TaskId = session.TaskId,
                Mode = effectiveMode,
                Region = effectiveRegion,
                Phase = phase,
                Message = statusMessage,
                Detail = status.Detail,
                Backend = status.Backend,
                ImmediateTraffic = status.ImmediateTraffic,
                PacketCount = status.PacketCount,
                Counts = status.Counts?.Clone(),
                Integrity = status.Integrity?.Clone(),
                Seq = status.Seq,
                SnapshotSeq = status.SnapshotSeq,
                UpdatedAt = updatedAt,
                Stats = status.Stats?.Clone(),
                Summary = status.Summary?.Clone(),
            }, CancellationToken.None);
        }

        if (!session.StopRequested
            && (phase == CapturePhases.Succeeded || phase == CapturePhases.Live)
            && status.SnapshotSeq > lastSnapshotSeq
            && status.SnapshotSeq != lastRejectedSnapshotSeq)
        {
            try
            {
                var verified = await ReadAndVerifySnapshotWithRetryAsync(
                    session.TaskDir,
                    status.SnapshotFile,
                    status.SnapshotSha256,
                    token);
                lastSnapshotSeq = status.SnapshotSeq;

                var snapshotEvent = new CaptureSnapshotEvent
                {
                    TaskId = session.TaskId,
                    Mode = effectiveMode,
                    Region = effectiveRegion,
                    Phase = phase,
                    Seq = status.Seq,
                    SnapshotSeq = status.SnapshotSeq,
                    SnapshotSha256 = verified.Sha256,
                    SnapshotBytes = verified.SizeBytes,
                    CapturedAt = _clock(),
                    Counts = status.Counts?.Clone(),
                    Integrity = status.Integrity?.Clone(),
                    Snapshot = verified.Snapshot,
                };

                lock (_stateLock)
                {
                    _latestSnapshot = snapshotEvent;
                    if (_activeTask is not null && string.Equals(_activeTask.TaskId, session.TaskId, StringComparison.Ordinal))
                    {
                        _activeTask.SnapshotSeq = status.SnapshotSeq;
                        _activeTask.UpdatedAt = snapshotEvent.CapturedAt;
                    }
                }

                await EmitSnapshotAsync(snapshotEvent, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastRejectedSnapshotSeq = status.SnapshotSeq;
                await EmitErrorAsync(CaptureErrors.FromException(ex, "snapshot", taskId: session.TaskId), CancellationToken.None);
                if (phase == CapturePhases.Succeeded)
                {
                    return new PollStatusOutcome(lastSeq, lastSnapshotSeq, lastRejectedSnapshotSeq, ReachedTerminal: true);
                }
            }
        }
        else if (!session.StopRequested
                 && phase == CapturePhases.Succeeded
                 && status.SnapshotSeq == 0
                 && lastSnapshotSeq == 0)
        {
            var missing = new CaptureFailureException(
                "snapshot_missing",
                "snapshot",
                "抓包完成但未生成快照",
                "抓包引擎报告已完成，但未产生任何快照数据。",
                "请重试抓包；如持续发生，请打开日志目录排查。",
                retryable: true);
            await EmitErrorAsync(CaptureErrors.FromException(missing, "snapshot", taskId: session.TaskId), CancellationToken.None);
            return new PollStatusOutcome(lastSeq, lastSnapshotSeq, lastRejectedSnapshotSeq, ReachedTerminal: true);
        }

        if ((phase == CapturePhases.Failed || phase == CapturePhases.TimedOut) && !session.StopRequested)
        {
            var engineError = BuildEngineFailureError(session.TaskId, phase, status);
            await EmitErrorAsync(engineError, CancellationToken.None);
            return new PollStatusOutcome(lastSeq, lastSnapshotSeq, lastRejectedSnapshotSeq, ReachedTerminal: true);
        }

        if (CapturePhases.IsTerminal(phase))
        {
            return new PollStatusOutcome(lastSeq, lastSnapshotSeq, lastRejectedSnapshotSeq, ReachedTerminal: true);
        }

        return new PollStatusOutcome(lastSeq, lastSnapshotSeq, lastRejectedSnapshotSeq, ReachedTerminal: false);
    }

    private static async Task<VerifiedCaptureSnapshot> ReadAndVerifySnapshotWithRetryAsync(
        string taskDir,
        string? snapshotFile,
        string? expectedSha256,
        CancellationToken token)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                return await CaptureSecurity.ReadAndVerifySnapshotAsync(taskDir, snapshotFile, expectedSha256, token);
            }
            catch (CaptureFailureException ex) when (ex.Code == "snapshot_missing" && attempt < 3)
            {
                await Task.Delay(50, token);
            }
            catch (IOException) when (attempt < 3)
            {
                await Task.Delay(50, token);
            }
        }

        return await CaptureSecurity.ReadAndVerifySnapshotAsync(taskDir, snapshotFile, expectedSha256, token);
    }

    private static CaptureErrorMessage BuildEngineFailureError(string taskId, string phase, CaptureEngineStatus status)
    {
        var isTimedOut = string.Equals(phase, CapturePhases.TimedOut, StringComparison.Ordinal);
        var defaultCode = isTimedOut ? "UNSUPPORTED_VERSION" : "capture_engine_failed";
        var code = !string.IsNullOrWhiteSpace(status.ErrorCode)
            ? status.ErrorCode
            : !string.IsNullOrWhiteSpace(status.Code)
                ? status.Code
                : defaultCode;
        var normalizedCode = code.Trim().ToUpperInvariant();
        var (title, fallbackMessage, remedy) = normalizedCode switch
        {
            "CAPTURE_TIMEOUT" => (
                "抓包等待超时",
                "监听超过 3 分钟仍未检测到游戏进入街区，已自动停止。",
                "请先点击开始抓包，再打开游戏并点击进入街区；如果开启了网易 UU / 雷神 / 奇游等加速器（进程代理模式）或 VPN/TUN，部分模式会遮蔽游戏端口流量，可临时关闭加速后重试，或直接使用屏幕扫描（OCR）。"),
            "IN_TOWN_TIMEOUT" => (
                "未检测到重新登录",
                "检测到游戏一直在街区内，等待期间未退回登录页重新进入，已自动停止。",
                "请点击重试抓包，并在游戏内按 ESC 菜单 → 返回登录页 → 重新点击进入游戏。"),
            "UNSUPPORTED_VERSION" => (
                "当前游戏版本暂未适配抓包",
                "已检测到游戏登录流量，但未能解析出背包数据，可能是游戏刚更新了版本。",
                "请等待适配更新，期间可直接切换到屏幕扫描（OCR）。"),
            "PKTMON_BUSY" => (
                "系统网络监听正被占用",
                "另一个抓包工具或上次未正常退出的进程正在占用系统监听通道。",
                "请先关闭其他抓包工具或重启本机助手后再试；也可以直接使用屏幕扫描（OCR）。"),
            "PERMISSION_DENIED" => (
                "缺少管理员权限",
                "未能获得读取本机网络数据所需的管理员权限。",
                "请在系统弹出的授权窗口中点「是」，或改用屏幕扫描（OCR）。"),
            "SEED_NOT_FOUND" => (
                "未检测到登录数据",
                "已监听到游戏网络通信，但未能识别到登录时的初始数据。",
                "请退回游戏登录页重新点击进入游戏，或重启游戏客户端后再试。"),
            "LEASE_EXPIRED" => (
                "抓包已自动停止",
                "后台监听已超过有效时间，系统已自动停止并释放监听。",
                "如需继续读取，请重新点击开始抓包。"),
            _ when isTimedOut => (
                "抓包等待超时",
                "抓包等待超时，请确认已重新登录游戏或等待新版本协议适配。",
                "请重试抓包；如果问题持续，请打开日志目录排查或改用屏幕扫描（OCR）。"),
            _ => (
                "抓包读取失败",
                "抓包程序未能成功读取游戏数据。",
                "请重试抓包；如果问题持续，请打开日志目录排查或改用屏幕扫描（OCR）。"),
        };
        var rawCandidate = !string.IsNullOrWhiteSpace(status.ErrorMessage)
            ? status.ErrorMessage
            : !string.IsNullOrWhiteSpace(status.Detail)
                ? status.Detail
                : !string.IsNullOrWhiteSpace(status.Message)
                    ? status.Message
                    : "";
        var message = ContainsChinese(rawCandidate) ? rawCandidate : fallbackMessage;
        var retryable = true;

        if (status.Error is JsonElement errorElement)
        {
            if (errorElement.ValueKind == JsonValueKind.String)
            {
                var text = errorElement.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    message = text;
                }
            }
            else if (errorElement.ValueKind == JsonValueKind.Object)
            {
                if (errorElement.TryGetProperty("code", out var codeProp) && codeProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(codeProp.GetString()))
                {
                    code = codeProp.GetString()!;
                }

                if (errorElement.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(titleProp.GetString()))
                {
                    title = titleProp.GetString()!;
                }

                if (errorElement.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(msgProp.GetString()))
                {
                    message = msgProp.GetString()!;
                }

                if (errorElement.TryGetProperty("remedy", out var remedyProp) && remedyProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(remedyProp.GetString()))
                {
                    remedy = remedyProp.GetString()!;
                }

                if (errorElement.TryGetProperty("retryable", out var retryProp) && retryProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    retryable = retryProp.GetBoolean();
                }
            }
        }

        var diagnosticId = HelperLog.RecordException(code, "capture", new InvalidOperationException(string.IsNullOrWhiteSpace(rawCandidate) ? message : rawCandidate));
        var actions = new List<HelperErrorAction>();
        if (normalizedCode == "UNSUPPORTED_VERSION")
        {
            actions.Add(new HelperErrorAction { Kind = "switch_to_ocr", Label = "切换到屏幕扫描（OCR）" });
            if (retryable)
            {
                actions.Add(new HelperErrorAction { Kind = "retry", Label = "重试抓包" });
            }
        }
        else
        {
            if (retryable)
            {
                actions.Add(new HelperErrorAction { Kind = "retry", Label = "重试抓包" });
            }

            if (normalizedCode is "CAPTURE_TIMEOUT" or "IN_TOWN_TIMEOUT" or "PKTMON_BUSY" or "PERMISSION_DENIED" or "SEED_NOT_FOUND")
            {
                actions.Add(new HelperErrorAction { Kind = "switch_to_ocr", Label = "切换到屏幕扫描（OCR）" });
            }
        }

        actions.Add(new HelperErrorAction { Kind = "open_logs", Label = "打开日志目录" });
        actions.Add(new HelperErrorAction { Kind = "copy_diagnostics", Label = "复制诊断信息" });

        var details = new Dictionary<string, string> { ["taskId"] = taskId };
        if (!string.IsNullOrWhiteSpace(rawCandidate) && !string.Equals(rawCandidate, message, StringComparison.Ordinal))
        {
            details["rawMessage"] = rawCandidate;
        }

        return new CaptureErrorMessage
        {
            TaskId = taskId,
            Code = code,
            Phase = "capture",
            Title = title,
            Message = message,
            Remedy = remedy,
            Retryable = retryable,
            Actions = actions,
            DiagnosticId = diagnosticId,
            Details = details,
        };
    }

    private static bool ContainsChinese(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var ch in text)
        {
            if (ch is >= '\u3400' and <= '\u9fff')
            {
                return true;
            }
        }

        return false;
    }

    private async Task<string?> EnsureDatamineAsync(
        Uri manifestUrl,
        CaptureDatamine? datamine,
        string requestId,
        bool forceRepair,
        Func<CaptureEnsureProgress, CancellationToken, Task> report,
        CancellationToken token)
    {
        if (datamine is null)
        {
            return null;
        }

        EnsureWritableDirectory(DatamineRoot);
        var versionDir = HelperSecurity.ResolvePathWithinRoot(DatamineRoot, datamine.Version);
        var dataminePath = HelperSecurity.ResolvePathWithinRoot(versionDir, CaptureSecurity.DatamineFileName);

        if (forceRepair)
        {
            SafeDeleteDirectory(versionDir);
        }

        if (!forceRepair && File.Exists(dataminePath))
        {
            try
            {
                await CaptureSecurity.VerifyInstalledDatamineAsync(dataminePath, datamine, token);
                return dataminePath;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                SafeDeleteFile(dataminePath);
            }
        }

        Directory.CreateDirectory(versionDir);
        var downloadPath = HelperSecurity.ResolvePathWithinRoot(
            DownloadsRoot,
            $"datamine-{datamine.Version}.json");
        SafeDeleteFile(downloadPath);
        SafeDeleteFile(downloadPath + ".download");

        await DownloadAndVerifyArtifactAsync(
            manifestUrl,
            datamine.Urls,
            downloadPath,
            datamine.Size,
            datamine.Sha256,
            datamine.Version,
            "datamine",
            "capture datamine",
            "正在下载抓包协议数据...",
            "抓包协议数据下载完成。",
            requestId,
            report,
            token,
            corruptionCode: "capture_datamine_corrupt",
            corruptionTitle: "抓包协议数据校验失败");

        try
        {
            await CaptureSecurity.VerifyInstalledDatamineAsync(downloadPath, datamine, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SafeDeleteFile(downloadPath);
            throw new CaptureFailureException(
                "capture_datamine_corrupt",
                "checksum",
                "抓包协议数据校验失败",
                ex.Message,
                "请重试下载；如果问题持续，请打开日志目录。",
                retryable: true,
                innerException: ex);
        }

        MoveCompletedFile(downloadPath, dataminePath);
        PruneInactiveDatamineVersions(datamine.Version);
        return dataminePath;
    }

    private async Task<string?> EnsureNapAsync(
        Uri manifestUrl,
        CaptureDatamine? nap,
        string requestId,
        bool forceRepair,
        Func<CaptureEnsureProgress, CancellationToken, Task> report,
        CancellationToken token)
    {
        if (nap is null)
        {
            return null;
        }

        EnsureWritableDirectory(NapRoot);
        var versionDir = HelperSecurity.ResolvePathWithinRoot(NapRoot, nap.Version);
        var napPath = HelperSecurity.ResolvePathWithinRoot(versionDir, CaptureSecurity.NapFileName);

        if (forceRepair)
        {
            SafeDeleteDirectory(versionDir);
        }

        if (!forceRepair && File.Exists(napPath))
        {
            try
            {
                await CaptureSecurity.VerifyInstalledNapAsync(napPath, nap, token);
                return napPath;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                SafeDeleteFile(napPath);
            }
        }

        Directory.CreateDirectory(versionDir);
        var downloadPath = HelperSecurity.ResolvePathWithinRoot(
            DownloadsRoot,
            $"nap-{nap.Version}.json");
        SafeDeleteFile(downloadPath);
        SafeDeleteFile(downloadPath + ".download");

        await DownloadAndVerifyArtifactAsync(
            manifestUrl,
            nap.Urls,
            downloadPath,
            nap.Size,
            nap.Sha256,
            nap.Version,
            "nap",
            "capture nap",
            "正在下载抓包协议混淆表...",
            "抓包协议混淆表下载完成。",
            requestId,
            report,
            token,
            corruptionCode: "capture_datamine_corrupt",
            corruptionTitle: "抓包协议混淆表校验失败");

        try
        {
            await CaptureSecurity.VerifyInstalledNapAsync(downloadPath, nap, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SafeDeleteFile(downloadPath);
            throw new CaptureFailureException(
                "capture_datamine_corrupt",
                "checksum",
                "抓包协议混淆表校验失败",
                ex.Message,
                "请重试下载；如果问题持续，请打开日志目录。",
                retryable: true,
                innerException: ex);
        }

        MoveCompletedFile(downloadPath, napPath);
        PruneInactiveNapVersions(nap.Version);
        return napPath;
    }

    private string? GetExpectedDataminePath(CaptureDatamine? datamine)
    {
        if (datamine is null)
        {
            return null;
        }

        var versionDir = HelperSecurity.ResolvePathWithinRoot(DatamineRoot, datamine.Version);
        return HelperSecurity.ResolvePathWithinRoot(versionDir, CaptureSecurity.DatamineFileName);
    }

    private string? GetExpectedNapPath(CaptureDatamine? nap)
    {
        if (nap is null)
        {
            return null;
        }

        var versionDir = HelperSecurity.ResolvePathWithinRoot(NapRoot, nap.Version);
        return HelperSecurity.ResolvePathWithinRoot(versionDir, CaptureSecurity.NapFileName);
    }

    private static async Task<bool> IsInstalledDatamineValidAsync(
        CaptureDatamine? datamine,
        string? dataminePath,
        CancellationToken token)
    {
        if (datamine is null)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(dataminePath) || !File.Exists(dataminePath))
        {
            return false;
        }

        try
        {
            await CaptureSecurity.VerifyInstalledDatamineAsync(dataminePath, datamine, token);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<bool> IsInstalledNapValidAsync(
        CaptureDatamine? nap,
        string? napPath,
        CancellationToken token)
    {
        if (nap is null)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(napPath) || !File.Exists(napPath))
        {
            return false;
        }

        try
        {
            await CaptureSecurity.VerifyInstalledNapAsync(napPath, nap, token);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private bool IsActiveEngineRecordCurrent(
        CaptureManifest manifest,
        string entryPath,
        string? dataminePath,
        string? napPath)
    {
        lock (_stateLock)
        {
            return string.Equals(_installedVersion, manifest.EngineVersion, StringComparison.Ordinal)
                && string.Equals(_installedSupportedGameVersion, manifest.SupportedGameVersion, StringComparison.Ordinal)
                && string.Equals(_installedEntryPath, entryPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_installedDataminePath, dataminePath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_installedNapPath, napPath, StringComparison.OrdinalIgnoreCase);
        }
    }

    private async Task<CaptureManifest?> DownloadManifestAsync(Uri url, CancellationToken token)
    {
        using var response = await HelperSecurity.SendWithTrustedRedirectsAsync(
            _http,
            url,
            hopUri => new HttpRequestMessage(HttpMethod.Get, hopUri),
            HttpCompletionOption.ResponseContentRead,
            "capture manifest",
            token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        return await JsonSerializer.DeserializeAsync(stream, CaptureJsonContext.Default.CaptureManifest, token);
    }

    private async Task DownloadAndVerifyArtifactAsync(
        Uri manifestUrl,
        List<string> rawUrls,
        string destination,
        long expectedSize,
        string expectedSha256,
        string version,
        string packageId,
        string uriPurpose,
        string downloadingMessage,
        string completedMessage,
        string requestId,
        Func<CaptureEnsureProgress, CancellationToken, Task> report,
        CancellationToken token,
        string? corruptionCode = null,
        string? corruptionTitle = null)
    {
        var urls = ResolveArtifactUrls(manifestUrl, rawUrls, uriPurpose).ToList();
        if (urls.Count == 0)
        {
            throw new InvalidOperationException($"{uriPurpose} URL is missing.");
        }

        var errors = new List<string>();
        var sawCorruption = false;
        var sawNetworkFailure = false;
        foreach (var artifactUrl in urls)
        {
            try
            {
                await DownloadFileAsync(
                    artifactUrl,
                    destination,
                    expectedSize,
                    version,
                    packageId,
                    uriPurpose,
                    downloadingMessage,
                    completedMessage,
                    requestId,
                    report,
                    token);
                VerifyExpectedSize(destination, expectedSize, uriPurpose);
                await CaptureSecurity.VerifyFileSha256Async(destination, expectedSha256, $"{uriPurpose} checksum mismatch.", token);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (ex is InvalidDataException)
                {
                    sawCorruption = true;
                }
                else
                {
                    sawNetworkFailure = true;
                }

                errors.Add($"{artifactUrl}: {ex.Message}");
                SafeDeleteFile(destination);
                SafeDeleteFile(destination + ".download");
            }
        }

        if (sawCorruption && !sawNetworkFailure && !string.IsNullOrWhiteSpace(corruptionCode))
        {
            throw new CaptureFailureException(
                corruptionCode,
                "checksum",
                corruptionTitle ?? "文件校验失败",
                $"所有下载地址校验失败：{string.Join(" | ", errors)}",
                "请重新下载并修复组件；如果问题持续，请打开日志目录。",
                retryable: true,
                new Dictionary<string, string> { ["packageId"] = packageId });
        }

        throw new CaptureFailureException(
            "capture_download_failed",
            "download",
            "抓包引擎下载失败",
            $"所有下载地址均失败：{string.Join(" | ", errors)}",
            "请检查网络后重试；Helper 会重新尝试所有备用地址。",
            retryable: true,
            new Dictionary<string, string> { ["packageId"] = packageId });
    }

    private async Task DownloadFileAsync(
        Uri url,
        string destination,
        long expectedSize,
        string version,
        string packageId,
        string uriPurpose,
        string downloadingMessage,
        string completedMessage,
        string requestId,
        Func<CaptureEnsureProgress, CancellationToken, Task> report,
        CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + ".download";
        var stopwatch = Stopwatch.StartNew();
        Exception? lastError = null;

        for (var attempt = 1; attempt <= DownloadMaxAttempts; attempt++)
        {
            var existingBytes = File.Exists(temp) ? new FileInfo(temp).Length : 0L;
            if (expectedSize > 0 && existingBytes == expectedSize)
            {
                await report(BuildDownloadProgress(requestId, version, packageId, url, existingBytes, expectedSize, stopwatch, attempt, completedMessage), token);
                MoveCompletedFile(temp, destination);
                return;
            }

            if (expectedSize > 0 && existingBytes > expectedSize)
            {
                SafeDeleteFile(temp);
                existingBytes = 0;
            }

            try
            {
                using var response = await HelperSecurity.SendWithTrustedRedirectsAsync(
                    _http,
                    url,
                    hopUri =>
                    {
                        var request = new HttpRequestMessage(HttpMethod.Get, hopUri);
                        if (existingBytes > 0)
                        {
                            request.Headers.Range = new RangeHeaderValue(existingBytes, null);
                        }

                        return request;
                    },
                    HttpCompletionOption.ResponseHeadersRead,
                    uriPurpose,
                    token);
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                    && expectedSize > 0
                    && existingBytes == expectedSize)
                {
                    await report(BuildDownloadProgress(requestId, version, packageId, url, existingBytes, expectedSize, stopwatch, attempt, completedMessage), token);
                    MoveCompletedFile(temp, destination);
                    return;
                }

                if (existingBytes > 0 && response.StatusCode == HttpStatusCode.OK)
                {
                    SafeDeleteFile(temp);
                    existingBytes = 0;
                }

                response.EnsureSuccessStatusCode();
                var responseLength = response.Content.Headers.ContentLength ?? 0;
                var totalBytes = expectedSize > 0 ? expectedSize : existingBytes + responseLength;
                await report(BuildDownloadProgress(requestId, version, packageId, url, existingBytes, totalBytes, stopwatch, attempt, downloadingMessage), token);

                var downloaded = existingBytes;
                await using (var input = await response.Content.ReadAsStreamAsync(token))
                await using (var output = new FileStream(
                    temp,
                    existingBytes > 0 ? FileMode.Append : FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 128 * 1024,
                    useAsync: true))
                {
                    var buffer = new byte[128 * 1024];
                    var lastReport = Stopwatch.StartNew();
                    while (true)
                    {
                        var read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), token);
                        if (read <= 0)
                        {
                            break;
                        }

                        await output.WriteAsync(buffer.AsMemory(0, read), token);
                        downloaded += read;
                        if (expectedSize > 0 && downloaded > expectedSize)
                        {
                            throw new InvalidDataException($"{uriPurpose} exceeded declared size.");
                        }

                        if (lastReport.ElapsedMilliseconds >= DownloadProgressIntervalMs
                            || (totalBytes > 0 && downloaded >= totalBytes))
                        {
                            await report(BuildDownloadProgress(requestId, version, packageId, url, downloaded, totalBytes, stopwatch, attempt, downloadingMessage), token);
                            lastReport.Restart();
                        }
                    }

                    await output.FlushAsync(token);
                }

                await report(BuildDownloadProgress(requestId, version, packageId, url, downloaded, totalBytes, stopwatch, attempt, completedMessage), token);
                MoveCompletedFile(temp, destination);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
                if (ex is InvalidDataException or InvalidOperationException)
                {
                    SafeDeleteFile(temp);
                    throw;
                }

                var downloaded = File.Exists(temp) ? new FileInfo(temp).Length : 0L;
                if (expectedSize > 0 && downloaded == expectedSize)
                {
                    await report(BuildDownloadProgress(requestId, version, packageId, url, downloaded, expectedSize, stopwatch, attempt, completedMessage), token);
                    MoveCompletedFile(temp, destination);
                    return;
                }

                if (attempt >= DownloadMaxAttempts)
                {
                    break;
                }

                await report(BuildDownloadProgress(
                    requestId,
                    version,
                    packageId,
                    url,
                    downloaded,
                    expectedSize,
                    stopwatch,
                    attempt + 1,
                    $"下载连接中断，正在第 {attempt + 1}/{DownloadMaxAttempts} 次重试..."), token);
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(4000, attempt * 500)), token);
            }
        }

        SafeDeleteFile(temp);
        throw new IOException($"{uriPurpose} download failed after {DownloadMaxAttempts} attempts: {lastError?.Message}", lastError);
    }

    private static CaptureEnsureProgress BuildDownloadProgress(
        string requestId,
        string version,
        string packageId,
        Uri url,
        long downloaded,
        long total,
        Stopwatch stopwatch,
        int attempt,
        string message)
    {
        var seconds = Math.Max(stopwatch.Elapsed.TotalSeconds, 0.001);
        double? percent = total > 0 ? Math.Clamp(downloaded * 100d / total, 0d, 100d) : null;
        return new CaptureEnsureProgress
        {
            RequestId = requestId,
            Stage = "download",
            Message = message,
            EngineVersion = version,
            PackageId = packageId,
            Url = url.ToString(),
            BytesDownloaded = Math.Max(0, downloaded),
            TotalBytes = total > 0 ? total : null,
            Percent = percent,
            BytesPerSecond = Math.Max(0, downloaded / seconds),
            Attempt = attempt,
            MaxAttempts = DownloadMaxAttempts,
        };
    }

    private static IEnumerable<Uri> ResolveArtifactUrls(Uri manifestUrl, List<string> rawUrls, string purpose)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawUrl in rawUrls)
        {
            if (string.IsNullOrWhiteSpace(rawUrl))
            {
                continue;
            }

            var resolved = new Uri(manifestUrl, rawUrl.Trim());
            HelperSecurity.EnsureTrustedDownloadUri(resolved, purpose);
            if (seen.Add(resolved.AbsoluteUri))
            {
                yield return resolved;
            }
        }
    }

    private void CommitInstalledEngine(
        CaptureManifest manifest,
        CapturePackage package,
        string entryPath,
        string? dataminePath,
        string? napPath)
    {
        var record = new CaptureActiveEngineRecord
        {
            EngineVersion = manifest.EngineVersion,
            SupportedGameVersion = manifest.SupportedGameVersion,
            PackageId = package.Id,
            Entry = package.Entry,
            DatamineFile = dataminePath is not null ? Path.GetRelativePath(CaptureRoot, dataminePath) : null,
            NapFile = napPath is not null ? Path.GetRelativePath(CaptureRoot, napPath) : null,
        };

        Directory.CreateDirectory(CaptureRoot);
        var recordPath = Path.Combine(CaptureRoot, ActiveEngineRecordFileName);
        WriteAtomicTextSync(recordPath, JsonSerializer.Serialize(record, CaptureJsonContext.Default.CaptureActiveEngineRecord));

        lock (_stateLock)
        {
            _installedVersion = manifest.EngineVersion;
            _installedSupportedGameVersion = manifest.SupportedGameVersion;
            _installedEntryPath = entryPath;
            _installedDataminePath = dataminePath;
            _installedNapPath = napPath;
        }
    }

    private void LoadActiveEngineRecord()
    {
        var recordPath = Path.Combine(CaptureRoot, ActiveEngineRecordFileName);
        if (!File.Exists(recordPath))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(recordPath);
            var record = JsonSerializer.Deserialize(json, CaptureJsonContext.Default.CaptureActiveEngineRecord);
            if (record is null
                || !HelperSecurity.IsSafeVersionSegment(record.EngineVersion)
                || !HelperSecurity.IsSafeEntryName(record.Entry))
            {
                return;
            }

            var installDir = HelperSecurity.ResolvePathWithinRoot(CaptureRoot, record.EngineVersion);
            var entryPath = HelperSecurity.ResolvePathWithinRoot(installDir, record.Entry);
            if (!File.Exists(entryPath))
            {
                return;
            }

            string? dataminePath = null;
            if (!string.IsNullOrWhiteSpace(record.DatamineFile))
            {
                var candidate = HelperSecurity.ResolvePathWithinRoot(CaptureRoot, record.DatamineFile);
                if (File.Exists(candidate))
                {
                    dataminePath = candidate;
                }
            }

            string? napPath = null;
            if (!string.IsNullOrWhiteSpace(record.NapFile))
            {
                var candidate = HelperSecurity.ResolvePathWithinRoot(CaptureRoot, record.NapFile);
                if (File.Exists(candidate))
                {
                    napPath = candidate;
                }
            }

            lock (_stateLock)
            {
                _installedVersion = record.EngineVersion;
                _installedSupportedGameVersion = string.IsNullOrWhiteSpace(record.SupportedGameVersion)
                    ? null
                    : record.SupportedGameVersion;
                _installedEntryPath = entryPath;
                _installedDataminePath = dataminePath;
                _installedNapPath = napPath;
            }
        }
        catch (Exception ex)
        {
            HelperLog.Write($"CAPTURE_ACTIVE_RECORD_LOAD_FAILED error={ex.Message}");
        }
    }

    internal void PruneTaskDirectories(string? excludeTaskId = null)
    {
        if (!Directory.Exists(TasksRoot))
        {
            return;
        }

        var nowUtc = _clock().UtcDateTime;
        var cutoffUtc = nowUtc - _options.TaskRetentionAge;
        var maxRetained = Math.Max(1, _options.MaxRetainedTaskDirectories);
        var maxRetainedOthers = string.IsNullOrWhiteSpace(excludeTaskId) ? maxRetained : Math.Max(0, maxRetained - 1);

        var candidates = new List<(string Path, DateTime LastWriteUtc)>();
        foreach (var dir in Directory.EnumerateDirectories(TasksRoot))
        {
            var name = Path.GetFileName(dir);
            if (!string.IsNullOrWhiteSpace(excludeTaskId)
                && string.Equals(name, excludeTaskId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            DateTime modifiedUtc;
            try
            {
                modifiedUtc = Directory.GetLastWriteTimeUtc(dir);
            }
            catch
            {
                modifiedUtc = DateTime.MinValue;
            }

            candidates.Add((dir, modifiedUtc));
        }

        var kept = 0;
        foreach (var candidate in candidates.OrderByDescending(item => item.LastWriteUtc))
        {
            if (candidate.LastWriteUtc < cutoffUtc || kept >= maxRetainedOthers)
            {
                SafeDeleteDirectory(candidate.Path);
            }
            else
            {
                kept++;
            }
        }
    }

    private void PruneInactiveEngineVersions(string activeEngineVersion)
    {
        if (!Directory.Exists(CaptureRoot))
        {
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(CaptureRoot))
        {
            var name = Path.GetFileName(dir);
            if (name.StartsWith('.')
                || string.Equals(name, activeEngineVersion, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            SafeDeleteDirectory(dir);
        }
    }

    private void PruneInactiveDatamineVersions(string activeDatamineVersion)
    {
        if (!Directory.Exists(DatamineRoot))
        {
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(DatamineRoot))
        {
            var name = Path.GetFileName(dir);
            if (string.Equals(name, activeDatamineVersion, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            SafeDeleteDirectory(dir);
        }
    }

    private void PruneInactiveNapVersions(string activeNapVersion)
    {
        if (!Directory.Exists(NapRoot))
        {
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(NapRoot))
        {
            var name = Path.GetFileName(dir);
            if (string.Equals(name, activeNapVersion, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            SafeDeleteDirectory(dir);
        }
    }

    private LingeringCaptureEngine? PruneAndGetLingeringEngineLocked()
    {
        var lingering = _lingeringEngine;
        if (lingering is null)
        {
            return null;
        }

        if (lingering.ProcessHandle.TryGetHasExited(out var exited))
        {
            if (exited)
            {
                _lingeringEngine = null;
                lingering.Dispose();
                return null;
            }

            return lingering;
        }

        // If handle status cannot be queried, release after the engine lease expiry window (20s).
        if (_clock() - lingering.StoppedAt >= TimeSpan.FromSeconds(20))
        {
            _lingeringEngine = null;
            lingering.Dispose();
            return null;
        }

        return lingering;
    }

    private void ThrowIfLingeringEngineActive()
    {
        LingeringCaptureEngine? lingering;
        lock (_stateLock)
        {
            lingering = PruneAndGetLingeringEngineLocked();
        }

        if (lingering is not null)
        {
            throw CreateLingeringEngineException(lingering);
        }
    }

    private static CaptureFailureException CreateLingeringEngineException(LingeringCaptureEngine lingering)
    {
        return new CaptureFailureException(
            "capture_engine_stopping",
            "capture",
            "上一个抓包引擎正在退出",
            "上一个抓包进程仍在释放 Windows 系统网络监听，请稍候几秒后再试。",
            "通常 3~15 秒内会自动完成释放；如长时间未释放，可重启本机助手或改用屏幕扫描（OCR）。",
            retryable: true,
            new Dictionary<string, string>
            {
                ["previousTaskId"] = lingering.TaskId,
            });
    }

    private CaptureReadyResponse BuildReadyResponse(string requestId, bool ready)
    {
        var state = CurrentState();
        return new CaptureReadyResponse
        {
            RequestId = requestId,
            Ready = ready,
            Supported = state.Supported,
            UnsupportedReason = state.UnsupportedReason,
            EngineVersion = state.InstalledVersion,
            InstalledVersion = state.InstalledVersion,
            SupportedGameVersion = state.SupportedGameVersion,
            ManifestStatus = state.ManifestStatus,
            ManifestMessage = state.ManifestMessage,
            Capture = state,
        };
    }

    private async Task EmitStatusAsync(CaptureStatusEvent payload, CancellationToken token)
    {
        var handler = OnStatus;
        if (handler is null)
        {
            return;
        }

        try
        {
            await handler(payload, token);
        }
        catch (Exception ex)
        {
            HelperLog.Write($"CAPTURE_STATUS_EMIT_FAILED taskId={payload.TaskId} error={ex.Message}");
        }
    }

    private async Task EmitSnapshotAsync(CaptureSnapshotEvent payload, CancellationToken token)
    {
        var handler = OnSnapshot;
        if (handler is null)
        {
            return;
        }

        try
        {
            await handler(payload, token);
        }
        catch (Exception ex)
        {
            HelperLog.Write($"CAPTURE_SNAPSHOT_EMIT_FAILED taskId={payload.TaskId} error={ex.Message}");
        }
    }

    private async Task EmitErrorAsync(CaptureErrorMessage payload, CancellationToken token)
    {
        var handler = OnError;
        if (handler is null)
        {
            return;
        }

        try
        {
            await handler(payload, token);
        }
        catch (Exception ex)
        {
            HelperLog.Write($"CAPTURE_ERROR_EMIT_FAILED code={payload.Code} error={ex.Message}");
        }
    }

    private static CaptureFailureException CreateCaptureBusyException(string message)
    {
        return new CaptureFailureException(
            "capture_busy",
            "capture",
            "已有抓包任务正在运行",
            message,
            "请等待当前抓包任务完成，或先停止当前任务后再重试。",
            retryable: true);
    }

    private static CaptureTaskState? CloneTaskState(CaptureTaskState? source)
    {
        if (source is null)
        {
            return null;
        }

        return new CaptureTaskState
        {
            TaskId = source.TaskId,
            Mode = source.Mode,
            Region = source.Region,
            Phase = source.Phase,
            Message = source.Message,
            Backend = source.Backend,
            ImmediateTraffic = source.ImmediateTraffic,
            PacketCount = source.PacketCount,
            Counts = source.Counts?.Clone(),
            Integrity = source.Integrity?.Clone(),
            Seq = source.Seq,
            SnapshotSeq = source.SnapshotSeq,
            StartedAt = source.StartedAt,
            UpdatedAt = source.UpdatedAt,
        };
    }

    private static void EnsureWritableDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $".write-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "ok", Utf8NoBom);
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CaptureFailureException(
                "cache_unwritable",
                "preflight",
                "无法写入抓包引擎目录",
                $"Helper 无法写入抓包目录：{directory}",
                "请检查磁盘权限、安全软件拦截或受控文件夹访问设置。",
                retryable: true,
                new Dictionary<string, string> { ["directory"] = directory },
                ex);
        }
    }

    private static void EnsureDiskSpace(long requiredBytes, string directory)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(directory))
            ?? throw new InvalidOperationException("Cannot resolve capture cache drive.");
        var available = new DriveInfo(root).AvailableFreeSpace;
        if (available < requiredBytes)
        {
            throw new CaptureFailureException(
                "disk_insufficient",
                "preflight",
                "磁盘空间不足",
                $"准备抓包引擎至少需要 {requiredBytes / (1024 * 1024)} MB 可用空间，当前可用 {available / (1024 * 1024)} MB。",
                "请释放磁盘空间后重试。",
                retryable: true,
                new Dictionary<string, string>
                {
                    ["requiredBytes"] = requiredBytes.ToString(),
                    ["availableBytes"] = available.ToString(),
                });
        }
    }

    private static void VerifyExpectedSize(string path, long expectedSize, string label)
    {
        if (expectedSize > 0)
        {
            var actualSize = new FileInfo(path).Length;
            if (actualSize != expectedSize)
            {
                throw new InvalidDataException($"{label} size mismatch. Expected {expectedSize}, got {actualSize}.");
            }
        }
    }

    private static async Task<byte[]> ReadSharedBytesAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 16 * 1024,
            useAsync: true);
        await using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, token);
        return memory.ToArray();
    }

    private static async Task WriteAtomicTextAsync(string path, string content, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(temp, content, Utf8NoBom, token);
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 5)
                {
                    await Task.Delay(20 * attempt, token);
                }
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            SafeDeleteFile(temp);
        }
    }

    private static void WriteAtomicTextSync(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, content, Utf8NoBom);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            SafeDeleteFile(temp);
        }
    }

    private static void MoveCompletedFile(string source, string destination)
    {
        if (File.Exists(destination))
        {
            File.Delete(destination);
        }

        File.Move(source, destination);
    }

    private static void SafeDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void SafeDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed record PollStatusOutcome(
        long LastSeq,
        long LastSnapshotSeq,
        long LastRejectedSnapshotSeq,
        bool ReachedTerminal);

    private sealed class LingeringCaptureEngine : IDisposable
    {
        private int _disposed;

        public LingeringCaptureEngine(string taskId, ICaptureProcessHandle processHandle, DateTimeOffset stoppedAt)
        {
            TaskId = taskId;
            ProcessHandle = processHandle;
            StoppedAt = stoppedAt;
        }

        public string TaskId { get; }
        public ICaptureProcessHandle ProcessHandle { get; }
        public DateTimeOffset StoppedAt { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            ProcessHandle.Dispose();
        }
    }

    private sealed class CaptureTaskSession : IDisposable
    {
        public const int CleanupOwnerMonitor = 1;
        public const int CleanupOwnerStop = 2;

        private int _stopRequested;
        private int _cleanupOwner;
        private int _disposed;
        private ICaptureProcessHandle? _ownedProcessHandle;

        public CaptureTaskSession(
            string taskId,
            string taskDir,
            string mode,
            string region,
            DateTimeOffset startedAt,
            ICaptureProcessHandle processHandle)
        {
            TaskId = taskId;
            TaskDir = taskDir;
            Mode = mode;
            Region = region;
            StartedAt = startedAt;
            ProcessHandle = processHandle;
            _ownedProcessHandle = processHandle;
        }

        public string TaskId { get; }
        public string TaskDir { get; }
        public string Mode { get; }
        public string Region { get; }
        public DateTimeOffset StartedAt { get; }
        public ICaptureProcessHandle ProcessHandle { get; }
        public CancellationTokenSource LeaseCts { get; } = new();
        public CancellationTokenSource PollCts { get; } = new();
        public TaskCompletionSource<bool> TerminalTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task LeaseTask { get; set; } = Task.CompletedTask;
        public Task MonitorTask { get; set; } = Task.CompletedTask;
        public bool StopRequested => Volatile.Read(ref _stopRequested) != 0;

        public void MarkStopRequested() => Volatile.Write(ref _stopRequested, 1);

        public bool TryClaimCleanup(int owner)
        {
            return Interlocked.CompareExchange(ref _cleanupOwner, owner, 0) == 0;
        }

        public void CancelLeaseSafe()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                LeaseCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void CancelPollSafe()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                PollCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public ICaptureProcessHandle? DetachProcessHandle()
        {
            return Interlocked.Exchange(ref _ownedProcessHandle, null);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            LeaseCts.Dispose();
            PollCts.Dispose();
            Interlocked.Exchange(ref _ownedProcessHandle, null)?.Dispose();
        }
    }
}

internal static class CaptureErrors
{
    public static CaptureErrorMessage FromException(
        Exception exception,
        string fallbackPhase,
        string requestId = "",
        string? taskId = null)
    {
        var failure = exception as CaptureFailureException;
        var phase = failure?.Phase ?? fallbackPhase;
        var code = failure?.Code ?? exception switch
        {
            HttpRequestException => phase == "manifest" ? "capture_manifest_unreachable" : "capture_download_failed",
            UnauthorizedAccessException => "capture_install_access_denied",
            InvalidDataException => phase == "manifest" ? "capture_manifest_invalid" : "capture_package_corrupt",
            IOException => "capture_install_failed",
            Win32Exception win32 when win32.NativeErrorCode == 1223 => "uac_rejected",
            Win32Exception win32 when win32.NativeErrorCode is 225 or 5 or 1260 => "capture_engine_blocked_by_av",
            _ => $"capture_{phase}_failed",
        };

        var diagnosticId = HelperLog.RecordException(code, phase, exception);
        var retryable = failure?.Retryable ?? code is not ("unsupported_os" or "unsupported_arch" or "helper_update_required");
        var actions = new List<HelperErrorAction>();
        if (retryable)
        {
            actions.Add(new HelperErrorAction { Kind = "retry", Label = "重试" });
        }

        if (code is "capture_engine_blocked_by_av" or "capture_engine_stopping" or "uac_rejected" or "capture_datamine_corrupt")
        {
            actions.Add(new HelperErrorAction { Kind = "switch_to_ocr", Label = "切换到屏幕扫描（OCR）" });
        }

        if (code is "capture_package_corrupt" or "capture_datamine_corrupt" or "capture_install_failed" or "capture_install_access_denied" or "capture_not_installed")
        {
            actions.Add(new HelperErrorAction { Kind = "repair_capture", Label = "重新下载并修复" });
        }

        actions.Add(new HelperErrorAction { Kind = "open_logs", Label = "打开日志目录" });
        actions.Add(new HelperErrorAction { Kind = "copy_diagnostics", Label = "复制诊断信息" });

        var details = failure is not null
            ? new Dictionary<string, string>(failure.Details, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(requestId))
        {
            details["requestId"] = requestId;
        }

        if (!string.IsNullOrWhiteSpace(taskId))
        {
            details["taskId"] = taskId;
        }

        return new CaptureErrorMessage
        {
            RequestId = requestId,
            TaskId = taskId,
            Code = code,
            Phase = phase,
            Title = failure?.Title ?? DefaultTitle(code),
            Message = failure?.Message ?? exception.Message,
            Remedy = failure?.Remedy ?? DefaultRemedy(code),
            Retryable = retryable,
            Actions = actions,
            DiagnosticId = diagnosticId,
            Details = details,
        };
    }

    private static string DefaultTitle(string code) => code switch
    {
        "uac_rejected" => "已取消管理员授权",
        "unsupported_os" => "当前 Windows 版本不支持原生抓包",
        "unsupported_arch" => "当前系统架构不支持原生抓包",
        "scanner_busy" => "OCR 扫描正在进行",
        "capture_busy" => "已有抓包任务正在运行",
        "capture_engine_stopping" => "上一个抓包引擎正在退出",
        "capture_engine_blocked_by_av" => "抓包程序可能被安全软件拦截",
        "capture_manifest_unreachable" => "无法获取抓包引擎版本信息",
        "capture_manifest_invalid" => "抓包引擎版本信息无效",
        "capture_download_failed" => "抓包引擎下载失败",
        "capture_package_corrupt" => "抓包引擎安装包校验失败",
        _ => "抓包引擎执行失败",
    };

    private static string DefaultRemedy(string code) => code switch
    {
        "uac_rejected" => "抓包模式需要 Windows 管理员权限以启用原生 pktmon，请重新启动抓包并在 UAC 弹窗中点击“是”；也可改用屏幕扫描（OCR）。",
        "unsupported_os" or "unsupported_arch" => "请使用屏幕扫描（OCR）。",
        "scanner_busy" => "请先停止或等待当前 OCR 扫描完成后再启动抓包。",
        "capture_busy" => "请等待当前抓包任务完成，或先停止当前任务。",
        "capture_engine_stopping" => "请等待几秒后重试；如长时间未释放，可重启本机助手或改用屏幕扫描（OCR）。",
        "capture_engine_blocked_by_av" => "请检查安全软件拦截记录并将抓包引擎加入白名单后重试，或改用屏幕扫描（OCR）。",
        _ => "请重试；如果问题持续，请打开日志并提供诊断编号。",
    };
}

internal sealed class WindowsCaptureProcessLauncher : ICaptureProcessLauncher
{
    public ICaptureProcessHandle Start(CaptureProcessLaunchRequest request)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = request.ExecutablePath,
            Arguments = request.Arguments,
            WorkingDirectory = request.WorkingDirectory,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        var process = Process.Start(startInfo);
        return new WindowsCaptureProcessHandle(process);
    }
}

internal sealed class WindowsCaptureProcessHandle : ICaptureProcessHandle
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private Process? _process;
    private Task<bool>? _sharedExitWaitTask;
    private bool _exitWaitFinished;
    private bool _disposeCtsDisposed;
    private bool _disposed;

    public WindowsCaptureProcessHandle(Process? process)
    {
        _process = process;
    }

    public int? ProcessId
    {
        get
        {
            lock (_gate)
            {
                if (_disposed || _process is null)
                {
                    return null;
                }

                try
                {
                    return _process.Id;
                }
                catch
                {
                    return null;
                }
            }
        }
    }

    public bool TryGetHasExited(out bool hasExited)
    {
        lock (_gate)
        {
            if (_disposed || _process is null)
            {
                hasExited = false;
                return false;
            }

            try
            {
                hasExited = _process.HasExited;
                return true;
            }
            catch
            {
                hasExited = false;
                return false;
            }
        }
    }

    public bool TryGetExitCode(out int exitCode)
    {
        lock (_gate)
        {
            if (_disposed || _process is null)
            {
                exitCode = -1;
                return false;
            }

            try
            {
                if (_process.HasExited)
                {
                    exitCode = _process.ExitCode;
                    return true;
                }

                exitCode = -1;
                return false;
            }
            catch
            {
                exitCode = -1;
                return false;
            }
        }
    }

    public async Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken token)
    {
        Task<bool>? exitTask;
        lock (_gate)
        {
            if (_disposed || _process is null)
            {
                return false;
            }

            try
            {
                if (_process.HasExited)
                {
                    return true;
                }
            }
            catch (Win32Exception)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return true;
            }

            _sharedExitWaitTask ??= CreateSharedExitWaitTaskLocked(_process);
            exitTask = _sharedExitWaitTask;
        }

        if (exitTask.IsCompleted)
        {
            return await exitTask;
        }

        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var delayTask = Task.Delay(timeout, delayCts.Token);
        var winner = await Task.WhenAny(exitTask, delayTask);
        if (winner == exitTask)
        {
            delayCts.Cancel();
            return await exitTask;
        }

        token.ThrowIfCancellationRequested();
        return false;
    }

    private Task<bool> CreateSharedExitWaitTaskLocked(Process process)
    {
        var disposeToken = _disposeCts.Token;
        return Task.Run(async () =>
        {
            try
            {
                await process.WaitForExitAsync(disposeToken);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Win32Exception)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
            finally
            {
                DisposeProcessIfMarked();
            }
        }, CancellationToken.None);
    }

    private void DisposeProcessIfMarked()
    {
        Process? toDispose = null;
        var shouldDisposeCts = false;
        lock (_gate)
        {
            _exitWaitFinished = true;
            if (_disposed)
            {
                if (_process is not null)
                {
                    toDispose = _process;
                    _process = null;
                }

                if (!_disposeCtsDisposed)
                {
                    _disposeCtsDisposed = true;
                    shouldDisposeCts = true;
                }
            }
        }

        if (toDispose is not null)
        {
            try
            {
                toDispose.Dispose();
            }
            catch
            {
            }
        }

        if (shouldDisposeCts)
        {
            try
            {
                _disposeCts.Dispose();
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        Process? toDisposeNow = null;
        var canDisposeCtsNow = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_sharedExitWaitTask is null || _exitWaitFinished)
            {
                toDisposeNow = _process;
                _process = null;
                if (!_disposeCtsDisposed)
                {
                    _disposeCtsDisposed = true;
                    canDisposeCtsNow = true;
                }
            }
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch
        {
        }

        if (toDisposeNow is not null)
        {
            try
            {
                toDisposeNow.Dispose();
            }
            catch
            {
            }
        }

        if (canDisposeCtsNow)
        {
            try
            {
                _disposeCts.Dispose();
            }
            catch
            {
            }
        }
    }
}
