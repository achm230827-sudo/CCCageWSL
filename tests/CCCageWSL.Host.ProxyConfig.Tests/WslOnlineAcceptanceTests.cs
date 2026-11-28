using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WslOnlineAcceptanceTests
{
    private static readonly byte[] Greeting = "CAGE\0\r\n!"u8.ToArray();
    private static readonly byte[] ProtectedGreeting = "P113-WINDOWS"u8.ToArray();

    internal static async Task<int> RunAsync(string executable, string home)
    {
        try
        {
            await CheckOnlineAsync(executable, home);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task CheckOnlineAsync(string executable, string home)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        var owner = ManagementIdentity.ReadCurrentHost().User;
        using var root = BootstrapNetworkTests.CreateRoot();
        using var certificate = BootstrapNetworkTests.CreateLeaf(root, IPAddress.Loopback);
        await using var doh = new DohFixture(certificate);
        await using var echo = new MihomoRuntimeTests.EchoProbe(Greeting);
        await using var windows = new MihomoRuntimeTests.EchoProbe(ProtectedGreeting);
        ushort portA, portB;
        using (var a = MihomoRuntimeTests.Reserve())
        using (var b = MihomoRuntimeTests.Reserve())
        {
            portA = MihomoRuntimeTests.Port(a);
            portB = MihomoRuntimeTests.Port(b);
        }
        using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
        {
            proxies = new[] { MihomoRuntimeTests.FixtureNode("online-A", portA), MihomoRuntimeTests.FixtureNode("online-B", portB) }
        }));
        var catalog = ProxyConfigImporter.FromSubscription(input);
        var aNode = catalog.Nodes[0];
        var bNode = catalog.Nodes[1];
        await using var peerA = await MihomoRuntimeTests.StartPeerAsync(executable, home, owner, aNode, echo.Port, token, doh.Port);
        await using var peerB = await MihomoRuntimeTests.StartPeerAsync(executable, home, owner, bNode, echo.Port, token, doh.Port);
        await using var selected = new MihomoCore(executable, home);
        await using var alternate = new MihomoCore(executable, home);
        var upstream = doh.AsUpstream(root);
        var target = new IPEndPoint(IPAddress.Loopback, echo.Port);
        Task ApplyAsync(MihomoCore core, ProxyNode node) => core.ApplyLoopbackFixtureAsync(catalog, node,
            new MihomoProxyEndpoint(node, IPAddress.Loopback, node.Port), MihomoRuntimeTests.NewSettings(), token);

        await VerifyWindowsEndpointAsync(windows, token);
        await ApplyAsync(alternate, bNode);
        var gatewayB = MihomoRuntimeTests.RequireGateway(alternate, bNode);
        using (var tcp = new NetworkStream(await gatewayB.OpenTcpAsync(target, token), ownsSocket: true))
        {
            await RoundTripAsync(tcp, Greeting, token);
        }
        var resolver = new BusinessDns(gatewayB, new BootstrapAddressPolicy(WindowsBootstrapRoutes.ReadProtected), upstream);
        await resolver.VerifyAsync(new EgressDnsProbe("alternate-control.p111.test", DohFixture.ExternalV4), token);
        Check(echo.Total == 1 && echo.Count(peerB.Id) == 1 && doh.Connections.SequenceEqual([peerB.Id])
            && doh.Queries.SequenceEqual([(peerB.Id, "alternate-control.p111.test", DnsWire.A)]),
            "The alternate node did not pass its separate TCP and DNS control.");
        Console.WriteLine($"PASS alternate B positive control tcp=1 dns=1 peerPid={peerB.Id}");

        await ApplyAsync(selected, aNode);
        var gatewayA = MihomoRuntimeTests.RequireGateway(selected, aNode);
        using var policy = new EgressPolicy();
        Check(policy.Status.State == EgressState.Offline, "The first product permission did not start offline.");
        EgressPolicy.Permit? observed = null;
        var fixture = new WslEgressFixture(policy, upstream, EnableDns: true, ProtectedWindowsPort: windows.Port,
            ObservePermit: permit =>
            {
                permit.RequireOnline(permit.Transport, gatewayA);
                observed = permit;
            });
        Console.WriteLine($"CASE live A selection peerPid={peerA.Id} protectedWindowsPort={windows.Port}");
        Check(await WslTestDistribution.RunBusinessFixtureAsync(gatewayA, target, token, fixture) == 0,
            "The managed online workload did not verify its business connection and protected endpoints.");
        Check(observed is not null && observed.Token.IsCancellationRequested && gatewayB.IsAvailable && peerB.IsAlive,
            "The run lacked its bound permit or the alternate node did not stay available.");

        await VerifyWindowsEndpointAsync(windows, token);
        Check(windows.Count(Environment.ProcessId) == 2 && windows.Total == 2,
            "The protected Windows listener recorded a connection besides its two authorized controls.");
        Console.WriteLine($"P113_PROTECTED windows accepted={windows.Total} control={windows.Count(Environment.ProcessId)}");

        Check(echo.Total == 2 && echo.Count(peerA.Id) == 1 && echo.Count(peerB.Id) == 1,
            "The business endpoint recorded a duplicate connection or a path besides selected A.");
        Console.WriteLine("P113_TCP authorized-A=1 alternate-B=0 other=0 separate-B-control=1");
        CheckDns(doh, peerA.Id, peerB.Id);
    }

    private static void CheckDns(DohFixture endpoint, int a, int b)
    {
        (int Pid, string Name, ushort Type)[] expected =
        [
            (b, "alternate-control.p111.test", DnsWire.A),
            (a, "lease-check.p112.test", DnsWire.A),
            (a, "ordinary.p111.test", DnsWire.A), (a, "v6.p111.test", DnsWire.Aaaa), (a, "tcp.p111.test", DnsWire.A),
            (a, "windows.p113.test", DnsWire.A), (a, "windows.p113.test", DnsWire.A),
            (a, "lan.p113.test", DnsWire.A), (a, "lan.p113.test", DnsWire.A),
            (a, "wsl.p113.test", DnsWire.A), (a, "wsl.p113.test", DnsWire.A),
            (a, "proxy.p111.test", DnsWire.A), (a, "proxy.p111.test", DnsWire.Aaaa)
        ];
        Check(endpoint.Queries.SequenceEqual(expected) && endpoint.Connections.SequenceEqual(expected.Select(query => query.Pid)),
            "The DoH endpoint did not record the exact questions through the selected node and the one alternate control.");
        foreach (var record in endpoint.Queries)
        {
            Console.WriteLine($"P113_DOH node={(record.Pid == a ? 'A' : 'B')} name={record.Name} type={record.Type}");
        }
        Console.WriteLine($"P113_DNS authorized-A={expected.Length - 1} alternate-B=0 other=0 separate-B-control=1");
    }

    private static async Task VerifyWindowsEndpointAsync(MihomoRuntimeTests.EchoProbe endpoint, CancellationToken token)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, endpoint.Port, token);
        await RoundTripAsync(client.GetStream(), ProtectedGreeting, token);
    }

    private static async Task RoundTripAsync(Stream stream, byte[] greeting, CancellationToken token)
    {
        byte[] received = new byte[greeting.Length];
        await stream.ReadExactlyAsync(received, token);
        Check(received.AsSpan().SequenceEqual(greeting), "The synthetic TCP listener did not send its marker.");
        byte[] marker = "P113\0\r\n"u8.ToArray();
        await stream.WriteAsync(marker, token);
        received = new byte[marker.Length];
        await stream.ReadExactlyAsync(received, token);
        Check(received.AsSpan().SequenceEqual(marker), "The synthetic TCP listener did not echo the marker.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
