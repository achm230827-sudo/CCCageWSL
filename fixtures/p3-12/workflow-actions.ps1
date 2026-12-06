function Assert-WorkflowProbe($Session, [string]$Phase, [bool]$Online) {
    $expected = if ($Online) { '20001:1:1:0' } else { '20001:0:0:0' }
    Send-Line $Session ('printf "P312_%s=%s\n" ' + $Phase + ' "$(/bin/proxy-probe)"')
    Assert-ClaudeConsole $Session "P312_$Phase=P305_RESULT=$expected" "$Phase ordinary child checked TCP, DNS and direct access"
}

function Get-WorkflowGeneration {
    $generation = [guid](Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json).Generation
    if ($generation -eq [guid]::Empty) { throw 'The trusted generation receipt was missing.' }
    $generation
}

function Stop-WorkflowProduct($Panel, $Session) {
    Invoke-PanelAction $Panel StopAction
    Assert-Panel $Panel 'targeted stop retired the product environment' @{
        EnvironmentValue = '停止'; NetworkValue = '离线'; TerminalValue = '终端未运行'
    }
    if ((Test-Path -LiteralPath $receipt) -or -not $Session.Native.WaitForExit(12000) -or $Session.Native.ExitCode -ne 256) {
        throw 'The product stop did not release the verified generation and terminal.'
    }
    Close-Driver $Session
    'PASS product terminal exited and the generation receipt was released'
}

function Start-WorkflowPreview($Session, [int]$Port) {
    $page = @'
<!doctype html><title>Private project preview</title>
<body style="background:#234b70;color:white;font:32px sans-serif;padding:32px">
<h1>Private project preview</h1><p id="result">Local development page</p>
<script>
const online=location.pathname==="/online", fault=location.pathname==="/fault";
function show(color,text){document.body.style.background=color;document.getElementById("result").textContent=text;}
if(online||fault){
  const image=new Image();
  image.hidden=true;document.body.appendChild(image);
  image.onload=()=>show(online?"#356739":"#a52829","External image delivered");
  image.onerror=()=>show(fault?"#704670":"#a52829","External image denied");
  image.src=online?"https://signin.p308.test/image.png":"https://closed.p307.test/image.png";
}
</script>
'@
    Send-Line $Session "cat > index.html <<'P312_HTML'"
    foreach ($line in $page -split '\r?\n') { Send-Line $Session $line }
    Send-Line $Session 'P312_HTML'
    Send-Line $Session 'mkdir -p /tmp/p307 && cat index.html > /tmp/p307/index.html'
    Send-Line $Session "/bin/preview-probe $Port &"
    $probe = @'
for i in 1 2 3 4 5; do if wget -q -O /tmp/p312-http "http://127.0.0.1:@PORT@/" && grep -q "Private project preview" /tmp/p312-http && test ! -e /profile; then printf "P312_%s=%s\n" PREVIEW "$(id -u)"; break; fi; sleep 0.2; done
'@
    Send-Line $Session $probe.Replace('@PORT@', "$Port")
    Assert-ClaudeConsole $Session 'P312_PREVIEW=20001' 'ordinary terminal served its project preview without access to the browser profile'
    $connection = [Net.Sockets.TcpClient]::new()
    try {
        $reached = $false
        try {
            $connection.ConnectAsync('127.0.0.1', $Port).WaitAsync([TimeSpan]::FromSeconds(2)).GetAwaiter().GetResult()
            $reached = $true
        }
        catch {
            if ($_.Exception.GetBaseException() -isnot [Net.Sockets.SocketException] -and
                $_.Exception.GetBaseException() -isnot [TimeoutException]) { throw }
        }
        if ($reached) { throw 'Windows reached the private development listener.' }
        'PASS Windows could not connect to the managed preview port'
    }
    finally { $connection.Dispose() }
}

function Get-WorkflowConsole($Session) {
    $observed = Call-Console $Session @{ action = 'text' }
    if ($observed -match $credentialPattern) { throw 'A fixture credential became visible in the managed terminal.' }
    $observed
}

function Assert-WorkflowHeld($Session) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $text = Get-WorkflowConsole $Session
        $begin = $text.LastIndexOf('P312_HOLD=ready', [StringComparison]::Ordinal)
        $after = if ($begin -ge 0) { $text.Substring($begin) } else { '' }
        if ($after -cmatch 'P305_HELD=1') { return }
        if ($after -cmatch 'P312_HOLD_EXIT=\d+') { break }
        Start-Sleep -Milliseconds 80
    } while ($clock.Elapsed.TotalSeconds -lt 12 -and -not $Session.Native.HasExited)
    $markers = [regex]::Matches($after, '(?:P305_(?:RESULT|CLOSED)|P312_HOLD_EXIT)=[0-9:]+').Value -join ' '
    throw "The native held probe did not confirm the connection ($markers)."
}

function Confirm-WorkflowReconnect($Run, $Endpoint, [string[]]$Descriptor) {
    Send-Line $Run.Session @'
printf 'P312_%s=%s:%s:%s\n' SHELL "$$" "$(cut -d ' ' -f 22 /proc/$$/stat)" "$(readlink /proc/$$/ns/pid)"
'@
    Assert-ClaudeConsole $Run.Session 'P312_SHELL=\d+:\d+:pid:\[\d+\]' 'recorded the original shell identity'
    $shell = [regex]::Match((Get-WorkflowConsole $Run.Session), 'P312_SHELL=(\d+:\d+:pid:\[\d+\])').Groups[1].Value
    Send-Line $Run.Session @'
sh -c 'i=0; while :; do i=$((i+1)); printf "P312_%s=%s:%s:%s\n" TICK "$$" "$i" "$(date +%s)"; sleep 1; done'
'@
    $pattern = 'P312_TICK=(\d+):(\d+):(\d+)'
    Assert-ClaudeConsole $Run.Session $pattern 'foreground child was working before the windows closed'
    $initial = [regex]::Matches((Get-WorkflowConsole $Run.Session), $pattern)[-1]
    $job = $initial.Groups[1].Value
    if (-not $initial -or [Math]::Abs([long]$initial.Groups[3].Value - [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()) -gt 2) {
        throw 'The foreground heartbeat and Windows clock did not agree.'
    }
    if ((Request-TestTerminal $Endpoint).admission -cne 'busy') { throw 'A second terminal was admitted.' }
    Close-TestTerminalWindow $Run.Session
    $Run.Session = $null
    Assert-Panel $Run.Panel 'terminal ran in the background after its window closed' @{ TerminalValue = '终端会话在后台运行' }
    Close-Panel $Run.Panel
    $Run.Panel = $null
    $closedAt = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    Assert-TerminalPeer 'both-windows-closed'
    Start-Sleep -Milliseconds 5400
    $reopenAt = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $Run.Panel = Open-Panel $Descriptor
    Assert-Panel $Run.Panel 'new panel showed the original detached session and verified node' @{
        EnvironmentValue = '运行中'; NetworkValue = '在线'; NodeValue = '节点 1'
        TerminalValue = '终端会话在后台运行'; TerminalAction = '接回终端'
    }
    $Run.Session = Open-TestTerminal $Run.Panel
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $heartbeats = @([regex]::Matches((Get-WorkflowConsole $Run.Session), $pattern) | Where-Object {
            $_.Groups[1].Value -eq $job -and [long]$_.Groups[3].Value -gt ($closedAt + 1) -and
                [long]$_.Groups[3].Value -lt ($reopenAt - 1)
        })
        if ($heartbeats.Count -ge 2) { break }
        Start-Sleep -Milliseconds 80
    } while ($clock.Elapsed.TotalSeconds -lt 8 -and -not $Run.Session.Native.HasExited)
    if ($heartbeats.Count -lt 2) { throw 'PTY replay did not prove work during the two-window closure.' }
    "PASS replay contained $($heartbeats.Count) heartbeats from the original task while both windows were closed"
    $null = Call-Console $Run.Session @{ action = 'type'; text = [string][char]3 }
    Send-Line $Run.Session @'
result=$?; printf 'P312_%s=%s\n' INTERRUPT "$result"; printf 'P312_%s=%s:%s:%s\n' RECONNECTED "$$" "$(cut -d ' ' -f 22 /proc/$$/stat)" "$(readlink /proc/$$/ns/pid)"
'@
    Assert-ClaudeConsole $Run.Session 'P312_INTERRUPT=130' 'Ctrl+C reached the original foreground child'
    Assert-ClaudeConsole $Run.Session ('P312_RECONNECTED=' + [regex]::Escape($shell)) 'reattachment reached the same shell PID, start tick and namespace'
}

function Confirm-WorkflowWindowsGrants($Run, $Endpoint) {
    $view = Open-Projects $Run.Panel
    Set-ProjectField $view WindowsPath $fixtureRoot
    Invoke-PanelAction $view AddDirectory
    Assert-Panel $view 'the project ancestor could not expand a valid grant' @{
        ProjectNotice = '宿主拒绝该项目或授权。请核对目录范围、当前权限及是否已有相同项目。'
    }
    Set-ProjectField $view WindowsPath $extraFolder
    Set-AccessMode $view '只读'
    Invoke-PanelAction $view AddDirectory
    Assert-Panel $view 'explicitly granted an additional directory as read-only' @{ ProjectNotice = '已单独授权附加目录。' }
    $grant = (Read-ProjectView $Endpoint).directories | Where-Object { -not $_.primary -and $_.active -and $_.verified }
    if (-not $grant -or $grant.access -cne 'readOnly' -or $grant.windowsPath -cne $extraFolder -or
        $grant.linuxPath -cnotmatch '^/share/files/[a-z0-9-]+$') { throw 'The additional grant scope or access mode differed.' }
    Close-Projects $view
    $verify = @'
exec 7< @EXTRA@/extra.txt; printf "P312_%s=%s\n" EXTRA "$(cat @EXTRA@/extra.txt)"; if ! (printf bad > @EXTRA@/extra.txt) 2>/dev/null && test ! -e /share/files/outside/protected.txt; then printf 'P312_%s=denied\n' EXTRA_WRITE; fi
'@
    Send-Line $Run.Session $verify.Replace('@EXTRA@', $grant.linuxPath)
    Assert-ClaudeConsole $Run.Session 'P312_EXTRA=extra-retained' 'read-only additional grant provided a positive read'
    Assert-ClaudeConsole $Run.Session 'P312_EXTRA_WRITE=denied' 'the additional grant refused writes and the ungranted sibling was absent'

    $view = Open-Projects $Run.Panel
    Select-FolderRow $view $extraFolder
    Invoke-PanelAction $view RevokeDirectory
    Assert-Panel $view 'revoked the additional directory while live' @{ ProjectNotice = '已撤销附加目录的访问权限。' }
    Close-Projects $view
    $verify = @'
if ! cat <&7 >/dev/null 2>&1 && ! cat @EXTRA@/extra.txt >/dev/null 2>&1 && test ! -e @EXTRA@; then printf 'P312_%s=denied:denied:gone\n' REVOKED; fi; exec 7<&-
'@
    Send-Line $Run.Session $verify.Replace('@EXTRA@', $grant.linuxPath)
    Assert-ClaudeConsole $Run.Session 'P312_REVOKED=denied:denied:gone' 'revocation denied the existing handle, a new open and the mapped name'
    $Run.Grant = $grant
}

function Assert-WorkflowDiagnostic($Endpoint) {
    $pipe = New-TestPipe $Endpoint.pipeName
    try {
        $pipe.ReadMode = [IO.Pipes.PipeTransmissionMode]::Message
        $request = @{ operation = 'workbench-diagnostics'; instanceId = $Endpoint.instanceId } | ConvertTo-Json -Compress
        $bytes = [Text.Encoding]::UTF8.GetBytes($request)
        $pipe.Write($bytes, 0, $bytes.Length)
        $data = [byte[]]::new(32768)
        $used = 0
        do {
            $count = $pipe.ReadAsync($data, $used, $data.Length - $used).WaitAsync($timeout).GetAwaiter().GetResult()
            if ($count -eq 0) { throw 'The diagnostic pipe ended early.' }
            $used += $count
        } until ($pipe.IsMessageComplete -or $used -eq $data.Length)
        $raw = [Text.Encoding]::UTF8.GetString($data, 0, $used)
        if ($raw -match $credentialPattern) { throw 'The diagnostic report exposed a fixture credential.' }
        $response = $raw | ConvertFrom-Json
        $report = $response.report
        if (-not $pipe.IsMessageComplete -or $response.instanceId -cne $Endpoint.instanceId -or
            $report.state.environment -cne 'stopped' -or $report.state.network -cne 'offline' -or
            @($report.events | Where-Object { $_.kind -ceq 'egressFault' -and $_.issue -ceq 'dnsUnavailable' }).Count -ne 2 -or
            @($report.events | Where-Object { $_.proxy.result -ceq 'applyFailed' -and $_.issue -ceq 'dnsUnavailable' }).Count -ne 1) {
            throw 'The trusted diagnostic report did not retain the outage and failed manual application after stop.'
        }
        'PASS redacted trusted diagnostics retained the live DNS failure and unsuccessful manual verification after stop'
    }
    finally { $pipe.Dispose() }
}
