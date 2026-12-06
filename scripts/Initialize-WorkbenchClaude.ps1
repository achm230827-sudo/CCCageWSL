#Requires -Version 7.4

param([string]$Dotnet = 'dotnet', [switch]$FetchPackages)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$Dotnet = (Get-Command $Dotnet -CommandType Application).Source
$cache = Join-Path $repository '.artifacts/P3-08'
$apk = Join-Path $cache 'apk'
[IO.Directory]::CreateDirectory($apk) | Out-Null
$release = @(Get-Content -LiteralPath (Join-Path $repository 'fixtures/p3-08/releases.lock'))
if ($release[0] -cnotmatch '^claude-linux-x64-musl (\d+\.\d+\.\d+) (\d+) ([0-9a-f]{64})$') {
    throw 'Invalid Claude Code release lock.'
}
$version = $Matches[1]
$binarySize = [long]$Matches[2]
$binaryHash = $Matches[3]

function Confirm-Artifact([string]$Path, [string]$Url, [string]$Hash) {
    if ($FetchPackages -and -not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        $download = "$Path.download"
        curl.exe --fail --silent --show-error --retry 2 --proto '=https' $Url -o $download
        if ((Get-FileHash -LiteralPath $download).Hash -ine $Hash) { throw 'Downloaded package SHA-256 does not match the lock.' }
        Move-Item -LiteralPath $download -Destination $Path
    }
    if ((Get-FileHash -LiteralPath $Path).Hash -ine $Hash) { throw 'Cached package SHA-256 does not match the lock.' }
}

$binary = Join-Path $cache 'claude-linux-x64-musl'
Confirm-Artifact $binary "https://downloads.claude.ai/claude-code-releases/$version/linux-x64-musl/claude" $binaryHash
if ((Get-Item -LiteralPath $binary).Length -ne $binarySize) { throw 'Unexpected Claude Code package size.' }
foreach ($entry in ($release | Select-Object -Skip 1)) {
    if ($entry -cnotmatch '^([a-zA-Z0-9_.+-]+\.apk) ([0-9a-f]{64})$') { throw 'Invalid signed Alpine dependency lock.' }
    $filename = $Matches[1]
    Confirm-Artifact (Join-Path $apk $filename) "https://dl-cdn.alpinelinux.org/alpine/v3.24/main/x86_64/$filename" $Matches[2]
}

Push-Location -LiteralPath $repository
try {
    & $Dotnet 'src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll' test-wsl claude-prepare
}
finally { Pop-Location }
