#Requires -Version 7.4

param([string]$Dotnet = 'dotnet')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:WSL_UTF8 = '1'
$repo = Split-Path -Parent $PSScriptRoot
$assembly = Join-Path $repo 'src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll'

function Get-WslListing {
    @(& wsl.exe --list --verbose | Where-Object { $_ })
}

function Get-OtherRows {
    param([string[]]$Listing)
    foreach ($line in $Listing | Select-Object -Skip 1) {
        if ($line -cnotmatch '^([* ])\s+(.+?)\s{2,}(\S+)\s+([12])\s*$') {
            throw "Unrecognized WSL row. $line"
        }
        if ($Matches[2] -cne $product -and $Matches[2] -cne $control) {
            '{0}|{1}|{2}|{3}' -f $Matches[1], $Matches[2], $Matches[3], $Matches[4]
        }
    }
}

function Get-RegistryFingerprint {
    param([Microsoft.Win32.RegistryKey]$Key)
    $values = @($Key.GetValueNames() | Sort-Object -CaseSensitive | ForEach-Object {
        [ordered]@{ Name = $_; Kind = [int]$Key.GetValueKind($_); Data = $Key.GetValue($_, $null, 'DoNotExpandEnvironmentNames') }
    })
    $encoded = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $values -Depth 8 -Compress))
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($encoded))
}

function Get-HostSnapshot {
    $registry = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Lxss')
    if ($null -eq $registry) {
        throw 'The WSL registration registry is absent.'
    }
    try {
        $entries = @($registry.GetSubKeyNames() | Sort-Object -CaseSensitive | ForEach-Object {
            if ([guid]::TryParse($_, [ref][guid]::Empty)) {
                $entry = $registry.OpenSubKey($_)
                try {
                    [pscustomobject]@{
                        Name = $entry.GetValue('DistributionName')
                        Key = $_
                        Digest = Get-RegistryFingerprint $entry
                    }
                }
                finally {
                    $entry.Dispose()
                }
            }
        })
        $globals = Get-RegistryFingerprint $registry
    }
    finally {
        $registry.Dispose()
    }
    $config = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.wslconfig'
    $configHash = if (Test-Path -LiteralPath $config) { (Get-FileHash -LiteralPath $config).Hash } else { 'absent' }
    $services = @(Get-Service -Name WslService,LxssManager,vmcompute,hns | Sort-Object Name |
        ForEach-Object { "$($_.Name) $($_.StartType) $($_.Status)" })
    [pscustomobject]@{ Registry = $globals; Entries = $entries; Config = $configHash; Services = $services }
}

function Assert-HostSnapshot {
    $after = Get-HostSnapshot
    $beforeEntries = @($before.Entries | Where-Object { $_.Name -cne $product -and $_.Name -cne $control })
    $afterEntries = @($after.Entries | Where-Object { $_.Name -cne $product -and $_.Name -cne $control })
    if ($after.Registry -cne $before.Registry -or $after.Config -cne $before.Config -or
        ($after.Services -join [char]10) -cne ($before.Services -join [char]10) -or
        (ConvertTo-Json -InputObject $beforeEntries -Compress) -cne (ConvertTo-Json -InputObject $afterEntries -Compress)) {
        throw 'The WSL settings, services or registrations outside the test scope changed.'
    }
    "PASS host registry=$($after.Registry) wslconfig=$($after.Config) other-registrations=$($afterEntries.Count)"
    $after.Services
}

function Assert-WslState {
    param([bool]$ProductRunning, [bool]$ControlRunning)
    $listing = @(Get-WslListing)
    $others = @(Get-OtherRows $listing | Sort-Object -CaseSensitive)
    $expected = @(Get-OtherRows $initialListing | Sort-Object -CaseSensitive)
    $productState = if ($ProductRunning) { 'Running' } else { 'Stopped' }
    $controlState = if ($ControlRunning) { 'Running' } else { 'Stopped' }
    if (($others -join [char]10) -cne ($expected -join [char]10) -or
        -not ($listing -cmatch "^\s+$([regex]::Escape($product))\s+$productState\s+2\s*$") -or
        -not ($listing -cmatch "^\s+$([regex]::Escape($control))\s+$controlState\s+2\s*$")) {
        throw "Unexpected WSL state.$([char]10)$($listing -join [char]10)"
    }
    $listing
}

function Assert-ProductStopped {
    $state = & $Dotnet $assembly test-wsl verify | ConvertFrom-Json
    if ($state.distribution -cne $product -or $state.state -cne 'Stopped' -or
        (Test-Path -LiteralPath (Join-Path $repo '.runtime/P1-03/active-run.json'))) {
        throw 'The product fixture is not verified stopped without an active generation.'
    }
}

function Get-ControlSample {
    param([string]$Phase, [uint64]$AfterTick, [string]$ExpectedNet)
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        $lines = @(& $Dotnet $assembly test-control-wsl sample)
        $tickLine = $lines -cmatch '^CONTROL tick=([0-9]+) held=1 business=4 dns=4 uid=20001$'
        $netLine = $lines -cmatch '^CONTROL_NET net:\[[0-9]+\]$'
        if ($tickLine.Count -ne 1 -or $netLine.Count -ne 1 -or $lines -cnotcontains 'PRODUCT_HITS 0') {
            throw "The independent fixture has incomplete positive or endpoint observations. $lines"
        }
        $tick = [uint64]([regex]::Match($tickLine[0], 'tick=([0-9]+)').Groups[1].Value)
        $net = $netLine[0].Substring('CONTROL_NET '.Length)
        if ($ExpectedNet -and $net -cne $ExpectedNet) {
            throw 'The independent fixture changed network namespace.'
        }
        if ($tick -gt $AfterTick) {
            return [pscustomobject]@{ Tick = $tick; Net = $net; Evidence = "$Phase $($tickLine[0]) $($netLine[0]) PRODUCT_HITS 0" }
        }
        Start-Sleep -Milliseconds 200
    }
    throw "The independent fixture did not complete a new sample for $Phase."
}

function Invoke-OfflineCycle {
    param([string]$Phase, [string]$PreviousGeneration, [pscustomobject]$PreviousSample)
    Assert-ProductStopped
    $lines = @(& $Dotnet $assembly test-wsl start-offline)
    try {
        Write-Host "CASE $Phase"
        $lines | Write-Host
        $verified = [Array]::IndexOf($lines, 'VERIFIED namespaces identity handles channels')
        $probe = [Array]::IndexOf($lines, 'OFFLINE_PROBE workload=8:EPERM child=8:EPERM')
        $tasks = @($lines -cmatch '^TASK (workload|child) [0-9]+ net:\[[0-9]+\] .* fds=0,1,2:null$')
        $maps = @($lines -cmatch '^IDMAP (workload|child) user:\[[0-9]+\] uid=20001:20001 gid=20001:20001$')
        $outside = @($lines -cmatch '^OUTSIDE net:\[[0-9]+\] ')
        $ready = @($lines -cmatch '^READY [0-9a-f]{32}$')
        $taskNet = if ($tasks.Count -eq 2) { $tasks[0].Split(' ')[3] }
        if ($verified -lt 0 -or $probe -le $verified -or $ready.Count -ne 1 -or
            [Array]::IndexOf($lines, $ready[0]) -le $probe -or $ready[0].Substring(6) -ceq $PreviousGeneration -or
            $tasks.Count -ne 2 -or $tasks[0] -cnotlike 'TASK workload *' -or $tasks[1] -cnotlike 'TASK child *' -or
            $maps.Count -ne 2 -or $maps[0] -cnotlike 'IDMAP workload *' -or $maps[1] -cnotlike 'IDMAP child *' -or
            [Array]::IndexOf($lines, $tasks[0]) -le $verified -or [Array]::IndexOf($lines, $tasks[1]) -ge $probe -or
            $taskNet -cne $tasks[1].Split(' ')[3] -or $taskNet -ceq $PreviousSample.Net -or
            $outside.Count -ne 1 -or $outside[0].Split(' ')[1] -cne $PreviousSample.Net -or
            $lines -cnotcontains 'CGROUP shared controllers unchanged') {
            throw 'The live guarded workload and the independent endpoint namespace were not verified.'
        }
        Assert-WslState -ProductRunning $true -ControlRunning $true | Write-Host
        $running = Get-ControlSample "$Phase-running" $PreviousSample.Tick $PreviousSample.Net
        Write-Host $running.Evidence
    }
    finally {
        & $Dotnet $assembly test-wsl stop | Write-Host
    }
    Assert-ProductStopped
    Assert-WslState -ProductRunning $false -ControlRunning $true | Write-Host
    $stopped = Get-ControlSample "$Phase-stopped" $running.Tick $running.Net
    Write-Host $stopped.Evidence
    return [pscustomobject]@{ Generation = $ready[0].Substring(6); Control = $stopped }
}

function Assert-IsolationRefused {
    $PSNativeCommandUseErrorActionPreference = $false
    $lines = @(& $Dotnet $assembly test-wsl start-offline namespace 2>&1)
    $exit = $LASTEXITCODE
    $result = $lines -join [char]10
    if ($exit -ne 1 -or $result -cnotmatch '(?m)^REFUSED namespace\b' -or
        $result -cmatch '(?m)^(READY |TASK |OFFLINE_PROBE |VERIFIED )') {
        if ($exit -eq 0) {
            & $Dotnet $assembly test-wsl stop | Write-Host
        }
        throw "Unexpected isolation failure result (exit $exit). $result"
    }
    $result
    "PASS isolation preparation refused before workload (exit $exit)"
}

Push-Location $repo
try {
    $product = (& $Dotnet $assembly test-wsl verify | ConvertFrom-Json).distribution
    Assert-ProductStopped
    $initialListing = @(Get-WslListing)
    $before = Get-HostSnapshot
    & wsl.exe --version
    'CASE baseline'
    $initialListing
    $control = (& $Dotnet $assembly test-control-wsl provision | ConvertFrom-Json).distribution
    Assert-WslState -ProductRunning $false -ControlRunning $false
    & $Dotnet $assembly test-control-wsl start
    try {
        $baseline = Get-ControlSample 'before-product-start' 0 ''
        $baseline.Evidence
        Assert-WslState -ProductRunning $false -ControlRunning $true
        $cold = Invoke-OfflineCycle 'cold' '' $baseline
        $restart = Invoke-OfflineCycle 'restart' $cold.Generation $cold.Control
        'CASE isolation-refusal'
        Assert-IsolationRefused
        Assert-ProductStopped
        Assert-WslState -ProductRunning $false -ControlRunning $true
        (Get-ControlSample 'after-isolation-refusal' $restart.Control.Tick $restart.Control.Net).Evidence
    }
    finally {
        & $Dotnet $assembly test-control-wsl stop
    }
    $controlState = & $Dotnet $assembly test-control-wsl verify | ConvertFrom-Json
    if ($controlState.distribution -cne $control -or $controlState.state -cne 'Stopped' -or
        (Test-Path -LiteralPath (Join-Path $repo '.runtime/P1-05/control/control-run.json'))) {
        throw 'The independent fixture was not verified stopped after the test.'
    }
    'CASE final'
    Assert-ProductStopped
    Assert-WslState -ProductRunning $false -ControlRunning $false
    Assert-HostSnapshot
    'PASS offline business, DNS and scoped lifecycle'
}
finally {
    Pop-Location
}
