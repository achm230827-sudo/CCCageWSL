#Requires -Version 7.4

param([string]$Dotnet = 'dotnet')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = Split-Path -Parent $PSScriptRoot
$executable = Join-Path $repo '.artifacts/P1-07/mihomo.exe'
$checks = Join-Path $repo 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
if (-not (Test-Path -LiteralPath $checks -PathType Leaf)) {
    throw 'Build CCCageWSL.slnx in Release before running the Mihomo runtime tests.'
}
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
    & (Join-Path $PSScriptRoot Test-MihomoConfig.ps1) -Dotnet $Dotnet
}
$homeRoot = Join-Path $repo ".runtime/P1-08/$([guid]::NewGuid().ToString('N'))"
& $Dotnet $checks mihomo-runtime $executable $homeRoot
