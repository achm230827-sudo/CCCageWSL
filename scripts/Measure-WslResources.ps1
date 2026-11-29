#Requires -Version 7.4

param([string]$Dotnet = 'dotnet')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = Split-Path -Parent $PSScriptRoot
$assembly = Join-Path $repo 'src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll'
$checks = Join-Path $repo 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
$mihomo = Join-Path $repo '.artifacts/P1-07/mihomo.exe'
$probe = Join-Path $repo '.artifacts/P1-17/probe'
$batch = [guid]::NewGuid().ToString('N')
$output = Join-Path $repo ".artifacts/P1-17/$batch"
$homeRoot = Join-Path $repo ".runtime/P1-17/$batch"

foreach ($file in $assembly,$checks,$probe,$mihomo) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw 'Build Release and the P1-17 fixture first.' }
}
if ((Get-FileHash -LiteralPath $mihomo).Hash -cne '513EC525D782E29E00DD92B25F25623B3811A9B2FC5C51D95E1190BCC7FA0D3C') {
    throw 'The project Mihomo executable did not match the pinned hash.'
}

function Get-ResourceSnapshot {
    $registry = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Lxss'
    $entries = @((Get-ItemProperty -LiteralPath $registry).DefaultDistribution)
    $entries += @(Get-ChildItem -LiteralPath $registry | Sort-Object PSChildName | ForEach-Object {
        $values = Get-ItemProperty -LiteralPath $_.PSPath
        [ordered]@{ Key = $_.PSChildName; Name = $values.DistributionName; Path = $values.BasePath; Version = $values.Version; State = $values.State }
    })
    $registryBytes = [Text.Encoding]::UTF8.GetBytes(($entries | ConvertTo-Json -Depth 4 -Compress))
    $config = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.wslconfig'
    [ordered]@{
        Version = @(& wsl.exe --version)
        Listing = @(& wsl.exe --list --verbose)
        RegistrySha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($registryBytes))
        ConfigSha256 = if (Test-Path -LiteralPath $config -PathType Leaf) { (Get-FileHash -LiteralPath $config).Hash } else { 'absent' }
        Services = @(Get-Service hns,LxssManager,vmcompute,WslService | Sort-Object Name | ForEach-Object { "$($_.Name) $($_.StartType) $($_.Status)" })
        ProjectMihomo = @(Get-Process -Name mihomo -ErrorAction SilentlyContinue | Where-Object Path -EQ $mihomo).Count
        ProductReceipt = Test-Path -LiteralPath .runtime/P1-03/active-run.json
        ControlReceipt = Test-Path -LiteralPath .runtime/P1-05/control/control-run.json
    }
}

Push-Location $repo
try {
    $env:WSL_UTF8 = '1'
    $product = & $Dotnet $assembly test-wsl verify | ConvertFrom-Json
    $control = & $Dotnet $assembly test-control-wsl verify | ConvertFrom-Json
    if ($product.state -cne 'Stopped' -or $control.state -cne 'Stopped' -or $product.distribution -ceq $control.distribution) {
        throw 'Both registered project fixtures must be stopped.'
    }
    $baseline = Get-ResourceSnapshot
    if ($baseline.ProjectMihomo -ne 0 -or $baseline.ProductReceipt -or $baseline.ControlReceipt) { throw 'A project resource is already active.' }
    New-Item -ItemType Directory -Path $output | Out-Null
    "P117_OUTPUT .artifacts/P1-17/$batch"
    $baseline | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $output 'before.json') -Encoding utf8
    try {
        & $Dotnet $assembly test-control-wsl start
        & $Dotnet $checks wsl-resource-sampling $mihomo $homeRoot $output $product.distribution $control.distribution 2>&1 |
            Tee-Object -FilePath (Join-Path $output 'run.txt')
        & $Dotnet $assembly test-control-wsl sample
    }
    finally {
        try {
            if (Test-Path -LiteralPath .runtime/P1-03/active-run.json) { & $Dotnet $assembly test-wsl stop }
        }
        finally {
            if (Test-Path -LiteralPath .runtime/P1-05/control/control-run.json) { & $Dotnet $assembly test-control-wsl stop }
            $final = Get-ResourceSnapshot
            $final | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $output 'after.json') -Encoding utf8
            $beforeHash = (Get-FileHash -LiteralPath (Join-Path $output 'before.json')).Hash
            $afterHash = (Get-FileHash -LiteralPath (Join-Path $output 'after.json')).Hash
            if ($beforeHash -cne $afterHash) { throw 'WSL or project cleanup evidence differs from the baseline.' }
            "PASS WSL and project cleanup snapshots sha256=$afterHash"
        }
    }
}
finally {
    Pop-Location
}
