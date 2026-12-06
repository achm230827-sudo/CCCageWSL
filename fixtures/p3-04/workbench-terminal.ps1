. (Join-Path $PSScriptRoot 'console-actions.ps1')

. (Join-Path $PSScriptRoot 'peer-actions.ps1')

$timeout = [TimeSpan]::FromSeconds(22)
$pwshPath = (Get-Command pwsh.exe -CommandType Application).Source
$null = & $Dotnet $hostPath test-wsl verify
$null = & $Dotnet $hostPath test-control-wsl verify
$receipt = Join-Path $repository '.runtime/P1-03/active-run.json'
$peerReceipt = Join-Path $repository '.runtime/P1-05/control/control-run.json'
if ((Test-Path -LiteralPath $receipt) -or (Test-Path -LiteralPath $peerReceipt)) {
    throw 'The two owned terminal test resources need to start without an active run.'
}
$startedPeer = $false
$nativeClients = [Collections.Generic.List[Diagnostics.Process]]::new()
$session = $null
try {
    $null = & $Dotnet $hostPath test-control-wsl start
    $startedPeer = $true
    Assert-TerminalPeer 'before-launch'
    $manager = Start-AcceptanceProcess $Dotnet @($hostPath, 'serve-management') -Service
    $endpoint = Read-Endpoint $manager
    if ((Request-TestTerminal $endpoint).admission -ne 'unavailable') { throw 'Stopped product admitted a terminal.' }
    'PASS stopped generation refused terminal admission'
    $panel = Open-Panel @($endpoint.pipeName, $endpoint.instanceId, $endpoint.processId)
    Assert-Panel $panel 'initial environment stopped' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }
    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'guarded product started' @{ EnvironmentValue = '运行中'; NetworkValue = '离线'; CommandNotice = '环境已启动。' }
    $workbenchNet = ''
    do {
        $line = Read-ServiceLine $manager
        if ($line -cmatch '^TASK workload \d+ (net:\[\d+\]) ') { $workbenchNet = $Matches[1] }
    } while ($line -cnotmatch '^READY ')
    if (-not $workbenchNet) { throw 'The trusted product network evidence is missing.' }

    $offer = Request-TestTerminal $endpoint
    if ($offer.admission -cne 'accepted') { throw 'Expected one pending terminal reservation.' }
    $unknown = New-TestPipe $offer.pipeName
    try {
        $incorrect = [byte[]]::new(16)
        $unknown.Write($incorrect, 0, $incorrect.Length)
        $data = [byte[]]::new(1)
        if ($unknown.ReadAsync($data, 0, 1).WaitAsync($timeout).GetAwaiter().GetResult() -ne 0) {
            throw 'A wrong ticket received terminal data.'
        }
    }
    finally { $unknown.Dispose() }
    'PASS wrong ticket closed dedicated terminal channel'

    $session = Open-TestTerminal $panel
    Assert-ConsoleText $session 'cccage\$ ' 'owned native console reached Linux shell'
    if ((Request-TestTerminal $endpoint).admission -cne 'busy') { throw 'An active terminal admitted a second client.' }
    'PASS second terminal refused while first attached'
    Assert-TerminalPeer 'first-terminal'

    Send-Line $session @'
printf 'P304_%s=%s\n' INPUT '你好'; printf 'P304_%s=%s:%s:%s\n' USER "$(id -u)" "$(id -g)" "$(uname -s)"; printf 'P304_%s=%s\n' TTY "$(tty)"; printf 'P304_%s=%s\n' NET "$(readlink /proc/$$/ns/net)"
'@
    Assert-ConsoleText $session 'P304_INPUT=你好' 'UTF-8 input and output'
    Assert-ConsoleText $session 'P304_USER=20001:20001:Linux' 'real ordinary Linux user UID=20001 GID=20001'
    Assert-ConsoleText $session 'P304_TTY=/dev/pts/0' 'private assigned slave /dev/pts/0'
    Assert-ConsoleText $session ('P304_NET=' + [regex]::Escape($workbenchNet)) 'terminal joined the verified product network'
    Send-Line $session @'
sh -c 'printf "P304_%s=%s\n" CHILD "$(id -u)"; grep -E "^(Uid|Gid|Cap(Inh|Prm|Eff|Bnd|Amb)|NoNewPrivs|Seccomp):" /proc/$$/status'
'@
    Assert-ConsoleText $session 'P304_CHILD=20001' 'ordinary Linux child process'
    foreach ($field in 'CapInh','CapPrm','CapEff','CapBnd','CapAmb') {
        Assert-ConsoleText $session ($field + ':\s+0{16}') "$field empty in Linux child"
    }
    Assert-ConsoleText $session 'NoNewPrivs:\s+1' 'child cannot gain privileges'
    Assert-ConsoleText $session 'Seccomp:\s+2' 'child seccomp remains enforced'
    Send-Line $session @'
if command -v cmd.exe >/dev/null; then printf 'P304_%s\n' UNEXPECTED; else printf 'P304_%s\n' NO_HOST_SHELL; fi
'@
    Assert-ConsoleText $session 'P304_NO_HOST_SHELL' 'Linux terminal has no Windows shell entry'
    Send-Line $session @'
printf '\033]0;P304_FORBIDDEN_TITLE\007\033[31mP304_%s\033[0m\n' DISPLAY
'@
    Assert-ConsoleText $session 'P304_DISPLAY' 'safe VT display output'
    if ((Call-Console $session @{ action = 'title' }) -cne 'CCCageWSL 受管终端') {
        throw 'Guest OSC changed the Windows window title.'
    }
    'PASS guest OSC was discarded'

    $size = @(Call-Console $session @{ action = 'size' })
    Send-Line $session @'
printf 'P304_%s=%s\n' INITIAL "$(stty size)"
'@
    Assert-ConsoleText $session "P304_INITIAL=$($size[1]) $($size[0])" "initial viewport reached Linux rows=$($size[1]) cols=$($size[0])"
    $newColumns = $size[0] - 5
    $newRows = $size[1] - 3
    $null = Call-Console $session @{ action = 'resize'; columns = $newColumns; rows = $newRows }
    Start-Sleep -Milliseconds 320
    Send-Line $session @'
printf 'P304_%s=%s\n' RESIZED "$(stty size)"
'@
    Assert-ConsoleText $session "P304_RESIZED=$newRows $newColumns" "resize updated Linux PTY rows=$newRows cols=$newColumns"

    Send-Line $session @'
sh -c 'printf "P304_%s\n" FOREGROUND; exec sleep 30'
'@
    Assert-ConsoleText $session 'P304_FOREGROUND' 'foreground Linux job started'
    $null = Call-Console $session @{ action = 'type'; text = [string][char]3 }
    Send-Line $session @'
printf 'P304_%s=%s\n' INT "$?"
'@
    Assert-ConsoleText $session 'P304_INT=130' 'native Ctrl+C interrupted Linux foreground job status=130'
    Assert-TerminalPeer 'interactive'

    Send-Line $session 'exit 37'
    if (-not $session.Native.WaitForExit(8000)) {
        $observed = Call-Console $session @{ action = 'text' }
        throw "The Linux shell did not exit within eight seconds. $($observed.Trim())"
    }
    if ($session.Native.ExitCode -ne 37) {
        $observed = Call-Console $session @{ action = 'text' }
        throw "The native terminal returned $($session.Native.ExitCode), expected 37. $($observed.Trim())"
    }
    Close-Driver $session
    Assert-Panel $panel 'trusted Linux exit code reached panel' @{ TerminalValue = '终端已结束，退出状态 37。' }
    Save-Panel $panel 'linux-exit-37.png'

    $session = Open-TestTerminal $panel
    Assert-ConsoleText $session 'cccage\$ ' 'new session after normal terminal exit'
    Send-Line $session 'exit 125'
    if (-not $session.Native.WaitForExit(8000) -or $session.Native.ExitCode -ne 125) {
        throw 'Linux exit status 125 was not preserved.'
    }
    Close-Driver $session
    Assert-Panel $panel 'Linux status 125 remained a Linux result' @{ TerminalValue = '终端已结束，退出状态 125。' }

    $session = Open-TestTerminal $panel
    Assert-ConsoleText $session 'cccage\$ ' 'new session before client loss'
    Send-Line $session @'
printf 'retained' > /tmp/p304-session; sh -c 'printf "P304_%s\n" DISCONNECT; exec sleep 45'
'@
    Assert-ConsoleText $session 'P304_DISCONNECT' 'Linux command live before client loss'
    $session.Native.Kill()
    if (-not $session.Native.WaitForExit(6000)) { throw 'The known test terminal did not exit.' }
    Close-Driver $session
    Assert-Panel $panel 'abrupt viewer loss detached its managed PTY' @{ TerminalValue = '终端会话在后台运行' }
    Assert-TerminalPeer 'client-disconnected'

    $session = Open-TestTerminal $panel
    Assert-ConsoleText $session 'P304_DISCONNECT' 'reopened terminal replayed the active Linux session'
    $null = Call-Console $session @{ action = 'type'; text = [string][char]3 }
    Send-Line $session @'
if grep -qx retained /tmp/p304-session; then printf 'P304_%s\n' SAME_SCOPE; fi
'@
    Assert-ConsoleText $session 'P304_SAME_SCOPE' 'abrupt viewer loss preserved the original private scope'
    Invoke-PanelAction $panel StopAction
    if (-not $session.Native.WaitForExit(8000) -or $session.Native.ExitCode -ne 256) {
        throw 'Product stop did not close the independent terminal channel.'
    }
    Close-Driver $session
    Assert-Panel $panel 'product stop closed attached terminal with native result 256' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }
    if (Test-Path -LiteralPath $receipt) { throw 'Stopped product kept its active receipt.' }
    Assert-TerminalPeer 'after-product-stop'
    Save-Panel $panel 'stopped-terminal.png'

    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'new guarded generation remained offline' @{ EnvironmentValue = '运行中'; NetworkValue = '离线'; CommandNotice = '环境已启动。' }
    $session = Open-TestTerminal $panel
    Assert-ConsoleText $session 'cccage\$ ' 'terminal attached before management host loss'
    $manager.Kill()
    if (-not $manager.WaitForExit(5000)) { throw 'The owned management fixture did not exit.' }
    if (-not $session.Native.WaitForExit(8000) -or $session.Native.ExitCode -ne 256) {
        throw 'Loss of the management host did not close the native terminal.'
    }
    Close-Driver $session
    Assert-Panel $panel 'management host loss closed the terminal with native result 256' @{ HostLink = '宿主状态不可用'; NetworkValue = '未知' }
    Assert-TerminalPeer 'after-host-loss'
    Close-Panel $panel
}
finally {
    try {
        foreach ($native in $nativeClients) {
            if (-not $native.HasExited) {
                $native.Kill()
                $null = $native.WaitForExit(5000)
            }
        }
        if ($session) {
            Close-Driver $session
        }
        if (Test-Path -LiteralPath $receipt) {
            $clock = [Diagnostics.Stopwatch]::StartNew()
            do {
                try {
                    $lock = [IO.File]::Open((Join-Path $repository '.runtime/P1-03/resource.lock'), 'Open', 'ReadWrite', 'None')
                    $lock.Dispose()
                    break
                }
                catch [IO.IOException] {
                    if ($clock.Elapsed -gt $timeout) { throw }
                    Start-Sleep -Milliseconds 120
                }
            } while ($true)
            $null = & $Dotnet $hostPath test-wsl stop
        }
    }
    finally {
        if ($startedPeer) { $null = & $Dotnet $hostPath test-control-wsl stop }
    }
}
