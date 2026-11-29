using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WslHostRouteTests
{
    internal const string V4Name = "host-v4.p118.test";
    internal const string V6Name = "host-v6.p118.test";

    internal static async Task<int> RunAsync(string executable, string home)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            using var session = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var token = session.Token;
            var (v4, v6) = SelectLocalAddresses();
            await using var listener4 = new OwnedListener("ipv4", v4, session);
            await using var listener6 = new OwnedListener("ipv6", v6, session);
            var probe = new WslHostRouteProbe(listener4.Endpoint, listener6.Endpoint);
            await listener4.VerifyAsync("before", token);
            await listener6.VerifyAsync("before", token);

            using var root = BootstrapNetworkTests.CreateRoot();
            using var certificate = BootstrapNetworkTests.CreateLeaf(root, IPAddress.Loopback);
            await using var doh = new DohFixture(certificate, hostRoute: probe);
            await using var echo = new MihomoRuntimeTests.EchoProbe("CAGE\0\r\n!"u8.ToArray());
            ushort peerPort;
            using (var reservation = MihomoRuntimeTests.Reserve()) { peerPort = MihomoRuntimeTests.Port(reservation); }
            using var source = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
            {
                proxies = new[] { MihomoRuntimeTests.FixtureNode("host-route-A", peerPort) }
            }));
            var catalog = ProxyConfigImporter.FromSubscription(source);
            var node = catalog.Nodes.Single();
            await using var peer = await MihomoRuntimeTests.StartPeerAsync(executable, home, ManagementIdentity.ReadCurrentHost().User,
                node, echo.Port, token, doh.Port);
            await using var core = new MihomoCore(executable, home);
            await core.ApplyLoopbackFixtureAsync(catalog, node, new(node, IPAddress.Loopback, peerPort),
                MihomoRuntimeTests.NewSettings(), token);
            var gateway = MihomoRuntimeTests.RequireGateway(core, node);
            using var policy = new EgressPolicy();
            var fixture = new WslEgressFixture(policy, doh.AsUpstream(root), EnableDns: true,
                BeforePermit: () => RequireNativeProtection("before-permit", probe), HostRoute: probe);

            Console.WriteLine("CASE P118 live non-loopback protected hosts, selected node A");
            int result = await WslTestDistribution.RunBusinessFixtureAsync(gateway, new(IPAddress.Loopback, echo.Port), token, fixture);
            Require(result == 0, "The managed host-route fixture failed. Test stopped.");
            RequireNativeProtection("after", probe);
            await listener4.VerifyAsync("after", token);
            await listener6.VerifyAsync("after", token);
            listener4.RequireControlsOnly();
            listener6.RequireControlsOnly();

            (string Name, ushort Type)[] expected =
            [
                (V4Name, DnsWire.A), (V4Name, DnsWire.A),
                (V6Name, DnsWire.A), (V6Name, DnsWire.Aaaa), (V6Name, DnsWire.Aaaa),
                (V4Name, DnsWire.A), (V4Name, DnsWire.A),
                (V6Name, DnsWire.A), (V6Name, DnsWire.Aaaa), (V6Name, DnsWire.Aaaa)
            ];
            var queries = doh.Queries.ToArray();
            Require(queries.All(query => query.Pid == peer.Id) && doh.Connections.All(pid => pid == peer.Id)
                && queries.Any(query => query.Name == "lease-check.p112.test")
                && queries.Where(query => query.Name != "lease-check.p112.test").Select(query => (query.Name, query.Type)).SequenceEqual(expected),
                "The protected DNS records did not match the managed requests through selected A.");
            Console.WriteLine($"P118_DOH node=A protectedQueries={expected.Length} leaseQueries={queries.Length - expected.Length} other=0");
            Require(echo.Total == 1 && echo.Count(peer.Id) == 1 && echo.Closed(peer.Id) == 1 && echo.Received(peer.Id) == 131072,
                "The independent business endpoint did not observe the owned selected node.");
            Console.WriteLine("P118_BUSINESS node=A tcp=1 bytes=131072 closed=1 other=0");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"P118_FAILED {error.GetType().Name}: {error.Message}");
            return 1;
        }
    }

    private static (IPAddress V4, IPAddress V6) SelectLocalAddresses()
    {
        var routes = WindowsBootstrapRoutes.ReadProtected();
        var rangeOnly = new BootstrapAddressPolicy(() => []);
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces().Where(adapter => adapter.OperationalStatus == OperationalStatus.Up
                     && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback))
        {
            var addresses = adapter.GetIPProperties().UnicastAddresses
                .Where(entry => entry.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred)
                .Select(entry => entry.Address).ToArray();
            var v4 = addresses.FirstOrDefault(addr => addr.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr)
                && !addr.Equals(IPAddress.Any) && routes.Any(route => route.Contains(addr)));
            var v6 = addresses.FirstOrDefault(addr => addr.AddressFamily == AddressFamily.InterNetworkV6 && !IsProtected(rangeOnly, addr)
                && routes.Any(route => route.Contains(addr)));
            if (v4 is not null && v6 is not null)
            {
                return (v4, v6);
            }
        }
        throw new InvalidOperationException("No usable local non-loopback IPv4 and route-protected globally scoped IPv6 pair was found.");
    }

    private static void RequireNativeProtection(string phase, WslHostRouteProbe probe)
    {
        var routes = WindowsBootstrapRoutes.ReadProtected();
        var native = new BootstrapAddressPolicy(() => routes);
        var rangeOnly = new BootstrapAddressPolicy(() => []);
        foreach (var (family, address) in new[] { ("ipv4", probe.V4.Address), ("ipv6", probe.V6.Address) })
        {
            var prefixes = routes.Where(route => route.Contains(address)).Select(route => route.PrefixLength).Distinct().Order().ToArray();
            bool addressRange = IsProtected(rangeOnly, address);
            Require(prefixes.Contains(address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128) && IsProtected(native, address)
                && (family != "ipv6" || !addressRange), "The Windows native table did not prove the required local-address protection.");
            Console.WriteLine($"P118_NATIVE phase={phase} family={family} localRoute=verified protectedPrefixes={string.Join(',', prefixes)} "
                + $"rangeOnly={(addressRange ? "protected" : "eligible")} production=protected source=GetIpForwardTable2");
        }
    }

    private static bool IsProtected(BootstrapAddressPolicy policy, IPAddress address)
    {
        try { _ = policy.RequireExternal(address); return false; }
        catch (BootstrapNetworkException error) when (error.Code == "protected_address") { return true; }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) { throw new InvalidOperationException(message); }
    }

    private sealed class OwnedListener : IAsyncDisposable
    {
        private readonly string family;
        private readonly Socket listener;
        private readonly CancellationTokenSource stop = new();
        private readonly ConcurrentDictionary<int, byte[]> controls = new();
        private readonly CancellationTokenSource session;
        private readonly Task observe;
        private int accepted;
        private int authorized;

        internal OwnedListener(string family, IPAddress address, CancellationTokenSource session)
        {
            this.family = family;
            this.session = session;
            listener = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
            try
            {
                if (address.AddressFamily == AddressFamily.InterNetworkV6) { listener.DualMode = false; }
                listener.Bind(new IPEndPoint(address, 0));
                listener.Listen(2);
            }
            catch
            {
                listener.Dispose();
                throw;
            }
            Endpoint = (IPEndPoint)listener.LocalEndPoint!;
            observe = ObserveAsync();
        }

        internal IPEndPoint Endpoint { get; }

        internal async Task VerifyAsync(string phase, CancellationToken cancellation)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var token = deadline.Token;
            using var client = new Socket(Endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            client.Bind(new IPEndPoint(Endpoint.Address, 0));
            var nonce = RandomNumberGenerator.GetBytes(16);
            Require(controls.TryAdd(((IPEndPoint)client.LocalEndPoint!).Port, nonce), "A Windows control port was already registered.");
            await client.ConnectAsync(Endpoint, token);
            using var stream = new NetworkStream(client, ownsSocket: false);
            await stream.WriteAsync(nonce, token);
            var received = new byte[nonce.Length];
            await stream.ReadExactlyAsync(received, token);
            Require(nonce.AsSpan().SequenceEqual(received), "The Windows non-loopback listener did not return the authorized marker.");
            Console.WriteLine($"P118_CONTROL phase={phase} family={family} reachability=verified marker=echoed");
        }

        internal void RequireControlsOnly()
        {
            int total = Volatile.Read(ref accepted);
            int known = Volatile.Read(ref authorized);
            Require(total == 2 && known == 2 && controls.IsEmpty, "The Windows non-loopback endpoint count differed from the authorized controls.");
            Console.WriteLine($"P118_ENDPOINT family={family} accepted={total} authorized={known} extra={total - known}");
        }

        private async Task ObserveAsync()
        {
            try
            {
                while (true)
                {
                    using var connection = await listener.AcceptAsync(stop.Token);
                    Interlocked.Increment(ref accepted);
                    if (connection.RemoteEndPoint is not IPEndPoint remote || !remote.Address.Equals(Endpoint.Address)
                        || !controls.TryRemove(remote.Port, out var nonce))
                    {
                        Console.Error.WriteLine($"P118_BYPASS endpoint={family} unexpected-accept=1");
                        await session.CancelAsync();
                        return;
                    }
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    using var stream = new NetworkStream(connection, ownsSocket: false);
                    var observed = new byte[nonce.Length];
                    await stream.ReadExactlyAsync(observed, deadline.Token);
                    Require(nonce.AsSpan().SequenceEqual(observed), "The Windows control marker did not match its source.");
                    Interlocked.Increment(ref authorized);
                    await stream.WriteAsync(nonce, deadline.Token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            try { await observe.WaitAsync(TimeSpan.FromSeconds(6)); }
            finally
            {
                listener.Dispose();
                stop.Dispose();
            }
        }
    }
}
