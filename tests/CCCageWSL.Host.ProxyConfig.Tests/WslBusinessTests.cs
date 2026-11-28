using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using System.Text.Json;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WslBusinessTests
{
    internal static async Task<int> RunAsync(string executable, string privateRoot, bool dns = false)
    {
        try
        {
            await CheckBusinessAsync(executable, privateRoot, dns);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task CheckBusinessAsync(string executable, string privateRoot, bool dns)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        var owner = ManagementIdentity.ReadCurrentHost().User;
        var greeting = "CAGE\0\r\n!"u8.ToArray();
        await using var echo = new MihomoRuntimeTests.EchoProbe(greeting);
        using var root = BootstrapNetworkTests.CreateRoot();
        using var certificate = BootstrapNetworkTests.CreateLeaf(root, IPAddress.Loopback);
        await using var alternate = new DohFixture(certificate);
        await using var primary = new DohFixture(certificate, alternate.Port);
        using var policy = new EgressPolicy();
        var upstream = primary.AsUpstream(root);
        var fixture = new WslEgressFixture(policy, upstream, EnableDns: dns);
        ushort[] dnsPorts = [primary.Port, alternate.Port];
        var bootstrapCalls = new List<string>();
        if (dns)
        {
            await CheckBootstrapControlAsync(bootstrapCalls, token);
        }
        ushort portA, portB;
        using (var a = MihomoRuntimeTests.Reserve())
        using (var b = MihomoRuntimeTests.Reserve())
        {
            portA = MihomoRuntimeTests.Port(a);
            portB = MihomoRuntimeTests.Port(b);
        }
        using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
        {
            proxies = new[] { MihomoRuntimeTests.FixtureNode("business-A", portA), MihomoRuntimeTests.FixtureNode("business-B", portB) }
        }));
        var catalog = ProxyConfigImporter.FromSubscription(input);
        var aNode = catalog.Nodes[0];
        var bNode = catalog.Nodes[1];
        await using var peerA = await MihomoRuntimeTests.StartPeerAsync(executable, privateRoot, owner, aNode, echo.Port, token, dnsPorts);
        await using var peerB = await MihomoRuntimeTests.StartPeerAsync(executable, privateRoot, owner, bNode, echo.Port, token, dnsPorts);
        var target = new IPEndPoint(IPAddress.Loopback, echo.Port);
        using (var direct = new TcpClient())
        {
            await direct.ConnectAsync(IPAddress.Loopback, target.Port, token);
            var stream = direct.GetStream();
            var received = new byte[greeting.Length];
            await stream.ReadExactlyAsync(received, token);
            Check(received.AsSpan().SequenceEqual(greeting) && echo.Count(Environment.ProcessId) == 1,
                "The protected endpoint did not record its positive Windows control.");
        }
        Console.WriteLine("PASS the protected Windows endpoint is observable");

        await using var core = new MihomoCore(executable, privateRoot);
        var checkedIp = IPAddress.Loopback;
        await core.ApplyLoopbackFixtureAsync(catalog, aNode, new MihomoProxyEndpoint(aNode, checkedIp, portA),
            MihomoRuntimeTests.NewSettings(), token);
        var gatewayA = MihomoRuntimeTests.RequireGateway(core, aNode);
        await CheckPipeRejectionAsync(gatewayA, token);
        var addresses = new BootstrapAddressPolicy(WindowsBootstrapRoutes.ReadProtected);
        if (dns)
        {
            var query = new DnsWire.Question("alternate-control.p111.test", DnsWire.A, 0x111);
            var resolver = new BusinessDns(gatewayA, addresses, alternate.AsUpstream(root));
            var answer = await resolver.AnswerAsync(DnsWire.EncodeQuery(query), tcp: true, token);
            Check(DnsWire.ReadAnswer(answer, query, addresses).SequenceEqual([DohFixture.ExternalV4])
                && alternate.Connections.SequenceEqual([peerA.Id]), "The alternate resolver did not pass its independent positive control.");
        }
        Check(await WslTestDistribution.RunBusinessFixtureAsync(gatewayA, target, token, fixture) == 0,
            "The A fixture could not complete its guarded run.");
        await WaitForClosureAsync(echo, peerA.Id, token);
        Check(echo.Count(peerA.Id) == 1 && echo.Count(peerB.Id) == 0 && echo.Total == 2
            && peerB.IsAlive && core.GetGateway() == gatewayA, "The first product launch used a path besides selected A.");
        Console.WriteLine("PASS A only, the protected requests did not reach the canary, and A's held socket closed");
        if (dns)
        {
            Check(primary.Connections.Count == 15 && primary.Connections.All(pid => pid == peerA.Id),
                "A DNS request bypassed the first selected node or opened an extra upstream connection.");
            CheckDnsQuestions(primary, peerA.Id);
        }

        await core.ApplyLoopbackFixtureAsync(catalog, bNode, new MihomoProxyEndpoint(bNode, checkedIp, portB),
            MihomoRuntimeTests.NewSettings(), token);
        var gatewayB = MihomoRuntimeTests.RequireGateway(core, bNode);
        Check(!gatewayA.IsAvailable && gatewayB != gatewayA, "The retired channel's core was still available.");
        if (dns)
        {
            var retired = new BusinessDns(gatewayA, addresses, upstream);
            var reply = await retired.AnswerAsync(DnsWire.EncodeQuery(new("ordinary.p111.test", DnsWire.A, 0x112)), tcp: false, token);
            Check((reply[3] & 15) == DnsWire.ServerFailure && primary.Connections.Count == 15,
                "The retired core answered or reached upstream after the node change.");
        }
        Check(await WslTestDistribution.RunBusinessFixtureAsync(gatewayB, target, token, fixture) == 0,
            "The B fixture could not complete its guarded run.");
        await WaitForClosureAsync(echo, peerB.Id, token);
        Check(echo.Count(peerA.Id) == 1 && echo.Count(peerB.Id) == 1 && echo.Total == 3
            && core.GetGateway() == gatewayB, "The explicit B run recorded a direct, duplicate or wrong-node connection.");
        Console.WriteLine("PASS freshly bound B only, B held socket closed, direct-control=1 peer-A=1 peer-B=1 other=0");
        if (dns)
        {
            CheckDnsQuestions(primary, peerB.Id);
            Check(primary.Connections.Count == 30 && primary.Connections.Skip(15).All(pid => pid == peerB.Id)
                && alternate.Connections.SequenceEqual([peerA.Id])
                && alternate.Queries.Count == 1 && bootstrapCalls.SequenceEqual(["ordinary.p111.test."]),
                "Business DNS used a retired node, the alternate upstream or the bootstrap control.");
            Console.WriteLine("PASS DoH peer-A=15 peer-B=15 (one verification each) other=0 alternate=1 bootstrap=1");
        }
    }

    private static void CheckDnsQuestions(DohFixture endpoint, int peer)
    {
        (string, ushort)[] expected =
        [
            ("lease-check.p112.test", DnsWire.A), ("ordinary.p111.test", DnsWire.A), ("v6.p111.test", DnsWire.Aaaa), ("tcp.p111.test", DnsWire.A),
            ("alias.p111.test", DnsWire.A), ("mixed.p111.test", DnsWire.A), ("failure.p111.test", DnsWire.A),
            ("mismatch.p111.test", DnsWire.A), ("redirect.p111.test", DnsWire.A),
            ("mixed.p111.test", DnsWire.A), ("failure.p111.test", DnsWire.A),
            ("crossfamily.p111.test", DnsWire.A), ("crossfamily.p111.test", DnsWire.Aaaa),
            ("proxy.p111.test", DnsWire.A), ("proxy.p111.test", DnsWire.Aaaa)
        ];
        Check(endpoint.Queries.Where(query => query.Pid == peer).Select(query => (query.Name, query.Type)).SequenceEqual(expected),
            "The controlled DoH endpoint did not see precisely the ordinary and SOCKS domain questions.");
    }

    private static async Task CheckBootstrapControlAsync(List<string> calls, CancellationToken token)
    {
        var separateAddress = IPAddress.Parse("23.45.67.90");
        var bootstrap = new BootstrapNetwork(
            (name, _) =>
            {
                calls.Add(name);
                return Task.FromResult(new[] { separateAddress });
            },
            () => [],
            (_, _) => throw new InvalidOperationException("Bootstrap resolution must not dial a connection in this control."));
        using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
        {
            proxies = new[] { MihomoRuntimeTests.FixtureNode("bootstrap-control", 443, "ordinary.p111.test") }
        }));
        var catalog = ProxyConfigImporter.FromSubscription(input);
        var endpoint = await bootstrap.ResolveSelectedNodeAsync(catalog, catalog.Nodes.Single(), token);
        Check(endpoint.Address.Equals(separateAddress) && calls.SequenceEqual(["ordinary.p111.test."]),
            "The independent bootstrap resolver did not return its distinct positive answer.");
        Console.WriteLine("PASS independent bootstrap lookup returns its separate synthetic address");
    }

    private static async Task WaitForClosureAsync(MihomoRuntimeTests.EchoProbe echo, int peer, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (echo.Closed(peer) == 0)
        {
            await Task.Delay(15, deadline.Token);
        }
    }

    private static async Task CheckPipeRejectionAsync(MihomoGateway gateway, CancellationToken token)
    {
        var resource = Guid.NewGuid();
        var generation = Guid.NewGuid();
        var challenge = Guid.NewGuid();
        byte[] greeting = Encoding.ASCII.GetBytes($"P110 {resource:D} {generation:N} {challenge:N}\n");
        await BusinessChannel.VerifyGreetingAsync(new MemoryStream(greeting), resource, generation, challenge, token);
        foreach (var (r, g, c) in new[]
        {
            (Guid.NewGuid(), generation, challenge), (resource, Guid.NewGuid(), challenge), (resource, generation, Guid.NewGuid())
        })
        {
            await ExpectAsync<SecurityException>(() =>
                BusinessChannel.VerifyGreetingAsync(new MemoryStream(greeting), r, g, c, token));
        }
        var channel = new BusinessChannel(gateway);
        int authorized = 0;
        using var replies = new MemoryStream();
        foreach (byte[] frame in new byte[][]
        {
            [0x7f, 0, 0], [2, 0, 1, 0], [1, 16, 1], [1, 0, 3, 3, 0, 1], [1, 0, 7, 1, 23, 45, 67, 89, 0, 0]
        })
        {
            await ExpectAsync<InvalidDataException>(() =>
                channel.ServeAsync(new MemoryStream(frame), replies, () => ++authorized, token));
        }
        Check(authorized == 0 && replies.Length == 0 && channel.Opened == 0, "An unauthorized message reached the core.");
        Console.WriteLine("PASS foreign resource, stale generation, wrong nonce and raw non-business frames rejected");
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
