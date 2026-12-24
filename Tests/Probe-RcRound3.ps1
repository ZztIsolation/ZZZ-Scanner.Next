#requires -Version 7.0
# Explicit diagnostic suite. 0 = expectations met, 1 = differences, 2 = incomplete evidence.
[CmdletBinding()]
param([string] $Calculator = '../zzz_calculator')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$previous = $env:RC32E_HANDOFF
Push-Location (Split-Path $PSScriptRoot -Parent)
$result = 2
try {
    $dir = (New-Item -ItemType Directory -Path (
        'Experiments/1.0.54-rc3.2-e/fault-reproduction/run-' + [Guid]::NewGuid().ToString('N'))).FullName
    $env:RC32E_HANDOFF = (New-Item -ItemType Directory -Path "$dir/results").FullName
    Write-Host "Evidence $dir"
    $Calculator = (Resolve-Path -LiteralPath $Calculator).Path
    dotnet build Tests/ZZZ-Scanner.Next.RegressionTests.csproj -c Release --no-restore -nodeReuse:false -p:UseSharedCompilation=false -p:NuGetAudit=false -o "$dir/bin" *> "$dir/build.log"
    if ($LASTEXITCODE) { throw 'Build failed. Run the ordinary offline tests first to restore dependencies.' }
    $tests = "$dir/bin/ZZZ-Scanner.Next.RegressionTests.dll"
    function Invoke-RcDiagnostic {
        param($Suite, $Count, $Pattern, $Failed, $Exe, [string[]]$Arguments)
        $log = "$dir/$Suite.log"
        & $Exe @Arguments *> $log
        $code = $LASTEXITCODE
        $rows = @(Get-Content $log | Where-Object { $_ -match $Pattern })
        $ids = @($rows | ForEach-Object {
            if ($Suite -eq 'import') { ($_ | ConvertFrom-Json).id }
            elseif ($Suite -in 'end','schedule') { ($_ -split ' ',3)[1] }
            else { ($_ -split ' ',2)[0] }
        } | Sort-Object -Unique)
        $mismatches = @($rows | Where-Object { $_ -match $Failed }).Count
        if ($rows.Count -ne $Count -or $ids.Count -ne $Count -or $code -ne [int]($mismatches -gt 0)) {
            throw "$Suite incomplete or crashed (exit $code, collected $($rows.Count)/$Count). See $log"
        }
        [pscustomobject]@{suite=$Suite; cases=$Count; differences=$mismatches; exitCode=$code}
    }
    $report = @(
        Invoke-RcDiagnostic nav 33 '^NAV-\d\d-\S+ (MATCH|DIFF) ' ' DIFF ' dotnet @($tests,'--probe-rc-nav')
        Invoke-RcDiagnostic cap 36 '^\S+ (CONTROL|INCOMPLETE|MISMATCH|PACING_MISMATCH) ' 'MISMATCH ' dotnet @($tests,'--probe-rc-cap')
        Invoke-RcDiagnostic ocr 79 '^(OCR-|O08-).* match=(True|False)$' 'match=False$' dotnet @($tests,'--probe-rc-ocr')
        Invoke-RcDiagnostic end 19 '^END-0[35] .* match=(True|False)$' 'match=False$' dotnet @($tests,'--probe-rc-end')
        Invoke-RcDiagnostic schedule 26 '^END-0[12] .* match=(True|False)$' 'match=False$' pwsh @('-NoProfile','-File','Tests/Probe-RcEnd.ps1')
        Invoke-RcDiagnostic import 77 '^\{"id":.*"matches":(true|false)\}$' '"matches":false\}$' node @('Tests/probe-rc-import.mjs',$Calculator,$env:RC32E_HANDOFF)
    )
    $report | Format-Table
    $report | ConvertTo-Json | Set-Content "$dir/report.json"
    $result = [int](($report | Measure-Object -Property differences -Sum).Sum -gt 0)
} catch {
    Write-Warning $_.Exception.Message
} finally {
    $env:RC32E_HANDOFF = $previous
    Pop-Location
}
exit $result
