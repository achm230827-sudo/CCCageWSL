function Assert-Admission($Endpoint, [string]$Action, [string]$Expected) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $Endpoint.pipeName, [IO.Pipes.PipeAccessRights]::ReadWrite,
        [IO.Pipes.PipeOptions]::Asynchronous, [Security.Principal.TokenImpersonationLevel]::Identification,
        [IO.HandleInheritability]::None)
    $deadline = [Threading.CancellationTokenSource]::new($timeout)
    try {
        $pipe.Connect(2000)
        $pipe.ReadMode = [IO.Pipes.PipeTransmissionMode]::Message
        $json = @{ operation = "workbench-$Action"; instanceId = $Endpoint.instanceId } | ConvertTo-Json -Compress
        $message = [Text.Encoding]::UTF8.GetBytes($json)
        $pipe.Write($message, 0, $message.Length)
        $buffer = [byte[]]::new(2048)
        $count = $pipe.ReadAsync($buffer, 0, $buffer.Length, $deadline.Token).GetAwaiter().GetResult()
        $reply = [Text.Encoding]::UTF8.GetString($buffer, 0, $count) | ConvertFrom-Json
        if (-not $pipe.IsMessageComplete -or $reply.instanceId -cne $Endpoint.instanceId -or
            $reply.action -cne $Action -or $reply.admission -cne $Expected) {
            throw "The lifecycle action $Action did not receive the expected admission $Expected."
        }
        "PASS host reported $Expected for $Action"
    }
    finally {
        $pipe.Dispose()
        $deadline.Dispose()
    }
}

function Read-VerifiedRun($Manager, [string]$Label) {
    $receipt = Get-Content -LiteralPath $productReceipt -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($receipt.RegistrationId -ne $registration -or [guid]$receipt.Generation -eq [guid]::Empty) {
        throw 'The running workbench receipt did not identify the product registration.'
    }

    $evidence = @()
    $ready = 'READY ' + ([guid]$receipt.Generation).ToString('N')
    for ($i = 0; $i -lt 55; $i++) {
        $line = Read-ServiceLine $Manager
        $evidence += $line
        if ($line -ceq $ready) { break }
    }
    $tasks = @($evidence -cmatch '^TASK (workload|child) \d+ net:\[\d+\] mnt:\[\d+\] pid:\[\d+\] ipc:\[\d+\] fds=0,1,2:null$')
    $maps = @($evidence -cmatch '^IDMAP (workload|child) user:\[\d+\] uid=20001:20001 gid=20001:20001$')
    $outside = @($evidence -cmatch '^OUTSIDE net:\[\d+\] mnt:\[\d+\] pid:\[\d+\] ipc:\[\d+\]$')
    if ($line -cne $ready -or $evidence -cnotcontains 'VERIFIED namespaces identity handles channels' -or
        $evidence -cnotcontains 'CGROUP shared controllers unchanged' -or
        $tasks.Count -ne 2 -or $maps.Count -ne 2 -or $outside.Count -ne 1) {
        throw 'The trusted startup evidence is incomplete.'
    }
    for ($i = 3; $i -le 6; $i++) {
        if ($tasks[0].Split(' ')[$i] -cne $tasks[1].Split(' ')[$i] -or
            $tasks[0].Split(' ')[$i] -ceq $outside[0].Split(' ')[$i - 2]) {
            throw 'The actual workload or child did not share the expected private namespace.'
        }
    }
    if (@($evidence -cmatch '^NoNewPrivs:\s+1$').Count -ne 2 -or
        @($evidence -cmatch '^Seccomp:\s+2$').Count -ne 2 -or
        @($evidence -cmatch '^Cap(Inh|Prm|Eff|Bnd|Amb):\s+0{16}$').Count -ne 10) {
        throw 'The launched processes did not have the expected non-root restrictions.'
    }
    Write-Host "PASS $Label verified owner, distinct namespaces, UID/GID maps, zero capabilities, NoNewPrivs=1, seccomp=2 and null stdio"
    [guid]$receipt.Generation
}

function Assert-Coexistence([string]$Label, [bool]$ProductRunning) {
    $expected = $initialListing -creplace ('(' + [regex]::Escape($controlName) + '\s+)Stopped'), '$1Running'
    if ($ProductRunning) {
        $expected = $expected -creplace ('(' + [regex]::Escape($productName) + '\s+)Stopped'), '$1Running'
    }
    if ((@(Get-WslListing) -join [char]10) -cne ($expected -join [char]10) -or
        (Get-HostSnapshot | ConvertTo-Json -Depth 8 -Compress) -cne $hostBaseline) {
        throw "The WSL registration, configuration or unrelated running states changed at $Label."
    }

    for ($attempt = 0; $attempt -lt 12; $attempt++) {
        $lines = @(& $Dotnet $hostPath test-control-wsl sample)
        $tick = @($lines -cmatch '^CONTROL tick=\d+ held=1 business=4 dns=4 uid=20001$')
        $network = @($lines -cmatch '^CONTROL_NET net:\[\d+\]$')
        $config = @($lines -cmatch '^CONTROL_CONFIG sha256=[0-9a-f]{64}$')
        if ($tick.Count -ne 1 -or $network.Count -ne 1 -or $config.Count -ne 1 -or $lines -cnotcontains 'PRODUCT_HITS 0' -or
            ($script:p303ControlNetwork -and $script:p303ControlNetwork -cne $network[0]) -or
            ($script:p303ControlConfig -and $script:p303ControlConfig -cne $config[0])) {
            throw "The independent WSL did not retain its connection, DNS, namespace or configuration at $Label."
        }
        $sequence = [uint64]([regex]::Match($tick[0], 'tick=(\d+)').Groups[1].Value)
        if ($sequence -gt $script:p303ControlTick) {
            $script:p303ControlTick = $sequence
            $script:p303ControlNetwork = $network[0]
            $script:p303ControlConfig = $config[0]
            "PASS independent WSL $Label product-running=$ProductRunning tick=$sequence held=1 TCP/UDP=4 DNS=4 product-hits=0 config-and-namespace=matched"
            return
        }
        Start-Sleep -Milliseconds 150
    }
    throw "No new independent WSL sample at $Label."
}

function Test-PersistentFiles([string]$Path, [Collections.IDictionary]$Expected) {
    $reader = [System.Formats.Tar.TarReader]::new([IO.File]::OpenRead($Path))
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    try {
        while ($null -ne ($entry = $reader.GetNextEntry())) {
            if ($entry.EntryType -ne 'RegularFile' -or -not $Expected.Contains($entry.Name) -or -not $seen.Add($entry.Name)) {
                throw 'Unexpected retained project entry.'
            }
            $actual = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($entry.DataStream))
            $expectedHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Expected[$entry.Name])))
            if ($actual -cne $expectedHash) { throw "Retained file differed: $($entry.Name)." }
            "PASS retained $($entry.Name) SHA256=$actual"
        }
    }
    finally { $reader.Dispose() }
    if ($seen.Count -ne $Expected.Count) { throw 'The stopped project lost data.' }
}

$timeout = [TimeSpan]::FromSeconds(16)
$product = & $Dotnet $hostPath test-wsl verify | ConvertFrom-Json
$control = & $Dotnet $hostPath test-control-wsl verify | ConvertFrom-Json
$productName = $product.distribution
$controlName = $control.distribution
$productReceipt = Join-Path $repository '.runtime/P1-03/active-run.json'
$controlReceipt = Join-Path $repository '.runtime/P1-05/control/control-run.json'
if ($productName -ceq $controlName -or $product.state -cne 'Stopped' -or $control.state -cne 'Stopped' -or
    (Test-Path -LiteralPath $productReceipt) -or (Test-Path -LiteralPath $controlReceipt)) {
    throw 'The registered lifecycle test resources must both be stopped without an active receipt.'
}
$registration = (Get-Content -LiteralPath $product.recordPath -Raw -Encoding UTF8 | ConvertFrom-Json).registration.id
$initialListing = @(Get-WslListing)
$hostBaseline = Get-HostSnapshot | ConvertTo-Json -Depth 8 -Compress
$script:p303ControlTick = 0
$script:p303ControlNetwork = ''
$script:p303ControlConfig = ''
$project = 'p303-' + [guid]::NewGuid().ToString('N').Substring(0, 12)
$local = [IO.Directory]::CreateDirectory((Join-Path $repository ".artifacts/P3-03/$project")).FullName
$sourceTar = Join-Path $local 'seed.tar'
$exportTar = Join-Path $local 'retained.tar'
$markers = [ordered]@{ 'project.txt' = "P3-03 synthetic project data"; 'workspace.conf' = "fixture=offline-only" }
$writer = [System.Formats.Tar.TarWriter]::new([IO.File]::Create($sourceTar))
try {
    foreach ($name in $markers.Keys) {
        $entry = [System.Formats.Tar.UstarTarEntry]::new('RegularFile', $name)
        $entry.Mode = 384
        $entry.DataStream = [IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($markers[$name]))
        try { $writer.WriteEntry($entry) } finally { $entry.DataStream.Dispose() }
    }
}
finally { $writer.Dispose() }
$sourceDigest = (Get-FileHash -LiteralPath $sourceTar).Hash

$controlStarted = $false
try {
    $null = & $Dotnet $hostPath test-control-wsl start
    $controlStarted = $true
    Assert-Coexistence 'baseline' $false
    $null = & $Dotnet $hostPath test-wsl project import $project $sourceTar
    Assert-Coexistence 'after-import' $false

    $manager = Start-AcceptanceProcess $Dotnet @($hostPath, 'serve-management') -Service
    $endpoint = Read-Endpoint $manager
    $panel = Open-Panel @($endpoint.pipeName, $endpoint.instanceId, $endpoint.processId)
    Assert-Panel $panel 'initial product stopped' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }

    $resourceLock = [IO.File]::Open((Join-Path $repository '.runtime/P1-03/resource.lock'), 'Open', 'ReadWrite', 'None')
    try {
        Invoke-PanelAction $panel StartAction
        Assert-Panel $panel 'start refused while product resource is in use' ([ordered]@{
            EnvironmentValue = '故障'; NetworkValue = '故障'; CommandNotice = '操作失败，请查看故障说明。'
            NetworkDetail = '产品资源被其他操作占用。操作结束后可恢复。'
        })
        if (Test-Path -LiteralPath $productReceipt) { throw 'A refused start created a generation.' }
        Save-Panel $panel 'resource-busy.png'
        Assert-Coexistence 'rejected-start' $false
    }
    finally { $resourceLock.Dispose() }

    Invoke-PanelAction $panel RecoverAction
    Assert-Panel $panel 'recovered from refused start and stayed offline' @{
        EnvironmentValue = '运行中'; NetworkValue = '离线'; CommandNotice = '环境已恢复，等待出口重新验证。'
    } -RejectOnline
    $first = Read-VerifiedRun $manager 'operation recovery'
    Assert-Coexistence 'first-recovery' $true
    Assert-Admission $endpoint 'recover' 'accepted'
    Assert-Panel $panel 'repeat recovery when healthy' @{
        EnvironmentValue = '运行中'; NetworkValue = '离线'; CommandNotice = '当前没有需要恢复的故障。'
    }
    if ([guid](Get-Content -LiteralPath $productReceipt -Raw | ConvertFrom-Json).Generation -ne $first) {
        throw 'The repeat recovery replaced an already verified generation.'
    }

    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'repeat start' @{ EnvironmentValue = '运行中'; NetworkValue = '离线'; CommandNotice = '环境已在运行。' }
    if ([guid](Get-Content -LiteralPath $productReceipt -Raw | ConvertFrom-Json).Generation -ne $first) {
        throw 'The repeat start replaced an already verified generation.'
    }
    'PASS repeat start kept the same generation'

    Invoke-PanelAction $panel StopAction
    Assert-Panel $panel 'normal stop' @{ EnvironmentValue = '停止'; NetworkValue = '离线'; CommandNotice = '环境已停止，已保存的项目和配置保留。' }
    if (Test-Path -LiteralPath $productReceipt) { throw 'Normal stop left an active generation.' }
    Assert-Coexistence 'normal-stop' $false
    Invoke-PanelAction $panel StopAction
    Assert-Panel $panel 'repeat stop' @{ EnvironmentValue = '停止'; NetworkValue = '离线'; CommandNotice = '环境已经停止。' }

    # Submit the overlapping requests without waiting for the panel's one-second status poll.
    Assert-Admission $endpoint 'start' 'accepted'
    Assert-Admission $endpoint 'start' 'busy'
    Assert-Panel $panel 'normal start' @{ EnvironmentValue = '运行中'; NetworkValue = '离线'; CommandNotice = '环境已启动。' }
    $second = Read-VerifiedRun $manager 'normal start'
    if ($second -eq $first) { throw 'A fresh start reused the old generation.' }
    Save-Panel $panel 'running-offline.png'
    Assert-Coexistence 'normal-start' $true

    # Only the Windows management process that this fixture started is terminated.
    $manager.Kill()
    if (-not $manager.WaitForExit([int]$timeout.TotalMilliseconds)) { throw 'The test management host did not exit.' }
    Assert-Panel $panel 'management host loss' @{ HostLink = '宿主状态不可用'; NetworkValue = '未知' }
    Assert-Coexistence 'manager-lost' $true
    Close-Panel $panel
    $manager = Start-AcceptanceProcess $Dotnet @($hostPath, 'serve-management') -Service
    $endpoint = Read-Endpoint $manager
    $panel = Open-Panel @($endpoint.pipeName, $endpoint.instanceId, $endpoint.processId)
    Assert-Panel $panel 'running generation has no verified attachment after host restart' @{
        EnvironmentValue = '故障'; NetworkValue = '故障'; NetworkDetail = '宿主无法确认受管环境及出口状态。'
    }
    Invoke-PanelAction $panel RecoverAction
    Assert-Panel $panel 'verified cleanup and recovery of a still-running generation' @{
        EnvironmentValue = '运行中'; NetworkValue = '离线'; CommandNotice = '环境已恢复，等待出口重新验证。'
    }
    $afterManagerLoss = Read-VerifiedRun $manager 'manager recovery'
    if ($afterManagerLoss -in $first,$second) { throw 'Manager recovery reused an earlier generation.' }
    Assert-Coexistence 'manager-recovered' $true

    # Simulate loss of the workbench-owned guard using the existing verified product-only stop.
    $null = & $Dotnet $hostPath test-wsl stop
    Assert-Panel $panel 'external loss of product guard' @{
        EnvironmentValue = '故障'; NetworkValue = '故障'; NetworkDetail = '受管会话失联。请恢复环境并重新验证。'
    }
    Assert-Coexistence 'guard-lost' $false
    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'fault requires explicit recovery' @{ EnvironmentValue = '故障'; CommandNotice = '环境需要通过恢复操作重新核验。' }
    if (Test-Path -LiteralPath $productReceipt) { throw 'An ordinary start automatically retried a fault.' }
    Invoke-PanelAction $panel RecoverAction
    Assert-Panel $panel 'new generation after guard loss stayed offline' @{
        EnvironmentValue = '运行中'; NetworkValue = '离线'; CommandNotice = '环境已恢复，等待出口重新验证。'
    } -RejectOnline
    $third = Read-VerifiedRun $manager 'guard recovery'
    if ($third -in $first,$second,$afterManagerLoss) { throw 'Recovery reused an earlier generation.' }
    Assert-Coexistence 'guard-recovered' $true

    Invoke-PanelAction $panel StopAction
    Assert-Panel $panel 'final product stop' @{ EnvironmentValue = '停止'; NetworkValue = '离线'; CommandNotice = '环境已停止，已保存的项目和配置保留。' }
    Save-Panel $panel 'stopped-and-retained.png'
    Close-Panel $panel
    $null = & $Dotnet $hostPath test-wsl project export $project $exportTar
    Test-PersistentFiles $exportTar $markers
    if ((Get-FileHash -LiteralPath $sourceTar).Hash -cne $sourceDigest -or (Test-Path -LiteralPath $productReceipt)) {
        throw 'The Windows seed or product stop state changed unexpectedly.'
    }
    'PASS Windows source unchanged and product receipt released'
    Assert-Coexistence 'after-export' $false
}
finally {
    try {
        if (Test-Path -LiteralPath $productReceipt) {
            $null = & $Dotnet $hostPath test-wsl stop
        }
    }
    finally {
        if ($controlStarted) { $null = & $Dotnet $hostPath test-control-wsl stop }
    }
}
