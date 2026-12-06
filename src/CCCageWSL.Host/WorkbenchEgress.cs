using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal sealed record WorkbenchEgressFixture(BusinessDnsFixture Dns, EgressDnsProbe Probe,
    Func<MihomoGateway, CancellationToken, Task> VerifyBusiness, Func<IPEndPoint, IPEndPoint?> MapTarget);

[SupportedOSPlatform("windows")]
internal sealed class WorkbenchEgress : IAsyncDisposable
{
    private const string BusinessCheckHost = "www.cloudflare.com";
    private static readonly IPAddress DnsAddress = IPAddress.Parse("1.1.1.1");
    private static readonly EgressDnsProbe DnsCheck = new("one.one.one.one", DnsAddress, IPAddress.Parse("1.0.0.1"));
    private readonly EgressPolicy policy;
    private readonly CancellationTokenSource close = new();
    private readonly TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task completion;
    private readonly Action<EgressFault> captureFault;
    private int faultRecorded;
    private int revoking;
    private volatile EgressFault fault;

    internal WorkbenchEgress(WslTestLifecycle.WorkbenchRun run, BootstrapNetwork bootstrap, ProxyImportResult catalog,
        ProxyNode selected, WorkbenchEgressFixture? fixture, Action<EgressFault> captureFault)
    {
        this.captureFault = captureFault;
        policy = new(RecordFault);
        completion = RunAsync(run, bootstrap, catalog, selected, fixture);
    }

    internal Task<bool> Ready => ready.Task;

    internal EgressStatus Status
    {
        get
        {
            var status = policy.Status;
            var failed = fault;
            if (failed != EgressFault.None) return new(EgressState.Fault, failed);
            return status.State == EgressState.Online && !Ready.IsCompletedSuccessfully
                ? new(EgressState.Verifying, EgressFault.None) : status;
        }
    }

    internal void Revoke()
    {
        // The relay can finish as soon as the permit is revoked.
        if (Interlocked.Exchange(ref revoking, 1) != 0) return;
        policy.Disconnect();
        close.Cancel();
    }

    private bool IsRevoking => Volatile.Read(ref revoking) != 0;

    private async Task RunAsync(WslTestLifecycle.WorkbenchRun run, BootstrapNetwork bootstrap, ProxyImportResult catalog,
        ProxyNode selected, WorkbenchEgressFixture? fixture)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(close.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(38));
        var token = startup.Token;
        var failedStep = EgressFault.ConfigurationChanged;
        try
        {
            string root = Directory.GetCurrentDirectory();
            var settings = ChooseSettings();
            await using var core = new MihomoCore(Path.Combine(root, ".artifacts", "P1-07", "mihomo.exe"),
                Path.Combine(root, ".runtime", "P3-05", "mihomo"));
            if (fixture is null)
            {
                var endpoint = await bootstrap.ResolveSelectedNodeAsync(catalog, selected, token);
                await core.ApplyAsync(catalog, selected, endpoint, settings, token);
            }
            else
            {
                await core.ApplyLoopbackFixtureAsync(catalog, selected,
                    new(selected, IPAddress.Loopback, selected.Port), settings, token);
            }
            var gateway = core.GetGateway() ?? throw new IOException("The selected core is unavailable.");
            failedStep = EgressFault.ChannelDisconnected;

            var (relay, transport) = await WslTestDistribution.WithWorkbenchLifecycleAsync(
                lifecycle => lifecycle.AttachWorkbenchEgressAsync(run, token));
            await using (relay)
            using (var serving = CancellationTokenSource.CreateLinkedTokenSource(close.Token))
            {
                var pulse = WslBusinessSession.PulseAsync(policy, serving.Token);
                Task? serve = null;
                try
                {
                    var permit = await policy.VerifyAsync(transport, gateway, selected, gateway.ConfigurationVersion,
                        fixture?.Probe ?? DnsCheck, fixture?.Dns, recovery: false, token,
                        (dns, ct) => fixture is null ? VerifyBusinessAsync(dns, gateway, ct) : fixture.VerifyBusiness(gateway, ct));
                    var channel = new BusinessChannel(gateway, fixture?.MapTarget, dnsFixture: fixture?.Dns);
                    serve = channel.ServeAsync(transport.Input, transport.Output, transport.VerifyOwnership, serving.Token, permit);
                    if (await Task.WhenAny(relay.Listening, serve).WaitAsync(token) != relay.Listening
                        || !await relay.Listening || !relay.IsAlive)
                    {
                        throw new IOException("The verified relay did not open its private business and DNS listeners.");
                    }
                    permit.RequireOnline(transport, gateway);
                    ready.TrySetResult(true);
                    await serve;
                    if (!IsRevoking) permit.Fail(EgressFault.ChannelDisconnected);
                }
                finally
                {
                    if (!IsRevoking)
                    {
                        var observed = policy.Status.Fault;
                        fault = observed == EgressFault.None ? failedStep : observed;
                    }
                    policy.Disconnect();
                    await serving.CancelAsync();
                    await transport.CloseOutputAsync();
                    await pulse;
                    if (serve is not null)
                    {
                        try { await serve; }
                        catch (Exception) when (serving.IsCancellationRequested) { }
                    }
                }
            }
        }
        catch (Exception) when (IsRevoking) { }
        catch (Exception)
        {
            if (fault == EgressFault.None) fault = failedStep;
        }
        finally
        {
            policy.Dispose();
            if (fault != EgressFault.None)
            {
                RecordFault(fault);
                Console.Error.WriteLine($"Workbench proxy closed ({fault}).");
            }
            ready.TrySetResult(false);
        }
    }

    private void RecordFault(EgressFault reason)
    {
        if (Interlocked.Exchange(ref faultRecorded, 1) == 0) captureFault(reason);
    }

    private static MihomoHostSettings ChooseSettings()
    {
        using var proxy = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var control = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        proxy.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        control.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return new((ushort)((IPEndPoint)proxy.LocalEndPoint!).Port, (ushort)((IPEndPoint)control.LocalEndPoint!).Port, DnsAddress);
    }

    private static async Task VerifyBusinessAsync(BusinessDns dns, MihomoGateway gateway, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(9));
        var token = deadline.Token;
        var endpoint = await dns.ResolveEndpointAsync(BusinessCheckHost, 443, token)
            ?? throw new IOException("The fixed business verification host could not be resolved.");
        using var socket = await gateway.OpenTcpAsync(endpoint, token);
        using var tls = new SslStream(new NetworkStream(socket, ownsSocket: false));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = BusinessCheckHost,
            CertificateChainPolicy = new X509ChainPolicy
            {
                DisableCertificateDownloads = true,
                RevocationMode = X509RevocationMode.NoCheck
            }
        }, token);
    }

    public async ValueTask DisposeAsync()
    {
        Revoke();
        await completion;
        close.Dispose();
    }
}
