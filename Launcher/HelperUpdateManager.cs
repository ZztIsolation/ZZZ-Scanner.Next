using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZZZScannerHelper;

internal static partial class HelperUpdateManager
{
    private const int MaxAttemptsPerSource = 3;

    public static async Task<HelperUpdatePreparation> PrepareAsync(
        Uri manifestUri,
        string currentVersion,
        Func<HelperUpdateProgress, CancellationToken, Task> report,
        CancellationToken token)
    {
        HelperSecurity.EnsureTrustedDownloadUri(manifestUri, "Helper update manifest");
        await report(new HelperUpdateProgress { Stage = "manifest", Message = "正在检查扫描助手更新..." }, token);

        using var http = HelperSecurity.CreateTrustedHttpClient();
        using var manifestResponse = await HelperSecurity.SendWithTrustedRedirectsAsync(
            http,
            manifestUri,
            uri => new HttpRequestMessage(HttpMethod.Get, uri),
            HttpCompletionOption.ResponseContentRead,
            "Helper update manifest",
            token);
        manifestResponse.EnsureSuccessStatusCode();
        var manifest = await JsonSerializer.DeserializeAsync(
            await manifestResponse.Content.ReadAsStreamAsync(token),
            HelperUpdateJsonContext.Default.HelperUpdateManifest,
            token) ?? throw new InvalidDataException("Helper update manifest is empty.");
        ValidateManifest(manifest);

        var current = Version.Parse(currentVersion);
        var available = Version.Parse(manifest.Version);
        if (available <= current)
        {
            return new HelperUpdatePreparation
            {
                UpdateAvailable = false,
                CurrentVersion = currentVersion,
                AvailableVersion = manifest.Version,
            };
        }

        var storage = new HelperStorageManager();
        var stagingRoot = Path.Combine(storage.HelperRoot, ".staging");
        Directory.CreateDirectory(stagingRoot);
        foreach (var stale in Directory.EnumerateFiles(stagingRoot))
        {
            try { File.Delete(stale); } catch { }
        }
        var downloadPath = Path.Combine(stagingRoot, $"helper-{manifest.Version}.exe.download");
        var executablePath = Path.Combine(stagingRoot, $"helper-{manifest.Version}.exe");

        Exception? lastError = null;
        foreach (var value in manifest.PackageUrls)
        {
            var packageUri = new Uri(manifestUri, value);
            HelperSecurity.EnsureTrustedDownloadUri(packageUri, "Helper update package");
            for (var attempt = 1; attempt <= MaxAttemptsPerSource; attempt++)
            {
                try
                {
                    await DownloadAsync(
                        http,
                        packageUri,
                        downloadPath,
                        manifest.Size,
                        manifest.Version,
                        attempt,
                        report,
                        token);
                    await VerifyAsync(downloadPath, manifest.Size, manifest.Sha256, token);
                    if (File.Exists(executablePath))
                    {
                        File.Delete(executablePath);
                    }
                    File.Move(downloadPath, executablePath);
                    await report(new HelperUpdateProgress
                    {
                        Stage = "ready",
                        Message = $"扫描助手 {manifest.Version} 已校验，正在重启...",
                        Version = manifest.Version,
                        TotalBytes = manifest.Size,
                        BytesDownloaded = manifest.Size,
                        Percent = 100,
                        Attempt = attempt,
                        MaxAttempts = MaxAttemptsPerSource,
                    }, token);
                    return new HelperUpdatePreparation
                    {
                        UpdateAvailable = true,
                        CurrentVersion = currentVersion,
                        AvailableVersion = manifest.Version,
                        ExecutablePath = executablePath,
                    };
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lastError = ex;
                    if (ex is InvalidDataException)
                    {
                        try { File.Delete(downloadPath); } catch { }
                    }
                    if (attempt < MaxAttemptsPerSource)
                    {
                        await report(new HelperUpdateProgress
                        {
                            Stage = "retry",
                            Message = $"下载中断，正在重试（{attempt + 1}/{MaxAttemptsPerSource}）...",
                            Version = manifest.Version,
                            BytesDownloaded = File.Exists(downloadPath) ? new FileInfo(downloadPath).Length : 0,
                            TotalBytes = manifest.Size,
                            Attempt = attempt + 1,
                            MaxAttempts = MaxAttemptsPerSource,
                        }, token);
                        await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), token);
                    }
                }
            }
        }

        throw new IOException($"Helper update download failed: {lastError?.Message}", lastError);
    }

    private static async Task DownloadAsync(
        HttpClient http,
        Uri uri,
        string destination,
        long expectedSize,
        string version,
        int attempt,
        Func<HelperUpdateProgress, CancellationToken, Task> report,
        CancellationToken token)
    {
        var existingBytes = File.Exists(destination) ? new FileInfo(destination).Length : 0;
        if (existingBytes < 0 || existingBytes > expectedSize)
        {
            File.Delete(destination);
            existingBytes = 0;
        }
        if (existingBytes == expectedSize)
        {
            return;
        }
        using var response = await HelperSecurity.SendWithTrustedRedirectsAsync(
            http,
            uri,
            hopUri =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, hopUri);
                req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                if (existingBytes > 0)
                {
                    req.Headers.Range = new RangeHeaderValue(existingBytes, null);
                }

                return req;
            },
            HttpCompletionOption.ResponseHeadersRead,
            "Helper update package",
            token);
        response.EnsureSuccessStatusCode();
        var appending = existingBytes > 0 && response.StatusCode == System.Net.HttpStatusCode.PartialContent;
        if (appending && response.Content.Headers.ContentRange?.From != existingBytes)
        {
            throw new InvalidDataException("Helper update resume offset mismatch.");
        }
        if (!appending)
        {
            existingBytes = 0;
        }
        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = new FileStream(
            destination,
            appending ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            128 * 1024,
            true);
        var buffer = new byte[128 * 1024];
        var downloaded = existingBytes;
        var lastReport = Stopwatch.StartNew();
        while (true)
        {
            var read = await input.ReadAsync(buffer, token);
            if (read == 0)
            {
                break;
            }
            await output.WriteAsync(buffer.AsMemory(0, read), token);
            downloaded += read;
            if (downloaded > expectedSize)
            {
                throw new InvalidDataException("Helper update exceeded the manifest size.");
            }
            if (lastReport.ElapsedMilliseconds >= 300 || downloaded == expectedSize)
            {
                await report(new HelperUpdateProgress
                {
                    Stage = "download",
                    Message = "正在下载扫描助手更新...",
                    Version = version,
                    BytesDownloaded = downloaded,
                    TotalBytes = expectedSize,
                    Percent = expectedSize > 0 ? Math.Clamp(downloaded * 100d / expectedSize, 0, 100) : null,
                    Attempt = attempt,
                    MaxAttempts = MaxAttemptsPerSource,
                }, token);
                lastReport.Restart();
            }
        }
        await output.FlushAsync(token);
    }

    private static async Task VerifyAsync(string path, long expectedSize, string expectedSha256, CancellationToken token)
    {
        if (new FileInfo(path).Length != expectedSize)
        {
            throw new InvalidDataException("Helper update size mismatch.");
        }
        await using var stream = File.OpenRead(path);
        var actual = await SHA256.HashDataAsync(stream, token);
        var expected = Convert.FromHexString(expectedSha256);
        if (!CryptographicOperations.FixedTimeEquals(actual, expected))
        {
            throw new InvalidDataException("Helper update SHA-256 mismatch.");
        }
    }

    private static void ValidateManifest(HelperUpdateManifest manifest)
    {
        if (manifest.SchemaVersion != 1
            || !Version.TryParse(manifest.Version, out _)
            || manifest.PackageUrls.Count == 0
            || manifest.Size <= 0
            || manifest.Sha256.Length != 64
            || manifest.Sha256.Any(ch => !Uri.IsHexDigit(ch)))
        {
            throw new InvalidDataException("Helper update manifest is invalid.");
        }
    }

    [JsonSerializable(typeof(HelperUpdateManifest))]
    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
    private sealed partial class HelperUpdateJsonContext : JsonSerializerContext
    {
    }
}

internal sealed class HelperUpdateManifest
{
    public int SchemaVersion { get; set; }
    public string Version { get; set; } = "";
    public List<string> PackageUrls { get; set; } = [];
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
}

internal sealed class HelperUpdateProgress
{
    public string RequestId { get; set; } = "";
    public string Stage { get; set; } = "";
    public string Message { get; set; } = "";
    public string Version { get; set; } = "";
    public long? BytesDownloaded { get; set; }
    public long? TotalBytes { get; set; }
    public double? Percent { get; set; }
    public int? Attempt { get; set; }
    public int? MaxAttempts { get; set; }
}

internal sealed class HelperUpdatePreparation
{
    public bool UpdateAvailable { get; set; }
    public string CurrentVersion { get; set; } = "";
    public string AvailableVersion { get; set; } = "";
    public string ExecutablePath { get; set; } = "";
}

internal sealed class HelperUpdateResponse
{
    public string RequestId { get; set; } = "";
    public bool UpdateAvailable { get; set; }
    public string CurrentVersion { get; set; } = "";
    public string AvailableVersion { get; set; } = "";
    public bool Restarting { get; set; }
}
