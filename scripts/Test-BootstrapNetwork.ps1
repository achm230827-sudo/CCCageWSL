#Requires -Version 7.4

param([string]$Dotnet = 'dotnet')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (-not $IsWindows) {
    throw 'Run the bootstrap networking acceptance tests on Windows.'
}

$checks = Join-Path $PSScriptRoot '../tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
if (-not (Test-Path -LiteralPath $checks -PathType Leaf)) {
    throw 'Build CCCageWSL.slnx in Release before running the bootstrap networking tests.'
}

& $Dotnet $checks bootstrap-network
