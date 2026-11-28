using System.Net;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using System.Text.Json;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class EgressPolicyTests
{
    private static readonly EgressDnsProbe CheckName = new("lease-check.p112.test", DohFixture.ExternalV4);

    internal static async Task<int> RunAsync(string executable, string home)
    {
        try
        {
            await RunChecksAsync(executable, home);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task RunChecksAsync(string executable, string home)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        var owner = ManagementIdentity.ReadCurrentHost().User;
        using var root = BootstrapNetworkTests.CreateRoot();
        using var cert = BootstrapNetworkTests.CreateLeaf(root, IPAddress.Loopback);
        await using var doh = new DohFixture(cert);
        await using var echo = new MihomoRuntimeTests.EchoProbe("CAGE\0\r\n!"u8.ToArray());
        ushort portA, portB;
        using (var first = MihomoRuntimeTests.Reserve())
        using (var second = MihomoRuntimeTests.Reserve())
        {
            portA = MihomoRuntimeTests.Port(first);
            portB = MihomoRuntimeTests.Port(second);
        }
        using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
        {
            proxies = new[] { MihomoRuntimeTests.FixtureNode("permit-A", portA), MihomoRuntimeTests.FixtureNode("permit-B", portB) }
        }));
        var catalog = ProxyConfigImporter.FromSubscription(input);
        var a = catalog.Nodes[0];
        var b = catalog.Nodes[1];
        await using var peerA = await MihomoRuntimeTests.StartPeerAsync(executable, home, owner, a, echo.Port, token, doh.Port);
        await using var peerB = await MihomoRuntimeTests.StartPeerAsync(executable, home, owner, b, echo.Port, token, doh.Port);
        await using var core = new MihomoCore(executable, home);
        var upstream = doh.AsUpstream(root);
        Task ApplyAsync(ProxyNode selected, CancellationToken ct) =>
            core.ApplyLoopbackFixtureAsync(catalog, selected, new MihomoProxyEndpoint(selected, IPAddress.Loopback, selected.Port),
                MihomoRuntimeTests.NewSettings(), ct);
        await ApplyAsync(b, token);
        var gatewayB = MihomoRuntimeTests.RequireGateway(core, b);
        var positiveB = new BusinessDns(gatewayB, new BootstrapAddressPolicy(WindowsBootstrapRoutes.ReadProtected), upstream);
        await positiveB.VerifyAsync(CheckName, token);
        Check(doh.Connections.SequenceEqual([peerB.Id]), "The available alternate did not pass its independent control.");
        await ApplyAsync(a, token);
        await CheckVerificationAsync(MihomoRuntimeTests.RequireGateway(core, a), doh, upstream, token);

        using var policy = new EgressPolicy();
        Check(policy.Status.State == EgressState.Offline, "A new product authorization must start offline.");
        var target = new IPEndPoint(IPAddress.Loopback, echo.Port);
        EgressPolicy.Permit? previous = null;
        int connectionBaseline = doh.Connections.Count;
        var faults = new[] { EgressFault.ConfigurationChanged, EgressFault.CoreExited, EgressFault.ChannelDisconnected,
            EgressFault.ControlLost, EgressFault.Unknown };
        for (int round = 0; round < faults.Length; ++round)
        {
            var reason = faults[round];
            if (round != 0)
            {
                await ApplyAsync(a, token);
            }
            var gateway = MihomoRuntimeTests.RequireGateway(core, a);
            int flowBefore = echo.Count(peerA.Id);
            var pending = doh.Hold("pending.p112.test");
            EgressPolicy.Permit? observed = null;
            var fixture = new WslEgressFixture(policy, upstream, EnableDns: true, Recovery: round != 0,
                Inject: reason, WaitForPendingDns: ct => pending.Arrived.Task.WaitAsync(ct),
                ChangeConfiguration: ct => ApplyAsync(a, ct), ObservePermit: permit => observed = permit);
            Console.WriteLine($"CASE permit fault {reason}");
            Check(await WslTestDistribution.RunBusinessFixtureAsync(gateway, target, token, fixture) == 0,
                "The actual WSL fault fixture did not complete.");
            await pending.Closed.Task.WaitAsync(TimeSpan.FromSeconds(4), token);
            await WaitForFlowClosureAsync(echo, peerA.Id, flowBefore + 1, token);
            var revoked = observed ?? throw new InvalidOperationException("The verified attempt was never published.");
            Check(revoked.Token.IsCancellationRequested && policy.Status == new EgressStatus(EgressState.Fault, reason)
                && (previous is null || previous.Transport.Generation != revoked.Transport.Generation)
                && echo.Count(peerA.Id) == flowBefore + 1 && echo.Total == echo.Count(peerA.Id),
                "The old permission or a business connection escaped revocation.");
            Throws<OperationCanceledException>(() => revoked.RequireOnline(revoked.Transport, gateway));
            if (reason == EgressFault.ControlLost)
            {
                policy.Pulse();
                Check(policy.Status == new EgressStatus(EgressState.Fault, reason), "A renewed heartbeat restored an old permit.");
                Console.WriteLine("PASS control heartbeat alone does not reopen egress");
            }
            if (round == 0)
            {
                await RejectAsync<SecurityException>(() => policy.VerifyAsync(revoked.Transport, gatewayB, b,
                    gatewayB.ConfigurationVersion, CheckName, upstream, recovery: true, token));
                Check(policy.Status == new EgressStatus(EgressState.Fault, reason), "A different node changed recovery state.");
                Console.WriteLine("PASS recovering with the alternate node is denied");
            }
            previous = revoked;
            Console.WriteLine($"PASS {reason} closed the live TCP and DoH sockets and discarded the late DNS reply");
        }
        policy.Disconnect();
        Check(policy.Status.State == EgressState.Offline && doh.Connections.Skip(connectionBaseline).Count() == faults.Length * 2
            && doh.Connections.Skip(connectionBaseline).All(pid => pid == peerA.Id)
            && doh.Connections.Count(pid => pid == peerB.Id) == 1 && echo.Total == faults.Length,
            "A fault or recovery selected a different node or used another path.");
        Console.WriteLine("PASS five live faults, four explicit same-node recoveries, alternate used only by its positive control");
    }

    private static async Task CheckVerificationAsync(MihomoGateway gateway, DohFixture doh, BusinessDnsFixture upstream,
        CancellationToken cancellation)
    {
        using var policy = new EgressPolicy();
        Guid registration = Guid.NewGuid();
        int before = doh.Connections.Count;
        var first = await MakeTransportAsync(registration, cancellation);
        await RejectAsync<OperationCanceledException>(() => policy.VerifyAsync(first, gateway, gateway.Selected,
            gateway.ConfigurationVersion, CheckName, upstream, false, cancellation));
        Check(policy.Status == new EgressStatus(EgressState.Fault, EgressFault.ControlLost), "Missing control accepted verification.");

        policy.Pulse();
        await RejectAsync<SecurityException>(() => policy.VerifyAsync(first, gateway, gateway.Selected, Guid.NewGuid(),
            CheckName, upstream, false, cancellation));
        Check(policy.Status.State == EgressState.ConfigurationFailed && doh.Connections.Count == before,
            "A mismatched configuration revision reached the upstream.");
        await RejectAsync<SecurityException>(() => MakeTransportAsync(registration, cancellation,
            () => throw new SecurityException("Synthetic invalid instance receipt.")));
        await RejectAsync<EndOfStreamException>(() => EgressTransport.AttachAsync(Guid.NewGuid(), registration,
            Guid.NewGuid(), Guid.NewGuid(), new MemoryStream(), new MemoryStream(), () => { }, () => true, cancellation));
        Console.WriteLine("PASS offline, missing control, revision mismatch, invalid instance and absent channel denied");

        var second = await MakeTransportAsync(registration, cancellation);
        var hold = doh.Hold(CheckName.Name);
        policy.Pulse();
        var verification = policy.VerifyAsync(second, gateway, gateway.Selected, gateway.ConfigurationVersion,
            CheckName, upstream, false, cancellation);
        await hold.Arrived.Task.WaitAsync(cancellation);
        Check(policy.Status.State == EgressState.Verifying, "Delayed verification opened the authorization early.");
        await CheckNoPermitAsync(gateway, upstream, cancellation);
        policy.ConfigurationFailed();
        await RejectAsync<OperationCanceledException>(() => verification);
        await hold.Closed.Task.WaitAsync(TimeSpan.FromSeconds(4), cancellation);
        Check(policy.Status.State == EgressState.ConfigurationFailed, "Late verification overwrote configuration failure.");

        var third = await MakeTransportAsync(registration, cancellation);
        policy.Pulse();
        var wrongAnswer = CheckName with { Expected = IPAddress.Parse("23.45.67.90") };
        await RejectAsync<IOException>(() => policy.VerifyAsync(third, gateway, gateway.Selected, gateway.ConfigurationVersion,
            wrongAnswer, upstream, false, cancellation));
        Check(policy.Status == new EgressStatus(EgressState.Fault, EgressFault.VerificationFailed), "Invalid DNS opened egress.");

        var fourth = await MakeTransportAsync(registration, cancellation);
        policy.Pulse();
        var granted = await policy.VerifyAsync(fourth, gateway, gateway.Selected, gateway.ConfigurationVersion,
            CheckName, upstream, true, cancellation);
        granted.RequireOnline(fourth, gateway);
        Throws<OperationCanceledException>(() => granted.RequireOnline(third, gateway));
        policy.Disconnect();
        Check(granted.Token.IsCancellationRequested && policy.Status.State == EgressState.Offline, "Explicit disconnect did not retire the permit.");
        policy.Pulse();
        await RejectAsync<SecurityException>(() => policy.VerifyAsync(fourth, gateway, gateway.Selected,
            gateway.ConfigurationVersion, CheckName, upstream, false, cancellation));
        Check(policy.Status.State == EgressState.Fault, "A previously used transport was opened again.");
        Console.WriteLine("PASS delayed verification rejects TCP/DNS, stale results discarded, wrong DNS denied, old streams retired");
    }

    private static async Task CheckNoPermitAsync(MihomoGateway gateway, BusinessDnsFixture upstream, CancellationToken cancellation)
    {
        byte[] query = DnsWire.EncodeQuery(new("ordinary.p111.test", DnsWire.A, 0x112));
        byte[] frames = [1, 0, 7, 1, 23, 45, 67, 89, 0x48, 0x0b, 6, 0, (byte)(query.Length + 1), 0, .. query];
        using var input = new MemoryStream(frames);
        using var output = new MemoryStream();
        var channel = new BusinessChannel(gateway, _ => upstream.Endpoint, dnsFixture: upstream);
        await channel.ServeAsync(input, output, () => throw new InvalidOperationException("The fixture has no permit."), cancellation);
        byte[] reply = output.ToArray();
        Check(channel.Opened == 0 && channel.DnsRequests == 0 && reply.Length == query.Length + 6
            && reply.AsSpan(0, 3).SequenceEqual(new byte[] { 5, 0, 0 }) && reply[3] == 7
            && (reply[9] & 15) == DnsWire.ServerFailure,
            "A TCP connection or DNS request passed while verification was held.");
    }

    private static Task<EgressTransport> MakeTransportAsync(Guid registration, CancellationToken cancellation, Action? verify = null)
    {
        var resource = Guid.NewGuid();
        var generation = Guid.NewGuid();
        var challenge = Guid.NewGuid();
        byte[] greeting = Encoding.ASCII.GetBytes($"P110 {resource:D} {generation:N} {challenge:N}\n");
        return EgressTransport.AttachAsync(resource, registration, generation, challenge, new MemoryStream(greeting),
            new MemoryStream(), verify ?? (() => { }), () => true, cancellation);
    }

    private static async Task WaitForFlowClosureAsync(MihomoRuntimeTests.EchoProbe echo, int pid, int expected,
        CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        while (echo.Closed(pid) < expected)
        {
            await Task.Delay(15, deadline.Token);
        }
    }

    private static async Task RejectAsync<T>(Func<Task> test) where T : Exception
    {
        try { await test(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Throws<T>(Action test) where T : Exception
    {
        try { test(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) { throw new InvalidOperationException(message); }
    }
}
