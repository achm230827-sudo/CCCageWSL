function Get-WslListing {
    @(& wsl.exe --list --verbose | Where-Object { $_ })
}

function Get-RegistryFingerprint {
    param([Microsoft.Win32.RegistryKey]$Key)
    $values = @($Key.GetValueNames() | Sort-Object -CaseSensitive | ForEach-Object {
        [ordered]@{ Name = $_; Kind = [int]$Key.GetValueKind($_); Data = $Key.GetValue($_, $null, 'DoNotExpandEnvironmentNames') }
    })
    $encoded = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $values -Depth 8 -Compress))
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($encoded))
}

function Get-HostSnapshot {
    $registry = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Lxss')
    if ($null -eq $registry) {
        throw 'The WSL registration registry is absent.'
    }
    try {
        $entries = @($registry.GetSubKeyNames() | Sort-Object -CaseSensitive | ForEach-Object {
            if ([guid]::TryParse($_, [ref][guid]::Empty)) {
                $entry = $registry.OpenSubKey($_)
                try {
                    [pscustomobject]@{
                        Name = $entry.GetValue('DistributionName')
                        Key = $_
                        Digest = Get-RegistryFingerprint $entry
                    }
                }
                finally {
                    $entry.Dispose()
                }
            }
        })
        $globals = Get-RegistryFingerprint $registry
    }
    finally {
        $registry.Dispose()
    }
    $config = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.wslconfig'
    $configHash = if (Test-Path -LiteralPath $config) { (Get-FileHash -LiteralPath $config).Hash } else { 'absent' }
    $services = @(Get-Service -Name WslService,LxssManager,vmcompute,hns | Sort-Object Name |
        ForEach-Object { "$($_.Name) $($_.StartType) $($_.Status)" })
    [pscustomobject]@{ Registry = $globals; Entries = $entries; Config = $configHash; Services = $services }
}
