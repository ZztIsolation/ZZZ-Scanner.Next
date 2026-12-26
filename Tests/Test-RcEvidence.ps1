#requires -Version 7.0
# Offline corruption tests. Keep the inputs unmodified and retain the test copies for diagnosis.
param(
    [Parameter(Mandatory)][string] $Candidate,
    [Parameter(Mandatory)][string] $EvidenceDirectory,
    [Parameter(Mandatory)][string] $ReferenceExport,
    [Parameter(Mandatory)][string] $OutputDirectory
)
$ErrorActionPreference = 'Stop'
$verify = Join-Path $PSScriptRoot '../scripts/verify-rc-scan.ps1'
$out = New-Item -ItemType Directory -Path $OutputDirectory
$source = Get-Item -LiteralPath $EvidenceDirectory
$expectFailure = @{
    missingVersion = '候选版本缺失或重复'
    duplicateVersion = '候选版本缺失或重复'
    wrongCoverage = '仓库完整性或摘要数量不一致'
    wrongItems = '仓库完整性或摘要数量不一致'
    emptyJournal = '逐件日志记录数不符'
    malformedJournal = '恢复失败 verified-items.jsonl'
    brokenSnapshot = '快照与导出不一致'
    wrongSummary = '扫描摘要与终止日志不一致'
    wrongLimit = '启动参数与实际扫描场景不一致'
    wrongMask = '启动参数与实际扫描场景不一致'
    wrongCapture = '启动参数与实际扫描场景不一致'
    wrongMode = '启动参数与实际扫描场景不一致'
    wrongPosition = '基准验收未通过|原始位置或选中证据不一致'
    missingProof = '基准验收未通过|缺少逐件验证记录'
    invalidDetail = '基准验收未通过|局部文字复核证据不完整'
    wrongStop = '停止等级与对照记录不一致'
    wrongStopPosition = '基准验收未通过|停止等级与对照记录不一致'
    missingStopPosition = '基准验收未通过|停止等级与对照记录不一致'
}
$tests = [ordered]@{
    valid = {}
    missingVersion = { $log.Value = $log.Value.Replace(' SCAN_PROCESS:', ' LOST:') }
    duplicateVersion = { $log.Value += "`n$(@($log.Value -split "`n" -match ' SCAN_PROCESS:')[0])`n" }
    wrongCoverage = {
        $file = Join-Path $run 'scan-summary.json'
        $summary = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
        $summary | Add-Member -Force -NotePropertyName InventoryComplete -NotePropertyValue ($summary.terminationCode -notin '','scan_complete')
        $summary | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $file
    }
    wrongItems = {
        $file = Join-Path $run 'scan-summary.json'
        $summary = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
        $summary.items++
        $summary | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $file
    }
    emptyJournal = { Set-Content -LiteralPath $journal -Value '' -NoNewline }
    malformedJournal = {
        $rows = Get-Content -LiteralPath $journal
        $rows[0] = 'invalid'
        Set-Content -LiteralPath $journal -Value $rows
    }
    brokenSnapshot = { Set-Content -LiteralPath $snapshot -Value '[]' }
    wrongSummary = {
        $file = Join-Path $run 'scan-summary.json'
        $summary = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
        $summary.Visited++
        $summary | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $file
    }
    wrongLimit = {
        $i = [array]::IndexOf($arguments,'--max-items') + 1
        $arguments[$i] = ([int]$arguments[$i] + 1).ToString()
    }
    wrongMask = {
        if ($meta.arguments -contains '--debug-unknown-count') {
            $meta.arguments = @($meta.arguments | Where-Object { $_ -ne '--debug-unknown-count' })
        } else { $meta.arguments += '--debug-unknown-count' }
    }
    wrongMode = {
        if ($meta.arguments -contains '--include-non15') {
            $meta.arguments = @($meta.arguments | Where-Object { $_ -ne '--include-non15' })
        } else { $meta.arguments += '--include-non15' }
    }
    wrongCapture = {
        $i = [array]::IndexOf($arguments,'--capture-mode') + 1
        $arguments[$i] = if ($arguments[$i] -eq 'gdi') { 'dxgi' } else { 'gdi' }
    }
    missingProof = { $log.Value = $log.Value.Replace('ITEM_TARGET_VERIFICATION:', 'LOST:') }
    wrongPosition = {
        $log.Value = $log.Value.Replace('ITEM_POSITION_VERIFIED: index=8, logicalRow=1, column=8',
            'ITEM_POSITION_VERIFIED: index=8, logicalRow=1, column=7')
    }
    invalidDetail = { $log.Value += "[2026-12-22T00:00:04Z] EVENT #999999 PANEL_DETAIL_CHECK: changedFields=1, distance=6, fields=12, onTarget=False, accepted=True" }
}
$original = (Get-ChildItem -LiteralPath (Join-Path $source.FullName 'scans') -Directory | Select-Object -First 1).FullName
if ((Get-Content -LiteralPath (Join-Path $original 'scan-summary.json') -Raw | ConvertFrom-Json).Completed -lt 8) {
    throw '反例测试需要至少 8 件已导出物品。'
}
if (Select-String -LiteralPath (Join-Path $original 'scan.log') -Pattern 'LEVEL_STOP_CONFIRMED:' -Quiet) {
    if (Select-String -LiteralPath (Join-Path $original 'scan.log') -Pattern 'LEVEL_STOP_CONFIRMED: .*logicalRow=\d+, column=\d+' -Quiet) {
        $tests['wrongStopPosition'] = {
            $log.Value = $log.Value -replace '(LEVEL_STOP_CONFIRMED: .*?column=)\d+', '${1}0'
        }
        $tests['missingStopPosition'] = {
            $log.Value = $log.Value -replace '(LEVEL_STOP_CONFIRMED: .*?max=\d+), logicalRow=[^\r\n]*', '$1'
        }
    }
    $tests['wrongStop'] = {
        $log.Value = $log.Value -replace '(LEVEL_STOP_CONFIRMED: index=\d+, level=)(\d+)', {
            $_.Groups[1].Value + (([int]$_.Groups[2].Value + 1) % 15)
        }
    }
}
if (Select-String -LiteralPath (Join-Path $original 'scan.log') -Pattern 'VIEWPORT_CONFIRMED: phase=entry' -Quiet) {
    $expectFailure['missingEntry'] = '视口验证不完整|视口顺序异常'
    $tests['missingEntry'] = { $log.Value = $log.Value.Replace('VIEWPORT_CONFIRMED: phase=entry','MISSING: phase=entry') }
    $expectFailure['unresolved'] = '视口验证不完整'
    $tests['unresolved'] = { $log.Value += "`n[2026-12-22T00:00:04Z] EVENT #999999 VIEWPORT_CONFLICT: phase=cell, top=1, expected=1" }
    $summary = Get-Content -LiteralPath (Join-Path $original 'scan-summary.json') -Raw | ConvertFrom-Json
    if ($summary.terminationCode -eq 'item_limit_reached') {
        $expectFailure['extraClick'] = '达到限量后仍有输入|基准验收未通过'
        $tests['extraClick'] = { $log.Value += "`n[2026-12-22T00:00:04Z] EVENT #999999 CELL_CLICK: pass=1" }
        $expectFailure['extraWheel'] = '达到限量后仍有滚动|基准验收未通过'
        $tests['extraWheel'] = { $log.Value += "`n[2026-12-22T00:00:04Z] EVENT #999999 ROW_SCROLL_TICK: direction=down" }
    } elseif ($summary.InventoryComplete -and $summary.items -gt 36) {
        $expectFailure['lateEntry'] = '视口验证不完整'
        $tests['lateEntry'] = {
            $entry = [regex]::Matches($log.Value, '(?m)^.* VIEWPORT_CONFIRMED: phase=entry, .*$')[-1].Value
            $log.Value = $log.Value.Replace($entry,'')
            $log.Value = $log.Value -replace '(?m)^(.* VIEWPORT_CONFIRMED: phase=complete, .*)$', ($entry + "`n" + '$1')
        }
        $expectFailure['downgrade'] = '日志版本与采集 DLL 不符'
        $tests['downgrade'] = {
            $before = $log.Value
            $log.Value = $log.Value -replace 'candidate=(?:1\.0\.54(?:-rc\S+)?|2\.0\.1(?:-[\w.-]+)?)(?=\s|,|$)', 'candidate=1.0.54-rc3.2-c'
            if ($before -ceq $log.Value) { throw 'downgrade 篡改未命中版本标识。' }
            $log.Value = $log.Value.Replace('VIEWPORT_CONFIRMED:', 'LOST:')
        }
        $expectFailure['missingBottom'] = '视口验证不完整'
        $tests['missingBottom'] = { $log.Value = $log.Value.Replace('VIEWPORT_CONFIRMED: phase=bottom','MISSING: phase=bottom') }
        $expectFailure['wrongOrder'] = '视口验证不完整'
        $tests['wrongOrder'] = { $log.Value = $log.Value.Replace('VIEWPORT_CONFIRMED: phase=tail','VIEWPORT_CONFIRMED: phase=complete') }
        $expectFailure['missingWheel'] = '滚动决策缺失或乱序|视口顺序异常|基准验收未通过'
        $tests['missingWheel'] = { $log.Value = $log.Value.Replace(' ROW_SCROLL_TICK:', ' LOST:') }
        $expectFailure['missingTail'] = '视口验证不完整'
        $tests['missingTail'] = { $log.Value = $log.Value.Replace('VIEWPORT_CONFIRMED: phase=tail','MISSING: phase=tail') }
        $expectFailure['missingEnd'] = '视口验证不完整'
        $tests['missingEnd'] = { $log.Value = $log.Value.Replace('VIEWPORT_CONFIRMED: phase=complete','MISSING: phase=complete') }
    }
}
foreach ($test in $tests.GetEnumerator()) {
    $dir = (New-Item -ItemType Directory -Path (Join-Path $out.FullName $test.Key)).FullName
    $meta = Get-Content -LiteralPath (Join-Path $source.FullName 'exit.json') -Raw | ConvertFrom-Json
    $arguments = $meta.arguments
    Copy-Item -LiteralPath (Join-Path $source.FullName 'scans') -Destination $dir -Recurse
    $run = (Get-ChildItem -LiteralPath (Join-Path $dir 'scans') -Directory | Select-Object -First 1).FullName
    $journal = Join-Path $run 'verified-items.jsonl'
    $snapshot = Join-Path $run 'checkpoint.partial.json'
    $path = Join-Path $run 'scan.log'
    $content = Get-Content -LiteralPath $path -Raw
    $log = [ref]$content
    & $test.Value
    $meta | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $dir 'exit.json')
    Set-Content -LiteralPath $path -Value $log.Value -NoNewline
    $rejected = $false
    try { $null = & $verify -Candidate $Candidate -EvidenceDirectory $dir -ReferenceExport $ReferenceExport }
    catch {
        if ($test.Key -eq 'valid' -or $_.Exception.Message -notmatch $expectFailure[$test.Key]) { throw }
        Write-Output "$($test.Key) $($_.Exception.Message)"
        $rejected = $true
    }
    if (!$rejected -and $test.Key -ne 'valid') { throw "未拒绝异常记录 $($test.Key)" }
    Write-Output "PASS $($test.Key)"
}
