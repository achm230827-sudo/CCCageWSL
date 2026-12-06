. (Join-Path $repository 'fixtures/p3-04/console-actions.ps1')
. (Join-Path $repository 'fixtures/p3-04/peer-actions.ps1')

function Read-ConsoleMarker($Session, [string]$Pattern) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $value = [regex]::Matches((Call-Console $Session @{ action = 'text' }), $Pattern)
        if ($value.Count) { return $value[-1] }
        Start-Sleep -Milliseconds 80
    } while ($clock.Elapsed -lt $timeout -and -not $Session.Native.HasExited)
    throw 'The owned console did not show the expected fixture marker.'
}

function Assert-RefusedTerminalTicket($Offer, [guid]$Ticket) {
    $pipe = New-TestPipe $Offer.pipeName
    try {
        $hello = $Ticket.ToByteArray()
        $pipe.Write($hello, 0, $hello.Length)
        $data = [byte[]]::new(1)
        if ($pipe.ReadAsync($data, 0, 1).WaitAsync($timeout).GetAwaiter().GetResult() -ne 0) {
            throw 'An invalid attachment ticket received terminal bytes.'
        }
    }
    finally { $pipe.Dispose() }
}

function Assert-RetiredTerminalPipe([string]$Name) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $Name, [IO.Pipes.PipeAccessRights]::ReadWrite,
        [IO.Pipes.PipeOptions]::Asynchronous, [Security.Principal.TokenImpersonationLevel]::Identification,
        [IO.HandleInheritability]::None)
    try {
        try { $pipe.Connect(500) }
        catch [TimeoutException] { return }
        throw 'An old attachment pipe accepted a connection after the product stopped.'
    }
    finally { $pipe.Dispose() }
}

$timeout = [TimeSpan]::FromSeconds(26)
$pwshPath = (Get-Command pwsh.exe -CommandType Application).Source
$receipt = Join-Path $repository '.runtime/P1-03/active-run.json'
$peerReceipt = Join-Path $repository '.runtime/P1-05/control/control-run.json'
if ((Test-Path -LiteralPath $receipt) -or (Test-Path -LiteralPath $peerReceipt)) {
    throw 'Background acceptance requires the two owned test environments to be stopped.'
}
$null = & $Dotnet $hostPath test-wsl verify
$null = & $Dotnet $hostPath test-control-wsl verify
$nativeClients = [Collections.Generic.List[Diagnostics.Process]]::new()
$startedPeer = $false
$session = $null
$panel = $null
$manager = $null
$errors = $null
$output = $null
try {
    $null = & $Dotnet $hostPath test-control-wsl start
    $startedPeer = $true
    Assert-TerminalPeer 'before-start'
    $manager = Start-AcceptanceProcess $Dotnet @($hostPath, 'serve-management') -Service -CaptureError
    $endpoint = Read-Endpoint $manager
    $errors = $manager.StandardError.ReadToEndAsync()
    $descriptor = @($endpoint.pipeName, $endpoint.instanceId, "$($endpoint.processId)")
    $panel = Open-Panel $descriptor
    Assert-Panel $panel 'initial trusted state' @{ EnvironmentValue = '停止'; NetworkValue = '离线'; TerminalValue = '终端未运行' }
    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'verified product generation' @{ EnvironmentValue = '运行中'; NetworkValue = '离线' }
    $network = ''
    do {
        $line = Read-ServiceLine $manager
        if ($line -cmatch '^TASK workload \d+ (net:\[\d+\]) ') { $network = $Matches[1] }
    } while ($line -cnotmatch '^READY ')
    if (-not $network) { throw 'The trusted product network identity was absent.' }
    $output = $manager.StandardOutput.ReadToEndAsync()

    $session = Open-TestTerminal $panel
    Assert-Panel $panel 'attached console reported by host' @{ TerminalValue = '终端已连接' }
    Send-Line $session @'
printf 'P309_%s=%s:%s:%s\n' SHELL "$$" "$(cut -d ' ' -f 22 /proc/$$/stat)" "$(readlink /proc/$$/ns/pid)"; printf 'P309_%s=%s:%s\n' IDS "$(id -u)" "$(id -g)"; printf 'P309_%s=%s\n' NET "$(readlink /proc/$$/ns/net)"
'@
    $shell = (Read-ConsoleMarker $session 'P309_SHELL=(\d+:\d+:pid:\[\d+\])').Groups[1].Value
    Assert-ConsoleText $session 'P309_IDS=20001:20001' 'original shell ran as ordinary UID/GID 20001'
    Assert-ConsoleText $session ('P309_NET=' + [regex]::Escape($network)) 'shell joined the trusted product network'
    Send-Line $session @'
sh -c 'printf "P309_%s=%s\n" CHILD "$(id -u)"; grep -E "^(CapEff|NoNewPrivs|Seccomp):" /proc/$$/status; printf "\033]52;c;P309_%s\007" PRIVATE_SIGNAL; i=0; while :; do i=$((i+1)); printf "P309_%s=%s:%s:%s\n" TICK "$$" "$i" "$(date +%s)"; sleep 1; done'
'@
    Assert-ConsoleText $session 'P309_CHILD=20001' 'foreground task ran as ordinary UID 20001'
    Assert-ConsoleText $session 'CapEff:\s+0{16}' 'foreground effective capabilities were empty'
    Assert-ConsoleText $session 'NoNewPrivs:\s+1' 'foreground task could not gain privileges'
    Assert-ConsoleText $session 'Seccomp:\s+2' 'foreground task kept its seccomp filter'
    $tickPattern = 'P309_TICK=(\d+):(\d+):(\d+)'
    $beforeClose = Read-ConsoleMarker $session $tickPattern
    $job = $beforeClose.Groups[1].Value
    $next = 1 + [int]$beforeClose.Groups[2].Value
    $clockOffset = [long]$beforeClose.Groups[3].Value - [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    if ([Math]::Abs($clockOffset) -gt 2) { throw 'The test clocks did not agree.' }
    Close-Panel $panel
    $panel = $null
    Assert-ConsoleText $session "P309_TICK=${job}:${next}:\d+" 'same foreground task progressed after closing the panel'
    if ($manager.HasExited) { throw 'Closing the panel exited the trusted management host.' }
    $panel = Open-Panel $descriptor
    Assert-Panel $panel 'reopened panel observed existing attached terminal' @{
        HostLink = '宿主已连接'; EnvironmentValue = '运行中'; NetworkValue = '离线'; TerminalValue = '终端已连接'
    }
    if ((Request-TestTerminal $endpoint).admission -cne 'busy') { throw 'A second viewer was admitted.' }
    'PASS only one viewer was admitted while the initial console was open'

    Close-TestTerminalWindow $session
    $session = $null
    Assert-Panel $panel 'closing native window left the terminal in the background' @{
        EnvironmentValue = '运行中'; TerminalValue = '终端会话在后台运行'; TerminalAction = '接回终端'
    }
    $old = Request-TestTerminal $endpoint
    if ($old.admission -cne 'accepted') { throw 'A detached session did not offer a view.' }
    if ((Request-TestTerminal $endpoint).admission -cne 'busy') { throw 'A second pending viewer was admitted.' }
    Assert-RefusedTerminalTicket $old ([guid]::Empty)
    Assert-Panel $panel 'invalid viewer left the original session in the background' @{ TerminalValue = '终端会话在后台运行' }
    $new = Request-TestTerminal $endpoint
    if ($new.admission -cne 'accepted' -or $new.ticket -ceq $old.ticket -or $new.pipeName -ceq $old.pipeName) {
        throw 'Attachment tickets and pipe names were not fresh.'
    }
    Assert-RefusedTerminalTicket $new ([guid]$old.ticket)
    'PASS a stale viewer ticket could not attach to the live session'
    Assert-Panel $panel 'background remained after stale ticket refusal' @{ TerminalValue = '终端会话在后台运行' }

    Close-Panel $panel
    $panel = $null
    $closedAt = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    Assert-TerminalPeer 'both-windows-closed'
    Start-Sleep -Milliseconds 5400
    $reopenedAt = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $panel = Open-Panel $descriptor
    Assert-Panel $panel 'new panel read background state from the same host' @{
        EnvironmentValue = '运行中'; NetworkValue = '离线'; TerminalValue = '终端会话在后台运行'; TerminalAction = '接回终端'
    }
    $session = Open-TestTerminal $panel
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $visible = Call-Console $session @{ action = 'text' }
        $inGap = @([regex]::Matches($visible, $tickPattern) | Where-Object {
            $_.Groups[1].Value -eq $job -and
                [long]$_.Groups[3].Value -gt ($closedAt + 1) -and [long]$_.Groups[3].Value -lt ($reopenedAt - 1)
        })
        if ($inGap.Count -ge 2) { break }
        Start-Sleep -Milliseconds 80
    } while ($clock.Elapsed.TotalSeconds -lt 8 -and -not $session.Native.HasExited)
    if ($inGap.Count -lt 2) { throw 'Replayed output did not prove progress in the interval with both windows closed.' }
    if ($visible -cmatch 'P309_PRIVATE_SIGNAL' -or (Call-Console $session @{ action = 'title' }) -cne 'CCCageWSL 受管终端') {
        throw 'A filtered terminal control string reappeared in the reconnected viewer.'
    }
    "PASS same foreground Linux job produced $($inGap.Count) replayed heartbeats while both windows were closed"
    'PASS retained output preserved the terminal display filter'
    Assert-Panel $panel 'existing terminal attached again' @{ TerminalValue = '终端已连接' }
    $null = Call-Console $session @{ action = 'type'; text = [string][char]3 }
    Send-Line $session @'
result=$?; printf 'P309_%s=%s\n' SIGNAL "$result"; printf 'P309_%s=%s:%s:%s\n' REATTACHED "$$" "$(cut -d ' ' -f 22 /proc/$$/stat)" "$(readlink /proc/$$/ns/pid)"
'@
    Assert-ConsoleText $session 'P309_SIGNAL=130' 'Ctrl+C reached the original foreground Linux job'
    Assert-ConsoleText $session ('P309_REATTACHED=' + [regex]::Escape($shell)) 'shell PID, start ticks and PID namespace matched after reattachment'
    $size = @(Call-Console $session @{ action = 'size' })
    Send-Line $session @'
printf 'P309_%s=%s\n' SIZE "$(stty size)"
'@
    Assert-ConsoleText $session "P309_SIZE=$($size[1]) $($size[0])" 'the existing PTY adopted the reattached viewport'

    Send-Line $session @'
head -c 262144 /dev/zero | tr '\000' x; if test "$?" -eq 0; then printf '\nP309_%s\n' BULK_DONE; fi
'@
    Assert-ConsoleText $session 'P309_BULK_DONE' 'attached terminal reached the end of a burst larger than its retained history'

    Send-Line $session @'
printf 'P309_%s\n' EXIT_ARMED; sleep 10; exit 47
'@
    Assert-ConsoleText $session 'P309_EXIT_ARMED' 'scheduled a Linux exit while the window was closing'
    Close-TestTerminalWindow $session
    $session = $null
    Assert-Panel $panel 'original terminal was detached before Linux exited' @{ TerminalValue = '终端会话在后台运行' }
    Assert-Panel $panel 'trusted host recorded detached Linux exit' @{ TerminalValue = '终端已结束，退出状态 47。' }
    Close-Panel $panel
    $panel = Open-Panel $descriptor
    Assert-Panel $panel 'reopened panel retained the actual exit status' @{ TerminalValue = '终端已结束，退出状态 47。' }

    $session = Open-TestTerminal $panel
    Assert-ConsoleText $session 'cccage\$ ' 'a new terminal was allowed after Linux ended the previous session'
    Send-Line $session @'
printf 'p309' > /tmp/p309-owned-marker; sh -c 'printf "P309_%s=%s\n" STOP_JOB "$$"; exec sleep 90'
'@
    Assert-ConsoleText $session 'P309_STOP_JOB=\d+' 'a fresh Linux workload was active before explicit stop'
    Close-TestTerminalWindow $session
    $session = $null
    Assert-Panel $panel 'stop target was a detached session' @{ TerminalValue = '终端会话在后台运行' }
    $pending = Request-TestTerminal $endpoint
    if ($pending.admission -cne 'accepted') { throw 'The detached target did not offer a pending viewer.' }
    Invoke-PanelAction $panel StopAction
    Assert-Panel $panel 'targeted stop retired the detached session' @{
        EnvironmentValue = '停止'; NetworkValue = '离线'; TerminalValue = '终端未运行'
    }
    if (Test-Path -LiteralPath $receipt) { throw 'The stopped generation retained its active receipt.' }
    Assert-RetiredTerminalPipe $pending.pipeName
    if ((Request-TestTerminal $endpoint).admission -cne 'unavailable') { throw 'A stopped generation admitted a viewer.' }
    'PASS stop released the product receipt and pending viewer pipe'
    Assert-TerminalPeer 'after-product-stop'

    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'new generation was offline and had no old session' @{
        EnvironmentValue = '运行中'; NetworkValue = '离线'; TerminalValue = '终端未运行'
    }
    $session = Open-TestTerminal $panel
    Send-Line $session @'
if test ! -e /tmp/p309-owned-marker; then printf 'P309_%s\n' CLEAN_SCOPE; fi
'@
    Assert-ConsoleText $session 'P309_CLEAN_SCOPE' 'new PTY did not inherit the retired scope or private files'
    Invoke-PanelAction $panel StopAction
    Assert-Panel $panel 'final product stop' @{ EnvironmentValue = '停止'; NetworkValue = '离线'; TerminalValue = '终端未运行' }
    if (-not $session.Native.WaitForExit(8000) -or $session.Native.ExitCode -ne 256) {
        throw 'The active viewer did not close with the connection result after stop.'
    }
    Close-Driver $session
    $session = $null
    Assert-TerminalPeer 'final'
    Close-Panel $panel
    $panel = $null
}
finally {
    try {
        if ($session -and -not $session.Native.HasExited) { $session.Native.Kill(); $null = $session.Native.WaitForExit(5000) }
        if ($session) { Close-Driver $session }
        if ($panel -and -not $panel.HasExited) { Close-Panel $panel }
        if ($manager -and -not $manager.HasExited) { $manager.Kill(); $null = $manager.WaitForExit(5000) }
        if (Test-Path -LiteralPath $receipt) { $null = & $Dotnet $hostPath test-wsl stop }
    }
    finally {
        if ($startedPeer -and (Test-Path -LiteralPath $peerReceipt)) { $null = & $Dotnet $hostPath test-control-wsl stop }
    }
    if ($output) { $null = $output.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() }
    if ($errors) {
        $issues = $errors.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult() -split '\r?\n'
        $issues | Where-Object { $_ -cmatch '^(P304_GUARD|Workbench terminal|REFUSED )' }
    }
}
