# Offline only. Build with a dedicated entry point in a fresh, ignored copy.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$dest = Join-Path $root ("Experiments/1.0.54-rc3.2-e/fault-reproduction/end-" + [Guid]::NewGuid().ToString("N"))
[void](New-Item -ItemType Directory -Path $dest)
foreach ($name in 'Cleaning','Core','Data','Interop','Ocr','Scanning','Ui','WebSocket') {
    Copy-Item -LiteralPath (Join-Path $root $name) -Destination $dest -Recurse
}
foreach ($name in 'app.manifest','ZZZ-Scanner.Next.csproj','Program.cs','Program.SelectionAnchor.cs','Tests/Rc32EEndSocket.cs','Tests/Rc32EEndSchedule.cs') {
    Copy-Item -LiteralPath (Join-Path $root $name) -Destination $dest
}
$scripts = New-Item -ItemType Directory -Path (Join-Path $dest scripts)
Copy-Item -LiteralPath (Join-Path $root 'scripts/rc-evidence-versions.json') -Destination $scripts.FullName

# Require each splice to match exactly once. Refuse to run after incompatible refactors.
function Edit-EndHarness([string]$File, [string]$Start, [string]$Until, [string]$Body) {
    $path = Join-Path $dest $File
    $raw = [IO.File]::ReadAllText($path).Replace("`r`n","`n")
    $Start = $Start.Replace("`r`n","`n")
    $Until = $Until.Replace("`r`n","`n")
    $startAt = $raw.IndexOf($Start,[StringComparison]::Ordinal)
    if ($startAt -lt 0 -or $startAt -ne $raw.LastIndexOf($Start,[StringComparison]::Ordinal)) { throw "Ambiguous: $Start" }
    $after = $startAt + $Start.Length
    if ($Until) {
        $after = $raw.IndexOf($Until,$after,[StringComparison]::Ordinal)
        if ($after -lt 0 -or $after -ne $raw.LastIndexOf($Until,[StringComparison]::Ordinal)) { throw "Ambiguous: $Until" }
    }
    [IO.File]::WriteAllText($path,$raw.Substring(0,$startAt) + $Body + $raw.Substring($after))
}
$controller = 'Scanning/ScanController.cs'
Edit-EndHarness $controller 'FastOcrAssistEngine? fastOcrAssist = null;' '' ''
Edit-EndHarness $controller '            using var window = GameWindow.Find(options.ProcessName);' 'foreach (var worker in ocrWorkers)' @'
var first = new TaskCompletionSource();
Task[] ocrWorkers = [first.Task, Task.CompletedTask];
var resultConsumer = Task.CompletedTask;
try
{
    counters.Inventory = new InventoryCountState(2, 2);
    counters.Inventory.ConfirmSingle(2, false, 36, verifiedTop: true);
    sessionDiagnostics = new ScanSessionDiagnostics();
'@
Edit-EndHarness $controller 'if (inventory.Confirmed != 0)' 'captureCompleted = true;' @'
await EndSchedule.Produce(ocrResults, first, counters, linked.Token);
counters.TraversalComplete = true;
'@
Edit-EndHarness $controller 'captureCompleted = true;' '' 'captureCompleted = true; EndSchedule.AfterCapture(first);'
Edit-EndHarness $controller 'if (options.CaptureMode == CaptureMode.Dxgi || window.DxgiCachedFrameCount' 'linked.Cancel();
        }
        catch (Exception ex)' ''
Edit-EndHarness $controller 'var canceled = claimTerminal?.Invoke() == false' '' 'EndSchedule.Barrier("before-decision"); var canceled = claimTerminal?.Invoke() == false'
Edit-EndHarness 'Scanning/ScanController.OcrResultCommitter.cs' 'nextIndex = FlushOcrResults(pending, nextIndex, allowGaps: false,' '' 'EndSchedule.Pending(result.Index); nextIndex = FlushOcrResults(pending, nextIndex, allowGaps: false,'
Edit-EndHarness 'Scanning/ScanCheckpoint.cs' 'JsonSerializer.Serialize(output, items, JsonDefaults.Write);' '' @'
JsonSerializer.Serialize(output, items, JsonDefaults.Write);
if (Path.GetFileName(path) == "export.json") EndSchedule.Barrier("temp-open");
'@
Edit-EndHarness 'Scanning/ScanCheckpoint.cs' 'File.Move(temp, path, overwrite);' '' @'
if (Path.GetFileName(path) == "export.json") EndSchedule.BlockRenameIfRequested(path);
if (Path.GetFileName(path) == "export.json") EndSchedule.Barrier("before-move");
File.Move(temp, path, overwrite);
if (Path.GetFileName(path) == "export.json") EndSchedule.Barrier("after-move");
'@
Edit-EndHarness 'WebSocket/WebSocketHost.cs' 'if (decision.StopRequested) throw new OperationCanceledException();' '' @'
EndSchedule.Barrier("before-ws-check");
if (decision.StopRequested) throw new OperationCanceledException();
EndSchedule.Barrier("after-ws-check");
'@
# Omit GUI setup and the real scan mutex. The CLI wrapper still writes its own result and chooses exit code.
Edit-EndHarness 'Program.cs' 'private static int RunScanOnce(string[] args)' 'var controller = new ScanController(ScanProfileFile.Load(), WikiData.Load());
            var result = controller.ScanAsync(options, progress, cts.Token, dir => sessionDirectory = dir)' @'
private static int RunScanOnce(string[] args)
{
    var sessionDirectory = "";
    try {
        var options = new ScanOptions { ProcessName = "OfflineEndFixture", StopAtNonLevel15 = false };
        using var cts = new CancellationTokenSource();
        EndSchedule.Stop = () => { cts.Cancel(); return null; };
        var progress = new Progress<ScanProgress>();
'@
Edit-EndHarness 'Program.cs' 'if (scanMutexAcquired)
            {
                scanMutex.ReleaseMutex();
            }
        }
    }

    private static int RunEdgeScrollProbe(' '' 'EndSchedule.Stop = null; } } private static int RunEdgeScrollProbe('
Write-Output "Offline END-01/02 harness at $dest"
$project = Join-Path $dest 'ZZZ-Scanner.Next.csproj'
$cache = (Get-Content (Join-Path $root 'obj/project.assets.json') -Raw | ConvertFrom-Json).packageFolders.PSObject.Properties.Name | Select-Object -First 1
if (!(Test-Path -LiteralPath $cache -PathType Container)) { throw "No local NuGet cache" }
dotnet restore $project --source $cache -p:NuGetAudit=false
if ($LASTEXITCODE) { throw 'Offline restore failed' }
dotnet build $project --no-restore -c Release -p:UseSharedCompilation=false -nodeReuse:false -p:StartupObject=EndSchedule -p:DefineConstants=RC_END_COPY
if ($LASTEXITCODE) { throw 'Instrumented build failed' }
dotnet (Join-Path $dest 'bin/Release/net8.0-windows/ZZZ-Scanner.Next.dll') --end-copy
if ($LASTEXITCODE -notin 0,1) { throw 'Instrumented run failed' }
exit $LASTEXITCODE
