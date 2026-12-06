#Requires -Version 7.4

param([string]$Dotnet = 'dotnet', [switch]$FetchPackages)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$cache = Join-Path $repository '.artifacts/P3-07/packages'
$null = [IO.Directory]::CreateDirectory($cache)
$manifest = Get-Content -LiteralPath (Join-Path $repository 'fixtures/p3-07/packages.lock')
foreach ($line in $manifest) {
    if ($line -cnotmatch '^(main|community) ([a-zA-Z0-9_.+-]+\.apk) ([0-9a-f]{64})$') {
        throw 'Invalid P3-07 package lock.'
    }
    $packagePath = Join-Path $cache $Matches[2]
    $expected = $Matches[3]
    if ($FetchPackages -and -not (Test-Path -LiteralPath $packagePath -PathType Leaf)) {
        $uri = "https://dl-cdn.alpinelinux.org/alpine/v3.24/$($Matches[1])/x86_64/$($Matches[2])"
        $stagingPath = "$packagePath.download"
        curl.exe --fail --silent --show-error --retry 2 --proto '=https' $uri -o $stagingPath
        if ((Get-FileHash -LiteralPath $stagingPath).Hash -ine $expected) {
            throw "Pinned package hash mismatch for $($Matches[2])."
        }
        Move-Item -LiteralPath $stagingPath -Destination $packagePath
    }
    if ((Get-FileHash -LiteralPath $packagePath).Hash -ine $expected) {
        throw "Pinned package hash mismatch for $($Matches[2])."
    }
}
Push-Location -LiteralPath $repository
try {
    & $Dotnet 'src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll' test-wsl browser-prepare
}
finally { Pop-Location }
