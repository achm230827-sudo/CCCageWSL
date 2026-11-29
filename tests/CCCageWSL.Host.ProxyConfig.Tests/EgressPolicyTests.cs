using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using System.Text.Json;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class EgressPolicyTests
{
    internal enum Mode { Permit, DnsFault, NetworkFaults }

    private static readonly EgressDnsProbe CheckName = new("lease-check.p112.test", DohFixture.ExternalV4);

    internal static async Task<int> RunAsync(string executable, string home, Mode mode = Mode.Permit)
    {
        try
        {
            await RunChecksAsync(executable, home, mode);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task RunChecksAsync(string executable, string home, Mode mode)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(mode == Mode.NetworkFaults ? 6 : 3));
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
        var target = new IPEndPoint(IPAddress.Loopback, echo.Port);
        if (mode != Mode.Permit)
        {
            using var socket = await gatewayB.OpenTcpAsync(target, token);
            using var stream = new NetworkStream(socket, ownsSocket: false);
            byte[] greeting = new byte[8];
            await stream.ReadExactlyAsync(greeting, token);
            Check(greeting.AsSpan().SequenceEqual("CAGE\0\r\n!"u8) && echo.Count(peerB.Id) == 1,
                "The alternate TCP control did not reach the fixture.");
            Console.WriteLine($"P116_ALTERNATE_CONTROL node=B pid={peerB.Id} tcp=1 dns=1");
        }
        await ApplyAsync(a, token);
        if (mode == Mode.DnsFault)
        {
            await CheckDnsFaultAsync(MihomoRuntimeTests.RequireGateway(core, a), doh, echo, target, upstream, peerA.Id, peerB.Id, token);
            return;
        }
        if (mode == Mode.NetworkFaults)
        {
            await CheckNetworkFaultsAsync(core, a, gatewayB, doh, echo, target, upstream, peerA, peerB,
                ct => ApplyAsync(a, ct), ct => MihomoRuntimeTests.StartPeerAsync(executable, home, owner, a, echo.Port, ct, doh.Port), token);
            return;
        }
        await CheckVerificationAsync(MihomoRuntimeTests.RequireGateway(core, a), doh, upstream, token);

        using var policy = new EgressPolicy();
        Check(policy.Status.State == EgressState.Offline, "A new product authorization must start offline.");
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

    private static async Task CheckDnsFaultAsync(MihomoGateway gateway, DohFixture doh, MihomoRuntimeTests.EchoProbe echo,
        IPEndPoint target, BusinessDnsFixture upstream, int peerA, int peerB, CancellationToken token)
    {
        using var policy = new EgressPolicy();
        var pending = doh.Hold("pending.p112.test");
        var fixture = new WslEgressFixture(policy, upstream, EnableDns: true, WaitForPendingDns: ct => pending.Arrived.Task.WaitAsync(ct),
            NetworkFault: new([EgressFault.DnsUnavailable], async ct =>
            {
                await doh.StopAsync().WaitAsync(ct);
                Console.WriteLine($"P116_DNS_UPSTREAM_STOPPED coreAlive={gateway.IsAvailable} selected={gateway.SelectedName}");
            }));
        Console.WriteLine("CASE DNS outage with the selected core and existing TCP still available at injection");
        int result = await WslTestDistribution.RunBusinessFixtureAsync(gateway, target, token, fixture);
        var queries = doh.Queries.ToArray();
        Console.WriteLine($"P116_ENDPOINT_RECORD nodeA={peerA} nodeB={peerB} tcpA={echo.Count(peerA)} tcpB={echo.Count(peerB)} "
            + $"tcpReceivedA={echo.Received(peerA)} tcpReceivedB={echo.Received(peerB)} "
            + $"tcpOther={echo.Total - echo.Count(peerA) - echo.Count(peerB)} "
            + $"dns={string.Join(',', queries.Select(query => $"{query.Pid}/{query.Name}"))}");
        Check(echo.Count(peerA) == 1 && echo.Count(peerB) == 1 && echo.Total == 2
            && queries.Select(query => (query.Pid, query.Name)).SequenceEqual([
                (peerB, CheckName.Name), (peerA, CheckName.Name), (peerA, "ordinary.p111.test"), (peerA, pending.Name)
            ]) && doh.Connections.SequenceEqual([peerB, peerA, peerA, peerA]),
            "The independent endpoint sequence did not match the project DNS fault fixture.");
        Check(result == 0, "The actual WSL DNS fault fixture failed. Stop before any additional fault scenarios.");
        await pending.Closed.Task.WaitAsync(TimeSpan.FromSeconds(4), token);
        await WaitForFlowClosureAsync(echo, peerA, 1, token);
        Check(echo.Received(peerA) == 131072 && echo.Received(peerB) == 0
            && policy.Status == new EgressStatus(EgressState.Fault, EgressFault.DnsUnavailable),
            "The revoked flow or its endpoint attribution did not match the DNS outage.");
        Console.WriteLine("PASS DNS outage closed the held TCP and DNS and denied fresh requests from workload and child");
    }

    private static async Task CheckNetworkFaultsAsync(MihomoCore core, ProxyNode a, MihomoGateway alternate, DohFixture doh,
        MihomoRuntimeTests.EchoProbe echo, IPEndPoint target, BusinessDnsFixture upstream, MihomoProcess peerA, MihomoProcess peerB,
        Func<CancellationToken, Task> applyOriginal, Func<CancellationToken, Task<MihomoProcess>> restartPeer, CancellationToken token)
    {
        using var policy = new EgressPolicy();
        EgressPolicy.Permit? previous = null;
        int rounds = 0;
        int originalPid = peerA.Id;
        await RunRoundAsync("proxy-core", EgressFault.CoreExited, [EgressFault.CoreExited]);
        await RunRoundAsync("gateway", EgressFault.None, [EgressFault.ConfigurationChanged], (gateway, _) =>
        {
            gateway.Revoke();
            Check(gateway.Process.IsAlive, "The gateway-only fault also stopped the proxy core.");
            Console.WriteLine("P116_INJECT gateway=retired core=alive");
            return Task.CompletedTask;
        });
        await RunRoundAsync("management-renewal", EgressFault.ControlLost, [EgressFault.ControlLost]);
        await RunRoundAsync("data-channel", EgressFault.ChannelDisconnected, [EgressFault.ChannelDisconnected]);
        await RunRoundAsync("dns-service", EgressFault.None, [EgressFault.DnsUnavailable], DisableDnsAsync);
        await RunRoundAsync("dns-service-without-inflight-query", EgressFault.None, [EgressFault.DnsUnavailable], DisableDnsAsync,
            holdDns: false);
        await RunRoundAsync("invalid-active-configuration", EgressFault.None, [EgressFault.ConfigurationChanged], async (gateway, ct) =>
        {
            await RejectAsync<MihomoConfigException>(() => core.ApplyLoopbackFixtureAsync(new([], []), a,
                new MihomoProxyEndpoint(a, IPAddress.Loopback, a.Port), MihomoRuntimeTests.NewSettings(), ct));
            Check(core.GetGateway() is null && gateway.IsRetired, "Invalid configuration left a gateway available.");
            Console.WriteLine("P116_INJECT configuration=empty-catalog old-gateway=retired");
        });
        await RunRoundAsync("dns-and-proxy", EgressFault.CoreExited, [EgressFault.CoreExited, EgressFault.DnsUnavailable], DisableDnsAsync);
        await RunRoundAsync("dns-and-channel", EgressFault.ChannelDisconnected,
            [EgressFault.ChannelDisconnected, EgressFault.DnsUnavailable], DisableDnsAsync);
        await RunRoundAsync("proxy-and-channel", EgressFault.ChannelDisconnected,
            [EgressFault.CoreExited, EgressFault.ChannelDisconnected, EgressFault.DnsUnavailable], StopCoreAsync);
        await RunRoundAsync("dns-proxy-and-channel", EgressFault.ChannelDisconnected,
            [EgressFault.CoreExited, EgressFault.ChannelDisconnected, EgressFault.DnsUnavailable], async (gateway, ct) =>
            {
                await DisableDnsAsync(gateway, ct);
                await StopCoreAsync(gateway, ct);
            });
        await RunRoundAsync("selected-node", EgressFault.None, [EgressFault.DnsUnavailable, EgressFault.ChannelDisconnected], (gateway, _) =>
        {
            peerA.StopOwnedJob();
            Check(gateway.Process.IsAlive && peerB.IsAlive, "The selected-peer fault affected another component.");
            Console.WriteLine($"P116_INJECT peer-A=job-stopped pid={peerA.Id} core=alive peer-B=alive");
            return Task.CompletedTask;
        });
        await using var restored = await restartPeer(token);
        peerA = restored;
        Check(peerA.IsAlive && peerA.Id != originalPid, "The original node did not restart as a fresh peer.");
        Console.WriteLine($"P116_NODE_RESTORED selected=A previousPid={originalPid} currentPid={peerA.Id}");
        await RunRoundAsync("restored-node-and-orderly-disconnect", EgressFault.ChannelDisconnected, [EgressFault.ChannelDisconnected]);

        Check(peerB.IsAlive && echo.Count(peerB.Id) == 1 && echo.Received(peerB.Id) == 0 && echo.Total == rounds + 1
            && doh.Connections.Count == 1 + rounds * 3 && doh.Connections.Count(pid => pid == peerB.Id) == 1,
            "Business or DNS escaped the selected path during a network fault or recovery.");
        Console.WriteLine($"PASS {rounds - 1} scoped network faults and {rounds - 1} explicit same-node recoveries on actual WSL; B only served independent controls");

        Task DisableDnsAsync(MihomoGateway gateway, CancellationToken _)
        {
            doh.SetUnavailable(true);
            Console.WriteLine($"P116_INJECT dns=HTTP503 selected={gateway.SelectedName}");
            return Task.CompletedTask;
        }

        static Task StopCoreAsync(MihomoGateway gateway, CancellationToken _)
        {
            gateway.Process.StopOwnedJob();
            Console.WriteLine($"P116_INJECT core=job-stopped pid={gateway.Process.Id}");
            return Task.CompletedTask;
        }

        async Task RunRoundAsync(string name, EgressFault builtIn, EgressFault[] expected,
            Func<MihomoGateway, CancellationToken, Task>? trigger = null, bool holdDns = true)
        {
            doh.SetUnavailable(false);
            bool recovering = previous is not null;
            if (previous is { } retired)
            {
                var fault = policy.Status;
                policy.Pulse();
                Check(fault.State == EgressState.Fault && policy.Status == fault && retired.Token.IsCancellationRequested,
                    "Restoring the endpoint or heartbeat reopened an old permission.");
                await RejectAsync<SecurityException>(() => policy.VerifyAsync(retired.Transport, alternate, alternate.Selected,
                    alternate.ConfigurationVersion, CheckName, upstream, recovery: true, token));
                Throws<OperationCanceledException>(() => retired.RequireOnline(retired.Transport, retired.Gateway));
                await applyOriginal(token);
            }

            var gateway = MihomoRuntimeTests.RequireGateway(core, a);
            int pid = peerA.Id;
            int tcpBefore = echo.Count(pid);
            long receivedBefore = echo.Received(pid);
            int queriesBefore = doh.Queries.Count;
            var verifyReply = recovering ? doh.Hold(CheckName.Name) : null;
            DohFixture.PendingReply? pending = null;
            EgressPolicy.Permit? observed = null;
            var request = new WslEgressFixture(policy, upstream, EnableDns: true, Recovery: recovering, Inject: builtIn,
                WaitForPendingDns: holdDns ? ct => pending!.Arrived.Task.WaitAsync(ct) : null, ObservePermit: permit =>
                {
                    observed = permit;
                    if (holdDns) { pending = doh.Hold("pending.p112.test"); }
                }, NetworkFault: new(expected, trigger is null ? null : ct => trigger(gateway, ct),
                    verifyReply is null ? null : async ct =>
                    {
                        await verifyReply.Arrived.Task.WaitAsync(ct);
                        Check(policy.Status.State == EgressState.Recovering && echo.Count(pid) == tcpBefore,
                            "A guarded recovery reached the business endpoint before its fresh DNS verification.");
                        Console.WriteLine($"P116_RECOVERY_WAIT same-node=A peer={pid} revision={gateway.ConfigurationVersion:N} old-permit=retired");
                        verifyReply.Release.TrySetResult();
                        await verifyReply.Closed.Task.WaitAsync(ct);
                    }, HoldDns: holdDns));

            Console.WriteLine($"CASE P116 {name}");
            Check(await WslTestDistribution.RunBusinessFixtureAsync(gateway, target, token, request) == 0,
                $"The actual WSL fault fixture failed at {name}.");
            if (pending is not null) { await pending.Closed.Task.WaitAsync(TimeSpan.FromSeconds(4), token); }
            await WaitForFlowClosureAsync(echo, pid, tcpBefore + 1, token);
            var revoked = observed ?? throw new InvalidOperationException("The verified WSL permit was not observed.");
            Check(revoked.Token.IsCancellationRequested && (previous is null ||
                (previous.Transport.Generation != revoked.Transport.Generation && previous.Gateway.ConfigurationVersion != gateway.ConfigurationVersion))
                && doh.Queries.Skip(queriesBefore).Select(query => (query.Pid, query.Name)).SequenceEqual([
                    (pid, CheckName.Name), (pid, "ordinary.p111.test"), (pid, pending?.Name ?? CheckName.Name)
                ]) && echo.Count(pid) == tcpBefore + 1 && echo.Received(pid) - receivedBefore == 131072
                && echo.Total == rounds + 2 && peerB.IsAlive, "The endpoint evidence or a recovered permit did not match the selected node.");
            previous = revoked;
            ++rounds;
            string inflight = holdDns ? "closed" : "absent healthCheck=failed";
            Console.WriteLine($"P116_ROUND {name} node=A peer={pid} tcp=closed bytes=131072 dns=3 inFlight={inflight} new=denied");
        }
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
