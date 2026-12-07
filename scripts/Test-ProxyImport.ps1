#Requires -Version 7.4

param([string]$Dotnet = 'dotnet')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = Split-Path -Parent $PSScriptRoot
$hostAssembly = Join-Path $repo 'src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll'
$testAssembly = Join-Path $repo 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
$fixtures = Join-Path $repo 'fixtures/p1-06'

if (-not (Test-Path -LiteralPath $hostAssembly -PathType Leaf) -or
    -not (Test-Path -LiteralPath $testAssembly -PathType Leaf)) {
    throw 'Build CCCageWSL.slnx in Release before running the proxy import tests.'
}

function Invoke-Import {
    param([string[]]$Arguments, [string]$BodyFile)
    $launch = [Diagnostics.ProcessStartInfo]::new($Dotnet)
    $launch.UseShellExecute = $false
    $launch.RedirectStandardInput = $true
    $launch.RedirectStandardOutput = $true
    $launch.RedirectStandardError = $true
    $launch.StandardOutputEncoding = [Text.Encoding]::UTF8
    $launch.StandardErrorEncoding = [Text.Encoding]::UTF8
    foreach ($argument in @($hostAssembly, 'import-proxy-nodes') + $Arguments) {
        $launch.ArgumentList.Add($argument)
    }

    $child = [Diagnostics.Process]::Start($launch)
    try {
        $stdout = $child.StandardOutput.ReadToEndAsync()
        $stderr = $child.StandardError.ReadToEndAsync()
        if ($BodyFile) {
            $body = [IO.File]::OpenRead($BodyFile)
            try {
                $body.CopyTo($child.StandardInput.BaseStream)
            }
            finally {
                $body.Dispose()
            }
        }
        $child.StandardInput.Close()
        if (-not $child.WaitForExit(10000)) {
            $child.Kill()
            throw 'The proxy import command did not exit within ten seconds.'
        }
        [pscustomobject]@{
            ExitCode = $child.ExitCode
            Output = $stdout.GetAwaiter().GetResult().Trim()
            Error = $stderr.GetAwaiter().GetResult().Trim()
        }
    }
    finally {
        $child.Dispose()
    }
}

function Assert-Preview {
    param([string]$Name, $Result, [int]$Skipped, [int]$Imported = 2, [string]$Protocols = 'ss,trojan')
    if ($Result.ExitCode -ne 0 -or $Result.Error) {
        throw "$Name preview did not succeed."
    }
    $preview = $Result.Output | ConvertFrom-Json
    if ($preview.imported -ne $Imported -or ($preview.protocols -join ',') -cne $Protocols -or
        $preview.skipped.Count -ne $Skipped -or
        ($preview.PSObject.Properties.Name -join ',') -cne 'imported,protocols,skipped' -or
        $Result.Output -cmatch 'fixture-|p106\.example|2001:db8|[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}') {
        throw "$Name preview returned unexpected fields or exposed source data."
    }
    "PASS $Name preview ($Imported nodes, $Skipped skipped, no raw fields)"
}

function Assert-ImportError {
    param([string]$Name, $Result, [string]$Code, [string]$Field)
    if ($Result.ExitCode -ne 1 -or $Result.Output -or -not $Result.Error) {
        throw "$Name did not reject the input with a diagnostic on stderr."
    }
    $diagnostic = ($Result.Error | ConvertFrom-Json).error
    if ($diagnostic.code -cne $Code -or ($Field -and $diagnostic.field -cne $Field) -or
        $Result.Error -cmatch 'fixture-|p106\.example|unavailable-provider') {
        throw "$Name returned the wrong diagnostic or exposed source data."
    }
    "PASS $Name ($Code, exit 1)"
}

& $Dotnet $testAssembly $fixtures
$local = Join-Path $fixtures 'local.yaml'
$subscription = Join-Path $fixtures 'subscription.yaml'
$chained = Join-Path $fixtures 'chained.yaml'
Assert-Preview 'local file' (Invoke-Import -Arguments @('file', $local)) 2
Assert-Preview 'subscription bytes on stdin' (Invoke-Import -Arguments @('subscription') -BodyFile $subscription) 0
Assert-Preview 'VLESS subscription bytes on stdin' (Invoke-Import -Arguments @('subscription') -BodyFile (Join-Path $fixtures 'vless.yaml')) 0 4 'vless'
Assert-ImportError 'local chained node' (Invoke-Import -Arguments @('file', $chained)) 'chained_proxy' 'dialer-proxy'
Assert-ImportError 'subscription chained node' (Invoke-Import -Arguments @('subscription') -BodyFile $chained) 'chained_proxy' 'dialer-proxy'
Assert-ImportError 'missing local file' (Invoke-Import -Arguments @('file', (Join-Path $fixtures 'unavailable-provider.yaml'))) 'file_read_failed'
if ($IsWindows) {
    Assert-ImportError 'UNC source' (Invoke-Import -Arguments @('file', '\\fixture.p106.example\share\config.yaml')) 'local_file_required'
}
$url = Invoke-Import -Arguments @('subscription', 'https://fixture.p106.example/subscription?token=fixture-url-canary')
if ($url.ExitCode -ne 2 -or $url.Output -or $url.Error -cnotmatch '^Run CCCageWSL\.Host' -or $url.Error -cmatch 'fixture-') {
    throw 'The subscription command did not reject a URL argument.'
}
'PASS subscription URL argument denied (exit 2)'
