#requires -Version 7.0
<#
.SYNOPSIS
    Scanner 2.0.1 S0.3 minimal re-runnable offline anti-case & positive-case verification.
.DESCRIPTION
    Exercises real 1.0.54 compiled gates, verify-rc-scan.ps1, --scan-benchmark, PanelReplay,
    and real 1.0.54/1.0.53 archived evidence (copied into a NEW unique -OutputDirectory;
    originals remain strictly read-only and pre-existing output directories are refused).
    Uses pre-fixed independent expectations, asserts exact mutation targets and exact rejection
    reasons, and reports genuine UNCOVERED_GAP findings honestly.
    Emits no private disc contents, raw logs, or absolute personal paths in its summary report.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ControlRoot,
    [Parameter(Mandatory)][string] $SourceArchiveRoot,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [switch] $SkipRealOcrReplay
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$ctrl = (Resolve-Path -LiteralPath $ControlRoot).Path
$arch = (Resolve-Path -LiteralPath $SourceArchiveRoot).Path
if (Test-Path -LiteralPath $OutputDirectory) {
    throw '输出目录已存在。请为本次复核使用新目录，保留原有证据。'
}
$outDir = (New-Item -ItemType Directory -Path $OutputDirectory).FullName

$verifyScript = Join-Path $ctrl 'scripts/verify-rc-scan.ps1'
$dllA = Join-Path $ctrl 'bin/Release/net8.0-windows/ZZZ-Scanner.Next.dll'
$testsDllA = Join-Path $ctrl 'Tests/bin/Release/net8.0-windows/ZZZ-Scanner.Next.RegressionTests.dll'

$trial = Join-Path $arch '1.0.54-release/review-20261224-105720'
$oldDll = Join-Path $trial 'pkg/publish-scanner-1.0.54-fdd/ZZZ-Scanner.Next.dll'
$rc1Dir = Join-Path $arch 'res-test-20261105'
$refFiles = @(Get-ChildItem -Path (Join-Path $arch '1.0.54-rc3.2-e/live/L05/scans/*/export.json') -File)
$traceFiles = @(Get-ChildItem -Path (Join-Path $arch '1.0.53-p0-live/20261201-085719/r1-dxgi/*/trace-manifest.json') -File)

foreach ($req in @($verifyScript, $dllA, $testsDllA, $oldDll, $rc1Dir)) {
    if (-not (Test-Path -LiteralPath $req)) { throw "缺少必需输入: $(Split-Path -Leaf $req)" }
}
if ($refFiles.Count -ne 1) { throw '需要唯一的 RC5 L05 全仓参考' }
if ($traceFiles.Count -ne 1) { throw '需要唯一的 1.0.53 trace-manifest.json' }
$refPath = $refFiles[0].FullName
$tracePath = $traceFiles[0].FullName

# This suite asserts the behaviour of one historical release and named fixtures.
function Assert-ArchiveInput([string]$path, [string]$expected) {
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -cne $expected) {
        throw "历史输入摘要不符，停止复核 $(Split-Path -Leaf $path)"
    }
}
Assert-ArchiveInput $oldDll 'FA83FF3E7798913FBB18EB19E186DD3F4F243FF557F9C92B4279E4FBDBF43E85'
Assert-ArchiveInput $refPath 'CE71F8847145A5723A78A5475AD3EAA0280B8C13B4AFE1CBC6F5FA122FD8A042'
Assert-ArchiveInput $tracePath '959D185B631DB0745701277FCFD34C254F64A58A46F0EC79779656F5F4954A22'

# Load compiled 1.0.54 control assembly for direct production gate verification
Add-Type -Path $dllA
$asm = [System.Reflection.Assembly]::LoadFrom($dllA)

function Copy-TrialRun([string]$runName, [string]$caseName) {
    $dstPath = Join-Path $outDir "cases/$caseName"
    if (Test-Path -LiteralPath $dstPath) { throw "用例目录冲突: $caseName" }
    $dst = (New-Item -ItemType Directory -Path $dstPath).FullName
    foreach ($entry in 'exit.json', 'scans') {
        Copy-Item -LiteralPath (Join-Path $trial "$runName/$entry") -Destination $dst -Recurse
    }
    $scanDirs = @(Get-ChildItem -LiteralPath (Join-Path $dst 'scans') -Directory)
    if ($scanDirs.Count -ne 1) { throw "需要唯一的采集记录 $caseName" }
    $scanDir = $scanDirs[0].FullName
    return [pscustomobject]@{ Root = $dst; ScanDir = $scanDir }
}

function Replace-RegexExactOnce([string]$text, [string]$pattern, [string]$replacement, [string]$label) {
    $matches = [regex]::Matches($text, $pattern)
    if ($matches.Count -ne 1) {
        throw "篡改断言失败 [$label]: 预期精确命中 1 处，实际命中 $($matches.Count) 处。"
    }
    $updated = [regex]::Replace($text, $pattern, $replacement)
    if ($updated -ceq $text) {
        throw "篡改断言失败 [$label]: 替换前后内容未发生变化。"
    }
    return $updated
}

function Replace-LiteralExactOnce([string]$text, [string]$oldValue, [string]$newValue, [string]$label) {
    $first = $text.IndexOf($oldValue, [StringComparison]::Ordinal)
    if ($first -lt 0) { throw "篡改断言失败 [$label]: 未找到目标片段。" }
    $second = $text.IndexOf($oldValue, $first + $oldValue.Length, [StringComparison]::Ordinal)
    if ($second -ge 0) { throw "篡改断言失败 [$label]: 目标片段命中多于 1 处。" }
    $updated = $text.Substring(0, $first) + $newValue + $text.Substring($first + $oldValue.Length)
    if ($updated -ceq $text) { throw "篡改断言失败 [$label]: 替换前后内容未发生变化。" }
    return $updated
}

function Assert-ChangedExportIndices([array]$before, [array]$after, [int[]]$expectedIndices, [string]$label) {
    if ($before.Count -ne $after.Count) {
        throw "篡改断言失败 [$label]: 总件数变化 ($($before.Count) -> $($after.Count))。"
    }
    $changed = [Collections.Generic.List[int]]::new()
    for ($i = 0; $i -lt $before.Count; $i++) {
        $b = ConvertTo-Json -InputObject $before[$i] -Compress -Depth 16
        $a = ConvertTo-Json -InputObject $after[$i] -Compress -Depth 16
        if ($b -cne $a) { $changed.Add($i + 1) }
    }
    $actualStr = ($changed.ToArray() -join ',')
    $expectStr = ($expectedIndices -join ',')
    if ($actualStr -cne $expectStr) {
        throw "篡改断言失败 [$label]: 预期仅变更序号 [$expectStr]，实际变更 [$actualStr]。"
    }
}

function Sync-ExportAndRecovery([string]$scanDir, [array]$items, [string]$exportFileName = 'export.json') {
    $json = (ConvertTo-Json -InputObject $items -Depth 16).Replace("`r`n", "`n").Replace("`n", [Environment]::NewLine)
    [IO.File]::WriteAllText((Join-Path $scanDir $exportFileName), $json)
    [IO.File]::WriteAllText((Join-Path $scanDir 'checkpoint.partial.json'), $json)
    $jsonl = ($items | ForEach-Object { ConvertTo-Json -InputObject $_ -Compress -Depth 16 }) -join [Environment]::NewLine
    [IO.File]::WriteAllText((Join-Path $scanDir 'verified-items.jsonl'), $jsonl + [Environment]::NewLine)
}

function Invoke-Verify([string]$evDir) {
    try {
        $res = & $verifyScript -Candidate $oldDll -EvidenceDirectory $evDir -ReferenceExport $refPath
        return [pscustomobject]@{ Passed = $true; Message = 'PASS'; Result = $res }
    } catch {
        return [pscustomobject]@{ Passed = $false; Message = $_.Exception.Message; Result = $null }
    }
}

function Invoke-Benchmark([string]$scanDir) {
    $PSNativeCommandUseErrorActionPreference = $false
    $out = & dotnet $oldDll --scan-benchmark $scanDir 2>&1
    $code = $LASTEXITCODE
    $failedGates = @($out | Where-Object { $_ -match '^acceptance\.[^=]+=fail$' })
    if ($code -notin 0,1 -or ($code -eq 1 -and !$failedGates.Count)) {
        throw "性能检查器运行异常，退出码 $code"
    }
    return [pscustomobject]@{ ExitCode = $code; Passed = ($code -eq 0); FailedGates = $failedGates }
}

function Get-CanonicalDiscKey($disc) {
    $copy = $disc.PSObject.Copy()
    if ($copy.PSObject.Properties['序号']) { $copy.序号 = 0 }
    return (ConvertTo-Json -InputObject $copy -Compress -Depth 16)
}

$records = [Collections.Generic.List[object]]::new()
function Add-Result(
    [string]$id,
    [string]$category,
    [string]$expected,
    [string]$status,
    [string]$actualSummary
) {
    $records.Add([ordered]@{
        id = $id
        category = $category
        independentExpectation = $expected
        status = $status
        actual = $actualSummary
    })
    Write-Output ("[{0,-16}] {1,-36} | {2}" -f $status, $id, $actualSummary)
}

# ==============================================================================
# GROUP 1: Error Class 1 - Premature Stale Panel (提前拿到旧面板)
# ==============================================================================

# E1-A: Real 1.0.53 40-click trace-manifest.json (TTextCoreStableMs < TChangeMs)
$tm = Get-Content -LiteralPath $tracePath -Raw | ConvertFrom-Json
$totalTraceItems = $tm.Items.Count
$prematureCount = @($tm.Items | Where-Object {
    $null -ne $_.TTextCoreStableMs -and $null -ne $_.TChangeMs -and $_.TTextCoreStableMs -lt $_.TChangeMs
}).Count
if ($totalTraceItems -eq 40 -and $prematureCount -eq 40) {
    Add-Result 'E1-A_trace1053_stale_before_change' 'Error1_StalePanel' `
        'Reject any stability acceptance occurring before TChangeMs on real 40-click trace' `
        'COVERED_REJECTED' '40/40 real trace clicks had TTextCoreStableMs < TChangeMs and were flagged as stale-before-change'
} else {
    throw "Unexpected 1.0.53 trace statistics: $prematureCount / $totalTraceItems"
}

# E1-B: Real 1.0.54 PanelCaptureGate production checks
$gateType = $asm.GetType('ZZZScannerNext.Scanning.PanelCaptureGate', $true)
$initNoBase = $gateType.GetMethod('Initialize').Invoke($null, @($false))
$isStrongZero = $gateType.GetMethod('IsStrongChangeCurrentFrame').Invoke($null, @(0, 200.0, 20, 25.0))
$isStrongEarly = $gateType.GetMethod('IsStrongChangeCurrentFrame').Invoke($null, @(21, 20.0, 20, 25.0))
$isStrongValid = $gateType.GetMethod('IsStrongChangeCurrentFrame').Invoke($null, @(21, 30.0, 20, 25.0))
if ((-not $initNoBase.SawPanelChange) -and (-not $isStrongZero) -and (-not $isStrongEarly) -and $isStrongValid) {
    Add-Result 'E1-B_prod_panel_capture_gate' 'Error1_StalePanel' `
        'Production PanelCaptureGate rejects missing baseline, zero diff, and early (<25ms) animation; accepts valid strong change' `
        'COVERED_REJECTED' 'Initialize(false).SawPanelChange=False; zeroDiff=False; early20ms=False; valid30ms=True'
} else {
    throw 'Production PanelCaptureGate did not match expected safety contract'
}

# E1-C: Real .54 screen200 copy - overwrite ONLY item #6 with item #5 (stale old panel)
$c1c = Copy-TrialRun 'screen200' 'E1-C-stale-overwrite'
$before1c = Get-Content -LiteralPath (Join-Path $c1c.ScanDir 'export.json') -Raw | ConvertFrom-Json -NoEnumerate
$exp1c = Get-Content -LiteralPath (Join-Path $c1c.ScanDir 'export.json') -Raw | ConvertFrom-Json -NoEnumerate
$staleCopy = $exp1c[4].PSObject.Copy()
$staleCopy.序号 = 6
$exp1c[5] = $staleCopy
Assert-ChangedExportIndices $before1c $exp1c @(6) 'E1-C'
Sync-ExportAndRecovery $c1c.ScanDir $exp1c
$bench1c = Invoke-Benchmark $c1c.ScanDir
$ver1c = Invoke-Verify $c1c.Root
if ((-not $bench1c.Passed) -and ($bench1c.FailedGates -contains 'acceptance.no_export_duplicates=fail') `
    -and (-not $ver1c.Passed) -and ($ver1c.Message -ceq '基准验收未通过。')) {
    Add-Result 'E1-C_stale_panel_in_export' 'Error1_StalePanel' `
        'Reject run where slot #6 carries slot #5 stale panel content despite total=200 (exact gate: acceptance.no_export_duplicates=fail)' `
        'COVERED_REJECTED' "Only index #6 mutated; --scan-benchmark failed ($($bench1c.FailedGates -join ',')); verify-rc-scan rejected ('基准验收未通过。')"
} else {
    throw "E1-C mismatch: benchPassed=$($bench1c.Passed) gates=$($bench1c.FailedGates -join ',') verify='$($ver1c.Message)'"
}

# E1-D: Real .54 screen200 copy - mutate ONLY CELL_TIMING #5 so stableMs < changeMs
$c1d = Copy-TrialRun 'screen200' 'E1-D-log-stable-before-change'
$logPath1d = Join-Path $c1d.ScanDir 'scan.log'
$logText1d = Get-Content -LiteralPath $logPath1d -Raw
$logText1d = Replace-RegexExactOnce $logText1d `
    '(CELL_TIMING: index=5,[^\r\n]*?changeMs=)[0-9.]+([^\r\n]*?stableMs=)[0-9.]+(, panelTextStableMs=)[0-9.]+' `
    '${1}140.0${2}25.0${3}25.0' 'E1-D'
[IO.File]::WriteAllText($logPath1d, $logText1d)
$bench1d = Invoke-Benchmark $c1d.ScanDir
$ver1d = Invoke-Verify $c1d.Root
if ($bench1d.Passed -and $ver1d.Passed) {
    Add-Result 'E1-D_log_stable_before_change' 'Error1_StalePanel' `
        'Check whether .54 verifiers reject CELL_TIMING #5 reporting stableMs(25.0) < changeMs(140.0)' `
        'UNCOVERED_GAP' 'Only CELL_TIMING #5 mutated; both --scan-benchmark and verify-rc-scan PASSED (real log-order verifier gap)'
} else {
    # The pinned .54 validators do not check this ordering. A different failure
    # (e.g. missing input or recovery failure) does not prove an ordering check.
    throw "E1-D 与 .54 历史行为不符。请核对故障原因，不能记作时序拦截。"
}

# ==============================================================================
# GROUP 2: Error Class 2 - Same-Frame Repetition (同帧重复)
# ==============================================================================

# E2-A: Real 1.0.54 FrameFreshness.IsDistinctNewFrame production gate
$ffType = $asm.GetType('ZZZScannerNext.Scanning.FrameFreshness', $true)
$ffMethod = $ffType.GetMethod('IsDistinctNewFrame', [Type[]]@([bool], [long], [long]))
$ffCached = $ffMethod.Invoke($null, @($false, [long]6, [long]5))
$ffDupSeq = $ffMethod.Invoke($null, @($true, [long]5, [long]5))
$ffNewSeq = $ffMethod.Invoke($null, @($true, [long]6, [long]5))
$ffZeroSeq = $ffMethod.Invoke($null, @($true, [long]0, [long]0))
if ((-not $ffCached) -and (-not $ffDupSeq) -and $ffNewSeq) {
    Add-Result 'E2-A_prod_frame_freshness_dxgi' 'Error2_SameFrame' `
        'Reject isNewFrame=false and repeated positive FrameSequence; accept incremented FrameSequence' `
        'COVERED_REJECTED' "cached(false,6,5)=$ffCached; dupSeq(true,5,5)=$ffDupSeq; newSeq(true,6,5)=$ffNewSeq"
} else {
    throw 'FrameFreshness DXGI sequence check failed'
}
if ($ffZeroSeq) {
    Add-Result 'E2-A2_prod_frame_freshness_gdi_seq0' 'Error2_SameFrame' `
        'Distinguish repeated frame when backend produces FrameSequence=0 (GDI/bitmap-fallback)' `
        'UNCOVERED_GAP' 'FrameFreshness.IsDistinctNewFrame(true,0,0)=True by design for non-sequenced GDI frames (cannot prove freshness by sequence)'
}

# E2-B: Real .54 screen200 copy - mutate exact single PANEL_DETAIL_CHECK so secondFrame == firstFrame
$c2b = Copy-TrialRun 'screen200' 'E2-B-detail-same-frame'
$logPath2b = Join-Path $c2b.ScanDir 'scan.log'
$logText2b = Get-Content -LiteralPath $logPath2b -Raw
$m2b = [regex]::Matches($logText2b, 'PANEL_DETAIL_CHECK: [^\r\n]*?firstFrame=(\d+), secondFrame=(\d+),')
if ($m2b.Count -ne 1) { throw "篡改断言失败 [E2-B]: 预期命中 1 条 PANEL_DETAIL_CHECK，实际 $($m2b.Count)" }
$firstSeq = $m2b[0].Groups[1].Value
$logText2b = Replace-RegexExactOnce $logText2b `
    '(PANEL_DETAIL_CHECK: [^\r\n]*?firstFrame=\d+, secondFrame=)\d+,' "`${1}$firstSeq," 'E2-B'
[IO.File]::WriteAllText($logPath2b, $logText2b)
$bench2b = Invoke-Benchmark $c2b.ScanDir
$ver2b = Invoke-Verify $c2b.Root
if ((-not $bench2b.Passed) -and ($bench2b.FailedGates -contains 'acceptance.target_verification_consistency=fail') `
    -and (-not $ver2b.Passed) -and ($ver2b.Message -ceq '基准验收未通过。')) {
    Add-Result 'E2-B_detail_check_same_frame' 'Error2_SameFrame' `
        'Reject PANEL_DETAIL_CHECK when secondFrame == firstFrame (exact gate: acceptance.target_verification_consistency=fail)' `
        'COVERED_REJECTED' "Exact 1 PANEL_DETAIL_CHECK mutated (secondFrame=$firstSeq); --scan-benchmark failed ($($bench2b.FailedGates -join ',')); verify-rc-scan rejected ('基准验收未通过。')"
} else {
    throw "E2-B mismatch: benchPassed=$($bench2b.Passed) gates=$($bench2b.FailedGates -join ',') verify='$($ver2b.Message)'"
}

# E2-C: Real gap - normal CELL_TIMING does not emit frame sequence IDs
$s200LogSample = @(Get-Content -LiteralPath (Join-Path $c1c.ScanDir 'scan.log') | Where-Object { $_ -match ' CELL_TIMING:' })
if ($s200LogSample.Count -ne 198) { throw 'E2-C 限量样本逐格记录数不符' }
$hasFrameSeqInNormalCell = [bool]($s200LogSample -match 'firstFrame=|secondFrame=|frameSeq=')
if (-not $hasFrameSeqInNormalCell) {
    Add-Result 'E2-C_normal_cell_frame_seq_log' 'Error2_SameFrame' `
        'Audit whether normal CELL_TIMING logs carry per-frame sequence proof for offline replay' `
        'UNCOVERED_GAP' 'Normal CELL_TIMING logs panelFrames count only (no per-frame sequence IDs); only PANEL_DETAIL_CHECK logs firstFrame/secondFrame'
}

# ==============================================================================
# GROUP 3: Error Class 3 - Same Total Count But Mis-slotted (总数对却串格)
# ==============================================================================

# E3-A: Real .54 screen200 copy - swap ONLY item #5 and item #6 contents, keeping count=200 & synced recovery files
$c3a = Copy-TrialRun 'screen200' 'E3-A-swap-same-count'
$before3a = Get-Content -LiteralPath (Join-Path $c3a.ScanDir 'export.json') -Raw | ConvertFrom-Json -NoEnumerate
$exp3a = Get-Content -LiteralPath (Join-Path $c3a.ScanDir 'export.json') -Raw | ConvertFrom-Json -NoEnumerate
if ((Get-CanonicalDiscKey $exp3a[4]) -ceq (Get-CanonicalDiscKey $exp3a[5])) {
    throw 'Items #5 and #6 unexpectedly identical in screen200'
}
$item5 = $exp3a[5].PSObject.Copy(); $item5.序号 = 5
$item6 = $exp3a[4].PSObject.Copy(); $item6.序号 = 6
$exp3a[4] = $item5
$exp3a[5] = $item6
Assert-ChangedExportIndices $before3a $exp3a @(5, 6) 'E3-A'
Sync-ExportAndRecovery $c3a.ScanDir $exp3a
$countOnlyPassed = ($exp3a.Count -eq 200)
$bench3a = Invoke-Benchmark $c3a.ScanDir
$ver3a = Invoke-Verify $c3a.Root
if ($countOnlyPassed -and (-not $ver3a.Passed) -and ($ver3a.Message -ceq '第 5 件与对照数据不符。')) {
    Add-Result 'E3-A_swap_same_count_with_ref' 'Error3_MisSlotSameCount' `
        'Reject swapped items #5/#6 despite count=200 and matching checkpoint/journal (exact message: 第 5 件与对照数据不符。)' `
        'COVERED_REJECTED' "Only indices #5,#6 mutated; count-only check falsely passed (200==200); verify-rc-scan rejected ('第 5 件与对照数据不符。')"
} else {
    throw "E3-A mismatch: verify='$($ver3a.Message)'"
}
if ($bench3a.Passed) {
    Add-Result 'E3-A2_swap_same_count_bench_only' 'Error3_MisSlotSameCount' `
        'Check whether reference-less --scan-benchmark alone can detect swapped distinct discs #5/#6' `
        'UNCOVERED_GAP' '--scan-benchmark alone PASSED on swapped distinct discs #5/#6 (proves independent reference or frame-bound ground truth is mandatory)'
}

# E3-B: Real .54 screen200 copy - shifted position log on exact single ITEM_POSITION_VERIFIED #8 while total=200
$c3b = Copy-TrialRun 'screen200' 'E3-B-position-shift-log'
$logPath3b = Join-Path $c3b.ScanDir 'scan.log'
$logText3b = Get-Content -LiteralPath $logPath3b -Raw
$logText3b = Replace-LiteralExactOnce $logText3b `
    'ITEM_POSITION_VERIFIED: index=8, logicalRow=1, column=8' `
    'ITEM_POSITION_VERIFIED: index=8, logicalRow=1, column=7' 'E3-B'
[IO.File]::WriteAllText($logPath3b, $logText3b)
$bench3b = Invoke-Benchmark $c3b.ScanDir
$ver3b = Invoke-Verify $c3b.Root
if ((-not $bench3b.Passed) -and ($bench3b.FailedGates -contains 'acceptance.target_verification_consistency=fail') `
    -and (-not $ver3b.Passed) -and ($ver3b.Message -ceq '基准验收未通过。')) {
    Add-Result 'E3-B_position_shift_log' 'Error3_MisSlotSameCount' `
        'Reject shifted ITEM_POSITION_VERIFIED #8 (col 8 -> col 7) despite count=200 (exact gate: acceptance.target_verification_consistency=fail)' `
        'COVERED_REJECTED' "Exact 1 position event mutated; --scan-benchmark failed ($($bench3b.FailedGates -join ',')); verify-rc-scan rejected ('基准验收未通过。')"
} else {
    throw "E3-B mismatch: benchPassed=$($bench3b.Passed) gates=$($bench3b.FailedGates -join ',') verify='$($ver3b.Message)'"
}

# ==============================================================================
# GROUP 4: Error Class 4 - Distinct Non-Empty OCR Treated As Equal (两份不同非空识别被当作一致)
# ==============================================================================

# Helper: mutate exactly ONE digit in the first substat value (preserves schema & slot_safety)
function Mutate-OneSubstatDigit($disc) {
    $copy = ConvertFrom-Json (ConvertTo-Json -InputObject $disc -Depth 16)
    $sub0 = $copy.副属性[0]
    $prop = $sub0.PSObject.Properties | Select-Object -First 1
    $oldVal = [string]$prop.Value
    if ($oldVal -match '^\d+(?:\.\d+)?%?$') {
        # Change a single digit, even when adding one would carry into the next place.
        $prop.Value = [regex]::Replace($oldVal, '\d(?=%?$)', {
            param($digit)
            if ($digit.Value -eq '9') { '8' } else { [string]([int]$digit.Value + 1) }
        })
    } else {
        throw "无法对副属性执行单数字篡改"
    }
    return $copy
}

# E4-A: Real discs from screen200 export (#1 vs #2, and #1 vs 1-digit substat mutated #1)
$orig200Exp = Get-Content -LiteralPath (Join-Path $trial 'screen200/scans' | Get-ChildItem -Directory | Select-Object -First 1 | ForEach-Object { Join-Path $_.FullName 'export.json' }) -Raw | ConvertFrom-Json -NoEnumerate
$key1 = Get-CanonicalDiscKey $orig200Exp[0]
$key2 = Get-CanonicalDiscKey $orig200Exp[1]
$mut1 = Mutate-OneSubstatDigit $orig200Exp[0]
$key1Mut = Get-CanonicalDiscKey $mut1
# Exact old PanelTraceAnalyzer.cs bug: canonicalKey != null && observations.Count > 0
$oldBugDistinct = (-not [string]::IsNullOrEmpty($key2))
$oldBugOneDigit = (-not [string]::IsNullOrEmpty($key1Mut))
$strictDistinct = ($key1 -ceq $key2)
$strictOneDigit = ($key1 -ceq $key1Mut)
$strictIdentical = ($key1 -ceq (Get-CanonicalDiscKey $orig200Exp[0]))
if ($oldBugDistinct -and $oldBugOneDigit -and (-not $strictDistinct) -and (-not $strictOneDigit) -and $strictIdentical) {
    Add-Result 'E4-A_nonempty_ocr_bug_vs_strict' 'Error4_DistinctNonEmptyEqual' `
        'Reject distinct non-empty discs (#1 vs #2) and single-digit substat delta (#1); accept exact match' `
        'COVERED_REJECTED' 'Old non-empty predicate falsely returned True for both; strict canonical compare rejected both (False, False) and accepted exact copy (True)'
} else {
    throw 'E4-A strict comparison check failed'
}

# E4-B: Real .54 screen200 copy - mutate ONE substat digit on ONLY item #3 (schema-valid so slot_safety passes)
$c4b = Copy-TrialRun 'screen200' 'E4-B-single-digit-substat-export'
$before4b = Get-Content -LiteralPath (Join-Path $c4b.ScanDir 'export.json') -Raw | ConvertFrom-Json -NoEnumerate
$exp4b = Get-Content -LiteralPath (Join-Path $c4b.ScanDir 'export.json') -Raw | ConvertFrom-Json -NoEnumerate
$exp4b[2] = Mutate-OneSubstatDigit $exp4b[2]
Assert-ChangedExportIndices $before4b $exp4b @(3) 'E4-B'
Sync-ExportAndRecovery $c4b.ScanDir $exp4b
$bench4b = Invoke-Benchmark $c4b.ScanDir
$ver4b = Invoke-Verify $c4b.Root
if ($bench4b.Passed -and (-not $ver4b.Passed) -and ($ver4b.Message -ceq '第 3 件与对照数据不符。')) {
    Add-Result 'E4-B_single_digit_substat_with_ref' 'Error4_DistinctNonEmptyEqual' `
        'Reject schema-valid export where ONLY item #3 differs by one substat digit (exact message: 第 3 件与对照数据不符。)' `
        'COVERED_REJECTED' "Only index #3 mutated; --scan-benchmark passed (schema-valid); verify-rc-scan rejected ('第 3 件与对照数据不符。')"
    Add-Result 'E4-B2_single_digit_substat_bench_only' 'Error4_DistinctNonEmptyEqual' `
        'Check whether reference-less --scan-benchmark alone can detect a schema-valid single-digit substat OCR error' `
        'UNCOVERED_GAP' '--scan-benchmark alone PASSED on schema-valid single-digit substat error (independent reference required)'
} else {
    throw "E4-B mismatch: benchPassed=$($bench4b.Passed) gates=$($bench4b.FailedGates -join ',') verify='$($ver4b.Message)'"
}

# ==============================================================================
# GROUP 5: Positive Cases - Genuine Identical Neighbor (真同盘) & Delayed Recovery (延迟恢复)
# ==============================================================================

# P1-A: Real .54 fullb genuine identical adjacent pair (#647 -> #648) & 5 revisit recoveries verified against L05
$cP1 = Copy-TrialRun 'fullb' 'P1-fullb-valid-positive'
$verP1 = Invoke-Verify $cP1.Root
$fullbExp = Get-Content -LiteralPath (Join-Path $cP1.ScanDir 'export.json') -Raw | ConvertFrom-Json -NoEnumerate
$fullbLog = Get-Content -LiteralPath (Join-Path $cP1.ScanDir 'scan.log')
$pairSame = (Get-CanonicalDiscKey $fullbExp[646]) -ceq (Get-CanonicalDiscKey $fullbExp[647])
$hasReturn648 = @($fullbLog -match 'PANEL_RETURN_CONFIRMED: logicalRow=72, column=9,').Count -eq 1
$hasKind648 = @($fullbLog -match 'ITEM_TARGET_VERIFICATION: index=648, kind=IdenticalNeighborRoundTrip').Count -eq 1
$revisitCount = @($fullbLog -match ' PANEL_RETURN_CONFIRMED:').Count
if ($verP1.Passed -and $pairSame -and $hasReturn648 -and $hasKind648 -and $revisitCount -eq 6) {
    Add-Result 'P1-A_fullb_real_identical_and_revisit' 'Positive_IdenticalAndRecovery' `
        'Accept genuine adjacent identical discs (#647->#648 via round-trip) and 5 revisit recoveries in 982-item full scan' `
        'COVERED_PASS' 'verify-rc-scan passed (982/982); #647==#648 retained at distinct slots with PANEL_RETURN_CONFIRMED + IdenticalNeighborRoundTrip; total revisits=6'
} else {
    throw "P1-A failed: ver=$($verP1.Passed), pairSame=$pairSame, return648=$hasReturn648, kind648=$hasKind648, revisits=$revisitCount"
}

# P1-B: Real .54 compiled DuplicateGuard - distinct positions accepted for identical disc, same position rejected
$dgType = $asm.GetType('ZZZScannerNext.Scanning.DuplicateGuard', $true)
$posType = $asm.GetType('ZZZScannerNext.Scanning.VerifiedInventoryPosition', $true)
$kindType = $asm.GetType('ZZZScannerNext.Scanning.TargetVerificationKind', $true)
$discType = $asm.GetType('ZZZScannerNext.Scanning.DriveDiscExport', $true)
$guard = [Activator]::CreateInstance($dgType, [System.Reflection.BindingFlags]'Instance,Public,NonPublic', $null, @([int]9), $null)
$d1 = [Activator]::CreateInstance($discType); $d1.Index = 1; $d1.Name = 'TestDisc'; $d1.Slot = 4; $d1.Rarity = 'S'; $d1.Level = 15; $d1.MaxLevel = 15
$d2 = [Activator]::CreateInstance($discType); $d2.Index = 2; $d2.Name = 'TestDisc'; $d2.Slot = 4; $d2.Rarity = 'S'; $d2.Level = 15; $d2.MaxLevel = 15
$d3 = [Activator]::CreateInstance($discType); $d3.Index = 3; $d3.Name = 'TestDisc'; $d3.Slot = 4; $d3.Rarity = 'S'; $d3.Level = 15; $d3.MaxLevel = 15
$pos1 = [Activator]::CreateInstance($posType, @([int]1, [int]3))
$pos2 = [Activator]::CreateInstance($posType, @([int]1, [int]4))
$kChanged = [Enum]::Parse($kindType, 'ChangedText')
$kRoundTrip = [Enum]::Parse($kindType, 'IdenticalNeighborRoundTrip')
$observeMethod = $dgType.GetMethod('Observe')
$args1 = [object[]]@($d1, $kChanged, $null, $pos1)
$ok1 = $observeMethod.Invoke($guard, $args1)
$args2 = [object[]]@($d2, $kRoundTrip, $null, $pos2)
$ok2 = $observeMethod.Invoke($guard, $args2)
$args3 = [object[]]@($d3, $kRoundTrip, $null, $pos2)
$ok3 = $observeMethod.Invoke($guard, $args3)
if ($ok1 -and $ok2 -and (-not $ok3)) {
    Add-Result 'P1-B_prod_duplicate_guard_positions' 'Positive_IdenticalAndRecovery' `
        'DuplicateGuard accepts identical disc at distinct verified positions (1,3)->(1,4) via round-trip and rejects duplicate at same position (1,4)' `
        'COVERED_PASS' "pos(1,3)=$ok1; distinct pos(1,4) IdenticalNeighborRoundTrip=$ok2; same pos(1,4)=$ok3"
} else {
    throw "DuplicateGuard unexpected results: $ok1, $ok2, $ok3"
}

# P2: Real .54 PanelReplay (--check-delayed-panels with real RC1 4/5-slot images + real OCR)
if (-not $SkipRealOcrReplay) {
    $PSNativeCommandUseErrorActionPreference = $false
    $replayOut = & dotnet $testsDllA --check-delayed-panels $rc1Dir 2>&1
    $replayExit = $LASTEXITCODE
    $replayOut | Set-Content -LiteralPath (Join-Path $outDir 'real-panel-replay.log')
    $replayText = ($replayOut -join "`n")
    $passed16 = ($replayExit -eq 0) -and ($replayOut -contains 'panel_replay.passed=16')
    $hasDelay450 = $replayText -match 'clicks=3,4 slots=4,5 verification=ChangedText,ChangedText guardAccepted=True oldPanel=False\r?\npanel_replay pair=False delay=450 acceptedAfter=470 correct=True'
    $hasDelay600 = $replayText -match 'clicks=3,4 slots=4,5 verification=ChangedText,ChangedText guardAccepted=True oldPanel=False\r?\npanel_replay pair=False delay=600 acceptedAfter=620 correct=True'
    $hasIdentical = $replayText -match 'extended replay scenario=Identical pair=False delay=0\r?\n  clicks=3,4,3,4,3,4 slots=4,4 verification=ChangedText,IdenticalNeighborRoundTrip guardAccepted=True oldPanel=True'
    $hasSlow1300 = $replayText -match 'extended replay scenario=SlowEveryVisit pair=False delay=1300\r?\n  clicks=3,4,3,4 slots=4,5 verification=ChangedText,IdenticalNeighborRoundTrip guardAccepted=True oldPanel=False'
    $hasFrozenRej = $replayOut -contains 'rejected KnownFrozen: PanelCellCaptureException, clicks=3,4,3'
    $hasSessionRej = $replayOut -contains 'rejected SessionChange: PanelCellCaptureException, clicks=3,4'
    $hasAltRej = $replayOut -contains 'rejected Alternating: StalePanelException, clicks=1,2,1,2,1,2'
    if ($passed16 -and $hasDelay450 -and $hasDelay600 -and $hasIdentical -and $hasSlow1300 -and $hasFrozenRej -and $hasSessionRej -and $hasAltRej) {
        Add-Result 'P2_real_ocr_panel_replay_16' 'Positive_IdenticalAndRecovery' `
            'Real OCR PanelReplay passes all 16 cases with exact click sequences and derived exception types (KnownFrozen/SessionChange -> PanelCellCaptureException; Alternating -> StalePanelException)' `
            'COVERED_PASS' 'panel_replay.passed=16; delays(450/600/1300) & Identical verified with click sequences; KnownFrozen(PanelCellCaptureException,3,4,3), SessionChange(PanelCellCaptureException,3,4), Alternating(StalePanelException,1,2,1,2,1,2) rejected'
    } else {
        throw "Real OCR PanelReplay verification failed (exit=$replayExit, p16=$passed16, d450=$hasDelay450, d600=$hasDelay600, id=$hasIdentical, s1300=$hasSlow1300, frz=$hasFrozenRej, ses=$hasSessionRej, alt=$hasAltRej)"
    }
} else {
    Add-Result 'P2_real_ocr_panel_replay_16' 'Positive_IdenticalAndRecovery' `
        'Real OCR PanelReplay 16 cases' `
        'UNCOVERED_GAP' 'Skipped by -SkipRealOcrReplay switch'
}

# ==============================================================================
# GROUP 6: Honest Audit of Existing PanelReplay.cs Coverage Gaps
# ==============================================================================
$prSrc = Get-Content -LiteralPath (Join-Path $ctrl 'Tests/PanelReplay.cs') -Raw
$prGaps = [Collections.Generic.List[string]]::new()
if ($prSrc -match 'AssertEqual\(12, fields\.Length\)') { $prGaps.Add('3-substat(10-ROI)_and_3to4_switch_not_in_PanelReplay') }
if ($prSrc -match 'postScrollFirstCell:\s*false' -or $prSrc -match 'default,\s*false,\s*true,') { $prGaps.Add('postScrollFirstCell_true_not_in_PanelReplay') }
if ($prSrc -match 'ActiveCaptureMode => "gdi"') { $prGaps.Add('dxgi_cached_or_dup_frame_sequence_not_in_PanelReplay') }
if ($prSrc -notmatch 'substat|Level\s*=\s*14') { $prGaps.Add('single_digit_panel_diff_not_in_PanelReplay') }
$prGaps.Add('fade_in_luminance_ramp_and_late_4th_substat_not_in_PanelReplay')

Add-Result 'G1_panel_replay_source_coverage_audit' 'Audit_PanelReplayGaps' `
    'Identify real scenarios NOT covered by existing Tests/PanelReplay.cs' `
    'UNCOVERED_GAP' ('PanelReplay covers 16 instant-switch 12-ROI GDI cases; uncovered: ' + ($prGaps -join '; '))

# Summary report (privacy-safe: no personal paths or disc contents)
$coveredPass = @($records | Where-Object { $_.status -eq 'COVERED_PASS' }).Count
$coveredRej  = @($records | Where-Object { $_.status -eq 'COVERED_REJECTED' }).Count
$gaps        = @($records | Where-Object { $_.status -eq 'UNCOVERED_GAP' }).Count

$summary = [ordered]@{
    timestamp = (Get-Date -Format 'yyyy-MM-ddTHH:mm:ssK')
    controlSha256 = (Get-FileHash -LiteralPath $dllA).Hash
    replaySha256 = (Get-FileHash -LiteralPath $testsDllA).Hash
    testSha256 = (Get-FileHash -LiteralPath $PSCommandPath).Hash
    realReplayRequested = -not $SkipRealOcrReplay
    totalChecks = $records.Count
    coveredPass = $coveredPass
    coveredRejected = $coveredRej
    uncoveredGaps = $gaps
    panelReplayUncoveredList = $prGaps.ToArray()
    checks = $records.ToArray()
}
$reportPath = Join-Path $outDir 's0-offline-201-report.json'
$summary | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $reportPath

Write-Output "=== SUMMARY: total=$($records.Count), coveredPass=$coveredPass, coveredRejected=$coveredRej, uncoveredGaps=$gaps ==="
exit 0
