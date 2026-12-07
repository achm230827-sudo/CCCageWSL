using System.Text;
using System.Text.Json;
using CCCageWSL.Host;

if (args is ["mihomo", .. var mihomoArguments])
{
    return await MihomoConfigTests.RunAsync(mihomoArguments);
}

if (OperatingSystem.IsWindows() && args is ["mihomo-runtime", var executable, var homeRoot])
{
    return await MihomoRuntimeTests.RunAsync(executable, homeRoot);
}

if (OperatingSystem.IsWindows() && args is ["wsl-business", var businessExecutable, var businessRoot])
{
    return await WslBusinessTests.RunAsync(businessExecutable, businessRoot);
}

if (OperatingSystem.IsWindows() && args is ["wsl-business-dns", var dnsExecutable, var dnsRoot])
{
    return await WslBusinessTests.RunAsync(dnsExecutable, dnsRoot, dns: true);
}

if (OperatingSystem.IsWindows() && args is ["wsl-egress-permit", var permitExecutable, var permitRoot])
{
    return await EgressPolicyTests.RunAsync(permitExecutable, permitRoot);
}

if (OperatingSystem.IsWindows() && args is ["wsl-dns-fault", var faultExecutable, var faultRoot])
{
    return await EgressPolicyTests.RunAsync(faultExecutable, faultRoot, EgressPolicyTests.Mode.DnsFault);
}

if (OperatingSystem.IsWindows() && args is ["wsl-network-faults", var networkExecutable, var networkRoot])
{
    return await EgressPolicyTests.RunAsync(networkExecutable, networkRoot, EgressPolicyTests.Mode.NetworkFaults);
}

if (OperatingSystem.IsWindows() && args is ["wsl-resource-sampling", var resourceExe, var resourceHome, var output, var product, var control])
{
    return await WslResourceTests.RunAsync(resourceExe, resourceHome, output, product, control);
}

if (OperatingSystem.IsWindows() && args is ["wsl-resource-worker", var workerExe, var workerHome])
{
    return await WslResourceTests.RunWorkerAsync(workerExe, workerHome);
}

if (OperatingSystem.IsWindows() && args is ["wsl-business-online", var onlineExecutable, var onlineRoot])
{
    return await WslOnlineAcceptanceTests.RunAsync(onlineExecutable, onlineRoot);
}

if (OperatingSystem.IsWindows() && args is ["wsl-isolation", var isolationExecutable, var isolationRoot])
{
    return await WslOnlineAcceptanceTests.RunAsync(isolationExecutable, isolationRoot, isolation: true);
}

if (OperatingSystem.IsWindows() && args is ["wsl-management-permissions", var managementExecutable, var managementRoot])
{
    return await WslOnlineAcceptanceTests.RunAsync(managementExecutable, managementRoot, isolation: true, management: true);
}

if (OperatingSystem.IsWindows() && args is ["wsl-host-route", var hostRouteExecutable, var hostRouteRoot])
{
    return await WslHostRouteTests.RunAsync(hostRouteExecutable, hostRouteRoot);
}

if (OperatingSystem.IsWindows() && args is ["wsl-directory-authorization", var directoryRun])
{
    return await WslDirectoryAuthorizationTests.RunAsync(directoryRun);
}

if (OperatingSystem.IsWindows() && args is ["wsl-shared-directory", var sharingRun])
{
    return await WslSharedDirectoryTests.RunAsync(sharingRun);
}

if (OperatingSystem.IsWindows() && args is ["wsl-shared-path-boundary", var boundaryRun, var powerShell])
{
    return await WslSharedPathBoundaryTests.RunAsync(boundaryRun, powerShell);
}

if (OperatingSystem.IsWindows() && args is ["wsl-project-workflow", var workflowRun])
{
    return await WslProjectWorkflowTests.RunAsync(workflowRun);
}

if (OperatingSystem.IsWindows() && args is ["wsl-share-recovery", var recoveryRun])
{
    return await WslSharedRecoveryTests.RunAsync(recoveryRun);
}

if (OperatingSystem.IsWindows() && args is ["wsl-coexistence", var coexistenceRun, var productName, var controlName])
{
    return await WslCoexistenceTests.RunAsync(coexistenceRun, productName, controlName);
}

if (OperatingSystem.IsWindows() && args is ["wsl-joint-isolation", var jointExe, var jointRun, var jointProduct, var jointControl])
{
    return await WslJointIsolationTests.RunAsync(jointExe, jointRun, jointProduct, jointControl);
}

if (OperatingSystem.IsWindows() && args is ["bootstrap-network"])
{
    return await BootstrapNetworkTests.RunAsync();
}

if (OperatingSystem.IsWindows() && args is [("serve-workbench-proxy" or "serve-workbench-xhttp" or "serve-workbench-browser" or "serve-workbench-claude") and var workbench])
{
    return await WorkbenchProxyAcceptance.RunAsync(browser: workbench is "serve-workbench-browser" or "serve-workbench-claude",
        claude: workbench == "serve-workbench-claude", xhttp: workbench == "serve-workbench-xhttp");
}

if (args is not [var fixtures])
{
    Console.Error.WriteLine("Provide the P1-06 fixture directory.");
    return 2;
}

int passed = 0;
const string Canary = "fixture-redact-canary";
const string ValidShadowsocks = "{name: node, type: ss, server: ss.p106.example, port: 443, cipher: aes-128-gcm, password: fixture-redact-canary}";
const string ValidTrojan = "{name: tls, type: trojan, server: tls.p106.example, port: 443, password: fixture-redact-canary}";
const string VlessUuid = "1cd16187-c9b5-4cfe-a0ae-9c5d8cf39863";
const string ValidVless = "{name: vless, type: vless, server: vless.p106.example, port: 443, uuid: " + VlessUuid + "}";
const string RealityTls = "tls: true, servername: front.p106.example, client-fingerprint: chrome, ";

void Check(bool condition, string description)
{
    if (!condition)
    {
        throw new InvalidOperationException(description);
    }
}

void Pass(string name, Action test)
{
    test();
    passed++;
    Console.WriteLine($"PASS {name}");
}

static ProxyImportResult Import(string document)
{
    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(document));
    return ProxyConfigImporter.FromSubscription(stream);
}

static string List(params string[] nodes) => "proxies:\n" + string.Join('\n', nodes.Select(node => $"  - {node}")) + "\n";

void Reject(string name, Func<ProxyImportResult> import, string code, string? field = null, int? index = null, bool hasLocation = true)
{
    try
    {
        _ = import();
        throw new InvalidOperationException($"{name} unexpectedly imported nodes.");
    }
    catch (ProxyImportException error)
    {
        var diagnostic = error.Diagnostic;
        Check(diagnostic.Code == code && diagnostic.Field == field && diagnostic.NodeIndex == index, $"{name} returned an unexpected diagnostic. {diagnostic}");
        Check(!hasLocation || diagnostic is { Line: > 0, Column: > 0 }, $"{name} lacks a YAML location.");
        Check(!JsonSerializer.Serialize(diagnostic).Contains(Canary, StringComparison.Ordinal), $"{name} exposed an input value.");
    }
}

Pass("local full YAML imports only typed standalone nodes", () =>
{
    var result = ProxyConfigImporter.FromLocalFile(Path.Combine(fixtures, "local.yaml"));
    Check(result.Nodes.Count == 2 && result.Skipped.Count == 2, "Unexpected local import count.");
    var ss = result.Nodes[0];
    Check(ss is { Name: "合成 SS #1", Protocol: ProxyProtocol.Shadowsocks, Server: "ss.p106.example.", Port: 8388,
        Udp: true, Cipher: "aes-256-gcm", ServerName: null, Password: "fixture-only # password: 6" }, "Unexpected Shadowsocks fields.");
    var trojan = result.Nodes[1];
    Check(trojan is { Name: "fixture-trojan", Protocol: ProxyProtocol.Trojan, Server: "2001:db8::12", Port: 443,
        Udp: false, ServerName: "tls.p106.example", Cipher: null, Password: "fixture-trojan-password" }, "Unexpected Trojan fields.");
    Check(result.Skipped.Select(entry => entry.NodeIndex).SequenceEqual(new int?[] { 3, 4 })
        && result.Skipped.All(entry => entry is { Code: "unsupported_type", Field: "type", Line: > 0, Column: > 0 }),
        "Unsupported protocols require safe diagnostics with their locations.");
    string projection = JsonSerializer.Serialize(result);
    Check(new[] { "fixture-only", "fixture-trojan-password", "fixture-controller-canary", "fixture-token-canary",
        "ignored-node", "unavailable-provider.yaml", "fixture-relay" }.All(marker => !projection.Contains(marker, StringComparison.Ordinal)),
        "Serialization exposed credentials or full configuration metadata.");
});

Pass("subscription UTF-8 BOM, IPv4, IDN and boundary ports", () =>
{
    byte[] body = File.ReadAllBytes(Path.Combine(fixtures, "subscription.yaml"));
    using var input = new MemoryStream([0xef, 0xbb, 0xbf, .. body]);
    var result = ProxyConfigImporter.FromSubscription(input);
    Check(result.Nodes.Count == 2 && result.Skipped.Count == 0, "Unexpected subscription import count.");
    Check(result.Nodes[0] is { Name: "订阅 SS", Server: "192.0.2.23", Port: 1, Protocol: ProxyProtocol.Shadowsocks,
        Cipher: "chacha20-ietf-poly1305", Password: " fixture-subscription-secret ", Udp: false }, "Unexpected subscription SS fields.");
    Check(result.Nodes[1] is { Name: "subscription-tls", Server: "xn--7p0an45a.p106.example", Port: 65535, Udp: true,
        Protocol: ProxyProtocol.Trojan, ServerName: null, Cipher: null }, "Unexpected subscription Trojan fields.");
});

Pass("flow document, arbitrary key order and quoted decimal port", () =>
{
    const string Flow = "{proxies: [{password: 'fixture-secret', port: '443', server: ss.p106.example, cipher: aes-128-gcm, name: proxy, type: ss}]}";
    Check(Import(Flow).Nodes.Single() is { Port: 443, Cipher: "aes-128-gcm", Udp: false }, "Unexpected flow import.");
});

Pass("local chain rejection after a valid node is atomic", () =>
    Reject("local chain", () => ProxyConfigImporter.FromLocalFile(Path.Combine(fixtures, "chained.yaml")), "chained_proxy", "dialer-proxy", 2));

Pass("VLESS standalone TCP, TLS, REALITY and XHTTP fields survive import without credential disclosure", () =>
{
    var result = ProxyConfigImporter.FromLocalFile(Path.Combine(fixtures, "vless.yaml"));
    Check(result.Nodes.Count == 4 && result.Skipped.Count == 0, "The VLESS fixture did not import all variants.");
    Check(result.Nodes[0] is { Protocol: ProxyProtocol.Vless, Vless: { Tls: false, Reality: null }, Password: null }
        && result.Nodes[0].Vless!.Uuid == Guid.Parse(VlessUuid), "Minimal VLESS TCP must use a UUID and default to no TLS.");
    Check(result.Nodes[1] is { Server: "tls.p106.example.", Vless: { Tls: true }, ServerName: null }, "Unexpected VLESS TLS fields.");
    Check(result.Nodes[2] is { ServerName: "front.p106.example", Udp: true, Vless: { Tls: true, Flow: "xtls-rprx-vision",
        PacketEncoding: "xudp", ClientFingerprint: "chrome", Reality.ShortId: "00010203" } }, "Unexpected VLESS REALITY fields.");
    Check(result.Nodes[3] is { ServerName: "front.p106.example", Udp: true, Vless: { Tls: true,
        Xhttp: { Path: "/fixture-xhttp", Mode: "stream-one", Host: null } } }, "Unexpected VLESS XHTTP fields.");
    Check(!JsonSerializer.Serialize(result).Contains(VlessUuid, StringComparison.Ordinal), "Serialization exposed a VLESS UUID.");
});

Pass("VLESS XHTTP defaults and a separate HTTP authority", () =>
{
    Check(Import(List(ValidVless.Insert(1, "network: xhttp, "))).Nodes.Single() is
        { Vless.Xhttp: { Path: "/", Mode: "auto", Host: null } }, "XHTTP defaults were not preserved.");
    Check(Import(List(ValidVless.Insert(1, "network: xhttp, xhttp-opts: {host: EDGE.P106.EXAMPLE, mode: stream-up}, ")))
        .Nodes.Single() is { Vless.Xhttp: { Path: "/", Mode: "stream-up", Host: "edge.p106.example" } },
        "The XHTTP HTTP authority was not validated and preserved.");
});

Pass("mixed subscription retains VLESS and existing protocols while skipping other types", () =>
{
    var result = Import(List(ValidVless, "{type: vmess}", ValidShadowsocks, ValidTrojan));
    Check(result.Nodes.Select(node => node.Protocol).SequenceEqual([ProxyProtocol.Vless, ProxyProtocol.Shadowsocks, ProxyProtocol.Trojan])
        && result.Skipped.Single().NodeIndex == 2, "Unexpected mixed subscription result.");
});

var invalid = new (string Name, string Document, string Code, string? Field, int? NodeIndex, bool HasLocation)[]
{
    ("empty document", "# comment\n", "empty_document", null, null, false),
    ("malformed YAML", "proxies: [{password: \"fixture-redact-canary", "invalid_yaml", null, null, true),
    ("malformed Unicode escape", List(ValidShadowsocks.Replace("fixture-redact-canary", "\"\\uD800\"")),
        "invalid_yaml", null, null, true),
    ("sequence at document root", "[{type: ss}]", "invalid_root", null, null, true),
    ("URI subscription payload", "ss://fixture-redact-canary", "invalid_root", null, null, true),
    ("proxy provider cannot supply nodes", "proxy-providers: {synthetic: {type: file, path: fixture-redact-canary}}",
        "missing_proxies", null, null, true),
    ("wrong type for proxies", "proxies: {type: ss}", "invalid_proxies", "proxies", null, true),
    ("empty proxies list", "proxies: []", "no_supported_nodes", "proxies", null, true),
    ("unsupported-only list", List("{type: direct}", "{type: reject}", "{type: relay}", "{type: dns}"),
        "no_supported_nodes", "proxies", null, true),
    ("scalar proxy item", "proxies: [ss]", "invalid_node", null, 1, true),
    ("duplicate top-level key", List(ValidShadowsocks) + List(ValidTrojan), "duplicate_key", null, null, true),
    ("duplicate node field", List(ValidShadowsocks.Insert(1, "port: 444, ")), "duplicate_key", null, 1, true),
    ("case-insensitive duplicate names", List(ValidShadowsocks, ValidTrojan.Replace("name: tls", "name: NODE")),
        "duplicate_name", "name", 2, true),
    ("missing password", List(ValidShadowsocks.Replace(", password: fixture-redact-canary", "")),
        "missing_field", "password", 1, true),
    ("missing type", List("{name: fixture-redact-canary}"), "missing_field", "type", 1, true),
    ("empty password", List(ValidShadowsocks.Replace("fixture-redact-canary", "''")), "invalid_value", "password", 1, true),
    ("null password", List(ValidShadowsocks.Replace("fixture-redact-canary", "null")), "invalid_value", "password", 1, true),
    ("structured password", List(ValidShadowsocks.Replace("fixture-redact-canary", "[fixture-redact-canary]")),
        "invalid_value", "password", 1, true),
    ("unsupported cipher", List(ValidShadowsocks.Replace("aes-128-gcm", "none")), "unsupported_cipher", "cipher", 1, true),
    ("ambiguous UDP boolean", List(ValidShadowsocks.Insert(1, "udp: yes, ")), "invalid_value", "udp", 1, true),
    ("TLS certificate verification required", List(ValidTrojan.Insert(1, "skip-cert-verify: true, ")),
        "certificate_verification_required", "skip-cert-verify", 1, true),
    ("unsupported Trojan transport", List(ValidTrojan.Insert(1, "network: ws, ")), "unsupported_transport", "network", 1, true),
    ("invalid TLS SNI", List(ValidTrojan.Insert(1, "sni: 192.0.2.25, ")), "invalid_server_name", "sni", 1, true),
    ("missing VLESS UUID", List(ValidVless.Replace(", uuid: " + VlessUuid, "")), "missing_field", "uuid", 1, true),
    ("malformed VLESS UUID", List(ValidVless.Replace(VlessUuid, Canary)), "invalid_uuid", "uuid", 1, true),
    ("VLESS TLS verification cannot be disabled", List(ValidVless.Insert(1, "skip-cert-verify: true, ")),
        "certificate_verification_required", "skip-cert-verify", 1, true),
    ("unsupported VLESS transport", List(ValidVless.Insert(1, "network: ws, ")), "unsupported_transport", "network", 1, true),
    ("XHTTP options require XHTTP transport", List(ValidVless.Insert(1, "xhttp-opts: {}, ")),
        "invalid_transport_option", "xhttp-opts", 1, true),
    ("XHTTP rejects a separate downloader after a valid node", List(ValidShadowsocks, ValidVless.Insert(1,
        $"network: xhttp, xhttp-opts: {{download-settings: {{server: {Canary}}}}}, ")), "unsupported_option", "xhttp-opts", 2, true),
    ("XHTTP rejects imported headers", List(ValidVless.Insert(1, $"network: xhttp, xhttp-opts: {{headers: {{Host: {Canary}}}}}, ")),
        "unsupported_option", "xhttp-opts", 1, true),
    ("XHTTP rejects an alternate absolute URL in path", List(ValidVless.Insert(1, $"network: xhttp, xhttp-opts: {{path: 'https://{Canary}.test/'}}, ")),
        "invalid_xhttp_path", "xhttp-opts.path", 1, true),
    ("XHTTP rejects an authority in path", List(ValidVless.Insert(1, $"network: xhttp, xhttp-opts: {{path: '//{Canary}.test/'}}, ")),
        "invalid_xhttp_path", "xhttp-opts.path", 1, true),
    ("XHTTP rejects a URI in host", List(ValidVless.Insert(1, $"network: xhttp, xhttp-opts: {{host: 'https://{Canary}.test/'}}, ")),
        "invalid_xhttp_host", "xhttp-opts.host", 1, true),
    ("XHTTP rejects an unsupported mode", List(ValidVless.Insert(1, $"network: xhttp, xhttp-opts: {{mode: {Canary}}}, ")),
        "invalid_xhttp_mode", "xhttp-opts.mode", 1, true),
    ("XHTTP rejects duplicate options", List(ValidVless.Insert(1, "network: xhttp, xhttp-opts: {mode: auto, mode: stream-one}, ")),
        "duplicate_key", "xhttp-opts", 1, true),
    ("VLESS chaining after a valid node is atomic", List(ValidShadowsocks, ValidVless.Insert(1, $"dialer-proxy: {Canary}, ")),
        "chained_proxy", "dialer-proxy", 2, true),
    ("VLESS Vision requires TLS", List(ValidVless.Insert(1, "flow: xtls-rprx-vision, ")), "tls_required", "tls", 1, true),
    ("VLESS REALITY requires TLS", List(ValidVless.Insert(1, "reality-opts: {}, ")), "tls_required", "tls", 1, true),
    ("VLESS REALITY requires a client fingerprint", List(ValidVless.Insert(1, "tls: true, servername: front.p106.example, reality-opts: {}, ")),
        "missing_field", "client-fingerprint", 1, true),
    ("VLESS REALITY rejects unknown nested options", List(ValidVless.Insert(1, RealityTls + $"reality-opts: {{target: {Canary}}}, ")),
        "unsupported_option", "reality-opts", 1, true),
    ("VLESS REALITY rejects nested keys", List(ValidVless.Insert(1, RealityTls + "reality-opts: {public-key: {value: secret}}, ")),
        "invalid_value", "reality-opts", 1, true),
    ("VLESS REALITY rejects invalid key", List(ValidVless.Insert(1, RealityTls + $"reality-opts: {{public-key: {Canary}}}, ")),
        "invalid_reality_key", "reality-opts.public-key", 1, true),
    ("VLESS REALITY rejects invalid short ID", List(ValidVless.Insert(1, RealityTls
        + "reality-opts: {public-key: AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8, short-id: abc}, ")),
        "invalid_reality_short_id", "reality-opts.short-id", 1, true),
    ("unknown per-node option", List(ValidShadowsocks.Insert(1, "fixture-redact-canary: true, ")), "unsupported_option", null, 1, true),
    ("node-level plugin", List(ValidShadowsocks.Insert(1, "plugin: obfs, ")), "unsupported_option", null, 1, true),
    ("root merge key", "shared: &shared {proxies: []}\n<<: *shared\n" + List(ValidShadowsocks),
        "unsupported_yaml_feature", null, null, true),
    ("node merge key", "shared: &shared {dialer-proxy: fixture-redact-canary}\n" + List(ValidShadowsocks.Insert(1, "<<: *shared, ")),
        "unsupported_yaml_feature", null, 1, true),
    ("node alias", $"shared: &shared {ValidShadowsocks}\n" + List("*shared"), "unsupported_yaml_feature", null, 1, true),
    ("anchored proxies list", "proxies: &shared []", "unsupported_yaml_feature", "proxies", null, true),
    ("explicit scalar tag", List(ValidShadowsocks.Replace("fixture-redact-canary", "!fixture fixture-redact-canary")),
        "unsupported_yaml_feature", "password", 1, true),
    ("multiple YAML documents", List(ValidShadowsocks) + "---\n" + List(ValidTrojan), "multiple_documents", null, null, true),
    ("deep ignored configuration", List(ValidShadowsocks) + $"ignored: {new string('[', 65)}0{new string(']', 65)}",
        "yaml_too_deep", null, null, true),
    ("too many YAML proxy entries", List(Enumerable.Repeat("{type: vmess}", 4097).ToArray()),
        "too_many_nodes", null, 4097, true)
};
foreach (var test in invalid)
{
    Pass(test.Name, () => Reject(test.Name, () => Import(test.Document), test.Code, test.Field, test.NodeIndex, test.HasLocation));
}

foreach (string value in new[] { "0", "65536", "100000", "0x1bb", "0443", "-443", "443.0" })
{
    Pass($"invalid port {value}", () =>
        Reject("decimal port", () => Import(List(ValidShadowsocks.Replace("port: 443", $"port: {value}"))), "invalid_port", "port", 1));
}

foreach (string value in new[] { "https://ss.p106.example", "ss.p106.example:8388", "192.0.2", "[fe80::1%7]",
    "999.192.0.2", "[2001:db8::12]:443", "2001:db8::12/64" })
{
    Pass($"invalid endpoint {value}", () =>
        Reject("endpoint syntax", () => Import(List(ValidShadowsocks.Replace("ss.p106.example", $"\"{value}\""))), "invalid_server", "server", 1));
}

foreach (string value in new[] { "direct", "COMPATIBLE", "Global" })
{
    Pass($"reserved name {value}", () =>
        Reject("reserved policy name", () => Import(List(ValidShadowsocks.Replace("name: node", $"name: {value}"))), "invalid_name", "name", 1));
}

Pass("invalid UTF-8", () =>
{
    using var input = new MemoryStream([0x70, 0xff, 0x80]);
    Reject("invalid UTF-8", () => ProxyConfigImporter.FromSubscription(input), "invalid_encoding", hasLocation: false);
});

Pass("exact YAML byte limit and one byte over", () =>
{
    string start = List(ValidShadowsocks) + "#";
    string exact = start.PadRight(ProxyConfigImporter.MaxYamlBytes, 'x');
    Check(Import(exact).Nodes.Count == 1, "Failed to accept a document at the input byte limit.");
    Reject("oversized input", () => Import(exact + "x"), "input_too_large", hasLocation: false);
});

Console.WriteLine($"PASS {passed} proxy import cases");
return 0;
