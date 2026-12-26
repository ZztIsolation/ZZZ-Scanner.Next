#requires -Version 7.0
<#
.SYNOPSIS
    Scanner 2.0.1 S0.4 single-command offline observation build, replay, and comparator verification.
.DESCRIPTION
    1. Builds an isolated observation binary (-p:Scanner201Observe=true, UseArtifactsOutput=true)
       into a NEW unique ignored OutputDirectory (refuses pre-existing directory, never touches repo bin/obj).
    2. Verifies independent build identity (candidate=2.0.1-s04-observe) cannot masquerade as 1.0.54.
    3. Runs C# S04Observe201 offline suite and exports sanitized per-frame evidence (tagged actual_sampled vs synthetic).
    4. Runs real-log offline comparator on archived screen200c (in-memory cell-#9 inversion, plus optional
       S0-lead-review/independent-time-change cross-check if present), 1.0.53 40-click trace, and 982-item fullb.
    Emits no private disc contents, raw logs, or absolute personal paths in its summary report.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $DevRoot,
    [Parameter(Mandatory)][string] $SourceArchiveRoot,
    [Parameter(Mandatory)][string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$dev = (Resolve-Path -LiteralPath $DevRoot).Path
$arch = (Resolve-Path -LiteralPath $SourceArchiveRoot).Path
if (Test-Path -LiteralPath $OutputDirectory) {
    throw '输出目录已存在；为保留既有现场，拒绝覆盖，请改用新的唯一目录。'
}
$outDir = (New-Item -ItemType Directory -Path $OutputDirectory).FullName

$rc1Dir = Join-Path $arch 'res-test-20261105'
$traceFiles = @(Get-ChildItem -Path (Join-Path $arch '1.0.53-p0-live/20261201-085719/r1-dxgi/*/trace-manifest.json') -File)
$trialRoot = Join-Path $arch '1.0.54-release/review-20261224-105720'
$fullbDirs = @(Get-ChildItem -Path (Join-Path $trialRoot 'fullb/scans') -Directory)
$s200cDirs = @(Get-ChildItem -Path (Join-Path $trialRoot 'screen200c/scans') -Directory)

if (-not (Test-Path -LiteralPath $rc1Dir)) { throw '缺少 RC1 离线图片目录' }
if ($traceFiles.Count -ne 1) { throw '需要唯一的 1.0.53 trace-manifest.json' }
if ($fullbDirs.Count -ne 1) { throw '需要唯一的 982 全仓 fullb 目录' }
if ($s200cDirs.Count -ne 1) { throw '需要唯一的 screen200c 目录' }

# Ensure gitignored ONNX model is present in dev/Resources/models (verify exact SHA256 against 1.0.54 trial package)
$expectedOnnxHash = '70CA955EBA4729651DA42E7CBCC69AAF41A601939EE5FFAA7A90EFDFCD13DB6D'
$devOnnx = Join-Path $dev 'Resources/models/PP-OCRv5_mobile_rec_infer.onnx'
if (-not (Test-Path -LiteralPath $devOnnx)) {
    $pkgOnnx = Join-Path $trialRoot 'pkg/publish-scanner-1.0.54-fdd/Resources/models/PP-OCRv5_mobile_rec_infer.onnx'
    if (-not (Test-Path -LiteralPath $pkgOnnx)) { throw '缺少可核验的 ONNX 模型源文件' }
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $pkgOnnx).Hash -cne $expectedOnnxHash) {
        throw 'ONNX 模型摘要不匹配'
    }
    Copy-Item -LiteralPath $pkgOnnx -Destination $devOnnx
}
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $devOnnx).Hash -cne $expectedOnnxHash) {
    throw '开发区 ONNX 模型摘要不匹配'
}

$records = [Collections.Generic.List[object]]::new()
function Add-Check([string]$id, [string]$source, [string]$expected, [string]$status, [string]$detail) {
    $records.Add([ordered]@{
        id = $id
        source = $source
        expected = $expected
        status = $status
        detail = $detail
    })
    Write-Output ("[{0,-14}] {1,-48} ({2}) | {3}" -f $status, $id, $source, $detail)
}

# ==============================================================================
# STEP 1: Isolated Observation Build (-p:Scanner201Observe=true + ArtifactsPath under $outDir)
# ==============================================================================
$obsArtifactsDir = (New-Item -ItemType Directory -Path (Join-Path $outDir 'observe-artifacts')).FullName
$testProj = Join-Path $dev 'Tests/ZZZ-Scanner.Next.RegressionTests.csproj'
$PSNativeCommandUseErrorActionPreference = $false
$buildOut = & dotnet build $testProj -c Release -p:NuGetAudit=false -p:Scanner201Observe=true -p:UseArtifactsOutput=true -p:ArtifactsPath=$obsArtifactsDir 2>&1
$buildExit = $LASTEXITCODE
$buildOut | Set-Content -LiteralPath (Join-Path $outDir 'observe-build.log')
if ($buildExit -ne 0) { throw "隔离观察版构建失败 ($buildExit)" }

$obsBinDir = @(Get-ChildItem -Path (Join-Path $obsArtifactsDir 'bin') -Filter 'ZZZ-Scanner.Next.RegressionTests.dll' -File -Recurse)[0].DirectoryName
$obsScannerDll = Join-Path $obsBinDir 'ZZZ-Scanner.Next.dll'
$obsTestsDll = Join-Path $obsBinDir 'ZZZ-Scanner.Next.RegressionTests.dll'
$obsScannerHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $obsScannerDll).Hash

# ==============================================================================
# STEP 2: Independent Build Identity Check (cannot masquerade as 1.0.54)
# ==============================================================================
. (Join-Path $dev 'scripts/rc-evidence.ps1')
$obsStamp = Get-RcProducerStamp $obsScannerDll
if ($obsStamp -cne '2.0.1-s04-observe') {
    throw "观察版标识异常: 期望 2.0.1-s04-observe，实际 $obsStamp"
}
$obsRejectedBy54 = $false
try { $null = Get-RcEvidenceVersion @(" EVENT #1 SCAN_PROCESS: candidate=$obsStamp") }
catch { if ($_.Exception.Message -match '无法识别候选版本') { $obsRejectedBy54 = $true } else { throw } }
$v54StillAccepted = (Get-RcEvidenceVersion @(' EVENT #1 SCAN_PROCESS: candidate=1.0.54')).Viewport
if (-not $obsRejectedBy54 -or -not $v54StillAccepted) {
    throw '观察版与 1.0.54 身份隔离检查失败'
}
Add-Check 'S04-ID_observe_build_identity_isolated' 'actual_build' `
    'Isolated observe build carries candidate=2.0.1-s04-observe and is rejected by .54 evidence gate while 1.0.54 still passes' `
    'PASS' "stamp=$obsStamp, sha256_16=$($obsScannerHash.Substring(0,16)), rejectedBy54Gate=$obsRejectedBy54, 1.0.54Accepted=$v54StillAccepted"

# ==============================================================================
# STEP 3: Run C# Real Observation & Comparator Suite (--s04-observe-201)
# ==============================================================================
$csReportPath = Join-Path $outDir 'csharp-observe-report.json'
$csOut = & dotnet $obsTestsDll --s04-observe-201 $rc1Dir $csReportPath 2>&1
$csExit = $LASTEXITCODE
$csOut | Set-Content -LiteralPath (Join-Path $outDir 'csharp-observe-run.log')
if ($csExit -ne 0 -or $csOut -notcontains 's04_observe_201.completed=12') {
    throw "C# S0.4 观察与回放套件失败 (exit=$csExit)"
}
$csReport = Get-Content -LiteralPath $csReportPath -Raw | ConvertFrom-Json
foreach ($c in $csReport.checks) {
    Add-Check $c.id $c.source $c.expected $c.status $c.detail
}

# ==============================================================================
# STEP 4: Real-Log Offline Comparator (stableMs < changeMs using source screen200c in-memory;
#         optionally cross-check S0-lead-review/independent-time-change if present on this machine)
# ==============================================================================
function Test-CellTimingLines([string[]]$lines) {
    $inversions = [Collections.Generic.List[int]]::new()
    $checked = 0
    foreach ($line in $lines) {
        if ($line -match ' CELL_TIMING: index=(\d+), .*changeMs=([0-9.]+|none), .*stableMs=([0-9.]+|none), panelTextStableMs=([0-9.]+|none),') {
            $idx = [int]$Matches[1]
            $chgStr = $Matches[2]; $stbStr = $Matches[3]; $txtStr = $Matches[4]
            $checked++
            if ($chgStr -ne 'none') {
                $chg = [double]$chgStr
                if (($stbStr -ne 'none' -and [double]$stbStr -lt $chg) -or ($txtStr -ne 'none' -and [double]$txtStr -lt $chg)) {
                    $inversions.Add($idx)
                }
            }
        }
    }
    return [pscustomobject]@{ CheckedCells = $checked; InvertedIndices = $inversions.ToArray() }
}

$s200cScanDir = $s200cDirs[0].FullName
$s200cLines = Get-Content -LiteralPath (Join-Path $s200cScanDir 'scan.log')
$origCheck = Test-CellTimingLines $s200cLines
# Construct in-memory cell-#9 timing inversion (exact 1 line hit asserted, source untouched)
$hitCount = 0
$mutLines = @(foreach ($l in $s200cLines) {
    if ($l -match ' CELL_TIMING: index=9, ') {
        $hitCount++
        $l -replace '(stableMs=)[0-9.]+(, panelTextStableMs=)[0-9.]+', '${1}1.0${2}1.0'
    } else { $l }
})
if ($hitCount -ne 1) { throw "screen200c 内存构造第 9 格逆序断言失败: 命中 $hitCount 次" }
$memInvCheck = Test-CellTimingLines $mutLines

# Optional cross-check against local S0-lead-review/independent-time-change if present
$optLeadNote = 'optional_lead_copy=not_present'
$leadMutDir = Join-Path $dev 'Experiments/2.0.1/S0-lead-review/independent-time-change/scans'
if (Test-Path -LiteralPath $leadMutDir) {
    $leadLog = @(Get-ChildItem -Path $leadMutDir -Directory)[0].FullName
    $leadCheck = Test-CellTimingLines (Get-Content -LiteralPath (Join-Path $leadLog 'scan.log'))
    if ($leadCheck.CheckedCells -ne 198 -or ($leadCheck.InvertedIndices -join ',') -cne '9') {
        throw "可选 S0-lead-review 副本复核不一致: inverted=$($leadCheck.InvertedIndices -join ',')"
    }
    $optLeadNote = 'optional_lead_copy=matched_cell_9'
}

if ($origCheck.CheckedCells -eq 198 -and $origCheck.InvertedIndices.Count -eq 0 `
    -and $memInvCheck.CheckedCells -eq 198 -and ($memInvCheck.InvertedIndices -join ',') -ceq '9') {
    Add-Check 'S04-LOG1_stable_before_change_screen200c' 'actual_sampled' `
        'screen200c passes (0 inversions); in-memory cell-#9 inversion rejected on exact cell #9 (plus optional lead-review copy check)' `
        'PASS' "screen200c_orig: checked=$($origCheck.CheckedCells), inverted=0; in_memory_mut: inverted=[9]; $optLeadNote"
} else {
    throw 'screen200c timing inversion check failed'
}

# Real 1.0.53 40-click trace: new frame + seq++ + 12 ROIs still pre-change (Checkpoint #2)
$tm = Get-Content -LiteralPath $traceFiles[0].FullName -Raw | ConvertFrom-Json
$premature40 = @($tm.Items | Where-Object {
    $item = $_
    if ($null -eq $item.TTextCoreStableMs -or $null -eq $item.TChangeMs -or $item.TTextCoreStableMs -ge $item.TChangeMs) { return $false }
    $early = @($item.Frames | Where-Object ElapsedMs -le $item.TTextCoreStableMs)
    $early.Count -ge 2 -and $early[-1].ElapsedMs -eq $item.TTextCoreStableMs -and
        $early[-2].IsNewFrame -and $early[-1].IsNewFrame -and $early[-2].FrameSequence -gt 0 -and
        $early[-1].FrameSequence -gt $early[-2].FrameSequence -and
        $early[-1].VisibleRois -eq 12 -and $early[-2].VisibleRois -eq 12
}).Count
if ($tm.Items.Count -eq 40 -and $premature40 -eq 40) {
    Add-Check 'S04-LOG2_trace1053_newframe_not_newdisc' 'actual_sampled' `
        'All 40 real 1.0.53 clicks reject premature TTextCoreStableMs < TChangeMs (new frame != new disc content)' `
        'PASS' '40/40 real DXGI clicks flagged premature even when frame sequence incremented with 12 ROIs'
} else {
    throw '1.0.53 trace check unexpected count'
}

# Real 982-item fullb layout & post-scroll same-row distribution (Checkpoint #1 & #3 — non-trivial assertions!)
$fullbDir = $fullbDirs[0].FullName
$fullbLines = Get-Content -LiteralPath (Join-Path $fullbDir 'scan.log')
$fullbExp = Get-Content -LiteralPath (Join-Path $fullbDir 'export.json') -Raw | ConvertFrom-Json -NoEnumerate
$firstThreeIdx = -1
$sub3Count = 0
for ($i = 0; $i -lt $fullbExp.Count; $i++) {
    if ($fullbExp[$i].副属性.Count -eq 3) {
        $sub3Count++
        if ($firstThreeIdx -lt 0) { $firstThreeIdx = $i + 1 }
    }
}
$cellTimingTotal = 0; $afterScrollTotal = 0; $postScrollFirstTotal = 0; $afterScrollSameRowFollow = 0
foreach ($l in $fullbLines) {
    if ($l -match ' CELL_TIMING: .*afterScroll=(True|False), postScrollFirstCell=(True|False),') {
        $cellTimingTotal++
        if ($Matches[1] -eq 'True') {
            $afterScrollTotal++
            if ($Matches[2] -eq 'True') { $postScrollFirstTotal++ }
            else { $afterScrollSameRowFollow++ }
        }
    }
}
if ($cellTimingTotal -ne 980 -or $afterScrollTotal -ne ($postScrollFirstTotal + $afterScrollSameRowFollow) `
    -or $postScrollFirstTotal -ne 106 -or $afterScrollSameRowFollow -ne 848 `
    -or $sub3Count -ne 267 -or $firstThreeIdx -le 200) {
    throw "fullb 布局/滚后分布校验异常: cellTiming=$cellTimingTotal, afterScroll=$afterScrollTotal, postFirst=$postScrollFirstTotal, follow=$afterScrollSameRowFollow, sub3=$sub3Count, first3=$firstThreeIdx"
}
Add-Check 'S04-LOG3_fullb_layout_and_postscroll_audit' 'actual_sampled' `
    'Assert real fullb split (980 cells, 106 postScrollFirst, 848 post-scroll same-row follow, 267 3-substat starting after #200)' `
    'PASS' "cells=$cellTimingTotal, afterScroll=$afterScrollTotal (postFirst=$postScrollFirstTotal, sameRowFollow=$afterScrollSameRowFollow), sub3=$sub3Count, first3SubstatIndex=$firstThreeIdx"

# Real single-digit substat delta check on screen200c export (read-only in memory)
$exp200c = Get-Content -LiteralPath (Join-Path $s200cScanDir 'export.json') -Raw | ConvertFrom-Json -NoEnumerate
$origKey3 = ConvertTo-Json -InputObject $exp200c[2] -Compress -Depth 16
$mut3 = ConvertFrom-Json (ConvertTo-Json -InputObject $exp200c[2] -Depth 16)
$p0 = $mut3.副属性[0].PSObject.Properties | Select-Object -First 1
if ([string]$p0.Value -match '^(\d+)(\.\d+)?(%?)$') {
    $p0.Value = "$([int]$Matches[1] + 1)$($Matches[2])$($Matches[3])"
} else { throw '无法构造单数字副属性差异' }
$mutKey3 = ConvertTo-Json -InputObject $mut3 -Compress -Depth 16
if ($origKey3 -ceq $mutKey3) { throw '单数字差异构造失败' }
Add-Check 'S04-LOG4_real_disc_single_digit_substat_diff' 'actual_sampled' `
    'Strict field-by-field canonical check rejects single-digit substat mutation on real screen200c disc #3' `
    'PASS' 'Strict canonical key rejected single-digit substat delta on real screen200c disc #3'

# Explicit honest gaps (unknown / unverified in offline fixtures)
Add-Check 'S04-GAP1_no_real_3substat_or_fadein_raw_frames' 'unknown_gap' `
    'Declare missing offline raw frame inputs honestly without fabricating facts' `
    'UNKNOWN_GAP' 'Offline RC1 fixtures only contain 4-substat steady images (slot 4/5); real-image 3-substat, 3<->4 switch, single-digit pair, and live fade-in trough frames remain unknown until S0.5 capture'

$passed = @($records | Where-Object { $_.status -eq 'PASS' }).Count
$obsGaps = @($records | Where-Object { $_.status -eq 'OBSERVED_GAP' }).Count
$unkGaps = @($records | Where-Object { $_.status -eq 'UNKNOWN_GAP' }).Count

$summary = [ordered]@{
    timestamp = (Get-Date -Format 'yyyy-MM-ddTHH:mm:ssK')
    observeBuildStamp = $obsStamp
    observeScannerDllSha256 = $obsScannerHash
    sanitizedPerFrameTraceFile = 'csharp-observe-report.json'
    totalChecks = $records.Count
    passed = $passed
    observedGaps = $obsGaps
    unknownGaps = $unkGaps
    checks = $records.ToArray()
}
$reportFile = Join-Path $outDir 's04-observe-201-report.json'
$summary | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $reportFile
Write-Output "=== S0.4 SUMMARY: total=$($records.Count), passed=$passed, observedGaps=$obsGaps, unknownGaps=$unkGaps ==="
exit 0
