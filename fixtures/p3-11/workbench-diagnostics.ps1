. (Join-Path $repository 'fixtures/p3-04/console-actions.ps1')
. (Join-Path $repository 'fixtures/p3-04/peer-actions.ps1')
. (Join-Path $repository 'fixtures/p3-05/proxy-actions.ps1')
. (Join-Path $repository 'fixtures/p3-07/browser-actions.ps1')
. (Join-Path $repository 'fixtures/p3-08/claude-actions.ps1')

function Wait-DiagnosticWindow($Panel, [string]$Title) {
    $desktop = [System.Windows.Automation.AutomationElement]::RootElement
    $name = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, $Title)
    $process = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $Panel.Id)
    $condition = [System.Windows.Automation.AndCondition]::new($name, $process)
    $owner = [System.Windows.Automation.AutomationElement]::FromHandle($Panel.MainWindowHandle)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $window = $desktop.FindFirst([System.Windows.Automation.TreeScope]::Children, $condition)
        if (-not $window) { $window = $owner.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition) }
        if ($window) {
            return [pscustomobject]@{ Root = $window; MainWindowHandle = [IntPtr]$window.Current.NativeWindowHandle; HasExited = $false }
        }
        Start-Sleep -Milliseconds 85
    } while ($clock.Elapsed -lt $timeout -and -not $Panel.HasExited)
    throw "The owned window $Title did not open."
}

function Find-DiagnosticElement($View, [string]$Id, [string]$NativeClass) {
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    if ($NativeClass) {
        $className = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::ClassNameProperty, $NativeClass)
        $condition = [System.Windows.Automation.AndCondition]::new($condition, $className)
    }
    $View.Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Close-DiagnosticWindow($View, $Panel) {
    $owner = $Panel.MainWindowHandle
    $View.Root.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ([SaveDialogInput]::OwnerReady($View.MainWindowHandle, $owner)) { return }
        Start-Sleep -Milliseconds 65
    } while ($clock.Elapsed -lt $timeout)
    throw 'The owner remained disabled after closing the diagnostic window.'
}

function Assert-DiagnosticText($View, [string]$Id, [string]$Pattern, [string]$Label) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $element = Find-DiagnosticElement $View $Id
        if ($element -and $element.Current.Name -cmatch $Pattern) { "PASS $Label"; return }
        Start-Sleep -Milliseconds 85
    } while ($clock.Elapsed -lt $timeout)
    throw "The diagnostics window did not show $Label."
}

function Read-DiagnosticReply($Endpoint) {
    $pipe = New-TestPipe $Endpoint.pipeName
    try {
        $pipe.ReadMode = [IO.Pipes.PipeTransmissionMode]::Message
        $request = @{ operation = 'workbench-diagnostics'; instanceId = $Endpoint.instanceId } | ConvertTo-Json -Compress
        $payload = [Text.Encoding]::UTF8.GetBytes($request)
        $pipe.Write($payload, 0, $payload.Length)
        $bytes = [byte[]]::new(32768)
        $offset = 0
        do {
            $count = $pipe.ReadAsync($bytes, $offset, $bytes.Length - $offset).WaitAsync($timeout).GetAwaiter().GetResult()
            if ($count -eq 0) { throw 'The trusted diagnostic response ended early.' }
            $offset += $count
        } until ($pipe.IsMessageComplete -or $offset -eq $bytes.Length)
        $json = [Text.Encoding]::UTF8.GetString($bytes, 0, $offset)
        if ($json -match $credentialPattern) { throw 'A fixture secret reached the diagnostic pipe.' }
        $reply = $json | ConvertFrom-Json
        if (-not $pipe.IsMessageComplete -or $reply.instanceId -cne $Endpoint.instanceId -or -not $reply.report) {
            throw 'The trusted diagnostic report was unavailable.'
        }
        $reply.report
    }
    finally { $pipe.Dispose() }
}

function Assert-DiagnosticKeys($Object, [string[]]$Expected) {
    if (@(Compare-Object -ReferenceObject $Expected -DifferenceObject @($Object.Keys) -CaseSensitive).Count) {
        throw 'The export contained a missing or unexpected field.'
    }
}

function Assert-DiagnosticExport([string]$Path) {
    $json = [IO.File]::ReadAllText($Path)
    if ($json -match $credentialPattern) { throw 'A fixture secret reached the exported JSON.' }
    $document = $json | ConvertFrom-Json -AsHashtable
    Assert-DiagnosticKeys $document @('schemaVersion','workbench','desktopDotnet','host')
    $report = $document.host
    Assert-DiagnosticKeys $report @('capturedAt','state','versions','events')
    Assert-DiagnosticKeys $report.state @('environment','network','operation','issue','egressVerified')
    Assert-DiagnosticKeys $report.versions @('host','management','dotnetRuntime','windows','pinnedMihomo')
    $versions = @($document.workbench, $document.desktopDotnet) + @($report.versions.Values)
    if ($document.schemaVersion -ne 1 -or @($versions -cnotmatch '^\d+(\.\d+){1,3}$').Count -or
        $report.versions.pinnedMihomo -cne '1.19.34' -or
        $report.state.environment -cne 'stopped' -or $report.state.network -cne 'offline' -or $report.state.egressVerified) {
        throw 'The export did not contain the expected versions and stopped snapshot.'
    }
    $results = [Collections.Generic.List[string]]::new()
    $sequence = 0
    $parsed = [Text.Json.JsonDocument]::Parse($json)
    try {
        if ($parsed.RootElement.GetProperty('host').GetProperty('capturedAt').GetDateTimeOffset().Offset -ne [TimeSpan]::Zero) {
            throw 'The exported capture time was not in UTC.'
        }
        foreach ($item in $parsed.RootElement.GetProperty('host').GetProperty('events').EnumerateArray()) {
            if ($item.GetProperty('at').GetDateTimeOffset().Offset -ne [TimeSpan]::Zero) {
                throw 'An exported event time was not in UTC.'
            }
        }
    }
    finally { $parsed.Dispose() }
    foreach ($entry in $report.events) {
        if ($entry.sequence -le $sequence) {
            throw 'The export did not preserve the event sequence.'
        }
        $sequence = $entry.sequence
        switch ($entry.kind) {
            'lifecycle' {
                Assert-DiagnosticKeys $entry @('sequence','at','kind','issue','lifecycle')
                Assert-DiagnosticKeys $entry.lifecycle @('action','outcome')
                $results.Add("$($entry.lifecycle.action):$($entry.lifecycle.outcome):$($entry.issue)")
            }
            'proxy' {
                Assert-DiagnosticKeys $entry @('sequence','at','kind','issue','proxy')
                Assert-DiagnosticKeys $entry.proxy @('action','result')
                $results.Add("$($entry.proxy.action):$($entry.proxy.result):$($entry.issue)")
            }
            'egressFault' {
                Assert-DiagnosticKeys $entry @('sequence','at','kind','issue')
                $results.Add("$($entry.kind):$($entry.issue)")
            }
            default { throw 'Unexpected event in this diagnostic scenario.' }
        }
    }
    $expected = @(
        'start:failed:resourceBusy', 'recover:completed:none', 'import:loaded:none', 'apply:applied:none',
        'egressFault:dnsUnavailable', 'egressFault:dnsUnavailable', 'apply:applyFailed:dnsUnavailable', 'stop:completed:none'
    )
    if (($results -join '|') -cne ($expected -join '|')) { throw 'The export did not preserve the expected operation and failure sequence.' }
    'PASS exported JSON has exactly the allowed fields, versions, UTC timestamps and eight ordered diagnostic events'
    'PASS export retained the startup failure and network faults after a normal stop'
    'PASS no synthetic subscription URL, proxy credentials or Claude data in the export'
}

$timeout = [TimeSpan]::FromSeconds(36)
Add-Type -Path (Join-Path $PSScriptRoot 'SaveDialogInput.cs')
$pwshPath = (Get-Command pwsh.exe -CommandType Application).Source
$nativeClients = [Collections.Generic.List[Diagnostics.Process]]::new()
$testAssembly = Join-Path $repository 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
$receipt = Join-Path $repository '.runtime/P1-03/active-run.json'
$peerReceipt = Join-Path $repository '.runtime/P1-05/control/control-run.json'
$credentialPattern += '|subscribe\.p109\.example|signin\.p308\.test|api\.p308\.test|fixture-credentials|\.credentials\.json|https?://|127\.0\.0\.1'
if ((Test-Path -LiteralPath $receipt) -or (Test-Path -LiteralPath $peerReceipt)) {
    throw 'Diagnostics acceptance requires both owned test environments to be stopped.'
}
$null = & $Dotnet $hostPath test-wsl verify
$null = & $Dotnet $hostPath test-control-wsl verify
$startedPeer = $false
$manager = $null
$panel = $null
$session = $null
$completed = $false
try {
    $null = & $Dotnet $hostPath test-control-wsl start
    $startedPeer = $true
    Assert-TerminalPeer 'baseline'
    $manager = Start-AcceptanceProcess $Dotnet @($testAssembly, 'serve-workbench-claude') -Service -CaptureError
    $hostErrors = $manager.StandardError.ReadToEndAsync()
    $endpoint = Read-Endpoint $manager
    $descriptor = @($endpoint.pipeName, $endpoint.instanceId, "$($endpoint.processId)")
    $panel = Open-Panel $descriptor
    Assert-Panel $panel 'opened the panel with the product stopped' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }

    $resourceLock = [IO.File]::Open((Join-Path $repository '.runtime/P1-03/resource.lock'), 'Open', 'ReadWrite', 'None')
    try {
        Invoke-PanelAction $panel StartAction
        Assert-Panel $panel 'start refused by the held product lock' @{
            EnvironmentValue = '故障'; NetworkValue = '故障'; NetworkDetail = '产品资源被其他操作占用。操作结束后可恢复。'
        }
        if (Test-Path -LiteralPath $receipt) { throw 'The refused start created a product generation.' }
        Assert-TerminalPeer 'startup-failure'
    }
    finally { $resourceLock.Dispose() }

    Invoke-PanelAction $panel RecoverAction
    Assert-Panel $panel 'explicit recovery opened a fresh offline generation' @{ EnvironmentValue = '运行中'; NetworkValue = '离线' }
    Set-TestSubscription $panel "https://subscribe.p109.example:$($endpoint.port)/p305?token=fixture-p305-url-secret"
    Invoke-PanelAction $panel ImportSubscription
    Assert-Panel $panel 'imported the fixture subscription with an embedded canary' @{
        ProxyNotice = '已校验 2 个节点，跳过 1 个。按订阅序号显示。'
    }
    $choices = @('节点 1 · Shadowsocks', '节点 3 · Shadowsocks')
    Set-ProxyChoice $panel $choices $choices[0]
    Invoke-PanelAction $panel ApplyProxy
    Invoke-ClaudeFixture 'hold'
    Assert-Panel $panel 'business still pending during verification' @{ NetworkValue = '验证中' }
    Invoke-ClaudeFixture 'release'
    Assert-Panel $panel 'manual node verified DNS and business' @{ NetworkValue = '在线'; NodeValue = '节点 1' }

    $session = Open-TestTerminal $panel
    Assert-ClaudeConsole $session 'cccage\$ ' 'the managed native terminal was ready'
    $browserView = Open-Browser $panel
    Send-Line $session '/bin/p308-oauth-fixture authorize; printf "P311_%s=%s\n" AUTH "$?"'
    try {
        Assert-ClaudeConsole $session 'P308_CALLBACK_ACCEPTED profile=0600 uid=20001' 'synthetic Claude credentials exist in the managed profile'
    }
    catch {
        Invoke-ClaudeFixture 'claude-phases'
        throw
    }
    Assert-ClaudeConsole $session 'P311_AUTH=0' 'synthetic login completed'
    Send-Line $session '/bin/p308-oauth-fixture resume'
    Assert-ClaudeConsole $session 'P308_FIXTURE_RESUMED profile=0600 uid=20001' 'fixture proved that the managed login data were usable'
    Invoke-ClaudeFixture 'claude-route'
    $browserView.Root.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    Assert-BrowserScopeRetired $manager
    Close-Panel $panel
    $panel = $null
    Invoke-ClaudeFixture 'dns-fail'
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $faultReport = Read-DiagnosticReply $endpoint
        $faultEvents = @($faultReport.events | Where-Object { $_.kind -ceq 'egressFault' -and $_.issue -ceq 'dnsUnavailable' })
        if ($faultEvents.Count -gt 0) { break }
        Start-Sleep -Milliseconds 150
    } while ($clock.Elapsed -lt $timeout)
    if ($faultEvents.Count -ne 1 -or $faultReport.state.network -cne 'fault' -or $faultReport.state.egressVerified) {
        throw 'The trusted host did not record exactly one live DNS outage with the panel closed.'
    }
    'PASS the trusted host recorded the live DNS outage once while the panel was closed'
    Send-Line $session '/bin/proxy-probe'
    Assert-ClaudeConsole $session 'P305_RESULT=20001:0:0:0' 'managed child could not reach TCP, DNS or a direct fixture target after the DNS outage'
    Assert-TerminalPeer 'live-dns-fault'

    $panel = Open-Panel $descriptor
    Assert-Panel $panel 'reopened panel showed the trusted cause' @{
        NetworkValue = '故障'; NetworkDetail = '业务 DNS 不可用。宿主已关闭业务出口。'
    }
    Invoke-PanelAction $panel DiagnosticsAction
    $view = Wait-DiagnosticWindow $panel 'CCCageWSL 本地诊断'
    Assert-DiagnosticText $view SnapshotState '环境 运行中.*出口 故障$' 'diagnostic snapshot showed the live fault'
    Assert-DiagnosticText $view SnapshotIssue '^业务 DNS 不可用。' 'diagnostics named the DNS cause'
    Assert-DiagnosticText $view ComponentVersions '(?s)工作台 \d+\..*固定 Mihomo 1\.19\.34' 'diagnostics showed component versions'
    Assert-ClaudePanelRedaction $view
    $grid = Find-DiagnosticElement $view DiagnosticEvents
    $historyText = @($grid.FindAll([System.Windows.Automation.TreeScope]::Descendants,
        [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }) -join ' '
    if ($historyText -cnotmatch '产品资源被其他操作占用' -or $historyText -cnotmatch '业务 DNS 不可用') {
        throw 'The rendered diagnostic history did not show both causes.'
    }
    'PASS visible WPF history showed both the startup and DNS failure causes'
    Save-Panel $view 'diagnostics-fault.png'
    Close-DiagnosticWindow $view $panel

    Set-ProxyChoice $panel $choices $choices[0]
    Invoke-PanelAction $panel ApplyProxy
    Assert-Panel $panel 'manual reapplication failed DNS verification' @{
        NetworkValue = '故障'; ProxyNotice = '节点应用失败，业务出口已关闭。'
    }
    Invoke-PanelAction $panel StopAction
    Assert-Panel $panel 'normal stop cleared the current fault state' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }
    if ((Test-Path -LiteralPath $receipt) -or -not $session.Native.WaitForExit(12000) -or $session.Native.ExitCode -ne 256) {
        throw 'The product stop did not retire the generation and terminal.'
    }
    Close-Driver $session
    $session = $null
    Assert-TerminalPeer 'stopped'

    Invoke-PanelAction $panel DiagnosticsAction
    $view = Wait-DiagnosticWindow $panel 'CCCageWSL 本地诊断'
    Assert-DiagnosticText $view SnapshotState '环境 停止.*出口 离线$' 'diagnostic snapshot was offline after stop'
    Invoke-PanelAction $view RefreshDiagnostics
    Assert-DiagnosticText $view DiagnosticNotice '^已读取 8 条记录。$' 'refresh retained the eight host records across stop'
    Assert-ClaudePanelRedaction $view
    $path = Join-Path $CaptureDirectory ('diagnostics-' + [guid]::NewGuid().ToString('N') + '.json')
    Invoke-PanelAction $view ExportDiagnostics
    $save = Wait-DiagnosticWindow $panel '导出脱敏诊断'
    $filename = Find-DiagnosticElement $save '1001' 'Edit'
    $saveButton = Find-DiagnosticElement $save '1' 'Button'
    if (-not $filename -or -not $saveButton) { throw 'The native save dialog did not expose its controls.' }
    [SaveDialogInput]::Save([IntPtr]$filename.Current.NativeWindowHandle, [IntPtr]$saveButton.Current.NativeWindowHandle, $path)
    Assert-Panel $view 'export completed through the native Save dialog' @{ DiagnosticNotice = '脱敏诊断已导出。' }
    Assert-DiagnosticExport $path
    Close-DiagnosticWindow $view $panel
    Close-Panel $panel
    $completed = $true
}
finally {
    try {
        if ($panel -and -not $panel.HasExited) { $null = $panel.CloseMainWindow() }
        if ($manager) {
            $remaining = $manager.StandardOutput.ReadToEndAsync()
            if (-not $manager.HasExited) {
                $manager.StandardInput.WriteLine('quit')
                if (-not $manager.WaitForExit(24000)) { $manager.Kill(); $null = $manager.WaitForExit(5000) }
            }
            if ($completed -or ($hostErrors.IsCompletedSuccessfully -and $remaining.IsCompletedSuccessfully)) {
                $errors = $hostErrors.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
                $output = $remaining.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
                if (($errors + $output) -match $credentialPattern) { throw 'A fixture secret reached host logs.' }
                $errors -split '\r?\n' | Where-Object { $_ -cmatch '^Workbench (Start failed|proxy closed)' }
                $output -split '\r?\n' | Where-Object { $_ -cmatch '^P307_ATTESTATION_FAILED phase=[a-z0-9-]+$' }
            }
            if ($completed -and $manager.ExitCode -ne 0) { throw 'The diagnostics manager did not close cleanly.' }
        }
    }
    finally {
        try {
            if ($manager -and (Test-Path -LiteralPath $receipt)) { $null = & $Dotnet $hostPath test-wsl stop }
        }
        finally {
            if ($startedPeer) { $null = & $Dotnet $hostPath test-control-wsl stop }
        }
    }
}
'PASS synthetic credential scan passed for WPF, diagnostic transport, JSON and host logs'
