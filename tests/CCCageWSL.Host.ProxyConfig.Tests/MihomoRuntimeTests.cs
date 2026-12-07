using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using CCCageWSL.Host;
using Microsoft.Win32.SafeHandles;

[SupportedOSPlatform("windows")]
internal static class MihomoRuntimeTests
{
    private const string OverrideVariable = "CLASH_OVERRIDE_SECRET";
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(8);
    private static readonly byte[] EchoBody = "cccage-p108-echo"u8.ToArray();

    internal static async Task<int> RunAsync(string executable, string homeRoot)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        CancellationToken token = deadline.Token;
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        var owner = ManagementIdentity.Read(identity).User;
        await using var echo = new EchoProbe();
        ushort portA, portB;
        using (var reservationA = Reserve())
        using (var reservationB = Reserve())
        {
            portA = Port(reservationA);
            portB = Port(reservationB);
        }
        using var fixture = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
        {
            proxies = new[] { FixtureNode("fixture-A", portA), FixtureNode("fixture-B", portB) }
        }));
        var catalog = ProxyConfigImporter.FromSubscription(fixture);
        ProxyNode a = catalog.Nodes[0], b = catalog.Nodes[1];
        var endpointA = new MihomoProxyEndpoint(a, IPAddress.Loopback, a.Port);
        var endpointB = new MihomoProxyEndpoint(b, IPAddress.Loopback, b.Port);
        await using var peerA = await StartPeerAsync(executable, homeRoot, owner, a, echo.Port, token);
        await using var peerB = await StartPeerAsync(executable, homeRoot, owner, b, echo.Port, token);
        await using var core = new MihomoCore(executable, homeRoot);
        Check(core.GetGateway() is null, "The core must be offline before an explicit selection.");

        using (var direct = new TcpClient(AddressFamily.InterNetwork))
        {
            await direct.ConnectAsync(IPAddress.Loopback, echo.Port, token);
            await ExchangeAsync(direct.GetStream(), token);
        }
        Check(echo.Count(Environment.ProcessId) == 1, "Direct control was not observed under its host process.");
        Console.WriteLine("PASS independent echo canary observed the direct positive control");

        var settingsA = NewSettings();
        string? original = Environment.GetEnvironmentVariable(OverrideVariable);
        Environment.SetEnvironmentVariable(OverrideVariable, "fixture-ambient-controller-token");
        try
        {
            await core.ApplyLoopbackFixtureAsync(catalog, a, endpointA, settingsA, token);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OverrideVariable, original);
        }
        var gatewayA = RequireGateway(core, a);
        using var flowA = await OpenEchoAsync(gatewayA, echo.Port, token);
        Check(echo.Count(peerA.Id) == 1 && echo.Count(peerB.Id) == 0 && echo.Total == 2,
            "Selection A used an unexpected peer or direct path.");
        Console.WriteLine($"PASS {MihomoProcess.Version} applied A, verified live controller and transferred through peer A only");
        await AssertUnauthorizedHttpAsync(gatewayA, token);
        await AssertUnauthorizedSocksAsync(gatewayA, null, token);
        AssertProtectedHost(core, gatewayA);
        Console.WriteLine("PASS unauthorized controller read/write, SOCKS, Windows token, private home and process handles denied");

        var settingsB = NewSettings();
        await core.ApplyLoopbackFixtureAsync(catalog, b, endpointB, settingsB, token);
        var gatewayB = RequireGateway(core, b);
        await AssertFlowClosedAsync(flowA, token);
        AssertRetired(gatewayA);
        await ExpectAsync<IOException>(async () => { using var obsolete = await gatewayA.ConnectAsync(token); });
        await AssertUnauthorizedSocksAsync(gatewayB, gatewayA.Password, token);
        using var flowB = await OpenEchoAsync(gatewayB, echo.Port, token);
        Check(gatewayB.Process.Id != gatewayA.Process.Id && echo.Count(peerA.Id) == 1
            && echo.Count(peerB.Id) == 1 && echo.Total == 3, "Selection B did not exclusively use peer B.");
        Console.WriteLine("PASS explicit B replaced A, closed old flow/listeners and rejected old business credential");

        // Hold a project-owned port to force a real listener activation failure.
        using (Socket occupied = Reserve())
        {
            var failed = NewSettings() with { ControllerPort = Port(occupied) };
            await ExpectAsync<MihomoCoreException>(() => core.ApplyLoopbackFixtureAsync(catalog, a, endpointA, failed, token));
            Check(WindowsLoopback.ListenerOwner(Port(occupied)) == Environment.ProcessId && !occupied.Poll(0, SelectMode.SelectRead),
                "The controller probe reached the foreign listener.");
            Check(core.GetGateway() is null && WindowsLoopback.ListenerOwner(failed.ProxyPort) is null,
                "Failed activation published or left behind a business listener.");
        }
        await AssertFlowClosedAsync(flowB, token);
        AssertRetired(gatewayB);
        Check(echo.Total == 3 && peerA.IsAlive && peerB.IsAlive, "The failed activation used another peer or affected the fixtures.");
        Console.WriteLine("PASS controller collision retired the old flow and partial core, issued no gateway, and sent no credentials to the other listener");

        var settingsRetry = NewSettings();
        await core.ApplyLoopbackFixtureAsync(catalog, a, endpointA, settingsRetry, token);
        var gatewayRetry = RequireGateway(core, a);
        using (var retryFlow = await OpenEchoAsync(gatewayRetry, echo.Port, token))
        {
            Check(echo.Count(peerA.Id) == 2 && echo.Total == 4, "Explicit retry did not use peer A.");
        }
        await peerA.DisposeAsync();
        using (var unavailable = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            unavailable.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                using var failed = await OpenEchoAsync(gatewayRetry, echo.Port, unavailable.Token);
                throw new InvalidOperationException("The selected peer is stopped but business still succeeded.");
            }
            catch (Exception failure) when (failure is IOException or SocketException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
            }
        }
        Check(peerB.IsAlive && echo.Count(peerB.Id) == 1 && echo.Total == 4
            && RequireGateway(core, a).Process.Id == gatewayRetry.Process.Id, "The core changed peer or used a direct path on failure.");
        Console.WriteLine("PASS stopped selected peer blocked new business without switching to healthy B or going direct");

        await core.StopAsync();
        AssertRetired(gatewayRetry);
        Check(core.GetGateway() is null && peerB.IsAlive, "Targeted stop affected an unrelated fixture or left an active gateway.");
        Console.WriteLine("PASS targeted stop closed only the owned core and preserved the independent peer");

        var syntaxSettings = NewSettings();
        var valid = MihomoRuntimeConfig.GenerateLoopbackFixture(catalog, b, endpointB, syntaxSettings);
        byte[] full = valid.Yaml.ToArray();
        int closingBrace = Array.LastIndexOf(full, (byte)'}');
        Check(closingBrace >= 0, "Expected a complete flow mapping.");
        await using (var truncated = await MihomoProcess.StartAsync(executable, homeRoot, owner, full.AsMemory(0, closingBrace), token))
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(StepTimeout);
            Check(await truncated.WaitForExitAsync(limit.Token) != 0
                && WindowsLoopback.ListenerOwner(syntaxSettings.ControllerPort) is null
                && WindowsLoopback.ListenerOwner(syntaxSettings.ProxyPort) is null, "A partial stdin document was applied.");
        }
        Console.WriteLine("PASS pinned core rejected truncated configuration without binding either listener");

        using var productionFixture = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
        {
            proxies = new[] { FixtureNode("fixture-approved", 443, "198.51.100.8") }
        }));
        var productionCatalog = ProxyConfigImporter.FromSubscription(productionFixture);
        var approved = productionCatalog.Nodes.Single();
        var approvedEndpoint = new MihomoProxyEndpoint(approved, IPAddress.Parse(approved.Server), approved.Port);
        var productionSettings = NewSettings();
        await core.ApplyAsync(productionCatalog, approved, approvedEndpoint, productionSettings, token);
        var productionGateway = RequireGateway(core, approved);
        await ExpectAsync<MihomoConfigException>(() =>
            core.ApplyAsync(new([], []), approved, approvedEndpoint, productionSettings, token));
        AssertRetired(productionGateway);
        Check(core.GetGateway() is null, "A rejected selection retained the previous gateway.");
        Console.WriteLine("PASS normal application verified the owned core and revoked it on invalid selection");
        Console.WriteLine($"PASS canary connections direct-control=1 peer-A={echo.Count(peerA.Id)} peer-B={echo.Count(peerB.Id)} other={echo.Total - 4}");
        await VerifyVlessRealityAsync(executable, homeRoot, owner, core, echo, token);
        return 0;
    }

    private static async Task VerifyVlessRealityAsync(string executable, string homeRoot, SecurityIdentifier owner,
        MihomoCore core, EchoProbe echo, CancellationToken token)
    {
        const string serverName = "reality.p108.test";
        const string shortId = "00010203";
        const string uuid = "a3929ebc-3f2b-4ab4-819b-a43c72cf26c0";
        const string flow = "xtls-rprx-vision";
        // A published X25519 test vector used only by the loopback listener and client.
        string privateKey = Base64Url("77076D0A7318A57D3C16C17251B26645DF4C2F87EBC0992AB177FBA51DB92C2A");
        string publicKey = Base64Url("8520F0098930A754748B7DDCB43EF75A0DBF3A0D26381AF4EBA4A98EAA9B4E6A");
        static string Base64Url(string hex) => Convert.ToBase64String(Convert.FromHexString(hex)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        ushort peerPort, tlsPort;
        using (var peerSocket = Reserve())
        using (var tlsSocket = Reserve())
        {
            peerPort = Port(peerSocket);
            tlsPort = Port(tlsSocket);
        }
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={serverName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(serverName);
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var tlsTarget = new Dictionary<string, object>
        {
            ["name"] = "fixture-tls-target", ["type"] = "vless", ["listen"] = "127.0.0.1", ["port"] = tlsPort.ToString(),
            ["users"] = new[] { new { username = "tls-fixture", uuid } }, ["grpc-service-name"] = "fixture",
            ["certificate"] = certificate.ExportCertificatePem(), ["private-key"] = rsa.ExportPkcs8PrivateKeyPem()
        };
        var realityPeer = new Dictionary<string, object>
        {
            ["name"] = "fixture-reality-peer", ["type"] = "vless", ["listen"] = "127.0.0.1", ["port"] = peerPort.ToString(),
            ["users"] = new[] { new { username = "reality-fixture", uuid, flow } },
            ["reality-config"] = new Dictionary<string, object>
            {
                ["dest"] = $"127.0.0.1:{tlsPort}", ["private-key"] = privateKey,
                ["short-id"] = new[] { shortId }, ["server-names"] = new[] { serverName }
            }
        };
        await using var peer = await StartLoopbackPeerAsync(executable, homeRoot, owner, [tlsTarget, realityPeer], peerPort,
            echo.Port, token, tlsPort);
        using var fixture = new MemoryStream(Encoding.UTF8.GetBytes($$"""
            proxies:
              - name: vless-reality-test
                type: vless
                server: 127.0.0.1
                port: {{peerPort}}
                uuid: {{uuid}}
                tls: true
                servername: {{serverName}}
                flow: {{flow}}
                client-fingerprint: chrome120
                reality-opts: { public-key: {{publicKey}}, short-id: "{{shortId}}" }
            """));
        var catalog = ProxyConfigImporter.FromSubscription(fixture);
        var selected = catalog.Nodes.Single();
        await core.ApplyLoopbackFixtureAsync(catalog, selected, new(selected, IPAddress.Loopback, peerPort), NewSettings(), token);
        int before = echo.Total;
        using var stream = await OpenEchoAsync(RequireGateway(core, selected), echo.Port, token);
        Check(echo.Total == before + 1 && echo.Count(peer.Id) == 1, "The VLESS REALITY echo did not use only the selected fixture.");
        await core.StopAsync();
        await AssertFlowClosedAsync(stream, token);
        Console.WriteLine("PASS VLESS REALITY Vision authenticated and used only the selected loopback peer");
    }

    internal static object FixtureNode(string name, ushort port, string host = "127.0.0.1") => new
    {
        name, port, type = "ss", server = host, cipher = "aes-128-gcm", password = $"{name}-test-only"
    };

    internal static async Task<MihomoProcess> StartPeerAsync(
        string exe, string root, SecurityIdentifier owner, ProxyNode node, ushort echoPort, CancellationToken cancellation,
        params ushort[] additionalLoopbackPorts)
    {
        object listener;
        if (node.Vless is { } vless)
        {
            var options = new Dictionary<string, object>
            {
                ["name"] = "fixture-peer", ["type"] = "vless", ["listen"] = "127.0.0.1", ["port"] = node.Port.ToString(),
                ["users"] = new[] { new { username = "fixture", uuid = vless.Uuid } }, ["allow-insecure"] = true
            };
            if (vless.Xhttp is { } xhttp)
            {
                options["xhttp-config"] = new { path = xhttp.Path, host = xhttp.Host, mode = xhttp.Mode };
            }
            listener = options;
        }
        else
        {
            listener = new { name = "fixture-peer", type = "shadowsocks", listen = "127.0.0.1", port = node.Port.ToString(),
                cipher = node.Cipher, password = node.Password, udp = false };
        }
        return await StartLoopbackPeerAsync(exe, root, owner, [listener], node.Port, echoPort, cancellation, additionalLoopbackPorts);
    }

    private static async Task<MihomoProcess> StartLoopbackPeerAsync(string exe, string root, SecurityIdentifier owner,
        object[] listeners, ushort peerPort, ushort echoPort, CancellationToken cancellation, params ushort[] additionalLoopbackPorts)
    {
        string[] rules = [.. additionalLoopbackPorts.Prepend(echoPort)
            .Select(port => $"AND,((IP-CIDR,127.0.0.1/32,no-resolve),(DST-PORT,{port})),DIRECT"), "MATCH,REJECT"];
        var config = new Dictionary<string, object>
        {
            ["mode"] = "rule",
            ["allow-lan"] = false,
            ["geo-auto-update"] = false,
            ["listeners"] = listeners,
            ["rules"] = rules
        };
        var process = await MihomoProcess.StartAsync(exe, root, owner, JsonSerializer.SerializeToUtf8Bytes(config), cancellation);
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            startup.CancelAfter(StepTimeout);
            while (WindowsLoopback.ListenerOwner(peerPort) != process.Id)
            {
                Check(process.IsAlive, "The isolated proxy peer exited before owning its listener.");
                await Task.Delay(25, startup.Token);
            }
            return process;
        }
        catch
        {
            await process.DisposeAsync();
            throw;
        }
    }

    internal static MihomoGateway RequireGateway(MihomoCore core, ProxyNode node)
    {
        var gateway = core.GetGateway();
        Check(gateway?.SelectedName == node.Name, "The host did not publish the selected and verified generation.");
        return gateway!;
    }

    private static void AssertRetired(MihomoGateway gateway)
    {
        Check(!gateway.Process.IsAlive && WindowsLoopback.ListenerOwner(gateway.Port) is null
            && WindowsLoopback.ListenerOwner(gateway.ControllerPort) is null, "The retired generation still has a process or listener.");
    }

    private static void AssertProtectedHost(MihomoCore core, MihomoGateway gateway)
    {
        string home = gateway.Process.Home;
        Check(!Directory.EnumerateFiles(home).Any(path => Path.GetExtension(path) is ".yaml" or ".yml" or ".json"),
            "The private home contains a runtime configuration file.");
        string sentinel = Path.Combine(home, "acl-probe");
        File.WriteAllText(sentinel, "project fixture");
        try
        {
            Check(File.ReadAllText(sentinel) == "project fixture", "The host cannot access its project-only private home.");
            using (var access = OpenProcess(0x0010 | 0x0040, false, gateway.Process.Id))
            {
                Check(!access.IsInvalid, "The authorized Windows identity cannot open its child process.");
            }
            if (!ImpersonateAnonymousToken(GetCurrentThread()))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            try
            {
                ExpectAccessDenied(() => File.ReadAllText(sentinel));
                ExpectAccessDenied(() => core.GetGateway());
                foreach (int pid in new[] { gateway.Process.Id, Environment.ProcessId })
                {
                    using var access = OpenProcess(0x0010 | 0x0040, false, pid);
                    Check(access.IsInvalid && Marshal.GetLastPInvokeError() == 5, "Anonymous process memory or handle access was granted.");
                }
            }
            finally
            {
                if (!RevertToSelf())
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }
            }
        }
        finally
        {
            File.Delete(sentinel);
        }
    }

    private static async Task AssertUnauthorizedHttpAsync(MihomoGateway gateway, CancellationToken token)
    {
        using var transport = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        using var http = new HttpClient(transport) { BaseAddress = new Uri($"http://127.0.0.1:{gateway.ControllerPort}/"), Timeout = StepTimeout };
        foreach (string path in new[] { "configs", "proxies", "rules" })
        {
            using var response = await http.GetAsync(path, token);
            Check(response.StatusCode == HttpStatusCode.Unauthorized, "An unauthenticated local caller accessed the controller.");
        }
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-wrong-secret");
        using var patch = await http.PatchAsync("configs", new StringContent("{}", Encoding.UTF8, "application/json"), token);
        Check(patch.StatusCode == HttpStatusCode.Unauthorized, "An invalid controller credential authorized a mutation.");
    }

    private static async Task AssertUnauthorizedSocksAsync(MihomoGateway gateway, string? stalePassword, CancellationToken token)
    {
        using var socket = await gateway.ConnectAsync(token);
        using var stream = new NetworkStream(socket);
        if (stalePassword is null)
        {
            await stream.WriteAsync(new byte[] { 5, 1, 0 }, token);
            byte[] reply = new byte[2];
            await stream.ReadExactlyAsync(reply, token);
            if (reply.AsSpan().SequenceEqual(new byte[] { 5, 255 }))
            {
                return;
            }
            Check(reply.AsSpan().SequenceEqual(new byte[] { 5, 2 }), "The business listener accepted a no-authentication method.");
            // This Mihomo version requests a password even when the client offers only no authentication.
            await stream.WriteAsync(new byte[] { 1, 0 }, token);
            await stream.ReadExactlyAsync(reply, token);
            Check(reply.AsSpan().SequenceEqual(new byte[] { 1, 1 }), "The business listener did not reject empty credentials.");
        }
        else
        {
            Check(!await AuthenticateAsync(stream, stalePassword, token), "The new business listener accepted the retired credential.");
        }
    }

    private static async Task<NetworkStream> OpenEchoAsync(MihomoGateway gateway, ushort echoPort, CancellationToken token)
    {
        var stream = new NetworkStream(await gateway.ConnectAsync(token), ownsSocket: true);
        try
        {
            Check(await AuthenticateAsync(stream, gateway.Password, token), "The authorized gateway credential was refused.");
            await stream.WriteAsync(new byte[] { 5, 1, 0, 1, 127, 0, 0, 1, (byte)(echoPort >> 8), (byte)echoPort }, token);
            byte[] reply = new byte[4];
            await stream.ReadExactlyAsync(reply, token);
            if (reply[0] != 5 || reply[1] != 0)
            {
                throw new IOException("The selected proxy could not connect to the test endpoint.");
            }
            int addressLength = reply[3] switch
            {
                1 => 4,
                4 => 16,
                _ => throw new IOException("Unexpected SOCKS address type.")
            };
            await stream.ReadExactlyAsync(new byte[addressLength + 2], token);
            await ExchangeAsync(stream, token);
            return stream;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    private static async Task<bool> AuthenticateAsync(NetworkStream stream, string password, CancellationToken token)
    {
        await stream.WriteAsync(new byte[] { 5, 1, 2 }, token);
        byte[] reply = new byte[2];
        await stream.ReadExactlyAsync(reply, token);
        Check(reply.AsSpan().SequenceEqual(new byte[] { 5, 2 }), "The SOCKS listener did not require password authentication.");
        byte[] user = Encoding.ASCII.GetBytes(MihomoRuntimeConfig.GatewayUser);
        byte[] key = Encoding.ASCII.GetBytes(password);
        byte[] request = [1, (byte)user.Length, .. user, (byte)key.Length, .. key];
        await stream.WriteAsync(request, token);
        await stream.ReadExactlyAsync(reply, token);
        return reply.AsSpan().SequenceEqual(new byte[] { 1, 0 });
    }

    private static async Task ExchangeAsync(NetworkStream stream, CancellationToken token)
    {
        await stream.WriteAsync(EchoBody, token);
        byte[] echoed = new byte[EchoBody.Length];
        await stream.ReadExactlyAsync(echoed, token);
        Check(echoed.AsSpan().SequenceEqual(EchoBody), "The test endpoint did not return the probe bytes.");
    }

    private static async Task AssertFlowClosedAsync(NetworkStream stream, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(StepTimeout);
        try
        {
            Check(await stream.ReadAsync(new byte[1], deadline.Token) == 0, "The retired flow remained open.");
        }
        catch (IOException)
        {
            // A reset also closes the retired TCP flow.
        }
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void ExpectAccessDenied(Func<object?> action)
    {
        try { _ = action(); }
        catch (Exception error) when (error is UnauthorizedAccessException or SecurityException
            || error is Win32Exception { NativeErrorCode: 5 }) { return; }
        throw new InvalidOperationException("An unauthorized Windows identity retained access.");
    }

    internal static Socket Reserve()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        socket.Listen();
        return socket;
    }

    internal static ushort Port(Socket socket) => (ushort)((IPEndPoint)socket.LocalEndPoint!).Port;

    internal static MihomoHostSettings NewSettings()
    {
        using var proxy = Reserve();
        using var control = Reserve();
        return new MihomoHostSettings(Port(proxy), Port(control), IPAddress.Parse("192.0.2.53"));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) { throw new InvalidOperationException(message); }
    }

    internal sealed class EchoProbe : IAsyncDisposable
    {
        private readonly Socket listener = Reserve();
        private readonly CancellationTokenSource stop = new();
        private readonly ConcurrentDictionary<int, int> connections = new();
        private readonly ConcurrentDictionary<int, int> closed = new();
        private readonly ConcurrentDictionary<int, long> received = new();
        private readonly byte[]? greeting;
        private readonly Task accept;

        internal EchoProbe(byte[]? greeting = null)
        {
            this.greeting = greeting;
            accept = AcceptAsync();
        }

        internal ushort Port => MihomoRuntimeTests.Port(listener);
        internal int Total => connections.Values.Sum();
        internal int Count(int pid) => connections.GetValueOrDefault(pid);
        internal int Closed(int pid) => closed.GetValueOrDefault(pid);
        internal long Received(int pid) => received.GetValueOrDefault(pid);

        private async Task AcceptAsync()
        {
            var sessions = new List<Task>();
            try
            {
                while (true)
                {
                    Socket client = await listener.AcceptAsync(stop.Token);
                    sessions.Add(EchoAsync(client));
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { await Task.WhenAll(sessions); }
        }

        private async Task EchoAsync(Socket client)
        {
            using var stream = new NetworkStream(client, ownsSocket: true);
            int? origin = WindowsLoopback.PeerOwner(client);
            for (int attempt = 0; origin is null && attempt < 5; attempt++)
            {
                await Task.Delay(10, stop.Token);
                origin = WindowsLoopback.PeerOwner(client);
            }
            int pid = origin ?? -1;
            connections.AddOrUpdate(pid, 1, (_, count) => count + 1);
            byte[] buffer = new byte[8192];
            try
            {
                if (greeting is not null)
                {
                    await stream.WriteAsync(greeting, stop.Token);
                }
                int copied;
                while ((copied = await stream.ReadAsync(buffer, stop.Token)) != 0)
                {
                    received.AddOrUpdate(pid, copied, (_, count) => count + copied);
                    await stream.WriteAsync(buffer.AsMemory(0, copied), stop.Token);
                }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException) { }
            finally { closed.AddOrUpdate(pid, 1, (_, count) => count + 1); }
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            try { await accept.WaitAsync(StepTimeout); }
            finally
            {
                listener.Dispose();
                stop.Dispose();
            }
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImpersonateAnonymousToken(IntPtr thread);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RevertToSelf();
}
