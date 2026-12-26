#requires -Version 7.0
# Synthetic CLI evidence only. No window discovery, clicks or live user inventory.
param([Parameter(Mandatory)][string]$Candidate)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$verify = Join-Path $PSScriptRoot '../scripts/verify-rc-scan.ps1'
$root = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ("rc-evidence-" + [guid]::NewGuid().ToString('N')))).FullName
. (Join-Path $PSScriptRoot '../scripts/rc-evidence.ps1')
$producer = Get-RcProducerStamp $Candidate
$hash = (Get-FileHash -LiteralPath $Candidate).Hash
function Write-Record($Value, $Path) {
    $json = ConvertTo-Json -InputObject $Value -Depth 12
    [IO.File]::WriteAllText($Path, $json.Replace("`r`n","`n").Replace("`n",[Environment]::NewLine))
}
function Add-LogEvent($Kind,$Detail) {
    $log.Add("[2026-12-21 00:00:01.000] EVENT #$($log.Count+1) ${Kind}: $Detail")
}
function New-Evidence([string]$Scenario, [string]$Defect) {
    $base = Join-Path $root "$Scenario-$Defect"
    $dir = (New-Item -ItemType Directory -Path "$base/scans/one").FullName
    $cancel = $Scenario -eq 'Cancelled'
    $interrupted = $Scenario -eq 'Interrupted'
    $level = $Scenario -eq 'FailureThenLevel'
    $failure = $Scenario -eq 'ItemFailure' -or $level
    $filter = $Scenario -eq 'Filtered'
    $empty = $Defect -in 'empty','oldJournal','oldSnapshot'
    $inFlight = $Defect -eq 'beforeFilter'
    $success = !$cancel -and !$failure -and !$interrupted
    $status = if ($level -or $interrupted) {'failed'} elseif ($cancel) {'canceled'} elseif ($failure) {'completed_with_errors'} else {'completed'}
    $code = if ($interrupted) {'scan_navigation_failed'} elseif ($level) {'non_level_15_stop'} elseif ($cancel) {'scan_cancelled'} elseif ($failure) {'ocr_item_failed'} else {''}
    $file = if ($success) {'export.json'} else {'export.partial.json'}
    $exit = if ($cancel) {130} elseif (!$success) {1} else {0}
    $select = if ($filter -or $failure -or $inFlight) {'S'} else {'S,A,B'}
    $params = @('--fast-mode','--selection-anchor','verify','--row-advance-mode','wheel','--profile-routing','strict',
        '--rarities',$select,'--include-non15','--max-items','0','--capture-mode','dxgi')
    if ($level) { $params = @($params -ne '--include-non15') }
    Write-Record @{exitCode=$exit;sha256=$hash;arguments=$params} "$base/exit.json"
    $log = [Collections.Generic.List[string]]::new()
    $log.Add("[2026-12-21 00:00:00.000] EVENT #1 SCAN_PROCESS: candidate=$producer")
    $log.Add("[2026-12-21 00:00:00.001] Start scan. MaxItems=0, Rarities=$select, RowAdvanceMode=WheelVerified, FastModeRequested=True, FastModeActive=True, ProfileRouting=Strict, CaptureModeRequested=Dxgi, StopAtNonLevel15=$level, OcrWorkers=1, OcrBatchSize=1, OcrQueueCapacity=4, OcrIntraOpThreads=1")
    $log.Add('[2026-12-21 00:00:00.002] SelectionAnchorMode=Verify')
    $log.Add('[2026-12-21 00:00:00.003] Capture backend active: dxgi.')
    $log.Add('[2026-12-21 00:00:00.004] Window client={X=0,Y=0,Width=1920,Height=1080}, dpi=96, scale=1.00, captureModeActive=dxgi')
    $log.Add('[2026-12-21 00:00:00.005] Traversal: overlap-signature-page. totalRows=1')
    Add-LogEvent INVENTORY_END_OBSERVED 'totalRows=1, lastRowColumns=3, count=3'
    Add-LogEvent VIEWPORT_CONFIRMED 'phase=entry, top=1, retry=0'
    $reference = @()
    $items = @()
    $queued = $filtered = $failed = $visited = 0
    foreach ($col in 1..3) {
        $grade = if (($inFlight -and $col -eq 2) -or ($filter -and ($empty -or $col -eq 2)) -or ($failure -and $col -eq 1)) {'A'} else {'S'}
        $disc = [pscustomobject][ordered]@{
            序号=$col; 名称=@('啄木鸟电音','自由蓝调','赤翼夜曲')[$col-1]; 槽位=1; 品质=$grade
            等级=15; 最大等级=15; 主属性=@{生命值=2200}; 副属性=@(@{暴击率='2.4%'})
        }
        if ($grade -eq 'A') { $disc.等级=12; $disc.最大等级=12; $disc.主属性.生命值=1468 }
        if ($level -and $col -eq 3) { $disc.等级=12; $disc.主属性.生命值=1870 }
        $reference += $disc
        if (($cancel -or $interrupted) -and ($empty -or $col -eq 3)) { continue }
        $visited++
        if ($inFlight -and $col -eq 2) {
            Add-LogEvent CELL_MOVE "pass=1, logicalRow=1, visualRow=1, col=2/3"
            continue
        }
        if ($grade -eq 'A') {
            $filtered++
            Add-LogEvent ITEM_FILTERED "logicalRow=1, column=$col, rarity=A"
            continue
        }
        $queued++
        Add-LogEvent CELL_TIMING "index=$queued, pass=1, logicalRow=1, visualRow=1, col=$col/3, totalMs=300"
        if ($cancel -and $queued -eq 2) { continue }
        if ($failure -and $col -eq 2) {
            $failed++
            Add-LogEvent OCR_ITEM_SKIPPED "index=1, logicalRow=1, column=2, kind=ChangedText"
            $null=New-Item -ItemType Directory "$dir/failed-items"
            Write-Record @{Index=1;Position=@{Row=1;Column=2};verification='ChangedText'} "$dir/failed-items/0001.json"
            Set-Content "$dir/0001.error.txt" 'synthetic'
            continue
        }
        if ($level) {
            Add-LogEvent LEVEL_STOP_CONFIRMED 'index=2, level=12, max=15, logicalRow=1, column=3, kind=ChangedText'
            Set-Content "$dir/0002.non15.txt" 'level=12'
            continue
        }
        $item=$disc.PSObject.Copy()
        $item.序号=$queued
        $items+=$item
        Add-LogEvent ITEM_TARGET_VERIFICATION "index=$queued, kind=ChangedText"
        Add-LogEvent ITEM_POSITION_VERIFIED "index=$queued, logicalRow=1, column=$col, kind=ChangedText"
    }
    $n=$items.Count
    if ($interrupted) {
        if ($Defect -eq 'blocked') { Add-LogEvent ROW_SCROLL_OVERSHOT_BLOCKED 'fromTop=1, reason=unsafe_shift' }
        if ($Defect -ne 'lostDrain') {
            Add-LogEvent OCR_DRAIN_START 'reason=capture_failure, queued=2, completed=2, failed=0, backlog=0'
            Add-LogEvent OCR_DRAIN_DONE 'queued=2, completed=2, failed=0, remaining=0, discarded=0'
        }
    } elseif (!$cancel -and !$level) {
        Add-LogEvent OVERLAP_ROW_SCANNED 'iteration=1, logicalRow=1, visualRow=1, scannedRows=1/1'
        Add-LogEvent VIEWPORT_CONFIRMED 'phase=complete, top=1, retry=0'
        $log.Add("[2026-12-21 00:00:01.010] End: overlap-signature-page completed. visited=$visited, expectedInventory=3, queued=$queued, completed=$n, failed=$failed.")
    }
    if ($Defect -ne 'noStats') { Add-LogEvent CAPTURE_DXGI_STATS 'active=dxgi, dxgi_stall_count=0' }
    $log.Add("[2026-12-21 00:00:02.000] EVENT #99 SCAN_TERMINAL: visited=$visited, queued=$queued, completed=$n, failed=$failed, partial=$(!$success), terminationCode=$code, exportFile=$file")
    $summary=[ordered]@{status=$status;terminationCode=$code;partial=!$success;TaskComplete=$success
        TraversalComplete=(!$cancel -and !$level -and !$interrupted);InventoryComplete=$success;initialCount=3;estimatedCount=3;confirmedCount=3
        Visited=$visited;Queued=$queued;Completed=$n;Failed=$failed;Filtered=$filtered;Missing=0
        uncommitted=$queued-$n-$failed;StopAfterIndex=0;exportFile=$file;items=$n;elapsedMs=2000}
    if ($level) { $summary.StopAfterIndex=2 }
    $cli=@{}+$summary
    $cli.Success=$success
    $text=$log -join "`n"
    switch ($Defect) {
        'lostActive' { $text=$text.Replace('active=dxgi, dxgi_stall_count','dxgi_stall_count') }
        'lateSkip' {
            $skip = @($log -match ' OCR_ITEM_SKIPPED:')[0]
            $stop = @($log -match ' LEVEL_STOP_CONFIRMED:')[0]
            $text=$text.Replace($skip,'').Replace($stop,$stop+[Environment]::NewLine+$skip)
        }
        'staleCli' { $cli.status='failed' }
        'wrongPhysical' { $text=$text.Replace('ITEM_FILTERED: logicalRow=1, column=2','ITEM_FILTERED: logicalRow=1, column=1') }
        'renumber' { $items[0].序号=1 }
        'lostSkip' { $text=$text.Replace('OCR_ITEM_SKIPPED:', 'LOST:') }
        'missingEntry' { $text=$text.Replace('phase=entry','phase=lost') }
        'missingTiming' { $text=$text.Replace('CELL_TIMING: index=1,','LOST: index=1,') }
        'duplicateEnd' { $text+="`n[2026-12-21 00:00:03.000] EVENT #100 VIEWPORT_CONFIRMED: phase=complete, top=1, retry=0" }
        'miscount' { $summary.uncommitted++ }
        'fastOff' { $text=$text.Replace('FastModeActive=True','FastModeActive=False') }
        'fallback' { $text+="`n[2026-12-21 00:00:02.001] Capture backend fallback during CaptureFrame: active=dxgi, fallback=gdi" }
        'wrongBackend' { $text=$text.Replace('captureModeActive=dxgi','captureModeActive=gdi') }
        'oldJournal' { Set-Content "$dir/verified-items.jsonl" 'unexpected' }
        'oldSnapshot' { Write-Record $reference "$dir/checkpoint.partial.json" }
        'wrongStamp' { $text=$text.Replace("candidate=$producer","candidate=1.0.54-rc3.2-c") }
        'noReturn' { $text=$text.Replace('kind=ChangedText','kind=IdenticalNeighborRoundTrip') }
        'unknown' { $text=$text.Replace("candidate=$producer","candidate=1.0.54-rc99") }
        'noDrain' { $text+="`n[2026-12-21 00:00:02.001] EVENT #100 OCR_DRAIN_START: reason=capture_failure, queued=2, completed=1, failed=0, backlog=1" }
        'badTime' { $summary.elapsedMs=1 }
    }
    Set-Content "$dir/scan.log" $text
    Write-Record $reference "$base/reference.json"
    Write-Record $summary "$dir/scan-summary.json"
    Write-Record $cli "$dir/scan-once-result.json"
    Write-Record $items "$dir/$file"
    if ($n) {
        Write-Record $items "$dir/checkpoint.partial.json"
        $items | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 10 } | Set-Content "$dir/verified-items.jsonl"
    }
    return $base
}
function Test-Record($Scenario,$Defect='valid',$Reject='',$Excluded='') {
    $base=New-Evidence $Scenario $Defect
    $result=$null
    try {
        $extra=@{}
        if ($Scenario -eq 'Interrupted') { $extra.ExpectedReason='scan_navigation_failed' }
        $result=& $verify -Candidate $Candidate -EvidenceDirectory $base -ReferenceExport "$base/reference.json" -Scenario $Scenario @extra
    } catch {
        if (!$Reject -or $_.Exception.Message -notmatch $Reject) { throw }
    }
    if ($Reject) {
        if ($null -ne $result) { throw "Unexpected pass $Defect" }
    } else {
        if ($result.TaskComplete -ne ($Scenario -in 'Success','Filtered')) { throw 'Unexpected task result' }
        if ($Excluded) {
            if ($result.TimingEligible -or $result.TimingExclusions -notcontains $Excluded -or
                $null -ne $result.DurationSeconds) { throw "Incorrect timing admission $Defect" }
        } elseif (!$result.TimingEligible) { throw 'Unexpected timing rejection' }
    }
    Write-Output "PASS $Scenario $Defect"
}
Write-Output "Synthetic evidence: $root"
if ($producer -cnotin @('1.0.54', '2.0.1-m3', '2.0.1-s22', '2.0.1-s12', '2.0.1')) { throw "Unexpected formal producer stamp: $producer" }
Write-Output "Evidence producer stamp: $producer"
foreach ($stamp in '1.0.54','1.0.54-rc3.2-d','1.0.54-rc3.2-e1','1.0.54-rc4','1.0.54-rc4.1-a2','1.0.54-rc5','2.0.1-m3','2.0.1-s22','2.0.1-s12','2.0.1') {
    $rules=Get-RcEvidenceVersion @(" EVENT #1 SCAN_PROCESS: candidate=$stamp")
    if (!$rules.Viewport -or !$rules.Returns -or !$rules.LevelPosition -or !$rules.Coverage) { throw "Lost rules for $stamp" }
    if (($stamp -in @('2.0.1-s22', '2.0.1-s12', '2.0.1')) -ne $rules.VerifiedTwoRow) { throw "Unexpected VerifiedTwoRow flag for $stamp" }
    if (($stamp -in @('2.0.1-s12', '2.0.1')) -ne $rules.EarlyPanel) { throw "Unexpected EarlyPanel flag for $stamp" }
}
foreach ($bad in '1.0.54!','1.0.54-','1.0.54-final','1.0.54.0','1.0.54-rc99','1.0.55','2.0.1-s04-observe','2.0.1-m3!','2.0.1-s22!','2.0.1-s12!','2.0.1-unknown','2.0.1!','2.0.1.0','2.0.2','2.0.1-final') {
    $rejected = $false
    try { $null = Get-RcEvidenceVersion @(" EVENT #1 SCAN_PROCESS: candidate=$bad") }
    catch { if ($_.Exception.Message -match '无法识别候选版本') { $rejected = $true } else { throw } }
    if (!$rejected) { throw "Accepted invalid version stamp: $bad" }
}
Test-Record Success
Test-Record Success wrongStamp '日志版本与采集 DLL 不符'
Test-Record Success noStats '' backend_end_unconfirmed
Test-Record Success lostActive '' backend_end_unconfirmed
Test-Record Interrupted valid '' nonstandard_task
Test-Record Interrupted blocked '' nonstandard_task
Test-Record Interrupted lostDrain '排空记录'
Test-Record FailureThenLevel lateSkip '识别提交与停止顺序不一致'
Test-Record Cancelled noReturn '验证不完整|缺少邻格'
Test-Record Cancelled noDrain 'ocr_drain_consistency'
Test-Record Cancelled oldJournal '零提交'
Test-Record Filtered oldSnapshot '零提交'
Test-Record Cancelled beforeFilter '' nonstandard_task
Test-Record FailureThenLevel valid '' nonstandard_task
Test-Record Filtered
Test-Record Filtered empty
Test-Record ItemFailure valid '' nonstandard_task
Test-Record Cancelled valid '' nonstandard_task
Test-Record Cancelled empty '' nonstandard_task
Test-Record Success unknown '无法识别候选版本'
Test-Record Success missingEntry '视口验证不完整'
Test-Record Success duplicateEnd '视口验证不完整'
Test-Record Success missingTiming '采集序号异常|缺少采集计时'
Test-Record Filtered wrongPhysical '过滤记录|基准验收未通过'
Test-Record ItemFailure renumber '与对照数据不符'
Test-Record ItemFailure lostSkip '识别故障证据不一致'
Test-Record Cancelled staleCli '命令行结果'
Test-Record Cancelled miscount '结果数量或文件'
Test-Record Success fastOff '' fast_mode_unconfirmed
Test-Record Success wrongBackend '' backend_unconfirmed
Test-Record Success fallback '' backend_fallback
Test-Record Success badTime '' duration_inconsistent
exit 0
