#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $DevRoot,
    [Parameter(Mandatory)][string] $SourceArchiveRoot,
    [Parameter(Mandatory)][string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$dev = (Resolve-Path -LiteralPath $DevRoot).Path
$archive = (Resolve-Path -LiteralPath $SourceArchiveRoot).Path
if (Test-Path -LiteralPath $OutputDirectory) {
    throw '输出目录已存在，为保留现场，拒绝覆盖。'
}
$out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$trace = @(Get-ChildItem -Path (Join-Path $archive '1.0.53-p0-live/20261201-085719/r1-dxgi/*/trace-manifest.json') -File)
if ($trace.Count -ne 1 -or
    (Get-FileHash -LiteralPath $trace[0].FullName).Hash -cne '959D185B631DB0745701277FCFD34C254F64A58A46F0EC79779656F5F4954A22') {
    throw '需要与已登记几何一致的唯一开发集清单。'
}

$artifacts = (New-Item -ItemType Directory -Path (Join-Path $out 'r2-artifacts')).FullName
$PSNativeCommandUseErrorActionPreference = $false
$build = & dotnet build (Join-Path $dev 'Tests/ZZZ-Scanner.Next.RegressionTests.csproj') `
    -c Release -p:NuGetAudit=false -p:UseArtifactsOutput=true -p:ArtifactsPath=$artifacts 2>&1
$buildExit = $LASTEXITCODE
$build | Set-Content -LiteralPath (Join-Path $out 'r2-build.log')
if ($buildExit -ne 0) { throw "R2 离线评测构建失败 ($buildExit)" }

$runner = Join-Path $artifacts 'bin/ZZZ-Scanner.Next.RegressionTests/release/ZZZ-Scanner.Next.RegressionTests.dll'
$run = & dotnet $runner --s11-r2 $trace[0].FullName $out 2>&1
$runExit = $LASTEXITCODE
$run | Set-Content -LiteralPath (Join-Path $out 'r2-run.log')
$run | ForEach-Object { Write-Output $_ }
$runText = $run -join "`n"
if ($runExit -ne 0 -or $runText -notmatch 's11_r2\.completed=true;') {
    throw "R2 离线评测运行失败 ($runExit)"
}

$reportPath = Join-Path $out 's11-r2-report.json'
if (-not (Test-Path -LiteralPath $reportPath)) { throw 'R2 报告缺失。' }
$leaks = @(Select-String -LiteralPath $reportPath -Pattern '([A-Za-z]:[\/]|\\Users\\)' -CaseSensitive:$false)
if ($leaks.Count -ne 0) { throw 'R2 报告疑似包含个人路径。' }
$report = Get-Content -LiteralPath $reportPath -Raw -Encoding utf8 | ConvertFrom-Json
if ($report.scenarioCount -ne 52 -or $report.modeCount -ne 4 -or
    $report.nonDeliverableViolations -ne 0) {
    throw 'R2 报告场景数或不可交付标记不符合预期。'
}
Write-Output "R2 合成场景诊断完成，候选安全通过=$($report.candidateSafetyPass)，错误提前=$($report.unsafeEarlyAccepts)，负例误收=$($report.unexpectedRejectOracleAccepts)，正例未触发=$($report.missedPositiveTriggers)，未来帧依赖=$($report.prefixDependenceFailures)。"
if (-not $report.candidateSafetyPass) {
    Write-Error 'R2 报告已生成，但候选安全验收失败。此结果不得作为候选通过使用。' -ErrorAction Continue
    exit 2
}
exit 0
