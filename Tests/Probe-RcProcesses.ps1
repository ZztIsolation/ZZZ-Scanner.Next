# Isolated loopback integration. The normal entry point registers a URL handler
# and owns a fixed port. Dispatch to the unmodified DLL's HTTP handler instead.
[CmdletBinding()]
param(
    [string]$Calculator = '../zzz_calculator',
    [string]$ScannerDir = 'bin/Release/net8.0-windows',
    [string]$HelperDll = 'Launcher/bin/Release/net8.0-windows/ZZZ-Scanner-Helper.dll',
    [string]$BrowserScript = '',
    [string]$ReleaseDir = '',
    [string]$ReplayFixture = '',
    [string]$LauncherMinVersion = '1.4.0',
    [switch]$DelayedFixture,
    [string]$LiveUpgradeDir = '',
    [string]$ExpectedExportPath = ''
)
$ErrorActionPreference = 'Stop'
$base = Split-Path $PSScriptRoot
$Calculator = (Resolve-Path -LiteralPath $Calculator).Path
$HelperDll = (Resolve-Path -LiteralPath $HelperDll).Path
if ($ReleaseDir -and ($DelayedFixture -or $ReplayFixture -or $PSBoundParameters.ContainsKey('ScannerDir'))) {
    throw 'Select a release or a fixture, not both.'
}
if ($ReplayFixture -and (!$DelayedFixture -or $ReplayFixture -notmatch '^[a-f0-9]{32}$')) {
    throw 'ReplayFixture requires -DelayedFixture and a prior isolated fixture run id.'
}
if ($DelayedFixture -and $BrowserScript) { throw 'DelayedFixture runs only with the offline client' }
$clientArgs = @()
if ($LiveUpgradeDir -or $ExpectedExportPath) {
    if (!$LiveUpgradeDir -or !$ExpectedExportPath -or !$ReleaseDir -or $BrowserScript) {
        throw 'Live upgrade requires -ReleaseDir (old), -LiveUpgradeDir (new), -ExpectedExportPath and no custom client.'
    }
    $BrowserScript = Join-Path $PSScriptRoot 'probe-rc-upgrade-live.mjs'
    $upgradeManifest = @(Get-ChildItem -LiteralPath $LiveUpgradeDir -File -Filter 'scanner-manifest-*.json')
    if ($upgradeManifest.Count -ne 1) { throw 'Expected one upgrade manifest' }
    $clientArgs = @($upgradeManifest[0].FullName, (Resolve-Path -LiteralPath $ExpectedExportPath).Path)
}
$client = if ($BrowserScript) { (Resolve-Path -LiteralPath $BrowserScript).Path } else { Join-Path $PSScriptRoot 'probe-rc-processes.mjs' }
$run = Join-Path $base ('Experiments/1.0.54-rc3.2-e/integration/processes/' + [Guid]::NewGuid().ToString('N'))
$hostDir = (New-Item -ItemType Directory -Path "$run/host").FullName
Write-Host "Evidence: $run"
$cache = (Get-Content "$base/obj/project.assets.json" -Raw | ConvertFrom-Json).packageFolders.PSObject.Properties.Name | Select-Object -First 1
if (!(Test-Path -LiteralPath $cache -PathType Container)) { throw 'No local NuGet cache' }
function Build-Probe([string]$directory) {
    dotnet build $directory -c Release --source $cache -p:NuGetAudit=false -p:UseSharedCompilation=false -nodeReuse:false
    if ($LASTEXITCODE) { throw 'Offline build failed' }
}
if ($ReplayFixture) {
    $prior = Join-Path (Split-Path $run) $ReplayFixture
    $record = Get-Content "$prior/builds.json" -Raw | ConvertFrom-Json
    $ScannerDir = "$prior/fixture/bin/Release/net8.0-windows"
    if (!$record.delayedFixture -or (Get-FileHash "$ScannerDir/ZZZ-Scanner.Next.dll").Hash -ne $record.scanner) {
        throw 'Stored fixture mismatch'
    }
} elseif ($DelayedFixture) {
    $src = (New-Item -ItemType Directory -Path "$run/fixture").FullName
    foreach ($name in 'Cleaning','Core','Data','Interop','Ocr','Scanning','Ui','WebSocket','app.manifest','ZZZ-Scanner.Next.csproj','Program.cs','Program.SelectionAnchor.cs') {
        Copy-Item -LiteralPath "$base/$name" -Destination $src -Recurse
    }
    [void](New-Item -ItemType Directory -Path "$src/scripts")
    Copy-Item -LiteralPath "$base/scripts/rc-evidence-versions.json" -Destination "$src/scripts"
    $path = "$src/Scanning/ScanController.cs"
    $source = [IO.File]::ReadAllText($path)
    $anchor = 'var requestedFastMode = options.FastMode;'
    if (!$source.Contains($anchor) -or $source.IndexOf($anchor) -ne $source.LastIndexOf($anchor)) { throw 'Ambiguous controller fixture insertion' }
    [IO.File]::WriteAllText($path,$source.Replace($anchor,@'
if (options != null) {
    if (options.ProcessName == "ExitFixture") {
        await Task.Delay(150, cancellationToken);
        Environment.Exit(67);
    }
    await Task.Delay(30000, cancellationToken);
    throw new TimeoutException("Heartbeat fixture not cancelled");
}
var requestedFastMode = options!.FastMode;
'@))
    Build-Probe $src
    $ScannerDir = "$src/bin/Release/net8.0-windows"
}
if ($ReleaseDir) {
    $ReleaseDir = (Resolve-Path -LiteralPath $ReleaseDir).Path
    $sourceManifest = @(Get-ChildItem -LiteralPath $ReleaseDir -File -Filter 'scanner-manifest-*.json')
    if ($sourceManifest.Count -ne 1) { throw 'Expected a single release manifest' }
    $manifest = Get-Content -LiteralPath $sourceManifest[0].FullName -Raw | ConvertFrom-Json -AsHashtable
    if ($manifest.schemaVersion -ne 3 -or $manifest.packages.Count -ne 2) { throw 'Expected dual-package schema 3' }
    $hashes = @{}
    foreach ($package in $manifest.packages) {
        if ($package.id -notin 'win-x64-fdd','win-x64-self-contained' -or $hashes.ContainsKey($package.id)) {
            throw 'Unexpected release package'
        }
        $name = "ZZZ-Scanner.Next-$($package.id).zip"
        $archive = Join-Path $ReleaseDir $name
        if ((Get-Item -LiteralPath $archive).Length -ne $package.size -or
            (Get-FileHash -LiteralPath $archive).Hash -ne $package.sha256) { throw "Invalid release archive $name" }
        $dll = @($package.files | Where-Object path -eq 'ZZZ-Scanner.Next.dll')
        if ($dll.Count -ne 1) { throw "Missing DLL declaration in $name" }
        $hashes[$package.id] = $dll[0].sha256
        # Relative URLs resolve against the isolated manifest's random loopback port.
        $package.packageUrls = @("./$name")
        Copy-Item -LiteralPath $archive -Destination $run
    }
    $scannerHash = $null # determined by the Helper's package selection
    $manifestHash = (Get-FileHash $sourceManifest[0].FullName).Hash
} else {
    $ScannerDir = (Resolve-Path -LiteralPath $ScannerDir).Path
    $scanner = "$ScannerDir/ZZZ-Scanner.Next.dll"
    $scannerHash = (Get-FileHash $scanner).Hash
    $version = [Reflection.AssemblyName]::GetAssemblyName($scanner).Version.ToString(3)
    # Include Windows runtime assets, excluding previous results and other targets.
    $payload = Get-ChildItem -LiteralPath $ScannerDir -File -Recurse | Where-Object {
        [IO.Path]::GetRelativePath($ScannerDir,$_.FullName).Replace('\','/') -match '^(?:[^/]+\.(?:exe|dll|json)|(?:Data|Resources|zh-Hans|runtimes/win-x64)/.+)$'
    }
    $zip = [IO.Compression.ZipFile]::Open("$run/scanner.zip",'Create')
    try {
        $fileTable = foreach ($file in $payload) {
            $rel = [IO.Path]::GetRelativePath($ScannerDir,$file.FullName).Replace('\','/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$file.FullName,$rel,'Fastest')
            @{path=$rel; size=$file.Length; sha256=(Get-FileHash $file.FullName).Hash}
        }
    } finally { $zip.Dispose() }
    $package = @{
        packageUrls=@('./scanner.zip'); files=$fileTable
        size=(Get-Item "$run/scanner.zip").Length; expandedSize=[long]($payload | Measure-Object Length -Sum).Sum
        sha256=(Get-FileHash "$run/scanner.zip").Hash; entry='ZZZ-Scanner.Next.exe'
    }
    # Both fixture entries refer to one test build. Only a real ReleaseDir can
    # demonstrate installation of distinct production archives.
    $manifest = @{
        schemaVersion=3; launcherMinVersion=$LauncherMinVersion; scannerVersion=$version
        support=@{os='windows';architectures=@('x64');minWindowsBuild=17763}
        packages=@(
            ($package + @{id='win-x64-fdd';mode='framework-dependent';framework=@{name='Microsoft.WindowsDesktop.App';major=8;minVersion='8.0.0'}})
            ($package + @{id='win-x64-self-contained';mode='self-contained'})
        )
    }
}
$manifest | ConvertTo-Json -Depth 12 | Set-Content "$run/manifest.json" -Encoding utf8NoBOM
$builds = @{
    helper=(Get-FileHash $HelperDll).Hash; scanner=$scannerHash; release=[bool]$ReleaseDir
    client=(Get-FileHash $client).Hash; delayedFixture=$DelayedFixture.IsPresent
    bridge=(Get-FileHash "$Calculator/webapp/src/runtime/scanner-bridge.js").Hash
}
if ($ReleaseDir) { $builds.releaseManifest = $manifestHash }
if ($LiveUpgradeDir) {
    $builds.upgradeManifest = (Get-FileHash -LiteralPath $upgradeManifest[0].FullName).Hash
}
$builds | ConvertTo-Json | Set-Content "$run/builds.json"
'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0-windows</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>' | Set-Content "$hostDir/Host.csproj"
@'
using System.Net;
using System.Net.Sockets;
using System.Reflection;
var run = Environment.CurrentDirectory;
using var probe = new TcpListener(IPAddress.Loopback, 0);
probe.Start();
var address = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
probe.Stop();
Environment.SetEnvironmentVariable("ZZZ_SCANNER_DATA_ROOT", Path.Combine(run, "profile"));
Environment.SetEnvironmentVariable("ZZZ_CAPTURE_DATA_ROOT", Path.Combine(run, "unused"));
Environment.SetEnvironmentVariable("ZZZ_SCANNER_DOWNLOAD_BASE", address);
Environment.SetEnvironmentVariable("NO_PROXY", "127.0.0.1,localhost");
using var http = new HttpListener();
http.Prefixes.Add(address + "/");
http.Start();
var type = Assembly.LoadFrom(args[0]).GetType("ZZZScannerHelper.Program+HelperServer", true);
using var server = (IDisposable)Activator.CreateInstance(type, new object[]{ null });
var dispatch = type.GetMethod("HandleContextAsync", BindingFlags.Instance | BindingFlags.NonPublic)
    ?? throw new MissingMethodException();
File.WriteAllText("address.tmp",address);
File.Move("address.tmp","address.txt");
while (true) {
    var ctx = await http.GetContextAsync();
    _ = Task.Run(async () => {
        var filename = ctx.Request.Url.AbsolutePath switch {
            "/downloads/zzz-scanner/manifest.json" => "manifest.json",
            "/downloads/zzz-scanner/scanner.zip" => "scanner.zip",
            "/downloads/zzz-scanner/ZZZ-Scanner.Next-win-x64-fdd.zip" => "ZZZ-Scanner.Next-win-x64-fdd.zip",
            "/downloads/zzz-scanner/ZZZ-Scanner.Next-win-x64-self-contained.zip" => "ZZZ-Scanner.Next-win-x64-self-contained.zip",
            "/downloads/zzz-scanner/upgrade/ZZZ-Scanner.Next-win-x64-fdd.zip" => Path.Combine("upgrade", "ZZZ-Scanner.Next-win-x64-fdd.zip"),
            "/downloads/zzz-scanner/upgrade/ZZZ-Scanner.Next-win-x64-self-contained.zip" => Path.Combine("upgrade", "ZZZ-Scanner.Next-win-x64-self-contained.zip"),
            _ => null
        };
        if (filename == null) {
            await (Task)dispatch.Invoke(server, new object[] {ctx, CancellationToken.None});
            return;
        }
        using var response = ctx.Response;
        using var input = File.OpenRead(filename);
        response.ContentLength64 = input.Length;
        await input.CopyToAsync(response.OutputStream);
    });
}
'@ | Set-Content "$hostDir/Program.cs"
Build-Probe $hostDir
$helper = Start-Process -FilePath 'dotnet' -ArgumentList @("`"$hostDir/bin/Release/net8.0-windows/Host.dll`"", "`"$HelperDll`"") -WorkingDirectory $run -WindowStyle Hidden -PassThru -RedirectStandardError "$run/host.err" -RedirectStandardOutput "$run/host.log"
try {
    $until = [DateTime]::UtcNow.AddSeconds(15)
    while (!(Test-Path "$run/address.txt")) {
        if ($helper.HasExited -or [DateTime]::UtcNow -gt $until) { throw 'Helper host did not start' }
        Start-Sleep -Milliseconds 100
    }
    $address = Get-Content "$run/address.txt" -Raw
    node $client $address $Calculator $run @clientArgs
    if ($LASTEXITCODE) { throw 'Client failed' }
    $installed = @(Get-ChildItem "$run/profile/runtime" -File -Filter 'ZZZ-Scanner.Next.dll' -Recurse)
    if ($installed.Count -ne 1) { throw 'Expected one installed scanner' }
    $selected = $installed[0].Directory.Name
    if ($ReleaseDir) { $scannerHash = $hashes[$selected] }
    if ((Get-FileHash $installed[0].FullName).Hash -ne $scannerHash) { throw 'Installed scanner mismatch' }
    $builds.scanner = $scannerHash
    $builds.package = $selected
    $builds | ConvertTo-Json | Set-Content "$run/builds.json"
} finally {
    Start-Sleep -Milliseconds 500
    if (!$helper.HasExited) { $helper.Kill($true); $helper.WaitForExit() }
    $helper.Dispose()
}
