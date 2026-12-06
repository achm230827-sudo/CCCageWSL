function Find-Control($View, [string]$Id) {
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    $item = $View.Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
    if (-not $item) { throw "Project control $Id is unavailable." }
    $item
}

function Open-Projects($Panel) {
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, 'CCCageWSL 项目')
    $ownerWindow = [System.Windows.Automation.AutomationElement]::FromHandle($panel.MainWindowHandle)
    Invoke-PanelAction $panel ProjectAction
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $description = '<none>'
    do {
        $view = @($root.FindAll([System.Windows.Automation.TreeScope]::Children, $condition) |
            Where-Object { $_.Current.ProcessId -eq $panel.Id })
        if ($view.Count -eq 0) {
            $ownedWindow = $ownerWindow.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
            if ($ownedWindow) { $view = @($ownedWindow) }
        }
        if ($view.Count -eq 1) {
            $dialog = [pscustomobject]@{ Root = $view[0]; MainWindowHandle = [IntPtr]$view[0].Current.NativeWindowHandle; HasExited = $false }
            $description = (Find-Control $dialog SelectedProject).Current.Name
            if ($description -cmatch '^当前项目') { return $dialog }
        }
        Start-Sleep -Milliseconds 65
    } while ($clock.Elapsed -lt $timeout -and -not $panel.HasExited)
    throw "The trusted project dialog did not open (project=$description, panel exited=$($panel.HasExited))."
}

function Close-Projects($View) {
    $View.Root.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
}

function Set-ProjectField($View, [string]$Id, [string]$Value) {
    (Find-Control $View $Id).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($Value)
}

function Set-AccessMode($View, [string]$Mode) {
    $choice = Find-Control $View AccessMode
    $expand = $choice.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    try {
        $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $Mode)
        for ($attempt = 0; $attempt -lt 20; $attempt++) {
            $item = $choice.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
            if ($item) {
                $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
                return
            }
            Start-Sleep -Milliseconds 70
        }
        throw 'The directory access mode was not selectable.'
    }
    finally { $expand.Collapse() }
}

function Select-FolderRow($View, [string]$Path) {
    $table = Find-Control $View ProjectDirectories
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::DataItem)
    foreach ($row in $table.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)) {
        $folder = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $Path)
        if ($row.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $folder)) {
            $row.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
            return
        }
    }
    throw 'The added directory was not selectable in the authorization table.'
}

function Read-ProjectView($Endpoint) {
    $pipe = New-TestPipe $Endpoint.pipeName
    try {
        $pipe.ReadMode = [IO.Pipes.PipeTransmissionMode]::Message
        $request = @{ operation = 'workbench-project-status'; instanceId = $Endpoint.instanceId } | ConvertTo-Json -Compress
        $payload = [Text.Encoding]::UTF8.GetBytes($request)
        $pipe.Write($payload, 0, $payload.Length)
        $bytes = [byte[]]::new(16384)
        $length = $pipe.ReadAsync($bytes, 0, $bytes.Length).WaitAsync($timeout).GetAwaiter().GetResult()
        $reply = [Text.Encoding]::UTF8.GetString($bytes, 0, $length) | ConvertFrom-Json
        if (-not $pipe.IsMessageComplete -or $reply.instanceId -cne $Endpoint.instanceId -or -not $reply.status.available) {
            throw 'The trusted project view was not available.'
        }
        $reply.status
    }
    finally { $pipe.Dispose() }
}
