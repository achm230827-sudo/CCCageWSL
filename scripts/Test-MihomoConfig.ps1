#Requires -Version 7.4

param([string]$Dotnet = 'dotnet')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = Split-Path -Parent $PSScriptRoot
$cache = Join-Path $repo '.artifacts/P1-07'
$archive = Join-Path $cache 'mihomo-windows-amd64-v1-v1.19.34.zip'
$expectedHash = '703e325bfeee582f874b06d054eaae55ab7c194645d1835411685aafa85da5ea'
$executable = Join-Path $cache 'mihomo.exe'
$checks = Join-Path $repo 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'

if (-not (Test-Path -LiteralPath $checks -PathType Leaf)) {
    throw 'Build CCCageWSL.slnx in Release before running the Mihomo configuration tests.'
}
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $expectedHash) {
    throw 'The Mihomo archive does not match the pinned Windows x64 SHA-256.'
}

$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    $entries = @($zip.Entries | Where-Object { $_.Name -clike 'mihomo*.exe' })
    if ($entries.Count -ne 1) {
        throw 'The pinned archive should contain one Mihomo executable.'
    }
    $entry = $entries[0]
    $stream = $entry.Open()
    try {
        $imageHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))
    }
    finally {
        $stream.Dispose()
    }
    if (-not (Test-Path -LiteralPath $executable -PathType Leaf) -or (Get-FileHash -LiteralPath $executable).Hash -ine $imageHash) {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $executable, $true)
    }
}
finally {
    $zip.Dispose()
}
if ((Get-FileHash -LiteralPath $executable).Hash -ine $imageHash) {
    throw 'The executable does not match the pinned archive entry.'
}

$version = @(& $executable -v)
if (-not ($version -cmatch '^Mihomo Meta v?1\.19\.34 windows amd64\b')) {
    throw 'Expected the pinned Mihomo 1.19.34 Windows x64 version.'
}
$version
"PASS pinned Mihomo archive and executable ($imageHash)"

$testHome = Join-Path $cache "check-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $testHome | Out-Null
& $Dotnet $checks mihomo (Join-Path $repo 'fixtures/p1-06') $executable $testHome
if (Get-ChildItem -LiteralPath $testHome -Force) {
    throw 'The config-check-only run wrote data to its test home.'
}
'PASS Mihomo configuration checks left the test home empty'
