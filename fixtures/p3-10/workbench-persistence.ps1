. (Join-Path $repository 'fixtures/p3-04/console-actions.ps1')
. (Join-Path $repository 'fixtures/p3-04/peer-actions.ps1')
. (Join-Path $repository 'fixtures/p3-05/proxy-actions.ps1')
. (Join-Path $repository 'fixtures/p3-06/project-actions.ps1')
. (Join-Path $repository 'fixtures/p3-07/browser-actions.ps1')
. (Join-Path $repository 'fixtures/p3-08/claude-actions.ps1')

function Read-PersistenceGeneration {
    $generation = [guid](Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json).Generation
    if ($generation -eq [guid]::Empty) { throw 'The product generation could not be verified.' }
    $generation
}

function Stop-PersistenceProduct($Terminal) {
    Invoke-PanelAction $panel StopAction
    Assert-Panel $panel 'targeted stop completed' @{
        EnvironmentValue = '停止'; NetworkValue = '离线'; TerminalValue = '终端未运行'
    }
    if (-not $Terminal.Native.WaitForExit(12000) -or $Terminal.Native.ExitCode -ne 256 -or
        (Test-Path -LiteralPath $receipt)) {
        throw 'The product stop did not retire the owned terminal and generation.'
    }
    Close-Driver $Terminal
    'PASS normal stop released the product terminal and generation'
}

function Start-PersistencePreview($Terminal, [int]$Port, [string]$Script) {
    $page = '<!doctype html><title>Private persistence preview</title><body>' +
        '<h1>Private persistence preview</h1><script>' + $Script + '</script>'
    Send-Line $Terminal "mkdir -p /tmp/p307; printf '%s\n' '$page' > /tmp/p307/index.html"
    Send-Line $Terminal "/bin/preview-probe $Port &"
    $ready = @'
for i in 1 2 3 4 5; do if wget -q -O /tmp/p310-response "http://127.0.0.1:@PORT@/" && grep -q "Private persistence preview" /tmp/p310-response; then printf "P310_%s=%s\n" PREVIEW "$(id -u)"; break; fi; sleep 0.1; done
'@
    Send-Line $Terminal $ready.Replace('@PORT@', "$Port")
    Assert-ClaudeConsole $Terminal 'P310_PREVIEW=20001' 'managed terminal served the private preview as UID 20001'
}

function Assert-PersistenceSelection([string]$Expected, [string]$Label) {
    if ((Get-FileHash -LiteralPath $selection).Hash -cne $Expected) {
        throw 'The persisted workbench selection changed across an operation.'
    }
    "PASS persisted $Label configuration digest unchanged"
}

$timeout = [TimeSpan]::FromSeconds(36)
$pwshPath = (Get-Command pwsh.exe -CommandType Application).Source
Add-Type -Path (Join-Path $repository 'fixtures/p3-07/ViewerInput.cs')
$nativeClients = [Collections.Generic.List[Diagnostics.Process]]::new()
$testAssembly = Join-Path $repository 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
$receipt = Join-Path $repository '.runtime/P1-03/active-run.json'
$peerReceipt = Join-Path $repository '.runtime/P1-05/control/control-run.json'
$selection = Join-Path $repository '.runtime/P1-03/workbench-projects/selection.json'
if ((Test-Path -LiteralPath $receipt) -or (Test-Path -LiteralPath $peerReceipt)) {
    throw 'Persistence acceptance requires the two owned test environments to be stopped.'
}
$null = & $Dotnet $hostPath test-wsl verify
$null = & $Dotnet $hostPath test-control-wsl verify
$baseline = if (Test-Path -LiteralPath $selection) { [IO.File]::ReadAllBytes($selection) }
$suffix = [guid]::NewGuid().ToString('N').Substring(0, 12)
$project = "p310-$suffix"
$fixtureRoot = Join-Path (Split-Path -Parent $repository) "CCCageWSL-P3-10-fixture-$suffix"
$main = Join-Path $fixtureRoot 'main'
$extra = Join-Path $fixtureRoot 'extra'
$null = [IO.Directory]::CreateDirectory($main)
$null = [IO.Directory]::CreateDirectory($extra)
$original = Join-Path $main 'shared.txt'
$extraFile = Join-Path $extra 'extra.txt'
[IO.File]::WriteAllText($original, 'windows-initial')
[IO.File]::WriteAllText($extraFile, 'extra-retained')
$extraHash = (Get-FileHash -LiteralPath $extraFile).Hash

$startedPeer = $false
$session = $null
$manager = $null
$panel = $null
$windowsProfile = $null
$completed = $false
try {
    $null = & $Dotnet $hostPath test-control-wsl start
    $startedPeer = $true
    Assert-TerminalPeer 'baseline'
    $manager = Start-AcceptanceProcess $Dotnet @($testAssembly, 'serve-workbench-claude') -Service -CaptureError
    $errors = $manager.StandardError.ReadToEndAsync()
    $endpoint = Read-Endpoint $manager
    $descriptor = @($endpoint.pipeName, $endpoint.instanceId, "$($endpoint.processId)")
    $panel = Open-Panel $descriptor
    Assert-Panel $panel 'initial trusted state' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }

    $projectDialog = Open-Projects $panel
    Set-ProjectField $projectDialog LinuxId $project
    Invoke-PanelAction $projectDialog CreateLinux
    Assert-Panel $projectDialog 'selected Linux project on the dedicated disk' @{
        SelectedProject = "当前项目  Linux · $project · /project"
    }
    Close-Projects $projectDialog
    $linuxConfig = (Get-FileHash -LiteralPath $selection).Hash
    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'Linux project running' @{ EnvironmentValue = '运行中'; NetworkValue = '离线' }
    $linuxGeneration = Read-PersistenceGeneration
    $session = Open-TestTerminal $panel
    Assert-ClaudeConsole $session 'cccage\$ ' 'native terminal attached to the Linux project'
    $seed = @'
sh -c 'test "$(pwd):$(id -u)" = "/project:20001" && printf "%s" "@MARKER@" > p310-data && stat -c %i p310-data > p310-inode && printf "P310_%s=20001\n" LINUX_WRITE'
'@
    Send-Line $session $seed.Replace('@MARKER@', $project)
    Assert-ClaudeConsole $session 'P310_LINUX_WRITE=20001' 'ordinary child saved a unique file in the ext4 project'
    Send-Line $session 'p310_live=original; printf "P310_%s=ready\n" SHELL'
    Assert-ClaudeConsole $session 'P310_SHELL=ready' 'original PTY has a volatile shell marker'
    Close-TestTerminalWindow $session
    $session = $null
    Close-Panel $panel
    $panel = Open-Panel $descriptor
    Assert-Panel $panel 'window close left the product and original PTY running' @{
        EnvironmentValue = '运行中'; TerminalValue = '终端会话在后台运行'
    }
    if ((Read-PersistenceGeneration) -ne $linuxGeneration) { throw 'Closing windows replaced the generation.' }
    $session = Open-TestTerminal $panel
    Send-Line $session 'printf "P310_%s=%s\n" REATTACH "$p310_live"'
    Assert-ClaudeConsole $session 'P310_REATTACH=original' 'reopening the terminal used the original shell state'

    $subscription = "https://subscribe.p109.example:$($endpoint.port)/p305?token=fixture-p305-url-secret"
    Set-TestSubscription $panel $subscription
    Invoke-PanelAction $panel ImportSubscription
    Assert-Panel $panel 'fixture subscription imported' @{ ProxyNotice = '已校验 2 个节点，跳过 1 个。按订阅序号显示。' }
    $choices = @('节点 1 · Shadowsocks', '节点 3 · Shadowsocks')
    Set-ProxyChoice $panel $choices $choices[0]
    Invoke-PanelAction $panel ApplyProxy
    Invoke-ClaudeFixture 'hold'
    Assert-Panel $panel 'fixture egress waiting for verification' @{ NetworkValue = '验证中' }
    Invoke-ClaudeFixture 'release'
    Assert-Panel $panel 'fixture egress verified' @{ NetworkValue = '在线'; NodeValue = '节点 1' }
    $browserView = Open-Browser $panel
    Send-Line $session '/bin/p308-oauth-fixture authorize; printf "P310_%s=%s\n" AUTH "$?"'
    try {
        Assert-ClaudeConsole $session 'P308_CALLBACK_ACCEPTED profile=0600 uid=20001' 'synthetic callback persisted protected Claude data'
    }
    catch {
        Invoke-ClaudeFixture 'claude-phases'
        throw
    }
    Assert-ClaudeConsole $session 'P310_AUTH=0' 'synthetic login completed'
    $previewPort = Get-Random -Minimum 24000 -Maximum 48000
    $seedBrowser = 'localStorage.setItem("p310","@MARKER@");document.cookie="p310=@MARKER@; Max-Age=86400; Path=/";document.body.style.background="#214d6f";'
    Start-PersistencePreview $session $previewPort $seedBrowser.Replace('@MARKER@', $project)
    Set-BrowserUri $browserView "http://127.0.0.1:$previewPort/seed"
    Assert-BrowserPixels $browserView 'persistence-browser-seed.png' '214d6f' 'actual Firefox saved synthetic local storage and a persistent cookie'
    Assert-ClaudePanelRedaction $panel
    Assert-TerminalPeer 'linux-before-stop'

    Stop-PersistenceProduct $session
    $session = $null
    Assert-BrowserScopeRetired $manager
    'PASS normal stop closed Firefox gracefully and released the private display'
    Assert-PersistenceSelection $linuxConfig 'Linux project'
    Assert-TerminalPeer 'linux-stopped'

    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'Linux restarted with egress closed' @{ EnvironmentValue = '运行中'; NetworkValue = '离线' }
    if ((Read-PersistenceGeneration) -eq $linuxGeneration) { throw 'Linux restart reused a retired generation.' }
    $projectDialog = Open-Projects $panel
    Assert-Panel $projectDialog 'restored Linux project in the panel' @{ SelectedProject = "当前项目  Linux · $project · /project" }
    Close-Projects $projectDialog
    Assert-PersistenceSelection $linuxConfig 'Linux project'
    $session = Open-TestTerminal $panel
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($project))).ToLowerInvariant()
    $readLinux = @'
sh -c 'test "$(pwd):$(id -u)" = "/project:20001" && test "$(stat -c %i p310-data)" = "$(cat p310-inode)" && printf "P310_%s=%s\n" LINUX "$(/bin/busybox sha256sum p310-data | cut -d " " -f 1)"'; if test -z "$p310_live"; then printf "P310_%s=empty\n" NEW_PTY; fi
'@
    Send-Line $session $readLinux
    Assert-ClaudeConsole $session "P310_LINUX=$digest" 'new ordinary child read the same ext4 inode and file content'
    Assert-ClaudeConsole $session 'P310_NEW_PTY=empty' 'normal stop retired the old shell state'

    $browserView = Open-Browser $panel
    $readBrowser = 'const saved=localStorage.getItem("p310")==="@MARKER@"&&document.cookie.split("; ").includes("p310=@MARKER@");document.body.style.background=saved?"#356739":"#a52727";'
    Start-PersistencePreview $session $previewPort $readBrowser.Replace('@MARKER@', $project)
    Set-BrowserUri $browserView "http://127.0.0.1:$previewPort/read"
    Assert-BrowserPixels $browserView 'persistence-browser-restored.png' '356739' 'restarted offline Firefox read both retained profile values without rewriting them'
    Set-ProxyChoice $panel $choices $choices[0]
    Invoke-PanelAction $panel ApplyProxy
    Assert-Panel $panel 'same manual node reverified after restart' @{ NetworkValue = '在线'; NodeValue = '节点 1' }
    Send-Line $session '/bin/p308-oauth-fixture resume; printf "P310_%s=%s\n" RESUME "$?"'
    Assert-ClaudeConsole $session 'P308_FIXTURE_RESUMED profile=0600 uid=20001' 'new terminal reused synthetic Claude data with original permissions'
    Assert-ClaudeConsole $session 'P310_RESUME=0' 'retained synthetic Claude session completed a fixture request'
    Invoke-ClaudeFixture 'claude-route'
    Assert-ClaudePanelRedaction $panel
    Stop-PersistenceProduct $session
    $session = $null
    Assert-BrowserScopeRetired $manager
    Assert-TerminalPeer 'linux-restored'

    $projectDialog = Open-Projects $panel
    Set-ProjectField $projectDialog WindowsPath $main
    Set-AccessMode $projectDialog '读写'
    Invoke-PanelAction $projectDialog SelectWindows
    Assert-Panel $projectDialog 'selected explicit Windows original directory' @{
        SelectedProject = '当前项目  Windows 原目录 · /share/files/main'
    }
    $windowsProfile = [guid](Read-ProjectView $endpoint).profile
    Close-Projects $projectDialog
    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'Windows project running' @{ EnvironmentValue = '运行中'; NetworkValue = '离线' }
    $windowsGeneration = Read-PersistenceGeneration
    $session = Open-TestTerminal $panel
    Send-Line $session @'
sh -c 'test "$(pwd):$(id -u)" = "/share/files/main:20001" && test "$(cat shared.txt)" = "windows-initial" && printf "linux-edited-original" > shared.txt && printf "P310_%s=20001\n" WINDOWS_WRITE'
'@
    Assert-ClaudeConsole $session 'P310_WINDOWS_WRITE=20001' 'ordinary child edited the authorized Windows original'
    if ([IO.File]::ReadAllText($original) -cne 'linux-edited-original') { throw 'The edit did not reach the Windows original.' }
    $originalHash = (Get-FileHash -LiteralPath $original).Hash

    $projectDialog = Open-Projects $panel
    Set-ProjectField $projectDialog WindowsPath $extra
    Set-AccessMode $projectDialog '只读'
    Invoke-PanelAction $projectDialog AddDirectory
    Assert-Panel $projectDialog 'separately authorized an additional directory' @{ ProjectNotice = '已单独授权附加目录。' }
    $grant = (Read-ProjectView $endpoint).directories | Where-Object { -not $_.primary -and $_.active -and $_.verified }
    if (-not $grant -or $grant.access -cne 'readOnly') { throw 'The additional directory was not authorized as read-only.' }
    Close-Projects $projectDialog
    Send-Line $session ('printf "P310_%s=%s\n" ADDITIONAL "$(cat ' + $grant.linuxPath + '/extra.txt)"')
    Assert-ClaudeConsole $session 'P310_ADDITIONAL=extra-retained' 'positive control read the additional original before revoke'
    $projectDialog = Open-Projects $panel
    Select-FolderRow $projectDialog $extra
    Invoke-PanelAction $projectDialog RevokeDirectory
    Assert-Panel $projectDialog 'revoked the additional directory' @{ ProjectNotice = '已撤销附加目录的访问权限。' }
    Close-Projects $projectDialog
    $windowsConfig = (Get-FileHash -LiteralPath $selection).Hash
    Stop-PersistenceProduct $session
    $session = $null
    Assert-PersistenceSelection $windowsConfig 'Windows selection'
    if ((Get-FileHash -LiteralPath $original).Hash -cne $originalHash -or
        (Get-FileHash -LiteralPath $extraFile).Hash -cne $extraHash) {
        throw 'Normal stop changed a Windows original.'
    }
    'PASS both Windows originals survived normal stop byte for byte'
    Assert-TerminalPeer 'windows-stopped'

    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'Windows restarted with egress closed' @{ EnvironmentValue = '运行中'; NetworkValue = '离线' }
    $restartedWindows = Read-PersistenceGeneration
    if ($restartedWindows -eq $windowsGeneration) { throw 'Windows restart reused a retired generation.' }
    $restored = Read-ProjectView $endpoint
    if ([guid]$restored.profile -ne $windowsProfile -or
        @($restored.directories | Where-Object { $_.primary -and $_.active -and $_.verified -and $_.access -ceq 'readWrite' }).Count -ne 1 -or
        @($restored.directories | Where-Object { $_.id -ceq $grant.id -and -not $_.active -and -not $_.verified }).Count -ne 1) {
        throw 'The trusted project view did not revalidate only the valid Windows authorization.'
    }
    'PASS trusted host restored the same Windows profile and revalidated only the active read-write grant'
    Assert-PersistenceSelection $windowsConfig 'Windows selection'
    $session = Open-TestTerminal $panel
    Send-Line $session ('if cat ' + $grant.linuxPath +
        '/extra.txt >/dev/null 2>&1; then extra=opened; else extra=denied; fi; printf "P310_%s=%s:%s:%s\n" WINDOWS "$(id -u)" "$(cat shared.txt)" "$extra"')
    Assert-ClaudeConsole $session 'P310_WINDOWS=20001:linux-edited-original:denied' 'restarted terminal read the same original and could not open the revoked directory'
    [IO.File]::WriteAllText($original, 'windows-edited-original')
    Send-Line $session 'printf "P310_%s=%s\n" LIVE "$(cat shared.txt)"'
    Assert-ClaudeConsole $session 'P310_LIVE=windows-edited-original' 'Windows edit immediately reached the same restarted terminal'
    Stop-PersistenceProduct $session
    $session = $null

    $aclBefore = Get-Acl -LiteralPath $main
    $limited = Get-Acl -LiteralPath $main
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $deny = [Security.AccessControl.FileSystemAccessRule]::new(
        $sid, [Security.AccessControl.FileSystemRights]::WriteData, [Security.AccessControl.AccessControlType]::Deny)
    $limited.AddAccessRule($deny)
    try {
        Set-Acl -LiteralPath $main -AclObject $limited
        Invoke-PanelAction $panel StartAction
        Assert-Panel $panel 'startup refused an unchanged path with a now-invalid ACL' @{
            EnvironmentValue = '故障'; NetworkValue = '故障'; NetworkDetail = '当前项目的目录或授权未通过核验。请在项目中检查授权并恢复环境。'
        }
        if (Test-Path -LiteralPath $receipt) { throw 'The denied Windows ACL admitted a new generation.' }
        Assert-TerminalPeer 'windows-acl-refused'
    }
    finally { Set-Acl -LiteralPath $main -AclObject $aclBefore }

    Invoke-PanelAction $panel RecoverAction
    Assert-Panel $panel 'startup recovered after the owned fixture ACL was restored' @{ EnvironmentValue = '运行中'; NetworkValue = '离线' }
    if ((Read-PersistenceGeneration) -eq $restartedWindows) { throw 'Recovery reused a retired generation.' }
    Assert-PersistenceSelection $windowsConfig 'Windows selection'
    $session = Open-TestTerminal $panel
    Send-Line $session 'printf "P310_%s=%s\n" RECOVER "$(cat shared.txt)"'
    Assert-ClaudeConsole $session 'P310_RECOVER=windows-edited-original' 'terminal read the original after authorization recovery'
    Stop-PersistenceProduct $session
    $session = $null
    if ([IO.File]::ReadAllText($original) -cne 'windows-edited-original' -or
        (Get-FileHash -LiteralPath $extraFile).Hash -cne $extraHash) {
        throw 'The final stop changed the primary or revoked Windows original.'
    }
    Assert-TerminalPeer 'final-stop'
    Close-Panel $panel
    $completed = $true
}
finally {
    try {
        if ($panel -and -not $panel.HasExited) { $null = $panel.CloseMainWindow() }
        if ($manager) {
            $remaining = $manager.StandardOutput.ReadToEndAsync()
            if (-not $manager.HasExited) {
                try { $manager.StandardInput.WriteLine('quit') }
                catch [IO.IOException] { if (-not $manager.HasExited) { throw } }
                if (-not $manager.WaitForExit(24000)) { $manager.Kill(); $null = $manager.WaitForExit(5000) }
            }
            if ($completed -or ($errors.IsCompletedSuccessfully -and $remaining.IsCompletedSuccessfully)) {
                $diagnostics = $errors.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
                $output = $remaining.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
                if (($diagnostics + $output) -match $credentialPattern) { throw 'A fixture credential appeared in management logs.' }
                $diagnostics -split '\r?\n' | Where-Object { $_ -cmatch '^Workbench (Start|Stop|Recover|acceptance fixture stopped)' }
            }
            if ($completed -and $manager.ExitCode -ne 0) { throw 'The fixture management host did not exit cleanly.' }
        }
    }
    finally {
        try {
            if ($manager -and (Test-Path -LiteralPath $receipt)) { $null = & $Dotnet $hostPath test-wsl stop }
            if ($startedPeer) { $null = & $Dotnet $hostPath test-control-wsl stop }
        }
        finally {
            if (Test-Path -LiteralPath $selection) {
                $saved = (Get-Content -LiteralPath $selection -Raw | ConvertFrom-Json).Project
                if ($saved.LinuxId -ceq $project -or ($windowsProfile -and [guid]$saved.Profile -eq $windowsProfile)) {
                    if ($baseline) { [IO.File]::WriteAllBytes($selection, $baseline) }
                    else { Remove-Item -LiteralPath $selection }
                }
            }
        }
    }
}
'PASS synthetic credential canaries absent from terminal, panel and management output'
