#Requires -Version 7.4

param([string]$Dotnet = 'dotnet', [string]$CaptureDirectory, [switch]$Lifecycle, [switch]$Terminal, [switch]$Proxy, [switch]$Projects,
    [switch]$Browser, [switch]$Claude, [switch]$Background, [switch]$Persistence, [switch]$LocalDiagnostics, [switch]$FullWorkflow,
    [switch]$GateBoundaries, [switch]$ProxyXhttp, [string]$BuildArtifacts)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$Dotnet = (Get-Command $Dotnet -CommandType Application).Source
$panelPath = Join-Path $repository 'src/CCCageWSL.Workbench/bin/Release/net10.0-windows/CCCageWSL.Workbench.exe'
$hostPath = Join-Path $repository 'src/CCCageWSL.Host/bin/Release/net10.0/CCCageWSL.Host.dll'
$fixturePath = Join-Path $repository 'tests/CCCageWSL.Host.Management.Tests/bin/Release/net10.0/CCCageWSL.Host.Management.Tests.dll'
$proxyTestPath = Join-Path $repository 'tests/CCCageWSL.Host.ProxyConfig.Tests/bin/Release/net10.0/CCCageWSL.Host.ProxyConfig.Tests.dll'
if ($BuildArtifacts) {
    $buildBin = Join-Path (Resolve-Path -LiteralPath $BuildArtifacts).Path 'bin'
    $panelPath = Join-Path $buildBin 'CCCageWSL.Workbench/release/CCCageWSL.Workbench.exe'
    $hostPath = Join-Path $buildBin 'CCCageWSL.Host/release/CCCageWSL.Host.dll'
    $fixturePath = Join-Path $buildBin 'CCCageWSL.Host.Management.Tests/release/CCCageWSL.Host.Management.Tests.dll'
    $proxyTestPath = Join-Path $buildBin 'CCCageWSL.Host.ProxyConfig.Tests/release/CCCageWSL.Host.ProxyConfig.Tests.dll'
}
foreach ($artifact in $panelPath, $hostPath, $fixturePath) {
    if (-not (Test-Path -LiteralPath $artifact -PathType Leaf)) {
        throw 'Build CCCageWSL.slnx in Release before running the workbench acceptance.'
    }
}
if (-not [Environment]::UserInteractive) {
    throw 'Run the workbench acceptance in an interactive Windows session.'
}

$desktopRuntime = & $Dotnet --list-runtimes | ForEach-Object {
    if ($_ -match '^Microsoft\.WindowsDesktop\.App (10\.0\.\d+) \[(.+)\]$') {
        [pscustomobject]@{ Version = [version]$Matches[1]; Path = (Join-Path $Matches[2] $Matches[1]) }
    }
} | Sort-Object Version -Descending | Select-Object -First 1
if (-not $desktopRuntime) {
    throw 'The .NET 10 Desktop Runtime is unavailable.'
}
Add-Type -Path (Join-Path $desktopRuntime.Path 'UIAutomationTypes.dll')
Add-Type -Path (Join-Path $desktopRuntime.Path 'UIAutomationClient.dll')

if (-not $CaptureDirectory) {
    if ($FullWorkflow) { $CaptureDirectory = Join-Path $repository '.artifacts/P3-12' }
    elseif ($LocalDiagnostics) { $CaptureDirectory = Join-Path $repository '.artifacts/P3-11' }
    elseif ($Persistence) { $CaptureDirectory = Join-Path $repository '.artifacts/P3-10' }
    elseif ($Browser) { $CaptureDirectory = Join-Path $repository '.artifacts/P3-07' }
}
if ($CaptureDirectory) {
    $CaptureDirectory = [IO.Path]::GetFullPath($CaptureDirectory)
    $null = [IO.Directory]::CreateDirectory($CaptureDirectory)
    Add-Type -AssemblyName System.Drawing.Common
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class WorkbenchWindowCapture
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")]
    public static extern bool PrintWindow(IntPtr window, IntPtr target, uint flags);
}
'@
}

$owned = [Collections.Generic.List[Diagnostics.Process]]::new()
$timeout = [TimeSpan]::FromSeconds(8)
. (Join-Path $PSScriptRoot 'WslHostSnapshot.ps1')
$env:WSL_UTF8 = '1'

function Get-ComparisonSnapshot {
    [ordered]@{ Host = (Get-HostSnapshot); Listing = @(Get-WslListing) } | ConvertTo-Json -Depth 8 -Compress
}

function Start-AcceptanceProcess([string]$Executable, [string[]]$Arguments, [switch]$Service, [switch]$CaptureError) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.WorkingDirectory = $repository
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.Environment['DOTNET_ROOT_X64'] = [IO.Path]::GetDirectoryName($Dotnet)
    $start.RedirectStandardOutput = $Service
    $start.RedirectStandardInput = $Service
    $start.RedirectStandardError = $CaptureError
    if ($Service) {
        $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
        $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    }
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    $owned.Add($process)
    $process
}

function Read-ServiceLine($Process) {
    $line = $Process.StandardOutput.ReadLineAsync().WaitAsync($timeout).GetAwaiter().GetResult()
    if ($null -eq $line) { throw 'The management process closed its output unexpectedly.' }
    $line
}

function Read-Endpoint($Process) {
    $endpoint = Read-ServiceLine $Process | ConvertFrom-Json
    if ($endpoint.processId -ne $Process.Id -or -not $endpoint.pipeName -or -not $endpoint.instanceId) {
        throw 'The management process did not publish the expected descriptor.'
    }
    $endpoint
}

function Set-FixturePhase($Process, [string]$Phase) {
    $Process.StandardInput.WriteLine($Phase)
    if ((Read-ServiceLine $Process) -cne "READY $Phase") { throw "Fixture did not enter $Phase." }
}

function Open-Panel([string[]]$Arguments) {
    $process = Start-AcceptanceProcess $panelPath $Arguments
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed -lt $timeout -and -not $process.HasExited) {
        $process.Refresh()
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) {
            return $process
        }
        Start-Sleep -Milliseconds 50
    }
    throw 'The WPF window did not open.'
}

function Assert-Panel($Panel, [string]$Name, [Collections.IDictionary]$Expected, [switch]$RejectOnline) {
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($Panel.MainWindowHandle)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $observed = [ordered]@{}
    do {
        $matches = $true
        foreach ($key in $Expected.Keys) {
            $condition = [System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $key)
            $element = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
            $observed[$key] = if ($element) { $element.Current.Name } else { '<absent>' }
            if ($observed[$key] -cne $Expected[$key]) { $matches = $false }
        }
        if ($RejectOnline -and $observed['NetworkValue'] -ceq '在线') { throw 'The panel reported online while waiting for a guarded lifecycle result.' }
        if ($matches) {
            Write-Output ('PASS {0} {1}' -f $Name, ($observed | ConvertTo-Json -Compress))
            return
        }
        Start-Sleep -Milliseconds 65
    } while ($clock.Elapsed -lt $timeout -and -not $Panel.HasExited)
    throw ('{0} expected {1}, got {2}.' -f $Name, ($Expected | ConvertTo-Json -Compress), ($observed | ConvertTo-Json -Compress))
}

function Save-Panel($Panel, [string]$FileName) {
    if (-not $CaptureDirectory) { return }
    $window = $Panel.MainWindowHandle
    $bounds = [WorkbenchWindowCapture+Rect]::new()
    if (-not [WorkbenchWindowCapture]::GetWindowRect($window, [ref]$bounds)) { throw 'Window bounds unavailable.' }
    $bitmap = [Drawing.Bitmap]::new(($bounds.Right - $bounds.Left), ($bounds.Bottom - $bounds.Top))
    try {
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $dc = $graphics.GetHdc()
            try {
                if (-not [WorkbenchWindowCapture]::PrintWindow($window, $dc, 2)) { throw 'Window capture failed.' }
            }
            finally { $graphics.ReleaseHdc($dc) }
        }
        finally { $graphics.Dispose() }
        $bitmap.Save((Join-Path $CaptureDirectory $FileName), [Drawing.Imaging.ImageFormat]::Png)
    }
    finally { $bitmap.Dispose() }
}

function Close-Panel($Panel) {
    if (-not $Panel.CloseMainWindow() -or -not $Panel.WaitForExit([int]$timeout.TotalMilliseconds) -or $Panel.ExitCode -ne 0) {
        throw 'The panel did not close cleanly.'
    }
}

function Invoke-PanelAction($Panel, [string]$Id) {
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($Panel.MainWindowHandle)
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    $button = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
    if (-not $button -or -not $button.Current.IsEnabled) { throw "Panel action $Id is unavailable." }
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Test-StatusPresentation {
    $standalone = Open-Panel @()
    Assert-Panel $standalone 'unattached startup' ([ordered]@{ HostLink = '宿主未连接'; NetworkValue = '未知' })
    Close-Panel $standalone

    $manager = Start-AcceptanceProcess $Dotnet @($hostPath, 'serve-management') -Service
    $endpoint = Read-Endpoint $manager
    $plain = Open-Panel @($endpoint.pipeName, $endpoint.instanceId, $endpoint.processId)
    Assert-Panel $plain 'production host' ([ordered]@{
        HostLink = '宿主已连接'; EnvironmentValue = '停止'; NetworkValue = '离线'; NodeValue = '未选择'; OperationValue = '待命'
    })
    Save-Panel $plain 'stopped.png'
    Close-Panel $plain
    if ($manager.HasExited) { throw 'Closing the panel stopped the management host.' }
    Write-Output 'PASS panel closes independently'

    $fixture = Start-AcceptanceProcess $Dotnet @($fixturePath, 'serve-workbench-fixture') -Service
    $endpoint = Read-Endpoint $fixture
    Set-FixturePhase $fixture online
    $foreign = Open-Panel @($endpoint.pipeName, $endpoint.instanceId, $manager.Id)
    Assert-Panel $foreign 'different server process' ([ordered]@{ HostLink = '宿主状态不可用'; NetworkValue = '未知' })
    Close-Panel $foreign
    Set-FixturePhase $fixture stopped
    $trial = Open-Panel @($endpoint.pipeName, $endpoint.instanceId, $endpoint.processId)
    Assert-Panel $trial 'stopped' ([ordered]@{ EnvironmentValue = '停止'; NetworkValue = '离线'; OperationValue = '待命' })

    $phases = @(
        @{ Phase = 'starting'; Environment = '启动中'; Network = '离线'; Operation = '启动环境' }
        @{ Phase = 'verifying'; Environment = '运行中'; Network = '验证中'; Operation = '验证出口' }
        @{ Phase = 'online'; Environment = '运行中'; Network = '在线'; Operation = '待命' }
        @{ Phase = 'offline'; Environment = '运行中'; Network = '离线'; Operation = '待命' }
        @{ Phase = 'fault'; Environment = '运行中'; Network = '故障'; Operation = '需要处理' }
        @{ Phase = 'recovering'; Environment = '运行中'; Network = '验证中'; Operation = '验证出口' }
        @{ Phase = 'environment-fault'; Environment = '故障'; Network = '故障'; Operation = '需要处理' }
    )
    foreach ($case in $phases) {
        Set-FixturePhase $fixture $case.Phase
        $expected = [ordered]@{ EnvironmentValue = $case.Environment; NetworkValue = $case.Network; OperationValue = $case.Operation }
        if ($case.Phase -eq 'online') {
            $expected['NodeValue'] = '测试节点 A'
            $expected['NodeProtocol'] = 'Shadowsocks'
        }
        if ($case.Phase -eq 'fault') {
            $expected['NetworkDetail'] = '业务 DNS 不可用。宿主已关闭业务出口。'
        }
        if ($case.Phase -eq 'environment-fault') {
            $expected['NodeValue'] = '未知'
        }
        Assert-Panel $trial $case.Phase $expected
        if ($case.Phase -eq 'verifying') { Save-Panel $trial 'verifying.png' }
        if ($case.Phase -eq 'online') { Save-Panel $trial 'verified-online-fixture.png' }
    }

    Set-FixturePhase $fixture online
    Assert-Panel $trial 'fresh verification' @{ NetworkValue = '在线' }
    Set-FixturePhase $fixture unresponsive
    Assert-Panel $trial 'online snapshot expired' @{ NetworkValue = '未知'; OperationValue = '等待宿主状态' }
    Set-FixturePhase $fixture online
    Assert-Panel $trial 'fresh response after timeout' @{ NetworkValue = '在线' }

    $fixture.Kill()
    if (-not $fixture.WaitForExit([int]$timeout.TotalMilliseconds)) { throw 'The fixture did not exit.' }
    Assert-Panel $trial 'management process exited' ([ordered]@{
        HostLink = '宿主状态不可用'; NetworkValue = '未知'; EnvironmentValue = '未知'; NodeValue = '未知'
    })
    Close-Panel $trial
}

Write-Output "Desktop Runtime $($desktopRuntime.Version)"
$before = Get-ComparisonSnapshot
try {
    if ($GateBoundaries) {
        . (Join-Path $repository 'fixtures/p3-13/workbench-boundaries.ps1')
    }
    elseif ($FullWorkflow) {
        . (Join-Path $repository 'fixtures/p3-12/workbench-full.ps1')
    }
    elseif ($LocalDiagnostics) {
        . (Join-Path $repository 'fixtures/p3-11/workbench-diagnostics.ps1')
    }
    elseif ($Persistence) {
        . (Join-Path $repository 'fixtures/p3-10/workbench-persistence.ps1')
    }
    elseif ($Background) {
        . (Join-Path $repository 'fixtures/p3-09/workbench-background.ps1')
    }
    elseif ($Claude) {
        . (Join-Path $repository 'fixtures/p3-08/workbench-claude.ps1')
    }
    elseif ($Browser) {
        . (Join-Path $repository 'fixtures/p3-07/workbench-browser.ps1')
    }
    elseif ($Projects) {
        . (Join-Path $repository 'fixtures/p3-06/workbench-projects.ps1')
    }
    elseif ($Proxy -or $ProxyXhttp) {
        . (Join-Path $repository 'fixtures/p3-05/workbench-proxy.ps1')
    }
    elseif ($Terminal) {
        . (Join-Path $repository 'fixtures/p3-04/workbench-terminal.ps1')
    }
    elseif ($Lifecycle) {
        . (Join-Path $repository 'fixtures/p3-03/workbench-lifecycle.ps1')
    }
    else {
        Test-StatusPresentation
    }
}
finally {
    foreach ($process in $owned) {
        try {
            if (-not $process.HasExited) {
                $process.Kill()
                if (-not $process.WaitForExit([int]$timeout.TotalMilliseconds)) {
                    throw 'An acceptance process did not exit.'
                }
            }
        }
        finally { $process.Dispose() }
    }
}
$after = Get-ComparisonSnapshot
if ($after -cne $before) { throw 'WSL state or host settings changed during the workbench acceptance.' }
$digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($after)))
Write-Output "PASS unchanged WSL and host snapshot SHA256=$digest"
