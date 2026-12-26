#requires -Version 7.0
<#
.SYNOPSIS
    M1-Step2A S12 layered synthetic evaluation (Layer-1 33 / Layer-2 26) and real .54 OCR + Strict template replay
    on B85, B97 (10-ROI vs 12-ROI) and H40 historical trace.

.DESCRIPTION
    - Refuses a pre-existing OutputDirectory (never overwrites prior evidence).
    - Builds Tests/ZZZ-Scanner.Next.RegressionTests.csproj into an isolated ArtifactsPath under $env:TEMP
      (never inside Experiments/, so no .cs/obj glob CS0579 collisions and repo bin/obj stay untouched).
    - Runs --s12-layered-eval-201 (exit 0 iff Layer-1 gate passes) and --s12-live-replay-201 on B-deep720-pixel-r1 and r1-dxgi.
    - Stores only JSON reports and logs under OutputDirectory, and cleans the temporary ArtifactsPath afterwards.
#>
[CmdletBinding()]
param(
    [string] $DevRoot = (Split-Path -Parent $PSScriptRoot),
    [string] $OutputDirectory = '',
    [string] $ObservationPath = '',
    [string] $ExpectedExportPath = '',
    [string] $HistoricalManifestPath = '',
    [string] $SourceArchiveRoot = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $false

$dev = (Resolve-Path -LiteralPath $DevRoot).Path
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $dev ('Experiments/2.0.1/M1-S12-eval-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
if (Test-Path -LiteralPath $OutputDirectory) {
    throw "输出目录已存在，为保留现场拒绝覆盖：$OutputDirectory"
}

$outDir = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$layeredOut = (New-Item -ItemType Directory -Path (Join-Path $outDir 'layered')).FullName
$liveOut = (New-Item -ItemType Directory -Path (Join-Path $outDir 'live-replay')).FullName

# Resolve B pixel observation (B-deep720-pixel-r1) and its same-run P0 export.json
$obs = ''
if (-not [string]::IsNullOrWhiteSpace($ObservationPath)) {
    $obs = (Resolve-Path -LiteralPath $ObservationPath).Path
} else {
    $bScanGlob = Join-Path $dev 'Experiments/2.0.1/R2-live-20261225-001/B-deep720-pixel-r1/scans/*/s04-observation.json'
    $bCandidates = @(Get-ChildItem -Path $bScanGlob -File -ErrorAction SilentlyContinue | Where-Object { Test-Path -LiteralPath (Join-Path $_.DirectoryName 'export.json') })
    if ($bCandidates.Count -ne 1) {
        throw "需要唯一的 B-deep720-pixel-r1 s04-observation.json（含同目录 export.json），实际找到 $($bCandidates.Count) 个。"
    }
    $obs = $bCandidates[0].FullName
}
$export = ''
if (-not [string]::IsNullOrWhiteSpace($ExpectedExportPath)) {
    $export = (Resolve-Path -LiteralPath $ExpectedExportPath).Path
} else {
    $export = (Resolve-Path -LiteralPath (Join-Path (Split-Path -Parent $obs) 'export.json')).Path
}

# Resolve r1-dxgi historical trace-manifest.json (read-only source data)
$manifestPath = ''
if (-not [string]::IsNullOrWhiteSpace($HistoricalManifestPath)) {
    if (-not (Test-Path -LiteralPath $HistoricalManifestPath -PathType Leaf)) { throw "-HistoricalManifestPath 指定的 trace-manifest.json 不存在：$HistoricalManifestPath" }
    $manifestPath = (Resolve-Path -LiteralPath $HistoricalManifestPath).Path
} else {
    $archiveRoots = @()
    if (-not [string]::IsNullOrWhiteSpace($SourceArchiveRoot)) { $archiveRoots += $SourceArchiveRoot }
    $archiveRoots += (Join-Path $dev 'Experiments')
    $found = @()
    foreach ($root in $archiveRoots) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        $glob = Join-Path $root '1.0.53-p0-live/20261201-085719/r1-dxgi/*/trace-manifest.json'
        $found += @(Get-ChildItem -Path $glob -File -ErrorAction SilentlyContinue)
    }
    $found = @($found | Sort-Object FullName -Unique)
    if ($found.Count -ne 1) { throw "需要唯一的 r1-dxgi trace-manifest.json，实际找到 $($found.Count) 个。请用 -HistoricalManifestPath 显式指定 trace-manifest.json，或用 -SourceArchiveRoot 指定归档根目录（其下含 1.0.53-p0-live/20261201-085719/r1-dxgi/*/trace-manifest.json）。" }
    $manifestPath = $found[0].FullName
}
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $manifestPath).Hash -cne '959D185B631DB0745701277FCFD34C254F64A58A46F0EC79779656F5F4954A22') {
    throw 'r1-dxgi trace-manifest.json 摘要与登记开发集不符。'
}

# Verify gitignored ONNX model is present in dev source tree (so csproj copies it to isolated output)
$devOnnx = Join-Path $dev 'Resources/models/PP-OCRv5_mobile_rec_infer.onnx'
if (-not (Test-Path -LiteralPath $devOnnx)) { throw "开发区缺少 ONNX 模型：$devOnnx" }

$tempRoot = (Resolve-Path -LiteralPath $env:TEMP).Path
if ($tempRoot.StartsWith($dev, [StringComparison]::OrdinalIgnoreCase)) {
    throw "拒绝在仓库目录内使用 TEMP ArtifactsPath：$tempRoot"
}
$artifactsDir = Join-Path $tempRoot ('zzz-s12-eval-artifacts-' + [guid]::NewGuid().ToString('N'))

try {
    $null = New-Item -ItemType Directory -Path $artifactsDir
    $testProj = Join-Path $dev 'Tests/ZZZ-Scanner.Next.RegressionTests.csproj'
    $buildOut = & dotnet build $testProj -c Release -p:NuGetAudit=false -p:UseArtifactsOutput=true -p:ArtifactsPath=$artifactsDir 2>&1
    $buildExit = $LASTEXITCODE
    $buildOut | Set-Content -LiteralPath (Join-Path $outDir 'build.log') -Encoding utf8
    $warningLines = @($buildOut | Where-Object { "$_" -match ': warning ' })
    $errorLines = @($buildOut | Where-Object { "$_" -match ': error ' })
    if ($buildExit -ne 0 -or $errorLines.Count -ne 0) {
        throw "S12 离线评测工具构建失败 (exit=$buildExit, errors=$($errorLines.Count))；详见 build.log"
    }

    $runner = Join-Path $artifactsDir 'bin/ZZZ-Scanner.Next.RegressionTests/release/ZZZ-Scanner.Next.RegressionTests.dll'
    if (-not (Test-Path -LiteralPath $runner)) { throw "隔离构建产物缺失：runner dll" }
    $runnerDir = Split-Path -Parent $runner
    if (-not (Test-Path -LiteralPath (Join-Path $runnerDir 'Data/ocr_fast_templates.json')) -or
        -not (Test-Path -LiteralPath (Join-Path $runnerDir 'Resources/models/PP-OCRv5_mobile_rec_infer.onnx'))) {
        throw '隔离输出目录缺少模板索引或 ONNX 模型副本。'
    }

    $layeredRun = & dotnet $runner --s12-layered-eval-201 $manifestPath $layeredOut 2>&1
    $layeredExit = $LASTEXITCODE
    $layeredRun | Set-Content -LiteralPath (Join-Path $outDir 'layered-eval.log') -Encoding utf8
    $layeredRun | ForEach-Object { Write-Output $_ }
    if ($layeredExit -ne 0) {
        throw "S12 分层合成评测 Layer-1 门禁未通过 (exit=$layeredExit)。"
    }

    $liveRun = & dotnet $runner --s12-live-replay-201 $obs $export $liveOut $manifestPath 2>&1
    $liveExit = $LASTEXITCODE
    $liveRun | Set-Content -LiteralPath (Join-Path $outDir 'live-replay.log') -Encoding utf8
    $liveRun | ForEach-Object { Write-Output $_ }
    $liveText = $liveRun -join "`n"
    if ($liveExit -ne 0 -or $liveText -notmatch 's12_live_replay\.completed=true;') {
        throw "S12 真机/历史 .54 OCR 回放失败 (exit=$liveExit)。"
    }

    $layeredReportPath = Join-Path $layeredOut 's12-layered-eval.json'
    $liveReportPath = Join-Path $liveOut 's12-live-replay.json'
    if (-not (Test-Path -LiteralPath $layeredReportPath) -or -not (Test-Path -LiteralPath $liveReportPath)) {
        throw 'S12 评测报告 JSON 缺失。'
    }
    foreach ($rp in @($layeredReportPath, $liveReportPath)) {
        $leaks = @(Select-String -LiteralPath $rp -Pattern '([A-Za-z]:[\\/]|\\Users\\)' -CaseSensitive:$false)
        if ($leaks.Count -ne 0) { throw "报告疑似包含个人绝对路径：$(Split-Path -Leaf $rp)" }
    }
    $strayCs = @(Get-ChildItem -Path $outDir -Recurse -Filter '*.cs' -File)
    if ($strayCs.Count -ne 0) { throw '输出目录中不得包含 .cs 文件。' }

    $layered = Get-Content -LiteralPath $layeredReportPath -Raw -Encoding utf8 | ConvertFrom-Json
    $live = Get-Content -LiteralPath $liveReportPath -Raw -Encoding utf8 | ConvertFrom-Json
    if (-not $layered.gate.passed -or
        $layered.s12Layer1All33.cases -ne 33 -or
        $layered.s12Layer1All33.unsafeEarly -ne 0 -or
        $layered.s12Layer1All33.unexpectedAccept -ne 0 -or
        $layered.s12Layer1All33.missedPositive -ne 0 -or
        $layered.s12Layer1All33.prefixFailures -ne 0 -or
        $layered.s12Layer1All33.nonDeliverableViolations -ne 0 -or
        $layered.s12Layer1New10Roi7.cases -ne 7 -or
        -not $layered.s12Layer1New10Roi7.oracleAndSafetyPass) {
        throw 'S12 Layer-1 (33) 汇总门禁字段不满足全零通过条件。'
    }

    if (-not $live.gate.passed -or
        -not $live.gate.b85Passed -or
        -not $live.gate.b97Passed -or
        -not $live.gate.h40Passed -or
        $live.totalS12AndP2RealPrefixIndependenceFailures -ne 0) {
        throw 'S12 实拍/历史 .54 OCR 回放门禁未通过（存在错配、清洗失败、模板健康熔断或前缀依赖失败）。'
    }

    $summary = [ordered]@{
        outputDirectory = (Split-Path -Leaf $outDir)
        buildWarnings = $warningLines.Count
        buildErrors = $errorLines.Count
        layer1Original26 = $layered.s12Layer1Original26
        layer1New10Roi7 = $layered.s12Layer1New10Roi7
        layer1All33 = $layered.s12Layer1All33
        baselineP2Layer1All33 = $layered.baselineP2Layer1All33
        layer2S12Overall = $layered.layer2Diagnostic.s12Overall
        layer2Groups = $layered.layer2Diagnostic.groups
        liveGate = $live.gate
        liveDatasets = $live.datasets
    }
    $summary | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $outDir 'summary.json') -Encoding utf8

    Write-Output "S12 M1-Step2A 全部离线评测完成，输出目录：$outDir"
    exit 0
}
finally {
    if (Test-Path -LiteralPath $artifactsDir) {
        try {
            Remove-Item -LiteralPath $artifactsDir -Recurse -Force
        } catch {
            Write-Warning "临时构建目录清理失败：$artifactsDir ($($_.Exception.Message))"
        }
    }
}
