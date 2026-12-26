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
    [pscustomobject]@{ Stamp=$stamp; Coverage=$level -ge 4; Returns=$level -ge 5; LevelPosition=$level -ge 6; Viewport=$level -ge 7; VerifiedTwoRow=$level -ge 8; EarlyPanel=$level -ge 9 }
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
