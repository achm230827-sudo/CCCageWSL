param([uint32]$Target)

$ErrorActionPreference = 'Stop'
Add-Type -Path (Join-Path $PSScriptRoot 'ConsoleDriver.cs')
$utf8 = [Text.UTF8Encoding]::new($false)
$requests = [IO.StreamReader]::new([Console]::OpenStandardInput(), $utf8)
$responses = [IO.StreamWriter]::new([Console]::OpenStandardOutput(), $utf8)
$responses.AutoFlush = $true
try {
    [TerminalConsoleDriver]::Attach($Target)
    $responses.WriteLine('READY')
    while ($null -ne ($line = $requests.ReadLine())) {
        $request = $line | ConvertFrom-Json
        if ($request.action -eq 'quit') { break }
        $value = switch ($request.action) {
            type { [TerminalConsoleDriver]::Type([string]$request.text) }
            text { [TerminalConsoleDriver]::Text() }
            title { [TerminalConsoleDriver]::Title() }
            size { [TerminalConsoleDriver]::Size() }
            resize { [TerminalConsoleDriver]::Resize($request.columns, $request.rows) }
            window { [TerminalConsoleDriver]::Window() }
            windowClass { [TerminalConsoleDriver]::WindowClass() }
            retitle { [TerminalConsoleDriver]::Retitle([string]$request.title) }
            default { throw 'Unexpected console fixture action.' }
        }
        $responses.WriteLine((@{ value = $value } | ConvertTo-Json -Compress))
    }
}
finally {
    [TerminalConsoleDriver]::Detach()
    $requests.Dispose()
    $responses.Dispose()
}
