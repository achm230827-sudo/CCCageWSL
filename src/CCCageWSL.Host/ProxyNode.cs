namespace CCCageWSL.Host;

internal enum ProxyProtocol
{
    Shadowsocks,
    Trojan,
    Vless
}

internal sealed class ProxyNode(
    string name, ProxyProtocol protocol, string server, ushort port, string? password, bool udp,
    string? cipher = null, string? serverName = null, VlessOptions? vless = null)
{
    public string Name { get; } = name;
    public ProxyProtocol Protocol { get; } = protocol;
    public string Server { get; } = server;
    public ushort Port { get; } = port;
    public bool Udp { get; } = udp;
    public string? Cipher { get; } = cipher;
    public string? ServerName { get; } = serverName;
    internal string? Password { get; } = password;
    internal VlessOptions? Vless { get; } = vless;
    internal string DisplayProtocol => Protocol == ProxyProtocol.Vless ? "VLESS" : Protocol.ToString();

    internal static bool SupportsShadowsocksCipher(string? value) =>
        value is "aes-128-gcm" or "aes-256-gcm" or "chacha20-ietf-poly1305";
}

internal sealed class VlessOptions(Guid uuid, bool tls, string? flow, string? packetEncoding,
    string? clientFingerprint, VlessReality? reality, VlessXhttp? xhttp = null)
{
    internal Guid Uuid { get; } = uuid;
    internal bool Tls { get; } = tls;
    internal string? Flow { get; } = flow;
    internal string? PacketEncoding { get; } = packetEncoding;
    internal string? ClientFingerprint { get; } = clientFingerprint;
    internal VlessReality? Reality { get; } = reality;
    internal VlessXhttp? Xhttp { get; } = xhttp;
}

internal sealed record VlessReality(string PublicKey, string ShortId);

internal sealed class VlessXhttp(string path, string? host, string mode)
{
    internal string Path { get; } = path;
    internal string? Host { get; } = host;
    internal string Mode { get; } = mode;
}

internal sealed record ProxyImportDiagnostic(
    string Code, string Message, long? Line = null, long? Column = null, int? NodeIndex = null, string? Field = null);

internal sealed record ProxyImportResult(IReadOnlyList<ProxyNode> Nodes, IReadOnlyList<ProxyImportDiagnostic> Skipped);

internal sealed class ProxyImportException(ProxyImportDiagnostic diagnostic) : Exception(diagnostic.Message)
{
    public ProxyImportDiagnostic Diagnostic { get; } = diagnostic;
}
