function New-TestPipe([string]$Name) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $Name, [IO.Pipes.PipeAccessRights]::ReadWrite,
        [IO.Pipes.PipeOptions]::Asynchronous, [Security.Principal.TokenImpersonationLevel]::Identification,
        [IO.HandleInheritability]::None)
    $pipe.Connect(2200)
    $pipe
}

function Request-TestTerminal($Endpoint) {
    $pipe = New-TestPipe $Endpoint.pipeName
    try {
        $pipe.ReadMode = [IO.Pipes.PipeTransmissionMode]::Message
        $raw = @{ operation = 'workbench-terminal'; instanceId = $Endpoint.instanceId } | ConvertTo-Json -Compress
        $request = [Text.Encoding]::UTF8.GetBytes($raw)
        $pipe.Write($request, 0, $request.Length)
        $buffer = [byte[]]::new(2048)
        $size = $pipe.ReadAsync($buffer, 0, $buffer.Length).WaitAsync($timeout).GetAwaiter().GetResult()
        $reply = [Text.Encoding]::UTF8.GetString($buffer, 0, $size) | ConvertFrom-Json
        if (-not $pipe.IsMessageComplete -or $reply.instanceId -cne $Endpoint.instanceId) {
            throw 'Terminal admission response did not match its host.'
        }
        $reply
    }
    finally { $pipe.Dispose() }
}

function Call-Console($Session, [Collections.IDictionary]$Request) {
    $Session.Driver.StandardInput.WriteLine(($Request | ConvertTo-Json -Compress))
    (Read-ServiceLine $Session.Driver | ConvertFrom-Json).value
}

function Send-Line($Session, [string]$Line) {
    $null = Call-Console $Session @{ action = 'type'; text = ($Line + [char]13) }
}

function Assert-ConsoleText($Session, [string]$Pattern, [string]$Label) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $observed = Call-Console $Session @{ action = 'text' }
        if ($observed -cmatch $Pattern) {
            Write-Output "PASS $Label"
            return
        }
        Start-Sleep -Milliseconds 70
    } while ($clock.Elapsed -lt $timeout -and -not $Session.Native.HasExited)
    throw "Native console did not show $Label. $($observed.Trim())"
}

function Open-TestTerminal($Panel) {
    Invoke-PanelAction $Panel TerminalAction
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $matches = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($Panel.Id) AND Name='CCCageWSL.Terminal.exe'")
        if ($matches.Count -gt 1) { throw 'Multiple native clients were launched from one panel.' }
        if ($matches.Count -eq 1) {
            $expected = Join-Path ([IO.Path]::GetDirectoryName($panelPath)) 'CCCageWSL.Terminal.exe'
            if ($matches[0].ExecutablePath -ine $expected) { throw 'The panel launched an unexpected executable.' }
            $native = [Diagnostics.Process]::GetProcessById($matches[0].ProcessId)
            $null = $native.SafeHandle
            $owned.Add($native)
            $nativeClients.Add($native)
            $driverPath = Join-Path $repository 'fixtures/p3-04/console-driver.ps1'
            $driver = Start-AcceptanceProcess $pwshPath @('-NoProfile', '-NonInteractive', '-File', $driverPath, '-Target', $native.Id) -Service
            if ((Read-ServiceLine $driver) -cne 'READY') { throw 'The driver did not attach to the native console.' }
            $session = [pscustomobject]@{ Native = $native; Driver = $driver }
            if ((Call-Console $session @{ action = 'window' }) -eq 0) { throw 'No native terminal window was attached.' }
            return $session
        }
        Start-Sleep -Milliseconds 65
    } while ($clock.Elapsed -lt $timeout)
    throw 'No dedicated native terminal client appeared.'
}

function Close-Driver($Session) {
    if (-not $Session.Driver.HasExited) {
        $Session.Driver.StandardInput.WriteLine('{"action":"quit"}')
        if (-not $Session.Driver.WaitForExit(4000)) { throw 'The test console driver did not detach.' }
    }
}

function Close-TestTerminalWindow($Session) {
    if ((Call-Console $Session @{ action = 'title' }) -cne 'CCCageWSL 受管终端') {
        throw 'The attached console was not the product terminal.'
    }
    if ((Call-Console $Session @{ action = 'windowClass' }) -ceq 'ConsoleWindowClass') {
        if (-not ('TerminalConsoleDriver' -as [type])) {
            Add-Type -Path (Join-Path $repository 'fixtures/p3-04/ConsoleDriver.cs')
        }
        $window = [IntPtr][long](Call-Console $Session @{ action = 'window' })
        Close-Driver $Session
        [TerminalConsoleDriver]::CloseLegacyWindow($window)
        $surface = 'classic Windows console'
    }
    else {
        $title = "CCCageWSL acceptance $([Guid]::NewGuid().ToString('N'))"
        $null = Call-Console $Session @{ action = 'retitle'; title = $title }
        Close-Driver $Session
        Close-TestTerminalTab $title
        $surface = 'Windows Terminal tab'
    }
    if (-not $Session.Native.WaitForExit(8000)) { throw 'The test terminal window did not close.' }
    "PASS closed the owned $surface"
}

function Close-TestTerminalTab([string]$Title) {
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $exact = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, $Title)
    $hostClass = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ClassNameProperty, 'CASCADIA_HOSTING_WINDOW_CLASS')
    $scope = [System.Windows.Automation.TreeScope]::Descendants
    $controls = [System.Windows.Automation.Condition]::TrueCondition
    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $windows = $root.FindAll([System.Windows.Automation.TreeScope]::Children, $hostClass)
        foreach ($window in $windows) {
            $tab = $window.FindFirst($scope, $exact)
            while ($tab -and $tab.Current.ControlType -ne [System.Windows.Automation.ControlType]::TabItem) {
                $tab = $walker.GetParent($tab)
            }
            if (-not $tab) { continue }
            $buttons = @($tab.FindAll($scope, $controls) | Where-Object {
                $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button -and
                    ($_.Current.AutomationId -ceq 'CloseButton' -or $_.Current.Name -in 'Close tab','Close this tab','关闭选项卡','关闭此选项卡')
            })
            if ($buttons.Count -eq 1) {
                $buttons[0].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                return
            }
        }
        Start-Sleep -Milliseconds 100
    } while ($clock.Elapsed.TotalSeconds -lt 5)
    throw "The owned console tab could not be closed through UI Automation (terminal windows=$($windows.Count))."
}
