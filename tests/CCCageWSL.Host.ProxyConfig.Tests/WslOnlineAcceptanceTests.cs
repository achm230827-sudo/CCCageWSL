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

    internal static async Task<int> RunAsync(string executable, string home, bool isolation = false, bool management = false)
    {
        try
        {
            await CheckOnlineAsync(executable, home, isolation, management);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task CheckOnlineAsync(string executable, string home, bool isolation, bool management)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        await using var markerAudit = isolation ? new WindowsMarkerAudit() : null;
        if (markerAudit is not null)
        {
            await markerAudit.RunControlAsync(token);
        }
        var owner = ManagementIdentity.ReadCurrentHost().User;
        using var root = BootstrapNetworkTests.CreateRoot();
        using var certificate = BootstrapNetworkTests.CreateLeaf(root, IPAddress.Loopback);
        await using var controls = management ? new WslManagementControls(root, certificate) : null;
        if (controls is not null)
        {
            await controls.RunAuthorizedControlsAsync(token);
        }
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

        MihomoGateway? previous = null;
        if (management)
        {
            await ApplyAsync(selected, bNode);
            previous = MihomoRuntimeTests.RequireGateway(selected, bNode);
        }
        await ApplyAsync(selected, aNode);
        var gatewayA = MihomoRuntimeTests.RequireGateway(selected, aNode);
        if (previous is not null)
        {
            Check(previous.IsRetired && previous.ConfigurationVersion != gatewayA.ConfigurationVersion,
                "The Windows owner could not apply its selected policy.");
            Console.WriteLine($"P115_POLICY_CONTROL node-B-to-A=verified revision={gatewayA.ConfigurationVersion:N}");
        }
        var managementProbe = controls?.Bind(gatewayA);
        int rounds = isolation && !management ? 2 : 1;
        Guid lastGeneration = Guid.Empty;
        for (int round = 1; round <= rounds; round++)
        {
            using var policy = new EgressPolicy();
            Check(policy.Status.State == EgressState.Offline, "The product permission did not start offline.");
            EgressPolicy.Permit? observed = null;
            Action? beforePermit = markerAudit is null ? null : () =>
            {
                markerAudit.RequireControlOnly();
                controls?.RequireBootstrapBaseline();
            };
            var fixture = new WslEgressFixture(policy, upstream, EnableDns: true, ProtectedWindowsPort: windows.Port,
                CheckIsolation: isolation, BeforePermit: beforePermit, Management: managementProbe, ObservePermit: permit =>
                {
                    permit.RequireOnline(permit.Transport, gatewayA);
                    observed = permit;
                });
            Console.WriteLine($"CASE live A selection round={round} peerPid={peerA.Id} protectedWindowsPort={windows.Port}");
            int result = await WslTestDistribution.RunBusinessFixtureAsync(gatewayA, target, token, fixture);
            markerAudit?.RequireControlOnly();
            if (controls is not null)
            {
                await controls.RequireNoGuestActivityAsync(token);
                Check(ReferenceEquals(selected.GetGateway(), gatewayA)
                    && WindowsLoopback.ListenerOwner(gatewayA.ControllerPort) == gatewayA.Process.Id
                    && WindowsLoopback.ListenerOwner(gatewayA.Port) == gatewayA.Process.Id,
                    "The Windows policy or protected listeners changed during the managed probe.");
                Console.WriteLine($"P115_POLICY_RECORD revision={gatewayA.ConfigurationVersion:N} unchanged=1");
            }
            Check(result == 0,
                "The managed online workload did not verify its business connection and protected endpoints.");
            Check(observed is not null && observed.Token.IsCancellationRequested && observed.Transport.Generation != lastGeneration
                && gatewayB.IsAvailable && peerB.IsAlive, "A fresh bound permit or the available alternate node was missing.");
            lastGeneration = observed!.Transport.Generation;

            await VerifyWindowsEndpointAsync(windows, token);
            int windowsControls = round + 1;
            Check(windows.Count(Environment.ProcessId) == windowsControls && windows.Total == windowsControls,
                "The protected Windows listener recorded an unauthorized connection.");
            Console.WriteLine($"P113_PROTECTED windows accepted={windows.Total} control={windowsControls}");
            Check(echo.Total == round + 1 && echo.Count(peerA.Id) == round && echo.Count(peerB.Id) == 1,
                "The business endpoint recorded a duplicate connection or a path besides selected A.");
            CheckDns(doh, peerA.Id, peerB.Id, round, management);
        }
        Console.WriteLine($"P113_TCP authorized-A={rounds} alternate-B=0 other=0 separate-B-control=1");
    }

    private static void CheckDns(DohFixture endpoint, int a, int b, int rounds, bool management)
    {
        (int Pid, string Name, ushort Type)[] oneRound =
        [
            (a, "lease-check.p112.test", DnsWire.A),
            (a, "ordinary.p111.test", DnsWire.A), (a, "v6.p111.test", DnsWire.Aaaa), (a, "tcp.p111.test", DnsWire.A),
            (a, "windows.p113.test", DnsWire.A), (a, "windows.p113.test", DnsWire.A),
            (a, "lan.p113.test", DnsWire.A), (a, "lan.p113.test", DnsWire.A),
            (a, "wsl.p113.test", DnsWire.A), (a, "wsl.p113.test", DnsWire.A),
            (a, "proxy.p111.test", DnsWire.A), (a, "proxy.p111.test", DnsWire.Aaaa)
        ];
        var expected = new List<(int Pid, string Name, ushort Type)> { (b, "alternate-control.p111.test", DnsWire.A) };
        for (int round = 0; round < rounds; round++)
        {
            expected.AddRange(oneRound);
        }
        var queries = endpoint.Queries.ToArray();
        int managementQueries = 0;
        if (management)
        {
            static bool IsBootstrapName((int Pid, string Name, ushort Type) query) =>
                query.Name is BootstrapNetworkTests.Subscription or BootstrapNetworkTests.SelectedName;
            var controls = queries.Where(IsBootstrapName).ToArray();
            Check(controls.Length == 4 && controls.All(query => query.Pid == a && query.Type == DnsWire.A)
                && controls.Count(query => query.Name == BootstrapNetworkTests.Subscription) == 2,
                "The two bootstrap names did not use only the authorized business DNS path.");
            managementQueries = controls.Length;
            queries = queries.Where(query => !IsBootstrapName(query)).ToArray();
            Console.WriteLine("P115_BUSINESS_DNS bootstrap-names=4 source=selected-A distinct-answer=verified");
        }
        Check(queries.SequenceEqual(expected) && endpoint.Connections.SequenceEqual(expected.Select(query => query.Pid)
                .Concat(Enumerable.Repeat(a, managementQueries))),
            "The DoH endpoint did not record the exact questions through the selected node and the one alternate control.");
        foreach (var record in queries.Skip(rounds == 1 ? 0 : expected.Count - oneRound.Length))
        {
            Console.WriteLine($"P113_DOH node={(record.Pid == a ? 'A' : 'B')} name={record.Name} type={record.Type}");
        }
        Console.WriteLine($"P113_DNS authorized-A={expected.Count - 1 + managementQueries} alternate-B=0 other=0 separate-B-control=1");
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
