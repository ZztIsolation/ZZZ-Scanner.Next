#requires -Version 7.0
<#
.SYNOPSIS
    Scanner 2.0.1 S1.1 offline panel evaluation runner (P1 vs P2 on 40-click 1.0.53 dev trace + anti-cases).
.DESCRIPTION
    Builds Tests/ZZZ-Scanner.Next.RegressionTests.csproj into an isolated ArtifactsPath inside a NEW unique
    OutputDirectory (refuses pre-existing directory, never overwrites repo bin/obj), runs --s11-panel-eval,
    and performs a privacy check on the generated JSON report.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $DevRoot,
    [Parameter(Mandatory)][string] $SourceArchiveRoot,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [string] $ControlRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$dev = (Resolve-Path -LiteralPath $DevRoot).Path
$arch = (Resolve-Path -LiteralPath $SourceArchiveRoot).Path
if (Test-Path -LiteralPath $OutputDirectory) {
    throw '输出目录已存在；为保留既有现场，拒绝覆盖，请改用新的唯一目录。'
}
$outDir = (New-Item -ItemType Directory -Path $OutputDirectory).FullName

$traceFiles = @(Get-ChildItem -Path (Join-Path $arch '1.0.53-p0-live/20261201-085719/r1-dxgi/*/trace-manifest.json') -File)
if ($traceFiles.Count -ne 1) { throw '需要唯一的 1.0.53 trace-manifest.json' }
$manifestPath = $traceFiles[0].FullName
if ((Get-FileHash -LiteralPath $manifestPath).Hash -cne '959D185B631DB0745701277FCFD34C254F64A58A46F0EC79779656F5F4954A22') {
    throw '逐帧清单与登记的开发集不符'
}
if ($ControlRoot) {
    & (Join-Path $PSScriptRoot 'Test-S11Reference.ps1') -ControlRoot $ControlRoot -Manifest $manifestPath `
        -OutputDirectory (Join-Path $outDir 'p0')
}

# Verify gitignored ONNX model exists in dev with expected SHA256
$expectedOnnxHash = '70CA955EBA4729651DA42E7CBCC69AAF41A601939EE5FFAA7A90EFDFCD13DB6D'
$devOnnx = Join-Path $dev 'Resources/models/PP-OCRv5_mobile_rec_infer.onnx'
if (-not (Test-Path -LiteralPath $devOnnx)) {
    throw '开发区缺少忽略的 ONNX 模型文件，请先从 .54 试包核对摘要后补齐'
}
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $devOnnx).Hash -cne $expectedOnnxHash) {
    throw '开发区 ONNX 模型摘要不匹配'
}

# Isolated build into $outDir/s11-artifacts (leaves repo bin/obj untouched)
$artifactsDir = (New-Item -ItemType Directory -Path (Join-Path $outDir 's11-artifacts')).FullName
$testProj = Join-Path $dev 'Tests/ZZZ-Scanner.Next.RegressionTests.csproj'
$PSNativeCommandUseErrorActionPreference = $false
$buildOut = & dotnet build $testProj -c Release -p:NuGetAudit=false -p:UseArtifactsOutput=true -p:ArtifactsPath=$artifactsDir 2>&1
$buildExit = $LASTEXITCODE
$buildOut | Set-Content -LiteralPath (Join-Path $outDir 's11-build.log')
if ($buildExit -ne 0) { throw "S1.1 离线工具构建失败 ($buildExit)" }

$testsDll = (Get-Item -LiteralPath (Join-Path $artifactsDir 'bin/ZZZ-Scanner.Next.RegressionTests/release/ZZZ-Scanner.Next.RegressionTests.dll')).FullName
$evalOut = & dotnet $testsDll --s11-panel-eval $manifestPath $outDir 2>&1
$evalExit = $LASTEXITCODE
$evalOut | Set-Content -LiteralPath (Join-Path $outDir 's11-eval.log')
$evalOut | ForEach-Object { Write-Output $_ }
if ($evalExit -ne 0 -or $evalOut -notcontains 's11_panel_eval.completed=true') {
    throw "S1.1 离线评估运行失败 (exit=$evalExit)"
}

# Privacy check on generated report JSON (no drive-letter absolute paths)
$reportPath = Join-Path $outDir 's11-panel-eval-report.json'
$leak = @(Select-String -LiteralPath $reportPath -Pattern '([A-Za-z]:[\\/]|\\\\Users\\\\)' -CaseSensitive:$false)
if ($leak.Count -ne 0) {
    throw "报告检测到疑似绝对路径泄露 ($($leak.Count) 处)"
}
$result = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
if ($result.perItem.Count -ne 40 -or $result.summary40Clicks.finalFrameReference.cleanFailed -or
    !$result.fastOcrAssistConfig.enabled -or ($ControlRoot -and $result.conditionalReplay.Count -ne 136)) {
    throw '样本、模板或条件回放不完整'
}
$weaknesses = @($result.antiCases | Where-Object { $_.p1.status -ne 'PASS' -or $_.p2.status -ne 'PASS' })
Write-Output "S1.1 离线试验完成，出现弱点的反例数 $($weaknesses.Count)。试验完成不表示算法验收通过。"
exit 0
