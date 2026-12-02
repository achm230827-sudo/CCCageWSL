#Requires -Version 7.4

param([string]$Dotnet = 'dotnet', [switch]$SharedDirectory, [switch]$SharedPathBoundary, [switch]$ProjectWorkflow)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (@($SharedDirectory, $SharedPathBoundary, $ProjectWorkflow).Where({ $_ }).Count -gt 1) {
    throw 'Select one sharing scenario per run.'
}
$env:WSL_UTF8 = '1'
$repo = Split-Path -Parent $PSScriptRoot
$assembly = Join-Path $repo 'src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll'
$checks = Join-Path $repo 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
$phase = if ($ProjectWorkflow) { 'P205' } elseif ($SharedPathBoundary) { 'P204' } elseif ($SharedDirectory) { 'P203' } else { 'P202' }
$mounted = $phase -cne 'P202'
$probePhase = if ($mounted) { 'P203' } else { $phase }
$scenario = if ($ProjectWorkflow) { 'wsl-project-workflow' }
    elseif ($SharedPathBoundary) { 'wsl-shared-path-boundary' }
    elseif ($SharedDirectory) { 'wsl-shared-directory' }
    else { 'wsl-directory-authorization' }
$result = if ($ProjectWorkflow) { 'PASS Windows view and save, managed build, test, format and Git hooks' }
    elseif ($SharedPathBoundary) { 'PASS shared path boundary for both managed processes' }
    elseif ($SharedDirectory) { 'PASS original directory sharing, bidirectional changes, notifications and diagnostics' }
    else { 'PASS directory authorization decisions=34 allowed=14' }
. (Join-Path $PSScriptRoot 'WslHostSnapshot.ps1')

function Get-ControlSample {
    param([string[]]$Lines)
    $tick = @($Lines -cmatch '^CONTROL tick=[0-9]+ held=1 business=4 dns=4 uid=20001$')
    $net = @($Lines -cmatch '^CONTROL_NET net:\[[0-9]+\]$')
    if ($tick.Count -ne $net.Count -or $tick.Count -eq 0 -or
        @($Lines -ceq 'PRODUCT_HITS 0').Count -ne $tick.Count) {
        throw 'The independent WSL did not preserve its connection and DNS positive controls.'
    }
    for ($index = 0; $index -lt $tick.Count; ++$index) {
        [pscustomobject]@{
            Tick = [long]([regex]::Match($tick[$index], 'tick=([0-9]+)').Groups[1].Value)
            Net = $net[$index]
        }
    }
}

Push-Location $repo
try {
    $product = & $Dotnet $assembly test-wsl verify | ConvertFrom-Json
    $control = & $Dotnet $assembly test-control-wsl verify | ConvertFrom-Json
    $receipts = '.runtime/P1-03/active-run.json', '.runtime/P1-05/control/control-run.json'
    if ($product.distribution -ceq $control.distribution -or ($receipts | Where-Object { Test-Path -LiteralPath $_ })) {
        throw 'The project and control fixtures must be stopped and have no active generation.'
    }
    $listing = @(Get-WslListing)
    $snapshot = Get-HostSnapshot | ConvertTo-Json -Depth 8 -Compress
    & wsl.exe --version
    $listing
    $controlStarted = $false
    try {
        & $Dotnet $assembly test-control-wsl start
        $controlStarted = $true
        "${phase}_CONTROL before"
        $before = @(& $Dotnet $assembly test-control-wsl sample)
        $before
        $fixtureArgs = @($scenario, [guid]::NewGuid().ToString('N'))
        if ($SharedPathBoundary) { $fixtureArgs += Join-Path $PSHOME 'pwsh.exe' }
        $seen = [Collections.Generic.List[string]]::new()
        & $Dotnet $checks @fixtureArgs 2>&1 | ForEach-Object {
            $line = [string]$_
            $seen.Add($line)
            $line
        }
        "${phase}_CONTROL after"
        $after = @(& $Dotnet $assembly test-control-wsl sample)
        $after
        $samples = @(Get-ControlSample ($before + $seen.ToArray() + $after))
        if ($samples.Count -ne 4 -or @($samples.Net | Sort-Object -Unique).Count -ne 1 -or
            $samples[0].Tick -ge $samples[1].Tick -or $samples[1].Tick -ge $samples[2].Tick -or
            $samples[2].Tick -ge $samples[3].Tick -or
            @($seen -cmatch '^IDMAP (workload|child) .* uid=20001:20001 gid=20001:20001$').Count -ne 2 -or
            $seen -cnotcontains "${probePhase}_WORKLOAD_OK" -or $seen -cnotcontains $result -or
            ($mounted -and @($seen -cmatch '^P203_MOUNT .* /share rw.* - fuse\.cccage-share ').Count -ne 1) -or
            ($ProjectWorkflow -and @($seen -cmatch '^P205_WORK_MOUNT .* /work rw,nosuid,nodev,noexec.* - tmpfs ').Count -ne 1)) {
            throw 'The actual workload identity, authorization sequence or independent WSL continuity was not verified.'
        }
        'PASS managed processes and 4 independent WSL continuity samples'
    }
    finally {
        if ($controlStarted) { & $Dotnet $assembly test-control-wsl stop }
        & $Dotnet $assembly test-wsl verify
        & $Dotnet $assembly test-control-wsl verify
        $final = Get-HostSnapshot | ConvertTo-Json -Depth 8 -Compress
        $end = @(Get-WslListing)
        if ($snapshot -cne $final -or ($listing -join [char]10) -cne ($end -join [char]10) -or
            ($receipts | Where-Object { Test-Path -LiteralPath $_ })) {
            throw 'The final WSL and Windows host state differs from the baseline.'
        }
        $end
        $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($final)))
        "PASS WSL before-after snapshot sha256=$digest"
    }
}
finally { Pop-Location }
