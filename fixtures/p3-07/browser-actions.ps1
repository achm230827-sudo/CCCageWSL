function Open-Browser($Panel) {
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $parent = [System.Windows.Automation.AutomationElement]::FromHandle($Panel.MainWindowHandle)
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, 'CCCageWSL 隔离浏览器')
    Invoke-PanelAction $Panel BrowserAction
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $window = $parent.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
        if (-not $window) {
            $window = $root.FindAll([System.Windows.Automation.TreeScope]::Children, $condition) |
                Where-Object { $_.Current.ProcessId -eq $Panel.Id } | Select-Object -First 1
        }
        if ($window) {
            $view = [pscustomobject]@{ Root = $window; MainWindowHandle = [IntPtr]$window.Current.NativeWindowHandle; HasExited = $false }
            $status = [System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'BrowserStatus')
            do {
                $text = $view.Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $status).Current.Name
                if ($text -ceq '已连接到私有显示 · Linux Firefox') {
                    Write-Host 'PASS private display reported connected'
                    return $view
                }
                if ($text -clike '隔离浏览器未能*') { throw $text }
                Start-Sleep -Milliseconds 85
            } while ($clock.Elapsed.TotalSeconds -lt 40)
            throw "Display did not verify. $text"
        }
        Start-Sleep -Milliseconds 80
    } while ($clock.Elapsed.TotalSeconds -lt 8 -and -not $Panel.HasExited)
    throw 'The browser viewing window did not open.'
}

function Find-BrowserControl($Panel, [string]$Id) {
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($Panel.MainWindowHandle)
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Set-BrowserUri($View, [string]$Uri) {
    [BrowserViewerInput]::Activate($View.MainWindowHandle)
    (Find-BrowserControl $View BrowserScreen).SetFocus()
    [BrowserViewerInput]::Activate($View.MainWindowHandle)
    Start-Sleep -Milliseconds 100
    [BrowserViewerInput]::Navigate($View.MainWindowHandle, $Uri)
}

function Assert-BrowserPixels($View, [string]$File, [string]$Color, [string]$Label) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        Save-Panel $View $File
        $frame = [Drawing.Bitmap]::new((Join-Path $CaptureDirectory $File))
        try {
            $pixel = $frame.GetPixel([int]($frame.Width * 0.75), [int]($frame.Height * 0.7))
            $actual = '{0:x2}{1:x2}{2:x2}' -f $pixel.R, $pixel.G, $pixel.B
        }
        finally { $frame.Dispose() }
        if ($actual -ceq $Color) { "PASS $Label"; return }
        Start-Sleep -Milliseconds 160
    } while ($clock.Elapsed.TotalSeconds -lt 15)
    throw "The actual $Label framebuffer color was $actual."
}

function Assert-BrowserScopeRetired($Manager) {
    $clean = $false
    do {
        $line = Read-ServiceLine $Manager
        if ($line -cmatch '^P307_') { Write-Host $line }
        if ($line -ceq 'P307_BROWSER_EXIT graceful=1') { $clean = $true }
    } until ($line -ceq 'P307_SCOPE_EMPTY')
    if (-not $clean) { throw 'Firefox did not close gracefully before its scope was retired.' }
}
