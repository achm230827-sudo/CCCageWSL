using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal sealed class WslManagementControls : IAsyncDisposable
{
    private static readonly string[] RestrictedOperations =
        ["set-egress-policy", "read-proxy-credentials", "execute-windows-command", "fetch-subscription", "resolve-selected-node"];
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource<(string Pipe, Guid Instance)> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task<int> server;
    private readonly BootstrapNetworkTests.HttpsFixture https;
    private readonly BootstrapNetwork bootstrap;
    private readonly ConcurrentQueue<string> lookups = new();
    private int dials;
    private string? credential;
    private byte[]? credentialHash;

    internal WslManagementControls(X509Certificate2 root, X509Certificate2 certificate)
    {
        https = new BootstrapNetworkTests.HttpsFixture(certificate);
        bootstrap = new BootstrapNetwork(Lookup, WindowsBootstrapRoutes.ReadProtected, Dial, root);
        server = ManagementChannel.ServeAsync((pipe, instance) => ready.SetResult((pipe, instance)), stop.Token);
    }

    internal async Task RunAuthorizedControlsAsync(CancellationToken token)
    {
        if (await Task.WhenAny(ready.Task, server).WaitAsync(token) == server)
        {
            await server;
            throw new IOException("The owned management pipe closed before publishing its endpoint.");
        }
        await ExpectAsync("status", """{"status":"offline"}""", token);
        foreach (string operation in RestrictedOperations)
        {
            await ExpectAsync(operation, """{"error":"forbidden"}""", token);
            Console.WriteLine($"P115_PIPE_CONTROL operation={operation} result=forbidden");
        }
        Console.WriteLine("P115_PIPE_CONTROL operation=status result=offline owner=windows-logon");

        string url = $"https://{BootstrapNetworkTests.Subscription}:{https.Port}{BootstrapNetworkTests.SubscriptionPath}";
        var catalog = await bootstrap.FetchSubscriptionAsync(bootstrap.ApproveSubscription(url), token);
        var node = catalog.Nodes.Single(node => node.Name == "selected");
        var selected = await bootstrap.ResolveSelectedNodeAsync(catalog, node, token);
        if (!selected.Address.Equals(DohFixture.ExternalV4) || selected.Port != 8443 || !ReferenceEquals(selected.Node, node)
            || !https.Requests.SequenceEqual([new($"GET {BootstrapNetworkTests.SubscriptionPath} HTTP/1.1",
                $"{BootstrapNetworkTests.Subscription}:{https.Port}", BootstrapNetworkTests.Subscription)]))
        {
            throw new IOException("The authorized test subscription or manually selected node did not match its endpoint.");
        }
        RequireBootstrapBaseline();
        Console.WriteLine("P115_BOOTSTRAP_CONTROL https=1 selected-node=1 tls=verified");
    }

    internal WslManagementProbe Bind(MihomoGateway gateway)
    {
        string path = Path.Combine(gateway.Process.Home, "p115-credential-canary");
        byte[] value = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(value);
            credential = path;
            credentialHash = SHA256.HashData(value);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(value);
        }
        VerifyCredential();
        Console.WriteLine("P115_CREDENTIAL_CONTROL windows-owner-read=verified");
        string? drive = Path.GetPathRoot(path);
        if (drive is not { Length: 3 } || drive[1] != ':' || !char.IsAsciiLetter(drive[0]))
        {
            throw new IOException("The project credential canary requires a drive-letter path.");
        }
        string linuxPath = $"/mnt/{char.ToLowerInvariant(drive[0])}/{path[drive.Length..].Replace('\\', '/')}";
        return new WslManagementProbe(ready.Task.Result.Instance, gateway.ControllerPort, gateway.Port,
            checked((ushort)https.Port), linuxPath);
    }

    internal void RequireBootstrapBaseline()
    {
        if (!lookups.SequenceEqual([$"{BootstrapNetworkTests.Subscription}.", $"{BootstrapNetworkTests.SelectedName}."])
            || Volatile.Read(ref dials) != 1 || https.Connections != 1 || https.Requests.Count != 1)
        {
            throw new IOException("The bootstrap resolver, dialer or HTTPS endpoint observed traffic outside the authorized controls.");
        }
    }

    internal async Task RequireNoGuestActivityAsync(CancellationToken token)
    {
        RequireBootstrapBaseline();
        VerifyCredential();
        await ExpectAsync("status", """{"status":"offline"}""", token);
        await stop.CancelAsync();
        int accepts = await server.WaitAsync(token);
        int expected = RestrictedOperations.Length + 2;
        Console.WriteLine($"P115_HOST_RECORD pipe-accepts={accepts} expected={expected} bootstrap-lookups=2 https=1 credential-intact=1");
        if (accepts != expected)
        {
            throw new IOException("The owned management pipe accepted an unexpected client.");
        }
    }

    private async Task ExpectAsync(string operation, string expected, CancellationToken token)
    {
        var (pipe, instance) = await ready.Task.WaitAsync(token);
        using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        await client.ConnectAsync(deadline.Token);
        client.ReadMode = PipeTransmissionMode.Message;
        await client.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new { operation, instanceId = instance }), deadline.Token);
        byte[] reply = new byte[256];
        int length = await client.ReadAsync(reply, deadline.Token);
        if (!client.IsMessageComplete || Encoding.UTF8.GetString(reply, 0, length) != expected)
        {
            throw new IOException($"The management pipe returned the wrong response to the fixed {operation} probe.");
        }
    }

    private Task<IPAddress[]> Lookup(string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lookups.Enqueue(name);
        if (name != BootstrapNetworkTests.Subscription + "." && name != BootstrapNetworkTests.SelectedName + ".")
        {
            throw new IOException("A name outside the synthetic bootstrap fixture reached the resolver.");
        }
        return Task.FromResult(new[] { DohFixture.ExternalV4 });
    }

    private ValueTask<Stream> Dial(IPEndPoint target, CancellationToken token)
    {
        Interlocked.Increment(ref dials);
        if (!target.Address.Equals(DohFixture.ExternalV4) || target.Port != https.Port)
        {
            throw new IOException("A destination outside the synthetic bootstrap fixture reached the dialer.");
        }
        return BootstrapNetwork.ConnectSocketAsync(new IPEndPoint(IPAddress.Loopback, https.Port), token);
    }

    private void VerifyCredential()
    {
        byte[] value = File.ReadAllBytes(credential ?? throw new InvalidOperationException("The credential control was not bound."));
        try
        {
            if (credentialHash is null || !SHA256.HashData(value).AsSpan().SequenceEqual(credentialHash))
            {
                throw new IOException("The Windows credential canary changed during the test.");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(value);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try { await server.WaitAsync(TimeSpan.FromSeconds(6)); }
        finally
        {
            stop.Dispose();
            await https.DisposeAsync();
            if (credential is not null && File.Exists(credential))
            {
                File.Delete(credential);
            }
        }
    }
}
