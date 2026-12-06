. (Join-Path $repository 'fixtures/p3-04/console-actions.ps1')
. (Join-Path $repository 'fixtures/p3-04/peer-actions.ps1')
. (Join-Path $repository 'fixtures/p3-06/project-actions.ps1')
. (Join-Path $repository 'fixtures/p3-07/browser-actions.ps1')
. (Join-Path $repository 'fixtures/p3-08/claude-actions.ps1')

function Request-ReviewBrowser($Endpoint) {
    $pipe = New-TestPipe $Endpoint.pipeName
    try {
        $pipe.ReadMode = [IO.Pipes.PipeTransmissionMode]::Message
        $request = @{ operation = 'workbench-browser'; instanceId = $Endpoint.instanceId } | ConvertTo-Json -Compress
        $bytes = [Text.Encoding]::UTF8.GetBytes($request)
        $pipe.Write($bytes, 0, $bytes.Length)
        $buffer = [byte[]]::new(2048)
        $length = $pipe.ReadAsync($buffer, 0, $buffer.Length).WaitAsync($timeout).GetAwaiter().GetResult()
        $reply = [Text.Encoding]::UTF8.GetString($buffer, 0, $length) | ConvertFrom-Json
        if (-not $pipe.IsMessageComplete -or $reply.instanceId -cne $Endpoint.instanceId -or
            $reply.admission -cnotin 'accepted','busy','unavailable') {
            throw 'The trusted browser reply did not match the instance.'
        }
        if ($reply.admission -ceq 'accepted') {
            if ($reply.pipeName -cnotmatch '^cccagewsl-browser-[0-9a-f]{32}$' -or [guid]$reply.ticket -eq [guid]::Empty) {
                throw 'The browser admission lacked a scoped pipe or ticket.'
            }
        }
        elseif ($reply.pipeName -or [guid]$reply.ticket -ne [guid]::Empty) {
            throw 'A denied browser admission carried attachment details.'
        }
        $reply
    }
    finally { $pipe.Dispose() }
}

function Wait-ReviewBrowserOffer($Endpoint) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $offer = Request-ReviewBrowser $Endpoint
        if ($offer.admission -ceq 'accepted') { return $offer }
        if ($offer.admission -cne 'busy') { throw 'The running environment stopped admitting a browser view.' }
        Start-Sleep -Milliseconds 75
    } while ($clock.Elapsed.TotalSeconds -lt 8)
    throw 'A refused viewer did not release its admission.'
}

function Assert-ReviewBrowserTicketDenied($Offer, [guid]$Ticket) {
    $pipe = New-TestPipe $Offer.pipeName
    try {
        $hello = $Ticket.ToByteArray()
        $pipe.Write($hello, 0, $hello.Length)
        $byte = [byte[]]::new(1)
        if ($pipe.ReadAsync($byte, 0, 1).WaitAsync($timeout).GetAwaiter().GetResult() -ne 0) {
            throw 'A refused browser ticket received display bytes.'
        }
    }
    finally { $pipe.Dispose() }
}

function Assert-ReviewBrowserPipeRetired([string]$Name) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $Name, [IO.Pipes.PipeAccessRights]::ReadWrite,
        [IO.Pipes.PipeOptions]::Asynchronous, [Security.Principal.TokenImpersonationLevel]::Identification,
        [IO.HandleInheritability]::None)
    try {
        try { $pipe.Connect(500) }
        catch [TimeoutException] { return }
        throw 'A retired browser viewer pipe still admitted connections.'
    }
    finally { $pipe.Dispose() }
}

function Assert-ReviewOpenerBoundary($Session, $Manager) {
    $commands = @'
p313_value=abcdefghijklmnopqrstuvwxyz0123456789
p313_query="&s""tate=$p313_value&code_challenge=$p313_value&code_challenge_method=S256&response_type=code"
p313_route=https://claude.com/oauth/authorize
/bin/cccage-claude-open file:///tmp/p313-preview.html >/dev/null 2>&1; printf "P313_%s=%s\n" FILE "$?"
/bin/cccage-claude-open https://login.invalid/oauth/authorize >/dev/null 2>&1; printf "P313_%s=%s\n" ORIGIN "$?"
/bin/cccage-claude-open "$p313_route?redirect_uri=http://project.invalid:23456/callback$p313_query" >/dev/null 2>&1; printf "P313_%s=%s\n" REMOTE_CALLBACK "$?"
/bin/cccage-claude-open "$p313_route?redirect_uri=http://127.0.0.1:1080/callback$p313_query" >/dev/null 2>&1; printf "P313_%s=%s\n" RESERVED_CALLBACK "$?"
'@
    foreach ($command in $commands -split '\r?\n') { Send-Line $Session $command }
    Assert-ClaudeConsole $Session 'P313_FILE=2' 'authorization opener rejected a local file URL'
    Assert-ClaudeConsole $Session 'P313_ORIGIN=2' 'authorization opener rejected an unapproved authority'
    Assert-ClaudeConsole $Session 'P313_REMOTE_CALLBACK=2' 'authorization opener rejected a non-loopback callback'
    Assert-ClaudeConsole $Session 'P313_RESERVED_CALLBACK=2' 'authorization opener rejected the reserved proxy port as a callback'
    $Manager.StandardInput.WriteLine('claude-offline')
    $attestations = 0
    do {
        $line = Read-ServiceLine $Manager
        if ($line -match $credentialPattern -or $line -ceq 'P308_BROWSER_HANDOFF') {
            throw 'A rejected authorization reached the browser or exposed test data.'
        }
        if ($line -cmatch '^P307_ATTESTED ') {
            $attestations++
            Write-Output $line
        }
    } until ($line -ceq 'CHECK claude-offline')
    if ($attestations -ne 1) { throw 'The single admitted viewer was not the only attested browser.' }
    'PASS the rejected URLs caused no browser handoff and no upstream DNS or business request'
}

$timeout = [TimeSpan]::FromSeconds(36)
$pwshPath = (Get-Command pwsh.exe -CommandType Application).Source
$nativeClients = [Collections.Generic.List[Diagnostics.Process]]::new()
$receipt = Join-Path $repository '.runtime/P1-03/active-run.json'
$peerReceipt = Join-Path $repository '.runtime/P1-05/control/control-run.json'
$selection = Join-Path $repository '.runtime/P1-03/workbench-projects/selection.json'
$testAssembly = Join-Path $repository 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
if ((Test-Path -LiteralPath $receipt) -or (Test-Path -LiteralPath $peerReceipt)) {
    throw 'The authorized product and comparison fixtures must be stopped.'
}
$null = & $Dotnet $hostPath test-wsl verify
$null = & $Dotnet $hostPath test-control-wsl verify
$baselineSelection = if (Test-Path -LiteralPath $selection) { [IO.File]::ReadAllBytes($selection) }
$projectId = "p313-$([guid]::NewGuid().ToString('N').Substring(0,12))"
$startedPeer = $false
$manager = $null
$panel = $null
$completed = $false
try {
    $null = & $Dotnet $hostPath test-control-wsl start
    $startedPeer = $true
    Assert-TerminalPeer 'before-start'
    $manager = Start-AcceptanceProcess $Dotnet @($testAssembly, 'serve-workbench-claude') -Service -CaptureError
    $errors = $manager.StandardError.ReadToEndAsync()
    $endpoint = Read-Endpoint $manager
    $panel = Open-Panel @($endpoint.pipeName, $endpoint.instanceId, "$($endpoint.processId)")
    Assert-Panel $panel 'trusted stopped state before browser admission' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }
    if ((Request-ReviewBrowser $endpoint).admission -cne 'unavailable') { throw 'A stopped product admitted a browser.' }
    'PASS a stopped product issued neither a browser pipe nor a ticket'
    $projectDialog = Open-Projects $panel
    Set-ProjectField $projectDialog LinuxId $projectId
    Invoke-PanelAction $projectDialog CreateLinux
    Assert-Panel $projectDialog 'selected a dedicated synthetic project' @{
        SelectedProject = "当前项目  Linux · $projectId · /project"
    }
    Close-Projects $projectDialog
    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'valid running generation remained offline' @{ EnvironmentValue = '运行中'; NetworkValue = '离线' }

    $first = Wait-ReviewBrowserOffer $endpoint
    if ((Request-ReviewBrowser $endpoint).admission -cne 'busy') { throw 'A second pending viewer was admitted.' }
    Assert-ReviewBrowserTicketDenied $first ([guid]::Empty)
    Assert-ReviewBrowserPipeRetired $first.pipeName
    'PASS pending admission was exclusive and a wrong ticket received no display bytes'

    $second = Wait-ReviewBrowserOffer $endpoint
    if ($second.ticket -ceq $first.ticket -or $second.pipeName -ceq $first.pipeName) {
        throw 'The replacement browser offer reused an attachment.'
    }
    Assert-ReviewBrowserTicketDenied $second ([guid]$first.ticket)
    Assert-ReviewBrowserPipeRetired $second.pipeName
    'PASS a fresh browser pipe refused the old ticket and the rejected pipe was retired'

    $session = Open-TestTerminal $panel
    Assert-ClaudeConsole $session 'cccage\$ ' 'native terminal was available for the offline opener checks'
    $viewer = Open-Browser $panel
    if ((Request-ReviewBrowser $endpoint).admission -cne 'busy') { throw 'A second live viewer was admitted.' }
    'PASS the actual WPF viewer received the verified private display and remained exclusive'
    Assert-ReviewOpenerBoundary $session $manager
    Assert-ClaudePanelRedaction $panel
    Assert-TerminalPeer 'display-and-auth-refusals'
    Invoke-PanelAction $panel StopAction
    Assert-Panel $panel 'trusted stop left the environment offline' @{
        EnvironmentValue = '停止'; NetworkValue = '离线'; TerminalValue = '终端未运行'
    }
    if ((Test-Path -LiteralPath $receipt) -or -not $session.Native.WaitForExit(12000) -or $session.Native.ExitCode -ne 256) {
        throw 'The stop did not close the product terminal and retire its generation.'
    }
    Close-Driver $session
    Assert-BrowserScopeRetired $manager
    if ((Request-ReviewBrowser $endpoint).admission -cne 'unavailable') { throw 'A retired generation admitted a browser.' }
    'PASS targeted stop closed Firefox, reaped the private display and refused a new viewer'
    Assert-TerminalPeer 'after-stop'
    Close-Panel $panel
    $completed = $true
}
finally {
    try {
        if ($panel -and -not $panel.HasExited) { $null = $panel.CloseMainWindow() }
        if ($manager) {
            $remaining = $null
            try { $remaining = $manager.StandardOutput.ReadToEndAsync() }
            catch { if ($completed) { throw } }
            if (-not $manager.HasExited) {
                try { $manager.StandardInput.WriteLine('quit') }
                catch [IO.IOException] { if (-not $manager.HasExited) { throw } }
                if (-not $manager.WaitForExit(24000)) { $manager.Kill(); $null = $manager.WaitForExit(5000) }
            }
            if ($completed) {
                $output = $remaining.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
                $diagnostics = $errors.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
                if (($output + $diagnostics) -match $credentialPattern -or $manager.ExitCode -ne 0) {
                    throw 'The fixture output or manager exit was unexpected.'
                }
                'PASS host output passed the synthetic credential scan'
            }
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
                if ($saved.LinuxId -ceq $projectId) {
                    if ($baselineSelection) { [IO.File]::WriteAllBytes($selection, $baselineSelection) }
                    else { Remove-Item -LiteralPath $selection }
                }
            }
        }
    }
}
