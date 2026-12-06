. (Join-Path $PSScriptRoot 'browser-actions.ps1')

function Invoke-BrowserFixture([string]$Command) {
    $manager.StandardInput.WriteLine($Command)
    do {
        $reply = Read-ServiceLine $manager
        if ($reply -cmatch '^P307_') { Write-Host $reply }
    } until ($reply -ceq "CHECK $Command")
}

function Close-BrowserAndVerify($View) {
    $View.Root.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    Assert-BrowserScopeRetired $manager
    'PASS viewer close gracefully exited Firefox and reaped its process and display scope'
}

function Assert-BrowserPeer([string]$At) {
    $lines = @(& $Dotnet $hostPath test-control-wsl sample)
    $net = @($lines -cmatch '^CONTROL_NET net:\[\d+\]$')
    $config = @($lines -cmatch '^CONTROL_CONFIG sha256=[0-9a-f]{64}$')
    if (@($lines -cmatch '^CONTROL tick=\d+ held=1 business=4 dns=4 uid=20001$').Count -ne 1 -or
        $net.Count -ne 1 -or $config.Count -ne 1 -or $lines -cnotcontains 'PRODUCT_HITS 0' -or
        ($script:browserPeerNetwork -and $net[0] -cne $script:browserPeerNetwork) -or
        ($script:browserPeerConfig -and $config[0] -cne $script:browserPeerConfig)) {
        throw 'The independent WSL lost its connection or changed scope.'
    }
    $script:browserPeerNetwork = $net[0]
    $script:browserPeerConfig = $config[0]
    "PASS independent WSL $At held=1 TCP/UDP=4 DNS=4 product-hits=0"
}

$proxyFixturePath = Join-Path $repository 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
Add-Type -Path (Join-Path $repository 'fixtures/p3-07/ViewerInput.cs')
$nativeClients = [Collections.Generic.List[Diagnostics.Process]]::new()
$pwshPath = Join-Path $PSHOME 'pwsh.exe'
. (Join-Path $repository 'fixtures/p3-04/console-actions.ps1')
$receipt = Join-Path $repository '.runtime/P1-03/active-run.json'
$controlReceipt = Join-Path $repository '.runtime/P1-05/control/control-run.json'
if ((Test-Path -LiteralPath $receipt) -or (Test-Path -LiteralPath $controlReceipt)) {
    throw 'Both product fixtures must be stopped before browser acceptance.'
}
$manager = Start-AcceptanceProcess $Dotnet @($proxyFixturePath, 'serve-workbench-browser') -Service -CaptureError
$endpoint = Read-Endpoint $manager
$errors = $manager.StandardError.ReadToEndAsync()
$panel = Open-Panel @($endpoint.pipeName, $endpoint.instanceId, "$($endpoint.processId)")
$session = $null
$control = $false
try {
    $null = & $Dotnet $hostPath test-control-wsl start-online
    $control = $true
    Assert-BrowserPeer baseline
    Assert-Panel $panel 'offline before browser launch' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }
    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'guarded environment ready' @{ EnvironmentValue = '运行中'; NetworkValue = '离线' }
    $view = Open-Browser $panel
    Save-Panel $view 'browser-start.png'
    $session = Open-TestTerminal $panel
    Assert-ConsoleText $session 'cccage\$ ' 'opened a managed development terminal'
    $port = Get-Random -Minimum 24000 -Maximum 48000
    $app = @'
mkdir -p /tmp/p307
printf '<!doctype html><title>Private development preview</title><body style="color:white;font:32px sans-serif;padding:32px"><h1>Private development preview</h1><p id="state"></p><script>let saved=localStorage.getItem("p307");document.body.style.background=saved?"#356739":"#214d6f";document.getElementById("state").textContent=saved?"Browser profile retained":"First preview in private profile";localStorage.setItem("p307","saved");</script>' > /tmp/p307/index.html
/bin/preview-probe @PORT@ &
for i in 1 2 3 4 5; do if wget -q -O /tmp/p307-response "http://127.0.0.1:@PORT@/" && grep -q "Private development preview" /tmp/p307-response && test ! -e /profile; then printf "P307_%s=%s\n" PREVIEW "$(id -u)"; break; fi; sleep 0.1; done
'@
    foreach ($command in ($app -split '\r?\n')) { Send-Line $session $command.Replace('@PORT@', "$port") }
    Assert-ConsoleText $session 'P307_PREVIEW=20001' 'managed terminal served a private preview with no browser profile mount'
    $probe = [Net.Sockets.TcpClient]::new()
    try {
        $connected = $false
        try { $probe.ConnectAsync('127.0.0.1', $port).WaitAsync([TimeSpan]::FromSeconds(2)).GetAwaiter().GetResult(); $connected = $true }
        catch {
            if ($_.Exception.GetBaseException() -isnot [Net.Sockets.SocketException] -and
                $_.Exception.GetBaseException() -isnot [TimeoutException]) { throw }
        }
        if ($connected) { throw 'The preview listener appeared on the Windows host.' }
        'PASS no preview listener on Windows'
    }
    finally { $probe.Dispose() }
    Assert-BrowserPeer preview

    $preview = "http://127.0.0.1:$port/"
    Set-BrowserUri $view $preview
    Assert-BrowserPixels $view 'browser-preview.png' '214d6f' 'browser rendered the same-generation development preview while offline'
    Set-BrowserUri $view 'https://closed.p307.test/closed'
    Start-Sleep -Milliseconds 800
    Invoke-BrowserFixture 'browser-failed'
    'PASS offline Firefox navigation produced no fixture business traffic'

    $sub = Find-BrowserControl $panel SubscriptionAddress
    $sub.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue(
        "https://subscribe.p109.example:$($endpoint.Port)/p305?token=fixture-p305-url-secret")
    Invoke-PanelAction $panel ImportSubscription
    Assert-Panel $panel 'imported the local synthetic proxy subscription' @{ ProxyNotice = '已校验 2 个节点，跳过 1 个。按订阅序号显示。' }
    $combo = Find-BrowserControl $panel ProxyChoices
    $expand = $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    $nodeName = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, '节点 1 · Shadowsocks')
    $node = $combo.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $nodeName)
    $node.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $expand.Collapse()
    Invoke-PanelAction $panel ApplyProxy
    Invoke-BrowserFixture 'release'
    Assert-Panel $panel 'manual A was online after business and DNS checks' @{ NetworkValue = '在线' }
    Set-BrowserUri $view 'https://origin.p307.test/page'
    Assert-BrowserPixels $view 'browser-online.png' '24576e' 'browser rendered the HTTPS fixture'
    Invoke-BrowserFixture 'browser-a'
    'PASS both Firefox HTTPS origins and both DNS names used only manually selected A'
    Assert-BrowserPeer online

    Invoke-BrowserFixture 'dns-fail'
    Assert-Panel $panel 'DNS failure revoked the verified egress' @{ NetworkValue = '故障' }
    Set-BrowserUri $view 'https://closed.p307.test/closed'
    Start-Sleep -Milliseconds 800
    Invoke-BrowserFixture 'browser-failed'
    'PASS browser requests after DNS failure produced no fallback traffic'
    Close-BrowserAndVerify $view
    Assert-Panel $panel 'browser window did not stop the guarded environment' @{ EnvironmentValue = '运行中' }

    $view = Open-Browser $panel
    Set-BrowserUri $view $preview
    Assert-BrowserPixels $view 'browser-profile.png' '356739' 'browser profile was retained after closing and reopening'
    Close-BrowserAndVerify $view

    Invoke-BrowserFixture 'browser-no-proxy'
    $view = Open-Browser $panel
    Set-BrowserUri $view 'https://23.45.67.89/closed'
    Start-Sleep -Milliseconds 800
    Invoke-BrowserFixture 'browser-failed'
    'PASS actual Firefox with proxy disabled could not reach the direct fixture target'
    Assert-BrowserPeer after-fault
    Close-BrowserAndVerify $view

    Invoke-PanelAction $panel StopAction
    Assert-Panel $panel 'targeted shutdown after closing browser' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }
    Assert-BrowserPeer stopped
}
finally {
    if ($session) { Close-Driver $session }
    foreach ($native in $nativeClients) {
        if (-not $native.HasExited) { $native.Kill(); $null = $native.WaitForExit(5000) }
    }
    if (-not $panel.HasExited) { Close-Panel $panel }
    if (-not $manager.HasExited) {
        $manager.StandardInput.WriteLine('quit')
        $manager.StandardInput.Close()
        if (-not $manager.WaitForExit(18000)) { $manager.Kill(); $manager.WaitForExit() }
    }
    try {
        if (Test-Path -LiteralPath $receipt) { & $Dotnet $hostPath test-wsl stop | Out-Null }
    }
    finally {
        if ($control -and (Test-Path -LiteralPath $controlReceipt)) { & $Dotnet $hostPath test-control-wsl stop | Out-Null }
    }
    Write-Host $manager.StandardOutput.ReadToEndAsync().WaitAsync([TimeSpan]::FromSeconds(4)).GetAwaiter().GetResult()
    Write-Host $errors.WaitAsync([TimeSpan]::FromSeconds(4)).GetAwaiter().GetResult()
}
