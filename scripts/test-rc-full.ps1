param(
    [Parameter(Mandatory)][string] $Candidate,
    [Parameter(Mandatory)][string] $EvidenceDirectory,
    [ValidateRange(0,9999)][int] $MaxItems = 0,
    [ValidateRange(-999,999)][int] $CountDelta = 0,
    [switch] $OnlyLevel15,
    [switch] $MaskInventoryCount,
    [ValidateSet('dxgi','gdi')][string] $CaptureMode = 'dxgi'
)

$ErrorActionPreference = 'Stop'
$binary = (Resolve-Path -LiteralPath $Candidate).Path
$evidence = (New-Item -ItemType Directory -Path $EvidenceDirectory -ErrorAction Stop).FullName
$hash = (Get-FileHash -LiteralPath $binary -Algorithm SHA256).Hash
$started = [DateTimeOffset]::Now
$arguments = @(
    ('"{0}"' -f $binary), '--scan-once', '--fast-mode',
    '--row-advance-mode', 'wheel', '--selection-anchor', 'verify',
    '--capture-mode', $CaptureMode, '--max-items', [string]$MaxItems,
    '--rarities', 'S,A,B', '--profile-routing', 'strict',
    '--output-root', ('"{0}"' -f (Join-Path $evidence 'scans'))
)
if (-not $OnlyLevel15) { $arguments += '--include-non15' }
if ($CountDelta -ne 0) { $arguments += @('--debug-inventory-count-delta', [string]$CountDelta) }
if ($MaskInventoryCount) { $arguments += '--debug-unknown-count' }
# The child controls the mouse. Launch only for an explicitly authorized live test.
$child = Start-Process -FilePath (Get-Command dotnet.exe).Source -ArgumentList $arguments -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput (Join-Path $evidence 'stdout.log') -RedirectStandardError (Join-Path $evidence 'stderr.log')
$record = [ordered]@{ pid = $child.Id; started = $started; sha256 = $hash; arguments = $arguments }
$record | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidence 'started.json') -Encoding utf8
$child.WaitForExit()
$record.finished = [DateTimeOffset]::Now
$record.exitCode = $child.ExitCode
$record | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidence 'exit.json') -Encoding utf8
exit $child.ExitCode
