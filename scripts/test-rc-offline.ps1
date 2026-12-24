#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()][string] $Rc1Fixture = $env:ZZZ_SCANNER_RC1_FIXTURE,
    [ValidateNotNullOrEmpty()][string] $Rc2Tail = $env:ZZZ_SCANNER_RC2_TAIL,
    [switch] $RequireFixtures
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'Tests/ZZZ-Scanner.Next.RegressionTests.csproj'
$tests = Join-Path $root 'Tests/bin/Release/net8.0-windows/ZZZ-Scanner.Next.RegressionTests.dll'
$candidate = Join-Path $root 'bin/Release/net8.0-windows/ZZZ-Scanner.Next.dll'

# A supplied but broken input must never become an optional skip.
if ($Rc1Fixture) {
    if (-not (Test-Path -LiteralPath $Rc1Fixture -PathType Container)) {
        throw 'RC1 fixture directory does not exist.'
    }
    $Rc1Fixture = (Resolve-Path -LiteralPath $Rc1Fixture).Path
    foreach ($file in 'click-test-before.png', 'click-test-after.png', 'preflight-1920.png') {
        if (-not (Test-Path -LiteralPath (Join-Path $Rc1Fixture $file) -PathType Leaf)) {
            throw "Incomplete RC1 fixture directory. Missing $file."
        }
    }
} else {
    Write-Host 'NOT RUN  RC1 warehouse OCR and panel controls (missing -Rc1Fixture)'
    Write-Host 'NOT RUN  Real OCR panel replay, 16 cases (missing -Rc1Fixture)'
}
if ($Rc2Tail) {
    if (-not (Test-Path -LiteralPath $Rc2Tail -PathType Leaf)) {
        throw 'RC2 tail image does not exist.'
    }
    $Rc2Tail = (Resolve-Path -LiteralPath $Rc2Tail).Path
} else {
    Write-Host 'NOT RUN  RC2 tail image and brightness checks (missing -Rc2Tail)'
}
if ($RequireFixtures -and (-not $Rc1Fixture -or -not $Rc2Tail)) {
    throw 'Full offline checks require both -Rc1Fixture and -Rc2Tail.'
}

dotnet build $project -c Release -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) { throw "Regression build failed ($LASTEXITCODE)." }

# Run the common tests once. The optional image tests join this same run.
$originalRc1 = $env:ZZZ_SCANNER_RC1_FIXTURE
$originalRc2 = $env:ZZZ_SCANNER_RC2_TAIL
try {
    $env:ZZZ_SCANNER_RC1_FIXTURE = $Rc1Fixture
    $env:ZZZ_SCANNER_RC2_TAIL = $Rc2Tail
    dotnet $tests | Tee-Object -Variable regression
    if ($LASTEXITCODE -ne 0) { throw "Regression tests failed ($LASTEXITCODE)." }
} finally {
    $env:ZZZ_SCANNER_RC1_FIXTURE = $originalRc1
    $env:ZZZ_SCANNER_RC2_TAIL = $originalRc2
}

# Verify that each requested suite actually ran, independent of the aggregate count.
$required = @('regression_tests.failed=0', 'PASS RC3.2-E synthetic panel replay', 'panel_replay.passed=16')
if ($Rc1Fixture) {
    $required += 'PASS RC1 local warehouse OCR at native resolutions', 'PASS RC3.2-A real panel replay controls'
}
if ($Rc2Tail) {
    $required += 'PASS RC2 native final row with seven cards'
    foreach ($lift in 0, 30, 31, 44, 65) { $required += "PASS RC3.2-D tail brightness +$lift" }
}
foreach ($line in $required) {
    if ($regression -notcontains $line) { throw "Missing regression result '$line'." }
}
Write-Host 'PASS     Scanner and Helper regression tests'
Write-Host 'PASS     Synthetic panel replay, 16 cases (included in regression tests)'
if ($Rc1Fixture) { Write-Host 'PASS     RC1 warehouse OCR and panel controls (included in regression tests)' }
if ($Rc2Tail) { Write-Host 'PASS     RC2 tail image and brightness checks (included in regression tests)' }

pwsh -NoProfile -File (Join-Path $root 'Tests/Test-RcScenarios.ps1') -Candidate $candidate
if ($LASTEXITCODE -ne 0) { throw "Offline evidence scenarios failed ($LASTEXITCODE)." }
Write-Host 'PASS     Offline evidence scenarios'

if ($Rc1Fixture) {
    dotnet $tests --check-delayed-panels $Rc1Fixture | Tee-Object -Variable replay
    if ($LASTEXITCODE -ne 0 -or $replay -notcontains 'panel_replay.passed=16') {
        throw 'Real OCR panel replay failed or did not complete.'
    }
    Write-Host 'PASS     Real OCR panel replay, 16 cases'
}
