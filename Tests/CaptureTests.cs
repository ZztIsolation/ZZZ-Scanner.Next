using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ZZZScannerHelper;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    private static readonly UTF8Encoding TestUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static Task TestCaptureManifestValidationAsync()
    {
        var manifestUri = new Uri("https://zzzcaculator.top/downloads/zzz-scanner/capture-manifest.json");
        var helperVersion = new Version(1, 4, 0);

        var valid = ValidCaptureManifest();
        CaptureSecurity.ValidateManifest(valid, manifestUri, helperVersion);

        var withDatamine = ValidCaptureManifest();
        withDatamine.Datamine = new CaptureDatamine
        {
            Version = "3.4.0",
            Urls = ["https://zzzcaculator.top/downloads/zzz-scanner/datamine-3.4.0.json"],
            Sha256 = new string('b', 64),
            Size = 512,
        };
        CaptureSecurity.ValidateManifest(withDatamine, manifestUri, helperVersion);

        var updating = ValidCaptureManifest();
        updating.Status = CaptureManifestStatuses.Updating;
        updating.StatusMessage = "游戏刚更新，正在适配新版本协议。";
        CaptureSecurity.ValidateManifest(updating, manifestUri, helperVersion);

        var disabledNoPackage = ValidCaptureManifest();
        disabledNoPackage.Status = CaptureManifestStatuses.Disabled;
        disabledNoPackage.StatusMessage = "临时下线维护。";
        disabledNoPackage.Package = null;
        CaptureSecurity.ValidateManifest(disabledNoPackage, manifestUri, helperVersion);

        AssertThrows<InvalidDataException>(() =>
        {
            var invalid = ValidCaptureManifest();
            invalid.SchemaVersion = 2;
            CaptureSecurity.ValidateManifest(invalid, manifestUri, helperVersion);
        });

        AssertThrows<InvalidDataException>(() =>
        {
            var invalid = ValidCaptureManifest();
            invalid.Status = "maintenance";
            CaptureSecurity.ValidateManifest(invalid, manifestUri, helperVersion);
        });

        AssertThrows<InvalidOperationException>(() =>
        {
            var invalid = ValidCaptureManifest();
            invalid.LauncherMinVersion = "1.5.0";
            CaptureSecurity.ValidateManifest(invalid, manifestUri, helperVersion);
        });

        AssertThrows<InvalidOperationException>(() =>
            CaptureSecurity.ValidateManifest(
                ValidCaptureManifest(),
                new Uri("http://evil.example/downloads/zzz-scanner/capture-manifest.json"),
                helperVersion));

        AssertThrows<InvalidOperationException>(() =>
        {
            var invalid = ValidCaptureManifest();
            invalid.Package!.PackageUrls = ["http://evil.example/zzz-capture-engine.zip"];
            CaptureSecurity.ValidateManifest(invalid, manifestUri, helperVersion);
        });

        AssertThrows<InvalidOperationException>(() =>
        {
            var invalid = ValidCaptureManifest();
            invalid.Package!.PackageUrls = ["file:///C:/temp/zzz-capture-engine.zip"];
            CaptureSecurity.ValidateManifest(invalid, manifestUri, helperVersion);
        });

        AssertThrows<InvalidOperationException>(() =>
        {
            var invalid = ValidCaptureManifest();
            invalid.Datamine = new CaptureDatamine
            {
                Version = "3.4.0",
                Urls = ["http://evil.example/datamine.json"],
                Sha256 = new string('c', 64),
                Size = 100,
            };
            CaptureSecurity.ValidateManifest(invalid, manifestUri, helperVersion);
        });

        AssertThrows<InvalidDataException>(() =>
        {
            var invalid = ValidCaptureManifest();
            invalid.Package!.Sha256 = "not-a-valid-sha256";
            CaptureSecurity.ValidateManifest(invalid, manifestUri, helperVersion);
        });

        AssertThrows<InvalidDataException>(() =>
        {
            var invalid = ValidCaptureManifest();
            invalid.EngineVersion = "../1.0.0";
            CaptureSecurity.ValidateManifest(invalid, manifestUri, helperVersion);
        });

        AssertThrows<InvalidDataException>(() =>
        {
            var invalid = ValidCaptureManifest();
            invalid.Package!.Entry = "../zzz-capture-engine.exe";
            CaptureSecurity.ValidateManifest(invalid, manifestUri, helperVersion);
        });

        AssertThrows<InvalidDataException>(() =>
        {
            var invalid = ValidCaptureManifest();
            invalid.Package!.Entry = "bin/zzz-capture-engine.exe";
            CaptureSecurity.ValidateManifest(invalid, manifestUri, helperVersion);
        });

        AssertThrows<InvalidDataException>(() =>
        {
            var invalid = ValidCaptureManifest();
            invalid.Package!.Entry = "zzz-capture-engine.bat";
            CaptureSecurity.ValidateManifest(invalid, manifestUri, helperVersion);
        });

        AssertThrows<InvalidDataException>(() =>
        {
            var invalid = ValidCaptureManifest();
            invalid.Support!.MinWindowsBuild = 18363;
            CaptureSecurity.ValidateManifest(invalid, manifestUri, helperVersion);
        });

        AssertThrows<InvalidDataException>(() =>
        {
            var invalid = ValidCaptureManifest();
            invalid.Support!.Architectures = ["arm64"];
            CaptureSecurity.ValidateManifest(invalid, manifestUri, helperVersion);
        });

        AssertThrows<InvalidDataException>(() =>
        {
            var invalid = ValidCaptureManifest();
            invalid.Package!.ExpandedSize = invalid.Package.Size - 1;
            CaptureSecurity.ValidateManifest(invalid, manifestUri, helperVersion);
        });

        return Task.CompletedTask;
    }

    private static async Task TestCaptureSystemSupportAndZipSlipAsync()
    {
        var oldWin10 = CaptureSecurity.EvaluateSystemSupport(
            new CaptureSystemInfo(true, 18363, Architecture.X64, Architecture.X64));
        AssertTrue(!oldWin10.Supported);
        AssertStringEqual("unsupported_os", oldWin10.UnsupportedCode);
        AssertStringEqual(
            "当前 Windows 版本低于 10 (2004 / Build 19041)，不支持原生 pktmon 抓包，请使用屏幕扫描（OCR）。",
            oldWin10.UnsupportedReason);

        var win10_2004 = CaptureSecurity.EvaluateSystemSupport(
            new CaptureSystemInfo(true, 19041, Architecture.X64, Architecture.X64));
        AssertTrue(win10_2004.Supported);
        AssertTrue(win10_2004.UnsupportedReason is null);

        var arm64 = CaptureSecurity.EvaluateSystemSupport(
            new CaptureSystemInfo(true, 22621, Architecture.Arm64, Architecture.X64));
        AssertTrue(!arm64.Supported);
        AssertStringEqual("unsupported_arch", arm64.UnsupportedCode);

        var root = Path.Combine(Path.GetTempPath(), "zzz-capture-zipslip-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var slipZip = Path.Combine(root, "slip.zip");
            using (var archive = ZipFile.Open(slipZip, ZipArchiveMode.Create))
            {
                WriteEntry(archive, "zzz-capture-engine.exe", "ok");
                WriteEntry(archive, "../escaped.exe", "evil");
            }

            var slipTarget = Path.Combine(root, "out-slip");
            Directory.CreateDirectory(slipTarget);
            await AssertThrowsAsync<InvalidDataException>(() =>
                CaptureSecurity.ExtractZipSafeAsync(slipZip, slipTarget, "zzz-capture-engine.exe", 1024, CancellationToken.None));
            AssertTrue(!File.Exists(Path.Combine(root, "escaped.exe")));

            var rootedZip = Path.Combine(root, "rooted.zip");
            using (var archive = ZipFile.Open(rootedZip, ZipArchiveMode.Create))
            {
                WriteEntry(archive, "/zzz-capture-engine.exe", "evil");
            }

            await AssertThrowsAsync<InvalidDataException>(() =>
                CaptureSecurity.ExtractZipSafeAsync(rootedZip, Path.Combine(root, "out-rooted"), "zzz-capture-engine.exe", 1024, CancellationToken.None));

            var missingEntryZip = Path.Combine(root, "missing-entry.zip");
            using (var archive = ZipFile.Open(missingEntryZip, ZipArchiveMode.Create))
            {
                WriteEntry(archive, "other.exe", "not-entry");
            }

            await AssertThrowsAsync<InvalidDataException>(() =>
                CaptureSecurity.ExtractZipSafeAsync(missingEntryZip, Path.Combine(root, "out-missing"), "zzz-capture-engine.exe", 1024, CancellationToken.None));

            var validZip = Path.Combine(root, "valid.zip");
            using (var archive = ZipFile.Open(validZip, ZipArchiveMode.Create))
            {
                WriteEntry(archive, "zzz-capture-engine.exe", "engine-binary");
                WriteEntry(archive, "assets/info.txt", "metadata");
            }

            var validTarget = Path.Combine(root, "out-valid");
            var files = await CaptureSecurity.ExtractZipSafeAsync(validZip, validTarget, "zzz-capture-engine.exe", 1024, CancellationToken.None);
            AssertEqual(2, files.Count);
            AssertTrue(File.Exists(Path.Combine(validTarget, "zzz-capture-engine.exe")));
            AssertTrue(File.Exists(Path.Combine(validTarget, "assets", "info.txt")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task TestCaptureEnsureAndManifestStatusesAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "zzz-capture-ensure-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var zipBytes = CreateCaptureEngineZipBytes("zzz-capture-engine.exe", "fake-capture-engine-v1");
            var zipSha = Sha256Hex(zipBytes);
            var datamineBytes = TestUtf8NoBom.GetBytes("{\"version\":\"3.4.0\",\"seeds\":[]}");
            var datamineSha = Sha256Hex(datamineBytes);

            var manifestUrl = new Uri("https://zzzcaculator.top/downloads/zzz-scanner/capture-manifest.json");
            var packageUrl = "https://zzzcaculator.top/downloads/zzz-scanner/capture/1.0.0/zzz-capture-engine.zip";
            var datamineUrl = "https://zzzcaculator.top/downloads/zzz-scanner/capture/datamine-3.4.0.json";

            var currentManifest = new CaptureManifest
            {
                SchemaVersion = 1,
                LauncherMinVersion = "1.4.0",
                EngineVersion = "1.0.0",
                SupportedGameVersion = "3.4",
                Status = CaptureManifestStatuses.Updating,
                StatusMessage = "游戏 3.5 更新维护中，请稍后再试。",
                Support = new CaptureSupport
                {
                    Os = "windows",
                    Architectures = ["x64"],
                    MinWindowsBuild = 19041,
                },
                Package = new CapturePackage
                {
                    Id = "win-x64-pktmon",
                    PackageUrls = [packageUrl],
                    Sha256 = zipSha,
                    Size = zipBytes.Length,
                    ExpandedSize = Math.Max(zipBytes.Length, 1024),
                    Entry = "zzz-capture-engine.exe",
                },
                Datamine = new CaptureDatamine
                {
                    Version = "3.4.0",
                    Urls = [datamineUrl],
                    Sha256 = datamineSha,
                    Size = datamineBytes.Length,
                },
            };

            var packageDownloads = 0;
            var corruptPackage = false;
            using var handler = new MockCaptureHttpHandler(request =>
            {
                var uri = request.RequestUri!.AbsoluteUri;
                if (uri == manifestUrl.AbsoluteUri)
                {
                    var json = JsonSerializer.Serialize(currentManifest, CaptureJsonContext.Default.CaptureManifest);
                    return MockCaptureHttpHandler.BytesResponse(TestUtf8NoBom.GetBytes(json), "application/json");
                }

                if (uri == packageUrl)
                {
                    Interlocked.Increment(ref packageDownloads);
                    var payload = corruptPackage ? TestUtf8NoBom.GetBytes("corrupted-zip-data") : zipBytes;
                    return MockCaptureHttpHandler.BytesResponse(payload, "application/zip");
                }

                if (uri == datamineUrl)
                {
                    return MockCaptureHttpHandler.BytesResponse(datamineBytes, "application/json");
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            using var http = new HttpClient(handler);

            using var oldOsManager = new CaptureProcessManager(new CaptureManagerOptions
            {
                CaptureRoot = Path.Combine(root, "old-os"),
                ResolveManifestUrl = () => manifestUrl,
                HttpClient = http,
                SystemInfoProvider = () => new CaptureSystemInfo(true, 18363, Architecture.X64, Architecture.X64),
            });
            var oldOsResult = await oldOsManager.EnsureCaptureAsync(
                "req-old-os",
                forceRepair: false,
                (_, _) => Task.CompletedTask,
                CancellationToken.None);
            AssertTrue(!oldOsResult.Ready);
            AssertTrue(!oldOsResult.Supported);
            AssertStringEqual(CaptureSecurity.UnsupportedWindowsBuildReason, oldOsResult.UnsupportedReason);
            AssertEqual(0, packageDownloads);

            using var manager = new CaptureProcessManager(new CaptureManagerOptions
            {
                CaptureRoot = root,
                ResolveManifestUrl = () => manifestUrl,
                HttpClient = http,
                SystemInfoProvider = () => new CaptureSystemInfo(true, 19045, Architecture.X64, Architecture.X64),
            });

            var updatingResult = await manager.EnsureCaptureAsync(
                "req-updating",
                forceRepair: false,
                (_, _) => Task.CompletedTask,
                CancellationToken.None);
            AssertTrue(!updatingResult.Ready);
            AssertStringEqual(CaptureManifestStatuses.Updating, updatingResult.ManifestStatus);
            AssertEqual("游戏 3.5 更新维护中，请稍后再试。", updatingResult.ManifestMessage);
            AssertEqual(0, packageDownloads);

            currentManifest.Status = CaptureManifestStatuses.Ready;
            currentManifest.StatusMessage = "";

            var progressStages = new List<string>();
            var readyResult = await manager.EnsureCaptureAsync(
                "req-ready-1",
                forceRepair: false,
                (progress, _) =>
                {
                    progressStages.Add(progress.Stage);
                    return Task.CompletedTask;
                },
                CancellationToken.None);
            AssertTrue(readyResult.Ready);
            AssertTrue(readyResult.Supported);
            AssertStringEqual("1.0.0", readyResult.EngineVersion);
            AssertStringEqual("1.0.0", readyResult.InstalledVersion);
            AssertStringEqual("3.4", readyResult.SupportedGameVersion);
            AssertStringEqual(CaptureManifestStatuses.Ready, readyResult.ManifestStatus);
            AssertEqual(1, packageDownloads);
            AssertTrue(progressStages.Contains("manifest"));
            AssertTrue(progressStages.Contains("download"));
            AssertTrue(progressStages.Contains("checksum"));
            AssertTrue(progressStages.Contains("extract"));
            AssertTrue(progressStages.Contains("ready"));

            var installedExe = Path.Combine(root, "capture", "1.0.0", "zzz-capture-engine.exe");
            AssertTrue(File.Exists(installedExe));
            AssertTrue(File.Exists(Path.Combine(root, "capture", ".datamine", "3.4.0", "datamine.json")));
            AssertTrue(!Directory.Exists(Path.Combine(root, "scanners")));

            // Second ensure uses verified local cache without re-downloading.
            var cachedResult = await manager.EnsureCaptureAsync(
                "req-ready-2",
                forceRepair: false,
                (_, _) => Task.CompletedTask,
                CancellationToken.None);
            AssertTrue(cachedResult.Ready);
            AssertEqual(1, packageDownloads);

            // Tampering with the installed engine triggers automatic repair and re-download.
            await File.WriteAllTextAsync(installedExe, "tampered-binary", TestUtf8NoBom);
            var repairStages = new List<string>();
            var repairedResult = await manager.EnsureCaptureAsync(
                "req-repair",
                forceRepair: false,
                (progress, _) =>
                {
                    repairStages.Add(progress.Stage);
                    return Task.CompletedTask;
                },
                CancellationToken.None);
            AssertTrue(repairedResult.Ready);
            AssertEqual(2, packageDownloads);
            AssertTrue(repairStages.Contains("repair"));
            AssertEqual("fake-capture-engine-v1", await File.ReadAllTextAsync(installedExe));

            // Corrupted remote download is rejected on forceRepair.
            corruptPackage = true;
            await AssertThrowsAsync<CaptureFailureException>(() => manager.EnsureCaptureAsync(
                "req-corrupt",
                forceRepair: true,
                (_, _) => Task.CompletedTask,
                CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task TestCaptureProcessManagerOnceAndLiveAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "zzz-capture-sm-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
            var tasksRoot = Path.Combine(root, "capture-tasks");
            Directory.CreateDirectory(tasksRoot);

            // Pre-populate 2 stale (>24h) and 3 recent task directories to verify pruning.
            var staleOld1 = Path.Combine(tasksRoot, "stale-old-1");
            var staleOld2 = Path.Combine(tasksRoot, "stale-old-2");
            var recent1 = Path.Combine(tasksRoot, "recent-1");
            var recent2 = Path.Combine(tasksRoot, "recent-2");
            var recent3 = Path.Combine(tasksRoot, "recent-3");
            foreach (var dir in new[] { staleOld1, staleOld2, recent1, recent2, recent3 })
            {
                Directory.CreateDirectory(dir);
            }

            Directory.SetLastWriteTimeUtc(staleOld1, now.AddHours(-30).UtcDateTime);
            Directory.SetLastWriteTimeUtc(staleOld2, now.AddHours(-25).UtcDateTime);
            Directory.SetLastWriteTimeUtc(recent1, now.AddMinutes(-30).UtcDateTime);
            Directory.SetLastWriteTimeUtc(recent2, now.AddMinutes(-20).UtcDateTime);
            Directory.SetLastWriteTimeUtc(recent3, now.AddMinutes(-10).UtcDateTime);

            var launcher = new FakeCaptureProcessLauncher();
            using var setup = await CreateReadyCaptureManagerAsync(root, launcher, () => now);
            var manager = setup.Manager;

            var statuses = new ConcurrentQueue<CaptureStatusEvent>();
            var snapshots = new ConcurrentQueue<CaptureSnapshotEvent>();
            var errors = new ConcurrentQueue<CaptureErrorMessage>();
            var onceDone = new TaskCompletionSource<CaptureSnapshotEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

            manager.OnStatus = (evt, _) =>
            {
                statuses.Enqueue(evt);
                return Task.CompletedTask;
            };
            manager.OnSnapshot = (evt, _) =>
            {
                snapshots.Enqueue(evt);
                onceDone.TrySetResult(evt);
                return Task.CompletedTask;
            };
            manager.OnError = (err, _) =>
            {
                errors.Enqueue(err);
                return Task.CompletedTask;
            };

            // 1. ONCE MODE
            var onceHandle = new FakeCaptureProcessHandle();
            string? initialLeaseContent = null;
            launcher.OnStart = request =>
            {
                AssertTrue(request.UseShellExecute);
                AssertEqual("runas", request.Verb);
                AssertTrue(request.Arguments.Contains("bridge --task-dir ", StringComparison.Ordinal));
                AssertTrue(request.Arguments.Contains($"--task-id {request.TaskId}", StringComparison.Ordinal));
                AssertTrue(request.Arguments.Contains("--region CN", StringComparison.Ordinal));
                AssertTrue(request.Arguments.Contains("--mode once", StringComparison.Ordinal));
                AssertTrue(request.Arguments.Contains("--datamine ", StringComparison.Ordinal));

                var leasePath = Path.Combine(request.TaskDirectory, "lease");
                AssertTrue(File.Exists(leasePath));
                var leaseBytes = File.ReadAllBytes(leasePath);
                // Ensure UTF-8 without BOM
                AssertTrue(!(leaseBytes.Length >= 3 && leaseBytes[0] == 0xEF && leaseBytes[1] == 0xBB && leaseBytes[2] == 0xBF));
                initialLeaseContent = TestUtf8NoBom.GetString(leaseBytes);
                AssertEqual(request.TaskId, initialLeaseContent);
                return onceHandle;
            };

            var startedOnce = await manager.StartCaptureAsync(
                "req-once",
                CaptureModes.Once,
                CaptureRegions.CN,
                () => false,
                CancellationToken.None);
            AssertTrue(manager.IsCaptureActive);
            AssertEqual(CaptureModes.Once, startedOnce.Mode);
            AssertEqual(CaptureRegions.CN, startedOnce.Region);

            // Verify task directory pruning: stale (>24h) removed, max 3 recent kept (new + 2 newest recent).
            var remainingTaskDirs = Directory.EnumerateDirectories(tasksRoot).Select(Path.GetFileName).ToList();
            AssertEqual(3, remainingTaskDirs.Count);
            AssertTrue(!Directory.Exists(staleOld1));
            AssertTrue(!Directory.Exists(staleOld2));
            AssertTrue(!Directory.Exists(recent1));
            AssertTrue(Directory.Exists(recent2));
            AssertTrue(Directory.Exists(recent3));

            var onceTaskDir = Path.Combine(tasksRoot, startedOnce.TaskId);
            var leaseFile = Path.Combine(onceTaskDir, "lease");
            var leaseWriteBefore = File.GetLastWriteTimeUtc(leaseFile);
            await Task.Delay(160);
            AssertTrue(File.GetLastWriteTimeUtc(leaseFile) >= leaseWriteBefore);
            AssertEqual(startedOnce.TaskId, await File.ReadAllTextAsync(leaseFile));

            // Write invalid protocolVersion & mismatched taskId -> must be ignored.
            WriteStatusJson(onceTaskDir, new CaptureEngineStatus
            {
                ProtocolVersion = 2,
                TaskId = startedOnce.TaskId,
                Seq = 1,
                Phase = CapturePhases.WaitingLogin,
                Message = "bad-protocol",
            });
            await Task.Delay(80);
            AssertEqual(0, statuses.Count);

            WriteStatusJson(onceTaskDir, new CaptureEngineStatus
            {
                ProtocolVersion = 1,
                TaskId = "wrong-task-id",
                Seq = 1,
                Phase = CapturePhases.WaitingLogin,
                Message = "wrong-task",
            });
            await Task.Delay(80);
            AssertEqual(0, statuses.Count);

            // Write valid waiting_login seq=1, then duplicate seq=1 -> only 1 status event.
            WriteStatusJson(onceTaskDir, new CaptureEngineStatus
            {
                ProtocolVersion = 1,
                TaskId = startedOnce.TaskId,
                Seq = 1,
                Phase = CapturePhases.WaitingLogin,
                Message = "等待游戏登录...",
            });
            await WaitUntilAsync(() => statuses.Count >= 1, TimeSpan.FromSeconds(3));
            WriteStatusJson(onceTaskDir, new CaptureEngineStatus
            {
                ProtocolVersion = 1,
                TaskId = startedOnce.TaskId,
                Seq = 1,
                Phase = CapturePhases.WaitingLogin,
                Message = "duplicate-seq",
            });
            await Task.Delay(80);
            AssertEqual(1, statuses.Count);

            // Write valid snapshot.json and succeeded status.
            var snapshot1Text = "{\"format\":\"zzz-calculator-account-snapshot\",\"version\":1,\"discs\":[{\"id\":\"d1\"}]}";
            var snapshot1Sha = WriteSnapshotJson(onceTaskDir, snapshot1Text);
            WriteStatusJson(onceTaskDir, new CaptureEngineStatus
            {
                ProtocolVersion = 1,
                TaskId = startedOnce.TaskId,
                Seq = 2,
                Phase = CapturePhases.Succeeded,
                Message = "抓包完成",
                SnapshotSeq = 1,
                SnapshotFile = "snapshot.json",
                SnapshotSha256 = snapshot1Sha,
            });

            var receivedOnceSnapshot = await onceDone.Task.WaitAsync(TimeSpan.FromSeconds(3));
            AssertEqual(startedOnce.TaskId, receivedOnceSnapshot.TaskId);
            AssertEqual(1L, receivedOnceSnapshot.SnapshotSeq);
            AssertEqual(snapshot1Sha, receivedOnceSnapshot.SnapshotSha256);
            AssertStringEqual("d1", receivedOnceSnapshot.Snapshot.GetProperty("discs")[0].GetProperty("id").GetString());

            // Task completes and becomes inactive while latestSnapshot stays cached for get_capture_status.
            await WaitUntilAsync(() => !manager.IsCaptureActive, TimeSpan.FromSeconds(3));
            var statusAfterOnce = manager.GetStatusResult("req-status-once");
            AssertTrue(statusAfterOnce.Capture.ActiveTask is null);
            AssertTrue(statusAfterOnce.LatestSnapshot is not null);
            AssertEqual(1L, statusAfterOnce.LatestSnapshot!.SnapshotSeq);
            AssertEqual(0, errors.Count);

            // 2. LIVE MODE with incremental snapshots + cancel + graceful exit
            var liveSnapshots = new ConcurrentQueue<CaptureSnapshotEvent>();
            manager.OnSnapshot = (evt, _) =>
            {
                liveSnapshots.Enqueue(evt);
                return Task.CompletedTask;
            };

            var liveHandle = new FakeCaptureProcessHandle();
            launcher.OnStart = _ => liveHandle;
            var startedLive = await manager.StartCaptureAsync(
                "req-live",
                CaptureModes.Live,
                CaptureRegions.Asia,
                () => false,
                CancellationToken.None);
            var liveTaskDir = Path.Combine(tasksRoot, startedLive.TaskId);

            var liveSnap1Sha = WriteSnapshotJson(liveTaskDir, "{\"seq\":1,\"items\":[1]}");
            WriteStatusJson(liveTaskDir, new CaptureEngineStatus
            {
                ProtocolVersion = 1,
                TaskId = startedLive.TaskId,
                Seq = 1,
                Phase = CapturePhases.Live,
                Message = "实时同步中",
                SnapshotSeq = 1,
                SnapshotFile = "snapshot.json",
                SnapshotSha256 = liveSnap1Sha,
            });
            await WaitUntilAsync(() => liveSnapshots.Count >= 1, TimeSpan.FromSeconds(3));
            AssertTrue(manager.IsCaptureActive);

            var liveSnap2Sha = WriteSnapshotJson(liveTaskDir, "{\"seq\":2,\"items\":[1,2]}");
            WriteStatusJson(liveTaskDir, new CaptureEngineStatus
            {
                ProtocolVersion = 1,
                TaskId = startedLive.TaskId,
                Seq = 2,
                Phase = CapturePhases.Live,
                Message = "实时更新",
                SnapshotSeq = 2,
                SnapshotFile = "snapshot.json",
                SnapshotSha256 = liveSnap2Sha,
            });
            await WaitUntilAsync(() => liveSnapshots.Count >= 2, TimeSpan.FromSeconds(3));
            AssertTrue(manager.IsCaptureActive);
            AssertEqual(2L, manager.GetStatusResult("req-live-status").LatestSnapshot!.SnapshotSeq);

            // Simulate engine reacting to cancel file and exiting gracefully.
            var cancelWatch = Task.Run(async () =>
            {
                var cancelPath = Path.Combine(liveTaskDir, "cancel");
                await WaitUntilAsync(() => File.Exists(cancelPath), TimeSpan.FromSeconds(3));
                liveHandle.Exit(0);
            });

            var stoppedLive = await manager.StopCaptureAsync("req-stop-live", startedLive.TaskId);
            await cancelWatch;
            AssertEqual(startedLive.TaskId, stoppedLive.TaskId);
            AssertEqual("user_requested", stoppedLive.Reason);
            AssertTrue(!manager.IsCaptureActive);
            var cancelContent = await File.ReadAllTextAsync(Path.Combine(liveTaskDir, "cancel"));
            AssertEqual(startedLive.TaskId, cancelContent);

            // 3. STOP TIMEOUT: engine ignores cancel -> Helper stops renewing lease after timeout.
            var stubbornHandle = new FakeCaptureProcessHandle();
            launcher.OnStart = _ => stubbornHandle;
            var startedStubborn = await manager.StartCaptureAsync(
                "req-stubborn",
                CaptureModes.Live,
                CaptureRegions.Auto,
                () => false,
                CancellationToken.None);
            var stubbornDir = Path.Combine(tasksRoot, startedStubborn.TaskId);
            var stoppedStubborn = await manager.StopCaptureAsync("req-stop-stubborn", startedStubborn.TaskId);
            AssertEqual("user_requested", stoppedStubborn.Reason);
            AssertTrue(File.Exists(Path.Combine(stubbornDir, "cancel")));
            AssertTrue(!manager.IsCaptureActive);

            var leaseAfterStop = Path.Combine(stubbornDir, "lease");
            var sentinelTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(leaseAfterStop, sentinelTime);
            await Task.Delay(160);
            AssertEqual(sentinelTime, File.GetLastWriteTimeUtc(leaseAfterStop));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task TestCaptureProcessManagerSecurityAndFailuresAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "zzz-capture-sec-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var launcher = new FakeCaptureProcessLauncher();
            using var setup = await CreateReadyCaptureManagerAsync(root, launcher, () => DateTimeOffset.UtcNow);
            var manager = setup.Manager;
            var tasksRoot = Path.Combine(root, "capture-tasks");

            // 1. UAC 1223 rejection maps cleanly to code = "uac_rejected".
            launcher.OnStart = _ => throw new Win32Exception(1223, "The operation was canceled by the user.");
            CaptureFailureException? uacEx = null;
            try
            {
                await manager.StartCaptureAsync("req-uac", CaptureModes.Once, CaptureRegions.Auto, () => false, CancellationToken.None);
            }
            catch (CaptureFailureException ex)
            {
                uacEx = ex;
            }

            AssertTrue(uacEx is not null);
            AssertEqual("uac_rejected", uacEx!.Code);
            AssertTrue(uacEx.Message.Contains("本地库存未发生变化", StringComparison.Ordinal));
            AssertTrue(!manager.IsCaptureActive);

            // 2. Tampered snapshot (SHA-256 mismatch) is blocked and emits capture_error.
            var snapshots = new ConcurrentQueue<CaptureSnapshotEvent>();
            var errors = new ConcurrentQueue<CaptureErrorMessage>();
            manager.OnSnapshot = (evt, _) =>
            {
                snapshots.Enqueue(evt);
                return Task.CompletedTask;
            };
            manager.OnError = (err, _) =>
            {
                errors.Enqueue(err);
                return Task.CompletedTask;
            };

            launcher.OnStart = _ => new FakeCaptureProcessHandle();
            var tamperedTask = await manager.StartCaptureAsync("req-tamper", CaptureModes.Once, CaptureRegions.Auto, () => false, CancellationToken.None);
            var tamperedDir = Path.Combine(tasksRoot, tamperedTask.TaskId);
            WriteSnapshotJson(tamperedDir, "{\"discs\":[\"tampered\"]}");
            WriteStatusJson(tamperedDir, new CaptureEngineStatus
            {
                ProtocolVersion = 1,
                TaskId = tamperedTask.TaskId,
                Seq = 1,
                Phase = CapturePhases.Succeeded,
                SnapshotSeq = 1,
                SnapshotFile = "snapshot.json",
                SnapshotSha256 = new string('0', 64),
            });
            await WaitUntilAsync(() => errors.Count >= 1 && !manager.IsCaptureActive, TimeSpan.FromSeconds(3));
            AssertEqual(0, snapshots.Count);
            AssertTrue(errors.TryDequeue(out var tamperErr));
            AssertEqual("snapshot_sha256_mismatch", tamperErr!.Code);
            AssertTrue(manager.GetStatusResult("req-check-tamper").LatestSnapshot is null);

            // 3. Invalid JSON snapshot with matching SHA-256 is blocked.
            var badJsonTask = await manager.StartCaptureAsync("req-badjson", CaptureModes.Once, CaptureRegions.Auto, () => false, CancellationToken.None);
            var badJsonDir = Path.Combine(tasksRoot, badJsonTask.TaskId);
            var badJsonSha = WriteSnapshotJson(badJsonDir, "{not valid json!!!");
            WriteStatusJson(badJsonDir, new CaptureEngineStatus
            {
                ProtocolVersion = 1,
                TaskId = badJsonTask.TaskId,
                Seq = 1,
                Phase = CapturePhases.Succeeded,
                SnapshotSeq = 1,
                SnapshotFile = "snapshot.json",
                SnapshotSha256 = badJsonSha,
            });
            await WaitUntilAsync(() => errors.Count >= 1 && !manager.IsCaptureActive, TimeSpan.FromSeconds(3));
            AssertEqual(0, snapshots.Count);
            AssertTrue(errors.TryDequeue(out var badJsonErr));
            AssertEqual("snapshot_json_invalid", badJsonErr!.Code);

            // 4. Illegal snapshotFile traversal is blocked.
            var badFileTask = await manager.StartCaptureAsync("req-badfile", CaptureModes.Once, CaptureRegions.Auto, () => false, CancellationToken.None);
            var badFileDir = Path.Combine(tasksRoot, badFileTask.TaskId);
            WriteStatusJson(badFileDir, new CaptureEngineStatus
            {
                ProtocolVersion = 1,
                TaskId = badFileTask.TaskId,
                Seq = 1,
                Phase = CapturePhases.Succeeded,
                SnapshotSeq = 1,
                SnapshotFile = "../outside.json",
                SnapshotSha256 = new string('a', 64),
            });
            await WaitUntilAsync(() => errors.Count >= 1 && !manager.IsCaptureActive, TimeSpan.FromSeconds(3));
            AssertEqual(0, snapshots.Count);
            AssertTrue(errors.TryDequeue(out var badFileErr));
            AssertEqual("snapshot_file_invalid", badFileErr!.Code);

            // 5. Oversize snapshot (> 32 MB) is rejected before loading into memory.
            var oversizeDir = Path.Combine(root, "oversize-check");
            Directory.CreateDirectory(oversizeDir);
            var oversizePath = Path.Combine(oversizeDir, "snapshot.json");
            using (var fs = new FileStream(oversizePath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.SetLength(CaptureSecurity.MaxSnapshotBytes + 1);
            }

            CaptureFailureException? oversizeEx = null;
            try
            {
                await CaptureSecurity.ReadAndVerifySnapshotAsync(
                    oversizeDir,
                    "snapshot.json",
                    new string('f', 64),
                    CancellationToken.None);
            }
            catch (CaptureFailureException ex)
            {
                oversizeEx = ex;
            }

            AssertTrue(oversizeEx is not null);
            AssertEqual("snapshot_too_large", oversizeEx!.Code);
            File.Delete(oversizePath);

            // 6. Engine reports phase=failed with structured error.
            var failedTask = await manager.StartCaptureAsync("req-failed", CaptureModes.Once, CaptureRegions.Auto, () => false, CancellationToken.None);
            var failedDir = Path.Combine(tasksRoot, failedTask.TaskId);
            using var errDoc = JsonDocument.Parse("{\"code\":\"pktmon_denied\",\"message\":\"无法启动 pktmon\"}");
            WriteStatusJson(failedDir, new CaptureEngineStatus
            {
                ProtocolVersion = 1,
                TaskId = failedTask.TaskId,
                Seq = 1,
                Phase = CapturePhases.Failed,
                Error = errDoc.RootElement.Clone(),
            });
            await WaitUntilAsync(() => errors.Count >= 1 && !manager.IsCaptureActive, TimeSpan.FromSeconds(3));
            AssertTrue(errors.TryDequeue(out var engineFailedErr));
            AssertEqual("pktmon_denied", engineFailedErr!.Code);

            // 6b. Engine reports phase=timed_out -> emits capture_error (default UNSUPPORTED_VERSION) and terminates task.
            var timedOutTask = await manager.StartCaptureAsync("req-timed-out", CaptureModes.Once, CaptureRegions.Auto, () => false, CancellationToken.None);
            var timedOutDir = Path.Combine(tasksRoot, timedOutTask.TaskId);
            WriteStatusJson(timedOutDir, new CaptureEngineStatus
            {
                ProtocolVersion = 1,
                TaskId = timedOutTask.TaskId,
                Seq = 1,
                Phase = CapturePhases.TimedOut,
                Backend = "pktmon",
                ImmediateTraffic = true,
                PacketCount = 128,
                Detail = "收到游戏加密包但无法解码，可能游戏已更新至新版本。",
            });
            await WaitUntilAsync(() => errors.Count >= 1 && !manager.IsCaptureActive, TimeSpan.FromSeconds(3));
            AssertTrue(errors.TryDequeue(out var timedOutErr));
            AssertEqual("UNSUPPORTED_VERSION", timedOutErr!.Code);
            AssertEqual("收到游戏加密包但无法解码，可能游戏已更新至新版本。", timedOutErr.Message);
            AssertTrue(manager.CurrentState().ActiveTask is null);

            // 6c. Engine reports CAPTURE_TIMEOUT with English detail -> maps to Chinese timeout error without blaming game version.
            var emptyTimeoutTask = await manager.StartCaptureAsync("req-empty-timeout", CaptureModes.Once, CaptureRegions.Auto, () => false, CancellationToken.None);
            var emptyTimeoutDir = Path.Combine(tasksRoot, emptyTimeoutTask.TaskId);
            WriteStatusJson(emptyTimeoutDir, new CaptureEngineStatus
            {
                ProtocolVersion = 1,
                TaskId = emptyTimeoutTask.TaskId,
                Seq = 1,
                Phase = CapturePhases.TimedOut,
                Backend = "pktmon",
                ImmediateTraffic = false,
                PacketCount = 0,
                ErrorCode = "CAPTURE_TIMEOUT",
                Detail = "Timed out after 180s with no game traffic detected",
            });
            await WaitUntilAsync(() => errors.Count >= 1 && !manager.IsCaptureActive, TimeSpan.FromSeconds(3));
            AssertTrue(errors.TryDequeue(out var emptyTimeoutErr));
            AssertEqual("CAPTURE_TIMEOUT", emptyTimeoutErr!.Code);
            AssertEqual("抓包等待超时", emptyTimeoutErr.Title);
            AssertTrue(!emptyTimeoutErr.Message.Contains("Timed out", StringComparison.Ordinal));
            AssertTrue(emptyTimeoutErr.Details.ContainsKey("rawMessage"));

            // 7. Engine crashes unexpectedly mid-capture.
            var crashHandle = new FakeCaptureProcessHandle();
            launcher.OnStart = _ => crashHandle;
            _ = await manager.StartCaptureAsync("req-crash", CaptureModes.Once, CaptureRegions.Auto, () => false, CancellationToken.None);
            crashHandle.Exit(unchecked((int)0xC0000005));
            await WaitUntilAsync(() => errors.Count >= 1 && !manager.IsCaptureActive, TimeSpan.FromSeconds(3));
            AssertTrue(errors.TryDequeue(out var crashErr));
            AssertEqual("capture_engine_exited", crashErr!.Code);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task TestHelperWebSocketV5IntegrationAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "zzz-helper-ws-v5-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var zipBytes = CreateCaptureEngineZipBytes("zzz-capture-engine.exe", "ws-capture-engine-v1");
            var zipSha = Sha256Hex(zipBytes);
            var manifestUrl = new Uri("https://zzzcaculator.top/downloads/zzz-scanner/capture-manifest.json");
            var packageUrl = "https://zzzcaculator.top/downloads/zzz-scanner/capture/1.0.0/zzz-capture-engine.zip";
            var manifest = new CaptureManifest
            {
                SchemaVersion = 1,
                LauncherMinVersion = "1.4.0",
                EngineVersion = "1.0.0",
                SupportedGameVersion = "3.4",
                Status = CaptureManifestStatuses.Ready,
                StatusMessage = "",
                Support = new CaptureSupport
                {
                    Os = "windows",
                    Architectures = ["x64"],
                    MinWindowsBuild = 19041,
                },
                Package = new CapturePackage
                {
                    Id = "win-x64-pktmon",
                    PackageUrls = [packageUrl],
                    Sha256 = zipSha,
                    Size = zipBytes.Length,
                    ExpandedSize = Math.Max(zipBytes.Length, 1024),
                    Entry = "zzz-capture-engine.exe",
                },
                Datamine = null,
            };

            using var handler = new MockCaptureHttpHandler(request =>
            {
                var uri = request.RequestUri!.AbsoluteUri;
                if (uri == manifestUrl.AbsoluteUri)
                {
                    var json = JsonSerializer.Serialize(manifest, CaptureJsonContext.Default.CaptureManifest);
                    return MockCaptureHttpHandler.BytesResponse(TestUtf8NoBom.GetBytes(json), "application/json");
                }

                if (uri == packageUrl)
                {
                    return MockCaptureHttpHandler.BytesResponse(zipBytes, "application/zip");
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            using var mockHttp = new HttpClient(handler);

            var launcher = new FakeCaptureProcessLauncher();
            var port = ReserveTcpPort();
            var captureRoot = Path.Combine(root, "capture-data");
            using var server = new ZZZScannerHelper.Program.HelperServer(
                launchOrigin: "https://zzzcaculator.top",
                port: port,
                captureOptions: new CaptureManagerOptions
                {
                    CaptureRoot = captureRoot,
                    HttpClient = mockHttp,
                    SystemInfoProvider = () => new CaptureSystemInfo(true, 19045, Architecture.X64, Architecture.X64),
                    ProcessLauncher = launcher,
                    LeaseInterval = TimeSpan.FromMilliseconds(40),
                    StatusPollInterval = TimeSpan.FromMilliseconds(25),
                    GracefulStopTimeout = TimeSpan.FromMilliseconds(300),
                });

            AssertEqual(
                "https://zzzcaculator.top/downloads/zzz-scanner/capture-manifest.json",
                server.ResolveCaptureManifestUrl().AbsoluteUri);

            using var serverCts = new CancellationTokenSource();
            var serverTask = server.RunAsync(serverCts.Token);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await WaitForPortAsync(port, timeout.Token);

            using var clientHttp = new HttpClient();
            // Verify GET / info endpoint
            var infoJson = await clientHttp.GetStringAsync($"http://127.0.0.1:{port}/", timeout.Token);
            using (var infoDoc = JsonDocument.Parse(infoJson))
            {
                AssertStringEqual("zzz-scanner-helper", infoDoc.RootElement.GetProperty("service").GetString());
                AssertStringEqual("1.4.0", infoDoc.RootElement.GetProperty("version").GetString());
                AssertEqual(5, infoDoc.RootElement.GetProperty("protocolVersion").GetInt32());
                var caps = infoDoc.RootElement.GetProperty("capabilities").EnumerateArray().Select(e => e.GetString()).ToList();
                AssertTrue(caps.Contains("ocr-scan"));
                AssertTrue(caps.Contains("packet-capture"));
                AssertTrue(infoDoc.RootElement.GetProperty("capture").GetProperty("supported").GetBoolean());
            }

            // Disallowed origin rejected
            using (var badReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/token"))
            {
                badReq.Headers.Add("Origin", "https://evil.example");
                using var badResp = await clientHttp.SendAsync(badReq, timeout.Token);
                AssertEqual(HttpStatusCode.Forbidden, badResp.StatusCode);
            }

            // Connect WebSocket session #1
            var token1 = await FetchHelperTokenAsync(clientHttp, port, "https://zzzcaculator.top", timeout.Token);
            string activeTaskId;
            var liveHandle = new FakeCaptureProcessHandle();
            string? liveTaskDir = null;
            launcher.OnStart = request =>
            {
                liveTaskDir = request.TaskDirectory;
                return liveHandle;
            };

            using (var ws1 = new ClientWebSocket())
            {
                await ws1.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/{token1}"), timeout.Token);

                // 1. Hello envelope contains v5 fields and preserves v4 fields
                using var hello = await ReceiveEnvelopeAsync(ws1, timeout.Token);
                AssertStringEqual("hello", hello.RootElement.GetProperty("cmd").GetString());
                var helloData = hello.RootElement.GetProperty("data");
                AssertStringEqual("zzz-scanner-helper", helloData.GetProperty("service").GetString());
                AssertStringEqual("1.4.0", helloData.GetProperty("version").GetString());
                AssertEqual(5, helloData.GetProperty("protocolVersion").GetInt32());
                var capabilities = helloData.GetProperty("capabilities").EnumerateArray().Select(e => e.GetString()).ToList();
                AssertTrue(capabilities.Contains("ocr-scan"));
                AssertTrue(capabilities.Contains("packet-capture"));
                AssertTrue(helloData.GetProperty("capture").GetProperty("supported").GetBoolean());
                AssertTrue(helloData.TryGetProperty("scanner", out _));
                AssertTrue(helloData.TryGetProperty("helperUpdate", out _));

                // 2. Legacy OCR/v4 commands keep working with zero regression
                await SendEnvelopeAsync(ws1, "ping", new { }, timeout.Token);
                using (var pong = await ReceiveEnvelopeAsync(ws1, timeout.Token))
                {
                    AssertStringEqual("pong", pong.RootElement.GetProperty("cmd").GetString());
                }

                await SendEnvelopeAsync(ws1, "get_diagnostics", new { requestId = "diag-1" }, timeout.Token);
                using (var diag = await ReceiveEnvelopeAsync(ws1, timeout.Token))
                {
                    AssertStringEqual("helper_diagnostics", diag.RootElement.GetProperty("cmd").GetString());
                    var diagData = diag.RootElement.GetProperty("data");
                    AssertStringEqual("diag-1", diagData.GetProperty("requestId").GetString());
                    AssertEqual(5, diagData.GetProperty("protocolVersion").GetInt32());
                    AssertTrue(diagData.GetProperty("capture").GetProperty("supported").GetBoolean());
                }

                await SendEnvelopeAsync(ws1, "get_storage_info", new { requestId = "store-1" }, timeout.Token);
                using (var store = await ReceiveEnvelopeAsync(ws1, timeout.Token))
                {
                    AssertStringEqual("storage_info", store.RootElement.GetProperty("cmd").GetString());
                    AssertStringEqual("store-1", store.RootElement.GetProperty("data").GetProperty("requestId").GetString());
                }

                // 3. ensure_capture -> capture_ensure_progress* + capture_ready
                await SendEnvelopeAsync(ws1, "ensure_capture", new { requestId = "ens-1", forceRepair = false }, timeout.Token);
                var sawProgress = false;
                while (true)
                {
                    using var msg = await ReceiveEnvelopeAsync(ws1, timeout.Token);
                    var cmd = msg.RootElement.GetProperty("cmd").GetString();
                    if (cmd == "capture_ensure_progress")
                    {
                        sawProgress = true;
                        continue;
                    }

                    AssertStringEqual("capture_ready", cmd);
                    var readyData = msg.RootElement.GetProperty("data");
                    AssertStringEqual("ens-1", readyData.GetProperty("requestId").GetString());
                    AssertTrue(readyData.GetProperty("ready").GetBoolean());
                    AssertStringEqual("1.0.0", readyData.GetProperty("engineVersion").GetString());
                    AssertStringEqual("1.0.0", readyData.GetProperty("installedVersion").GetString());
                    AssertStringEqual("ready", readyData.GetProperty("manifestStatus").GetString());
                    break;
                }

                AssertTrue(sawProgress);

                // 4. start_capture -> capture_started, then capture_status + capture_snapshot
                await SendEnvelopeAsync(ws1, "start_capture", new { requestId = "start-1", mode = "live", region = "CN" }, timeout.Token);
                using (var started = await ReceiveEnvelopeAsync(ws1, timeout.Token))
                {
                    AssertStringEqual("capture_started", started.RootElement.GetProperty("cmd").GetString());
                    var startedData = started.RootElement.GetProperty("data");
                    AssertStringEqual("start-1", startedData.GetProperty("requestId").GetString());
                    AssertStringEqual("live", startedData.GetProperty("mode").GetString());
                    AssertStringEqual("CN", startedData.GetProperty("region").GetString());
                    activeTaskId = startedData.GetProperty("taskId").GetString()!;
                    AssertTrue(!string.IsNullOrWhiteSpace(activeTaskId));
                }

                AssertTrue(liveTaskDir is not null);
                var snapSha = WriteSnapshotJson(liveTaskDir!, "{\"uid\":10001,\"discs\":[{\"slot\":1}]}");
                using var countsDoc = JsonDocument.Parse("{\"discs\":120,\"agents\":18,\"wEngines\":25}");
                WriteStatusJson(liveTaskDir!, new CaptureEngineStatus
                {
                    ProtocolVersion = 1,
                    TaskId = activeTaskId,
                    Seq = 1,
                    Phase = CapturePhases.Live,
                    Detail = "已捕获首次登录快照",
                    Backend = "pktmon",
                    ImmediateTraffic = true,
                    PacketCount = 42,
                    Counts = countsDoc.RootElement.Clone(),
                    SnapshotSeq = 1,
                    SnapshotFile = "snapshot.json",
                    SnapshotSha256 = snapSha,
                });

                var sawCaptureStatus = false;
                var sawCaptureSnapshot = false;
                while (!sawCaptureStatus || !sawCaptureSnapshot)
                {
                    using var msg = await ReceiveEnvelopeAsync(ws1, timeout.Token);
                    var cmd = msg.RootElement.GetProperty("cmd").GetString();
                    if (cmd == "capture_status")
                    {
                        sawCaptureStatus = true;
                        var statusData = msg.RootElement.GetProperty("data");
                        AssertStringEqual("live", statusData.GetProperty("phase").GetString());
                        AssertStringEqual("pktmon", statusData.GetProperty("backend").GetString());
                        AssertTrue(statusData.GetProperty("immediateTraffic").GetBoolean());
                        AssertEqual(42L, statusData.GetProperty("packetCount").GetInt64());
                        AssertStringEqual("已捕获首次登录快照", statusData.GetProperty("detail").GetString());
                        AssertStringEqual("已捕获首次登录快照", statusData.GetProperty("message").GetString());
                        AssertEqual(120, statusData.GetProperty("counts").GetProperty("discs").GetInt32());
                    }
                    else if (cmd == "capture_snapshot")
                    {
                        sawCaptureSnapshot = true;
                        var snapData = msg.RootElement.GetProperty("data");
                        AssertStringEqual(activeTaskId, snapData.GetProperty("taskId").GetString());
                        AssertEqual(10001, snapData.GetProperty("snapshot").GetProperty("uid").GetInt32());
                        AssertEqual(120, snapData.GetProperty("counts").GetProperty("discs").GetInt32());
                        AssertEqual(18, snapData.GetProperty("counts").GetProperty("agents").GetInt32());
                    }
                    else
                    {
                        throw new InvalidOperationException($"Unexpected event while waiting for capture status/snapshot: {cmd}");
                    }
                }

                // 5. Mutual exclusion while capture is active: scan_req, start_scan, duplicate start_capture rejected
                await SendEnvelopeAsync(ws1, "scan_req", new { }, timeout.Token);
                using (var scanBusy = await ReceiveEnvelopeAsync(ws1, timeout.Token))
                {
                    AssertStringEqual("scan_error", scanBusy.RootElement.GetProperty("cmd").GetString());
                    AssertStringEqual("capture_busy", scanBusy.RootElement.GetProperty("data").GetProperty("code").GetString());
                }

                await SendEnvelopeAsync(ws1, "start_scan", new { }, timeout.Token);
                using (var startScanBusy = await ReceiveEnvelopeAsync(ws1, timeout.Token))
                {
                    AssertStringEqual("scan_error", startScanBusy.RootElement.GetProperty("cmd").GetString());
                    AssertStringEqual("capture_busy", startScanBusy.RootElement.GetProperty("data").GetProperty("code").GetString());
                }

                await SendEnvelopeAsync(ws1, "start_capture", new { requestId = "dup-1", mode = "once" }, timeout.Token);
                using (var dupCapture = await ReceiveEnvelopeAsync(ws1, timeout.Token))
                {
                    AssertStringEqual("capture_error", dupCapture.RootElement.GetProperty("cmd").GetString());
                    AssertStringEqual("dup-1", dupCapture.RootElement.GetProperty("data").GetProperty("requestId").GetString());
                    AssertStringEqual("capture_busy", dupCapture.RootElement.GetProperty("data").GetProperty("code").GetString());
                }

                await ws1.CloseAsync(WebSocketCloseStatus.NormalClosure, "refresh-sim", timeout.Token);
            }

            // 6. Reconnect WebSocket session #2 (simulating browser refresh) and recover via get_capture_status
            var token2 = await FetchHelperTokenAsync(clientHttp, port, "https://zzzcaculator.top", timeout.Token);
            using (var ws2 = new ClientWebSocket())
            {
                await ws2.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/{token2}"), timeout.Token);
                using (var hello2 = await ReceiveEnvelopeAsync(ws2, timeout.Token))
                {
                    AssertStringEqual("hello", hello2.RootElement.GetProperty("cmd").GetString());
                    AssertStringEqual(
                        activeTaskId,
                        hello2.RootElement.GetProperty("data").GetProperty("capture").GetProperty("activeTask").GetProperty("taskId").GetString());
                }

                await SendEnvelopeAsync(ws2, "get_capture_status", new { requestId = "stat-1" }, timeout.Token);
                using (var statResp = await ReceiveEnvelopeAsync(ws2, timeout.Token))
                {
                    AssertStringEqual("capture_status_result", statResp.RootElement.GetProperty("cmd").GetString());
                    var statData = statResp.RootElement.GetProperty("data");
                    AssertStringEqual("stat-1", statData.GetProperty("requestId").GetString());
                    var activeTaskData = statData.GetProperty("capture").GetProperty("activeTask");
                    AssertStringEqual(activeTaskId, activeTaskData.GetProperty("taskId").GetString());
                    AssertStringEqual("pktmon", activeTaskData.GetProperty("backend").GetString());
                    AssertTrue(activeTaskData.GetProperty("immediateTraffic").GetBoolean());
                    AssertEqual(42L, activeTaskData.GetProperty("packetCount").GetInt64());
                    AssertEqual(120, activeTaskData.GetProperty("counts").GetProperty("discs").GetInt32());
                    AssertEqual(10001, statData.GetProperty("latestSnapshot").GetProperty("snapshot").GetProperty("uid").GetInt32());
                    AssertEqual(120, statData.GetProperty("latestSnapshot").GetProperty("counts").GetProperty("discs").GetInt32());
                }

                // Stop capture
                var exitTask = Task.Run(async () =>
                {
                    await WaitUntilAsync(() => File.Exists(Path.Combine(liveTaskDir!, "cancel")), TimeSpan.FromSeconds(3));
                    liveHandle.Exit(0);
                });
                await SendEnvelopeAsync(ws2, "stop_capture", new { requestId = "stop-1", taskId = activeTaskId }, timeout.Token);
                using (var stopResp = await ReceiveEnvelopeAsync(ws2, timeout.Token))
                {
                    AssertStringEqual("capture_stopped", stopResp.RootElement.GetProperty("cmd").GetString());
                    AssertStringEqual("stop-1", stopResp.RootElement.GetProperty("data").GetProperty("requestId").GetString());
                    AssertStringEqual(activeTaskId, stopResp.RootElement.GetProperty("data").GetProperty("taskId").GetString());
                }
                await exitTask;

                // 7. Mutual exclusion while OCR scan is active -> start_capture rejected with scanner_busy
                using (server.SimulateActiveOcrScanForTesting())
                {
                    await SendEnvelopeAsync(ws2, "start_capture", new { requestId = "ocr-busy-1", mode = "once" }, timeout.Token);
                    using var ocrBusy = await ReceiveEnvelopeAsync(ws2, timeout.Token);
                    AssertStringEqual("capture_error", ocrBusy.RootElement.GetProperty("cmd").GetString());
                    AssertStringEqual("ocr-busy-1", ocrBusy.RootElement.GetProperty("data").GetProperty("requestId").GetString());
                    AssertStringEqual("scanner_busy", ocrBusy.RootElement.GetProperty("data").GetProperty("code").GetString());
                }

                await ws2.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
            }

            serverCts.Cancel();
            await AssertCanceledAsync(serverTask);

            // 8. Windows Build < 19041 over WebSocket: capture unsupported, OCR commands still normal.
            var oldWinPort = ReserveTcpPort();
            using var oldWinServer = new ZZZScannerHelper.Program.HelperServer(
                launchOrigin: "https://zzzcaculator.top",
                port: oldWinPort,
                captureOptions: new CaptureManagerOptions
                {
                    CaptureRoot = Path.Combine(root, "old-win-ws"),
                    HttpClient = mockHttp,
                    SystemInfoProvider = () => new CaptureSystemInfo(true, 17763, Architecture.X64, Architecture.X64),
                    ProcessLauncher = launcher,
                });
            using var oldWinCts = new CancellationTokenSource();
            var oldWinTask = oldWinServer.RunAsync(oldWinCts.Token);
            await WaitForPortAsync(oldWinPort, timeout.Token);

            var oldWinToken = await FetchHelperTokenAsync(clientHttp, oldWinPort, "https://zzzcaculator.top", timeout.Token);
            using (var wsOld = new ClientWebSocket())
            {
                await wsOld.ConnectAsync(new Uri($"ws://127.0.0.1:{oldWinPort}/ws/{oldWinToken}"), timeout.Token);
                using (var helloOld = await ReceiveEnvelopeAsync(wsOld, timeout.Token))
                {
                    var captureState = helloOld.RootElement.GetProperty("data").GetProperty("capture");
                    AssertTrue(!captureState.GetProperty("supported").GetBoolean());
                    AssertStringEqual(CaptureSecurity.UnsupportedWindowsBuildReason, captureState.GetProperty("unsupportedReason").GetString());
                }

                await SendEnvelopeAsync(wsOld, "start_capture", new { requestId = "old-start" }, timeout.Token);
                using (var oldErr = await ReceiveEnvelopeAsync(wsOld, timeout.Token))
                {
                    AssertStringEqual("capture_error", oldErr.RootElement.GetProperty("cmd").GetString());
                    AssertStringEqual("unsupported_os", oldErr.RootElement.GetProperty("data").GetProperty("code").GetString());
                }

                await SendEnvelopeAsync(wsOld, "ping", new { }, timeout.Token);
                using (var oldPong = await ReceiveEnvelopeAsync(wsOld, timeout.Token))
                {
                    AssertStringEqual("pong", oldPong.RootElement.GetProperty("cmd").GetString());
                }

                await wsOld.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
            }

            oldWinCts.Cancel();
            await AssertCanceledAsync(oldWinTask);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static void AssertStringEqual(string expected, string? actual)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Expected '{expected}', got '{actual ?? "<null>"}'.");
        }
    }

    private static CaptureManifest ValidCaptureManifest()
    {
        return new CaptureManifest
        {
            SchemaVersion = 1,
            LauncherMinVersion = "1.4.0",
            EngineVersion = "1.0.0",
            SupportedGameVersion = "3.4",
            Status = CaptureManifestStatuses.Ready,
            StatusMessage = "",
            Support = new CaptureSupport
            {
                Os = "windows",
                Architectures = ["x64"],
                MinWindowsBuild = 19041,
            },
            Package = new CapturePackage
            {
                Id = "win-x64-pktmon",
                PackageUrls = ["https://zzzcaculator.top/downloads/zzz-scanner/capture/1.0.0/zzz-capture-engine.zip"],
                Sha256 = new string('a', 64),
                Size = 12345,
                ExpandedSize = 24690,
                Entry = "zzz-capture-engine.exe",
            },
            Datamine = null,
        };
    }

    private static byte[] CreateCaptureEngineZipBytes(string entryName, string content)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(archive, entryName, content);
        }

        return memory.ToArray();
    }

    private static string Sha256Hex(byte[] bytes)
    {
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static string WriteSnapshotJson(string taskDir, string content)
    {
        var bytes = TestUtf8NoBom.GetBytes(content);
        File.WriteAllBytes(Path.Combine(taskDir, "snapshot.json"), bytes);
        return Sha256Hex(bytes);
    }

    private static void WriteStatusJson(string taskDir, CaptureEngineStatus status)
    {
        var json = JsonSerializer.Serialize(status, CaptureJsonContext.Default.CaptureEngineStatus);
        var path = Path.Combine(taskDir, "status.json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, json, TestUtf8NoBom);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 4 && ex is UnauthorizedAccessException or IOException)
            {
                Thread.Sleep(10);
            }
        }
    }

    private static async Task TestCaptureHardeningGuardsAsync()
    {
        var manifestUri = new Uri("https://zzzcaculator.top/downloads/zzz-scanner/capture-manifest.json");
        var helperVersion = new Version(1, 4, 0);

        // 1. Validate optional nap + ports fields in manifest
        var withNapAndPorts = ValidCaptureManifest();
        withNapAndPorts.Nap = new CaptureDatamine
        {
            Version = "3.4.0",
            Urls = ["https://zzzcaculator.top/downloads/zzz-scanner/nap-3.4.0.json"],
            Sha256 = new string('d', 64),
            Size = 1024,
        };
        withNapAndPorts.Ports = [20501, 20502];
        CaptureSecurity.ValidateManifest(withNapAndPorts, manifestUri, helperVersion);

        AssertThrows<InvalidDataException>(() =>
        {
            var badPorts = ValidCaptureManifest();
            badPorts.Ports = [0];
            CaptureSecurity.ValidateManifest(badPorts, manifestUri, helperVersion);
        });

        AssertThrows<InvalidDataException>(() =>
        {
            var emptyPorts = ValidCaptureManifest();
            emptyPorts.Ports = [];
            CaptureSecurity.ValidateManifest(emptyPorts, manifestUri, helperVersion);
        });

        var root = Path.Combine(Path.GetTempPath(), $"zzz-capture-hardening-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var zipBytes = CreateCaptureEngineZipBytes("zzz-capture-engine.exe", "hardened-engine-binary");
            var zipSha = Sha256Hex(zipBytes);
            var datamineBytes = TestUtf8NoBom.GetBytes("{\"version\":\"3.4.0\"}");
            var datamineSha = Sha256Hex(datamineBytes);
            var napBytes = TestUtf8NoBom.GetBytes("[{\"name\":\"TEST\",\"cmd_id\":1290,\"fields\":[]}]");
            var napSha = Sha256Hex(napBytes);

            var packageUrl = "https://zzzcaculator.top/downloads/zzz-scanner/capture/1.0.0/zzz-capture-engine.zip";
            var datamineUrl = "https://zzzcaculator.top/downloads/zzz-scanner/capture/datamine-3.4.0.json";
            var napUrl = "https://zzzcaculator.top/downloads/zzz-scanner/capture/nap-3.4.0.json";

            var manifest = new CaptureManifest
            {
                SchemaVersion = 1,
                LauncherMinVersion = "1.4.0",
                EngineVersion = "1.0.0",
                SupportedGameVersion = "3.4",
                Status = CaptureManifestStatuses.Ready,
                StatusMessage = "",
                Support = new CaptureSupport
                {
                    Os = "windows",
                    Architectures = ["x64"],
                    MinWindowsBuild = 19041,
                },
                Package = new CapturePackage
                {
                    Id = "win-x64-pktmon",
                    PackageUrls = [packageUrl],
                    Sha256 = zipSha,
                    Size = zipBytes.Length,
                    ExpandedSize = Math.Max(zipBytes.Length, 1024),
                    Entry = "zzz-capture-engine.exe",
                },
                Datamine = new CaptureDatamine
                {
                    Version = "3.4.0",
                    Urls = [datamineUrl],
                    Sha256 = datamineSha,
                    Size = datamineBytes.Length,
                },
                Nap = new CaptureDatamine
                {
                    Version = "3.4.0",
                    Urls = [napUrl],
                    Sha256 = napSha,
                    Size = napBytes.Length,
                },
                Ports = [20501, 20502],
            };

            using var handler = new MockCaptureHttpHandler(request =>
            {
                var uri = request.RequestUri!.AbsoluteUri;
                if (uri == manifestUri.AbsoluteUri)
                {
                    var json = JsonSerializer.Serialize(manifest, CaptureJsonContext.Default.CaptureManifest);
                    return MockCaptureHttpHandler.BytesResponse(TestUtf8NoBom.GetBytes(json), "application/json");
                }
                if (uri == packageUrl) return MockCaptureHttpHandler.BytesResponse(zipBytes, "application/zip");
                if (uri == datamineUrl) return MockCaptureHttpHandler.BytesResponse(datamineBytes, "application/json");
                if (uri == napUrl) return MockCaptureHttpHandler.BytesResponse(napBytes, "application/json");
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            using var http = new HttpClient(handler);
            var launcher = new FakeCaptureProcessLauncher();
            var now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
            using var manager = new CaptureProcessManager(new CaptureManagerOptions
            {
                CaptureRoot = root,
                ResolveManifestUrl = () => manifestUri,
                HttpClient = http,
                SystemInfoProvider = () => new CaptureSystemInfo(true, 26100, Architecture.X64, Architecture.X64),
                ProcessLauncher = launcher,
                Clock = () => now,
                LeaseInterval = TimeSpan.FromMilliseconds(40),
                StatusPollInterval = TimeSpan.FromMilliseconds(25),
                GracefulStopTimeout = TimeSpan.FromMilliseconds(120),
            });

            var ensured = await manager.EnsureCaptureAsync("req-ensure-nap", false, (_, _) => Task.CompletedTask, CancellationToken.None);
            AssertTrue(ensured.Ready);

            // 2. Verify --nap and --ports passed and integrity forwarded in CaptureSnapshotEvent
            var snapshotTcs = new TaskCompletionSource<CaptureSnapshotEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.OnSnapshot = (evt, _) =>
            {
                snapshotTcs.TrySetResult(evt);
                return Task.CompletedTask;
            };

            var handle1 = new FakeCaptureProcessHandle();
            CaptureProcessLaunchRequest? capturedRequest = null;
            launcher.OnStart = request =>
            {
                capturedRequest = request;
                return handle1;
            };

            var started1 = await manager.StartCaptureAsync("req-nap-run", CaptureModes.Once, CaptureRegions.CN, () => false, CancellationToken.None);
            AssertTrue(capturedRequest is not null);
            AssertTrue(capturedRequest!.Arguments.Contains("--nap ", StringComparison.Ordinal));
            AssertTrue(capturedRequest.Arguments.Contains("--ports 20501,20502", StringComparison.Ordinal));
            AssertTrue(!string.IsNullOrWhiteSpace(capturedRequest.NapPath) && File.Exists(capturedRequest.NapPath));

            var taskDir1 = Path.Combine(manager.TasksRoot, started1.TaskId);
            var snapText = "{\"format\":\"zzz-calculator-account-snapshot\",\"version\":1,\"driveDiscs\":[]}";
            var snapSha = WriteSnapshotJson(taskDir1, snapText);
            using var integrityDoc = JsonDocument.Parse("{\"complete\":false,\"allThreeLoaded\":false,\"settledByTimeout\":true,\"missedPackets\":2,\"kcpGapsSkipped\":1,\"kcpBacklogOverflows\":0,\"missingCategories\":[\"agents\"]}");
            WriteStatusJson(taskDir1, new CaptureEngineStatus
            {
                ProtocolVersion = 1,
                TaskId = started1.TaskId,
                Seq = 1,
                Phase = CapturePhases.Succeeded,
                SnapshotSeq = 1,
                SnapshotFile = "snapshot.json",
                SnapshotSha256 = snapSha,
                Integrity = integrityDoc.RootElement.Clone(),
            });

            var receivedSnap = await snapshotTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            AssertTrue(receivedSnap.Integrity.HasValue);
            AssertTrue(!receivedSnap.Integrity!.Value.GetProperty("complete").GetBoolean());
            AssertEqual(2, receivedSnap.Integrity.Value.GetProperty("missedPackets").GetInt32());
            handle1.Exit(0);
            await WaitUntilAsync(() => !manager.IsCaptureActive, TimeSpan.FromSeconds(3));

            // 3. Stop timeout lingering race: stuck engine blocks immediate re-start with capture_engine_stopping until it exits.
            var stuckHandle = new FakeCaptureProcessHandle();
            launcher.OnStart = _ => stuckHandle;
            var started2 = await manager.StartCaptureAsync("req-stuck", CaptureModes.Once, CaptureRegions.Auto, () => false, CancellationToken.None);
            await manager.StopCaptureAsync("req-stop-stuck", started2.TaskId, "user_requested", CancellationToken.None);

            CaptureFailureException? stoppingEx = null;
            try
            {
                await manager.StartCaptureAsync("req-restart-too-soon", CaptureModes.Once, CaptureRegions.Auto, () => false, CancellationToken.None);
            }
            catch (CaptureFailureException ex)
            {
                stoppingEx = ex;
            }
            AssertTrue(stoppingEx is not null);
            AssertEqual("capture_engine_stopping", stoppingEx!.Code);

            // Once stuck handle actually exits, starting a new capture succeeds (and test AV Win32 225 error!).
            stuckHandle.Exit(0);
            launcher.OnStart = _ => throw new Win32Exception(225, "Operation did not complete successfully because the file contains a virus.");
            CaptureFailureException? avEx = null;
            try
            {
                await manager.StartCaptureAsync("req-av-block", CaptureModes.Once, CaptureRegions.Auto, () => false, CancellationToken.None);
            }
            catch (CaptureFailureException ex)
            {
                avEx = ex;
            }
            AssertTrue(avEx is not null);
            AssertEqual("capture_engine_blocked_by_av", avEx!.Code);
            AssertEqual("225", avEx.Details["win32ErrorCode"]);
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static async Task TestCaptureAuditRegressionsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "zzz-capture-audit-regressions", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // 1. P0 OCR ClientWebSocket retry creates a fresh socket per attempt and succeeds after delayed bind.
            var delayedPort = ReserveTcpPort();
            using var delayedListener = new HttpListener();
            delayedListener.Prefixes.Add($"http://127.0.0.1:{delayedPort}/");
            using var delayedCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var serverTask = Task.Run(async () =>
            {
                await Task.Delay(350, delayedCts.Token);
                delayedListener.Start();
                var ctx = await delayedListener.GetContextAsync().WaitAsync(delayedCts.Token);
                var wsCtx = await ctx.AcceptWebSocketAsync(null);
                await Task.Delay(150, delayedCts.Token);
                if (wsCtx.WebSocket.State == WebSocketState.Open)
                {
                    await wsCtx.WebSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", delayedCts.Token);
                }
            });

            using (var connectedWs = await ZZZScannerHelper.Program.ManagedScannerProcess.ConnectScannerSocketWithRetryAsync(
                new Uri($"ws://127.0.0.1:{delayedPort}/ws/test-token"),
                () => false,
                () => 0,
                TimeSpan.FromSeconds(5),
                delayedCts.Token,
                retryDelay: TimeSpan.FromMilliseconds(40)))
            {
                AssertEqual(WebSocketState.Open, connectedWs.State);
            }

            try { await serverTask; } catch { }

            // 2. P2 HTTPS -> HTTP redirect is rejected BEFORE issuing any request to the HTTP host.
            var evilRequested = false;
            using (var redirectHandler = new MockCaptureHttpHandler(req =>
            {
                if (req.RequestUri!.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                {
                    evilRequested = true;
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }

                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("http://evil.example/capture.zip");
                return redirect;
            }))
            using (var redirectHttp = new HttpClient(redirectHandler))
            {
                await AssertThrowsAsync<InvalidOperationException>(() =>
                    HelperSecurity.SendWithTrustedRedirectsAsync(
                        redirectHttp,
                        new Uri("https://zzzcaculator.top/downloads/zzz-scanner/capture.zip"),
                        uri => new HttpRequestMessage(HttpMethod.Get, uri),
                        HttpCompletionOption.ResponseHeadersRead,
                        "capture package",
                        CancellationToken.None));
                AssertTrue(!evilRequested);
            }

            // 3. P1 StopCaptureAsync vs RunMonitorLoopAsync completion race does not throw ObjectDisposedException,
            //    and StopCaptureAsync waits for actual OS exit past early TerminalTcs without false lingering block.
            var launcher = new FakeCaptureProcessLauncher();
            var now = new DateTimeOffset(2026, 12, 11, 14, 0, 0, TimeSpan.Zero);
            using (var fixture = await CreateReadyCaptureManagerAsync(Path.Combine(root, "race-stop"), launcher, () => now))
            {
                var manager = fixture.Manager;
                var tasksRoot = Path.Combine(root, "race-stop", "capture-tasks");
                for (var iter = 0; iter < 5; iter++)
                {
                    var handle = new FakeCaptureProcessHandle();
                    launcher.OnStart = _ => handle;
                    var started = await manager.StartCaptureAsync($"req-race-{iter}", CaptureModes.Once, CaptureRegions.Auto, () => false, CancellationToken.None);
                    var taskDir = Path.Combine(tasksRoot, started.TaskId);
                    var snapSha = WriteSnapshotJson(taskDir, "{\"format\":\"zzz-calculator-account-snapshot\",\"version\":1,\"driveDiscs\":[]}");
                    WriteStatusJson(taskDir, new CaptureEngineStatus
                    {
                        ProtocolVersion = 1,
                        TaskId = started.TaskId,
                        Seq = 1,
                        Phase = CapturePhases.Succeeded,
                        SnapshotSeq = 1,
                        SnapshotFile = "snapshot.json",
                        SnapshotSha256 = snapSha,
                    });
                    var stopTask = manager.StopCaptureAsync($"req-stop-race-{iter}", started.TaskId, "user_requested", CancellationToken.None);
                    await Task.Delay(15);
                    handle.Exit(0);
                    await stopTask;
                    AssertTrue(!manager.IsCaptureActive);
                }

                // Early TerminalTcs (phase=failed) while process takes 120ms to actually exit (< GracefulStopTimeout 250ms).
                var delayedExitHandle = new FakeCaptureProcessHandle();
                launcher.OnStart = _ => delayedExitHandle;
                var startedEarly = await manager.StartCaptureAsync("req-early-term", CaptureModes.Once, CaptureRegions.Auto, () => false, CancellationToken.None);
                var earlyTaskDir = Path.Combine(tasksRoot, startedEarly.TaskId);
                WriteStatusJson(earlyTaskDir, new CaptureEngineStatus
                {
                    ProtocolVersion = 1,
                    TaskId = startedEarly.TaskId,
                    Seq = 1,
                    Phase = CapturePhases.Failed,
                    Detail = "synthetic failure before process exits",
                });
                _ = Task.Run(async () =>
                {
                    await Task.Delay(120);
                    delayedExitHandle.Exit(1);
                });
                await manager.StopCaptureAsync("req-stop-early", startedEarly.TaskId, "user_requested", CancellationToken.None);
                AssertTrue(delayedExitHandle.TryGetHasExited(out var exitedAfterStop) && exitedAfterStop);

                // Next StartCaptureAsync must succeed immediately without false capture_engine_stopping!
                var nextHandle = new FakeCaptureProcessHandle();
                launcher.OnStart = _ => nextHandle;
                var startedNext = await manager.StartCaptureAsync("req-after-early", CaptureModes.Once, CaptureRegions.Auto, () => false, CancellationToken.None);
                nextHandle.Exit(0);
                await manager.StopCaptureAsync("req-stop-next", startedNext.TaskId, "user_requested", CancellationToken.None);
            }

            // 4. P2 Cached engine with failing datamine does NOT re-download engine ZIP, deletes stale .download,
            //    and capture_datamine_corrupt emits both repair_capture and switch_to_ocr actions.
            var datamineRoot = Path.Combine(root, "datamine-isolation");
            var zipBytes = CreateCaptureEngineZipBytes("zzz-capture-engine.exe", "cached-engine-v1");
            var zipSha = Sha256Hex(zipBytes);
            var datamineV1 = TestUtf8NoBom.GetBytes("{\"version\":\"3.4.0\"}");
            var datamineV1Sha = Sha256Hex(datamineV1);
            var manifestUrl = new Uri("https://zzzcaculator.top/downloads/zzz-scanner/capture-manifest.json");
            var packageUrl = "https://zzzcaculator.top/downloads/zzz-scanner/capture/1.0.0/zzz-capture-engine.zip";
            var datamineV1Url = "https://zzzcaculator.top/downloads/zzz-scanner/capture/datamine-3.4.0.json";
            var datamineV2Url = "https://zzzcaculator.top/downloads/zzz-scanner/capture/datamine-3.4.1.json";

            var packageDownloads = 0;
            var currentDatamineVersion = "3.4.0";
            var currentDatamineUrl = datamineV1Url;
            var currentDatamineSha = datamineV1Sha;
            var currentDatamineSize = datamineV1.Length;

            using (var handler = new MockCaptureHttpHandler(req =>
            {
                var uri = req.RequestUri!.AbsoluteUri;
                if (uri == manifestUrl.AbsoluteUri)
                {
                    var manifest = new CaptureManifest
                    {
                        SchemaVersion = 1,
                        LauncherMinVersion = "1.4.0",
                        EngineVersion = "1.0.0",
                        SupportedGameVersion = "3.4",
                        Status = CaptureManifestStatuses.Ready,
                        Support = new CaptureSupport { Os = "windows", Architectures = ["x64"], MinWindowsBuild = 19041 },
                        Package = new CapturePackage
                        {
                            Id = "win-x64-pktmon",
                            PackageUrls = [packageUrl],
                            Sha256 = zipSha,
                            Size = zipBytes.Length,
                            ExpandedSize = Math.Max(zipBytes.Length, 1024),
                            Entry = "zzz-capture-engine.exe",
                        },
                        Datamine = new CaptureDatamine
                        {
                            Version = currentDatamineVersion,
                            Urls = [currentDatamineUrl],
                            Sha256 = currentDatamineSha,
                            Size = currentDatamineSize,
                        },
                    };
                    var json = JsonSerializer.Serialize(manifest, CaptureJsonContext.Default.CaptureManifest);
                    return MockCaptureHttpHandler.BytesResponse(TestUtf8NoBom.GetBytes(json), "application/json");
                }

                if (uri == packageUrl)
                {
                    packageDownloads++;
                    return MockCaptureHttpHandler.BytesResponse(zipBytes, "application/zip");
                }

                if (uri == datamineV1Url)
                {
                    return MockCaptureHttpHandler.BytesResponse(datamineV1, "application/json");
                }

                if (uri == datamineV2Url)
                {
                    return MockCaptureHttpHandler.BytesResponse(TestUtf8NoBom.GetBytes("{\"corrupted\":true}"), "application/json");
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }))
            using (var http = new HttpClient(handler))
            using (var dmManager = new CaptureProcessManager(new CaptureManagerOptions
            {
                CaptureRoot = datamineRoot,
                ResolveManifestUrl = () => manifestUrl,
                HttpClient = http,
                SystemInfoProvider = () => new CaptureSystemInfo(true, 19045, Architecture.X64, Architecture.X64),
                ProcessLauncher = new FakeCaptureProcessLauncher(),
            }))
            {
                var ready1 = await dmManager.EnsureCaptureAsync("dm-1", false, (_, _) => Task.CompletedTask, CancellationToken.None);
                AssertTrue(ready1.Ready);
                AssertEqual(1, packageDownloads);

                // Now manifest switches datamine to v2 with mismatched sha256; plant a stale .download file.
                var staleTemp = Path.Combine(dmManager.DownloadsRoot, "datamine-3.4.1.json.download");
                Directory.CreateDirectory(Path.GetDirectoryName(staleTemp)!);
                await File.WriteAllTextAsync(staleTemp, "stale-leftover");

                currentDatamineVersion = "3.4.1";
                currentDatamineUrl = datamineV2Url;
                currentDatamineSha = new string('f', 64);
                currentDatamineSize = TestUtf8NoBom.GetBytes("{\"corrupted\":true}").Length;

                CaptureFailureException? dmEx = null;
                try
                {
                    await dmManager.EnsureCaptureAsync("dm-2", false, (_, _) => Task.CompletedTask, CancellationToken.None);
                }
                catch (CaptureFailureException ex)
                {
                    dmEx = ex;
                }

                AssertTrue(dmEx is not null);
                AssertEqual("capture_datamine_corrupt", dmEx!.Code);
                AssertEqual(1, packageDownloads);
                AssertTrue(!File.Exists(staleTemp));

                var errMsg = CaptureErrors.FromException(dmEx, "ensure");
                AssertTrue(errMsg.Actions.Any(a => a.Kind == "repair_capture"));
                AssertTrue(errMsg.Actions.Any(a => a.Kind == "switch_to_ocr"));
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static async Task<ReadyCaptureManagerFixture> CreateReadyCaptureManagerAsync(
        string root,
        ICaptureProcessLauncher launcher,
        Func<DateTimeOffset> clock)
    {
        var zipBytes = CreateCaptureEngineZipBytes("zzz-capture-engine.exe", "ready-engine-binary");
        var zipSha = Sha256Hex(zipBytes);
        var datamineBytes = TestUtf8NoBom.GetBytes("{\"version\":\"3.4.0\"}");
        var datamineSha = Sha256Hex(datamineBytes);
        var manifestUrl = new Uri("https://zzzcaculator.top/downloads/zzz-scanner/capture-manifest.json");
        var packageUrl = "https://zzzcaculator.top/downloads/zzz-scanner/capture/1.0.0/zzz-capture-engine.zip";
        var datamineUrl = "https://zzzcaculator.top/downloads/zzz-scanner/capture/datamine-3.4.0.json";
        var manifest = new CaptureManifest
        {
            SchemaVersion = 1,
            LauncherMinVersion = "1.4.0",
            EngineVersion = "1.0.0",
            SupportedGameVersion = "3.4",
            Status = CaptureManifestStatuses.Ready,
            StatusMessage = "",
            Support = new CaptureSupport
            {
                Os = "windows",
                Architectures = ["x64"],
                MinWindowsBuild = 19041,
            },
            Package = new CapturePackage
            {
                Id = "win-x64-pktmon",
                PackageUrls = [packageUrl],
                Sha256 = zipSha,
                Size = zipBytes.Length,
                ExpandedSize = Math.Max(zipBytes.Length, 1024),
                Entry = "zzz-capture-engine.exe",
            },
            Datamine = new CaptureDatamine
            {
                Version = "3.4.0",
                Urls = [datamineUrl],
                Sha256 = datamineSha,
                Size = datamineBytes.Length,
            },
        };

        var handler = new MockCaptureHttpHandler(request =>
        {
            var uri = request.RequestUri!.AbsoluteUri;
            if (uri == manifestUrl.AbsoluteUri)
            {
                var json = JsonSerializer.Serialize(manifest, CaptureJsonContext.Default.CaptureManifest);
                return MockCaptureHttpHandler.BytesResponse(TestUtf8NoBom.GetBytes(json), "application/json");
            }

            if (uri == packageUrl)
            {
                return MockCaptureHttpHandler.BytesResponse(zipBytes, "application/zip");
            }

            if (uri == datamineUrl)
            {
                return MockCaptureHttpHandler.BytesResponse(datamineBytes, "application/json");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var http = new HttpClient(handler);
        var manager = new CaptureProcessManager(new CaptureManagerOptions
        {
            CaptureRoot = root,
            ResolveManifestUrl = () => manifestUrl,
            HttpClient = http,
            SystemInfoProvider = () => new CaptureSystemInfo(true, 19045, Architecture.X64, Architecture.X64),
            ProcessLauncher = launcher,
            Clock = clock,
            LeaseInterval = TimeSpan.FromMilliseconds(40),
            StatusPollInterval = TimeSpan.FromMilliseconds(25),
            GracefulStopTimeout = TimeSpan.FromMilliseconds(250),
        });
        var ensured = await manager.EnsureCaptureAsync("setup-ensure", false, (_, _) => Task.CompletedTask, CancellationToken.None);
        AssertTrue(ensured.Ready);
        return new ReadyCaptureManagerFixture(manager, http, handler);
    }

    private static async Task<string> FetchHelperTokenAsync(
        HttpClient http,
        int port,
        string origin,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/token");
        request.Headers.Add("Origin", origin);
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(token);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("token").GetString()!;
    }

    private static async Task SendEnvelopeAsync(
        ClientWebSocket socket,
        string cmd,
        object data,
        CancellationToken token)
    {
        var json = JsonSerializer.Serialize(new { cmd, data });
        var bytes = TestUtf8NoBom.GetBytes(json);
        await socket.SendAsync(bytes, WebSocketMessageType.Text, true, token);
    }

    private static async Task<JsonDocument> ReceiveEnvelopeAsync(ClientWebSocket socket, CancellationToken token)
    {
        var text = await ReceiveMessageAsync(socket, token);
        return JsonDocument.Parse(text);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException($"Condition was not met within {timeout.TotalMilliseconds:F0} ms.");
    }

    private sealed class ReadyCaptureManagerFixture(
        CaptureProcessManager manager,
        HttpClient http,
        MockCaptureHttpHandler handler) : IDisposable
    {
        public CaptureProcessManager Manager { get; } = manager;

        public void Dispose()
        {
            Manager.Dispose();
            http.Dispose();
            handler.Dispose();
        }
    }

    private sealed class MockCaptureHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = responder(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }

        public static HttpResponseMessage BytesResponse(byte[] bytes, string mediaType)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            response.Content.Headers.ContentLength = bytes.Length;
            return response;
        }
    }

    private sealed class FakeCaptureProcessLauncher : ICaptureProcessLauncher
    {
        public Func<CaptureProcessLaunchRequest, ICaptureProcessHandle>? OnStart { get; set; }

        public ICaptureProcessHandle Start(CaptureProcessLaunchRequest request)
        {
            return OnStart is not null
                ? OnStart(request)
                : new FakeCaptureProcessHandle();
        }
    }

    private sealed class FakeCaptureProcessHandle : ICaptureProcessHandle
    {
        private readonly TaskCompletionSource<int> _exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _exited;
        private int _exitCode;

        public int? ProcessId => 42424;

        public void Exit(int exitCode)
        {
            _exitCode = exitCode;
            Volatile.Write(ref _exited, 1);
            _exitTcs.TrySetResult(exitCode);
        }

        public bool TryGetHasExited(out bool hasExited)
        {
            hasExited = Volatile.Read(ref _exited) != 0;
            return true;
        }

        public bool TryGetExitCode(out int exitCode)
        {
            if (Volatile.Read(ref _exited) != 0)
            {
                exitCode = _exitCode;
                return true;
            }

            exitCode = -1;
            return false;
        }

        public async Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken token)
        {
            if (Volatile.Read(ref _exited) != 0)
            {
                return true;
            }

            var delay = Task.Delay(timeout, token);
            var completed = await Task.WhenAny(_exitTcs.Task, delay);
            return completed == _exitTcs.Task;
        }

        public void Dispose()
        {
        }
    }
}
