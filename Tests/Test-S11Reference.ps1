#requires -Version 7.0
# Conditional offline replay. Only references the pinned scanner, never launches it.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ControlRoot,
    [Parameter(Mandatory)][string]$Manifest,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$dll = (Resolve-Path -LiteralPath (Join-Path $ControlRoot 'bin/Release/net8.0-windows/ZZZ-Scanner.Next.dll')).Path
$trace = (Resolve-Path -LiteralPath $Manifest).Path
$sourceBin = Split-Path $dll
$profile = Join-Path $sourceBin 'Data/scan_profiles.json'
if ((Get-FileHash -LiteralPath $dll).Hash -cne '01DBDE1CABA49664874D4E2FF6AD1688DA116BC6C9C48227A77014C6CD29A8E6' -or
    (Get-FileHash -LiteralPath $profile).Hash -cne '192BC84F77AE0F49F86ACD062E4B84FB8364FD9C54102E2CE64A4D067187FF1B' -or
    (Get-FileHash -LiteralPath $trace).Hash -cne '959D185B631DB0745701277FCFD34C254F64A58A46F0EC79779656F5F4954A22') {
    throw '对照程序集或历史帧清单不符'
}
if (Test-Path -LiteralPath $OutputDirectory) { throw '输出目录已存在，请指定新的回放目录。' }
$dir = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$project = Join-Path $dir 'Reference.csproj'
foreach ($dependency in 'ZZZ-Scanner.Next','System.Text.Json','System.Text.Encodings.Web','System.IO.Pipelines') {
    Copy-Item -LiteralPath (Join-Path $sourceBin "$dependency.dll") -Destination $dir
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'S11Reference.cs') -Destination $dir
@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0-windows</TargetFramework>
    <OutputType>Exe</OutputType>
    <UseWindowsForms>true</UseWindowsForms>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <AssemblyName>ZZZ-Scanner.Next.RegressionTests</AssemblyName>
    <DefineConstants>S11_FROZEN_REFERENCE</DefineConstants>
    <RestoreSources>$(MSBuildThisFileDirectory)</RestoreSources>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="ZZZ-Scanner.Next" HintPath="ZZZ-Scanner.Next.dll"/>
    <Reference Include="System.Text.Json" HintPath="System.Text.Json.dll"/>
    <Reference Include="System.Text.Encodings.Web" HintPath="System.Text.Encodings.Web.dll"/>
    <Reference Include="System.IO.Pipelines" HintPath="System.IO.Pipelines.dll"/>
  </ItemGroup>
</Project>
'@ | Set-Content -LiteralPath $project
dotnet build $project -c Release --nologo -v:q
if ($LASTEXITCODE) { throw '独立对照工具构建失败' }
$bin = Join-Path $dir 'bin/Release/net8.0-windows'
$data = New-Item -ItemType Directory -Path (Join-Path $bin 'Data')
Copy-Item -LiteralPath $profile -Destination $data.FullName
# Use the dependencies of A as supplied, without modifying either .deps.json.
Copy-Item -LiteralPath (Join-Path $sourceBin 'ZZZ-Scanner.Next.deps.json') -Destination $bin
dotnet exec --depsfile (Join-Path $bin 'ZZZ-Scanner.Next.deps.json') (Join-Path $bin 'ZZZ-Scanner.Next.RegressionTests.dll') $trace $dir
if ($LASTEXITCODE) { throw '独立对照回放失败' }
$rows = (Get-Content -LiteralPath (Join-Path $dir 'reference.json') -Raw | ConvertFrom-Json).rows
$rows | Group-Object start,frozenBorder,outcome | Select-Object Name,Count
