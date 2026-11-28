#Requires -Version 7.4

param([string]$Dotnet = 'dotnet')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:WSL_UTF8 = '1'
$repo = Split-Path -Parent $PSScriptRoot
$assembly = Join-Path $repo 'src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll'
$receiptPath = Join-Path $repo '.runtime/P1-03/active-run.json'

function Assert-Rejected {
    param([string[]]$Commands, [int]$ExitCode, [string]$Reason)

    $PSNativeCommandUseErrorActionPreference = $false
    $lines = & $Dotnet $assembly @Commands 2>&1
    $exit = $LASTEXITCODE
    $output = $lines -join [char]10
    if ($exit -ne $ExitCode -or $output -notmatch $Reason -or $output -match '(?m)^READY ') {
        throw "Unexpected result for '$($Commands -join ' ')' (exit $exit). $output"
    }
    $output
    Write-Output "PASS $($Commands -join ' ') denied (exit $exit)"
}

function Get-RunningNames {
    @(wsl.exe --list --running --quiet | ForEach-Object { $_.Trim() } | Where-Object { $_ })
}

function Assert-Stopped {
    $state = & $Dotnet $assembly test-wsl verify | ConvertFrom-Json
    if ($state.distribution -cne $fixture -or $state.state -cne 'Stopped' -or
        (Test-Path -LiteralPath $receiptPath -PathType Leaf)) {
        throw 'The product fixture did not return to its verified stopped state.'
    }
}

function Invoke-GuardedCycle {
    param([switch]$CheckStopScope)

    $lines = @(& $Dotnet $assembly test-wsl start)
    try {
        $lines
        $checked = [Array]::IndexOf($lines, 'VERIFIED namespaces identity handles channels')
        $workload = @($lines -match '^TASK workload .* fds=0,1,2:null$')
        $child = @($lines -match '^TASK child .* fds=0,1,2:null$')
        $ready = @($lines -match '^READY [0-9a-f]{32}$')
        $running = @(Get-RunningNames)
        $others = @($running | Where-Object { $_ -cne $fixture } | Sort-Object)
        if ($checked -lt 0 -or $workload.Count -ne 1 -or $child.Count -ne 1 -or $ready.Count -ne 1 -or
            [Array]::IndexOf($lines, $workload[0]) -le $checked -or
            [Array]::IndexOf($lines, $child[0]) -le $checked -or
            -not ($lines -contains 'CGROUP shared controllers unchanged') -or
            $running -cnotcontains $fixture -or ($others -join [char]10) -cne ($otherRunning -join [char]10)) {
            throw 'The guarded workload or its live WSL scope did not match the expected observations.'
        }

        wsl.exe --list --verbose
        if ($CheckStopScope) {
            Assert-Rejected -Commands @('test-wsl', 'start') -ExitCode 1 -Reason 'already running'
            $original = [IO.File]::ReadAllBytes($receiptPath)
            $wrong = [Text.Encoding]::UTF8.GetString($original) | ConvertFrom-Json
            $wrong.Generation = [guid]::NewGuid().ToString('D')
            try {
                $wrong | ConvertTo-Json | Set-Content -LiteralPath $receiptPath -Encoding utf8NoBOM
                Assert-Rejected -Commands @('test-wsl', 'stop') -ExitCode 1 -Reason 'wsl\.exe --distribution exited'
                if (@(Get-RunningNames) -cnotcontains $fixture) {
                    throw 'The wrong generation affected the live fixture.'
                }
                Write-Output 'PASS wrong generation left the verified workload running'
            } finally {
                [IO.File]::WriteAllBytes($receiptPath, $original)
            }
        }
    } finally {
        & $Dotnet $assembly test-wsl stop
    }
    Assert-Stopped
}

Push-Location -LiteralPath $repo
try {
    $state = & $Dotnet $assembly test-wsl verify | ConvertFrom-Json
    $fixture = $state.distribution
    $otherRunning = @(Get-RunningNames | Where-Object { $_ -cne $fixture } | Sort-Object)
    Assert-Rejected -Commands @('test-wsl', 'stop', 'unregistered-target') -ExitCode 2 -Reason 'Run CCCageWSL.Host'
    foreach ($check in 'namespace', 'identity', 'handles', 'channels') {
        Assert-Rejected -Commands @('test-wsl', 'start', $check) -ExitCode 1 -Reason ('(?m)^REFUSED ' + $check + '\r?$')
        Assert-Stopped
    }
    Invoke-GuardedCycle -CheckStopScope
    Invoke-GuardedCycle
    Write-Output 'PASS guarded start, targeted stop and repeat'
} finally {
    Pop-Location
}
