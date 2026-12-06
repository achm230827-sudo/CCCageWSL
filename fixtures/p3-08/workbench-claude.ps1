. (Join-Path $repository 'fixtures/p3-04/console-actions.ps1')
. (Join-Path $repository 'fixtures/p3-05/proxy-actions.ps1')
. (Join-Path $repository 'fixtures/p3-07/browser-actions.ps1')
. (Join-Path $PSScriptRoot 'claude-actions.ps1')

$timeout = [TimeSpan]::FromSeconds(36)
$pwshPath = Join-Path $PSHOME 'pwsh.exe'
$nativeClients = [Collections.Generic.List[Diagnostics.Process]]::new()
$testAssembly = Join-Path $repository 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
$receipt = Join-Path $repository '.runtime/P1-03/active-run.json'
if (Test-Path -LiteralPath $receipt) { throw 'The product environment must be stopped before Claude acceptance.' }

$manager = Start-AcceptanceProcess $Dotnet @($testAssembly, 'serve-workbench-claude') -Service -CaptureError
$endpoint = Read-Endpoint $manager
$errors = $manager.StandardError.ReadToEndAsync()
$panel = Open-Panel @($endpoint.pipeName, $endpoint.instanceId, "$($endpoint.processId)")
$view = $null
$session = $null
try {
    Assert-Panel $panel 'before Claude acceptance' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }
    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'generation running offline' @{ EnvironmentValue = '运行中'; NetworkValue = '离线' }
    $session = Open-TestTerminal $panel
    Assert-ClaudeConsole $session 'cccage\$ ' 'managed PTY'
    Send-Line $session 'claude --version; printf "P308_%s=%s\n" VERSION "$?"'
    Assert-ClaudeConsole $session '2\.1\.332 \(Claude Code\)' 'official native CLI 2.1.332'
    Assert-ClaudeConsole $session 'P308_VERSION=0' 'native CLI exit status 0'
    Send-Line $session 'env ANTHROPIC_API_KEY=ignored CLAUDE_CODE_OAUTH_TOKEN=ignored CLAUDE_CONFIG_DIR=/tmp claude auth status >/tmp/p308-status 2>&1; test "$?" -eq 1 && grep -q ''"loggedIn": false'' /tmp/p308-status && printf "P308_%s\n" SIGNED_OUT; rm -f /tmp/p308-status'
    Assert-ClaudeConsole $session 'P308_SIGNED_OUT' 'fresh native profile ignored injected credential variables'
    Send-Line $session '/bin/p308-oauth-fixture offline; printf "P308_%s=%s\n" OFFLINE_EXIT "$?"'
    Assert-ClaudeConsole $session 'P308_FIXTURE_OFFLINE' 'offline synthetic CLI denied'
    Assert-ClaudeConsole $session 'P308_OFFLINE_EXIT=0' 'offline denial followed the expected path'
    $view = Open-Browser $panel
    Send-Line $session 'umask 077; /bin/busybox timeout 10 claude auth login --claudeai >/tmp/p308-offline-auth 2>&1; result=$?; if test "$result" -eq 143 && grep -qi "opening browser" /tmp/p308-offline-auth && ! grep -qi "browser can.t return" /tmp/p308-offline-auth; then printf "P308_%s\n" NATIVE_PENDING; fi; rm -f /tmp/p308-offline-auth'
    Assert-ClaudeConsole $session 'P308_NATIVE_PENDING' 'official CLI requested browser authorization while offline'
    Invoke-ClaudeFixture 'claude-offline' -RequireHandoff
    'PASS official CLI opened the isolated browser with a private loopback redirect'

    $url = "https://subscribe.p109.example:$($endpoint.port)/p305?token=fixture-p305-url-secret"
    Set-TestSubscription $panel $url
    Invoke-PanelAction $panel ImportSubscription
    Assert-Panel $panel 'validated fixture subscription' @{ NetworkValue = '离线'; ProxyNotice = '已校验 2 个节点，跳过 1 个。按订阅序号显示。' }
    $choices = @('节点 1 · Shadowsocks', '节点 3 · Shadowsocks')
    Set-ProxyChoice $panel $choices $choices[0]
    Invoke-PanelAction $panel ApplyProxy
    Invoke-ClaudeFixture 'hold'
    Assert-Panel $panel 'waiting for business check' @{ NetworkValue = '验证中' }
    Invoke-ClaudeFixture 'release'
    Assert-Panel $panel 'manual A verified business and DNS' @{ NetworkValue = '在线'; NodeValue = '节点 1' }

    Send-Line $session '/bin/p308-oauth-fixture authorize; printf "P308_%s=%s\n" AUTH_EXIT "$?"'
    Assert-ClaudeConsole $session 'P308_CALLBACK_REJECTED' 'callback rejected wrong local state and code'
    try {
        Assert-ClaudeConsole $session 'P308_CALLBACK_ACCEPTED profile=0600 uid=20001' 'Firefox completed private loopback callback and synthetic CLI state persisted'
    }
    catch {
        Invoke-ClaudeFixture 'claude-phases'
        throw
    }
    Assert-ClaudeConsole $session 'P308_AUTH_EXIT=0' 'synthetic login returned success'
    Assert-ClaudePanelRedaction $panel
    $view.Root.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    $view = $null
    Invoke-PanelAction $panel StopAction
    Assert-Panel $panel 'targeted stop after synthetic authorization' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }
    Close-Driver $session
    $session = $null

    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'new generation requires node revalidation' @{ EnvironmentValue = '运行中'; NetworkValue = '离线' }
    Set-ProxyChoice $panel $choices $choices[0]
    Invoke-PanelAction $panel ApplyProxy
    Assert-Panel $panel 'same node verified after restart' @{ NetworkValue = '在线'; NodeValue = '节点 1' }
    $session = Open-TestTerminal $panel
    Send-Line $session '/bin/p308-oauth-fixture resume; printf "P308_%s=%s\n" RESUME_EXIT "$?"'
    Assert-ClaudeConsole $session 'P308_FIXTURE_RESUMED profile=0600 uid=20001' 'new PTY retained the synthetic Linux-only profile'
    Assert-ClaudeConsole $session 'P308_RESUME_EXIT=0' 'synthetic CLI request after targeted restart'
    Invoke-ClaudeFixture 'claude-route'
    Invoke-PanelAction $panel StopAction
    Assert-Panel $panel 'final targeted cleanup' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }
    Assert-ClaudePanelRedaction $panel
    'PASS synthetic credential canaries absent from terminal and panel assertions'
}
finally {
    if ($view) { $view.Root.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() }
    if ($session) { Close-Driver $session }
    if (-not $panel.HasExited) { Close-Panel $panel }
    if (-not $manager.HasExited) {
        $manager.StandardInput.WriteLine('quit')
        if (-not $manager.WaitForExit(12000)) { $manager.Kill(); $null = $manager.WaitForExit(5000) }
    }
    if (Test-Path -LiteralPath $receipt) { $null = & $Dotnet $hostPath test-wsl stop }
    $diagnostics = $errors.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
    if ($diagnostics -match $credentialPattern) { throw 'Management diagnostics exposed a synthetic credential.' }
    $diagnostics -split '\r?\n' | Where-Object { $_ -cmatch '^(P30[478]_|Workbench acceptance fixture stopped)' }
    'PASS no fixture credential canary in management diagnostics'
}
