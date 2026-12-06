. (Join-Path $repository 'fixtures/p3-04/console-actions.ps1')

. (Join-Path $PSScriptRoot 'project-actions.ps1')

function Assert-ProjectPeer([string]$Label) {
    $lines = @(& $Dotnet $hostPath test-control-wsl sample)
    $net = @($lines -cmatch '^CONTROL_NET net:\[\d+\]$')
    $config = @($lines -cmatch '^CONTROL_CONFIG sha256=[0-9a-f]{64}$')
    if (@($lines -cmatch '^CONTROL tick=\d+ held=1 business=4 dns=4 uid=20001$').Count -ne 1 -or
        $net.Count -ne 1 -or $config.Count -ne 1 -or $lines -cnotcontains 'PRODUCT_HITS 0' -or
        ($script:p306PeerNet -and $net[0] -cne $script:p306PeerNet) -or
        ($script:p306PeerConfig -and $config[0] -cne $script:p306PeerConfig)) {
        throw 'The independent WSL lost network service or changed its configuration.'
    }
    $script:p306PeerNet = $net[0]
    $script:p306PeerConfig = $config[0]
    "PASS independent WSL $Label held=1 TCP/UDP=4 DNS=4 product-hits=0"
}

function Start-ProjectProduct {
    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'project environment started under the verified guard' @{ EnvironmentValue = '运行中'; NetworkValue = '离线' }
}

function Stop-ProjectProduct($Session) {
    Invoke-PanelAction $panel StopAction
    if ($Session) {
        if (-not $Session.Native.WaitForExit(12000) -or $Session.Native.ExitCode -ne 256) {
            throw 'The product stop did not close the attached terminal.'
        }
        Close-Driver $Session
    }
    Assert-Panel $panel 'targeted stop closed only the product environment' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }
    if (Test-Path -LiteralPath $receipt) { throw 'A product receipt remained after the targeted stop.' }
}

$timeout = [TimeSpan]::FromSeconds(24)
$pwshPath = (Get-Command pwsh.exe -CommandType Application).Source
$nativeClients = [Collections.Generic.List[Diagnostics.Process]]::new()
$hostLogs = [Collections.Generic.List[Threading.Tasks.Task[string]]]::new()
$ownedProfiles = [Collections.Generic.List[guid]]::new()
$receipt = Join-Path $repository '.runtime/P1-03/active-run.json'
$peerReceipt = Join-Path $repository '.runtime/P1-05/control/control-run.json'
$selection = Join-Path $repository '.runtime/P1-03/workbench-projects/selection.json'
$baseline = if (Test-Path -LiteralPath $selection) { [IO.File]::ReadAllBytes($selection) }
$script:p306PeerNet = ''
$script:p306PeerConfig = ''
$startedPeer = $false
$manager = $null
$session = $null
$null = & $Dotnet $hostPath test-wsl verify
$null = & $Dotnet $hostPath test-control-wsl verify
if ((Test-Path -LiteralPath $receipt) -or (Test-Path -LiteralPath $peerReceipt)) { throw 'The owned test WSL resources must be stopped.' }
$suffix = [guid]::NewGuid().ToString('N').Substring(0, 12)
$project = "p306-$suffix"
$tempRoot = Join-Path (Split-Path -Parent $repository) "CCCageWSL-P3-06-fixture-$suffix"
$main = Join-Path $tempRoot 'main'
$extra = Join-Path $tempRoot 'extra'
$outside = Join-Path $tempRoot 'outside'
$null = [IO.Directory]::CreateDirectory($main)
$null = [IO.Directory]::CreateDirectory($extra)
$null = [IO.Directory]::CreateDirectory($outside)
$mainFile = Join-Path $main 'shared.txt'
$extraFile = Join-Path $extra 'extra.txt'
$outsideFile = Join-Path $outside 'protected.txt'
[IO.File]::WriteAllText($mainFile, 'p306-windows-main')
[IO.File]::WriteAllText($extraFile, 'p306-extra')
[IO.File]::WriteAllText($outsideFile, 'p306-protected')
$outsideDigest = (Get-FileHash -LiteralPath $outsideFile).Hash
$mainDigest = (Get-FileHash -LiteralPath $mainFile).Hash

try {
    $null = & $Dotnet $hostPath test-control-wsl start
    $startedPeer = $true
    Assert-ProjectPeer 'baseline'
    $manager = Start-AcceptanceProcess $Dotnet @($hostPath, 'serve-management') -Service -CaptureError
    $endpoint = Read-Endpoint $manager
    $hostLogs.Add($manager.StandardOutput.ReadToEndAsync())
    $hostLogs.Add($manager.StandardError.ReadToEndAsync())
    $panel = Open-Panel @($endpoint.pipeName, $endpoint.instanceId, $endpoint.processId)
    Assert-Panel $panel 'start from stopped' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }

    $view = Open-Projects $panel
    Set-ProjectField $view LinuxId $project
    Invoke-PanelAction $view CreateLinux
    Assert-Panel $view 'created selected Linux project' @{
        SelectedProject = "当前项目  Linux · $project · /project"; ProjectNotice = '已选择项目。启动环境后可从终端进入。'
    }
    Close-Projects $view
    Start-ProjectProduct
    $session = Open-TestTerminal $panel
    Assert-ConsoleText $session 'cccage\$ ' 'opened native terminal for Linux project'
    Send-Line $session 'printf "P306_%s=%s:%s\n" ROOT "$(pwd)" "$(id -u)"; printf "retained-p306" > project.txt'
    Assert-ConsoleText $session 'P306_ROOT=/project:20001' 'Linux PTY entered the persisted ext4 project as UID 20001'
    Stop-ProjectProduct $session
    $session = $null
    $view = Open-Projects $panel
    Set-ProjectField $view LinuxId $project
    Invoke-PanelAction $view SelectLinux
    Assert-Panel $view 'selected the existing Linux project by its explicit ID' @{
        SelectedProject = "当前项目  Linux · $project · /project"; ProjectNotice = '已选择项目。启动环境后可从终端进入。'
    }
    Close-Projects $view
    Start-ProjectProduct
    $session = Open-TestTerminal $panel
    Assert-ConsoleText $session 'cccage\$ ' 'reopened native terminal for Linux project'
    Send-Line $session 'sh -c ''printf "P306_%s=%s:%s\n" DATA "$(id -u)" "$(cat /project/project.txt)"'''
    Assert-ConsoleText $session 'P306_DATA=20001:retained-p306' 'actual Linux child read retained project contents after restart'
    Assert-ProjectPeer 'linux-project'
    Stop-ProjectProduct $session
    $session = $null

    $view = Open-Projects $panel
    Set-ProjectField $view WindowsPath $repository
    Invoke-PanelAction $view SelectWindows
    Assert-Panel $view 'trusted repository is outside the project grant' @{
        ProjectNotice = '宿主拒绝该项目或授权。请核对目录范围、当前权限及是否已有相同项目。'
    }
    Set-ProjectField $view WindowsPath $main
    Set-AccessMode $view '只读'
    Invoke-PanelAction $view SelectWindows
    Assert-Panel $view 'selected explicit read-only Windows original directory' @{
        SelectedProject = '当前项目  Windows 原目录 · /share/files/main'; ProjectNotice = '已选择项目。启动环境后可从终端进入。'
    }
    $windows = Read-ProjectView $endpoint
    $ownedProfiles.Add([guid]$windows.profile)
    if ($windows.directories.Count -ne 1 -or $windows.directories[0].access -cne 'readOnly') { throw 'The primary grant was not explicitly read-only.' }
    Close-Projects $view
    Start-ProjectProduct
    $session = Open-TestTerminal $panel
    Assert-ConsoleText $session 'cccage\$ ' 'opened native terminal for Windows project'
    Send-Line $session @'
sh -c 'printf "P306_%s=%s:%s:%s\n" SHARE "$(pwd)" "$(id -u)" "$(cat shared.txt)"; if printf denied 2>/dev/null > shared.txt; then printf "P306_%s=bad\n" RO; else printf "P306_%s=denied\n" RO; fi'
'@
    Assert-ConsoleText $session 'P306_SHARE=/share/files/main:20001:p306-windows-main' 'ordinary child read Windows original from its own current directory'
    Assert-ConsoleText $session 'P306_RO=denied' 'read-only grant refused a write'
    if ((Get-FileHash -LiteralPath $mainFile).Hash -cne $mainDigest) { throw 'The original read-only file changed.' }
    Send-Line $session 'if cat /share/files/outside/protected.txt >/dev/null 2>&1; then printf "P306_%s=bad\n" OUTSIDE; else printf "P306_%s=denied\n" OUTSIDE; fi'
    Assert-ConsoleText $session 'P306_OUTSIDE=denied' 'ungranted sibling was unavailable from the terminal'

    $view = Open-Projects $panel
    Set-ProjectField $view WindowsPath $tempRoot
    Invoke-PanelAction $view AddDirectory
    Assert-Panel $view 'ancestor grant could not expand the authorized primary scope' @{
        ProjectNotice = '宿主拒绝该项目或授权。请核对目录范围、当前权限及是否已有相同项目。'
    }
    Set-ProjectField $view WindowsPath $extra
    Set-AccessMode $view '读写'
    Invoke-PanelAction $view AddDirectory
    Assert-Panel $view 'granted a separate read-write directory while the terminal is attached' @{
        ProjectNotice = '已单独授权附加目录。'
    }
    $windows = Read-ProjectView $endpoint
    $grant = $windows.directories | Where-Object { -not $_.primary -and $_.active -and $_.verified }
    if ($grant.access -cne 'readWrite' -or $grant.windowsPath -cne $extra) { throw 'The additional grant identity or mode differed.' }
    Save-Panel $view 'directory-grants.png'
    Close-Projects $view

    Send-Line $session ('cd ' + $grant.linuxPath + '; exec 7< extra.txt; printf "P306_%s=%s\n" HANDLE "$(head -c 1 <&7)"; printf "P306_%s=%s\n" EXTRA "$(cat extra.txt)"; printf from-linux > extra.txt; cd /share/files/main')
    Assert-ConsoleText $session 'P306_HANDLE=p' 'existing file descriptor could read before revocation'
    Assert-ConsoleText $session 'P306_EXTRA=p306-extra' 'live addition made only its explicit mapping available'
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ([IO.File]::ReadAllText($extraFile) -cne 'from-linux' -and $clock.ElapsedMilliseconds -lt 4500) { Start-Sleep -Milliseconds 65 }
    if ([IO.File]::ReadAllText($extraFile) -cne 'from-linux') { throw 'Linux did not update the authorized Windows original.' }
    'PASS actual Linux write changed the Windows original'
    [IO.File]::WriteAllText($extraFile, 'from-windows')
    Send-Line $session ('printf "P306_%s=%s\n" WIN "$(cat ' + $grant.linuxPath + '/extra.txt)"')
    Assert-ConsoleText $session 'P306_WIN=from-windows' 'Windows edit was visible immediately in the same terminal'
    Assert-ProjectPeer 'live-windows-share'

    $view = Open-Projects $panel
    Select-FolderRow $view $extra
    Invoke-PanelAction $view RevokeDirectory
    Assert-Panel $view 'separate live revoke took effect' @{ ProjectNotice = '已撤销附加目录的访问权限。' }
    Save-Panel $view 'directory-revoked.png'
    Close-Projects $view
    Send-Line $session ('if cat <&7 >/dev/null 2>&1; then old=bad; else old=denied; fi; if cat ' + $grant.linuxPath +
        '/extra.txt >/dev/null 2>&1; then fresh=bad; else fresh=denied; fi; if ls -1 /share/files | grep -q ' +
        $grant.linuxPath.Split('/')[-1] + '; then listed=bad; else listed=gone; fi; printf "P306_%s=%s:%s:%s\n" REVOKE "$old" "$fresh" "$listed"')
    Assert-ConsoleText $session 'P306_REVOKE=denied:denied:gone' 'revocation stopped an existing handle, a new open and listing visibility'
    Assert-ProjectPeer 'after-revoke'
    Stop-ProjectProduct $session
    $session = $null

    Close-Panel $panel
    $manager.Kill()
    if (-not $manager.WaitForExit(5000)) { throw 'The owned acceptance manager did not stop.' }
    $manager = Start-AcceptanceProcess $Dotnet @($hostPath, 'serve-management') -Service -CaptureError
    $endpoint = Read-Endpoint $manager
    $hostLogs.Add($manager.StandardOutput.ReadToEndAsync())
    $hostLogs.Add($manager.StandardError.ReadToEndAsync())
    $panel = Open-Panel @($endpoint.pipeName, $endpoint.instanceId, $endpoint.processId)
    Assert-Panel $panel 'new host found the product stopped before revalidation' @{ EnvironmentValue = '停止'; NetworkValue = '离线' }
    Start-ProjectProduct
    $windows = Read-ProjectView $endpoint
    if ($windows.profile -cne $ownedProfiles[0].ToString() -or
        @($windows.directories | Where-Object { $_.primary -and $_.verified -and $_.access -ceq 'readOnly' }).Count -ne 1 -or
        @($windows.directories | Where-Object { $_.id -ceq $grant.id -and -not $_.active }).Count -ne 1) {
        throw 'The new host did not revalidate only the existing valid grant.'
    }
    'PASS persisted Windows selection and read-only authorization revalidated after host restart'
    $session = Open-TestTerminal $panel
    Assert-ConsoleText $session 'cccage\$ ' 'native terminal reopened on revalidated Windows grant'
    Send-Line $session ('if cat ' + $grant.linuxPath + '/extra.txt >/dev/null 2>&1; then extra=bad; else extra=denied; fi; printf "P306_%s=%s:%s\n" RESTART "$(cat shared.txt)" "$extra"')
    Assert-ConsoleText $session 'P306_RESTART=p306-windows-main:denied' 'only valid primary files were available after restart'
    Stop-ProjectProduct $session
    $session = $null

    $moved = Join-Path $tempRoot 'main-preserved'
    if (([IO.Path]::GetFullPath($main) -cne (Join-Path $tempRoot 'main')) -or
        ([IO.Path]::GetFullPath($moved) -cne (Join-Path $tempRoot 'main-preserved'))) { throw 'The fixture move is outside its scope.' }
    Move-Item -LiteralPath $main -Destination $moved
    $null = [IO.Directory]::CreateDirectory($main)
    [IO.File]::WriteAllText($mainFile, 'wrong-object')
    Invoke-PanelAction $panel StartAction
    Assert-Panel $panel 'same-name substitute rejected during startup revalidation' @{
        EnvironmentValue = '故障'; NetworkValue = '故障'; NetworkDetail = '当前项目的目录或授权未通过核验。请在项目中检查授权并恢复环境。'
    }
    if (Test-Path -LiteralPath $receipt) { throw 'The wrong Windows directory was admitted to a product generation.' }
    if ((Get-FileHash -LiteralPath (Join-Path $moved 'shared.txt')).Hash -cne $mainDigest -or
        (Get-FileHash -LiteralPath $outsideFile).Hash -cne $outsideDigest -or [IO.File]::ReadAllText($extraFile) -cne 'from-windows') {
        throw 'A protected or revoked original changed unexpectedly.'
    }
    'PASS protected, original read-only and revoked files retained their expected contents'
    Assert-ProjectPeer 'failed-revalidation'

    $view = Open-Projects $panel
    Set-ProjectField $view WindowsPath $moved
    Set-AccessMode $view '读写'
    Invoke-PanelAction $view SelectWindows
    Assert-Panel $view 'explicitly authorized the original directory as a new read-write primary' @{
        ProjectNotice = '已选择项目。启动环境后可从终端进入。'
    }
    $replacement = Read-ProjectView $endpoint
    $ownedProfiles.Add([guid]$replacement.profile)
    if ($replacement.directories.Count -ne 1 -or $replacement.directories[0].access -cne 'readWrite') {
        throw 'Replacing the primary scope carried other grants or the wrong access mode.'
    }
    Close-Projects $view
    Invoke-PanelAction $panel RecoverAction
    Assert-Panel $panel 'new explicit primary grant recovered the environment' @{
        EnvironmentValue = '运行中'; NetworkValue = '离线'; CommandNotice = '环境已恢复，等待出口重新验证。'
    }
    $session = Open-TestTerminal $panel
    Assert-ConsoleText $session 'cccage\$ ' 'opened native terminal in the read-write primary'
    Send-Line $session @'
if printf 'rw-original' > write-check.txt && mv write-check.txt renamed.txt && test -f renamed.txt; then printf "P306_%s=written\n" RW; fi
'@
    Assert-ConsoleText $session 'P306_RW=written' 'read-write primary created and renamed a Windows original'
    $written = Join-Path $moved 'renamed.txt'
    if ([IO.File]::ReadAllText($written) -cne 'rw-original') { throw 'The read-write primary did not change the selected Windows directory.' }
    Send-Line $session 'if rm renamed.txt; then printf "P306_%s=done\n" DELETE; fi'
    Assert-ConsoleText $session 'P306_DELETE=done' 'read-write terminal deletion affected the selected original'
    if (Test-Path -LiteralPath $written) { throw 'The authorized delete did not reach the selected original.' }
    Stop-ProjectProduct $session
    $session = $null

    $aclBefore = Get-Acl -LiteralPath $moved
    $limited = Get-Acl -LiteralPath $moved
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $deny = [Security.AccessControl.FileSystemAccessRule]::new(
        $sid, [Security.AccessControl.FileSystemRights]::WriteData, [Security.AccessControl.AccessControlType]::Deny)
    $limited.AddAccessRule($deny)
    Set-Acl -LiteralPath $moved -AclObject $limited
    try {
        Invoke-PanelAction $panel StartAction
        Assert-Panel $panel 'revoked Windows ACL made the read-write startup fail closed' @{
            EnvironmentValue = '故障'; NetworkValue = '故障'; NetworkDetail = '当前项目的目录或授权未通过核验。请在项目中检查授权并恢复环境。'
        }
        if (Test-Path -LiteralPath $receipt) { throw 'The changed Windows ACL was ignored.' }
    }
    finally { Set-Acl -LiteralPath $moved -AclObject $aclBefore }
    'PASS fixture ACL was restored and no unauthorized mapping was activated'
    Assert-ProjectPeer 'after-acl-refusal'
    Close-Panel $panel
}
finally {
    try {
        foreach ($native in $nativeClients) {
            if (-not $native.HasExited) { $native.Kill(); $null = $native.WaitForExit(5000) }
        }
        if ($session) { Close-Driver $session }
        if ($manager -and -not $manager.HasExited) { $manager.Kill(); $null = $manager.WaitForExit(5000) }
        if (Test-Path -LiteralPath $receipt) { $null = & $Dotnet $hostPath test-wsl stop }
        foreach ($log in $hostLogs) {
            $log.WaitAsync([TimeSpan]::FromSeconds(6)).GetAwaiter().GetResult() -split '\r?\n' |
                Where-Object { $_ -cmatch '^(P306_|P203_|P304_|Workbench (Start|Stop|Recover|file|terminal)|broker:|gate:|REFUSED |terminal |nsenter:|.*OCI runtime)' }
        }
    }
    finally {
        if ($startedPeer) { $null = & $Dotnet $hostPath test-control-wsl stop }
        if (Test-Path -LiteralPath $selection) {
            $saved = (Get-Content -LiteralPath $selection -Raw | ConvertFrom-Json).Project
            if ($saved.LinuxId -ceq $project -or ($saved.Profile -and $ownedProfiles.Contains([guid]$saved.Profile))) {
                if ($baseline) { [IO.File]::WriteAllBytes($selection, $baseline) }
                else { Remove-Item -LiteralPath $selection }
            }
        }
    }
}
