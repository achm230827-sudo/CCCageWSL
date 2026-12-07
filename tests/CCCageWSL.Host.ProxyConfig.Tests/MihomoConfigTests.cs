using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using CCCageWSL.Host;
using YamlDotNet.RepresentationModel;

internal static class MihomoConfigTests
{
    private const string Alias = "CCCAGE-SELECTED";
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length is not (1 or 3))
        {
            Console.Error.WriteLine("Provide the P1-06 fixture directory and optionally the verified Mihomo executable and test home.");
            return 2;
        }

        string fullConfig = Path.Combine(args[0], "local.yaml");
        ProxyImportResult catalog = ProxyConfigImporter.FromLocalFile(fullConfig);
        ProxyNode shadowsocks = catalog.Nodes[0], trojan = catalog.Nodes[1];
        var settings = new MihomoHostSettings(29180, 29181, IPAddress.Parse("192.0.2.53"));
        var ssEndpoint = new MihomoProxyEndpoint(shadowsocks, IPAddress.Parse("198.51.100.42"), shadowsocks.Port);
        var trojanEndpoint = new MihomoProxyEndpoint(trojan, IPAddress.Parse("2001:db8::12"), trojan.Port);
        MihomoRuntimeConfig ss = MihomoRuntimeConfig.Generate(catalog, shadowsocks, ssEndpoint, settings);
        MihomoRuntimeConfig tls = MihomoRuntimeConfig.Generate(catalog, trojan, trojanEndpoint, settings);
        int passed = 0;

        void Pass(string label, Action test)
        {
            test();
            passed++;
            Console.WriteLine($"PASS {label}");
        }

        Pass("Shadowsocks is the only outbound, source directives are discarded", () =>
        {
            VerifyConfig(ss, shadowsocks, "ss", "198.51.100.42", "https://192.0.2.53/dns-query", settings);
            string yaml = Utf8.GetString(ss.Yaml.Span);
            Check(new[] { "fixture-token-canary", "fixture-controller-canary", "fixture-relay",
                "fixture-trojan-password", "ss.p106.example", "fixture-extension" }
                .All(marker => !yaml.Contains(marker, StringComparison.OrdinalIgnoreCase)),
                "Runtime YAML contains unselected node data or source directives.");
        });
        Pass("Trojan literal IPv6, SNI and UDP-disabled rejection rule", () =>
        {
            var node = VerifyConfig(tls, trojan, "trojan", "2001:db8::12", "https://192.0.2.53/dns-query", settings);
            Check(Text(node, "sni") == "tls.p106.example" && Text(node, "network") == "tcp"
                && Text(node, "skip-cert-verify") == "false", "Trojan must keep its SNI and TLS verification.");
        });

        const string HostnameTrojan = """
            proxies:
              - name: fixture-hostname
                type: trojan
                server: EDGE.P107.EXAMPLE.
                port: 443
                password: "fixture-🧪 # MATCH,DIRECT"
            """;
        using var hostnameBody = new MemoryStream(Utf8.GetBytes(HostnameTrojan));
        ProxyImportResult hostnameCatalog = ProxyConfigImporter.FromSubscription(hostnameBody);
        ProxyNode hostnameNode = hostnameCatalog.Nodes.Single();
        var hostnameEndpoint = new MihomoProxyEndpoint(hostnameNode, IPAddress.Parse("203.0.113.17"), hostnameNode.Port);
        var ipv6DnsSettings = settings with { DnsAddress = IPAddress.Parse("2001:db8::53") };
        MihomoRuntimeConfig hostname = MihomoRuntimeConfig.Generate(hostnameCatalog, hostnameNode, hostnameEndpoint, ipv6DnsSettings);
        Pass("bound hostname, original TLS name, IPv6 DoH and quoted credential", () =>
        {
            var node = VerifyConfig(hostname, hostnameNode, "trojan", "203.0.113.17", "https://[2001:db8::53]/dns-query", ipv6DnsSettings);
            Check(Text(node, "sni") == "edge.p107.example", "Replacing the server with an IP must preserve TLS name verification.");
        });
        var vlessCatalog = ProxyConfigImporter.FromLocalFile(Path.Combine(args[0], "vless.yaml"));
        var mixedCatalog = new ProxyImportResult([.. catalog.Nodes, .. vlessCatalog.Nodes], []);
        var vlessConfigs = new List<MihomoRuntimeConfig>();
        string[] addresses = ["192.0.2.81", "203.0.113.18", "2001:db8::82", "203.0.113.19"];
        for (int index = 0; index < addresses.Length; index++)
        {
            var selected = vlessCatalog.Nodes[index];
            string address = addresses[index];
            var config = MihomoRuntimeConfig.Generate(mixedCatalog, selected,
                new(selected, IPAddress.Parse(address), selected.Port), settings);
            vlessConfigs.Add(config);
            Pass($"{selected.Name} uses only its verified endpoint and the fixed DoH route", () =>
            {
                var node = VerifyConfig(config, selected, "vless", address, "https://192.0.2.53/dns-query", settings);
                var options = selected.Vless!;
                Check(Text(node, "network") == (options.Xhttp is null ? "tcp" : "xhttp") && Text(node, "tls") == (options.Tls ? "true" : "false")
                    && Text(node, "skip-cert-verify") == "false", "Unexpected VLESS transport or TLS settings.");
                if (options.Reality is { } reality)
                {
                    var output = (YamlMappingNode)node["reality-opts"];
                    Check(Text(node, "servername") == "front.p106.example" && Text(node, "flow") == "xtls-rprx-vision"
                        && Text(node, "packet-encoding") == "xudp" && Text(node, "client-fingerprint") == "chrome"
                        && Text(output, "public-key") == reality.PublicKey && Text(output, "short-id") == "00010203",
                        "VLESS REALITY or Vision settings were not preserved.");
                }
                else if (options.Xhttp is { } xhttp)
                {
                    var output = (YamlMappingNode)node["xhttp-opts"];
                    Check(Text(node, "servername") == "front.p106.example" && Text(output, "host") == "front.p106.example"
                        && Text(output, "path") == xhttp.Path && Text(output, "mode") == xhttp.Mode && output.Children.Count == 3,
                        "The verified IP must own the XHTTP connection while the HTTP authority and TLS name are preserved.");
                }
                else if (options.Tls)
                {
                    Check(Text(node, "servername") == "tls.p106.example", "VLESS TLS must still authenticate the original hostname.");
                }
            });
        }
        Pass("generated controller and business credentials remain independent and out of summaries", () =>
        {
            Check(ss.ControllerSecret != tls.ControllerSecret && ss.GatewayPassword != tls.GatewayPassword,
                "Generated configurations unexpectedly share credentials.");
            Check(JsonSerializer.Serialize(ss) == "{}", "Serializing the result object exposed a credential.");
        });
        Pass("exact generated bytes verified", () =>
        {
            ss.VerifyCandidate(ss.Yaml.Span);
            tls.VerifyCandidate(tls.Yaml.Span);
        });
        Pass("a prior generation cannot pass verification for the current one", () =>
            Reject("config_mismatch", () => tls.VerifyCandidate(ss.Yaml.Span)));

        var mutations = new (string Label, Action<YamlMappingNode> Modify, bool? AcceptedByCore)[]
        {
            ("implicit DIRECT without any rules", root => root.Children.Remove(new YamlScalarNode("rules")), null),
            ("implicit DIRECT when the UDP-capable REJECT tail is absent", root => Set(root, "rules", Sequence($"MATCH,{Alias}")), true),
            ("explicit DIRECT", root => Set(root, "rules", Sequence("MATCH,DIRECT")), null),
            ("direct mode", root => Set(root, "mode", new YamlScalarNode("direct")), null),
            ("global mode", root => Set(root, "mode", new YamlScalarNode("global")), null),
            ("COMPATIBLE route", root => Set(root, "rules", Sequence("MATCH,COMPATIBLE")), true),
            ("filtered empty group with implicit fallback", root => AddEmptyGroup(root, null), true),
            ("filtered empty group with explicit DIRECT fallback", root => AddEmptyGroup(root, "DIRECT"), null),
            ("missing rule reference", root => Set(root, "rules", Sequence("MATCH,fixture-missing")), false),
            ("chained outbound reference", root => Set(OnlyNode(root), "dialer-proxy", new YamlScalarNode("fixture-other")), null),
            ("DNS upstream without the selected proxy", root => Set((YamlMappingNode)root["dns"], "nameserver",
                Sequence("https://192.0.2.53/dns-query")), null),
            ("DNS unknown route", root => Set((YamlMappingNode)root["dns"], "nameserver",
                Sequence("https://192.0.2.53/dns-query#fixture-missing")), null),
            ("DNS system fallback", root => Set((YamlMappingNode)root["dns"], "fallback", Sequence("system://")), null),
            ("empty controller CORS origins", root => Set((YamlMappingNode)root["external-controller-cors"],
                "allow-origins", Sequence()), null),
            ("non-loopback controller", root => Set(root, "external-controller", new YamlScalarNode("0.0.0.0:29181")), null)
        };
        foreach (var mutation in mutations)
        {
            byte[] changed = Mutate(tls, mutation.Modify);
            Pass($"refused {mutation.Label}", () => Reject("config_mismatch", () => tls.VerifyCandidate(changed)));
        }

        var freshCatalog = ProxyConfigImporter.FromLocalFile(fullConfig);
        Pass("empty list produces no configuration",
            () => RejectGeneration("empty_node_list", new([], []), shadowsocks, ssEndpoint, settings));
        Pass("a manually selected node is required",
            () => RejectGeneration("selection_required", catalog, null, null, settings));
        Pass("deleting the selected node cannot select the remaining node",
            () => RejectGeneration("selected_node_missing", new([trojan], []), shadowsocks, ssEndpoint, settings));
        Pass("a replacement with the same name cannot inherit selection",
            () => RejectGeneration("selected_node_missing", freshCatalog, shadowsocks, ssEndpoint, settings));
        Pass("another node's approved address cannot be used",
            () => RejectGeneration("endpoint_mismatch", catalog, shadowsocks, trojanEndpoint, settings));
        Pass("missing endpoint binding fails",
            () => RejectGeneration("endpoint_mismatch", catalog, shadowsocks, null, settings));
        Pass("approved endpoint port mismatch fails",
            () => RejectGeneration("endpoint_mismatch", catalog, shadowsocks, ssEndpoint with { Port = 443 }, settings));
        Pass("approved endpoint literal address mismatch fails",
            () => RejectGeneration("endpoint_mismatch", catalog, trojan, trojanEndpoint with { Address = IPAddress.Parse("2001:db8::13") }, settings));
        Pass("network policy rejects a loopback proxy endpoint",
            () => RejectGeneration("invalid_proxy_address", catalog, shadowsocks, ssEndpoint with { Address = IPAddress.IPv6Loopback }, settings));
        Pass("unusable DNS cannot open a fallback",
            () => RejectGeneration("invalid_dns_address", catalog, shadowsocks, ssEndpoint, settings with { DnsAddress = IPAddress.Any }));
        Pass("conflicting listener ports produce no configuration",
            () => RejectGeneration("invalid_listener_ports", catalog, shadowsocks, ssEndpoint, settings with { ControllerPort = settings.ProxyPort }));

        var unsupported = new ProxyNode("fixture", (ProxyProtocol)99, shadowsocks.Server, shadowsocks.Port, "fixture", false);
        Pass("unsupported protocol produces no configuration",
            () => RejectGeneration("unsupported_protocol", new([unsupported], []), unsupported, ssEndpoint with { Node = unsupported }, settings));
        var malformed = new ProxyNode("fixture", ProxyProtocol.Shadowsocks, shadowsocks.Server, shadowsocks.Port,
            "fixture-generation-canary\uD800", false, cipher: "aes-128-gcm");
        Pass("serialization failure produces no configuration",
            () => RejectGeneration("serialization_failed", new([malformed], []), malformed, ssEndpoint with { Node = malformed }, settings));

        Console.WriteLine($"PASS {passed} controlled configuration cases");
        if (args.Length == 3)
        {
            await VerifyWithMihomoAsync(args[1], args[2], ss.Yaml, "generated Shadowsocks", accepted: true);
            await VerifyWithMihomoAsync(args[1], args[2], tls.Yaml, "generated Trojan IPv6", accepted: true);
            await VerifyWithMihomoAsync(args[1], args[2], hostname.Yaml, "generated Trojan with hostname and Unicode credential", accepted: true);
            foreach (var config in vlessConfigs)
            {
                await VerifyWithMihomoAsync(args[1], args[2], config.Yaml, config.Selected.Name, accepted: true);
            }
            foreach (var mutation in mutations)
            {
                if (mutation.AcceptedByCore is bool accepted)
                {
                    await VerifyWithMihomoAsync(args[1], args[2], Mutate(tls, mutation.Modify), mutation.Label, accepted);
                }
            }
        }
        return 0;
    }

    private static YamlMappingNode VerifyConfig(
        MihomoRuntimeConfig config, ProxyNode selected, string protocol, string address, string dnsUri, MihomoHostSettings settings)
    {
        var root = (YamlMappingNode)Parse(config.Yaml.Span).Documents.Single().RootNode;
        var node = OnlyNode(root);
        Check(Text(node, "name") == Alias && Text(node, "type") == protocol && Text(node, "server") == address
            && Text(node, "port") == selected.Port.ToString()
            && Text(node, "udp") == (selected.Udp ? "true" : "false"), "Runtime YAML did not preserve the verified selected node.");
        Check(protocol == "vless"
            ? Text(node, "uuid") == selected.Vless!.Uuid.ToString("D") && !node.Children.ContainsKey(new YamlScalarNode("password"))
            : Text(node, "password") == selected.Password, "Runtime YAML did not preserve the selected node credential.");
        if (protocol == "ss")
        {
            Check(Text(node, "cipher") == selected.Cipher, "Runtime YAML did not preserve the supported cipher.");
        }
        Check(Text(root, "mode") == "rule"
            && SequenceValues(root, "rules").SequenceEqual(new[] { $"MATCH,{Alias}", "MATCH,REJECT" })
            && new[] { "proxy-groups", "proxy-providers", "rule-providers", "sub-rules", "listeners", "tun" }
                .All(key => !root.Children.ContainsKey(new YamlScalarNode(key))),
            "An unexpected route or group is present.");
        Check(Text(root, "bind-address") == "127.0.0.1" && Text(root, "allow-lan") == "false"
            && Text(root, "mixed-port") == settings.ProxyPort.ToString()
            && Text(root, "external-controller") == $"127.0.0.1:{settings.ControllerPort}"
            && Text(root, "secret") == config.ControllerSecret && config.ControllerSecret.Length == 64
            && config.GatewayPassword.Length == 64 && config.ControllerSecret != config.GatewayPassword
            && SequenceValues(root, "authentication").SequenceEqual(new[] { $"{MihomoRuntimeConfig.GatewayUser}:{config.GatewayPassword}" })
            && !SequenceValues(root, "skip-auth-prefixes").Any(),
            "The loopback interfaces or credentials do not match the product settings.");
        var cors = (YamlMappingNode)root["external-controller-cors"];
        Check(Text(cors, "allow-private-network") == "false"
            && SequenceValues(cors, "allow-origins").SequenceEqual(new[] { $"http://127.0.0.1:{settings.ControllerPort}" }),
            "The controller unexpectedly advertises cross-origin access.");
        var profile = (YamlMappingNode)root["profile"];
        Check(Text(profile, "store-selected") == "false" && Text(profile, "store-fake-ip") == "false",
            "Runtime YAML could restore selection or DNS state.");
        var dns = (YamlMappingNode)root["dns"];
        Check(Text(dns, "enable") == "true" && Text(dns, "listen") == "" && Text(dns, "use-hosts") == "false"
            && Text(dns, "use-system-hosts") == "false" && Text(dns, "respect-rules") == "false"
            && !SequenceValues(dns, "fallback").Any() && !SequenceValues(dns, "direct-nameserver").Any()
            && new[] { "nameserver", "default-nameserver", "proxy-server-nameserver" }
                .All(key => SequenceValues(dns, key).SequenceEqual(new[] { $"{dnsUri}#{Alias}" })),
            "A resolver, bootstrap or fallback can bypass the selected proxy.");
        return node;
    }

    private static void RejectGeneration(
        string code, ProxyImportResult catalog, ProxyNode? selected, MihomoProxyEndpoint? endpoint, MihomoHostSettings settings)
    {
        MihomoRuntimeConfig? result = null;
        Reject(code, () => result = MihomoRuntimeConfig.Generate(catalog, selected, endpoint, settings));
        Check(result is null, "A failed generation returned a configuration.");
    }

    private static void Reject(string code, Action action)
    {
        try
        {
            action();
        }
        catch (MihomoConfigException error)
        {
            Check(error.Code == code, $"Expected {code}, got {error.Code}.");
            Check(!error.ToString().Contains("fixture-generation-canary", StringComparison.Ordinal),
                "Generation diagnostics exposed a source credential.");
            return;
        }
        throw new InvalidOperationException($"Expected {code}, but the operation succeeded.");
    }

    private static void AddEmptyGroup(YamlMappingNode root, string? fallback)
    {
        var group = new YamlMappingNode
        {
            { "name", "fixture-filtered-empty" },
            { "type", "select" },
            { "include-all-proxies", "true" },
            { "filter", "^fixture-no-match$" }
        };
        if (fallback is not null)
        {
            group.Add("empty-fallback", fallback);
        }
        Set(root, "proxy-groups", new YamlSequenceNode(group));
        Set(root, "rules", Sequence("MATCH,fixture-filtered-empty"));
    }

    private static YamlStream Parse(ReadOnlySpan<byte> yaml)
    {
        using var reader = new StringReader(Utf8.GetString(yaml));
        var stream = new YamlStream();
        stream.Load(reader);
        return stream;
    }

    private static byte[] Mutate(MihomoRuntimeConfig config, Action<YamlMappingNode> mutate)
    {
        var stream = Parse(config.Yaml.Span);
        mutate((YamlMappingNode)stream.Documents.Single().RootNode);
        using var writer = new StringWriter();
        stream.Save(writer, assignAnchors: false);
        return Utf8.GetBytes(writer.ToString());
    }

    private static YamlMappingNode OnlyNode(YamlMappingNode root) => (YamlMappingNode)((YamlSequenceNode)root["proxies"]).Children.Single();

    private static string? Text(YamlMappingNode map, string key) => ((YamlScalarNode)map[key]).Value;

    private static IEnumerable<string?> SequenceValues(YamlMappingNode map, string key) =>
        ((YamlSequenceNode)map[key]).Children.Cast<YamlScalarNode>().Select(value => value.Value);

    private static YamlSequenceNode Sequence(params string[] values) => new(values.Select(value => new YamlScalarNode(value)));

    private static void Set(YamlMappingNode node, string key, YamlNode value) => node.Children[new YamlScalarNode(key)] = value;

    private static async Task VerifyWithMihomoAsync(
        string executable, string home, ReadOnlyMemory<byte> yaml, string label, bool accepted)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = home,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string value in new[] { "-t", "-d", home, "-f", "-" })
        {
            start.ArgumentList.Add(value);
        }
        using var process = Process.Start(start) ?? throw new IOException("Could not run the pinned Mihomo config checker.");
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        await using (var input = process.StandardInput.BaseStream)
        {
            await input.WriteAsync(yaml);
        }
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (TimeoutException)
        {
            process.Kill();
            throw;
        }
        string log = $"{await output}\n{await error}";
        bool expected = accepted
            ? process.ExitCode == 0 && log.Contains("test is successful", StringComparison.Ordinal)
            : process.ExitCode == 1 && log.Contains("configuration test failed", StringComparison.Ordinal)
                && log.Contains("fixture-missing", StringComparison.Ordinal);
        if (!expected)
        {
            throw new InvalidOperationException($"Mihomo -t returned unexpected result for {label} (exit {process.ExitCode}).\n{log}");
        }
        Console.WriteLine($"PASS Mihomo -t {label} (exit {process.ExitCode})");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
