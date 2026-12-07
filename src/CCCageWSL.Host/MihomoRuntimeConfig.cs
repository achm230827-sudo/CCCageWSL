using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.EventEmitters;

namespace CCCageWSL.Host;

internal sealed record MihomoProxyEndpoint(ProxyNode Node, IPAddress Address, ushort Port);

internal sealed record MihomoHostSettings(ushort ProxyPort, ushort ControllerPort, IPAddress DnsAddress);

internal sealed class MihomoConfigException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}

internal sealed class MihomoRuntimeConfig
{
    internal const string GatewayUser = "cccage-gateway";
    internal const string SelectedProxy = "CCCAGE-SELECTED";
    private const string Loopback = "127.0.0.1";
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithQuotingNecessaryStrings(quoteYaml1_1Strings: true)
        .DisableAliases()
        .WithEventEmitter(next => new FlowMappingEmitter(next))
        .Build();
    private readonly byte[] yaml;

    private MihomoRuntimeConfig(byte[] yaml, ProxyNode selected, MihomoHostSettings settings, string gatewayPassword, string controllerSecret)
    {
        this.yaml = yaml;
        Selected = selected;
        Settings = settings;
        GatewayPassword = gatewayPassword;
        ControllerSecret = controllerSecret;
    }

    internal ReadOnlyMemory<byte> Yaml => yaml;
    internal ProxyNode Selected { get; }
    internal MihomoHostSettings Settings { get; }
    internal string GatewayPassword { get; }
    internal string ControllerSecret { get; }

    internal void VerifyCandidate(ReadOnlySpan<byte> candidate)
    {
        if (!CryptographicOperations.FixedTimeEquals(yaml, candidate))
        {
            throw new MihomoConfigException("config_mismatch", "The candidate does not match this generated runtime configuration.");
        }
    }
    // The trusted host supplies both the selected node's verified endpoint and the product DNS policy.
    internal static MihomoRuntimeConfig Generate(
        ProxyImportResult catalog, ProxyNode? selected, MihomoProxyEndpoint? endpoint, MihomoHostSettings settings) =>
        Generate(catalog, selected, endpoint, settings, loopbackFixture: false);

    // Used by the host integration tests with project-owned peers.
    internal static MihomoRuntimeConfig GenerateLoopbackFixture(
        ProxyImportResult catalog, ProxyNode? selected, MihomoProxyEndpoint? endpoint, MihomoHostSettings settings) =>
        Generate(catalog, selected, endpoint, settings, loopbackFixture: true);

    private static MihomoRuntimeConfig Generate(
        ProxyImportResult catalog, ProxyNode? selected, MihomoProxyEndpoint? endpoint, MihomoHostSettings settings, bool loopbackFixture)
    {
        if (catalog.Nodes.Count == 0)
        {
            throw new MihomoConfigException("empty_node_list", "The current node list is empty.");
        }
        if (selected is null)
        {
            throw new MihomoConfigException("selection_required", "Select a node before generating a runtime configuration.");
        }
        if (!catalog.Nodes.Any(node => ReferenceEquals(node, selected)))
        {
            throw new MihomoConfigException("selected_node_missing", "The selected node is absent from the current list.");
        }
        if (endpoint is null || !ReferenceEquals(endpoint.Node, selected) || endpoint.Port == 0 || endpoint.Port != selected.Port)
        {
            throw new MihomoConfigException("endpoint_mismatch", "An approved endpoint for the selected node and port is required.");
        }
        if (settings.ProxyPort == 0 || settings.ControllerPort == 0 || settings.ProxyPort == settings.ControllerPort)
        {
            throw new MihomoConfigException("invalid_listener_ports", "Choose two distinct nonzero loopback ports.");
        }

        if (loopbackFixture && (!IPAddress.Loopback.Equals(endpoint.Address) || selected.Server != Loopback
            || selected.Protocol is not (ProxyProtocol.Shadowsocks or ProxyProtocol.Vless)))
        {
            throw new MihomoConfigException("invalid_fixture_endpoint", "The runtime fixture requires a supported literal loopback peer.");
        }
        IPAddress address = loopbackFixture ? IPAddress.Loopback : RequireUsableAddress(endpoint.Address, "invalid_proxy_address");
        if (IPAddress.TryParse(selected.Server, out var importedAddress) && !CanonicalIp(importedAddress).Equals(address))
        {
            throw new MihomoConfigException("endpoint_mismatch", "The approved address differs from the selected node's literal address.");
        }
        IPAddress dnsAddress = RequireUsableAddress(settings.DnsAddress, "invalid_dns_address");
        string dnsHost = dnsAddress.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{dnsAddress}]" : dnsAddress.ToString();
        string doh = $"https://{dnsHost}/dns-query#{SelectedProxy}";
        string controllerAddress = $"{Loopback}:{settings.ControllerPort.ToString(CultureInfo.InvariantCulture)}";
        string gatewayPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string controllerSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        var proxy = BuildProxy(selected, address);
        var document = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["mode"] = "rule",
            ["log-level"] = "warning",
            ["ipv6"] = true,
            ["allow-lan"] = false,
            ["bind-address"] = Loopback,
            ["mixed-port"] = settings.ProxyPort,
            ["authentication"] = new[] { $"{MihomoRuntimeConfig.GatewayUser}:{gatewayPassword}" },
            ["skip-auth-prefixes"] = Array.Empty<string>(),
            ["external-controller"] = controllerAddress,
            ["external-controller-cors"] = new Dictionary<string, object>
            {
                // The controller's middleware treats an empty list as allow-all.
                ["allow-origins"] = new[] { $"http://{controllerAddress}" },
                ["allow-private-network"] = false
            },
            ["secret"] = controllerSecret,
            ["profile"] = new Dictionary<string, object> { ["store-selected"] = false, ["store-fake-ip"] = false },
            ["geo-auto-update"] = false,
            ["proxies"] = new[] { proxy },
            ["dns"] = BuildDns(doh),
            // Mihomo skips a matching proxy rule for UDP when the proxy has UDP disabled.
            ["rules"] = new[] { $"MATCH,{SelectedProxy}", "MATCH,REJECT" }
        };

        try
        {
            // Reject ill-formed text before an emitter can escape it into ambiguous YAML.
            if (selected.Password is { } password) _ = Utf8.GetByteCount(password);
            return new MihomoRuntimeConfig(Utf8.GetBytes(Serializer.Serialize(document)), selected, settings, gatewayPassword, controllerSecret);
        }
        catch (Exception error) when (error is YamlException or ArgumentException or InvalidOperationException)
        {
            throw new MihomoConfigException("serialization_failed", "The complete runtime configuration could not be generated.");
        }
    }

    private sealed class FlowMappingEmitter(IEventEmitter next) : ChainedEventEmitter(next)
    {
        public override void Emit(MappingStartEventInfo eventInfo, IEmitter emitter)
        {
            // A truncated stdin transfer must not leave a valid configuration prefix.
            eventInfo.Style = MappingStyle.Flow;
            base.Emit(eventInfo, emitter);
        }
    }

    private static Dictionary<string, object> BuildProxy(ProxyNode node, IPAddress address)
    {
        if (node.Protocol != ProxyProtocol.Vless && string.IsNullOrWhiteSpace(node.Password))
        {
            throw new MihomoConfigException("invalid_selected_node", "The selected node is missing its credential.");
        }

        var proxy = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["name"] = SelectedProxy,
            ["server"] = address.ToString(),
            ["port"] = node.Port,
            ["udp"] = node.Udp
        };
        switch (node.Protocol)
        {
            case ProxyProtocol.Shadowsocks:
                if (node.Cipher is not string cipher || !ProxyNode.SupportsShadowsocksCipher(cipher))
                {
                    throw new MihomoConfigException("unsupported_cipher", "The selected Shadowsocks node uses an unsupported cipher.");
                }
                proxy.Add("type", "ss");
                proxy.Add("password", node.Password!);
                proxy.Add("cipher", cipher);
                break;
            case ProxyProtocol.Trojan:
                proxy.Add("type", "trojan");
                proxy.Add("password", node.Password!);
                proxy.Add("network", "tcp");
                proxy.Add("skip-cert-verify", false);
                if (TlsServerName(node) is { } sni) proxy.Add("sni", sni);
                break;
            case ProxyProtocol.Vless:
                var vless = node.Vless;
                if (vless is null || vless.Uuid == Guid.Empty)
                {
                    throw new MihomoConfigException("invalid_selected_node", "The VLESS node is missing its UUID.");
                }
                proxy.Add("type", "vless");
                proxy.Add("uuid", vless.Uuid.ToString("D"));
                proxy.Add("network", vless.Xhttp is null ? "tcp" : "xhttp");
                proxy.Add("tls", vless.Tls);
                proxy.Add("skip-cert-verify", false);
                // The dial address is the checked IP. TLS still authenticates the configured server name.
                if (vless.Tls && TlsServerName(node) is { } serverName) proxy.Add("servername", serverName);
                if (vless.Flow is { } flow) proxy.Add("flow", flow);
                if (vless.PacketEncoding is { } encoding) proxy.Add("packet-encoding", encoding);
                if (vless.ClientFingerprint is { } fingerprint) proxy.Add("client-fingerprint", fingerprint);
                if (vless.Xhttp is { } xhttp)
                {
                    var options = new Dictionary<string, string> { ["path"] = xhttp.Path, ["mode"] = xhttp.Mode };
                    // Keep the HTTP authority while keeping every transport connection pinned to the verified IP.
                    if ((xhttp.Host ?? TlsServerName(node)) is { } host) options.Add("host", host);
                    proxy.Add("xhttp-opts", options);
                }
                if (vless.Reality is { } reality)
                {
                    proxy.Add("reality-opts", new Dictionary<string, string>
                    {
                        ["public-key"] = reality.PublicKey,
                        ["short-id"] = reality.ShortId
                    });
                }
                break;
            default:
                throw new MihomoConfigException("unsupported_protocol", "The selected proxy protocol has no supported runtime configuration.");
        }
        return proxy;
    }

    private static string? TlsServerName(ProxyNode node) =>
        node.ServerName ?? (IPAddress.TryParse(node.Server, out _) ? null : node.Server.TrimEnd('.'));

    private static Dictionary<string, object> BuildDns(string doh)
    {
        var servers = new[] { doh };
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["enable"] = true,
            ["listen"] = "",
            ["ipv6"] = true,
            ["enhanced-mode"] = "redir-host",
            ["prefer-h3"] = false,
            ["respect-rules"] = false,
            ["use-hosts"] = false,
            ["use-system-hosts"] = false,
            ["nameserver"] = servers,
            ["default-nameserver"] = servers,
            ["proxy-server-nameserver"] = servers,
            ["direct-nameserver"] = Array.Empty<string>(),
            ["fallback"] = Array.Empty<string>(),
            ["fallback-filter"] = new Dictionary<string, object> { ["geoip"] = false }
        };
    }

    private static IPAddress CanonicalIp(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static IPAddress RequireUsableAddress(IPAddress? input, string code)
    {
        // Reject scoped addresses before converting IPv4-mapped IPv6 to IPv4.
        if (input is null || input.AddressFamily == AddressFamily.InterNetworkV6 && input.ScopeId != 0)
        {
            throw new MihomoConfigException(code, "A usable, unscoped IP address is required.");
        }
        IPAddress address = CanonicalIp(input);
        byte[] bytes = address.GetAddressBytes();
        bool reserved = address.AddressFamily == AddressFamily.InterNetwork
            ? bytes[0] is 0 or 10 or 127 or >= 224
                || (bytes[0], bytes[1]) is (169, 254) or (192, 168) or (172, >= 16 and <= 31) or (100, >= 64 and <= 127)
            : address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback)
                || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal;
        if (reserved)
        {
            throw new MihomoConfigException(code, "The IP address must be an eligible external endpoint.");
        }
        return address;
    }
}
