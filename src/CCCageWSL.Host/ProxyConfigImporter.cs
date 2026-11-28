using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace CCCageWSL.Host;

internal static class ProxyConfigImporter
{
    internal const int MaxYamlBytes = 2 * 1024 * 1024;
    private const int MaxNestedDepth = 64;
    private const int MaxNodes = 4096;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "DIRECT", "REJECT", "REJECT-DROP", "PASS", "PASS-RULE", "COMPATIBLE", "GLOBAL"
    };

    public static ProxyImportResult FromLocalFile(string filePath)
    {
        string path = Path.GetFullPath(filePath);
        if (OperatingSystem.IsWindows())
        {
            RequireLocalWindowsPath(path);
        }
        using var input = File.OpenRead(path);
        return Import(input);
    }

    public static ProxyImportResult FromSubscription(Stream body) => Import(body);

    private static void RequireLocalWindowsPath(string path)
    {
        string root = Path.GetPathRoot(path)!;
        if (root.Length != 3 || root[1] != ':' || new DriveInfo(root).DriveType == DriveType.Network
            || path.AsSpan(root.Length).Contains(':'))
        {
            throw Error("local_file_required", "Choose a file on a local drive.");
        }

        string current = root;
        foreach (string part in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw Error("local_file_required", "Choose a local file with a path that contains no links.");
            }
        }
    }

    private static ProxyImportResult Import(Stream input)
    {
        string yaml = ReadUtf8(input);
        using var text = new StringReader(yaml);
        try
        {
            return ReadDocument(new Parser(text));
        }
        catch (YamlException error)
        {
            throw Error("invalid_yaml", "Invalid YAML syntax.", error.Start);
        }
        catch (EndOfStreamException)
        {
            throw Error("invalid_yaml", "The YAML document ended unexpectedly.");
        }
    }

    private static string ReadUtf8(Stream input)
    {
        using var content = new MemoryStream();
        Span<byte> block = stackalloc byte[8192];
        while (true)
        {
            int size = input.Read(block[..Math.Min(block.Length, MaxYamlBytes + 1 - (int)content.Length)]);
            if (size == 0)
            {
                break;
            }
            if (content.Length + size > MaxYamlBytes)
            {
                throw Error("input_too_large", "YAML input exceeds 2 MiB.");
            }
            content.Write(block[..size]);
        }

        ReadOnlySpan<byte> bytes = content.GetBuffer().AsSpan(0, (int)content.Length);
        if (bytes.StartsWith("\uFEFF"u8))
        {
            bytes = bytes[3..];
        }
        try
        {
            return Utf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw Error("invalid_encoding", "YAML input must be valid UTF-8.");
        }
    }

    private static ProxyImportResult ReadDocument(IParser parser)
    {
        parser.Consume<StreamStart>();
        if (parser.Accept<StreamEnd>(out _))
        {
            throw Error("empty_document", "Provide a YAML document containing a proxies list.");
        }
        parser.Consume<DocumentStart>();
        var root = ReadPlain<MappingStart>(parser, "invalid_root", "The YAML document must be a mapping.");
        var rootKeys = new HashSet<string>(StringComparer.Ordinal);
        ProxyImportResult? result = null;
        while (!parser.TryConsume<MappingEnd>(out _))
        {
            var key = ReadKey(parser);
            if (!rootKeys.Add(key.Value))
            {
                throw Error("duplicate_key", "Duplicate top-level YAML key.", key.Start);
            }
            if (key.Value == "proxies")
            {
                result = ReadProxies(parser);
            }
            else
            {
                SkipValue(parser);
            }
        }
        parser.Consume<DocumentEnd>();
        if (!parser.Accept<StreamEnd>(out _))
        {
            throw Error("multiple_documents", "Provide exactly one YAML document.", parser.Current?.Start);
        }
        return result ?? throw Error("missing_proxies", "The YAML document must contain a proxies list.", root.Start);
    }

    private static ProxyImportResult ReadProxies(IParser parser)
    {
        var sequence = ReadPlain<SequenceStart>(parser, "invalid_proxies", "The proxies field must be a list.", field: "proxies");
        var nodes = new List<ProxyNode>();
        var skipped = new List<ProxyImportDiagnostic>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 1; !parser.TryConsume<SequenceEnd>(out _); index++)
        {
            var location = parser.Current?.Start;
            if (index > MaxNodes)
            {
                throw Error("too_many_nodes", "The proxies list exceeds 4096 entries.", location, index);
            }
            var proxy = ReadProxy(parser, index, skipped);
            if (proxy is null)
            {
                continue;
            }
            if (!names.Add(proxy.Name))
            {
                throw Error("duplicate_name", "Proxy names must be unique, ignoring case.", location, index, "name");
            }
            nodes.Add(proxy);
        }
        if (nodes.Count == 0)
        {
            throw Error("no_supported_nodes", "Add a supported Shadowsocks or Trojan proxy.", sequence.Start, field: "proxies");
        }
        return new ProxyImportResult(nodes.AsReadOnly(), skipped.AsReadOnly());
    }

    private static ProxyNode? ReadProxy(IParser parser, int index, List<ProxyImportDiagnostic> skipped)
    {
        var mapping = ReadPlain<MappingStart>(parser, "invalid_node", "Each proxy must be a mapping.", index);
        var fields = new Dictionary<string, (Mark Location, ParsingEvent Value)>(StringComparer.Ordinal);
        while (!parser.TryConsume<MappingEnd>(out _))
        {
            var key = ReadKey(parser, index);
            var value = SkipValue(parser);
            if (!fields.TryAdd(key.Value, (key.Start, value)))
            {
                throw Error("duplicate_key", "Duplicate YAML key in a proxy.", key.Start, index);
            }
        }

        Scalar? Optional(string field, int maxLength = 1024)
        {
            if (!fields.TryGetValue(field, out var entry))
            {
                return null;
            }
            RequireUnadorned(entry.Value, index, field);
            if (entry.Value is not Scalar scalar || IsNull(scalar) || string.IsNullOrWhiteSpace(scalar.Value)
                || scalar.Value.Any(char.IsControl))
            {
                throw Error("invalid_value", "Use a non-empty scalar without control characters.", entry.Value.Start, index, field);
            }
            if (scalar.Value.Length > maxLength)
            {
                throw Error("invalid_value", $"This field exceeds {maxLength} characters.", scalar.Start, index, field);
            }
            return scalar;
        }

        Scalar Required(string field, int maxLength = 1024) =>
            Optional(field, maxLength) ?? throw Error("missing_field", "A required proxy field is missing.", mapping.Start, index, field);

        var type = Required("type", 64);
        ProxyProtocol? protocol = type.Value switch
        {
            "ss" => ProxyProtocol.Shadowsocks,
            "trojan" => ProxyProtocol.Trojan,
            _ => null
        };
        if (protocol is null)
        {
            skipped.Add(Diagnostic("unsupported_type", "Proxy type skipped. Supported types are ss and trojan.", type.Start, index, "type"));
            return null;
        }

        foreach (var (field, entry) in fields)
        {
            if (field == "dialer-proxy")
            {
                throw Error("chained_proxy", "A proxy must connect independently.", entry.Location, index, "dialer-proxy");
            }
            bool allowed = field is "type" or "name" or "server" or "port" or "password" or "udp"
                || (protocol == ProxyProtocol.Shadowsocks && field == "cipher")
                || (protocol == ProxyProtocol.Trojan && field is ("sni" or "network" or "skip-cert-verify"));
            if (!allowed)
            {
                throw Error("unsupported_option", "This field is outside the supported options for this proxy.", entry.Location, index);
            }
        }

        var name = Required("name", 256);
        if (name.Value != name.Value.Trim() || ReservedNames.Contains(name.Value))
        {
            throw Error("invalid_name", "Proxy names cannot be reserved policy names or have surrounding whitespace.", name.Start, index, "name");
        }
        var endpoint = Required("server", 254);
        string server = NormalizeServer(endpoint.Value)
            ?? throw Error("invalid_server", "Use a hostname, IPv4 address or IPv6 address without a scheme or port.", endpoint.Start, index, "server");
        var port = Required("port");
        if (port.Value[0] == '0' || !ushort.TryParse(port.Value, NumberStyles.None, CultureInfo.InvariantCulture, out ushort portNumber))
        {
            throw Error("invalid_port", "Use a decimal port from 1 through 65535.", port.Start, index, "port");
        }
        string password = Required("password").Value;
        bool udp = Optional("udp") is Scalar udpField && ReadBoolean(udpField, index, "udp");

        if (protocol == ProxyProtocol.Shadowsocks)
        {
            var cipher = Required("cipher", 64);
            if (!ProxyNode.SupportsShadowsocksCipher(cipher.Value))
            {
                throw Error("unsupported_cipher", "Use aes-128-gcm, aes-256-gcm or chacha20-ietf-poly1305.", cipher.Start, index, "cipher");
            }
            return new ProxyNode(name.Value, protocol.Value, server, portNumber, password, udp, cipher: cipher.Value);
        }

        if (Optional("network") is Scalar network && network.Value != "tcp")
        {
            throw Error("unsupported_transport", "Trojan supports the tcp transport in this importer.", network.Start, index, "network");
        }
        if (Optional("skip-cert-verify") is Scalar verify && ReadBoolean(verify, index, "skip-cert-verify"))
        {
            throw Error("certificate_verification_required", "Trojan requires certificate verification.", verify.Start, index, "skip-cert-verify");
        }
        string? serverName = null;
        if (Optional("sni", 253) is Scalar sni)
        {
            serverName = NormalizeDnsName(sni.Value, allowTrailingDot: false)
                ?? throw Error("invalid_server_name", "Use a DNS hostname for Trojan sni.", sni.Start, index, "sni");
        }
        return new ProxyNode(name.Value, protocol.Value, server, portNumber, password, udp, serverName: serverName);
    }

    private static Scalar ReadKey(IParser parser, int? index = null)
    {
        var key = ReadPlain<Scalar>(parser, "invalid_key", "YAML mapping keys must be scalar strings.", index);
        if (key.Value == "<<")
        {
            throw Error("unsupported_yaml_feature", "YAML merge keys are unsupported in the import mapping.", key.Start, index);
        }
        if (IsNull(key) || string.IsNullOrWhiteSpace(key.Value))
        {
            throw Error("invalid_key", "YAML mapping keys must be non-empty.", key.Start, index);
        }
        return key;
    }

    private static T ReadPlain<T>(IParser parser, string code, string message, int? index = null, string? field = null)
        where T : NodeEvent
    {
        RequireUnadorned(parser.Current, index, field);
        if (!parser.TryConsume<T>(out var value))
        {
            throw Error(code, message, parser.Current?.Start, index, field);
        }
        return value;
    }

    private static void RequireUnadorned(ParsingEvent? value, int? index, string? field)
    {
        if (value is AnchorAlias || value is NodeEvent node && (!node.Anchor.IsEmpty || !node.Tag.IsEmpty))
        {
            throw Error("unsupported_yaml_feature", "Aliases, anchors and explicit tags are unsupported in proxy import fields.",
                value.Start, index, field);
        }
    }

    private static ParsingEvent SkipValue(IParser parser)
    {
        if (parser.Current is not (NodeEvent or AnchorAlias))
        {
            throw Error("invalid_yaml", "Expected a YAML value.", parser.Current?.Start);
        }
        var first = parser.Current;
        int depth = 0;
        do
        {
            var current = parser.Consume<ParsingEvent>();
            depth += current.NestingIncrease;
            if (depth > MaxNestedDepth)
            {
                throw Error("yaml_too_deep", "A YAML value nests more than 64 collections.", current.Start);
            }
        }
        while (depth > 0);
        return first;
    }

    private static bool IsNull(Scalar scalar) =>
        scalar.Style == ScalarStyle.Plain
        && (scalar.Value is "" or "~" || scalar.Value.Equals("null", StringComparison.OrdinalIgnoreCase));

    private static bool ReadBoolean(Scalar fieldValue, int index, string field)
    {
        return fieldValue.Style == ScalarStyle.Plain && bool.TryParse(fieldValue.Value, out bool value)
            ? value
            : throw Error("invalid_value", "Use true or false.", fieldValue.Start, index, field);
    }

    private static string? NormalizeServer(string host)
    {
        bool bracketed = host.StartsWith('[') && host.EndsWith(']');
        string literal = bracketed ? host[1..^1] : host;
        if (!IPAddress.TryParse(literal, out var address))
        {
            return bracketed ? null : NormalizeDnsName(host, allowTrailingDot: true);
        }

        string canonical = address.ToString();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return !bracketed && literal == canonical ? canonical : null;
        }

        // IPAddress also accepts some scoped addresses and bracketed endpoints with a port.
        return literal.All(c => char.IsAsciiHexDigit(c) || c is ':' or '.') ? canonical : null;
    }

    internal static string? NormalizeDnsName(string host, bool allowTrailingDot)
    {
        string ascii;
        try
        {
            ascii = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(host);
        }
        catch (ArgumentException)
        {
            return null;
        }
        bool absolute = ascii.EndsWith('.');
        if (absolute && !allowTrailingDot)
        {
            return null;
        }
        string name = absolute ? ascii[..^1] : ascii;
        string[] labels = name.Split('.');
        if (name.Length is 0 or > 253 || labels[^1].All(char.IsAsciiDigit)
            || labels.Any(label => label.Length is 0 or > 63 || label.StartsWith('-') || label.EndsWith('-')
                || label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
        {
            return null;
        }
        return ascii.ToLowerInvariant();
    }

    private static ProxyImportException Error(string code, string message, Mark? location = null, int? index = null, string? field = null) =>
        new(Diagnostic(code, message, location, index, field));

    private static ProxyImportDiagnostic Diagnostic(string code, string message, Mark? location, int? index, string? field) =>
        new(code, message, location?.Line, location?.Column, index, field);
}
