using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using CCCageWSL.Host;
using CCCageWSL.Management;

[SupportedOSPlatform("windows")]
internal static class WorkbenchProxyAcceptance
{
    private const string PathAndQuery = "/p305?token=fixture-p305-url-secret";
    private const string FirstPassword = "fixture-p305-peer-a-secret";
    private static readonly Guid FirstUuid = Guid.Parse("5eaefded-850b-4fde-8cdc-3fa42781b70b");
    private const string SecondPassword = "fixture-p305-peer-b-secret";
    private const string ClosedBrowserHost = "closed.p307.test";

    internal static async Task<int> RunAsync(bool browser = false, bool claude = false, bool xhttp = false)
    {
        try
        {
            await ServeAsync(browser, claude, xhttp);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Workbench acceptance fixture stopped ({error.GetType().Name}).");
            return 1;
        }
    }

    private static async Task ServeAsync(bool browser, bool claude, bool xhttp)
    {
        using var shutdown = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var token = shutdown.Token;
        var owner = ManagementIdentity.ReadCurrentHost().User;
        string repository = Directory.GetCurrentDirectory();
        string executable = Path.Combine(repository, ".artifacts", "P1-07", "mihomo.exe");
        string home = Path.Combine(repository, ".runtime", "P3-05", "test-peers");
        using var root = BootstrapNetworkTests.CreateRoot();
        string[] siteNames = claude ? ["signin.p308.test", ClosedBrowserHost]
            : browser ? ["origin.p307.test", "assets.p307.test", ClosedBrowserHost] : [];
        using var leaf = BootstrapNetworkTests.CreateLeaf(root, IPAddress.Loopback, siteNames);
        await using var doh = new DohFixture(leaf, allowUnlisted: browser);
        await using var echo = new MihomoRuntimeTests.EchoProbe();
        var authorization = claude ? new WorkbenchClaudeFixture() : null;
        await using var site = browser
            ? new BootstrapNetworkTests.HttpsFixture(leaf,
                authorization is null ? BrowserPage : path => path == "/image.png" ? BrowserPage(path) : authorization.Page(path),
                browserPage: true) : null;
        using var refused = MihomoRuntimeTests.Reserve();
        var (first, second) = ChooseNodes(vless: !browser, xhttp: xhttp);
        ushort[] allowed = site is null ? [doh.Port] : [doh.Port, (ushort)site.Port];
        await using var peerA = await MihomoRuntimeTests.StartPeerAsync(executable, home, owner, first, echo.Port, token, allowed);
        await using var peerB = await MihomoRuntimeTests.StartPeerAsync(executable, home, owner, second, echo.Port, token, allowed);

        int revision = 1;
        await using var subscription = new BootstrapNetworkTests.HttpsFixture(leaf, path =>
            path == PathAndQuery ? Subscription(Volatile.Read(ref revision), first, second) : null);
        var bootstrap = new BootstrapNetwork((name, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            Check(name == BootstrapNetworkTests.Subscription + ".", "An unexpected bootstrap name was queried.");
            return Task.FromResult<IPAddress[]>([DohFixture.ExternalV4]);
        }, () => [], (address, ct) =>
        {
            Check(address.Port == subscription.Port && address.Address.Equals(DohFixture.ExternalV4),
                "An unexpected address reached the subscription dialer.");
            return BootstrapNetwork.ConnectSocketAsync(new IPEndPoint(IPAddress.Loopback, subscription.Port), ct);
        }, root);

        var businessEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBusiness = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int businessUnavailable = 0;
        int businessVerified = 0;
        async Task VerifyBusiness(MihomoGateway gateway, CancellationToken cancellation)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            int port = Volatile.Read(ref businessUnavailable) == 0 ? echo.Port : MihomoRuntimeTests.Port(refused);
            using (var socket = await gateway.OpenTcpAsync(new IPEndPoint(IPAddress.Loopback, port), deadline.Token))
            using (var stream = new NetworkStream(socket, ownsSocket: false))
            {
                byte[] payload = "workbench business check"u8.ToArray();
                byte[] reply = new byte[payload.Length];
                await stream.WriteAsync(payload, deadline.Token);
                await stream.ReadExactlyAsync(reply, deadline.Token);
                Check(reply.AsSpan().SequenceEqual(payload), "The business check did not reach its echo endpoint.");
            }
            Interlocked.Increment(ref businessVerified);
            businessEntered.TrySetResult();
            await releaseBusiness.Task.WaitAsync(cancellation);
        }

        var fixture = new WorkbenchEgressFixture(doh.AsUpstream(root), new("lease-check.p112.test", DohFixture.ExternalV4),
            VerifyBusiness, target => target.Equals(WslBusinessSession.FixtureTarget) ? new(IPAddress.Loopback, echo.Port)
                : claude && target.Address.Equals(DohFixture.ExternalV4) && target.Port == 7443
                    ? new(IPAddress.Loopback, echo.Port)
                : site is not null && target.Address.Equals(DohFixture.ExternalV4) && target.Port == 443
                    ? new(IPAddress.Loopback, site.Port) : null);
        var profile = browser ? new BrowserTestProfile(Guid.NewGuid(), root.ExportCertificatePem(), ClaudeFixture: claude) : null;
        await using var lifecycle = new WorkbenchLifecycle(bootstrap, fixture, profile);
        string pipeName = "";
        Guid instanceId = Guid.Empty;
        var serve = ManagementChannel.ServeAsync((name, id) =>
        {
            pipeName = name;
            instanceId = id;
            Console.WriteLine(JsonSerializer.Serialize(new
                { pipeName, instanceId, processId = Environment.ProcessId, subscription.Port, sitePort = site?.Port }));
        }, token, lifecycle: lifecycle);
        NamedPipeClientStream? terminal = null;
        Guid initialRevision = Guid.Empty;
        int oldDnsAtSwitch = 0;
        int? beforeWorkflowHold = null;
        (int Business, int Browser)? beforeWorkflowFault = null;
        try
        {
            while (await Console.In.ReadLineAsync(token) is { } command && command != "quit")
            {
                using var step = CancellationTokenSource.CreateLinkedTokenSource(token);
                step.CancelAfter(TimeSpan.FromSeconds(24));
                var ct = step.Token;
                switch (command)
                {
                    case "catalog-first":
                        var draft = lifecycle.ReadProxyCatalog();
                        Check(draft.Nodes.Select(node => node.Number).SequenceEqual([1, 3]) && draft.Skipped == 1
                            && draft.Nodes[0].Protocol == first.DisplayProtocol,
                            "The first catalog did not preserve valid subscription positions.");
                        initialRevision = draft.Revision;
                        break;
                    case "attach":
                        terminal = await AttachTerminalAsync(pipeName, instanceId, ct);
                        break;
                    case "offline":
                        await ProbeAsync(terminal!, online: false, ct);
                        break;
                    case "hold":
                        await businessEntered.Task.WaitAsync(ct);
                        Check(doh.Queries.Any(query => query.Pid == peerA.Id && query.Name == "lease-check.p112.test")
                            && businessVerified == 1, "The expected A-side verification traffic was not seen.");
                        break;
                    case "release":
                        releaseBusiness.TrySetResult();
                        break;
                    case "claude-offline" when claude:
                        Check(site!.Requests.IsEmpty && echo.Total == 0 && doh.Queries.IsEmpty,
                            "The offline CLI reached an upstream.");
                        break;
                    case "claude-route" when authorization is not null:
                        authorization.Check(site!, doh, echo, peerA.Id, peerB.Id);
                        break;
                    case "claude-phases" when authorization is not null:
                        Console.WriteLine($"P308_PHASES browser={site!.Requests.Count} WindowsCallback={authorization.HostProbe} phase={authorization.Phase}"
                            + $" signinDns={doh.Queries.Count(query => query.Name == "signin.p308.test")}"
                            + $" apiDns={doh.Queries.Count(query => query.Name == "api.p308.test")}");
                        break;
                    case "browser-a" when site is not null:
                        while (!site.Requests.Any(request => request.Line == "GET /image.png HTTP/1.1"))
                        {
                            await Task.Delay(100, ct);
                        }
                        Check(site.Requests.Any(request => request.Sni == "origin.p307.test" && request.Line == "GET /page HTTP/1.1")
                            && site.Requests.Any(request => request.Sni == "assets.p307.test" && request.Line == "GET /image.png HTTP/1.1")
                            && site.Requests.All(request => request.Source == peerA.Id)
                            && doh.Queries.Any(query => query.Name == "origin.p307.test" && query.Pid == peerA.Id)
                            && doh.Queries.Any(query => query.Name == "assets.p307.test" && query.Pid == peerA.Id)
                            && doh.Queries.All(query => query.Pid == peerA.Id), "The browser's two HTTPS origins or DNS did not exclusively use A.");
                        break;
                    case "browser-failed" when site is not null:
                        Check(!site.Requests.Any(request => request.Sni == ClosedBrowserHost)
                            && site.Requests.All(request => request.Source == peerA.Id)
                            && doh.Queries.All(query => query.Pid == peerA.Id), "Denied browser navigation reached an upstream.");
                        break;
                    case "browser-no-proxy" when profile is not null:
                        lifecycle.BrowserFixture = profile with { Key = Guid.NewGuid(), UseProxy = false };
                        break;
                    case "online-a":
                        await ProbeAsync(terminal!, online: true, ct);
                        Check(echo.Count(peerA.Id) >= 2 && doh.Queries.Any(query => query.Pid == peerA.Id && query.Name == "ordinary.p111.test")
                            && echo.Count(peerB.Id) == 0 && doh.Queries.All(query => query.Pid == peerA.Id)
                            && echo.Total == echo.Count(peerA.Id), "A did not exclusively carry the first business and DNS flows.");
                        break;
                    case "hold-flow":
                        await SendTerminalAsync(terminal!, "/bin/proxy-probe hold\n"u8.ToArray(), ct);
                        Check(await ReadTerminalValueAsync(terminal!, "P305_HELD=", ct) == "1"
                            && echo.Count(peerA.Id) > echo.Closed(peerA.Id), "A held product TCP connection was not observed.");
                        break;
                    case "dns-fail":
                        doh.SetUnavailable(true);
                        break;
                    case "workflow-ready" when site is not null && authorization is not null:
                        authorization.Check(site, doh, echo, peerA.Id, peerB.Id);
                        Check(site.Requests.Any(request => request.Sni == "signin.p308.test" && request.Source == peerA.Id
                                && request.Line == "GET /image.png HTTP/1.1"),
                            "The workflow did not prove the A-side browser resource.");
                        while (echo.Closed(peerA.Id) < echo.Count(peerA.Id))
                        {
                            await Task.Delay(75, ct);
                        }
                        beforeWorkflowHold = echo.Total;
                        break;
                    case "workflow-outage" when site is not null && beforeWorkflowHold is { } previous:
                        while (echo.Total == previous)
                        {
                            await Task.Delay(75, ct);
                        }
                        Check(echo.Total == previous + 1 && echo.Count(peerA.Id) > echo.Closed(peerA.Id)
                            && echo.Count(peerB.Id) == 0, "The workflow did not prove one new live A-side connection.");
                        beforeWorkflowFault = (echo.Total, site.Connections);
                        doh.SetUnavailable(true);
                        break;
                    case "workflow-audit" when site is not null && beforeWorkflowFault is { } baseline:
                        while (echo.Closed(peerA.Id) < baseline.Business)
                        {
                            await Task.Delay(75, ct);
                        }
                        Check(echo.Total == baseline.Business && site.Connections == baseline.Browser
                            && echo.Count(peerB.Id) == 0 && businessVerified == 1
                            && doh.Queries.All(query => query.Pid == peerA.Id && query.Name != ClosedBrowserHost),
                            "Business, browser or cold DNS traffic reached an upstream after the workflow fault.");
                        break;
                    case "retired-flow":
                        Check(await ReadTerminalValueAsync(terminal!, "P305_CLOSED=", ct) == "1",
                            "Business DNS failure did not close the Linux client's established TCP connection.");
                        break;
                    case "business-fail":
                        Volatile.Write(ref businessUnavailable, 1);
                        doh.SetUnavailable(false);
                        break;
                    case "failed-checks":
                        Check(businessVerified == 1 && echo.Count(peerB.Id) == 0 && doh.Queries.All(query => query.Pid == peerA.Id),
                            "A failure unexpectedly verified business or used the alternate proxy.");
                        break;
                    case "updated-subscription":
                        Volatile.Write(ref businessUnavailable, 0);
                        Volatile.Write(ref revision, 2);
                        break;
                    case "catalog-updated":
                        var updated = lifecycle.ReadProxyCatalog();
                        Check(updated.Revision != initialRevision && updated.Nodes.Select(node => node.Number).SequenceEqual([1, 2]),
                            "Refresh did not publish a distinct validated version.");
                        using (var admin = await ConnectAsync(pipeName, ct))
                        {
                            admin.ReadMode = PipeTransmissionMode.Message;
                            await admin.WriteAsync(WorkbenchProxyProtocol.EncodeApply(instanceId, initialRevision, 1), ct);
                            byte[] reply = new byte[2048];
                            int count = await admin.ReadAsync(reply, ct);
                            Check(WorkbenchProxyProtocol.DecodeAdmission(reply.AsSpan(0, count), instanceId, WorkbenchProxyAction.Apply)
                                == WorkbenchProxyAdmission.StaleCatalog, "A stale draft was accepted.");
                        }
                        Check(echo.Count(peerB.Id) == 0 && doh.Queries.All(query => query.Pid == peerA.Id),
                            "The refresh implicitly selected another proxy.");
                        oldDnsAtSwitch = doh.Queries.Count(query => query.Pid == peerA.Id);
                        break;
                    case "online-b":
                        int oldBusiness = echo.Count(peerA.Id);
                        await ProbeAsync(terminal!, online: true, ct);
                        Check(echo.Count(peerA.Id) == oldBusiness && echo.Count(peerB.Id) >= 2
                            && echo.Total == echo.Count(peerA.Id) + echo.Count(peerB.Id)
                            && doh.Queries.Any(query => query.Pid == peerB.Id && query.Name == "ordinary.p111.test")
                            && doh.Queries.Count(query => query.Pid == peerA.Id) == oldDnsAtSwitch
                            && doh.Queries.All(query => query.Pid == peerA.Id || query.Pid == peerB.Id),
                            "The manual switch did not restrict business and DNS to the selected peers.");
                        break;
                    case "invalid-subscription":
                        Volatile.Write(ref revision, 3);
                        break;
                    case "audit":
                        Check(subscription.Requests.Count >= 3 && subscription.Requests.All(request =>
                            request.Line == $"GET {PathAndQuery} HTTP/1.1" && request.Sni == BootstrapNetworkTests.Subscription),
                            "The import or refresh escaped the approved TLS request target.");
                        Check(echo.Closed(peerA.Id) == echo.Count(peerA.Id) && echo.Closed(peerB.Id) == echo.Count(peerB.Id),
                            "A fixture connection survived revocation.");
                        break;
                    default:
                        throw new InvalidOperationException("Unknown acceptance command.");
                }
                Console.WriteLine($"CHECK {command}");
            }
        }
        finally
        {
            terminal?.Dispose();
            await shutdown.CancelAsync();
            await serve;
        }
    }

    private static byte[]? BrowserPage(string path) => path switch
    {
        "/page" or "/closed" => """
            <!doctype html><meta charset="utf-8"><title>CCCageWSL Browser Fixture</title>
            <body style="background:#24576e;color:white;font:32px sans-serif;padding:32px">
            <h1>HTTPS fixture</h1><p>Private display and two controlled origins</p>
            <img alt="second origin" src="https://assets.p307.test/image.png">
            """u8.ToArray(),
        "/image.png" => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLttAAAAABJRU5ErkJggg=="),
        _ => null
    };

    private static (ProxyNode, ProxyNode) ChooseNodes(bool vless, bool xhttp)
    {
        using var first = MihomoRuntimeTests.Reserve();
        using var second = MihomoRuntimeTests.Reserve();
        ushort firstPort = MihomoRuntimeTests.Port(first);
        VlessXhttp? transport = xhttp ? new("/fixture-xhttp", "xhttp.p305.test", "stream-one") : null;
        var firstNode = vless
            ? new ProxyNode(FirstPassword, ProxyProtocol.Vless, "127.0.0.1", firstPort, null, xhttp,
                vless: new(FirstUuid, false, null, null, null, null, transport))
            : new ProxyNode(FirstPassword, ProxyProtocol.Shadowsocks, "127.0.0.1", firstPort, FirstPassword, false, "aes-128-gcm");
        return (firstNode,
            new("https://fixture.invalid/" + PathAndQuery, ProxyProtocol.Shadowsocks, "127.0.0.1", MihomoRuntimeTests.Port(second),
                SecondPassword, false, "aes-128-gcm"));
    }

    private static byte[] Subscription(int revision, ProxyNode first, ProxyNode second)
    {
        static object Node(ProxyNode value)
        {
            if (value.Vless is not { } vless)
            {
                return new { name = value.Name, type = "ss", server = value.Server, port = value.Port, password = value.Password, cipher = value.Cipher };
            }

            var node = new Dictionary<string, object>
            {
                ["name"] = value.Name, ["type"] = "vless", ["server"] = value.Server,
                ["port"] = value.Port, ["uuid"] = vless.Uuid, ["udp"] = value.Udp
            };
            if (vless.Xhttp is { } xhttp)
            {
                node["network"] = "xhttp";
                node["xhttp-opts"] = new { path = xhttp.Path, host = xhttp.Host, mode = xhttp.Mode };
            }
            return node;
        }
        if (revision == 3) return "proxies: [{type: unsupported}]"u8.ToArray();
        object[] nodes = revision == 1 ? [Node(first), new { type = "unsupported" }, Node(second)] : [Node(first), Node(second)];
        return JsonSerializer.SerializeToUtf8Bytes(new { proxies = nodes, rules = new[] { "MATCH,DIRECT" } });
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(string pipe, CancellationToken cancellation)
    {
        var client = new NamedPipeClientStream(".", pipe, PipeAccessRights.ReadWrite, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        try
        {
            await client.ConnectAsync(cancellation);
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    private static async Task<NamedPipeClientStream> AttachTerminalAsync(string pipe, Guid instance, CancellationToken ct)
    {
        using var manager = await ConnectAsync(pipe, ct);
        manager.ReadMode = PipeTransmissionMode.Message;
        await manager.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new
        {
            operation = TerminalProtocol.Operation, instanceId = instance
        }), ct);
        byte[] response = new byte[2048];
        int count = await manager.ReadAsync(response, ct);
        var offer = TerminalProtocol.DecodeOffer(response.AsSpan(0, count), instance);
        Check(offer.Admission == TerminalAdmission.Accepted, "The ordinary test terminal was not admitted.");
        var terminal = await ConnectAsync(offer.PipeName!, ct);
        try
        {
            await terminal.WriteAsync(offer.Ticket.ToByteArray(), ct);
            await TerminalProtocol.WriteAsync(terminal, TerminalFrameKind.Resize, TerminalProtocol.Size(120, 30), ct);
            Check((await TerminalProtocol.ReadAsync(terminal, ct))?.Kind == TerminalFrameKind.Ready,
                "The application terminal was not verified.");
            return terminal;
        }
        catch { terminal.Dispose(); throw; }
    }

    private static async Task ProbeAsync(Stream terminal, bool online, CancellationToken ct)
    {
        await SendTerminalAsync(terminal, "/bin/proxy-probe\n"u8.ToArray(), ct);
        string result = await ReadTerminalValueAsync(terminal, "P305_RESULT=", ct);
        if (result != (online ? "20001:1:1:0" : "20001:0:0:0"))
        {
            if (result is "20001:1:1:0" or "20001:1:0:0" or "20001:0:1:0" or "20001:0:0:0")
            {
                Console.Error.WriteLine($"P305 ordinary child result {result} (online expected {online}).");
            }
            throw new IOException("The ordinary child did not have the expected TCP, DNS and direct-route behavior.");
        }
    }

    private static async Task SendTerminalAsync(Stream terminal, byte[] command, CancellationToken ct)
    {
        await TerminalProtocol.WriteAsync(terminal, TerminalFrameKind.Input, command, ct);
        await terminal.FlushAsync(ct);
    }

    private static async Task<string> ReadTerminalValueAsync(Stream terminal, string marker, CancellationToken ct)
    {
        var output = new StringBuilder();
        while (await TerminalProtocol.ReadAsync(terminal, ct) is { Kind: TerminalFrameKind.Output } frame)
        {
            output.Append(Encoding.UTF8.GetString(frame.Payload));
            string current = "\n" + output.ToString();
            string prefix = "\n" + marker;
            if (current.IndexOf(prefix, StringComparison.Ordinal) is int start && start >= 0
                && current.IndexOf('\n', start + prefix.Length) is int end && end >= 0)
            {
                return current[(start + prefix.Length)..end].TrimEnd('\r');
            }
            Check(output.Length < 32768, "The terminal exceeded its bounded acceptance output.");
        }
        throw new IOException("The ordinary terminal closed before reporting its positive and negative checks.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
