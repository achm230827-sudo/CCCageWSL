$credentialPattern = 'fixture-p30[58]-(?:url|peer-[ab]|code|credential)-(?:secret|canary)|[?&](?:state|code|token)='

function Invoke-ClaudeFixture([string]$Command, [switch]$RequireHandoff) {
    $manager.StandardInput.WriteLine($Command)
    $handedOff = $false
    do {
        $reply = Read-ServiceLine $manager
        if ($reply -match $credentialPattern) { throw 'A synthetic credential appeared in management output.' }
        if ($reply -ceq 'P308_BROWSER_HANDOFF') { $handedOff = $true }
        if ($reply -cmatch '^P30[78]_') { Write-Host $reply }
    } until ($reply -ceq "CHECK $Command")
    if ($RequireHandoff -and -not $handedOff) { throw 'The official CLI did not open its loopback authorization in the isolated browser.' }
}

function Assert-ClaudeConsole($Session, [string]$Pattern, [string]$Label) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $observed = Call-Console $Session @{ action = 'text' }
        if ($observed -match $credentialPattern) { throw 'A synthetic credential appeared in terminal output.' }
        if ($observed -cmatch $Pattern) { Write-Output "PASS $Label"; return }
        Start-Sleep -Milliseconds 80
    } while ($clock.Elapsed -lt $timeout -and -not $Session.Native.HasExited)
    $phase = ([regex]::Matches($observed, 'P308_[A-Z_]+(?:=[0-9]+)?').Value | Select-Object -Last 6) -join ' '
    throw "The managed console did not report $Label (phase $phase)."
}

function Assert-ClaudePanelRedaction($Panel) {
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($Panel.MainWindowHandle)
    $elements = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($element in $elements) {
        if (($element.Current.Name + ' ' + $element.Current.HelpText) -match $credentialPattern) {
            throw 'The workbench exposed a synthetic credential.'
        }
    }
}
