. (Join-Path $repository 'fixtures/p3-04/console-actions.ps1')
. (Join-Path $repository 'fixtures/p3-04/peer-actions.ps1')
. (Join-Path $repository 'fixtures/p3-05/proxy-actions.ps1')
. (Join-Path $repository 'fixtures/p3-06/project-actions.ps1')
. (Join-Path $repository 'fixtures/p3-07/browser-actions.ps1')
. (Join-Path $repository 'fixtures/p3-08/claude-actions.ps1')
. (Join-Path $PSScriptRoot 'workflow-actions.ps1')

function Invoke-FullWorkbenchRun([ValidateSet('Linux','Windows')][string]$Storage) {
    "WORKFLOW $Storage"
    $run = [pscustomobject]@{ Panel = $null; Session = $null; Grant = $null }
    $manager = $null
    $completed = $false
    try {
        $manager = Start-AcceptanceProcess $Dotnet @($testAssembly, 'serve-workbench-claude') -Service -CaptureError
        $errors = $manager.StandardError.ReadToEndAsync()
        $endpoint = Read-Endpoint $manager
        $descriptor = @($endpoint.pipeName, $endpoint.instanceId, "$($endpoint.processId)")
        $run.Panel = Open-Panel $descriptor
        Assert-Panel $run.Panel 'initial trusted product state' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }
        $projectDialog = Open-Projects $run.Panel
        if ($Storage -ceq 'Linux') {
            Set-ProjectField $projectDialog LinuxId $linuxProject
            Invoke-PanelAction $projectDialog CreateLinux
            Assert-Panel $projectDialog 'selected the owned Linux persistent project' @{
                SelectedProject = "当前项目  Linux · $linuxProject · /project"
            }
            $workDir = '/project'
            $value = 'linux-persistent-fixture'
        }
        else {
            Set-ProjectField $projectDialog WindowsPath $mainFolder
            Set-AccessMode $projectDialog '读写'
            Invoke-PanelAction $projectDialog SelectWindows
            Assert-Panel $projectDialog 'selected the explicit read-write Windows original folder' @{
                SelectedProject = '当前项目  Windows 原目录 · /share/files/main'
            }
            $ownedSelection.WindowsProfile = [guid](Read-ProjectView $endpoint).profile
            $workDir = '/share/files/main'
            $value = 'written-on-windows'
        }
        Close-Projects $projectDialog
        Invoke-PanelAction $run.Panel StartAction
        Assert-Panel $run.Panel 'selected project started with egress closed' @{ EnvironmentValue = '运行中'; NetworkValue = '离线' }
        $generation = Get-WorkflowGeneration
        $run.Session = Open-TestTerminal $run.Panel
        Assert-ClaudeConsole $run.Session 'cccage\$ ' 'opened the managed native terminal'
        Send-Line $run.Session 'printf "P312_%s=%s:%s:%s\n" ROOT "$(pwd)" "$(id -u)" "$(id -g)"'
        Assert-ClaudeConsole $run.Session ('P312_ROOT=' + $workDir + ':20001:20001') 'terminal entered the selected project as UID/GID 20001'
        Send-Line $run.Session @'
sh -c 'printf "P312_%s=%s:%s:%s:%s:%s\n" CHILD "$(id -u)" "$(id -g)" "$(grep "^CapEff:" /proc/$$/status | cut -f2)" "$(grep "^NoNewPrivs:" /proc/$$/status | cut -f2)" "$(grep "^Seccomp:" /proc/$$/status | cut -f2)"'
'@
        Assert-ClaudeConsole $run.Session 'P312_CHILD=20001:20001:0{16}:1:2' 'actual ordinary child kept zero effective capabilities, NoNewPrivs and seccomp'
        if ($Storage -ceq 'Linux') {
            Send-Line $run.Session 'if test ! -e /share/files/main && printf linux-persistent-fixture > work.txt; then printf "P312_%s=isolated\n" WRITE; fi'
            Assert-ClaudeConsole $run.Session 'P312_WRITE=isolated' 'Linux project saved a file with the Windows share absent'
        }
        else {
            Send-Line $run.Session 'if test "$(cat work.txt)" = original-on-windows && printf written-from-linux > work.txt; then printf "P312_%s=shared\n" WRITE; fi'
            Assert-ClaudeConsole $run.Session 'P312_WRITE=shared' 'managed terminal edited the Windows original'
            if ([IO.File]::ReadAllText($original) -cne 'written-from-linux') { throw 'The edit did not reach the original Windows file.' }
            [IO.File]::WriteAllText($original, $value)
            Send-Line $run.Session 'printf "P312_%s=%s\n" HOST_EDIT "$(cat work.txt)"'
            Assert-ClaudeConsole $run.Session 'P312_HOST_EDIT=written-on-windows' 'managed terminal immediately read a Windows-side edit'
            Confirm-WorkflowWindowsGrants $run $endpoint
        }

        Assert-WorkflowProbe $run.Session 'AT_START' $false
        Send-Line $run.Session 'claude --version; printf "P312_%s=%s\n" CLAUDE_VERSION "$?"'
        Assert-ClaudeConsole $run.Session '2\.1\.332 \(Claude Code\)' 'installed native Claude Code version'
        Assert-ClaudeConsole $run.Session 'P312_CLAUDE_VERSION=0' 'native Claude CLI exited successfully'
        $port = Get-Random -Minimum 24000 -Maximum 48000
        Start-WorkflowPreview $run.Session $port
        $preview = "http://127.0.0.1:$port"
        $viewer = Open-Browser $run.Panel
        Set-BrowserUri $viewer "$preview/local"
        Assert-BrowserPixels $viewer "$Storage-preview-offline.png" '234b70' 'actual Firefox opened the private development page while offline'

        Set-TestSubscription $run.Panel "https://subscribe.p109.example:$($endpoint.port)/p305?token=fixture-p305-url-secret"
        Invoke-PanelAction $run.Panel ImportSubscription
        Assert-Panel $run.Panel 'only validated fixture nodes were listed' @{ ProxyNotice = '已校验 2 个节点，跳过 1 个。按订阅序号显示。' }
        $choices = @('节点 1 · Shadowsocks', '节点 3 · Shadowsocks')
        Set-ProxyChoice $run.Panel $choices $choices[0]
        Invoke-PanelAction $run.Panel ApplyProxy
        Invoke-ClaudeFixture 'hold'
        Assert-Panel $run.Panel 'DNS success alone left the output verifying' @{ NetworkValue = '验证中' }
        Assert-WorkflowProbe $run.Session 'VERIFYING' $false
        Invoke-ClaudeFixture 'release'
        Assert-Panel $run.Panel 'hand-selected A passed business and DNS verification' @{ NetworkValue = '在线'; NodeValue = '节点 1' }
        Assert-WorkflowProbe $run.Session 'ONLINE' $true
        Assert-TerminalPeer 'online'

        Send-Line $run.Session '/bin/p308-oauth-fixture authorize; printf "P312_%s=%s\n" AUTH "$?"'
        Assert-ClaudeConsole $run.Session 'P308_CALLBACK_REJECTED' 'private callback refused incorrect state and code'
        try {
            Assert-ClaudeConsole $run.Session 'P308_CALLBACK_ACCEPTED profile=0600 uid=20001' 'isolated Firefox completed the local synthetic callback'
        }
        catch {
            Invoke-ClaudeFixture 'claude-phases'
            throw
        }
        Assert-ClaudeConsole $run.Session 'P312_AUTH=0' 'synthetic Claude authorization returned success'
        Send-Line $run.Session '/bin/p308-oauth-fixture resume; printf "P312_%s=%s\n" CLAUDE "$?"'
        Assert-ClaudeConsole $run.Session 'P308_FIXTURE_RESUMED profile=0600 uid=20001' 'ordinary CLI made an authenticated synthetic session request'
        Assert-ClaudeConsole $run.Session 'P312_CLAUDE=0' 'synthetic Claude session returned success'
        Assert-ClaudePanelRedaction $run.Panel
        $viewer.Root.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
        Assert-BrowserScopeRetired $manager
        Assert-Panel $run.Panel 'closing Firefox kept the managed environment and terminal active' @{
            EnvironmentValue = '运行中'; NetworkValue = '在线'; TerminalValue = '终端已连接'
        }

        Confirm-WorkflowReconnect $run $endpoint $descriptor
        Send-Line $run.Session '/bin/p308-oauth-fixture resume; printf "P312_%s=%s\n" CONTINUED "$?"'
        Assert-ClaudeConsole $run.Session 'P312_CONTINUED=0' 'synthetic Claude session remained usable on the reconnected terminal'
        $viewer = Open-Browser $run.Panel
        Set-BrowserUri $viewer "$preview/online"
        Assert-BrowserPixels $viewer "$Storage-preview-online.png" '356739' 'preview page in reopened Firefox loaded the positive HTTPS image through A'
        Invoke-ClaudeFixture 'workflow-ready'
        Send-Line $run.Session 'printf "P312_%s=ready\n" HOLD; /bin/proxy-probe hold; printf "P312_%s=%s\n" HOLD_EXIT "$?"'
        Assert-ClaudeConsole $run.Session 'P312_HOLD=ready' 'ordinary terminal started the held TCP probe'
        Assert-WorkflowHeld $run.Session
        Invoke-ClaudeFixture 'workflow-outage'
        'PASS Windows observed one new live TCP stream through the hand-selected proxy'
        Assert-Panel $run.Panel 'live DNS failure kept the selected label and closed the output' @{
            NetworkValue = '故障'; NodeValue = '节点 1'; NetworkDetail = '业务 DNS 不可用。宿主已关闭业务出口。'
        }
        Assert-ClaudeConsole $run.Session 'P305_HELD=1' 'managed child used the same held TCP stream'
        Assert-ClaudeConsole $run.Session 'P305_CLOSED=1' 'fault closed the established product TCP stream'
        Assert-WorkflowProbe $run.Session 'OUTAGE' $false
        Set-BrowserUri $viewer "$preview/fault"
        Assert-BrowserPixels $viewer "$Storage-preview-fault.png" '704670' 'private development page stayed reachable while Firefox reported the external image denied'
        Set-ProxyChoice $run.Panel $choices $choices[0]
        Invoke-PanelAction $run.Panel ApplyProxy
        Assert-Panel $run.Panel 'explicit retry stayed closed while DNS failed' @{
            NetworkValue = '故障'; NodeValue = '节点 1'; ProxyNotice = '节点应用失败，业务出口已关闭。'
        }
        Assert-WorkflowProbe $run.Session 'REAPPLY' $false
        Invoke-ClaudeFixture 'workflow-audit'
        'PASS Windows observed closed A-side streams and no new business, browser, cold DNS or alternate traffic'
        Assert-TerminalPeer 'dns-fault'

        Stop-WorkflowProduct $run.Panel $run.Session
        $run.Session = $null
        Assert-BrowserScopeRetired $manager
        if ((Request-TestTerminal $endpoint).admission -cne 'unavailable') { throw 'The stopped generation still admitted terminal connections.' }
        Assert-WorkflowDiagnostic $endpoint
        Assert-TerminalPeer 'stopped'
        Invoke-PanelAction $run.Panel StartAction
        Assert-Panel $run.Panel 'restart returned a new offline product generation' @{
            EnvironmentValue = '运行中'; NetworkValue = '离线'; TerminalValue = '终端未运行'
        }
        if ((Get-WorkflowGeneration) -eq $generation) { throw 'A retired generation was reused.' }
        $actual = Read-ProjectView $endpoint
        if ($Storage -ceq 'Linux') {
            if ($actual.kind -cne 'linux' -or $actual.linuxId -cne $linuxProject) { throw 'The Linux selection was not retained.' }
        }
        elseif ([guid]$actual.profile -ne $ownedSelection.WindowsProfile -or
            @($actual.directories | Where-Object { $_.primary -and $_.active -and $_.verified -and $_.access -ceq 'readWrite' }).Count -ne 1 -or
            @($actual.directories | Where-Object { $_.id -ceq $run.Grant.id -and -not $_.active -and -not $_.verified }).Count -ne 1) {
            throw 'The Windows restart did not revalidate only the current primary grant.'
        }
        $run.Session = Open-TestTerminal $run.Panel
        Send-Line $run.Session 'printf "P312_%s=%s:%s\n" RESTORED "$(pwd)" "$(cat work.txt)"; if test -s index.html && test "$(stat -c "%a:%u" /claude/fixture-credentials)" = "600:20001"; then printf "P312_%s=retained\n" PROFILES; fi'
        Assert-ClaudeConsole $run.Session ('P312_RESTORED={0}:{1}' -f $workDir, $value) 'restarted ordinary terminal read the persisted project'
        Assert-ClaudeConsole $run.Session 'P312_PROFILES=retained' 'project preview file and protected synthetic Claude profile survived normal stop'
        if ($Storage -ceq 'Windows') {
            Send-Line $run.Session ('if ! cat ' + $run.Grant.linuxPath + '/extra.txt >/dev/null 2>&1; then printf "P312_%s=denied\n" STILL_REVOKED; fi')
            Assert-ClaudeConsole $run.Session 'P312_STILL_REVOKED=denied' 'the revoked grant stayed unavailable in the new terminal'
            if ([IO.File]::ReadAllText($original) -cne $value -or
                [IO.File]::ReadAllText($extraFile) -cne 'extra-retained' -or
                [IO.File]::ReadAllText($outsideFile) -cne 'outside-protected' -or
                -not (Test-Path -LiteralPath (Join-Path $mainFolder 'index.html'))) {
                throw 'The Windows original or protected fixture files did not match the workflow.'
            }
            'PASS Windows original project files and protected siblings retained their expected contents'
        }
        Assert-WorkflowProbe $run.Session 'RESTART' $false
        Stop-WorkflowProduct $run.Panel $run.Session
        $run.Session = $null
        Assert-TerminalPeer 'final-stop'
        Close-Panel $run.Panel
        $completed = $true
    }
    finally {
        try {
            if ($run.Panel -and -not $run.Panel.HasExited) { $null = $run.Panel.CloseMainWindow() }
            if ($manager) {
                $remaining = $null
                try { $remaining = $manager.StandardOutput.ReadToEndAsync() }
                catch { if ($completed) { throw } }
                if (-not $manager.HasExited) {
                    try { $manager.StandardInput.WriteLine('quit') }
                    catch [IO.IOException] { if (-not $manager.HasExited) { throw } }
                    if (-not $manager.WaitForExit(24000)) { $manager.Kill(); $null = $manager.WaitForExit(5000) }
                }
                if ($remaining -and ($completed -or ($errors.IsCompletedSuccessfully -and $remaining.IsCompletedSuccessfully))) {
                    $diagnostics = $errors.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
                    $output = $remaining.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
                    if (($diagnostics + $output) -match $credentialPattern) { throw 'A fixture credential was present in host output.' }
                    $diagnostics -split '\r?\n' | Where-Object { $_ -cmatch '^Workbench (proxy closed|acceptance fixture stopped)' }
                    $output -split '\r?\n' | Where-Object { $_ -cmatch '^P307_ATTESTATION_FAILED phase=[a-z0-9-]+$' }
                }
                if ($completed -and $manager.ExitCode -ne 0) { throw 'The workflow fixture host did not exit cleanly.' }
            }
        }
        finally {
            if ($manager -and (Test-Path -LiteralPath $receipt)) { $null = & $Dotnet $hostPath test-wsl stop }
        }
    }
    "PASS $Storage workflow completed with all credential canaries excluded"
}

$timeout = [TimeSpan]::FromSeconds(36)
$pwshPath = (Get-Command pwsh.exe -CommandType Application).Source
Add-Type -Path (Join-Path $repository 'fixtures/p3-07/ViewerInput.cs')
$nativeClients = [Collections.Generic.List[Diagnostics.Process]]::new()
$testAssembly = Join-Path $repository 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
$receipt = Join-Path $repository '.runtime/P1-03/active-run.json'
$peerReceipt = Join-Path $repository '.runtime/P1-05/control/control-run.json'
$selection = Join-Path $repository '.runtime/P1-03/workbench-projects/selection.json'
$credentialPattern += '|fixture_P308_S256_challenge_only_a_synthetic_test'
if ((Test-Path -LiteralPath $receipt) -or (Test-Path -LiteralPath $peerReceipt)) {
    throw 'Full workflow acceptance requires both owned test environments stopped.'
}
$null = & $Dotnet $hostPath test-wsl verify
$null = & $Dotnet $hostPath test-control-wsl verify
$baselineSelection = if (Test-Path -LiteralPath $selection) { [IO.File]::ReadAllBytes($selection) }
$suffix = [guid]::NewGuid().ToString('N').Substring(0, 12)
$linuxProject = "p312-$suffix"
$ownedSelection = @{ WindowsProfile = [guid]::Empty }
$fixtureRoot = Join-Path (Split-Path -Parent $repository) "CCCageWSL-P3-12-fixture-$suffix"
$mainFolder = Join-Path $fixtureRoot 'main'
$extraFolder = Join-Path $fixtureRoot 'extra'
$outsideFolder = Join-Path $fixtureRoot 'outside'
foreach ($folder in $mainFolder, $extraFolder, $outsideFolder) { $null = [IO.Directory]::CreateDirectory($folder) }
$original = Join-Path $mainFolder 'work.txt'
$extraFile = Join-Path $extraFolder 'extra.txt'
$outsideFile = Join-Path $outsideFolder 'protected.txt'
[IO.File]::WriteAllText($original, 'original-on-windows')
[IO.File]::WriteAllText($extraFile, 'extra-retained')
[IO.File]::WriteAllText($outsideFile, 'outside-protected')
$startedPeer = $false
try {
    $null = & $Dotnet $hostPath test-control-wsl start
    $startedPeer = $true
    Assert-TerminalPeer 'baseline'
    Invoke-FullWorkbenchRun Linux
    Invoke-FullWorkbenchRun Windows
}
finally {
    try {
        if ($startedPeer) { $null = & $Dotnet $hostPath test-control-wsl stop }
    }
    finally {
        if (Test-Path -LiteralPath $selection) {
            $saved = (Get-Content -LiteralPath $selection -Raw | ConvertFrom-Json).Project
            if ($saved.LinuxId -ceq $linuxProject -or
                ($ownedSelection.WindowsProfile -ne [guid]::Empty -and [guid]$saved.Profile -eq $ownedSelection.WindowsProfile)) {
                if ($baselineSelection) { [IO.File]::WriteAllBytes($selection, $baselineSelection) }
                else { Remove-Item -LiteralPath $selection }
            }
        }
    }
}
