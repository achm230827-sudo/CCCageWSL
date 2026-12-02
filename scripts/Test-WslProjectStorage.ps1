#Requires -Version 7.4

param([string]$Dotnet = 'dotnet', [switch]$StorageRecovery)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:WSL_UTF8 = '1'
$repo = Split-Path -Parent $PSScriptRoot
$assembly = Join-Path $repo 'src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll'
$checks = Join-Path $repo 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
. (Join-Path $PSScriptRoot 'WslHostSnapshot.ps1')

function New-ProjectArchive {
    param([string]$Path, [System.Collections.IDictionary]$Files, [string]$Link, [string]$EmptyDirectory)
    $writer = [System.Formats.Tar.TarWriter]::new([IO.File]::Create($Path))
    try {
        if ($EmptyDirectory) {
            $writer.WriteEntry([System.Formats.Tar.UstarTarEntry]::new('Directory', $EmptyDirectory))
        }
        foreach ($name in $Files.Keys) {
            $entry = [System.Formats.Tar.UstarTarEntry]::new('RegularFile', $name)
            $entry.Mode = if ($name -ceq 'tree/tool') { 448 } else { 384 }
            $bytes = if ($Files[$name] -is [byte[]]) { $Files[$name] } else { [Text.Encoding]::UTF8.GetBytes($Files[$name]) }
            $entry.DataStream = [IO.MemoryStream]::new([byte[]]$bytes)
            try { $writer.WriteEntry($entry) } finally { $entry.DataStream.Dispose() }
        }
        if ($Link) {
            $entry = [System.Formats.Tar.UstarTarEntry]::new('SymbolicLink', $Link)
            $entry.LinkName = '../synthetic-canary'
            $writer.WriteEntry($entry)
        }
    }
    finally { $writer.Dispose() }
}

function Assert-Contents {
    param([string]$Path, [System.Collections.IDictionary]$Files, [string[]]$Directories = @())
    $reader = [System.Formats.Tar.TarReader]::new([IO.File]::OpenRead($Path))
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $seenDirectories = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    try {
        while ($null -ne ($entry = $reader.GetNextEntry())) {
            if ($entry.EntryType -eq 'Directory') {
                $name = $entry.Name.TrimEnd('/')
                if ($Files.Count -eq 0 -and $Directories.Count -eq 0 -and $name -ceq '.') { continue }
                if ($name -cnotin $Directories -or -not $seenDirectories.Add($name) -or [int]$entry.Mode -ne 448) {
                    throw "Unexpected directory $($entry.Name) in the selected export."
                }
                continue
            }
            if ($entry.EntryType -ne 'RegularFile' -or -not $Files.Contains($entry.Name) -or -not $seen.Add($entry.Name)) {
                throw "Unexpected file $($entry.Name) in the selected export."
            }
            $expected = if ($Files[$entry.Name] -is [byte[]]) { $Files[$entry.Name] } else { [Text.Encoding]::UTF8.GetBytes($Files[$entry.Name]) }
            $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($entry.DataStream))
            $mode = if ($entry.Name -ceq 'tree/tool') { 448 } else { 384 }
            if ($hash -cne [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]$expected)) -or
                [int]$entry.Mode -ne $mode) {
                throw "Unexpected contents or permissions for $($entry.Name) in the selected export."
            }
        }
    }
    finally { $reader.Dispose() }
    if ($seen.Count -ne $Files.Count -or $seenDirectories.Count -ne $Directories.Count) {
        throw 'The selected export is missing expected files or directories.'
    }
}

function Assert-Denied {
    param([string]$Reason, [string[]]$Arguments, [int]$ExitCode = 1)
    $PSNativeCommandUseErrorActionPreference = $false
    $result = (& $Dotnet $assembly test-wsl project @Arguments 2>&1) -join [char]10
    if ($LASTEXITCODE -ne $ExitCode -or $result -cnotmatch $Reason) {
        throw "Expected project refusal $Reason. Exit $LASTEXITCODE. $result"
    }
    "REFUSED $($Arguments[0]) exit=$ExitCode $Reason"
}

function Assert-WslState {
    param([bool]$ProductRunning, [bool]$ControlRunning)
    $expected = $listing
    if ($ProductRunning) {
        $expected = $expected -creplace "($([regex]::Escape($product))\s+)Stopped", '${1}Running'
    }
    if ($ControlRunning) {
        $expected = $expected -creplace "($([regex]::Escape($control))\s+)Stopped", '${1}Running'
    }
    if (((Get-WslListing) -join [char]10) -cne ($expected -join [char]10)) {
        throw 'Unexpected WSL state during the project storage test.'
    }
}

function Sample-Control {
    param([string]$Label, [bool]$ProductRunning = $false)
    Assert-WslState $ProductRunning $true
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        $lines = @(& $Dotnet $assembly test-control-wsl sample)
        $tick = @($lines -cmatch '^CONTROL tick=[0-9]+ held=1 business=4 dns=4 uid=20001$')
        $net = @($lines -cmatch '^CONTROL_NET net:\[[0-9]+\]$')
        if ($tick.Count -ne 1 -or $net.Count -ne 1 -or $lines -cnotcontains 'PRODUCT_HITS 0' -or
            ($script:controlNet -and $net[0] -cne $script:controlNet)) {
            throw "The independent project's continuity or endpoint evidence changed. $lines"
        }
        $number = [uint64]([regex]::Match($tick[0], 'tick=([0-9]+)').Groups[1].Value)
        if ($number -gt $script:controlTick) {
            $script:controlNet = $net[0]
            $script:controlTick = $number
            "CONTROL $Label $($tick[0].Substring(8)) $($net[0]) PRODUCT_HITS 0"
            return
        }
        Start-Sleep -Milliseconds 200
    }
    throw "The independent WSL did not complete a new sample for $Label."
}

Push-Location $repo
try {
    $productReport = & $Dotnet $assembly test-wsl verify | ConvertFrom-Json
    $controlReport = & $Dotnet $assembly test-control-wsl verify | ConvertFrom-Json
    $product = $productReport.distribution
    $control = $controlReport.distribution
    $receipts = '.runtime/P1-03/active-run.json', '.runtime/P1-05/control/control-run.json'
    if ($product -ceq $control -or ($receipts | Where-Object { Test-Path -LiteralPath $_ })) {
        throw 'The two project WSL fixtures must be distinct and stopped without a live receipt.'
    }
    $recordHash = (Get-FileHash -LiteralPath $productReport.recordPath).Hash
    $disk = (Get-Content -Raw -LiteralPath $productReport.recordPath | ConvertFrom-Json).registration.disk
    "DISK ext4.vhdx volume=$($disk.volumeSerial) file=$($disk.fileIndex)"
    $listing = @(Get-WslListing)
    $baseline = Get-HostSnapshot | ConvertTo-Json -Depth 8 -Compress
    & wsl.exe --version
    $listing

    $suffix = [guid]::NewGuid().ToString('N').Substring(0, 12)
    $fixturePhase = if ($StorageRecovery) { 'P2-06' } else { 'P2-01' }
    $prefix = if ($StorageRecovery) { 'p206' } else { 'p201' }
    $project = "$prefix-$suffix-main"
    $neighbor = "$prefix-$suffix-neighbor"
    $empty = "$prefix-$suffix-empty"
    $rejected = "$prefix-$suffix-rejected"
    $windows = (New-Item -ItemType Directory -Path ".runtime/$fixturePhase/$suffix" -Force).FullName
    "FIXTURE .runtime/$fixturePhase/$suffix"
    $source, $neighborSource, $beforeNeighbor, $afterNeighbor, $output, $denied, $badPath, $badLink, $emptyTar =
        'source', 'neighbor', 'neighbor-before', 'neighbor-after', 'selected', 'denied', 'escape', 'link', 'empty' |
        ForEach-Object { Join-Path $windows "$_.tar" }
    $files = [ordered]@{ 'seed.txt' = "$prefix-selected-project`n"; '.gitignore' = "build/`n"; 'tree/tool' = [byte[]](0, 1, 255, 13, 10) }
    $canary = [ordered]@{ 'seed.txt' = "p201-neighbor-only`n"; 'neighbor.txt' = "untouched`n" }
    New-ProjectArchive $source $files -EmptyDirectory 'empty'
    New-ProjectArchive $neighborSource $canary
    New-ProjectArchive $badPath ([ordered]@{ '../neighbor.txt' = 'synthetic canary' })
    New-ProjectArchive $badLink ([ordered]@{}) 'link'
    $sourceHash = (Get-FileHash -LiteralPath $source).Hash
    $neighborHash = (Get-FileHash -LiteralPath $neighborSource).Hash
    $junction = Join-Path $windows 'alias'
    $aliasTarget = (New-Item -ItemType Directory -Path (Join-Path $windows 'alias-target')).FullName
    Copy-Item -LiteralPath $source -Destination $aliasTarget
    New-Item -ItemType Junction -Path $junction -Target $aliasTarget | Out-Null

    $script:controlTick = 0
    $script:controlNet = ''
    $controlStarted = $false
    $productStarted = $false
    try {
        & $Dotnet $assembly test-control-wsl start
        $controlStarted = $true
        Sample-Control baseline
        & $Dotnet $assembly test-wsl project import $project $source
        & $Dotnet $assembly test-wsl project import $neighbor $neighborSource
        & $Dotnet $assembly test-wsl project export $neighbor $beforeNeighbor
        Assert-Contents $beforeNeighbor $canary
        Sample-Control import

        Assert-Denied 'archive.tar' @('import', $project) 2
        Assert-Denied 'explicit project ID' @('export', '../neighbor', $denied)
        Assert-Denied 'already exists' @('import', $project, $neighborSource)
        Assert-Denied 'already exists' @('export', $project, $neighborSource)
        Assert-Denied 'leaves the project' @('import', $rejected, $badPath)
        Assert-Denied 'ordinary files and directories' @('import', $rejected, $badLink)
        Assert-Denied 'crosses a reparse point' @('import', $rejected, (Join-Path $junction 'source.tar'))
        Assert-Denied 'crosses a reparse point' @('export', $project, (Join-Path $junction 'denied.tar'))
        Assert-Denied 'selected project is absent' @('export', $rejected, $denied)

        $previous = $null
        foreach ($phase in 'written', 'retained') {
            $lines = @(& $Dotnet $assembly test-wsl project probe $project)
            $productStarted = $true
            $lines
            $ready = @($lines -cmatch '^READY [0-9a-f]{32}$')
            $mount = @($lines -cmatch "^PROJECT_MOUNT $project ext4 inode=[0-9]+$")
            $saved = @($lines -cmatch "^PROJECT_FILE (workload|child) $phase inode=[0-9]+ sha256=[0-9a-f]{64}$")
            $config = @($lines -cmatch "^PROJECT_CONFIG (workload|child) $phase inode=[0-9]+ sha256=[0-9a-f]{64}$")
            $maps = @($lines -cmatch '^IDMAP (workload|child) .* uid=20001:20001 gid=20001:20001$')
            $objects = $saved + $config
            if ($ready.Count -ne 1 -or $mount.Count -ne 1 -or $saved.Count -ne 2 -or $maps.Count -ne 2 -or
                ($StorageRecovery -and $config.Count -ne 2) -or
                $lines -cnotcontains 'VERIFIED namespaces identity handles channels' -or
                $lines -cnotcontains 'PROJECT_BOUNDARY workload=closed child=closed' -or
                ($previous -and ($ready[0] -ceq $previous.Ready -or $mount[0] -cne $previous.Mount -or
                    (($objects -creplace ' retained ', ' written ') -join [char]10) -cne $previous.Files))) {
                throw 'The actual managed user and persisted project object were not verified across the two launches.'
            }
            if ($phase -ceq 'written') {
                Assert-Denied 'already running' @('export', $project, $denied)
                $previous = @{ Ready = $ready[0]; Mount = $mount[0]; Files = $objects -join [char]10 }
            }
            Sample-Control "$phase-running" $true
            & $Dotnet $assembly test-wsl stop
            $productStarted = $false
            & $Dotnet $assembly test-wsl verify
            Sample-Control "$phase-stopped"
        }

        $files['.p201-workload'] = "workload saved by uid 20001`n"
        $files['.p201-child'] = "child saved by uid 20001`n"
        if ($StorageRecovery) {
            foreach ($role in 'workload', 'child') {
                $files[".p206-$role.json"] = (ConvertTo-Json -InputObject ([ordered]@{ role = $role; uid = 20001; offline = $true }) -Compress) + "`n"
            }
            Assert-Denied 'already exists' @('import', $neighbor, $source)
            Assert-Denied 'archive.tar' @('export', $project) 2
            'PASS retained project and both configuration objects after targeted restart'
        }
        & $Dotnet $assembly test-wsl project export $project $output
        Assert-Contents $output $files @('empty', 'tree')
        & $Dotnet $assembly test-wsl project export $neighbor $afterNeighbor
        Assert-Contents $afterNeighbor $canary
        $neighborBeforeHash = (Get-FileHash -LiteralPath $beforeNeighbor).Hash
        if ((Get-FileHash -LiteralPath $afterNeighbor).Hash -cne $neighborBeforeHash -or
            (Get-FileHash -LiteralPath $source).Hash -cne $sourceHash -or
            (Get-FileHash -LiteralPath $neighborSource).Hash -cne $neighborHash -or
            (Get-FileHash -LiteralPath (Join-Path $aliasTarget 'source.tar')).Hash -cne $sourceHash -or
            (Test-Path -LiteralPath $denied) -or (Test-Path -LiteralPath (Join-Path $aliasTarget 'denied.tar'))) {
            throw 'A non-selected Linux or Windows target changed, or a refused output was created.'
        }
        "ARCHIVES selected=$((Get-FileHash -LiteralPath $output).Hash) neighbor-before-after=$neighborBeforeHash"
        "SOURCES selected-unchanged=$sourceHash neighbor-unchanged=$neighborHash"
        Sample-Control export

        & $Dotnet $assembly test-wsl project create $empty
        & $Dotnet $assembly test-wsl project export $empty $emptyTar
        Assert-Contents $emptyTar ([ordered]@{})
        'PASS explicit empty project and empty tar'

        if ($StorageRecovery) {
            $shared = [Collections.Generic.List[string]]::new()
            & $Dotnet $checks wsl-share-recovery ([guid]::NewGuid().ToString('N')) 2>&1 | ForEach-Object {
                $line = [string]$_
                $shared.Add($line)
                $line
            }
            $mounts = @($shared -cmatch '^P203_MOUNT .* /share rw,nosuid,nodev,noexec.* - fuse\.cccage-share ')
            $generations = @($shared -cmatch '^READY [0-9a-f]{32}$' | Sort-Object -Unique)
            $maps = @($shared -cmatch '^IDMAP (workload|child) .* uid=20001:20001 gid=20001:20001$')
            $controls = @($shared -cmatch '^CONTROL tick=[0-9]+ held=1 business=4 dns=4 uid=20001$')
            $controlNets = @($shared -cmatch '^CONTROL_NET net:\[[0-9]+\]$')
            if ($mounts.Count -ne 3 -or $generations.Count -ne 3 -or $maps.Count -ne 6 -or
                @($shared -ceq 'P203_WORKLOAD_OK').Count -ne 3 -or @($shared -ceq 'SHARE_START directory=Allowed').Count -ne 3 -or
                @($shared -cmatch '^P206_RECHECK .* mount=absent ').Count -ne 4 -or
                $controls.Count -ne 4 -or $controlNets.Count -ne 4 -or @($controlNets -cne $script:controlNet).Count -ne 0 -or
                @($shared -ceq 'PRODUCT_HITS 0').Count -ne 4 -or
                $shared -cnotcontains 'PASS Windows share stopped, validated on restart and kept revoked grants closed') {
                throw 'The managed share generations or their independent control evidence were incomplete.'
            }
            foreach ($sample in $controls) {
                $newTick = [uint64]([regex]::Match($sample, 'tick=([0-9]+)').Groups[1].Value)
                if ($newTick -le $script:controlTick) { throw 'The independent WSL did not complete a fresh sample.' }
                $script:controlTick = $newTick
            }
            Sample-Control share-stopped
        }
    }
    finally {
        try {
            if ($productStarted) { & $Dotnet $assembly test-wsl stop }
        }
        finally {
            if ($controlStarted) { & $Dotnet $assembly test-control-wsl stop }
            Assert-WslState $false $false
            $final = Get-HostSnapshot | ConvertTo-Json -Depth 8 -Compress
            if ($final -cne $baseline -or (Get-FileHash -LiteralPath $productReport.recordPath).Hash -cne $recordHash -or
                ($receipts | Where-Object { Test-Path -LiteralPath $_ })) {
                throw 'Final WSL settings, registration, resource record or active receipts differ from the baseline.'
            }
            $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($final)))
            Get-WslListing
            "PASS WSL before-after snapshot sha256=$digest"
        }
    }
    'PASS project storage persistence and explicit archive targets'
    if ($StorageRecovery) { 'PASS both storage modes recovered through targeted lifecycle and explicit archive targets' }
}
finally { Pop-Location }
