# Shared offline checks. No game window, scan command or edits to the source scans.
function Get-RcEvidenceVersion([string[]]$Lines) {
    $events = @($Lines -cmatch ' SCAN_PROCESS:')
    $tokens = [regex]::Matches(($events -join ' '), '\bcandidate=([^\s,]*)')
    if ($events.Count -ne 1 -or $tokens.Count -ne 1) { throw '候选版本缺失或重复。' }
    $stamp = $tokens[0].Groups[1].Value
    $rules = Get-Content (Join-Path $PSScriptRoot 'rc-evidence-versions.json') -Raw | ConvertFrom-Json
    $names = @('legacy','coverage','positions','details','inventory','returns','levelPosition','viewport','verifiedTwoRow','earlyPanel')
    $level = -1
    for ($i = 0; $i -lt $names.Count; $i++) {
        if ($stamp -cmatch ('\A(?:' + $rules.($names[$i]) + ')\z')) { $level = $i; break }
    }
    if ($level -lt 0) { throw '无法识别候选版本。' }
    [pscustomobject]@{
        Stamp=$stamp; Coverage=$level -ge 4; Returns=$level -ge 5; LevelPosition=$level -ge 6
        Viewport=$level -ge 7; VerifiedTwoRow=$level -ge 8; EarlyPanel=$level -ge 9
        Grid=$stamp -cin '2.0.2','2.0.2-grid-trial'
        GridTrial=$stamp -ceq '2.0.2-grid-trial'
    }
}

# Historical exit.json pins only the DLL hash. Bind the event to the actual
# UTF-16 literal written by ScanController, not the benchmark's version patterns.
function Get-RcProducerStamp([string]$Path) {
    $stream = [IO.File]::OpenRead((Resolve-Path -LiteralPath $Path).Path)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $md = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $handle = [Reflection.Metadata.Ecma335.MetadataTokens]::UserStringHandle(1)
            $labels = while (!$handle.IsNil) {
                $value = $md.GetUserString($handle)
                if ($value -cmatch '^, candidate=(\S+)$') { $Matches[1] }
                $handle = [Reflection.Metadata.Ecma335.MetadataReaderExtensions]::GetNextHandle($md,$handle)
            }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
    if (@($labels).Count -ne 1) { throw '候选 DLL 版本标识不可确认。' }
    return $labels
}

function Get-RcGridPairs($Version, $ExitRecord, [string[]]$Lines, [bool]$EmptyInventory) {
    $modes = @($Lines -match ' GRID_MODE:')
    if (!$Version.Grid -or $EmptyInventory) {
        # Empty inventories finish before the overlap traversal is started.
        if ($modes.Count) { throw '当前路线不应出现网格模式。' }
        return $false
    }
    $setting = $ExitRecord.PSObject.Properties['gridPairs']
    if (!$setting -or $setting.Value -isnot [bool] -or (!$Version.GridTrial -and !$setting.Value) -or
        $modes.Count -ne 1 -or $modes[0] -cnotmatch " GRID_MODE: pairs=$($setting.Value)$") {
        throw '网格模式缺失、重复或双行启用状态不符。'
    }
    return $setting.Value
}

function Assert-RcNavigationObservation([string]$Mode, [string]$Stamp, [string]$Dir, [string[]]$Lines, $Summary, [int]$Total) {
    $file = Join-Path $Dir 'navigation-202-shadow.json'
    $alignment = Join-Path $Dir 'navigation-202.alignment.json'
    if ($Mode -ceq 'off') {
        if ((Test-Path $file) -or (Test-Path $alignment)) { throw '关闭观察时仍产生报告。' }
        return
    }
    $report = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
    if ($Mode -cnotin 'legacy','shadow' -or $report.mode -cne $Mode -or $report.buildStamp -cne $Stamp -or
        $report.status -cne $Summary.status -or $report.complete -isnot [bool] -or $report.scrolls -isnot [array] -or
        $report.byteLimit -isnot [long] -or $report.byteLimit -le 0 -or $report.peakBytes -isnot [long] -or
        $report.peakBytes -lt 0 -or $report.peakBytes -gt $report.byteLimit) { throw '观察报告标识错误或有观测丢失。' }
    foreach ($key in 'errors','droppedMeasurements','droppedScrolls','droppedSamples') {
        if ($report.$key -isnot [long] -or $report.$key -ne 0) { throw '观察报告标识错误或有观测丢失。' }
    }
    $commits = @($Lines -cmatch ' OVERLAP_SCROLL_ACCEPTED:')
    $starts = @($Lines -cmatch ' ROW_SCROLL_START:')
    if ($starts.Count -ne $report.scrolls.Count) { throw '滚动起点与报告条数不符。' }
    # C4 sets complete=false for an empty trace. The queue limit counts matches,
    # while a filtered scan can visit many more slots. A short page can use row 4.
    if (!$report.scrolls.Count) {
        if (($Summary.Visited -gt 27 -and $Total -gt 36) -or $report.complete -or
            $null -ne $report.firstFork -or $report.comparisons -isnot [pscustomobject] -or
            @($report.comparisons.PSObject.Properties).Count -or $report.peakBytes -ne 0 -or
            $report.copyMs -ne 0 -or $report.workerMs -ne 0 -or
            $report.elapsedMs -isnot [long] -or $report.elapsedMs -lt $Summary.elapsedMs -or
            $report.maxPending -isnot [long] -or $report.maxPending -le 0 -or
            $report.sampleLimit -isnot [long] -or $report.sampleLimit -le 0 -or
            ($report.resolveMs -isnot [long] -and $report.resolveMs -isnot [double]) -or $report.resolveMs -lt 0 -or
            $Lines -match ' (ROW_SCROLL_|OVERLAP_SCROLL_|WHEEL_ANCHOR_|VIEWPORT_WAIT_ALIGNMENT:|VIEWPORT_ALIGNED:)' -or
            (Test-Path -LiteralPath $alignment)) { throw '零滚动报告与访问范围或滚动证据不符。' }
    } elseif (!$report.complete -or ($Summary.terminationCode -ceq 'item_limit_reached' -and $Summary.Visited -le 27)) {
        throw '滚动范围异常或报告不完整。'
    }
    $k = 0
    $fork = $null
    $ordinal = 0
    foreach ($s in $report.scrolls) {
        $ordinal++
        if ($s.Ordinal -ne $ordinal -or !$s.Valid -or !$s.Completed -or $s.DroppedSamples -or
            $starts[$ordinal-1] -cnotmatch "fromTop=$($s.FromTop), toTop=$($s.FromTop+$s.RequestedRows)," -or
            ($Mode -ceq 'legacy' -and $s.Comparison -cne 'legacy_only') -or
            ($Mode -ceq 'shadow' -and $s.Comparison -ceq 'legacy_only') -or
            (($null -ne $fork) -ne ($s.Comparison -ceq 'after_fork'))) { throw "滚动 $ordinal 无法配对。" }
        if ($Mode -ceq 'legacy' -or $null -ne $fork) {
            if (@($s.Samples | Where-Object { $null -ne $_.Shadow }).Count) { throw '分叉后或旧模式中仍有新判断。' }
        } elseif ($s.Comparison -ceq 'both_accepted') {
            $idx = $s.DecisionIndex
            if ($idx -isnot [long] -or $idx -lt 1 -or $idx -ne $s.Samples.Count-1 -or $s.ForkReason -or
                $s.ActualRows -notin 1,2 -or $s.ActualTop -ne $s.FromTop+$s.ActualRows -or
                $s.FirstPendingRow -le $s.ActualTop) { throw '错误的通过位置。' }
            $samples = @($s.Samples | Where-Object Phase -eq Release | Select-Object -Last 2)
            if ($samples.Count -ne 2 -or $samples[0].Shadow.Action -cne 'Observe' -or
                $samples[1].Shadow.Action -cne 'Commit' -or $samples[1].Shadow.Rows -ne $s.ActualRows -or
                $samples[1].TimeMs -le $samples[0].TimeMs -or
                ($samples[1].FrameSequence -ne 0 -and $samples[1].FrameSequence -le $samples[0].FrameSequence)) {
                throw '缺少两次独立的位置确认。'
            }
            foreach ($sample in $samples) {
                if (!$sample.Fresh -or !$sample.Stable -or $sample.Generation -ne $s.Generation -or
                    $sample.AnchorColumn -ne $s.BeforeColumn -or $sample.AnchorRow -ne $s.BeforeRow-$s.ActualRows -or
                    $sample.Shadow.Candidate -cne @('','OneRow','TwoRows')[$s.ActualRows]) { throw '网格与选中位置不符。' }
            }
        } elseif (!$s.ForkReason) { throw '分歧缺少原因。' }
        if ($s.ForkReason) { $fork = $ordinal }
        if ($s.LegacyOutcome -ceq 'committed') {
            if ($k -ge $commits.Count -or $commits[$k] -cnotmatch "fromTop=$($s.FromTop), toTop=$($s.ActualTop), rowsAdvanced=$($s.ActualRows)," -or
                !@($s.Inputs | Where-Object Sent).Count) { throw "滚动 $ordinal 与实际提交不符。" }
            $k++
        }
    }
    if ($k -ne $commits.Count -or $fork -ne $report.firstFork) { throw '提交总数或首处分歧不符。' }
    if (Test-Path $alignment) {
        $a = Get-Content -LiteralPath $alignment -Raw | ConvertFrom-Json
        if ($a.Candidate -cne $Stamp -or !$a.Complete -or $a.Dropped -ne 0) { throw '对齐报告不完整。' }
    } elseif ($Lines -match ' VIEWPORT_WAIT_ALIGNMENT:') { throw '缺少对齐报告。' }
}

function Get-RcMeasurement([string[]]$Lines, $Summary, [string]$Requested, [bool]$Normal) {
    # This checks eligibility for timing only. Matching inventory, load and starting point
    # must still be established between runs.
    $reasons = [Collections.Generic.List[string]]::new()
    if (!$Normal) { $reasons.Add('nonstandard_task') }
    if (@($Lines -cmatch 'Start scan\..*\bFastModeActive=True,').Count -ne 1 -or
        $Lines -match 'Fast mode disabled\.') { $reasons.Add('fast_mode_unconfirmed') }
    $active = @($Lines -match 'Window client=.*captureModeActive=')
    $backend = 'unknown'
    if ($active.Count -eq 1 -and $active[0] -match 'captureModeActive=(dxgi|gdi)\b') {
        $backend = $Matches[1].ToLowerInvariant()
    }
    if ($Lines -match 'Capture backend fallback') {
        $backend = 'fallback'
        $reasons.Add('backend_fallback')
    } elseif ($backend -ne $Requested -or
        !($Lines -match "Capture backend active: $Requested\b") -or
        $Lines -match "Capture backend active: (?!$Requested\b)" -or
        $Lines -match "CAPTURE_DXGI_STATS: active=(?!$Requested\b)") {
        $reasons.Add('backend_unconfirmed')
    }
    $stats = @($Lines -match ' CAPTURE_DXGI_STATS:')
    if ($Requested -eq 'dxgi' -and ($stats.Count -ne 1 -or $stats[0] -notmatch ' CAPTURE_DXGI_STATS: active=dxgi,')) {
        $reasons.Add('backend_end_unconfirmed')
    }
    $first = @($Lines -match ' SCAN_PROCESS:')
    $last = @($Lines -match ' SCAN_TERMINAL:')
    $ms = $null
    if ($first.Count -eq 1 -and $last.Count -eq 1) {
        $fmt = 'yyyy-MM-dd HH:mm:ss.fff'
        $stamps = foreach ($line in $first[0],$last[0]) {
            $stamp = [datetime]::MinValue
            if ($line -match '^\[([^\]]+)\]' -and [datetime]::TryParseExact(
                $Matches[1], $fmt, [cultureinfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$stamp)) { $stamp }
        }
        if (@($stamps).Count -eq 2) { $ms = ($stamps[1] - $stamps[0]).TotalMilliseconds }
    }
    # The session stopwatch also includes opening the log, unlike the timestamp interval.
    if ($null -eq $ms -or $ms -le 0 -or $Summary.elapsedMs -isnot [long] -or $Summary.elapsedMs -le 0 -or
        [math]::Abs($Summary.elapsedMs - $ms) -gt [math]::Max(250.0, $ms * 0.01)) {
        $reasons.Add('duration_inconsistent')
    }
    [pscustomobject]@{
        Backend = $backend
        Eligible = $reasons.Count -eq 0
        Reasons = $reasons.ToArray()
        LogMilliseconds = $ms
        Seconds = if (!$reasons.Count) { [math]::Round($Summary.elapsedMs / 1000,3) }
    }
}

function Assert-RcTerminal($Summary, $Cli, [string[]]$Lines) {
    foreach ($key in 'items','Visited','Queued','Completed','Failed','Filtered','Missing','uncommitted','StopAfterIndex') {
        if ($Summary.$key -isnot [long] -or $Summary.$key -lt 0) { throw "摘要计数无效 $key" }
    }
    foreach ($key in 'TaskComplete','TraversalComplete','partial') {
        if ($Summary.$key -isnot [bool]) { throw "摘要状态无效 $key" }
    }
    foreach ($key in 'items','Visited','Queued','Completed','Failed','TaskComplete','TraversalComplete','partial','status','terminationCode') {
        if (!$Summary.$key.Equals($Cli.$key)) { throw "命令行结果与摘要不一致 $key" }
    }
    $s = $Summary
    if (!$s.TaskComplete.Equals($Cli.Success) -or [IO.Path]::GetFileName($Cli.ExportFile) -cne $s.exportFile -or
        $s.items -ne $s.Completed -or $s.Queued -ne $s.Completed+$s.Failed+$s.Missing+$s.uncommitted -or
        $s.Visited -lt $s.Queued+$s.Filtered) { throw '结果数量或文件不一致。' }
    $end = @($Lines -cmatch ' SCAN_TERMINAL:')
    $expected = "visited=$($s.Visited), queued=$($s.Queued), completed=$($s.Completed), failed=$($s.Failed), partial=$($s.partial), terminationCode=$($s.terminationCode), exportFile=$($s.exportFile)"
    if ($end.Count -ne 1 -or !$end[0].EndsWith(" SCAN_TERMINAL: $expected",[StringComparison]::Ordinal)) {
        throw '扫描摘要与终止日志不一致。'
    }
}

# Map physical slots to queue indices before considering OCR. Filtered slots do
# not consume indices. A failed OCR does, and must leave its original gap.
function Get-RcQueue([array]$Reference, [string[]]$Rarities, [string[]]$Lines, $Summary, [string]$Dir) {
    $slots = [Collections.Generic.List[int]]::new()
    $filters = @($Lines -cmatch ' ITEM_FILTERED:')
    $filtered = 0
    if ($Summary.Visited -gt $Reference.Count) { throw '访问数超过参照库存。' }
    # Visited can include the last slot before its quality decision or enqueue.
    $decided = $Summary.Queued + $Summary.Filtered
    if ($Summary.Visited -gt $decided+1) { throw '在途位置超过一格。' }
    if ($Summary.Visited -gt $decided) {
        $row = 1+[math]::Floor($decided/9)
        $col = 1+$decided%9
        $moves = @($Lines -match ' CELL_MOVE:')
        if (!$moves.Count -or $moves[-1] -notmatch "logicalRow=$row, .*col=$col/") { throw '缺少在途末格依据。' }
    }
    for ($i=0; $i -lt $decided; $i++) {
        $disc = $Reference[$i]
        $row = 1+[math]::Floor($i/9)
        $col = 1+$i%9
        if ($disc.品质 -cin $Rarities) { $slots.Add($i); continue }
        if ($filtered -ge $filters.Count -or
            !$filters[$filtered].EndsWith(" ITEM_FILTERED: logicalRow=$row, column=$col, rarity=$($disc.品质)")) {
            throw '过滤记录与对照位置或品质不一致。'
        }
        $filtered++
    }
    if ($filtered -ne $Summary.Filtered -or $filtered -ne $filters.Count -or $slots.Count -lt $Summary.Queued) {
        throw '过滤计数不一致。'
    }
    $skipped = @{}
    foreach ($line in ($Lines -cmatch ' OCR_ITEM_SKIPPED:')) {
        if ($line -cnotmatch ' OCR_ITEM_SKIPPED: index=(\d+), logicalRow=(\d+), column=([1-9]), kind=(ChangedText|IdenticalNeighborRoundTrip|SingleDisc)$') {
            throw '失败件缺少位置依据。'
        }
        $n = [int]$Matches[1]
        if ($n -lt 1 -or $n -gt $Summary.Queued -or $skipped.ContainsKey($n) -or
            $slots[$n-1] -ne (([int]$Matches[2]-1)*9+[int]$Matches[3]-1)) { throw '失败件原始位置或序号错误。' }
        $id = $n.ToString('0000')
        $diagnosis = Get-Content -LiteralPath "$Dir/failed-items/$id.json" -Raw | ConvertFrom-Json
        if ($diagnosis.Index -ne $n -or $diagnosis.Position.Row -ne [int]$Matches[2] -or
            $diagnosis.Position.Column -ne [int]$Matches[3] -or $diagnosis.verification -cne $Matches[4] -or
            !(Test-Path -LiteralPath "$Dir/$id.error.txt" -PathType Leaf)) { throw '失败件诊断不一致。' }
        $skipped[$n]=$true
    }
    if ($skipped.Count -ne $Summary.Failed -or $Lines -match ' OCR_RESULT_(MISSING|DUPLICATED):') { throw '识别故障证据不一致。' }
    [pscustomobject]@{ Slots=$slots; Skipped=$skipped }
}

# An expected nonzero scanner exit does not validate the retained prefix.
# Require independent movement/return evidence even when an OCR gap makes
# the benchmark's contiguous-prefix metric inapplicable.
function Assert-RcRetainedEvidence([string[]]$Lines, [string[]]$Bench, $Version, $Summary) {
    foreach ($gate in 'ocr_drain_consistency','slot_safety','no_false_scroll_advance') {
        if (!($Bench -match "^acceptance\.$gate=(pass|skip)$")) { throw "保留结果缺少验收依据 $gate" }
    }
    if ($Summary.terminationCode -in 'scan_navigation_failed','warehouse_context_lost') {
        $drain = @($Lines -match ' OCR_DRAIN_(START|DONE):')
        if ($drain.Count -ne 2 -or $drain[0] -notmatch ' OCR_DRAIN_START: reason=capture_failure,' -or
            $drain[1] -notmatch " OCR_DRAIN_DONE: queued=$($Summary.Queued), completed=$($Summary.Completed), failed=$($Summary.Failed), remaining=0, discarded=0$" -or
            $Summary.uncommitted) { throw '采集异常缺少完整排空记录。' }
    }

    # A blocked final wheel invalidates the benchmark's global position map.
    # Only waive that global verdict if the conflict follows all acquisition.
    $lastAction = @($Lines -match ' (CELL_TIMING|FIRST_PAIR_COMMIT|ITEM_FILTERED|OVERLAP_SCROLL_ACCEPTED|WHEEL_ANCHOR_CONFLICT|ROW_SCROLL_OVERSHOT_BLOCKED):')
    $blocked = $lastAction.Count -and $lastAction[-1] -match ' (WHEEL_ANCHOR_CONFLICT|ROW_SCROLL_OVERSHOT_BLOCKED):'
    if (!$blocked -and !$Summary.Failed -and
        (!($Bench -contains 'acceptance.target_verification_consistency=pass') -or
         !($Bench -contains 'acceptance.no_export_duplicates=pass'))) { throw '已提交前缀的目标验证不完整。' }

    $returned = @{}
    $pair = [Collections.Generic.List[string]]::new()
    $next = 1
    $pending = $false
    $stopSeen = $false
    $events = ' (PANEL_RETURN_CONFIRMED|PAIR_SELECTION_CONFIRMED|PAIR_DETAILS_CONFIRMED|ITEM_TARGET_VERIFICATION|ITEM_POSITION_VERIFIED|LEVEL_STOP_CONFIRMED|OCR_ITEM_SKIPPED):'
    foreach ($line in ($Lines -match $events)) {
        if ($line -match ' PANEL_RETURN_CONFIRMED: logicalRow=(\d+), column=(\d+), generation=\d+,') {
            $returned["$($Matches[1])/$($Matches[2])"]=$true
            continue
        }
        if ($line -match ' PAIR_SELECTION_CONFIRMED:') { $pair.Add($line); continue }
        if ($line -match ' PAIR_DETAILS_CONFIRMED: generation=(\d+), rounds=([23]),') {
            $gen=$Matches[1]; $rounds=[int]$Matches[2]
            if ($pair.Count -ne 2*$rounds) { throw '双件回访记录不完整。' }
            for ($i=0; $i -lt $pair.Count; $i++) {
                if ($pair[$i] -notmatch "column=$($i%2+1), generation=$gen, stableFrames=2$") { throw '双件回访不一致。' }
            }
            $returned['1/1']=$returned['1/2']=$true
            continue
        }
        if ($stopSeen -or $line -notmatch " index=$next,") { throw '识别提交与停止顺序不一致。' }
        if ($line -match ' ITEM_TARGET_VERIFICATION:') {
            if ($pending) { throw '重复提交目标。' }
            $pending=$true
            continue
        }
        if ($pending -ne ($line -match ' ITEM_POSITION_VERIFIED:')) { throw '目标与位置顺序不一致。' }
        $pending=$false
        $stopSeen=$line -match ' LEVEL_STOP_CONFIRMED:'
        if ($Version.Returns -and $line -match 'logicalRow=(\d+), column=(\d+), kind=IdenticalNeighborRoundTrip$') {
            $key="$($Matches[1])/$($Matches[2])"
            if (!$returned.ContainsKey($key)) { throw '缺少邻格回访依据。' }
            $returned.Remove($key)
        }
        $next++
    }
}
