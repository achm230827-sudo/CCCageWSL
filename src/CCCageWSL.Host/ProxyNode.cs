namespace CCCageWSL.Host;

internal enum ProxyProtocol
{
    Shadowsocks,
    Trojan
}

internal sealed class ProxyNode(
    string name, ProxyProtocol protocol, string server, ushort port, string password, bool udp,
    string? cipher = null, string? serverName = null)
{
    public string Name { get; } = name;
    public ProxyProtocol Protocol { get; } = protocol;
    public string Server { get; } = server;
    public ushort Port { get; } = port;
    public bool Udp { get; } = udp;
    public string? Cipher { get; } = cipher;
    public string? ServerName { get; } = serverName;
    internal string Password { get; } = password;

    internal static bool SupportsShadowsocksCipher(string? value) =>
        value is "aes-128-gcm" or "aes-256-gcm" or "chacha20-ietf-poly1305";
}

internal sealed record ProxyImportDiagnostic(
    string Code, string Message, long? Line = null, long? Column = null, int? NodeIndex = null, string? Field = null);

internal sealed record ProxyImportResult(IReadOnlyList<ProxyNode> Nodes, IReadOnlyList<ProxyImportDiagnostic> Skipped);

internal sealed class ProxyImportException(ProxyImportDiagnostic diagnostic) : Exception(diagnostic.Message)
{
    public ProxyImportDiagnostic Diagnostic { get; } = diagnostic;
}
