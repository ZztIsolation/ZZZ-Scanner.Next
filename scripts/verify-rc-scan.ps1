#requires -Version 7.0
# Strict unfiltered success by default. Other outcomes require explicit expectations.
param(
    [Parameter(Mandatory)][string] $Candidate,
    [Parameter(Mandatory)][string] $EvidenceDirectory,
    [Parameter(Mandatory)][string] $ReferenceExport,
    [ValidateSet('Success','Filtered','ItemFailure','FailureThenLevel','Cancelled','Interrupted')]
    [string] $Scenario = 'Success',
    [string] $ExpectedReason,
    [switch] $RequireTiming
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/rc-evidence.ps1"
$exceptional = $Scenario -in 'ItemFailure','FailureThenLevel','Cancelled','Interrupted'
$contract = switch ($Scenario) {
    'ItemFailure' { @(1, 'completed_with_errors', 'ocr_item_failed') }
    'FailureThenLevel' { @(1, 'failed', 'non_level_15_stop') }
    'Cancelled' { @(130, 'canceled', 'scan_cancelled') }
    'Interrupted' {
        if (!$ExpectedReason -or $ExpectedReason -in 'scan_complete','item_limit_reached','non_level_15_stop','ocr_item_failed','scan_cancelled') {
            throw '中断样本必须指定异常终止原因。'
        }
        @(1, 'failed', $ExpectedReason)
    }
    default { @(0,'completed','') }
}
$binary = (Resolve-Path -LiteralPath $Candidate).Path
$root = (Resolve-Path -LiteralPath $EvidenceDirectory).Path
$exitRecord = Get-Content -LiteralPath (Join-Path $root 'exit.json') -Raw | ConvertFrom-Json
$appHost = [IO.Path]::GetExtension($binary) -ieq '.exe'
if ($appHost) {
    $launcher = $binary
    if ($exitRecord.appHostSha256 -ne (Get-FileHash -LiteralPath $binary).Hash) { throw '启动程序与记录不符。' }
    $binary = [IO.Path]::ChangeExtension($binary, '.dll')
} elseif ($exitRecord.PSObject.Properties['appHostSha256']) {
    throw '本轮通过 EXE 运行，请用同一 EXE 核验。'
}
if ($exitRecord.exitCode -isnot [long] -or $exitRecord.exitCode -ne $contract[0]) { throw '退出码与预期场景不一致。' }
if ($exitRecord.sha256 -ne (Get-FileHash -LiteralPath $binary).Hash) { throw '候选文件与扫描记录不一致。' }
$dirs = @(Get-ChildItem -LiteralPath (Join-Path $root 'scans') -Directory)
if ($dirs.Count -ne 1) { throw '需要一次独立的扫描记录。' }
$dir = $dirs[0].FullName
$lines = Get-Content -LiteralPath (Join-Path $dir 'scan.log')
if ($appHost) {
    # The two packages may have byte-identical EXE and DLL files. Verify the actual launch location.
    $started = Get-Content -LiteralPath (Join-Path $root 'started.json') -Raw | ConvertFrom-Json
    $process = @($lines -cmatch ' SCAN_PROCESS:')
    $app = @($lines -cmatch ' AppVersion=')
    if ($exitRecord.PSObject.Properties['timedOut'] -or $started.pid -ne $exitRecord.pid -or
        $started.appHostSha256 -ne $exitRecord.appHostSha256 -or $started.sha256 -ne $exitRecord.sha256 -or
        $process.Count -ne 1 -or $process[0] -cnotmatch " SCAN_PROCESS: pid=$([long]$started.pid), " -or
        $app.Count -ne 1 -or !$app[0].Contains(", ExecutablePath=$launcher, ExecutableLastWriteTime=", [StringComparison]::OrdinalIgnoreCase)) {
        throw '启动进程或实际程序路径与候选记录不符。'
    }
}
$start = @($lines -match 'Start scan\.')
$arguments = @($exitRecord.arguments)
function Read-RecordedArgument([string] $Key) {
    $i = [array]::IndexOf($arguments, $Key)
    if ($i -lt 0 -or $i + 1 -ge $arguments.Count -or $i -ne [array]::LastIndexOf($arguments,$Key)) {
        throw "启动参数缺失或重复 $Key"
    }
    return $arguments[$i + 1]
}
$limit = [int](Read-RecordedArgument '--max-items')
$capture = Read-RecordedArgument '--capture-mode'
$onlyLevel = $arguments -notcontains '--include-non15'
$mask = $arguments -contains '--debug-unknown-count'
$delta = if ($arguments -contains '--debug-inventory-count-delta') {
    [int](Read-RecordedArgument '--debug-inventory-count-delta')
} else { 0 }
$rarities = Read-RecordedArgument '--rarities'
$selected = $rarities.Split(',')
if ($rarities -cnotmatch '^[SAB](,[SAB])*$' -or @($selected | Sort-Object -Unique).Count -ne $selected.Count -or
    ($Scenario -eq 'Success' -and $rarities -cne 'S,A,B') -or
    ($Scenario -eq 'Filtered' -and $selected.Count -eq 3)) {
    throw '品质范围与预期场景不一致。'
}
if ($start.Count -ne 1 -or $capture -notin 'dxgi','gdi' -or $limit -lt 0 -or
    (Read-RecordedArgument '--selection-anchor') -ne 'verify' -or (Read-RecordedArgument '--row-advance-mode') -ne 'wheel' -or
    (Read-RecordedArgument '--profile-routing') -ne 'strict' -or
    $arguments -notcontains '--fast-mode' -or $start[0] -notmatch "MaxItems=$limit," -or
    $start[0] -notmatch "CaptureModeRequested=$capture," -or $start[0] -notmatch "StopAtNonLevel15=$onlyLevel," -or
    $start[0] -notmatch "Rarities=$rarities, " -or $start[0] -notmatch 'RowAdvanceMode=WheelVerified,' -or
    $start[0] -notmatch 'FastModeRequested=True,' -or $start[0] -notmatch 'ProfileRouting=Strict,' -or
    !($lines -match 'SelectionAnchorMode=Verify\b') -or
    $mask -ne [bool]($lines -match 'INVENTORY_COUNT_UNKNOWN: .*simulated=True') -or
    ($delta -ne 0) -ne [bool]($lines -match 'DEBUG_INVENTORY_COUNT_DELTA:') -or
    ($delta -ne 0 -and !($lines -match "DEBUG_INVENTORY_COUNT_DELTA: delta=$delta,"))) {
    throw '启动参数与实际扫描场景不一致。'
}
$version = Get-RcEvidenceVersion $lines
if ((Get-RcProducerStamp $binary) -cne $version.Stamp) { throw '日志版本与采集 DLL 不符。' }
if ($version.Stamp -ceq '2.0.2-c4-grid-observe' -and $RequireTiming) { throw '旁路构建不能用于正式测速。' }
if (@($lines -match 'Traversal:').Count -ne 1 -or !($lines -match 'Traversal: overlap-signature-page\.') -or
    @($lines -match 'SelectionAnchorMode=').Count -ne 1) { throw '遍历模式缺失或冲突。' }
$PSNativeCommandUseErrorActionPreference = $false
$bench = & dotnet $binary --scan-benchmark $dir
$benchExit = $LASTEXITCODE
if ((!$exceptional -and $benchExit -ne 0) -or ($exceptional -and $benchExit -ne 1)) { throw '基准验收未通过。' }
$summary = Get-Content -LiteralPath (Join-Path $dir 'scan-summary.json') -Raw | ConvertFrom-Json
if ($summary.Missing -or (!$exceptional -and (!$summary.TaskComplete -or $summary.Failed)) -or
    ($Scenario -eq 'Success' -and $summary.Filtered)) {
    throw '任务未完成、缺件或包含品质筛选。'
}
# A valid terminal log must agree with the independent summary. A successful
# fallback is allowed, but must not appear as a pure DXGI timing sample.
$metrics = @{}
foreach ($entry in $bench) {
    if ($entry -match '^current\.([a-z_]+)=(.*)$') { $metrics[$Matches[1]] = $Matches[2] }
}
if ($metrics['termination_code'] -ne $summary.terminationCode -or
    $metrics['export_file'] -ne $summary.exportFile -or
    $metrics['partial'] -ne [string]$summary.partial -or
    $metrics['last_visited'] -ne [string]$summary.Visited -or
    $metrics['last_queued'] -ne [string]$summary.Queued -or
    $metrics['last_completed'] -ne [string]$summary.Completed -or
    $metrics['last_failed'] -ne [string]$summary.Failed) {
    throw '扫描摘要与终止日志不一致。'
}
$measurement = Get-RcMeasurement $lines $summary $capture (!$exceptional -and !$mask -and !$delta -and
    $version.Stamp -cne '2.0.2-c4-grid-observe')
if ($RequireTiming -and !$measurement.Eligible) { throw "不适用性能对照 $($measurement.Reasons -join ',')" }
$reference = Get-Content -LiteralPath $ReferenceExport -Raw | ConvertFrom-Json -NoEnumerate
if ($reference -isnot [array]) { throw '对照文件应为全仓导出的数组。' }
$total = $reference.Count
$expected = $total
$included = [Collections.Generic.List[int]]::new()
for ($i = 0; $i -lt $total; $i++) {
    if ($reference[$i].序号 -ne $i+1 -or $reference[$i].品质 -cnotin 'S','A','B') { throw '全仓对照原始序号或品质错误。' }
    if ($reference[$i].品质 -cin $rarities.Split(',')) { $included.Add($i) }
}
if ($delta -ne 0 -and ($summary.estimatedCount -ne [math]::Max(1,[int]$summary.initialCount + $delta) -or
    ($summary.TraversalComplete -and $summary.confirmedCount -ne $expected))) { throw '数量偏差实验未按计划执行。' }
if ($mask) {
    # Null fields are omitted by the scanner's JSON serializer.
    foreach ($key in 'initialCount','estimatedCount') {
        $field = $summary.PSObject.Properties[$key]
        if ($null -ne $field -and $null -ne $field.Value) { throw '未屏蔽初始仓库数量。' }
    }
    if ($summary.TraversalComplete -and $summary.confirmedCount -ne $expected) { throw '屏蔽总数后未确认实际数量。' }
}
$expected = $included.Count
$mode = 'full'
if ($exceptional) {
    $mode = $Scenario
    if (!$version.Coverage -or $summary.TaskComplete -or !$summary.partial -or
        $summary.terminationCode -cne $contract[2] -or $summary.InventoryComplete) { throw '异常终态不一致。' }
    if ($Scenario -eq 'ItemFailure' -and (!$summary.Failed -or $summary.uncommitted -or
        (!$summary.TraversalComplete -and (!$limit -or $summary.Queued -ne $limit)))) { throw '单件失败未按预期继续。' }
    $expected = $summary.Completed
}
if ($summary.terminationCode -eq 'non_level_15_stop') {
    $mode = 'level'
    $prefix = 0
    while ($prefix -lt $included.Count -and $reference[$included[$prefix]].等级 -eq 15) { $prefix++ }
    $expected = $prefix - $summary.Failed
    if (!$onlyLevel -or $prefix -eq $included.Count -or $summary.StopAfterIndex -ne $prefix+1 -or
        $summary.Queued -lt $prefix+1 -or ($exceptional -and !$summary.Failed) -or
        !(Test-Path -LiteralPath (Join-Path $dir ('{0:0000}.non15.txt' -f ($prefix+1))))) {
        throw '等级停止位置不符。'
    }
    $physical = $included[$prefix]
    $stop = $reference[$physical]
    $proofLines = @($lines -match 'LEVEL_STOP_CONFIRMED:')
    $suffix = ''
    if ($version.LevelPosition) {
        $suffix = ", logicalRow=$([Math]::Floor($physical / 9)+1), column=$($physical % 9 + 1), kind=(ChangedText|SingleDisc|IdenticalNeighborRoundTrip)"
    }
    if ($proofLines.Count -ne 1 -or $proofLines[0] -notmatch "index=$($prefix+1), level=$($stop.等级), max=$($stop.最大等级)$suffix$") {
        throw '停止等级与对照记录不一致。'
    }
} elseif ($exceptional) {
    if ($lines -match ' LEVEL_STOP_CONFIRMED:') { throw '非预期的等级停止。' }
} elseif ($summary.terminationCode -eq 'item_limit_reached') {
    $mode = 'limit'
    $expected = $limit
    if ($limit -le 0 -or $limit -gt $included.Count) { throw '上限与对照仓库不符。' }
} elseif ($summary.terminationCode -notin '','scan_complete' -or !$summary.TraversalComplete -or
    ($limit -gt 0 -and $limit -le $expected)) { throw '未确认全仓末尾或超过指定上限。' }

$coverage = $summary.PSObject.Properties['InventoryComplete']
$shouldAuthorize = $mode -eq 'full' -and !$version.GridTrial
if (($version.Coverage -and !$coverage) -or ($coverage -and
    ($coverage.Value -isnot [bool] -or $coverage.Value -ne $shouldAuthorize -or !$version.Coverage)) -or
    $summary.status -cne $contract[1] -or $summary.items -ne $expected -or
    (!$exceptional -and $summary.partial -ne ($mode -eq 'level')) -or
    ($summary.TraversalComplete -and ($summary.confirmedCount -ne $total -or $summary.Visited -ne $total -or
        $summary.Queued -ne $included.Count)) -or ($limit -and $summary.Queued -gt $limit) -or
    (!$exceptional -and $mode -ne 'level' -and ($summary.Queued -ne $expected -or $summary.uncommitted))) {
    throw '仓库完整性或摘要数量不一致。'
}
$cli = Get-Content -LiteralPath "$dir/scan-once-result.json" -Raw | ConvertFrom-Json
Assert-RcTerminal $summary $cli $lines
$queue = Get-RcQueue $reference $rarities.Split(',') $lines $summary $dir
if ($exceptional) { Assert-RcRetainedEvidence $lines $bench $version $summary }
$closed = $summary.TraversalComplete
$partialStop = $mode -in 'level','Cancelled','Interrupted'
if (!$partialStop -and $summary.Visited -ne $summary.Queued+$summary.Filtered) { throw '访问位置与入队数不符。' }
if ($version.Stamp -ceq '2.0.2-c4-grid-observe') {
    Assert-RcNavigationObservation $exitRecord.observation $version.Stamp $dir $lines $summary $total
}

# Each confirmed viewport must follow the last released step. Track retries
# in log order so a previous successful check cannot mask a later conflict.
if ($version.Viewport) {
    $top = 1
    $entered = $complete = $atLimit = $false
    $conflict = $null
    $wheel = 'idle'
    $endPhase = 'scanning'
    $needsProbe = $false
    $produced = 0
    $tailSeen = $false
    $physicalCount = 0
    $advance = 0
    $gridPairs = Get-RcGridPairs $version $exitRecord $lines ($closed -and $total -eq 0)
    if ($version.Grid -and !$exceptional -and $mode -eq 'limit' -and $rarities -ceq 'S,A,B' -and
        $total -gt 45 -and $limit -in 27,36,37 -and
        @($lines -cmatch ' ROW_SCROLL_START:').Count -ne [math]::Ceiling(($limit-27)/9)) {
        throw '限量任务滚动次数不符。'
    }
    $gridRows = 0
    $gridSample = 0
    $endReturn = $null
    $previousGrid = ''
    foreach ($line in ($lines -match ' (GRID_DECISION:|GRID_END_RETURN:|INVENTORY_END_OBSERVED:|ITEM_FILTERED:|VIEWPORT_|WHEEL_ANCHOR_BOTTOM_CONFIRMED:|WHEEL_ANCHOR_DECISION:|ROW_SCROLL_DONE:|OVERLAP_SCROLL_TWO_ROW_COVERAGE_ACCEPTED:|OVERLAP_SCROLL_ACCEPTED:|CELL_TIMING:|FIRST_PAIR_COMMIT:|ROW_SCROLL_START:|ROW_SCROLL_TICK:|CELL_MOVE:|CELL_CLICK:)')) {
        if ($complete) { throw '视口验证不完整。' }
        if ($line -match ' GRID_DECISION:') {
            if (!$version.Grid -or $wheel -ne 'moved' -or $gridRows -or
                $line -notmatch "GRID_DECISION: top=$top, sample=([1-9][0-9]*), action=(\w+), candidate=(\w+),") {
                throw '网格裁决顺序不符。'
            }
            if ([int]$Matches[1] -ne ++$gridSample) { throw '网格样本序号异常。' }
            if ($Matches[2] -eq 'Commit') {
                if (($Matches[3] -ne 'OneRow' -and !($gridPairs -and $Matches[3] -eq 'TwoRows')) -or
                    $previousGrid -ne $Matches[3]) { throw '缺少连续确认。' }
                $gridRows = if ($Matches[3] -eq 'OneRow') { 1 } else { 2 }
            }
            $previousGrid = if ($Matches[2] -eq 'Observe') { $Matches[3] } else { '' }
        } elseif ($line -match ' GRID_END_RETURN:') {
            if (!$version.Grid -or $endPhase -ne 'stopped' -or $null -ne $endReturn -or
                $line -cnotmatch " GRID_END_RETURN: top=$top, observed=(True|False), gridMatches=([0-9]+)$") {
                throw '末尾回弹证明重复、乱序或位置不符。'
            }
            $endReturn = [pscustomobject]@{ Observed=$Matches[1] -ceq 'True'; GridMatches=[int]$Matches[2] }
        } elseif ($line -match ' INVENTORY_END_OBSERVED:') {
            if ($tailSeen -or ($total -gt 36 -and $endPhase -ne 'counted') -or
                $line -notmatch 'totalRows=(\d+), lastRowColumns=(\d+), count=(\d+)(,|$)' -or
                [int]$Matches[1] -ne [math]::Ceiling($total/9) -or [int]$Matches[2] -ne (($total-1)%9+1) -or
                [int]$Matches[3] -ne $total) { throw '视口验证不完整。' }
            if ($version.Grid -and $total -gt 36) {
                # A full last row has no empty cell to distinguish it from a swallowed wheel.
                if ($total % 9 -eq 0) {
                    if (!$endReturn -or !$endReturn.Observed -or $top -ne $total/9 - 3) {
                        throw '满尾行缺少当前位置的回弹证明。'
                    }
                    $header = $summary.PSObject.Properties['initialCount']
                    if (!$version.GridTrial -and $header -and $null -ne $header.Value -and
                        ($header.Value -isnot [long] -or $header.Value -gt $total)) { throw '满尾行与初始仓库数量冲突。' }
                }
                if (!$version.GridTrial -and (!$endReturn -or $endReturn.GridMatches -lt 2)) {
                    throw '末尾网格位置未连续确认。'
                }
            }
            $tailSeen = $true
        } elseif ($line -match ' VIEWPORT_CONFLICT: phase=(\w+), top=(\d+),') {
            $key = "$($Matches[1])/$($Matches[2])"
            if ($conflict -and $conflict -ne $key) { throw '视口验证不完整。' }
            $conflict = $key
        } elseif ($line -match ' VIEWPORT_CONFIRMED: phase=(\w+), top=(\d+),') {
            $phase = $Matches[1]
            if ([int]$Matches[2] -ne $top) { throw '视口顺序异常。' }
            if ($conflict -and $conflict -ne "$phase/$top") { throw '视口验证不完整。' }
            $conflict = $null
            switch ($phase) {
                'entry' {
                    if ($wheel -ne 'idle') { throw '视口顺序异常。' }
                    $entered = $true
                    if ($endPhase -eq 'counted') {
                        if (!$tailSeen) { throw '视口验证不完整。' }
                        $endPhase = 'last-row'
                    }
                }
                'bottom' {
                    if ($endPhase -ne 'stopped') { throw '视口验证不完整。' }
                    $endPhase = 'confirmed'
                }
                'tail' {
                    if ($endPhase -notin 'confirmed','counted') { throw '视口验证不完整。' }
                    $endPhase = 'counted'
                }
                'complete' {
                    if (!$entered -or !$closed -or !$tailSeen -or $physicalCount -ne $total -or ($total -gt 36 -and $endPhase -ne 'last-row')) { throw '视口验证不完整。' }
                    $complete = $true
                }
            }
        } elseif ($line -match ' WHEEL_ANCHOR_BOTTOM_CONFIRMED: fromTop=(\d+),') {
            if ([int]$Matches[1] -ne $top -or $wheel -ne 'moved') { throw '视口顺序异常。' }
            $endReturn = $null
            $wheel = 'idle'
            $entered = $false
            $endPhase = 'stopped'
        } elseif ($line -match ' VIEWPORT_RESAMPLE:') {
            if ($line -notmatch 'phase=(quality|panel),') { $needsProbe = $true }
        } elseif ($line -match ' WHEEL_ANCHOR_DECISION:') {
            if ($wheel -ne 'moved' -or $line -notmatch "fromTop=$top, mode=Verify, rowsAdvanced=([12]), source=(anchor|fallback),") {
                throw '滚动决策缺失或乱序。'
            }
            $advance = [int]$Matches[1]
            if ($version.Grid -and ($gridRows -ne $advance -or $Matches[2] -ne 'anchor')) { throw '网格位移与实际推进不符。' }
            if (($Matches[2] -eq 'fallback' -and $line -notmatch 'reason=verified_overlap_one_row') -or
                ($advance -eq 2 -and $line -notmatch 'reason=verified_two_row_recovery')) { throw '无效的滚动恢复。' }
            $wheel = 'decided'
        } elseif ($line -match ' ROW_SCROLL_DONE:') {
            if ($wheel -ne 'decided' -or $line -notmatch "fromTop=$top, .*rowsAdvanced=$advance,") { throw '滚动决策缺失或乱序。' }
            $wheel = if ($advance -eq 2) { 'needCoverage' } else { 'done' }
        } elseif ($line -match ' OVERLAP_SCROLL_TWO_ROW_COVERAGE_ACCEPTED:') {
            if ($wheel -ne 'needCoverage' -or $line -notmatch "fromTop=$top, .*coveredThrough=$($top+2)\b") { throw '两行恢复缺少覆盖依据。' }
            $wheel = 'done'
        } elseif ($line -match ' OVERLAP_SCROLL_ACCEPTED: .*fromTop=(\d+), toTop=(\d+), rowsAdvanced=(\d+),') {
            if ($wheel -ne 'done' -or !$entered -or [int]$Matches[1] -ne $top -or [int]$Matches[3] -ne $advance -or
                [int]$Matches[2] -ne $top + [int]$Matches[3]) { throw '视口顺序异常。' }
            $top = [int]$Matches[2]
            $wheel = 'idle'
            $entered = $false
        } elseif ($line -match ' ROW_SCROLL_(START|TICK):') {
            if ($atLimit) { throw '达到限量后仍有滚动。' }
            if (!$entered -or $conflict -or $needsProbe) { throw '视口验证不完整。' }
            if ($Matches[1] -eq 'START') {
                if ($wheel -ne 'idle') { throw '视口顺序异常。' }
                $previousGrid = ''
                $endReturn = $null
                $gridRows = 0
                $gridSample = 0
                $wheel = 'started'
            } else {
                if ($wheel -notin 'started','moved') { throw '视口顺序异常。' }
                $wheel = 'moved'
            }
        } elseif ($line -match ' CELL_(MOVE|CLICK):') {
            if ($atLimit) { throw '达到限量后仍有输入。' }
            if (!$entered) { throw '视口验证不完整。' }
            if ($Matches[1] -eq 'MOVE') { $needsProbe = $false }
        } elseif ($line -match ' (CELL_TIMING|FIRST_PAIR_COMMIT|ITEM_FILTERED):') {
            if (!$entered -or $conflict -or $needsProbe) { throw '视口验证不完整。' }
            if ($atLimit -or $wheel -ne 'idle') { throw '采集时序异常。' }
            $count = 1
            if ($line -match ' ITEM_FILTERED: logicalRow=(\d+), column=([1-9]),') {
                $row = [int]$Matches[1]; $col = [int]$Matches[2]
            } elseif ($line -match ' CELL_TIMING: index=(\d+), .*logicalRow=(\d+), visualRow=(\d+), col=([1-9])/') {
                if ([int]$Matches[1] -ne ++$produced) { throw '采集序号异常。' }
                $row = [int]$Matches[2]; $col = [int]$Matches[4]
                if ([int]$Matches[3] -ne $row-$top+1) { throw '采集行列异常。' }
            } elseif ($line -match ' FIRST_PAIR_COMMIT: .*logicalRow=(\d+), visualRow=(\d+), firstCol=(\d+), secondCol=(\d+), committed=([12]), queued=(\d+),') {
                $row = [int]$Matches[1]; $col = [int]$Matches[3]; $count = [int]$Matches[5]
                if ($produced -or [int]$Matches[2] -ne $row-$top+1 -or [int]$Matches[4] -ne $col+1 -or
                    $col -notin 1..8 -or [int]$Matches[6] -ne $count -or ($count -eq 1 -and $limit -ne 1)) {
                    throw '首对提交异常。'
                }
                $produced = $count
            } else { throw '采集记录格式异常。' }
            if ($row -lt $top -or $row -gt $top+3 -or ($row -eq $top+3 -and !$tailSeen) -or
                ($row-1)*9+$col -ne $physicalCount+1) { throw '采集行列异常。' }
            $physicalCount += $count
            if ($mode -eq 'limit' -and $produced -eq $limit) { $atLimit = $true }
        }
    }
    if ($produced -gt $summary.Queued -or $produced -lt $summary.Completed+$summary.Failed -or
        (!$partialStop -and $produced -ne $summary.Queued)) { throw '缺少采集计时或首对提交记录。' }
    if ((!$partialStop -and ($conflict -or $needsProbe -or ($summary.Visited -gt 0 -and (!$entered -or $wheel -ne 'idle')))) -or
        ($mode -eq 'limit' -and !$atLimit) -or ($closed -and (!$tailSeen -or ($total -gt 0 -and !$complete))) -or
        ($closed -and $total -gt 36 -and $top -ne [Math]::Ceiling($total / 9) - 3)) {
        throw '视口验证不完整。'
    }
}

# Check the complete exported prefix even when the original binary predates RC3.1.
$positions = @($lines -match ' ITEM_POSITION_VERIFIED:')
$targets = @($lines -match ' ITEM_TARGET_VERIFICATION:')
if ($positions.Count -ne $expected -or $targets.Count -ne $expected) { throw '缺少逐件验证记录。' }
$commits = @()
for ($n=1; $n -le $expected+$summary.Failed; $n++) {
    if ($queue.Skipped.ContainsKey($n)) { continue }
    $i = $commits.Count
    $commits += $n
    $slot = $queue.Slots[$n-1]
    $row = [int][math]::Floor($slot / 9) + 1
    $col = $slot % 9 + 1
    if ($targets[$i] -notmatch "index=$n, kind=(ChangedText|IdenticalNeighborRoundTrip|SingleDisc)$") {
        throw "第 $n 件缺少有效选中证据。"
    }
    $kind = $Matches[1]
    if ($positions[$i] -notmatch "index=$n, logicalRow=$row, column=$col, kind=$kind$") {
        throw "第 $n 件原始位置或选中证据不一致。"
    }
}
if ($commits.Count -ne $expected) { throw '成功序号与失败缺口不一致。' }
foreach ($line in ($lines -match 'PANEL_DETAIL_CHECK: .*accepted=True')) {
    if ($line -notmatch 'onTarget=True,' -or $line -notmatch 'changedFields=[1-9]\d*,') {
        throw '局部文字复核证据不完整。'
    }
}
$file = if ($summary.partial) { 'export.partial.json' } else { 'export.json' }
if ($summary.exportFile -ne $file) { throw '终止类型与实际导出不符。' }
$other = if ($summary.partial) { 'export.json' } else { 'export.partial.json' }
if (Test-Path -LiteralPath "$dir/$other") { throw '存在冲突的两个导出文件。' }
$export = Join-Path $dir $file
$items = Get-Content -LiteralPath $export -Raw | ConvertFrom-Json -NoEnumerate
if ($items -isnot [array] -or $items.Count -ne $expected -or $summary.Completed -ne $expected) {
    throw "导出数量不符，预计 $expected 件。"
}
for ($i = 0; $i -lt $expected; $i++) {
    $n = $commits[$i]
    $original = $reference[$queue.Slots[$n-1]].PSObject.Copy()
    $original.序号 = $n
    if ($onlyLevel -and $original.等级 -ne 15) { throw '满级扫描包含非满级物品。' }
    if ($items[$i].序号 -ne $n -or ($items[$i] | ConvertTo-Json -Compress -Depth 16) -cne
        ($original | ConvertTo-Json -Compress -Depth 16)) { throw "第 $($i + 1) 件与对照数据不符。" }
}

# Never run recovery in the original directory. Keep independent evidence, also on failure.
$proof = New-Item -ItemType Directory -Path (Join-Path $root ("verify-" + [guid]::NewGuid().ToString('N')))
$bench | Set-Content -LiteralPath (Join-Path $proof.FullName 'benchmark.log')
if ($expected -eq 0) {
    foreach ($name in 'checkpoint.partial.json','verified-items.jsonl') {
        if (Test-Path -LiteralPath (Join-Path $dir $name)) { throw '零提交存在恢复记录。' }
    }
} else {
    $hash = (Get-FileHash -LiteralPath $export).Hash
    $snapshot = 'checkpoint.partial.json'
    $journal = 'verified-items.jsonl'
    if ((Get-FileHash -LiteralPath (Join-Path $dir $snapshot)).Hash -ne $hash) { throw '快照与导出不一致。' }
    $records = @(Get-Content -LiteralPath (Join-Path $dir $journal))
    if ($records.Count -ne $expected) { throw '逐件日志记录数不符。' }
    foreach ($source in $journal,$snapshot,'combined') {
        $testDir = (New-Item -ItemType Directory -Path (Join-Path $proof.FullName $source)).FullName
        foreach ($name in $journal,$snapshot) {
            if ($source -eq 'combined' -or $source -eq $name) {
                Copy-Item -LiteralPath (Join-Path $dir $name) -Destination $testDir
            }
        }
        $recovery = & dotnet $binary --recover-scan $testDir
        if ($LASTEXITCODE -ne 0) { throw "恢复失败 $source" }
        $recovery | Set-Content -LiteralPath (Join-Path $testDir 'recovery.log')
        if ((Get-FileHash -LiteralPath (Join-Path $testDir 'export.recovered.partial.json')).Hash -ne $hash) {
            throw "恢复内容与导出不一致 $source"
        }
    }
}
[pscustomobject]@{
    Run = Split-Path $root -Leaf
    Mode = $mode
    Scenario = $Scenario
    Version = $version.Stamp
    TaskComplete = $summary.TaskComplete
    InventoryComplete = if ($coverage) { $coverage.Value }
    Filtered = $summary.Filtered
    Failed = $summary.Failed
    Backend = $measurement.Backend
    TimingEligible = $measurement.Eligible
    TimingExclusions = $measurement.Reasons
    LogMilliseconds = $measurement.LogMilliseconds
    Verified = $expected
    DurationSeconds = $measurement.Seconds
    Proof = $proof.Name
}
