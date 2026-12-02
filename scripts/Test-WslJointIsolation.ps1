#Requires -Version 7.4

param([string]$Dotnet = 'dotnet')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:WSL_UTF8 = '1'
$repo = Split-Path -Parent $PSScriptRoot
$hostAssembly = Join-Path $repo 'src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll'
$checks = Join-Path $repo 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
$executable = Join-Path $repo '.artifacts/P1-07/mihomo.exe'
. (Join-Path $PSScriptRoot 'WslHostSnapshot.ps1')

Push-Location $repo
try {
    $product = & $Dotnet $hostAssembly test-wsl verify | ConvertFrom-Json
    $control = & $Dotnet $hostAssembly test-control-wsl verify | ConvertFrom-Json
    $receipts = '.runtime/P1-03/active-run.json', '.runtime/P1-05/control/control-run.json'
    if ($product.state -cne 'Stopped' -or $control.state -cne 'Stopped' -or
        $product.distribution -ceq $control.distribution -or ($receipts | Where-Object { Test-Path -LiteralPath $_ })) {
        throw 'Use distinct verified project WSL fixtures, stopped and without active generations.'
    }

    $records = (Get-FileHash -LiteralPath $product.recordPath,$control.recordPath).Hash -join [char]10
    $listing = @(Get-WslListing)
    $before = Get-HostSnapshot | ConvertTo-Json -Depth 8 -Compress
    & wsl.exe --version
    $listing
    $seen = [Collections.Generic.List[string]]::new()
    $controlStarted = $false
    try {
        $start = @(& $Dotnet $hostAssembly test-control-wsl start-online)
        $controlStarted = $true
        $start
        & $Dotnet $checks wsl-joint-isolation $executable ([guid]::NewGuid().ToString('N')) $product.distribution $control.distribution 2>&1 |
            ForEach-Object {
                $line = [string]$_
                $seen.Add($line)
                $line
            }
        $end = @(& $Dotnet $hostAssembly test-control-wsl sample)
        $end
        $samples = $start + $seen.ToArray() + $end
        $ticks = @($samples -cmatch '^CONTROL tick=[0-9]+ held=1 business=4 dns=4 uid=20001$')
        $configs = @($samples -cmatch '^CONTROL_CONFIG sha256=[0-9a-f]{64}$')
        $nets = @($samples -cmatch '^CONTROL_NET net:\[[0-9]+\]$')
        if ($ticks.Count -ne 6 -or $configs.Count -ne 6 -or $nets.Count -ne 6 -or
            @($configs | Sort-Object -Unique).Count -ne 1 -or @($nets | Sort-Object -Unique).Count -ne 1 -or
            @($samples -ceq 'PRODUCT_HITS 0').Count -ne 6) {
            throw 'The independent WSL connection, DNS, configuration or namespace checks did not match.'
        }
        $last = 0
        foreach ($tick in $ticks) {
            $next = [long]([regex]::Match($tick, 'tick=([0-9]+)').Groups[1].Value)
            if ($next -le $last) { throw 'An acceptance stage did not receive a fresh independent sample.' }
            $last = $next
        }
        $ready = @($seen -cmatch '^READY [0-9a-f]{32}$')
        if ($ready.Count -ne 2 -or @($ready | Sort-Object -Unique).Count -ne 2 -or
            @($seen -ceq 'P208_FILE_CHANNEL generation=matched service=P203').Count -ne 2 -or
            @($seen -ceq 'P208_FILE_BACKEND private-mount=matched').Count -ne 2 -or
            @($seen -ceq 'P203_BACKEND uid=20002 gid=20002 noNewPrivs=1 nonTTY=1').Count -ne 2 -or
            @($seen -cmatch '^P208_MOUNT .* /share rw,nosuid,nodev,noexec.* - fuse\.cccage-share ').Count -ne 2 -or
            @($seen -cmatch '^IDMAP (workload|child) .* uid=20001:20001 gid=20001:20001$').Count -ne 8 -or
            @($seen -cmatch '^P208_FAULT .* tcp=closed dns=closed file=(authorized|closed)$').Count -ne 2 -or
            @($seen -cmatch '^P208_FILE_CLOSE workload=(0|5|103|107) child=(0|5|103|107)$').Count -ne 2 -or
            $seen -cnotcontains 'PASS joint isolation with live share, delegated operations denied, DNS and file-channel faults closed') {
            throw 'The shared and business channel evidence was incomplete.'
        }
        'PASS six independent WSL samples and two separate joint launch generations'
    }
    finally {
        if ($controlStarted) { & $Dotnet $hostAssembly test-control-wsl stop }
        & $Dotnet $hostAssembly test-wsl verify
        & $Dotnet $hostAssembly test-control-wsl verify
        $after = @(Get-WslListing)
        $final = Get-HostSnapshot | ConvertTo-Json -Depth 8 -Compress
        if ($before -cne $final -or ($listing -join [char]10) -cne ($after -join [char]10) -or
            ($receipts | Where-Object { Test-Path -LiteralPath $_ }) -or
            $records -cne ((Get-FileHash -LiteralPath $product.recordPath,$control.recordPath).Hash -join [char]10)) {
            throw 'The WSL registry, configuration, running states or owned resource records differ from the baseline.'
        }
        $after
        $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($final)))
        "PASS WSL before-after snapshot sha256=$digest"
    }
}
finally { Pop-Location }
