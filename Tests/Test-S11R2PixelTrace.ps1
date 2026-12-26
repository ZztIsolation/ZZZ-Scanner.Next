#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $DevRoot,
    [Parameter(Mandatory)][string] $ObservationPath,
    [Parameter(Mandatory)][string] $ReferenceExport,
    [Parameter(Mandatory)][string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$dev = (Resolve-Path -LiteralPath $DevRoot).Path
$obs = (Resolve-Path -LiteralPath $ObservationPath).Path
$reference = (Resolve-Path -LiteralPath $ReferenceExport).Path
if (Test-Path -LiteralPath $OutputDirectory) { throw '拒绝覆盖已有离线复算目录。' }
$out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$artifacts = (New-Item -ItemType Directory -Path (Join-Path $out 'live-replay-artifacts')).FullName
$PSNativeCommandUseErrorActionPreference = $false
$build = & dotnet build (Join-Path $dev 'Tests/ZZZ-Scanner.Next.RegressionTests.csproj') `
    -c Release -p:NuGetAudit=false -p:UseArtifactsOutput=true -p:ArtifactsPath=$artifacts 2>&1
$buildExit = $LASTEXITCODE
$build | Set-Content -LiteralPath (Join-Path $out 'live-replay-build.log')
if ($buildExit -ne 0) { throw "R2 真机影子复算工具构建失败 ($buildExit)" }
$runner = Join-Path $artifacts 'bin/ZZZ-Scanner.Next.RegressionTests/release/ZZZ-Scanner.Next.RegressionTests.dll'
$run = & dotnet $runner --s11-r2-live $obs $reference $out 2>&1
$runExit = $LASTEXITCODE
$run | Set-Content -LiteralPath (Join-Path $out 'live-replay-run.log')
$run | ForEach-Object { Write-Output $_ }
$runText = $run -join "`n"
if ($runExit -ne 0 -or $runText -notmatch 's11_r2_live_replay\.completed=true;') {
    throw "R2 真机影子离线复算失败 ($runExit)"
}
$reportPath = Join-Path $out 's11-r2-live-replay.json'
if (-not (Test-Path -LiteralPath $reportPath)) { throw '真机影子复算报告缺失。' }
$leaks = @(Select-String -LiteralPath $reportPath -Pattern '([A-Za-z]:[\/]|\\Users\\)' -CaseSensitive:$false)
if ($leaks.Count -ne 0) { throw '真机影子复算报告疑似包含个人路径。' }
$report = Get-Content -LiteralPath $reportPath -Raw -Encoding utf8 | ConvertFrom-Json
if ($report.deliverability -notlike '*non_deliverable*' -or $report.eligibleCells -le 0 -or
    @($report.candidateFrameOcrAgainstSameRunP0Export.PSObject.Properties).Count -ne 6) {
    throw '真机影子复算缺少不可交付声明或有效样本。'
}
Write-Output "真机真实帧逐格离线复算完成。样本=$($report.eligibleCells)，候选只作可读性研究，不代表正确性或可交付。"
