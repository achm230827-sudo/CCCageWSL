#Requires -Version 7.4

param([switch]$Offline, [switch]$Business, [switch]$BusinessDns, [switch]$Permit, [switch]$Online, [switch]$Isolation,
    [switch]$Management, [switch]$DnsFault, [switch]$Resources, [switch]$HostRoute)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = Split-Path -Parent $PSScriptRoot
$cache = Join-Path $repo '.artifacts/P1-04'
$archive = Join-Path $cache 'zig-x86_64-windows-0.15.2.zip'
$expectedHash = '3a0ed1e8799a2f8ce2a6e6290a9ff22e6906f8227865911fb7ddedc3cc14cb0c'
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $expectedHash) {
    throw 'The Zig archive does not match the pinned Windows x64 SHA-256.'
}

$zig = Join-Path $cache 'zig-x86_64-windows-0.15.2/zig.exe'
if (-not (Test-Path -LiteralPath $zig -PathType Leaf)) {
    tar.exe -xf $archive -C $cache
}
if ((& $zig version) -cne '0.15.2') {
    throw 'Expected Zig 0.15.2.'
}

$env:ZIG_GLOBAL_CACHE_DIR = Join-Path $cache 'zig-global-cache'
$env:ZIG_LOCAL_CACHE_DIR = Join-Path $cache 'zig-local-cache'
foreach ($program in 'gate', 'workload') {
    $source = Join-Path $repo "fixtures/p1-04/$program.c"
    $destination = Join-Path $cache $program
    & $zig cc -target x86_64-linux-musl -static -std=c17 -O2 -Wall -Wextra -Werror -o $destination $source
}

if ($Offline) {
    $offlineCache = Join-Path $repo '.artifacts/P1-05'
    New-Item -ItemType Directory -Path $offlineCache -Force | Out-Null
    $source = Join-Path $repo 'fixtures/p1-05/network.c'
    $flags = @('-target', 'x86_64-linux-musl', '-static', '-std=c17', '-O2', '-Wall', '-Wextra', '-Werror')
    & $zig cc @flags -DCONTROL -o (Join-Path $offlineCache 'control') $source
    & $zig cc @flags -o (Join-Path $offlineCache 'probe') $source
}

if ($Business -or $BusinessDns -or $Permit -or $Online -or $Isolation -or $Management -or $DnsFault -or $Resources -or $HostRoute) {
    $businessCache = Join-Path $repo '.artifacts/P1-10'
    New-Item -ItemType Directory -Path $businessCache -Force | Out-Null
    foreach ($program in 'relay', 'probe') {
        $source = Join-Path $repo "fixtures/p1-10/$program.c"
        & $zig cc -target x86_64-linux-musl -static -std=c17 -O2 -Wall -Wextra -Werror -o (Join-Path $businessCache $program) $source
    }
    if ($BusinessDns -or $Permit) {
        $dnsCache = Join-Path $repo '.artifacts/P1-11'
        New-Item -ItemType Directory -Path $dnsCache -Force | Out-Null
        $source = Join-Path $repo 'fixtures/p1-10/probe.c'
        & $zig cc -target x86_64-linux-musl -static -std=c17 -O2 -Wall -Wextra -Werror -DBUSINESS_DNS -o (Join-Path $dnsCache 'probe') $source
    }
    if ($Permit) {
        $permitCache = Join-Path $repo '.artifacts/P1-12'
        New-Item -ItemType Directory -Path $permitCache -Force | Out-Null
        $source = Join-Path $repo 'fixtures/p1-10/probe.c'
        & $zig cc -target x86_64-linux-musl -static -std=c17 -O2 -Wall -Wextra -Werror -DBUSINESS_DNS -DEGRESS_PERMIT -o (Join-Path $permitCache 'probe') $source
    }
    if ($Online -or $Isolation -or $Management) {
        $onlineCache = Join-Path $repo '.artifacts/P1-13'
        New-Item -ItemType Directory -Path $onlineCache -Force | Out-Null
        $source = Join-Path $repo 'fixtures/p1-10/probe.c'
        $flags = @('-target', 'x86_64-linux-musl', '-static', '-std=c17', '-O2', '-Wall', '-Wextra', '-Werror')
        & $zig cc @flags -DBUSINESS_DNS -DONLINE_ACCEPTANCE -o (Join-Path $onlineCache 'probe') $source
        & $zig cc @flags -o (Join-Path $onlineCache 'protected') (Join-Path $repo 'fixtures/p1-13/protected.c')
    }
    if ($Isolation -or $Management) {
        $isolationCache = Join-Path $repo '.artifacts/P1-14'
        New-Item -ItemType Directory -Path $isolationCache -Force | Out-Null
        & $zig cc @flags -DBUSINESS_DNS -DONLINE_ACCEPTANCE -DISOLATION_ACCEPTANCE -o (Join-Path $isolationCache 'probe') $source
        & $zig cc @flags -o (Join-Path $isolationCache 'interop-trace') (Join-Path $repo 'fixtures/p1-14/interop-trace.c')
        & $zig cc -target x86_64-windows-gnu -O2 -Wall -Wextra -Werror -o (Join-Path $isolationCache 'windows-marker.exe') (Join-Path $repo 'fixtures/p1-14/windows-marker.c')
    }
    if ($Management) {
        $managementCache = Join-Path $repo '.artifacts/P1-15'
        New-Item -ItemType Directory -Path $managementCache -Force | Out-Null
        & $zig cc @flags -DBUSINESS_DNS -DONLINE_ACCEPTANCE -DISOLATION_ACCEPTANCE -DMANAGEMENT_ACCEPTANCE -o (Join-Path $managementCache 'probe') $source
    }
    if ($DnsFault) {
        $dnsFaultCache = Join-Path $repo '.artifacts/P1-16'
        New-Item -ItemType Directory -Path $dnsFaultCache -Force | Out-Null
        $source = Join-Path $repo 'fixtures/p1-10/probe.c'
        & $zig cc -target x86_64-linux-musl -static -std=c17 -O2 -Wall -Wextra -Werror -DBUSINESS_DNS -DEGRESS_PERMIT -DDNS_FAULT_ACCEPTANCE -o (Join-Path $dnsFaultCache 'probe') $source
    }
    if ($Resources) {
        $resourceCache = Join-Path $repo '.artifacts/P1-17'
        New-Item -ItemType Directory -Path $resourceCache -Force | Out-Null
        $source = Join-Path $repo 'fixtures/p1-10/probe.c'
        & $zig cc -target x86_64-linux-musl -static -std=c17 -O2 -Wall -Wextra -Werror -DBUSINESS_DNS -DEGRESS_PERMIT -DRESOURCE_SAMPLING -o (Join-Path $resourceCache 'probe') $source
    }
    if ($HostRoute) {
        $routeCache = Join-Path $repo '.artifacts/P1-18'
        New-Item -ItemType Directory -Path $routeCache -Force | Out-Null
        $source = Join-Path $repo 'fixtures/p1-10/probe.c'
        & $zig cc -target x86_64-linux-musl -static -std=c17 -O2 -Wall -Wextra -Werror -DBUSINESS_DNS -DEGRESS_PERMIT -DHOST_ROUTE_ACCEPTANCE -o (Join-Path $routeCache 'probe') $source
    }
}
