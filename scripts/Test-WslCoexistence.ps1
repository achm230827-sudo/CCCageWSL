#Requires -Version 7.4

param([string]$Dotnet = 'dotnet')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:WSL_UTF8 = '1'
$repo = Split-Path -Parent $PSScriptRoot
$assembly = Join-Path $repo 'src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll'
$checks = Join-Path $repo 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
. (Join-Path $PSScriptRoot 'WslHostSnapshot.ps1')

Push-Location $repo
try {
    $product = & $Dotnet $assembly test-wsl verify | ConvertFrom-Json
    $control = & $Dotnet $assembly test-control-wsl verify | ConvertFrom-Json
    $receipts = '.runtime/P1-03/active-run.json', '.runtime/P1-05/control/control-run.json'
    if ($product.distribution -ceq $control.distribution -or ($receipts | Where-Object { Test-Path -LiteralPath $_ })) {
        throw 'Use distinct registered project WSL fixtures, stopped and without active generations.'
    }
    $recordHashes = (Get-FileHash -LiteralPath $product.recordPath,$control.recordPath).Hash -join [char]10
    $listing = @(Get-WslListing)
    $baseline = Get-HostSnapshot | ConvertTo-Json -Depth 8 -Compress
    & wsl.exe --version
    $listing

    $controlStarted = $false
    try {
        $start = @(& $Dotnet $assembly test-control-wsl start)
        $controlStarted = $true
        $start
        $seen = [Collections.Generic.List[string]]::new()
        & $Dotnet $checks wsl-coexistence ([guid]::NewGuid().ToString('N')) $product.distribution $control.distribution 2>&1 |
            ForEach-Object {
                $line = [string]$_
                $seen.Add($line)
                $line
            }

        $ready = @($seen -cmatch '^READY [0-9a-f]{32}$')
        $reclaimed = @($seen -cmatch '^P207_CLEANUP stage=(?:save|revoke|fault|restore) generation=[0-9a-f]{32} owned=1 backend=gone cgroup=gone mounts=gone run=gone persistent-target=refused$')
        $retiredIds = @($reclaimed -creplace '^.* generation=([0-9a-f]{32}).*$', '$1')
        if ($ready.Count -ne 4 -or $reclaimed.Count -ne 4 -or @($ready | Sort-Object -Unique).Count -ne 4 -or
            (($ready -creplace '^READY ', '') -join [char]10) -cne ($retiredIds -join [char]10) -or
            @($seen -cmatch '^P207_HOST_RELEASE .* receipt=gone grant-lock=free$').Count -ne 4 -or
            @($seen -cmatch '^P207_MOUNT .* /project rw,nosuid,nodev.* - ext4 ').Count -ne 4 -or
            @($seen -cmatch '^P207_MOUNT .* /share rw,nosuid,nodev,noexec.* - fuse\.cccage-share ').Count -ne 4 -or
            @($seen -cmatch '^IDMAP (workload|child) .* uid=20001:20001 gid=20001:20001$').Count -ne 8 -or
            @($seen -ceq 'P203_WORKLOAD_OK').Count -ne 4 -or
            $seen -cnotcontains 'P207_DISCONNECT host-file-reply=closed' -or
            $seen -cnotcontains 'P207_FAULT old-handles=2 new-opens=2 watch=1 sockets=2 closed=1' -or
            @($seen -cmatch '^P207_FAULT_READ_ERRNO workload=(?:5|103|107) child=(?:5|103|107)$').Count -ne 1 -or
            $seen -cnotcontains 'P207_OLD_GRANT revision=3 mount=absent decision=Revoked' -or
            $seen -cnotcontains 'PASS coexistence start, stop, fault, revocation, owned cleanup and recovery') {
            throw 'The managed identities, channel fault, recovery or verified generation cleanup were incomplete.'
        }
        $persisted = @($seen -cmatch '^P207_PROJECT_FILE stage=')
        $saved = @($persisted -cmatch 'stage=save ' | ForEach-Object { $_ -creplace '^P207_PROJECT_FILE stage=\S+ ', '' })
        foreach ($phase in 'revoke','fault','restore') {
            $current = @($persisted -cmatch "stage=$phase " | ForEach-Object { $_ -creplace '^P207_PROJECT_FILE stage=\S+ ', '' })
            if ($saved.Count -ne 4 -or ($saved -join [char]10) -cne ($current -join [char]10)) {
                throw 'The original project objects changed during retirement or recovery.'
            }
        }

        $samples = $start + $seen.ToArray()
        $ticks = @($samples -cmatch '^CONTROL tick=[0-9]+ held=1 business=4 dns=4 uid=20001$')
        $nets = @($samples -cmatch '^CONTROL_NET net:\[[0-9]+\]$')
        $configs = @($samples -cmatch '^CONTROL_CONFIG sha256=[0-9a-f]{64}$')
        if (@($seen -cmatch '^P207_CONTROL ').Count -ne 14 -or $ticks.Count -ne 15 -or $nets.Count -ne 15 -or $configs.Count -ne 15 -or
            @($samples -ceq 'PRODUCT_HITS 0').Count -ne 15 -or @($nets | Sort-Object -Unique).Count -ne 1 -or
            @($configs | Sort-Object -Unique).Count -ne 1) {
            throw 'The independent WSL samples, configuration or continuity did not match.'
        }
        $last = 0
        foreach ($tick in $ticks) {
            $next = [long]([regex]::Match($tick, 'tick=([0-9]+)').Groups[1].Value)
            if ($next -le $last) { throw 'A co-existence stage did not receive a fresh independent sample.' }
            $last = $next
        }
        'PASS 14 independent continuity samples and four verified retirements'
    }
    finally {
        if ($controlStarted) { & $Dotnet $assembly test-control-wsl stop }
        & $Dotnet $assembly test-wsl verify
        & $Dotnet $assembly test-control-wsl verify
        $end = @(Get-WslListing)
        $final = Get-HostSnapshot | ConvertTo-Json -Depth 8 -Compress
        if ($baseline -cne $final -or ($listing -join [char]10) -cne ($end -join [char]10) -or
            ($receipts | Where-Object { Test-Path -LiteralPath $_ }) -or
            $recordHashes -cne ((Get-FileHash -LiteralPath $product.recordPath,$control.recordPath).Hash -join [char]10)) {
            throw 'The WSL registrations, configuration, running states or owned resource records differ from the baseline.'
        }
        $end
        $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($final)))
        "PASS WSL before-after snapshot sha256=$digest"
    }
}
finally { Pop-Location }
