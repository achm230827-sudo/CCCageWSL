#Requires -Version 7.4

param([string]$Dotnet = 'dotnet')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$assemblyPath = Join-Path $PSScriptRoot '../src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll'
$managementTests = Join-Path $PSScriptRoot '../tests/CCCageWSL.Host.Management.Tests/bin/Release/net10.0/CCCageWSL.Host.Management.Tests.dll'

if (-not (Test-Path -LiteralPath $assemblyPath -PathType Leaf) -or
    -not (Test-Path -LiteralPath $managementTests -PathType Leaf)) {
    throw 'Build CCCageWSL.slnx in Release before running the host tests.'
}

function Assert-HostInvocation {
    param(
        [string]$Name,
        [string[]]$Arguments,
        [int]$ExpectedExitCode,
        [string]$ExpectedOutput
    )

    $output = (& $Dotnet $assemblyPath @Arguments 2>&1) -join "`n"
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne $ExpectedExitCode -or $output -cne $ExpectedOutput) {
        throw "$Name expected exit $ExpectedExitCode and '$ExpectedOutput'. Got exit $exitCode and '$output'."
    }

    Write-Output "PASS $Name (exit $exitCode)"
}

$status = 'CCCageWSL.Host prototype ready. Business egress unavailable.'
$usage = 'Run CCCageWSL.Host [status|serve-management|test-wsl (prepare|provision|verify)].'
Assert-HostInvocation 'default startup' @() 0 $status
Assert-HostInvocation 'status command' @('status') 0 $status
Assert-HostInvocation 'unsupported command' @('start') 2 $usage
Assert-HostInvocation 'extra argument' @('status', 'unexpected') 2 $usage

& $Dotnet $managementTests $Dotnet $assemblyPath
if ($LASTEXITCODE -ne 0) {
    throw "Host management integration tests exited with $LASTEXITCODE."
}

exit 0
