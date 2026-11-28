using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CCCageWSL.Host;

internal sealed class MihomoCoreException(string message) : IOException(message);

[SupportedOSPlatform("windows")]
internal sealed class MihomoCore(string executable, string homeRoot) : IAsyncDisposable
{
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly ManagementIdentity owner = ManagementIdentity.ReadCurrentHost();
    private MihomoProcess? child;
    private MihomoGateway? gateway;

    internal Task ApplyAsync(
        ProxyImportResult catalog, ProxyNode? selected, MihomoProxyEndpoint? endpoint, MihomoHostSettings settings,
        CancellationToken cancellation = default) =>
        ReplaceAsync(() => MihomoRuntimeConfig.Generate(catalog, selected, endpoint, settings), cancellation);

    internal Task ApplyLoopbackFixtureAsync(
        ProxyImportResult catalog, ProxyNode? selected, MihomoProxyEndpoint? endpoint, MihomoHostSettings settings,
        CancellationToken cancellation = default) =>
        ReplaceAsync(() => MihomoRuntimeConfig.GenerateLoopbackFixture(catalog, selected, endpoint, settings), cancellation);

    internal MihomoGateway? GetGateway()
    {
        RequireOwner();
        MihomoGateway? current = Volatile.Read(ref gateway);
        return current?.IsAvailable == true ? current : null;
    }

    private async Task ReplaceAsync(Func<MihomoRuntimeConfig> generate, CancellationToken cancellation)
    {
        RequireOwner();
        await lifecycle.WaitAsync(cancellation);
        try
        {
            await RetireAsync();
            cancellation.ThrowIfCancellationRequested();
            var config = generate();
            byte[] candidate = config.Yaml.ToArray();
            try
            {
                config.VerifyCandidate(candidate);
                child = await MihomoProcess.StartAsync(executable, homeRoot, owner.User, candidate, cancellation);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(candidate);
            }
            try
            {
                await VerifyLoadAsync(child, config, cancellation);
                cancellation.ThrowIfCancellationRequested();
                Volatile.Write(ref gateway, new MihomoGateway(child, config));
            }
            catch
            {
                await RetireAsync();
                cancellation.ThrowIfCancellationRequested();
                throw new MihomoCoreException("The pinned Mihomo process did not verify its listeners and active selection.");
            }
        }
        finally
        {
            lifecycle.Release();
        }
    }

    private async Task RetireAsync()
    {
        Interlocked.Exchange(ref gateway, null)?.Revoke();
        if (child is not null)
        {
            await child.DisposeAsync();
            child = null;
        }
    }

    internal async Task StopAsync()
    {
        RequireOwner();
        await lifecycle.WaitAsync();
        try
        {
            await RetireAsync();
        }
        finally
        {
            lifecycle.Release();
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private void RequireOwner()
    {
        if (ManagementIdentity.ReadCurrentHost() != owner)
        {
            throw new SecurityException("The core operations belong to the originating Windows logon.");
        }
    }

    private static async Task VerifyLoadAsync(MihomoProcess process, MihomoRuntimeConfig config, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        CancellationToken token = deadline.Token;
        int controlPort = config.Settings.ControllerPort;
        int businessPort = config.Settings.ProxyPort;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int? control = WindowsLoopback.ListenerOwner(controlPort);
            int? business = WindowsLoopback.ListenerOwner(businessPort);
            if (!process.IsAlive || control is int c && c != process.Id || business is int b && b != process.Id)
            {
                throw new IOException("The expected process does not own both configured listeners.");
            }
            if (control == process.Id && business == process.Id)
            {
                break;
            }
            await Task.Delay(35, token);
        }

        using var transport = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = async (_, ct) => new NetworkStream(await WindowsLoopback.ConnectOwnedAsync(controlPort, process.Id, ct), ownsSocket: true)
        };
        using var http = new HttpClient(transport) { BaseAddress = new Uri($"http://127.0.0.1:{controlPort}/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.ControllerSecret);

        using var version = await GetAsync(http, "version", token);
        using var runtime = await GetAsync(http, "configs", token);
        using var rules = await GetAsync(http, "rules", token);
        using var selected = await GetAsync(http, $"proxies/{MihomoRuntimeConfig.SelectedProxy}", token);
        JsonElement state = runtime.RootElement;
        JsonElement route = rules.RootElement.GetProperty("rules");
        JsonElement node = selected.RootElement;
        string protocol = config.Selected.Protocol == ProxyProtocol.Shadowsocks ? "Shadowsocks" : "Trojan";
        if (version.RootElement.GetProperty("version").GetString() != MihomoProcess.Version
            || state.GetProperty("mode").GetString() != "rule" || state.GetProperty("allow-lan").GetBoolean()
            || state.GetProperty("mixed-port").GetInt32() != businessPort
            || node.GetProperty("name").GetString() != MihomoRuntimeConfig.SelectedProxy
            || node.GetProperty("type").GetString() != protocol || node.GetProperty("udp").GetBoolean() != config.Selected.Udp
            || route.GetArrayLength() != 2 || !MatchesRule(route[0], MihomoRuntimeConfig.SelectedProxy) || !MatchesRule(route[1], "REJECT")
            || !process.IsAlive)
        {
            throw new IOException("The live core settings do not match the generated configuration.");
        }
    }

    private static bool MatchesRule(JsonElement rule, string proxy) =>
        rule.GetProperty("proxy").GetString() == proxy && rule.GetProperty("type").GetString() == "Match"
        && (!rule.TryGetProperty("extra", out var extra) || !extra.GetProperty("disabled").GetBoolean());

    private static async Task<JsonDocument> GetAsync(HttpClient http, string operation, CancellationToken cancellation)
    {
        using var reply = await http.GetAsync(operation, cancellation);
        reply.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(cancellation));
    }
}

[SupportedOSPlatform("windows")]
internal sealed class MihomoGateway(MihomoProcess process, MihomoRuntimeConfig config)
{
    private int revoked;
    internal MihomoProcess Process { get; } = process;
    internal ProxyNode Selected { get; } = config.Selected;
    internal Guid ConfigurationVersion { get; } = Guid.NewGuid();
    internal string SelectedName { get; } = config.Selected.Name;
    internal ushort Port { get; } = config.Settings.ProxyPort;
    internal ushort ControllerPort { get; } = config.Settings.ControllerPort;
    internal IPAddress DnsAddress { get; } = config.Settings.DnsAddress;
    internal string Password { get; } = config.GatewayPassword;

    internal bool IsRetired => Volatile.Read(ref revoked) != 0;
    internal bool IsAvailable => !IsRetired && Process.IsAlive;

    internal void Revoke() => Interlocked.Exchange(ref revoked, 1);

    internal async ValueTask<Socket> ConnectAsync(CancellationToken cancellation)
    {
        if (!IsAvailable)
        {
            throw new IOException("The selected core generation is offline.");
        }
        var socket = await WindowsLoopback.ConnectOwnedAsync(Port, Process.Id, cancellation);
        if (IsAvailable)
        {
            return socket;
        }
        socket.Dispose();
        throw new IOException("The selected core generation has been retired.");
    }

    internal async Task<Socket> OpenTcpAsync(IPEndPoint target, CancellationToken cancellation)
    {
        var socket = await ConnectAsync(cancellation);
        try
        {
            using var stream = new NetworkStream(socket, ownsSocket: false);
            var negotiation = new byte[2];
            await stream.WriteAsync(new byte[] { 5, 1, 2 }, cancellation);
            await stream.ReadExactlyAsync(negotiation, cancellation);
            if (negotiation[0] != 5 || negotiation[1] != 2)
            {
                throw new IOException("The owned Mihomo listener did not require authentication.");
            }

            const string user = MihomoRuntimeConfig.GatewayUser;
            byte[] auth = new byte[3 + user.Length + Password.Length];
            try
            {
                auth[0] = 1;
                auth[1] = (byte)user.Length;
                Encoding.ASCII.GetBytes(user, auth.AsSpan(2));
                auth[2 + user.Length] = (byte)Password.Length;
                Encoding.ASCII.GetBytes(Password, auth.AsSpan(3 + user.Length));
                await stream.WriteAsync(auth, cancellation);
                await stream.ReadExactlyAsync(negotiation, cancellation);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(auth);
            }
            if (negotiation[0] != 1 || negotiation[1] != 0)
            {
                throw new IOException("The owned Mihomo listener refused the gateway credential.");
            }

            byte[] address = target.Address.GetAddressBytes();
            byte[] request = [5, 1, 0, address.Length == 4 ? (byte)1 : (byte)4, .. address, 0, 0];
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(request.Length - 2), checked((ushort)target.Port));
            await stream.WriteAsync(request, cancellation);
            var response = new byte[4];
            await stream.ReadExactlyAsync(response, cancellation);
            if (response[0] != 5 || response[1] != 0 || response[2] != 0 || response[3] is not (1 or 4) || !IsAvailable)
            {
                throw new IOException("The selected node did not open the TCP flow.");
            }
            await stream.ReadExactlyAsync(new byte[response[3] == 1 ? 6 : 18], cancellation);
            if (!IsAvailable)
            {
                throw new IOException("The selected core generation was retired during the TCP open.");
            }
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
