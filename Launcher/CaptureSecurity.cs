using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace ZZZScannerHelper;

internal static class CaptureSecurity
{
    public const int SupportedManifestSchemaVersion = 1;
    public const int SupportedEngineProtocolVersion = 1;
    public const int MinSupportedWindowsBuild = 19041;
    public const long MaxSnapshotBytes = 32L * 1024 * 1024;
    public const string SnapshotFileName = "snapshot.json";
    public const string InstallReceiptFileName = ".install-receipt.json";
    public const string DatamineFileName = "datamine.json";
    public const string NapFileName = "nap.json";
    public const int MaxConfiguredPorts = 8;
    public const string UnsupportedWindowsBuildReason =
        "当前 Windows 版本低于 10 (2004 / Build 19041)，不支持原生 pktmon 抓包，请使用屏幕扫描（OCR）。";

    public static CaptureSystemInfo GetCurrentSystemInfo()
    {
        return new CaptureSystemInfo(
            OperatingSystem.IsWindows(),
            Environment.OSVersion.Version.Build,
            RuntimeInformation.OSArchitecture,
            RuntimeInformation.ProcessArchitecture);
    }

    public static CaptureSystemSupportResult EvaluateSystemSupport(
        CaptureSystemInfo system,
        CaptureSupport? manifestSupport = null)
    {
        if (!system.IsWindows)
        {
            return new CaptureSystemSupportResult(
                Supported: false,
                UnsupportedCode: "unsupported_os",
                UnsupportedReason: "原生 pktmon 抓包仅支持 Windows 10 (2004 / Build 19041) 及以上系统，请使用屏幕扫描（OCR）。");
        }

        var requiredBuild = Math.Max(MinSupportedWindowsBuild, manifestSupport?.MinWindowsBuild ?? MinSupportedWindowsBuild);
        if (system.WindowsBuild < requiredBuild)
        {
            var reason = requiredBuild == MinSupportedWindowsBuild
                ? UnsupportedWindowsBuildReason
                : $"当前 Windows 版本 Build {system.WindowsBuild} 低于抓包引擎要求的 Build {requiredBuild}，不支持原生 pktmon 抓包，请使用屏幕扫描（OCR）。";
            return new CaptureSystemSupportResult(
                Supported: false,
                UnsupportedCode: "unsupported_os",
                UnsupportedReason: reason);
        }

        if (system.OsArchitecture != Architecture.X64 || system.ProcessArchitecture != Architecture.X64)
        {
            return new CaptureSystemSupportResult(
                Supported: false,
                UnsupportedCode: "unsupported_arch",
                UnsupportedReason: "当前系统架构不受支持，原生 pktmon 抓包仅支持 Windows x64，请使用屏幕扫描（OCR）。");
        }

        return new CaptureSystemSupportResult(Supported: true, UnsupportedCode: null, UnsupportedReason: null);
    }

    public static void ValidateManifest(CaptureManifest manifest, Uri manifestUri, Version helperVersion)
    {
        HelperSecurity.EnsureTrustedDownloadUri(manifestUri, "capture manifest");

        if (manifest.SchemaVersion != SupportedManifestSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported capture manifest schema {manifest.SchemaVersion}; expected {SupportedManifestSchemaVersion}.");
        }

        if (!CaptureManifestStatuses.IsValid(manifest.Status))
        {
            throw new InvalidDataException(
                $"Capture manifest status is invalid: {manifest.Status}. Expected ready, updating, or disabled.");
        }

        if (!Version.TryParse(manifest.LauncherMinVersion, out var minimumHelperVersion))
        {
            throw new InvalidDataException("Capture manifest launcherMinVersion is invalid.");
        }

        if (helperVersion < minimumHelperVersion)
        {
            throw new InvalidOperationException(
                $"Capture manifest requires helper {minimumHelperVersion} or newer; current helper is {helperVersion}.");
        }

        if (manifest.Status == CaptureManifestStatuses.Ready)
        {
            if (!HelperSecurity.IsSafeVersionSegment(manifest.EngineVersion))
            {
                throw new InvalidDataException("Capture manifest engineVersion is invalid.");
            }
        }
        else if (!string.IsNullOrEmpty(manifest.EngineVersion) && !HelperSecurity.IsSafeVersionSegment(manifest.EngineVersion))
        {
            throw new InvalidDataException("Capture manifest engineVersion is invalid.");
        }

        if (manifest.Support is null
            || !manifest.Support.Os.Equals("windows", StringComparison.OrdinalIgnoreCase)
            || manifest.Support.MinWindowsBuild < MinSupportedWindowsBuild
            || !manifest.Support.Architectures.Contains("x64", StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Capture manifest support must declare Windows build {MinSupportedWindowsBuild}+ and x64.");
        }

        if (manifest.Status == CaptureManifestStatuses.Ready)
        {
            if (manifest.Package is null)
            {
                throw new InvalidDataException("Capture manifest with status ready must declare a package.");
            }

            ValidatePackage(manifest.Package, manifestUri);
        }
        else if (manifest.Package is not null)
        {
            ValidatePackage(manifest.Package, manifestUri);
        }

        if (manifest.Datamine is not null)
        {
            ValidateDatamine(manifest.Datamine, manifestUri);
        }

        if (manifest.Nap is not null)
        {
            ValidateProtocolData(manifest.Nap, manifestUri, "nap");
        }

        if (manifest.Ports is not null)
        {
            ValidatePorts(manifest.Ports);
        }
    }

    public static void ValidatePackage(CapturePackage package, Uri manifestUri)
    {
        if (!HelperSecurity.IsSafePackageId(package.Id))
        {
            throw new InvalidDataException($"Capture package id is invalid: {package.Id}.");
        }

        if (!HelperSecurity.IsSafeEntryName(package.Entry))
        {
            throw new InvalidDataException("Capture package entry must be a single .exe filename without path separators.");
        }

        if (package.Size <= 0 || package.ExpandedSize < package.Size)
        {
            throw new InvalidDataException(
                "Capture package size and expandedSize must be positive and expandedSize must not be smaller than size.");
        }

        if (!HelperSecurity.IsSha256(package.Sha256))
        {
            throw new InvalidDataException("Capture package sha256 must be a 64-character hexadecimal digest.");
        }

        if (package.PackageUrls.Count == 0)
        {
            throw new InvalidDataException("Capture package does not contain a package URL.");
        }

        foreach (var rawUrl in package.PackageUrls)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)
                || !Uri.TryCreate(manifestUri, rawUrl.Trim(), out var resolved))
            {
                throw new InvalidDataException($"Capture package URL is invalid: {rawUrl}");
            }

            HelperSecurity.EnsureTrustedDownloadUri(resolved, "capture package");
        }
    }

    public static void ValidateDatamine(CaptureDatamine datamine, Uri manifestUri)
    {
        ValidateProtocolData(datamine, manifestUri, "datamine");
    }

    public static void ValidateProtocolData(CaptureDatamine artifact, Uri manifestUri, string label)
    {
        if (!IsSafeDatamineVersion(artifact.Version))
        {
            throw new InvalidDataException($"Capture {label} version is invalid: {artifact.Version}.");
        }

        if (artifact.Size <= 0)
        {
            throw new InvalidDataException($"Capture {label} size must be positive.");
        }

        if (!HelperSecurity.IsSha256(artifact.Sha256))
        {
            throw new InvalidDataException($"Capture {label} sha256 must be a 64-character hexadecimal digest.");
        }

        if (artifact.Urls.Count == 0)
        {
            throw new InvalidDataException($"Capture {label} does not contain a URL.");
        }

        foreach (var rawUrl in artifact.Urls)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)
                || !Uri.TryCreate(manifestUri, rawUrl.Trim(), out var resolved))
            {
                throw new InvalidDataException($"Capture {label} URL is invalid: {rawUrl}");
            }

            HelperSecurity.EnsureTrustedDownloadUri(resolved, $"capture {label}");
        }
    }

    public static void ValidatePorts(IReadOnlyList<int> ports)
    {
        if (ports.Count == 0 || ports.Count > MaxConfiguredPorts)
        {
            throw new InvalidDataException($"Capture manifest ports must contain between 1 and {MaxConfiguredPorts} UDP port entries.");
        }

        foreach (var port in ports)
        {
            if (port is < 1 or > 65535)
            {
                throw new InvalidDataException($"Capture manifest port is out of valid UDP range (1..65535): {port}.");
            }
        }
    }

    public static bool IsSafeDatamineVersion(string value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > 64
            || value is "." or ".."
            || value.Contains("..", StringComparison.Ordinal)
            || value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || value.Contains(Path.DirectorySeparatorChar)
            || value.Contains(Path.AltDirectorySeparatorChar))
        {
            return false;
        }

        return value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_');
    }

    public static bool IsSafeTaskId(string? value)
    {
        return !string.IsNullOrWhiteSpace(value)
            && value.Length <= 64
            && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');
    }

    public static string BuildEngineArguments(
        string taskDir,
        string taskId,
        string region,
        string mode,
        string? dataminePath,
        string? napPath = null,
        IReadOnlyList<int>? ports = null)
    {
        if (!IsSafeTaskId(taskId))
        {
            throw new InvalidDataException($"Capture task id is invalid: {taskId}.");
        }

        if (!CaptureRegions.TryNormalize(region, out var normalizedRegion))
        {
            throw new InvalidDataException($"Capture region is invalid: {region}.");
        }

        if (!CaptureModes.TryNormalize(mode, out var normalizedMode))
        {
            throw new InvalidDataException($"Capture mode is invalid: {mode}.");
        }

        var escapedTaskDir = EscapeArgumentValue(Path.GetFullPath(taskDir));
        var arguments = $"bridge --task-dir \"{escapedTaskDir}\" --task-id {taskId} --region {normalizedRegion} --mode {normalizedMode}";
        if (!string.IsNullOrWhiteSpace(dataminePath))
        {
            var escapedDatamine = EscapeArgumentValue(Path.GetFullPath(dataminePath));
            arguments += $" --datamine \"{escapedDatamine}\"";
        }

        if (!string.IsNullOrWhiteSpace(napPath))
        {
            var escapedNap = EscapeArgumentValue(Path.GetFullPath(napPath));
            arguments += $" --nap \"{escapedNap}\"";
        }

        if (ports is { Count: > 0 })
        {
            ValidatePorts(ports);
            var distinctPorts = ports.Distinct().ToList();
            arguments += $" --ports {string.Join(",", distinctPorts)}";
        }

        return arguments;
    }

    public static async Task<List<CaptureInstalledFile>> ExtractZipSafeAsync(
        string packagePath,
        string destination,
        string expectedEntry,
        long declaredExpandedSize,
        CancellationToken token)
    {
        if (!HelperSecurity.IsSafeEntryName(expectedEntry))
        {
            throw new InvalidDataException("Capture package entry must be a single .exe filename.");
        }

        var rootFull = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var maxExpandedBytes = Math.Max(checked(Math.Max(declaredExpandedSize, 0L) * 2L), 512L * 1024 * 1024);

        using var archive = ZipFile.OpenRead(packagePath);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var validatedEntries = new List<(ZipArchiveEntry Entry, string RelativePath, string TargetPath, bool IsDirectory)>();

        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(entry.FullName))
            {
                throw new InvalidDataException("Capture package contains an empty archive entry.");
            }

            if (entry.FullName.Contains(':')
                || entry.FullName.StartsWith('/')
                || entry.FullName.StartsWith('\\')
                || Path.IsPathRooted(entry.FullName))
            {
                throw new InvalidDataException($"Capture package entry escapes target directory: {entry.FullName}");
            }

            var rawSegments = entry.FullName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (rawSegments.Any(segment => segment is "." or ".."))
            {
                throw new InvalidDataException($"Capture package entry contains traversal segment: {entry.FullName}");
            }

            var targetPath = HelperSecurity.ResolvePathWithinRoot(rootFull, entry.FullName);
            var isDirectory = string.IsNullOrEmpty(entry.Name)
                || entry.FullName.EndsWith('/')
                || entry.FullName.EndsWith('\\');
            var relativePath = HelperSecurity.NormalizeRelativePath(entry.FullName).TrimEnd('/');
            if (!isDirectory)
            {
                if (relativePath.Equals(InstallReceiptFileName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Capture package contains reserved filename: {relativePath}");
                }

                if (!seenFiles.Add(relativePath))
                {
                    throw new InvalidDataException($"Capture package contains duplicate file path: {entry.FullName}");
                }
            }

            validatedEntries.Add((entry, relativePath, targetPath, isDirectory));
        }

        var normalizedExpectedEntry = HelperSecurity.NormalizeRelativePath(expectedEntry);
        if (!seenFiles.Contains(normalizedExpectedEntry))
        {
            throw new InvalidDataException($"Capture package does not contain declared entry: {expectedEntry}");
        }

        var extractedFiles = new List<CaptureInstalledFile>();
        long totalExtracted = 0;
        var buffer = new byte[128 * 1024];

        foreach (var (entry, relativePath, targetPath, isDirectory) in validatedEntries)
        {
            token.ThrowIfCancellationRequested();
            if (isDirectory)
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long entryBytes = 0;

            await using (var input = entry.Open())
            await using (var output = new FileStream(
                targetPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 128 * 1024,
                useAsync: true))
            {
                while (true)
                {
                    var read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), token);
                    if (read <= 0)
                    {
                        break;
                    }

                    entryBytes = checked(entryBytes + read);
                    totalExtracted = checked(totalExtracted + read);
                    if (totalExtracted > maxExpandedBytes)
                    {
                        throw new InvalidDataException("Capture package expanded size exceeds safety limit.");
                    }

                    hasher.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                }

                await output.FlushAsync(token);
            }

            extractedFiles.Add(new CaptureInstalledFile
            {
                Path = relativePath,
                Size = entryBytes,
                Sha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant(),
            });
        }

        return extractedFiles;
    }

    public static async Task<CaptureInstallReceipt> VerifyInstalledEngineAsync(
        string installDir,
        CapturePackage expectedPackage,
        string expectedEngineVersion,
        CancellationToken token)
    {
        if (!Directory.Exists(installDir))
        {
            throw new InvalidDataException("Capture engine directory does not exist.");
        }

        var receiptPath = HelperSecurity.ResolvePathWithinRoot(installDir, InstallReceiptFileName);
        if (!File.Exists(receiptPath))
        {
            throw new InvalidDataException("Capture engine install receipt is missing.");
        }

        var receiptJson = await File.ReadAllTextAsync(receiptPath, token);
        var receipt = JsonSerializer.Deserialize(receiptJson, CaptureJsonContext.Default.CaptureInstallReceipt)
            ?? throw new InvalidDataException("Capture engine install receipt is invalid.");

        if (!string.Equals(receipt.EngineVersion, expectedEngineVersion, StringComparison.Ordinal)
            || !string.Equals(receipt.PackageId, expectedPackage.Id, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(receipt.PackageSha256, expectedPackage.Sha256, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(receipt.Entry, expectedPackage.Entry, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Capture engine install receipt does not match manifest metadata.");
        }

        if (receipt.Files.Count == 0)
        {
            throw new InvalidDataException("Capture engine install receipt contains no file entries.");
        }

        var expectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in receipt.Files)
        {
            token.ThrowIfCancellationRequested();
            var normalized = HelperSecurity.NormalizeRelativePath(file.Path);
            if (!expectedPaths.Add(normalized))
            {
                throw new InvalidDataException($"Capture engine receipt contains duplicate file: {file.Path}");
            }

            if (file.Size < 0 || !HelperSecurity.IsSha256(file.Sha256))
            {
                throw new InvalidDataException($"Capture engine receipt metadata is invalid: {file.Path}");
            }

            var fullPath = HelperSecurity.ResolvePathWithinRoot(installDir, normalized);
            if (!File.Exists(fullPath))
            {
                throw new InvalidDataException($"Capture engine file is missing: {normalized}");
            }

            if (new FileInfo(fullPath).Length != file.Size)
            {
                throw new InvalidDataException($"Capture engine file size mismatch: {normalized}");
            }

            await VerifyFileSha256Async(fullPath, file.Sha256, $"Capture engine file checksum mismatch: {normalized}", token);
        }

        var normalizedEntry = HelperSecurity.NormalizeRelativePath(expectedPackage.Entry);
        if (!expectedPaths.Contains(normalizedEntry))
        {
            throw new InvalidDataException($"Capture engine receipt does not declare entry: {expectedPackage.Entry}");
        }

        foreach (var existingFile in Directory.EnumerateFiles(installDir, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            var relative = HelperSecurity.NormalizeRelativePath(Path.GetRelativePath(installDir, existingFile));
            if (!expectedPaths.Contains(relative)
                && !relative.Equals(InstallReceiptFileName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Capture engine directory contains unexpected file: {relative}");
            }
        }

        return receipt;
    }

    public static async Task VerifyInstalledDatamineAsync(
        string dataminePath,
        CaptureDatamine expectedDatamine,
        CancellationToken token)
    {
        if (!File.Exists(dataminePath))
        {
            throw new InvalidDataException("Capture datamine file is missing.");
        }

        if (new FileInfo(dataminePath).Length != expectedDatamine.Size)
        {
            throw new InvalidDataException("Capture datamine size mismatch.");
        }

        await VerifyFileSha256Async(dataminePath, expectedDatamine.Sha256, "Capture datamine checksum mismatch.", token);
        var bytes = await File.ReadAllBytesAsync(dataminePath, token);
        using var _ = JsonDocument.Parse(bytes);
    }

    public static async Task VerifyInstalledNapAsync(
        string napPath,
        CaptureDatamine expectedNap,
        CancellationToken token)
    {
        if (!File.Exists(napPath))
        {
            throw new InvalidDataException("Capture nap file is missing.");
        }

        if (new FileInfo(napPath).Length != expectedNap.Size)
        {
            throw new InvalidDataException("Capture nap size mismatch.");
        }

        await VerifyFileSha256Async(napPath, expectedNap.Sha256, "Capture nap checksum mismatch.", token);
        var bytes = await File.ReadAllBytesAsync(napPath, token);
        using var doc = JsonDocument.Parse(bytes);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
        {
            throw new InvalidDataException("Capture nap file must be a non-empty JSON array.");
        }
    }

    public static async Task<VerifiedCaptureSnapshot> ReadAndVerifySnapshotAsync(
        string taskDir,
        string? snapshotFile,
        string? expectedSha256,
        CancellationToken token)
    {
        if (!string.Equals(snapshotFile, SnapshotFileName, StringComparison.Ordinal))
        {
            throw new CaptureFailureException(
                "snapshot_file_invalid",
                "snapshot",
                "抓包快照文件名不合法",
                $"抓包引擎声明了非法快照文件名：{snapshotFile ?? "(empty)"}。",
                "已拒绝加载该快照，本地库存未受影响；请重试或更新抓包引擎。",
                retryable: true);
        }

        if (string.IsNullOrWhiteSpace(expectedSha256) || !HelperSecurity.IsSha256(expectedSha256))
        {
            throw new CaptureFailureException(
                "snapshot_sha256_mismatch",
                "snapshot",
                "抓包快照校验摘要无效",
                "抓包状态文件未提供有效的 SHA-256 校验值。",
                "已拒绝加载该快照，本地库存未受影响；请重试抓包。",
                retryable: true);
        }

        string snapshotPath;
        try
        {
            snapshotPath = HelperSecurity.ResolvePathWithinRoot(taskDir, SnapshotFileName);
        }
        catch (Exception ex)
        {
            throw new CaptureFailureException(
                "snapshot_file_invalid",
                "snapshot",
                "抓包快照路径越界",
                "抓包快照路径不在任务目录内，已被安全拦截。",
                "已拒绝加载该快照，本地库存未受影响。",
                retryable: true,
                innerException: ex);
        }

        if (!File.Exists(snapshotPath))
        {
            throw new CaptureFailureException(
                "snapshot_missing",
                "snapshot",
                "抓包快照文件缺失",
                "抓包引擎报告快照就绪，但任务目录中未找到 snapshot.json。",
                "请重新启动抓包；如持续发生，请打开日志目录排查。",
                retryable: true);
        }

        var fileInfo = new FileInfo(snapshotPath);
        if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0 || fileInfo.LinkTarget is not null)
        {
            throw new CaptureFailureException(
                "snapshot_file_invalid",
                "snapshot",
                "抓包快照路径不安全",
                "抓包快照文件是符号链接或重解析点，已被安全拦截。",
                "已拒绝加载该快照，本地库存未受影响。",
                retryable: false);
        }

        if (fileInfo.Length <= 0)
        {
            throw new CaptureFailureException(
                "snapshot_json_invalid",
                "snapshot",
                "抓包快照为空",
                "抓包引擎生成的 snapshot.json 文件为空。",
                "已拒绝加载该快照，本地库存未受影响；请重试抓包。",
                retryable: true);
        }

        if (fileInfo.Length > MaxSnapshotBytes)
        {
            throw new CaptureFailureException(
                "snapshot_too_large",
                "snapshot",
                "抓包快照超过安全大小限制",
                $"抓包快照大小为 {fileInfo.Length} 字节，超过 {MaxSnapshotBytes / (1024 * 1024)} MB 安全上限。",
                "已拒绝加载该快照，本地库存未受影响；请检查抓包引擎版本。",
                retryable: true,
                new Dictionary<string, string> { ["snapshotBytes"] = fileInfo.Length.ToString() });
        }

        byte[] bytes;
        await using (var stream = new FileStream(
            snapshotPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 64 * 1024,
            useAsync: true))
        await using (var memory = new MemoryStream((int)Math.Min(fileInfo.Length, MaxSnapshotBytes)))
        {
            var buffer = new byte[64 * 1024];
            long totalRead = 0;
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token);
                if (read <= 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > MaxSnapshotBytes)
                {
                    throw new CaptureFailureException(
                        "snapshot_too_large",
                        "snapshot",
                        "抓包快照超过安全大小限制",
                        $"抓包快照读取超过 {MaxSnapshotBytes / (1024 * 1024)} MB 安全上限。",
                        "已拒绝加载该快照，本地库存未受影响。",
                        retryable: true);
                }

                memory.Write(buffer, 0, read);
            }

            bytes = memory.ToArray();
        }

        if (bytes.Length == 0)
        {
            throw new CaptureFailureException(
                "snapshot_json_invalid",
                "snapshot",
                "抓包快照为空",
                "抓包快照文件无有效内容。",
                "已拒绝加载该快照，本地库存未受影响；请重试抓包。",
                retryable: true);
        }

        var actualHash = SHA256.HashData(bytes);
        var expectedHash = Convert.FromHexString(expectedSha256);
        if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
        {
            throw new CaptureFailureException(
                "snapshot_sha256_mismatch",
                "snapshot",
                "抓包快照完整性校验失败",
                "snapshot.json 的 SHA-256 哈希与状态文件声明不一致，可能被损坏或篡改。",
                "已拒绝加载该快照，本地库存未受影响；请重新抓包。",
                retryable: true);
        }

        JsonElement snapshotElement;
        try
        {
            using var document = JsonDocument.Parse(bytes);
            snapshotElement = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new CaptureFailureException(
                "snapshot_json_invalid",
                "snapshot",
                "抓包快照 JSON 解析失败",
                $"snapshot.json 不是合法的 JSON 文档：{ex.Message}",
                "已拒绝加载该快照，本地库存未受影响；请重新抓包。",
                retryable: true,
                innerException: ex);
        }

        return new VerifiedCaptureSnapshot(
            snapshotElement,
            Convert.ToHexString(actualHash).ToLowerInvariant(),
            bytes.Length);
    }

    public static async Task VerifyFileSha256Async(
        string path,
        string expectedHex,
        string errorMessage,
        CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        var actualHash = await SHA256.HashDataAsync(stream, token);
        var expectedHash = Convert.FromHexString(expectedHex);
        if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
        {
            throw new InvalidDataException(errorMessage);
        }
    }

    private static string EscapeArgumentValue(string path)
    {
        return path.TrimEnd('\\').Replace("\"", "\\\"");
    }
}

internal sealed record VerifiedCaptureSnapshot(
    JsonElement Snapshot,
    string Sha256,
    long SizeBytes);
