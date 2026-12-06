$script:terminalPeerNet = ''
$script:terminalPeerConfig = ''
$script:terminalPeerTick = 0

function Assert-TerminalPeer([string]$Label) {
    for ($attempt = 0; $attempt -lt 12; $attempt++) {
        $lines = @(& $Dotnet $hostPath test-control-wsl sample)
        $tick = @($lines -cmatch '^CONTROL tick=\d+ held=1 business=4 dns=4 uid=20001$')
        $network = @($lines -cmatch '^CONTROL_NET net:\[\d+\]$')
        $config = @($lines -cmatch '^CONTROL_CONFIG sha256=[0-9a-f]{64}$')
        if ($tick.Count -ne 1 -or $network.Count -ne 1 -or $config.Count -ne 1 -or
            $lines -cnotcontains 'PRODUCT_HITS 0' -or
            ($script:terminalPeerNet -and $script:terminalPeerNet -cne $network[0]) -or
            ($script:terminalPeerConfig -and $script:terminalPeerConfig -cne $config[0])) {
            throw "The independent project WSL lost the network or configuration at $Label."
        }
        $number = [uint64]([regex]::Match($tick[0], 'tick=(\d+)').Groups[1].Value)
        if ($number -gt $script:terminalPeerTick) {
            $script:terminalPeerNet = $network[0]
            $script:terminalPeerConfig = $config[0]
            $script:terminalPeerTick = $number
            "PASS independent WSL $Label tick=$number held=1 TCP/UDP=4 DNS=4 product-hits=0"
            return
        }
        Start-Sleep -Milliseconds 160
    }
    throw "The independent WSL made no progress at $Label."
}
