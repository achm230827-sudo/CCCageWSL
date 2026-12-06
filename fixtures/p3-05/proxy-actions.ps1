function Find-ProxyControl($Panel, [string]$Id) {
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($Panel.MainWindowHandle)
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    $item = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
    if (-not $item) { throw "The workbench did not render $Id." }
    $item
}

function Set-TestSubscription($Panel, [string]$Url) {
    $field = Find-ProxyControl $Panel SubscriptionAddress
    if (-not $field.Current.IsPassword -or -not $field.Current.IsEnabled) { throw 'The address control is not protected and ready.' }
    $value = $field.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $value.SetValue($Url)
    $revealed = $null
    try { $revealed = $value.Current.Value }
    catch [System.InvalidOperationException] {}
    if ($revealed) { throw 'The address field revealed its text to automation.' }
}

function Set-ProxyChoice($Panel, [string[]]$Expected, [string]$Select) {
    $choice = Find-ProxyControl $Panel ProxyChoices
    $expansion = $choice.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expansion.Expand()
    try {
        $condition = [System.Windows.Automation.PropertyCondition]::new(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
        for ($attempt = 0; $attempt -lt 18; $attempt++) {
            $items = $choice.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)
            if ($items.Count -eq $Expected.Count -and $items[0].Current.Name) { break }
            Start-Sleep -Milliseconds 65
        }
        $labels = @(foreach ($item in $items) { $item.Current.Name })
        if (($labels -join '|') -match $credentialPattern) { throw 'The proxy picker exposed a credential.' }
        if (($labels -join '|') -cne ($Expected -join '|')) { throw "Unexpected picker labels ($($labels.Count)): $($labels -join ' | ')." }
        if ($Select) {
            foreach ($item in $items) {
                if ($item.Current.Name -ceq $Select) {
                    $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
                }
            }
        }
    }
    finally { $expansion.Collapse() }
}
