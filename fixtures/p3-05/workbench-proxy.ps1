. (Join-Path $PSScriptRoot 'proxy-actions.ps1')

function Invoke-ProxyFixture([string]$Command) {
    $manager.StandardInput.WriteLine($Command)
    do {
        $reply = Read-ServiceLine $manager
        if ($reply -match $credentialPattern) { throw 'A fixture credential appeared in the management output.' }
    } until ($reply -ceq "CHECK $Command")
}

function Assert-ProxyPeer([string]$At) {
    $lines = @(& $Dotnet $hostPath test-control-wsl sample)
    $net = @($lines -cmatch '^CONTROL_NET net:\[\d+\]$')
    $config = @($lines -cmatch '^CONTROL_CONFIG sha256=[0-9a-f]{64}$')
    if (@($lines -cmatch '^CONTROL tick=\d+ held=1 business=4 dns=4 uid=20001$').Count -ne 1 -or
        $net.Count -ne 1 -or $config.Count -ne 1 -or $lines -cnotcontains 'PRODUCT_HITS 0' -or
        ($script:proxyPeerNetwork -and $net[0] -cne $script:proxyPeerNetwork) -or
        ($script:proxyPeerConfig -and $config[0] -cne $script:proxyPeerConfig)) {
        throw 'The independent WSL lost its positive control or changed scope.'
    }
    $script:proxyPeerNetwork = $net[0]
    $script:proxyPeerConfig = $config[0]
    "PASS independent WSL $At held=1 TCP/UDP=4 DNS=4 product-hits=0"
}

function Assert-ProxyPanelRedaction($Panel) {
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($Panel.MainWindowHandle)
    $elements = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($element in $elements) {
        if (($element.Current.Name + ' ' + $element.Current.HelpText) -match $credentialPattern) {
            throw 'The workbench exposed a synthetic credential.'
        }
    }
}

$timeout = [TimeSpan]::FromSeconds(40)
$credentialPattern = 'fixture-p305-(url|peer-[ab])-secret|token=|subscribe\.p109\.example|127\.0\.0\.1'
$proxyTestPath = Join-Path $repository 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
$receipt = Join-Path $repository '.runtime/P1-03/active-run.json'
$peerReceipt = Join-Path $repository '.runtime/P1-05/control/control-run.json'
$null = & $Dotnet $hostPath test-wsl verify
$null = & $Dotnet $hostPath test-control-wsl verify
if ((Test-Path -LiteralPath $receipt) -or (Test-Path -LiteralPath $peerReceipt)) {
    throw 'Start proxy acceptance with both owned fixtures stopped.'
}

$manager = $null
$errors = $null
$startedPeer = $false
$script:proxyPeerNetwork = ''
$script:proxyPeerConfig = ''
try {
    $null = & $Dotnet $hostPath test-control-wsl start
    $startedPeer = $true
    Assert-ProxyPeer 'baseline'
    $manager = Start-AcceptanceProcess $Dotnet @($proxyTestPath, 'serve-workbench-proxy') -Service -CaptureError
    $errors = $manager.StandardError.ReadToEndAsync()
    $endpoint = Read-Endpoint $manager
    $panel = Open-Panel @($endpoint.pipeName, $endpoint.instanceId, $endpoint.processId)
    Assert-Panel $panel 'stopped with subscription controls' @{
        EnvironmentValue = '停止'; NetworkValue = '离线'; ProxyNotice = '输入 HTTPS 订阅地址后导入。'
    }

    $url = "https://subscribe.p109.example:$($endpoint.port)/p305?token=fixture-p305-url-secret"
    Set-TestSubscription $panel $url
    Invoke-PanelAction $panel ImportSubscription
    Assert-Panel $panel 'HTTPS import validated two entries and skipped one' @{
        NetworkValue = '离线'; ProxyNotice = '已校验 2 个节点，跳过 1 个。按订阅序号显示。'
    }
    Invoke-ProxyFixture 'catalog-first'
    Set-ProxyChoice $panel @('节点 1 · Shadowsocks', '节点 3 · Shadowsocks')
    if ((Find-ProxyControl $panel ApplyProxy).Current.IsEnabled) { throw 'An inactive environment admitted an application.' }
    Assert-ProxyPanelRedaction $panel
    'PASS picker labels only show validated ordinal and protocol'

    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'new product generation remained offline' @{ EnvironmentValue = '运行中'; NetworkValue = '离线'; NodeValue = '未选择' }
    Invoke-ProxyFixture 'attach'
    Invoke-ProxyFixture 'offline'
    'PASS ordinary child denied TCP, DNS and direct route before manual selection'

    Set-ProxyChoice $panel @('节点 1 · Shadowsocks', '节点 3 · Shadowsocks') '节点 1 · Shadowsocks'
    Invoke-PanelAction $panel ApplyProxy
    Invoke-ProxyFixture 'hold'
    Assert-Panel $panel 'DNS alone did not display online while verification was held' @{
        NetworkValue = '验证中'; ProxyNotice = '正在应用手选节点并验证业务与 DNS。'
    }
    Invoke-ProxyFixture 'offline'
    'PASS ordinary child still denied TCP, DNS and direct route during verification'
    Save-Panel $panel 'verifying.png'
    Assert-ProxyPeer 'verifying'
    Invoke-ProxyFixture 'release'
    Assert-Panel $panel 'manual selection A reached online after both validations' @{
        NetworkValue = '在线'; NodeValue = '节点 1'; ProxyNotice = '应用完成。当前出口以宿主状态为准。'
    }
    Invoke-ProxyFixture 'online-a'
    'PASS ordinary child TCP and DNS reached A only, direct route failed'
    Assert-ProxyPeer 'online-a'

    Invoke-ProxyFixture 'hold-flow'
    Invoke-ProxyFixture 'dns-fail'
    Assert-Panel $panel 'a live DNS failure closed the output and retained the manual label' @{
        NetworkValue = '故障'; NodeValue = '节点 1'; NetworkDetail = '业务 DNS 不可用。宿主已关闭业务出口。'
    }
    Invoke-ProxyFixture 'retired-flow'
    'PASS a live TCP stream closed on DNS fault'
    Invoke-ProxyFixture 'offline'
    Assert-ProxyPeer 'dns-fault'
    Invoke-PanelAction $panel ApplyProxy
    Assert-Panel $panel 'DNS verification failure prevented another online admission' @{
        NetworkValue = '故障'; NetworkDetail = '业务 DNS 不可用。宿主已关闭业务出口。'; ProxyNotice = '节点应用失败，业务出口已关闭。'
    }

    Invoke-ProxyFixture 'business-fail'
    Invoke-PanelAction $panel ApplyProxy
    Assert-Panel $panel 'business verification failure kept a healthy DNS from authorizing egress' @{
        NetworkValue = '故障'; NetworkDetail = '业务连通性验证失败。宿主已关闭业务出口。'; ProxyNotice = '节点应用失败，业务出口已关闭。'
    }
    Invoke-ProxyFixture 'failed-checks'
    Invoke-ProxyFixture 'offline'
    'PASS failed verification kept the terminal offline and never activated B'

    Invoke-ProxyFixture 'updated-subscription'
    Invoke-PanelAction $panel RefreshSubscription
    Assert-Panel $panel 'explicit update fetched and validated a new draft without enabling business' @{
        NetworkValue = '故障'; NodeValue = '节点 1'; ProxyNotice = '已校验 2 个节点，跳过 0 个。按订阅序号显示。'
    }
    Invoke-ProxyFixture 'catalog-updated'
    'PASS stale catalog selection refused and refresh did not select B'
    if ((Find-ProxyControl $panel ApplyProxy).Current.IsEnabled) { throw 'The refreshed catalog implicitly selected a node.' }
    Set-ProxyChoice $panel @('节点 1 · Shadowsocks', '节点 2 · Shadowsocks') '节点 2 · Shadowsocks'
    Invoke-PanelAction $panel ApplyProxy
    Assert-Panel $panel 'only explicit selection of B brought the updated draft online' @{
        NetworkValue = '在线'; NodeValue = '节点 2'; ProxyNotice = '应用完成。当前出口以宿主状态为准。'
    }
    Invoke-ProxyFixture 'online-b'
    'PASS ordinary child TCP and DNS reached B after manual application, direct route failed'
    Assert-ProxyPanelRedaction $panel
    Save-Panel $panel 'selected-online.png'
    Assert-ProxyPeer 'online-b'

    Invoke-ProxyFixture 'invalid-subscription'
    Invoke-PanelAction $panel RefreshSubscription
    Assert-Panel $panel 'an unsupported update closed the active business permission' @{
        NetworkValue = '故障'; ProxyNotice = '订阅中没有可用的受支持节点，业务出口已关闭。'
    }
    if ((Find-ProxyControl $panel ProxyChoices).Current.IsEnabled -or
        (Find-ProxyControl $panel ApplyProxy).Current.IsEnabled -or
        -not (Find-ProxyControl $panel RefreshSubscription).Current.IsEnabled) {
        throw 'The rejected draft was still selectable or could not be refreshed.'
    }
    'PASS rejected draft cleared the picker and kept the approved update action'
    Invoke-ProxyFixture 'offline'
    Invoke-ProxyFixture 'audit'
    'PASS only approved TLS import and update requests, all test upstream flows closed'
    Assert-ProxyPanelRedaction $panel
    Save-Panel $panel 'failed-closed.png'

    Invoke-PanelAction $panel StopAction
    Assert-Panel $panel 'targeted stop remained offline' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }
    if (Test-Path -LiteralPath $receipt) { throw 'The product retained an active run after the stop.' }
    Assert-ProxyPeer 'stopped'
    Close-Panel $panel
    $manager.StandardInput.WriteLine('quit')
    if (-not $manager.WaitForExit(18000) -or $manager.ExitCode -ne 0) { throw 'The proxy acceptance manager did not stop cleanly.' }
    if (($errors.GetAwaiter().GetResult() + $manager.StandardOutput.ReadToEnd()) -match $credentialPattern) {
        throw 'The host logs exposed a credential or subscription/peer endpoint.'
    }
    'PASS UI Automation, host standard output and error did not expose synthetic credentials'
}
finally {
    if ($manager -and -not $manager.HasExited) {
        $manager.StandardInput.WriteLine('quit')
        if (-not $manager.WaitForExit(18000)) {
            $manager.Kill()
            $null = $manager.WaitForExit(5000)
        }
    }
    try {
        if (Test-Path -LiteralPath $receipt) { $null = & $Dotnet $hostPath test-wsl stop }
        if ($errors) {
            $summary = $errors.WaitAsync([TimeSpan]::FromSeconds(3)).GetAwaiter().GetResult()
            if ($summary -match $credentialPattern) { throw 'The host error stream exposed a fixture credential.' }
            $summary -split '\r?\n' | Where-Object { $_ -cmatch '^(P305 |Workbench proxy|Workbench subscription|P304_GUARD )' }
        }
    }
    finally {
        if ($startedPeer) { $null = & $Dotnet $hostPath test-control-wsl stop }
    }
}
