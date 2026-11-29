#Requires -Version 7.4

param([string]$Dotnet = 'dotnet', [switch]$Dns, [switch]$Permit, [switch]$Online, [switch]$Isolation, [switch]$Management,
    [switch]$DnsFault, [switch]$NetworkFaults, [switch]$HostRoute)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = Split-Path -Parent $PSScriptRoot
$hostAssembly = Join-Path $repo 'src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll'
$checks = Join-Path $repo 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
$executable = Join-Path $repo '.artifacts/P1-07/mihomo.exe'
$phase = if ($HostRoute) { 'P1-18' } elseif ($DnsFault -or $NetworkFaults) { 'P1-16' } elseif ($Management) { 'P1-15' } elseif ($Isolation) { 'P1-14' } elseif ($Online) { 'P1-13' } elseif ($Permit) { 'P1-12' } elseif ($Dns) { 'P1-11' } else { 'P1-10' }
$mode = if ($HostRoute) { 'wsl-host-route' } elseif ($NetworkFaults) { 'wsl-network-faults' } elseif ($DnsFault) { 'wsl-dns-fault' } elseif ($Management) { 'wsl-management-permissions' } elseif ($Isolation) { 'wsl-isolation' } elseif ($Online) { 'wsl-business-online' } elseif ($Permit) { 'wsl-egress-permit' } elseif ($Dns) { 'wsl-business-dns' } else { 'wsl-business' }
$homeRoot = Join-Path $repo ".runtime/$phase/$([guid]::NewGuid().ToString('N'))"
foreach ($file in $hostAssembly, $checks, $executable) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) {
        throw 'Build Release and verify the pinned P1-07 Mihomo executable before running this test.'
    }
}

Push-Location $repo
try {
    $env:WSL_UTF8 = '1'
    $product = & $Dotnet $hostAssembly test-wsl verify | ConvertFrom-Json
    $control = & $Dotnet $hostAssembly test-control-wsl verify | ConvertFrom-Json
    if ($product.state -cne 'Stopped' -or $control.state -cne 'Stopped' -or $product.distribution -ceq $control.distribution) {
        throw "Both registered project fixtures must be verified stopped before $phase."
    }
    $before = (& wsl.exe --list --verbose) -join [char]10
    $controlMode = if ($Online -or $Isolation -or $Management) { 'start-online' } else { 'start' }
    & $Dotnet $hostAssembly test-control-wsl $controlMode
    try {
        & $Dotnet $checks $mode $executable $homeRoot
        & $Dotnet $hostAssembly test-control-wsl sample
    }
    finally {
        & $Dotnet $hostAssembly test-control-wsl stop
        & $Dotnet $hostAssembly test-wsl verify
        & $Dotnet $hostAssembly test-control-wsl verify
        $after = (& wsl.exe --list --verbose) -join [char]10
        if ($before -cne $after) {
            throw "$phase left the WSL distribution listing different from its baseline."
        }
    }
    'PASS project WSL fixtures stopped and WSL listing matches the baseline'
}
finally {
    Pop-Location
}
