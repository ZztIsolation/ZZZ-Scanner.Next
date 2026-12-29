param(
    [Parameter(Mandatory)][string] $Candidate,
    [Parameter(Mandatory)][string] $EvidenceDirectory,
    [ValidateRange(0,9999)][int] $MaxItems = 0,
    [ValidateRange(-999,999)][int] $CountDelta = 0,
    [switch] $OnlyLevel15,
    [switch] $OnlyS,
    [switch] $NoBringToFront,
    [ValidateRange(1,3600)][int] $TimeoutSeconds = 1200,
    [switch] $MaskInventoryCount,
    [ValidateSet('dxgi','gdi')][string] $CaptureMode = 'dxgi'
)

$ErrorActionPreference = 'Stop'
if ($env:ZZZ_SCANNER_SELECTION_ANCHOR -and $env:ZZZ_SCANNER_SELECTION_ANCHOR -ine 'verify') {
    throw '环境覆盖了选中框验证配置，未启动扫描。'
}
$binary = (Resolve-Path -LiteralPath $Candidate).Path
$appHost = [IO.Path]::GetExtension($binary) -ieq '.exe'
if ($appHost) {
    $launcher = $binary
    $binary = [IO.Path]::ChangeExtension($launcher, '.dll')
    $launcherHash = (Get-FileHash -LiteralPath $launcher).Hash
} else {
    $launcher = (Get-Command dotnet.exe).Source
}
. "$PSScriptRoot/rc-evidence.ps1"
$gridPairs = (Get-RcProducerStamp $binary) -ceq '2.0.2' -or $env:ZZZ_SCANNER_202_DOUBLE -ceq '1'
$evidence = (New-Item -ItemType Directory -Path $EvidenceDirectory -ErrorAction Stop).FullName
$hash = (Get-FileHash -LiteralPath $binary -Algorithm SHA256).Hash
$started = [DateTimeOffset]::Now
$arguments = @(
    '--scan-once', '--fast-mode',
    '--row-advance-mode', 'wheel', '--selection-anchor', 'verify',
    '--capture-mode', $CaptureMode, '--max-items', [string]$MaxItems,
    '--rarities', $(if ($OnlyS) { 'S' } else { 'S,A,B' }), '--profile-routing', 'strict',
    '--output-root', ('"{0}"' -f (Join-Path $evidence 'scans'))
)
if (!$appHost) { $arguments = @(('"{0}"' -f $binary)) + $arguments }
if (-not $OnlyLevel15) { $arguments += '--include-non15' }
if ($NoBringToFront) { $arguments += '--no-bring-to-front' }
if ($CountDelta -ne 0) { $arguments += @('--debug-inventory-count-delta', [string]$CountDelta) }
if ($MaskInventoryCount) { $arguments += '--debug-unknown-count' }
# The child controls the mouse. Launch only for an explicitly authorized live test.
$child = Start-Process -FilePath $launcher -ArgumentList $arguments -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput (Join-Path $evidence 'stdout.log') -RedirectStandardError (Join-Path $evidence 'stderr.log')
$record = [ordered]@{ pid = $child.Id; started = $started; sha256 = $hash; arguments = $arguments }
$record.gridPairs = $gridPairs
if ($appHost) { $record.appHostSha256 = $launcherHash }
$record.observation = switch -CaseSensitive ($env:ZZZ_SCANNER_C4_SHADOW) {
    '1' { 'shadow' }
    'legacy' { 'legacy' }
    default { 'off' }
}
$record | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidence 'started.json') -Encoding utf8
if (-not $child.WaitForExit($TimeoutSeconds * 1000)) {
    $record.timedOut = $true
    if (-not $child.HasExited) { $child.Kill() }
    $child.WaitForExit()
}
$record.finished = [DateTimeOffset]::Now
$record.exitCode = $child.ExitCode
$record | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidence 'exit.json') -Encoding utf8
exit $child.ExitCode
