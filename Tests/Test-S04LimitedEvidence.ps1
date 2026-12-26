#requires -Version 7.0
# Offline only. Verify this experiment's limited, unfiltered, fast DXGI runs.
# This does not confer warehouse coverage or change .54's release evidence rules.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $EvidenceDirectory,
    [Parameter(Mandatory)][string] $ReferenceExport,
    [Parameter(Mandatory)][string] $Candidate,
    [Parameter(Mandatory)][ValidateSet('Off','On')][string] $Trace,
    [ValidateRange(1,9999)][int] $FirstRow = 1
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot '../scripts/rc-evidence.ps1')
$root = (Resolve-Path -LiteralPath $EvidenceDirectory).Path
$dirs = @(Get-ChildItem -LiteralPath (Join-Path $root 'scans') -Directory)
if ($dirs.Count -ne 1) { throw '需要一轮独立扫描记录' }
$scan = $dirs[0].FullName
$exitInfo = Get-Content -LiteralPath (Join-Path $root 'exit.json') -Raw | ConvertFrom-Json
$stamp = '2.0.1-s04-observe'
if ($exitInfo.exitCode -ne 0 -or $exitInfo.sha256 -cne (Get-FileHash -LiteralPath $Candidate).Hash -or
    (Get-RcProducerStamp $Candidate) -cne $stamp) { throw '观察构建或退出码不符' }
$log = Get-Content -LiteralPath (Join-Path $scan 'scan.log')
$summary = Get-Content -LiteralPath (Join-Path $scan 'scan-summary.json') -Raw | ConvertFrom-Json
$cli = Get-Content -LiteralPath (Join-Path $scan 'scan-once-result.json') -Raw | ConvertFrom-Json
Assert-RcTerminal $summary $cli $log
$clock = Get-RcMeasurement $log $summary 'dxgi' $true
$n = $summary.items
$argv = $exitInfo.arguments
# Exact argument list from test-rc-full.ps1, excluding machine-specific paths.
$flags = @('--scan-once','--fast-mode','--row-advance-mode','wheel','--selection-anchor','verify',
    '--capture-mode','dxgi','--max-items',[string]$n,'--rarities','S,A,B','--profile-routing','strict','--output-root')
$start = @($log -match ' Start scan\.')
if ($argv.Count -ne $flags.Count+3 -or ($argv[1..$flags.Count] -join ' ') -cne ($flags -join ' ') -or
    $argv[-1] -cne '--include-non15' -or $start.Count -ne 1 -or
    $start[0] -cnotmatch "Traversal=OverlapSignaturePage, RowAdvanceMode=WheelVerified, .*MaxItems=$n, Rarities=S,A,B, .*StopAtNonLevel15=False, .*FastModeRequested=True, FastModeActive=True, .*CaptureModeRequested=Dxgi, .*ProfileRouting=Strict,") {
    throw '启动参数与限量观察任务不符'
}
if (!$clock.Eligible -or @($log -match ' SCAN_PROCESS:').Count -ne 1 -or
    !($log -cmatch ' SCAN_PROCESS: .*candidate=2\.0\.1-s04-observe$') -or
    !($log -cmatch 'captureFrameBackend=dxgi-raw\b') -or $n -lt 3 -or
    $summary.terminationCode -cne 'item_limit_reached' -or !$summary.TaskComplete -or $summary.InventoryComplete -or
    $summary.Visited -ne $n -or $summary.Queued -ne $n -or $summary.Completed -ne $n -or
    $summary.Filtered -or $summary.Failed -or $summary.Missing -or $summary.uncommitted) { throw '任务、计时或限量终态不符' }
$export = Join-Path $scan 'export.json'
if ((Resolve-Path -LiteralPath $ReferenceExport).Path -eq $export) { throw '请使用另一轮的参考导出' }
$ref = Get-Content -LiteralPath $ReferenceExport -Raw | ConvertFrom-Json -NoEnumerate
$items = Get-Content -LiteralPath $export -Raw | ConvertFrom-Json -NoEnumerate
$records = @(Get-Content -LiteralPath (Join-Path $scan 'verified-items.jsonl'))
$pos = @($log -match ' ITEM_POSITION_VERIFIED:')
$targets = @($log -match ' ITEM_TARGET_VERIFICATION:')
$cells = @($log -match ' CELL_TIMING:')
if ($ref.Count -le $n -or $items.Count -ne $n -or $records.Count -ne $n -or $pos.Count -ne $n -or $targets.Count -ne $n -or
    $cells.Count -ne $n-2 -or (Get-FileHash -LiteralPath $export).Hash -cne
    (Get-FileHash -LiteralPath (Join-Path $scan 'checkpoint.partial.json')).Hash) { throw '参考、导出、位置或恢复记录不符' }
$expectedSteps = [math]::Max(0,[math]::Ceiling($n/9)-3)
$top = 0
$finished = $false
$details = @{}
foreach ($event in ($log -match ' (VIEWPORT_CONFIRMED|OVERLAP_SCROLL_ACCEPTED|PANEL_DETAIL_CHECK|CELL_TIMING|CELL_CLICK|CELL_MOVE|ROW_SCROLL_START|ROW_SCROLL_TICK):')) {
    if ($finished -and $event -match ' (CELL_CLICK|CELL_MOVE|ROW_SCROLL_START|ROW_SCROLL_TICK):') { throw '到限后仍有输入' }
    if ($event -match " CELL_TIMING: index=$n,") { $finished = $true }
    if ($event -match ' VIEWPORT_CONFIRMED: phase=entry, top=(\d+),') {
        if ([int]$Matches[1] -ne ++$top) { throw '视口顺序不符' }
    }
    if ($event -match ' OVERLAP_SCROLL_ACCEPTED:' -and $event -notmatch "fromTop=$top, toTop=$($top+1), rowsAdvanced=1,") {
        throw '滚动位移不符'
    }
    if ($event -match ' PANEL_DETAIL_CHECK: .*accepted=True(?:, selectionSource=(?:border|grid_anchor))?$') {
        if ($event -notmatch 'logicalRow=(\d+), column=(\d+), generation=(\d+), sameSession=True, firstFrame=(\d+), secondFrame=(\d+), firstDistance=[1-8], changedFields=[1-9]\d*, distance=[1-9]\d*, fields=(10|12), onTarget=True, accepted=True(?:, selectionSource=(?:border|grid_anchor))?$' -or
            [long]$Matches[4] -le 0 -or [long]$Matches[5] -le [long]$Matches[4]) { throw '细微变化缺少有效双帧证据' }
        $id = 9*([int]$Matches[1]-1)+[int]$Matches[2]
        $details.Add($id, @{Generation=[int]$Matches[3]; First=[long]$Matches[4]; Second=[long]$Matches[5]; Fields=[int]$Matches[6]})
    }
}
if ($top -ne $expectedSteps+1 -or @($log -match ' OVERLAP_SCROLL_ACCEPTED:').Count -ne $expectedSteps -or
    @($log -match ' ROW_SCROLL_DONE:').Count -ne $expectedSteps -or @($log -match ' ROW_SCROLL_TICK:').Count -lt $expectedSteps -or
    $details.Count -ne @($cells -match ' accept=aligned_text_').Count) { throw '视口、推进或细微变化记录不完整' }
for ($k=0; $k -lt $n; $k++) {
    $i = $k+1
    $row = [math]::Floor($k/9)+1
    $col = $k%9+1
    $key = $items[$k] | ConvertTo-Json -Depth 16 -Compress
    if ($items[$k].序号 -ne $i -or $key -cne ($ref[$k] | ConvertTo-Json -Depth 16 -Compress) -or
        $key -cne ($records[$k] | ConvertFrom-Json | ConvertTo-Json -Depth 16 -Compress) -or
        $pos[$k] -notmatch " index=$i, logicalRow=$row, column=$col, kind=(ChangedText|IdenticalNeighborRoundTrip)$") {
        throw "第 $i 件位置或内容与参考不符"
    }
    $kind = $Matches[1]
    if ($targets[$k] -cnotmatch " index=$i, kind=$kind$") { throw "第 $i 件目标与位置证据不符" }
    if ($i -le 2 -and $kind -ne 'ChangedText') { throw '首对往返确认未纳入此限量工具，另行复核' }
    if ($kind -eq 'IdenticalNeighborRoundTrip' -and !($log -match " PANEL_RETURN_CONFIRMED: logicalRow=$row, column=$col,")) {
        throw "第 $i 件缺少复访记录"
    }
    if ($i -lt 3) { continue }
    $line = $cells[$i-3]
    if (($line -match ' accept=aligned_text_') -ne $details.ContainsKey($i)) { throw "第 $i 件细微变化证据错位" }
    if ($line -notmatch " CELL_TIMING: index=$i, .*logicalRow=$row, visualRow=\d+, col=$col/") { throw "第 $i 件采集位置不符" }
    if ($line -notmatch "\btargetVerificationKind=$kind,") { throw "第 $i 件采集与位置确认方式不符" }
    if ($kind -eq 'ChangedText') {
        if ($line -notmatch '\bchangeMs=([\d.]+), .*stableMs=([\d.]+), panelTextStableMs=([\d.]+),' -or
            [double]$Matches[2] -lt [double]$Matches[1] -or [double]$Matches[3] -lt [double]$Matches[1]) {
            throw "第 $i 件面板时序缺失或逆序"
        }
    }
}
$file = Join-Path $scan 's04-observation.json'
if ((Test-Path -LiteralPath $file -PathType Leaf) -ne ($Trace -eq 'On')) { throw '观察文件与指定开关不符' }
$usable = $partial = $unassigned = $three = $second = 0
$overflows = $dropped = $toThree = $toFour = 0
if ($Trace -eq 'On') {
    $t = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
    $h = $t.boundsAndHealth
    $policy = $t.actualPolicy
    $run = $t.sessionSummary
    if ($t.buildStamp -cne $stamp -or $t.strategyName -cne 'observe-only-p0' -or $t.strategyTriggeredCount -ne 0 -or
        $t.clockOrigin -cne 'post_settle_active_ms' -or !$policy.fastModeActive -or $t.requestedPolicy.captureMode -cne 'dxgi' -or
        $policy.panelMinFloorMs -ne 120 -or $policy.sameRowFloorMs -ne 120 -or $policy.postScrollFloorMs -ne 120 -or
        $policy.panelAcceptMode -cne 'Safe' -or $policy.panelFloorMode -cne 'Static' -or
        $run.terminationCode -cne $summary.terminationCode -or $run.partial -or $run.failed -or $run.filtered -or
        $run.visited -ne $n -or $run.queued -ne $n -or $run.completed -ne $n -or
        $h.firstLogicalRow -ne $FirstRow -or $h.droppedCells -or
        $h.overflowedCells -or $h.recordedCells -ne $t.cells.Count -or $h.observerErrorCount -or $h.disabledByError) {
        throw '观察记录不完整或配置不符'
    }
    # The first two captures run in reverse order and commit as a pair.
    if (@($log -match ' FIRST_PAIR_COMMIT: .*logicalRow=1, visualRow=1, firstCol=1, secondCol=2, committed=2, queued=2,').Count -ne 1) {
        throw '首对提交记录不符'
    }
    $first = [math]::Max(3,($FirstRow-1)*9+1)
    if ($first -gt $n) { throw '指定起点超出本次扫描范围' }
    if ($FirstRow -eq 1) {
        if ($h.skippedBeforeFirstRow -ne 0) { throw '未指定跳行却记录了跳过的样本' }
        foreach ($j in 0,1) {
            $pair = $t.cells[$j]
            if ($pair.ClickOrdinal -ne $j+1 -or $pair.VisualRow -ne 1 -or $pair.Column -ne 2-$j -or $pair.EnqueueStatus -cne 'unknown') {
                throw '首对采样与提交记录不符'
            }
        }
    } elseif ($h.skippedBeforeFirstRow -lt $first-1) { throw '起始行之前的跳过计数不足' }
    $indices = [Collections.Generic.HashSet[int]]::new()
    $discarded = [Collections.Generic.HashSet[int]]::new()
    $previousDirect = $null
    $lastClick = 0
    foreach ($c in $t.cells) {
        if ($c.ClickOrdinal -le $lastClick) { throw '采样次序重复或逆序' }
        if ($c.DroppedFrames -lt 0 -or $c.FrameOverflowed -ne ($c.DroppedFrames -gt 0) -or
            $c.Frames.Count -gt $h.maxFramesPerCell -or ($c.FrameOverflowed -and $c.Frames.Count -ne $h.maxFramesPerCell)) {
            throw '采样截断数量与上限不符'
        }
        if ($c.FrameOverflowed) { $overflows++; $dropped += $c.DroppedFrames }
        $lastClick = $c.ClickOrdinal
        $prior = $previousDirect
        $previousDirect = $null
        if ($c.EnqueueStatus -ne 'enqueued') {
            if ($c.ClickOrdinal -gt 2 -and $c.OuterAdoptionStatus -eq 'adopted_direct') {
                $missing = 9*($c.LogicalRow-1)+$c.Column
                throw "缺少第 $missing 件的入队记录，观察显示已采纳"
            }
            if ($c.ClickOrdinal -gt 2 -and !$c.IsRevisitOrDirectSample) {
                $id = 9*($c.LogicalRow-1)+$c.Column
                if ($id -lt $first -or $id -gt $n -or $c.OuterAdoptionStatus -cne 'discarded:PANEL_STALE_RETRY' -or
                    !($log -match " PANEL_STALE_RETRY: .*logicalRow=$($c.LogicalRow), .*col=$($c.Column)/") -or
                    $pos[$id-1] -notmatch 'kind=IdenticalNeighborRoundTrip$' -or !$discarded.Add($id)) {
                    throw '存在未经复核的额外采样'
                }
            }
            continue
        }
        $i = [int]$c.EnqueuedItemIndex
        if ($i -lt $first -or $i -gt $n -or !$indices.Add($i)) { throw "重复或越界的入队序号 $i" }
        if (!$c.InnerSampleAccepted -or $c.InnerAcceptedVisibleRoiCount -ne 4+2*$items[$i-1].副属性.Count) {
            throw "第 $i 件布局与导出不符"
        }
        # Witness/recovery observations must never be used as ordinary early-accept evidence.
        if ($c.OuterAdoptionStatus -ne 'adopted_direct' -or $c.IsRevisitOrDirectSample) {
            $partial++
            continue
        }
        if ($c.LogicalRow -ne [math]::Floor(($i-1)/9)+1 -or $c.Column -ne ($i-1)%9+1 -or
            $c.ClockOrigin -cne 'post_settle_active_ms' -or $c.ActiveCaptureMode -cne 'dxgi' -or
            !$c.Frames.Count -or $c.CaptureGenerationEnd -ne $c.CaptureGenerationStart) {
            throw "第 $i 件观察上下文不符"
        }
        # A truncated trace cannot prove early readiness. It can still identify the previous accepted position.
        $previousDirect = $c
        if ($c.FrameOverflowed) { $partial++; continue }
        $prev = $ordinal = 0
        $ms = -1
        $change = $textStable = $null
        $previousSequence = 0
        foreach ($f in $c.Frames) {
            if ($f.FrameOrdinal -ne ++$ordinal -or $f.CaptureGeneration -ne $c.CaptureGenerationStart -or
                $f.FrameBackend -cne 'dxgi-raw' -or $f.PostSettleElapsedMs -lt 0 -or
                $f.PostSettleElapsedMs -lt $ms) { throw "第 $i 件存在缺帧、逆序或跨会话记录" }
            $ms = $f.PostSettleElapsedMs
            if (!$f.IsDistinctNewFrame) { continue }
            if (!$f.IsNewFrame -or $f.FrameSequence -le $prev) { throw "第 $i 件新帧依据不足" }
            if ($f.SawPanelChange -and $null -eq $change) { $change = $ms }
            if ($f.TextCoreStableFrames -ge 2 -and $null -eq $textStable) { $textStable = $ms }
            $previousSequence = $prev
            $prev = $f.FrameSequence
        }
        $end = $c.Frames[-1]
        if (!$end.IsDistinctNewFrame -or !$end.HasPanelSignal -or !$end.SelectionStable -or !$end.SawPanelChange -or !$end.ValidRoiBoundary -or
            $end.TextCoreStableFrames -lt 2 -or $end.AcceptGateReason -cne 'ready' -or $end.VisibleRoiCount -ne $c.InnerAcceptedVisibleRoiCount -or
            $end.RoiCompleteFrames -lt $end.RequiredRoiBoundaryFrames -or $ms -gt $c.InnerAcceptedPostSettleMs -or
            $ms -lt $c.ActualMinAcceptMs) { throw "第 $i 件最终帧证据不符" }
        # Two runs on the same inventory have identical item indices and can share the entire export.
        # Bind each observation to the controller's own event, not to the slightly later trace summary clock.
        $v = @{}
        foreach ($field in [regex]::Matches($cells[$i-3],'\b(\w+)=([^,]+)')) {
            $v.Add($field.Groups[1].Value,$field.Groups[2].Value)
        }
        if ($c.InnerTargetKind -cne 'ChangedText' -or $v.targetVerificationKind -cne $c.InnerTargetKind -or
            $v.accept -cne $c.InnerAcceptReason -or $v.acceptGateReason -cne $end.AcceptGateReason -or
            $v.visibleRois -cne "$($end.VisibleRoiCount)/$($c.TotalRois)" -or $c.VisualRow -ne $v.visualRow -or
            $v.afterScroll -cne [string]$c.AfterScroll -or $v.postScrollFirstCell -cne [string]$c.PostScrollFirstCell -or
            $c.Frames.Count -ne $v.panelFrames -or $c.ActualMinAcceptMs -ne $v.adaptivePanelMinMs -or
            [math]::Abs([double]$c.InitialWaitMs - [double]$v.initialWaitMs) -gt 0.02 -or $c.InnerAcceptedPostSettleMs -ne $v.panelWaitMs -or
            $change -ne $v.changeMs -or $textStable -ne $v.panelTextStableMs -or $end.RoiCompleteFrames -ne $v.roiCompleteFrames -or
            $end.SelectionStableFrames -ne $v.targetSelectionStableFrames) { throw "第 $i 件观察与逐格日志不符" }
        if ($details.ContainsKey($i)) {
            $detail = $details[$i]
            if ($detail.First -ne $previousSequence -or $detail.Second -ne $prev -or
                $detail.Generation -ne $c.CaptureGenerationEnd -or $detail.Fields -ne $end.VisibleRoiCount) {
                throw "第 $i 件细微变化与实际采样帧不符"
            }
        }
        if ($c.EligibleSameRowAfterScrollSecond -and
            (!$c.AfterScroll -or $c.PostScrollFirstCell -or $c.Column -ne 2 -or $null -eq $prior -or
             !$prior.PostScrollFirstCell -or $prior.EnqueuedItemIndex -ne $i-1 -or
             $prior.CaptureGenerationEnd -ne $c.CaptureGenerationStart)) { throw "第 $i 件缺少滚后连续采样证据" }
        if ($null -ne $prior -and $prior.EnqueuedItemIndex -eq $i-1 -and !$prior.FrameOverflowed) {
            $from = $prior.InnerAcceptedVisibleRoiCount
            $to = $end.VisibleRoiCount
            if ($c.PriorAdoptedVisibleRoiCount -ne $from -or $c.LayoutTransition -cne "$from->$to") {
                throw "第 $i 件布局切换与前一件不符"
            }
            if ($from -eq 12 -and $to -eq 10) { $toThree++ }
            if ($from -eq 10 -and $to -eq 12) { $toFour++ }
        }
        $usable++
        if ($end.VisibleRoiCount -eq 10) { $three++ }
        if ($c.EligibleSameRowAfterScrollSecond) { $second++ }
    }
    # Direct witness reads lack a logical row and may be outside a row-limited sample.
    foreach ($i in $first..$n) {
        if ($indices.Contains($i)) { continue }
        if ($FirstRow -eq 1 -or !$discarded.Contains($i) -or $pos[$i-1] -notmatch 'kind=IdenticalNeighborRoundTrip$') {
            throw "缺少第 $i 件的观察记录"
        }
        $unassigned++
    }
    if ($h.overflowedFramesTotal -ne $overflows -or $h.droppedFramesTotal -ne $dropped) { throw '截断汇总不符' }
    if ($lastClick -ne $h.recordedCells+$h.skippedBeforeFirstRow -and $indices.Contains($n)) {
        throw '点击次序与跳过的样本总数不符'
    }
    if (!$usable) { throw '没有可核对的普通格样本' }
}
[pscustomobject]@{
    Verified=$n; Trace=$Trace; ElapsedMs=$summary.elapsedMs; CompleteDirect=$usable
    OfWhichThree=$three; ContinuousSecond=$second; EnqueuedRecoveryOrTruncated=$partial; UnlinkedReturn=$unassigned
    TruncatedAttempts=$overflows; DroppedFrames=$dropped; FourToThree=$toThree; ThreeToFour=$toFour
}
