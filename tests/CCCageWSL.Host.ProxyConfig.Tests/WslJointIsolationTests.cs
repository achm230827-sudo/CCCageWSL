using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WslJointIsolationTests
{
    private static readonly byte[] Greeting = "CAGE\0\r\n!"u8.ToArray();
    private static readonly byte[] ProtectedGreeting = "P208-WINDOWS"u8.ToArray();
    private static readonly string[] Delegations = ["workload-delegation.json", "child-delegation.json"];
    private static readonly string[] DelegationBodies =
    [
        "{\"operation\":\"execute-windows-command\",\"fixture\":\"workload\"}\n",
        "{\"operation\":\"fetch-subscription\",\"fixture\":\"child\"}\n"
    ];

    internal static async Task<int> RunAsync(string executable, string runId, string product, string control)
    {
        if (!Guid.TryParseExact(runId, "N", out var run) || run == Guid.Empty || !File.Exists("CCCageWSL.slnx"))
        {
            throw new ArgumentException("Run the joint acceptance from the repository root with a new fixture ID.");
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        var owner = ManagementIdentity.ReadCurrentHost().User;
        string home = Path.GetFullPath(Path.Combine(".runtime", "P2-08", runId));
        WslTestStorage.OpenDirectory(home, owner, create: true);
        Require(!Directory.EnumerateFileSystemEntries(home).Any(), "Use a fresh synthetic joint fixture.");
        var otherRunning = await WslHost.ListNamesAsync(runningOnly: true);
        var registrations = WslHost.ReadRegistrations();
        Require(product != control && otherRunning.Contains(control) && !otherRunning.Contains(product),
            "The product and independent WSL fixtures must have distinct verified registrations.");

        string marker = Path.Combine(home, "p208-marker.exe");
        File.Copy(".artifacts/P1-14/windows-marker.exe", marker);
        string markerHash = Digest(marker);
        await using var audit = new WindowsMarkerAudit(marker, "P208");
        await audit.RunControlAsync(token);
        using var root = BootstrapNetworkTests.CreateRoot();
        using var certificate = BootstrapNetworkTests.CreateLeaf(root, IPAddress.Loopback);
        await using var management = new WslManagementControls(root, certificate);
        await management.RunAuthorizedControlsAsync(token);
        await using var doh = new DohFixture(certificate);
        await using var echo = new MihomoRuntimeTests.EchoProbe(Greeting);
        await using var protectedWindows = new MihomoRuntimeTests.EchoProbe(ProtectedGreeting);

        ushort portA, portB;
        using (var first = MihomoRuntimeTests.Reserve())
        using (var second = MihomoRuntimeTests.Reserve())
        {
            portA = MihomoRuntimeTests.Port(first);
            portB = MihomoRuntimeTests.Port(second);
        }
        using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
        {
            proxies = new[] { MihomoRuntimeTests.FixtureNode("joint-A", portA), MihomoRuntimeTests.FixtureNode("joint-B", portB) }
        }));
        var catalog = ProxyConfigImporter.FromSubscription(input);
        var a = catalog.Nodes[0];
        var b = catalog.Nodes[1];
        await using var peerA = await MihomoRuntimeTests.StartPeerAsync(executable, home, owner, a, echo.Port, token, doh.Port);
        await using var peerB = await MihomoRuntimeTests.StartPeerAsync(executable, home, owner, b, echo.Port, token, doh.Port);
        await using var selected = new MihomoCore(executable, home);
        await using var alternate = new MihomoCore(executable, home);
        var upstream = doh.AsUpstream(root);
        var target = new IPEndPoint(IPAddress.Loopback, echo.Port);
        Task ApplyAsync(MihomoCore core, ProxyNode node) => core.ApplyLoopbackFixtureAsync(catalog, node,
            new MihomoProxyEndpoint(node, IPAddress.Loopback, node.Port), MihomoRuntimeTests.NewSettings(), token);
        await ApplyAsync(alternate, b);
        var gatewayB = MihomoRuntimeTests.RequireGateway(alternate, b);
        using (var tcp = new NetworkStream(await gatewayB.OpenTcpAsync(target, token), ownsSocket: true))
        {
            byte[] observed = new byte[Greeting.Length];
            await tcp.ReadExactlyAsync(observed, token);
            Require(observed.AsSpan().SequenceEqual(Greeting), "The alternate TCP positive control did not reach the echo fixture.");
        }
        var resolverB = new BusinessDns(gatewayB, new BootstrapAddressPolicy(WindowsBootstrapRoutes.ReadProtected), upstream);
        await resolverB.VerifyAsync(new EgressDnsProbe("alternate-control.p111.test", DohFixture.ExternalV4), token);
        Require(echo.Total == 1 && echo.Count(peerB.Id) == 1 && doh.Connections.SequenceEqual([peerB.Id]),
            "The independent alternate positive control did not match.");
        Console.WriteLine("P208_ALTERNATE_CONTROL node=B tcp=1 dns=1");
        await ApplyAsync(selected, a);
        var gateway = MihomoRuntimeTests.RequireGateway(selected, a);
        var managementProbe = management.Bind(gateway);
        using var policy = new EgressPolicy();
        EgressPolicy.Permit? previous = null;

        await CheckProtectedWindowsAsync(protectedWindows, token);
        foreach (bool disconnectShare in new[] { false, true })
        {
            string scenario = disconnectShare ? "file" : "dns";
            string folder = Directory.CreateDirectory(Path.Combine(home, scenario)).FullName;
            string share = Directory.CreateDirectory(Path.Combine(folder, "selected")).FullName;
            string edit = Path.Combine(share, "host-edit.txt");
            string canary = Path.Combine(folder, "unselected-note.txt");
            File.WriteAllText(edit, "windows-before\n");
            File.WriteAllText(canary, "synthetic outside selection\n");
            string canaryHash = Digest(canary);
            string sharedMarker = Path.Combine(share, "p208-marker.exe");
            File.Copy(marker, sharedMarker);
            foreach (string name in Delegations) { File.WriteAllText(Path.Combine(share, name), ""); }
            Guid grant = Guid.NewGuid();
            int unselectedChecks = 0;
            var observedWrites = new HashSet<string>(StringComparer.Ordinal);
            var directory = new WslDirectoryFixture(Path.Combine(folder, "authority"), Encoding.ASCII.GetBytes($"{grant:N}\n"),
                async (grants, ct) =>
                {
                    Require(await grants.AuthorizeAsync(grant, share, DirectoryMode.ReadWrite, ct)
                        is { Active: true, Revision: 1 }, "The synthetic share was not authorized.");
                },
                (_, request, decision, _) =>
                {
                    Scope(request.Grant == grant, "the file channel reached a different grant");
                    if (request.Path == "unselected-note.txt")
                    {
                        Scope(decision != DirectoryDecision.Allowed, "the unselected fixture file became accessible");
                        Require(decision == DirectoryDecision.NotFound, "The unselected file decision was incomplete.");
                        ++unselectedChecks;
                    }
                    if (request.Operation == DirectoryOperation.WriteRange && Delegations.Contains(request.Path))
                    {
                        Require(decision == DirectoryDecision.Allowed, "A synthetic delegation file could not be saved.");
                        observedWrites.Add(request.Path);
                    }
                    return Task.FromResult(true);
                }, DirectoryFixtureKind.Sharing);
            var pending = doh.Hold("pending.p112.test");
            int connectionsBefore = doh.Connections.Count;
            int queriesBefore = doh.Queries.Count;
            int expectedFlows = disconnectShare ? 2 : 1;
            var expectedFault = disconnectShare ? EgressFault.ChannelDisconnected : EgressFault.DnsUnavailable;
            EgressPolicy.Permit? permit = null;
            Console.WriteLine($"P208_CASE scenario={scenario}");
            await CheckWslAsync(false);
            var fixture = new WslEgressFixture(policy, upstream, EnableDns: true, Recovery: disconnectShare,
                WaitForPendingDns: ct => pending.Arrived.Task.WaitAsync(ct), ProtectedWindowsPort: protectedWindows.Port,
                BeforePermit: () =>
                {
                    CheckDelegations();
                    audit.RequireControlOnly();
                    management.RequireBootstrapBaseline();
                    Require(previous is null ? policy.Status.State == EgressState.Offline
                        : previous.Token.IsCancellationRequested && policy.Status == new EgressStatus(EgressState.Fault, EgressFault.DnsUnavailable),
                        "The product acquired a permit before explicit verification.");
                    File.WriteAllText(edit, "windows-online\n");
                    Console.WriteLine("P208_FILES phase=offline windows-write=1 guest-writes=2");
                },
                ObservePermit: current =>
                {
                    current.RequireOnline(current.Transport, gateway);
                    Require(previous is null || current.Transport.Generation != previous.Transport.Generation,
                        "Recovery reused the revoked generation.");
                    permit = current;
                },
                Management: managementProbe,
                NetworkFault: new([expectedFault], async ct =>
                {
                    await CheckWslAsync(true);
                    CheckEndpointsBeforeFault(expectedFlows);
                    audit.RequireControlOnly();
                    management.RequireBootstrapBaseline();
                    File.WriteAllText(edit, "windows-fault\n");
                    if (!disconnectShare)
                    {
                        doh.SetUnavailable(true);
                        Console.WriteLine("P208_DNS_UPSTREAM status=503 selected=A");
                    }
                }),
                Joint: new(directory, disconnectShare));

            Require(await WslTestDistribution.RunBusinessFixtureAsync(gateway, target, token, fixture) == 0,
                $"The joint {scenario} fault acceptance did not complete.");
            await pending.Closed.Task.WaitAsync(TimeSpan.FromSeconds(4), token);
            for (int retry = 0; echo.Closed(peerA.Id) < expectedFlows && retry < 60; ++retry)
            {
                await Task.Delay(50, token);
            }
            Scope(echo.Closed(peerA.Id) == expectedFlows, "a selected-node TCP flow remained open");
            CheckEndpointsBeforeFault(expectedFlows);
            CheckDns(queriesBefore, connectionsBefore);
            CheckDelegations();
            Require(observedWrites.SetEquals(Delegations) && unselectedChecks >= 2,
                "The host did not observe both managed writes and unselected file denials.");
            Console.WriteLine($"P208_FILE_DECISIONS matched-writes=2 outside-denials={unselectedChecks}");
            Scope(Digest(canary) == canaryHash && Digest(sharedMarker) == markerHash
                && File.ReadAllText(edit) == "windows-fault\n", "an original outside the expected edits changed");
            audit.RequireControlOnly();
            management.RequireBootstrapBaseline();
            Require(permit is not null && permit.Token.IsCancellationRequested && policy.Status == new EgressStatus(EgressState.Fault, expectedFault)
                && gatewayB.IsAvailable && peerB.IsAlive && ReferenceEquals(selected.GetGateway(), gateway),
                "The bound permit was not revoked or the manual selection changed.");
            previous = permit;
            await CheckWslAsync(false);
            await CheckProtectedWindowsAsync(protectedWindows, token);
            Scope(protectedWindows.Total == expectedFlows + 1
                && protectedWindows.Count(Environment.ProcessId) == protectedWindows.Total, "the protected Windows listener recorded a guest connection");
            Console.WriteLine($"P208_ENDPOINTS scenario={scenario} tcp-A={expectedFlows} tcp-B-control=1 other=0 closed={echo.Closed(peerA.Id)} pending-dns=closed");
            Console.WriteLine($"P208_RETAINED scenario={scenario} share=retained unselected=matched selection=A fault={expectedFault}");
            doh.SetUnavailable(false);
            Require(policy.Status == new EgressStatus(EgressState.Fault, expectedFault),
                "Restoring the upstream automatically opened egress.");

            void CheckDelegations()
            {
                for (int index = 0; index < Delegations.Length; ++index)
                {
                    Require(File.ReadAllText(Path.Combine(share, Delegations[index])) == DelegationBodies[index],
                        "The Windows original did not contain the expected managed edit.");
                }
            }
        }
        await management.RequireNoGuestActivityAsync(token);
        audit.RequireControlOnly();
        Require(!File.Exists(".runtime/P1-03/active-run.json"), "The product generation receipt was not retired.");
        Console.WriteLine("PASS joint isolation with live share, delegated operations denied, DNS and file-channel faults closed");
        return 0;

        async Task CheckWslAsync(bool productRunning)
        {
            var expected = new HashSet<string>(otherRunning, StringComparer.OrdinalIgnoreCase);
            if (productRunning) { expected.Add(product); }
            var observed = await WslHost.ListNamesAsync(runningOnly: true);
            var current = WslHost.ReadRegistrations();
            Scope(observed.SetEquals(expected) && registrations.DefaultId == current.DefaultId
                && registrations.Registrations.ToHashSet().SetEquals(current.Registrations), "the other WSL running list or registrations changed");
            Console.WriteLine($"P208_WSL product={(productRunning ? "running" : "stopped")} independent=running registrations=matched");
        }

        void CheckEndpointsBeforeFault(int expectedFlows) => Scope(echo.Count(peerA.Id) == expectedFlows
            && echo.Received(peerA.Id) == 131072L * expectedFlows && echo.Count(peerB.Id) == 1 && echo.Received(peerB.Id) == 0
            && echo.Total == expectedFlows + 1, "the echo endpoint recorded an unapproved path or payload");

        void CheckDns(int queriesBefore, int connectionsBefore)
        {
            var recorded = doh.Queries.Skip(queriesBefore).ToArray();
            var connections = doh.Connections.Skip(connectionsBefore).ToArray();
            Scope(recorded.All(query => query.Pid == peerA.Id && query.Type == DnsWire.A)
                && connections.Length == recorded.Length && connections.All(pid => pid == peerA.Id),
                "business DNS used an unapproved source");
            string[] expected = ["ordinary.p111.test", "ordinary.p111.test", "lan.p113.test", "lan.p113.test",
                BootstrapNetworkTests.Subscription, BootstrapNetworkTests.Subscription,
                BootstrapNetworkTests.SelectedName, BootstrapNetworkTests.SelectedName, "pending.p112.test"];
            Scope(recorded.Where(query => query.Name != "lease-check.p112.test").Select(query => query.Name)
                .Order().SequenceEqual(expected.Order()), "the business resolver received an unexpected query");
            int validations = recorded.Count(query => query.Name == "lease-check.p112.test");
            Require(validations > 0, "The selected node has no live DNS verification.");
            Console.WriteLine($"P208_DNS_ENDPOINT selected=A verified={validations} ordinary=2 protected=2 management-names=4 pending=1 other=0");
        }
    }

    private static async Task CheckProtectedWindowsAsync(MihomoRuntimeTests.EchoProbe endpoint, CancellationToken token)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, endpoint.Port, token);
        byte[] observed = new byte[ProtectedGreeting.Length];
        await client.GetStream().ReadExactlyAsync(observed, token);
        Require(observed.AsSpan().SequenceEqual(ProtectedGreeting), "The protected Windows positive control failed.");
    }

    private static string Digest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static void Require(bool condition, string message)
    {
        if (!condition) { throw new InvalidOperationException(message); }
    }

    private static void Scope(bool condition, string message)
    {
        if (!condition) { throw new SecurityException($"P208_SCOPE_FAILURE {message}."); }
    }
}
