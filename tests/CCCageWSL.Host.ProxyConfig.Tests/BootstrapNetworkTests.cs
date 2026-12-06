using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class BootstrapNetworkTests
{
    internal const string Subscription = "subscribe.p109.example";
    private const string Alternate = "alternate.p109.example";
    internal const string SelectedName = "selected.p109.example";
    internal const string SubscriptionPath = "/subscription?token=synthetic%2Fcredential";
    private const string CatalogYaml = """
        proxies:
          - {name: selected, type: ss, server: selected.p109.example, port: 8443, cipher: aes-128-gcm, password: fixture}
          - {name: unused, type: ss, server: unused.p109.example, port: 443, cipher: aes-128-gcm, password: fixture}
        proxy-providers:
          ignored: {type: http, url: "https://unused.p109.example/"}
        rules: [MATCH,DIRECT]
        """;
    // These values are passed to the address checks only. The dial fixture only connects to its own listener.
    private static readonly IPAddress RemoteV4 = IPAddress.Parse("23.45.67.89");
    private static readonly IPAddress RemoteV6 = IPAddress.Parse("2600:1234::42");

    internal static async Task<int> RunAsync()
    {
        try
        {
            await RunChecksAsync();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task RunChecksAsync()
    {
        int passed = 0;
        using var root = CreateRoot();
        using var leaf = CreateLeaf(root);
        await using var server = new HttpsFixture(leaf);
        var lookups = new List<string>();
        var dials = new ConcurrentQueue<IPEndPoint>();
        IPAddress[] subscriptionAnswers = [RemoteV4, RemoteV6];
        IPAddress[] selectedAnswers = [RemoteV6, RemoteV4];

        Task<IPAddress[]> Lookup(string name, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lookups.Add(name);
            return Task.FromResult(name switch
            {
                Subscription + "." => subscriptionAnswers,
                Alternate + "." => [RemoteV6],
                "wrong-name.p109.example." => [RemoteV4],
                SelectedName + "." => selectedAnswers,
                "empty.p109.example." => [],
                "missing.p109.example." => throw new SocketException((int)SocketError.HostNotFound),
                _ => throw new InvalidOperationException("An unapproved name reached the resolver fixture.")
            });
        }

        ValueTask<Stream> Dial(IPEndPoint target, CancellationToken token)
        {
            Check(target.Port == server.Port && (target.Address.Equals(RemoteV4) || target.Address.Equals(RemoteV6)),
                "A destination outside the fixture map reached the connector.");
            dials.Enqueue(target);
            return BootstrapNetwork.ConnectSocketAsync(new IPEndPoint(IPAddress.Loopback, server.Port), token);
        }

        BootstrapNetwork CreateNetwork(Func<IReadOnlyList<IPNetwork>>? readRoutes = null) =>
            new(Lookup, readRoutes ?? (() => []), Dial, root);

        string Url(string name, string path) => $"https://{name}:{server.Port}{path}";
        var network = CreateNetwork();
        string subscriptionUrl = Url(Subscription, SubscriptionPath);
        var approval = network.ApproveSubscription(subscriptionUrl);

        void Pass(string name)
        {
            passed++;
            Console.WriteLine($"PASS {name}");
        }

        void ExpectIo(int dnsCount, int dialCount, int requestCount) =>
            Check(lookups.Count == dnsCount && dials.Count == dialCount && server.Requests.Count == requestCount,
                "The number of DNS lookups, dial attempts or HTTP requests changed unexpectedly.");

        var nativeRoutes = WindowsBootstrapRoutes.ReadProtected();
        Check(nativeRoutes.Any(route => route.Contains(IPAddress.Loopback))
            && nativeRoutes.Any(route => route.Contains(IPAddress.IPv6Loopback)),
            "Windows did not report both local loopback routes.");
        var native = new BootstrapNetwork();
        await RejectAsync("protected_address", () => native.FetchSubscriptionAsync(
            native.ApproveSubscription("https://127.0.0.1/")));
        Pass("native Windows route inspection and loopback rejection");

        var catalog = await network.FetchSubscriptionAsync(approval);
        ExpectIo(1, 1, 1);
        Check(lookups[0] == Subscription + "." && dials.Last().Address.Equals(RemoteV4),
            "The approved subscription was not resolved once and pinned to its vetted IP.");
        var firstRequest = server.Requests.Single();
        Check(firstRequest == new Request($"GET {SubscriptionPath} HTTP/1.1", $"{Subscription}:{server.Port}", Subscription)
            && catalog.Nodes.Select(node => node.Name).SequenceEqual(["selected", "unused"]),
            "The server did not record the exact authorized target, or node import changed.");
        Pass("exact HTTPS GET with fixture TLS identity and node-only import");

        var selected = catalog.Nodes[0];
        var endpoint = await network.ResolveSelectedNodeAsync(catalog, selected);
        ExpectIo(2, 1, 1);
        Check(lookups.Last() == SelectedName + "." && endpoint.Address.Equals(RemoteV6)
            && endpoint.Port == 8443 && ReferenceEquals(endpoint.Node, selected),
            "Node lookup was not limited to the exact manual selection.");
        var settings = new MihomoHostSettings(6100, 6101, IPAddress.Parse("198.51.100.53"));
        var config = MihomoRuntimeConfig.Generate(catalog, selected, endpoint, settings);
        var yaml = Encoding.UTF8.GetString(config.Yaml.Span);
        Check(yaml.Contains(RemoteV6.ToString(), StringComparison.Ordinal)
            && !yaml.Contains(SelectedName, StringComparison.Ordinal)
            && !yaml.Contains("unused", StringComparison.Ordinal),
            "The generated configuration did not retain the verified literal endpoint.");
        Pass("manually selected node alone is resolved and pinned in Mihomo YAML");

        var literalCatalog = WithServer(RemoteV4.ToString());
        var literal = await network.ResolveSelectedNodeAsync(literalCatalog, literalCatalog.Nodes.Single());
        Check(literal.Address.Equals(RemoteV4), "A checked IP literal must retain its address.");
        await RejectAsync("selection_required", () => network.ResolveSelectedNodeAsync(catalog, null));
        await RejectAsync("selection_required", () => network.ResolveSelectedNodeAsync(literalCatalog, selected));
        await RejectAsync("selection_required", () => network.ResolveSelectedNodeAsync(catalog, WithServer(SelectedName).Nodes[0]));
        ExpectIo(2, 1, 1);
        Pass("literal needs no DNS and absent or stale selections make no request");

        var otherComponent = CreateNetwork();
        await RejectAsync("subscription_unapproved", () => network.FetchSubscriptionAsync(otherComponent.ApproveSubscription(subscriptionUrl)));
        await RejectAsync("subscription_unapproved", () => network.FetchSubscriptionAsync(new SubscriptionApproval()));
        AssertAnonymousDenied(network, approval, catalog, selected, subscriptionUrl);
        ExpectIo(2, 1, 1);
        Pass("foreign and fabricated grants and Windows anonymous calls have no network access");

        foreach (string invalid in new[]
        {
            "/relative", "http://subscribe.p109.example/", "https:subscribe.p109.example",
            "https://person:pass@subscribe.p109.example/", "https://@subscribe.p109.example/",
            "https://subscribe.p109.example/#fragment", "https://subscribe.p109.example:0/",
            "https://subscribe.p109.example/one/../two", "https://[fe80::1%25zone]/",
            "https://subscribe.p109.example/contains space", "https://subscribe.p109.example\\path"
        })
        {
            Reject("invalid_subscription_url", () => network.ApproveSubscription(invalid));
        }
        ExpectIo(2, 1, 1);
        Pass("invalid URL schemes, authority, credentials, scoped literals and changed path rejected");

        foreach (string path in new[] { "/relative-redirect", "/alternate-redirect", "/protected-redirect" })
        {
            await RejectAsync("redirect_denied", () => network.FetchSubscriptionAsync(network.ApproveSubscription(Url(Subscription, path))));
        }
        ExpectIo(5, 4, 4);
        Check(!server.Requests.Any(request => request.Line.StartsWith("GET /new", StringComparison.Ordinal)),
            "A redirect target received a request before it was approved.");
        var changed = network.ApproveSubscription(Url(Alternate, "/new"));
        Check((await network.FetchSubscriptionAsync(changed)).Nodes.Count == 2, "An explicitly approved new URL did not work.");
        ExpectIo(6, 5, 5);
        Check(lookups.Last() == Alternate + "." && dials.Last().Address.Equals(RemoteV6)
            && server.Requests.Last().Sni == Alternate, "The fresh grant did not use its own authority and vetted address.");
        Pass("relative, cross-host and protected redirects denied until an explicit new grant");

        await RejectAsync("tls_failed", () => network.FetchSubscriptionAsync(network.ApproveSubscription(
            Url("wrong-name.p109.example", SubscriptionPath))));
        var untrusted = new BootstrapNetwork(Lookup, () => [], Dial);
        await RejectAsync("tls_failed", () => untrusted.FetchSubscriptionAsync(untrusted.ApproveSubscription(subscriptionUrl)));
        ExpectIo(8, 7, 5);
        Pass("wrong hostname and untrusted certificate fail before HTTP");

        await RejectAsync("invalid_response", () => network.FetchSubscriptionAsync(
            network.ApproveSubscription(Url(Subscription, "/encoded"))));
        await RejectAsync("subscription_too_large", () => network.FetchSubscriptionAsync(
            network.ApproveSubscription(Url(Subscription, "/oversize-header"))));
        await RejectAsync("subscription_too_large", () => network.FetchSubscriptionAsync(
            network.ApproveSubscription(Url(Subscription, "/oversize-body"))));
        try
        {
            await network.FetchSubscriptionAsync(network.ApproveSubscription(Url(Subscription, "/invalid-yaml")));
            throw new InvalidOperationException("Malformed subscription YAML was imported.");
        }
        catch (ProxyImportException)
        {
        }
        ExpectIo(12, 11, 9);
        Pass("encoded, oversized and invalid YAML responses cannot produce a node catalog");

        var policy = new BootstrapAddressPolicy(() => []);
        foreach (var address in new[]
        {
            "0.0.0.0", "10.0.0.5", "127.0.0.1", "169.254.169.254", "172.24.0.4", "192.168.1.1", "100.64.1.1",
            "192.0.2.5", "198.18.2.3", "224.0.0.1", "240.1.1.1", "::", "::1", "::ffff:127.0.0.1", "fd00::1",
            "fe80::1%1", "ff02::1", "64:ff9b::7f00:1", "2001:db8::42", "2002:7f00:1::"
        })
        {
            Reject("protected_address", () => policy.RequireExternal(IPAddress.Parse(address)));
        }
        Check(policy.RequireExternal(RemoteV4.MapToIPv6()).Equals(RemoteV4), "An IPv4-mapped result must be checked as IPv4.");
        foreach (string name in new[] { "localhost", "service.local", "child.localhost", "router.home.arpa" })
        {
            var deniedName = WithServer(name);
            await RejectAsync("invalid_dns_name", () => network.ResolveSelectedNodeAsync(deniedName, deniedName.Nodes[0]));
        }
        var privateLiteral = WithServer("::ffff:127.0.0.1");
        await RejectAsync("protected_address", () => network.ResolveSelectedNodeAsync(privateLiteral, privateLiteral.Nodes[0]));
        ExpectIo(12, 11, 9);
        Pass("special, mapped, scoped and local names or literal targets denied");

        subscriptionAnswers = [RemoteV4, IPAddress.Parse("172.24.0.4")];
        await RejectAsync("protected_address", () => network.FetchSubscriptionAsync(approval));
        selectedAnswers = [RemoteV6, IPAddress.Loopback];
        await RejectAsync("protected_address", () => network.ResolveSelectedNodeAsync(catalog, selected));
        ExpectIo(14, 11, 9);
        Pass("changed DNS and mixed external plus protected answers are denied before connecting");

        subscriptionAnswers = [RemoteV4, RemoteV6];
        selectedAnswers = [RemoteV6, RemoteV4];
        var localRoute = IPNetwork.Parse("23.45.67.0/24");
        var protectedRoute = CreateNetwork(() => [localRoute]);
        await RejectAsync("protected_address", () => protectedRoute.FetchSubscriptionAsync(protectedRoute.ApproveSubscription(subscriptionUrl)));
        await RejectAsync("protected_address", () => protectedRoute.ResolveSelectedNodeAsync(catalog, selected));
        var unknownRoutes = CreateNetwork(() => throw new BootstrapNetworkException("routes_unverified", "Fixture routes are unavailable."));
        await RejectAsync("routes_unverified", () => unknownRoutes.ResolveSelectedNodeAsync(catalog, selected));
        ExpectIo(17, 11, 9);
        Pass("explicit host routes and unavailable route state fail closed");

        int routeChecks = 0;
        var reboundRoute = CreateNetwork(() => ++routeChecks == 1 ? [] : [localRoute]);
        await RejectAsync("protected_address", () => reboundRoute.FetchSubscriptionAsync(reboundRoute.ApproveSubscription(subscriptionUrl)));
        ExpectIo(18, 11, 9);
        routeChecks = 0;
        var reboundAfterConnect = CreateNetwork(() => ++routeChecks <= 2 ? [] : [localRoute]);
        await RejectAsync("protected_address", () =>
            reboundAfterConnect.FetchSubscriptionAsync(reboundAfterConnect.ApproveSubscription(subscriptionUrl)));
        ExpectIo(19, 12, 9);
        Pass("route revalidation prevents a dial or request on a newly protected route");

        await RejectAsync("dns_empty", () => network.FetchSubscriptionAsync(
            network.ApproveSubscription(Url("empty.p109.example", "/"))));
        await RejectAsync("dns_failed", () => network.FetchSubscriptionAsync(
            network.ApproveSubscription(Url("missing.p109.example", "/"))));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await network.FetchSubscriptionAsync(approval, cancelled.Token);
            throw new InvalidOperationException("A cancelled fetch returned a catalog.");
        }
        catch (OperationCanceledException)
        {
        }
        ExpectIo(21, 12, 9);
        Pass("empty, failed or cancelled DNS does not dial a fallback");

        var literalUrl = network.ApproveSubscription(Url($"[{RemoteV6}]", SubscriptionPath));
        Check((await network.FetchSubscriptionAsync(literalUrl)).Nodes.Count == 2
            && dials.Last().Address.Equals(RemoteV6)
            && server.Requests.Last().Host == $"[{RemoteV6}]:{server.Port}",
            "The certificate IP SAN or authority did not match the approved IPv6 literal.");
        ExpectIo(21, 13, 10);
        Pass("checked HTTPS IPv6 literal uses its certificate IP identity without DNS");

        Console.WriteLine($"PASS {passed} bootstrap scenarios, {lookups.Count} fixture lookups, {dials.Count} bounded dials, "
            + $"{server.Requests.Count} HTTPS requests");
    }

    private static ProxyImportResult WithServer(string name)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(
            $"proxies: [{{name: candidate, type: ss, server: '{name}', port: 8443, cipher: aes-128-gcm, password: fixture}}]"));
        return ProxyConfigImporter.FromSubscription(stream);
    }

    private static void AssertAnonymousDenied(
        BootstrapNetwork network, SubscriptionApproval approval, ProxyImportResult catalog, ProxyNode selected, string url)
    {
        if (!ImpersonateAnonymousToken(GetCurrentThread()))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not set up the anonymous Windows caller.");
        }
        try
        {
            Reject("unauthorized_caller", () => network.ApproveSubscription(url));
            Reject("unauthorized_caller", () => network.FetchSubscriptionAsync(approval).GetAwaiter().GetResult());
            Reject("unauthorized_caller", () => network.ResolveSelectedNodeAsync(catalog, selected).GetAwaiter().GetResult());
        }
        finally
        {
            if (!RevertToSelf())
            {
                Environment.FailFast("Could not restore the test thread identity.");
            }
        }
    }

    private static void Reject(string code, Action action)
    {
        try
        {
            action();
        }
        catch (BootstrapNetworkException error) when (error.Code == code)
        {
            return;
        }
        throw new InvalidOperationException($"Expected bootstrap rejection {code}.");
    }

    private static async Task RejectAsync(string code, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (BootstrapNetworkException error) when (error.Code == code)
        {
            return;
        }
        throw new InvalidOperationException($"Expected bootstrap rejection {code}.");
    }

    internal static X509Certificate2 CreateRoot()
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=CCCageWSL fixture CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    internal static X509Certificate2 CreateLeaf(X509Certificate2 root, IPAddress? additionalIp = null, params string[] additionalNames)
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={Subscription}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(Subscription);
        names.AddDnsName(Alternate);
        foreach (string name in additionalNames) names.AddDnsName(name);
        names.AddIpAddress(RemoteV6);
        if (additionalIp is not null)
        {
            names.AddIpAddress(additionalIp);
        }
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.Create(
            root, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1), RandomNumberGenerator.GetBytes(16));
        using var withKey = certificate.CopyWithPrivateKey(key);
        byte[] pfx = withKey.Export(X509ContentType.Pkcs12, string.Empty);
        try
        {
            // Schannel on Windows 10 needs a temporary user key container for the test server.
            return X509CertificateLoader.LoadPkcs12(pfx, string.Empty, X509KeyStorageFlags.UserKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    internal sealed record Request(string Line, string? Host, string? Sni, int? Source = null);

    internal sealed class HttpsFixture : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly Task service;
        private readonly Func<string, byte[]?>? subscriptionBody;
        private readonly bool browserPage;
        private int connections;

        internal HttpsFixture(X509Certificate2 certificate, Func<string, byte[]?>? subscriptionBody = null, bool browserPage = false)
        {
            this.subscriptionBody = subscriptionBody;
            this.browserPage = browserPage;
            listener.Start();
            service = ServeAsync(certificate);
        }

        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        internal int Connections => Volatile.Read(ref connections);
        internal ConcurrentQueue<Request> Requests { get; } = new();

        private async Task ServeAsync(X509Certificate2 certificate)
        {
            while (!stop.IsCancellationRequested)
            {
                using var peer = await listener.AcceptTcpClientAsync(stop.Token);
                int? source = browserPage ? WindowsLoopback.PeerOwner(peer.Client) : null;
                Interlocked.Increment(ref connections);
                using var step = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                step.CancelAfter(TimeSpan.FromSeconds(8));
                try
                {
                    using var tls = new SslStream(peer.GetStream());
                    string? sni = null;
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificateSelectionCallback = (_, name) =>
                        {
                            sni = name;
                            return certificate;
                        }
                    }, step.Token);
                    using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
                    string? line = await reader.ReadLineAsync(step.Token);
                    if (line is null)
                    {
                        continue;
                    }
                    string? authority = null;
                    while (await reader.ReadLineAsync(step.Token) is { Length: > 0 } header)
                    {
                        if (header.StartsWith("Host: ", StringComparison.OrdinalIgnoreCase))
                        {
                            authority = header["Host: ".Length..];
                        }
                    }
                    Requests.Enqueue(new Request(line, authority, sni, source));
                    await ReplyAsync(tls, line.Split(' ')[1], step.Token);
                }
                catch (Exception error) when (error is AuthenticationException or IOException)
                {
                    // Rejected TLS peers and early response closes are part of the fixture.
                }
            }
        }

        private async Task ReplyAsync(Stream tls, string path, CancellationToken cancellation)
        {
            (string status, string headers, byte[]? data) = subscriptionBody?.Invoke(path) is { } body
                ? ("200 OK", "", body) : path switch
            {
                SubscriptionPath or "/new" => ("200 OK", "", Encoding.UTF8.GetBytes(CatalogYaml)),
                "/relative-redirect" => ("301 Moved Permanently", "Location: /new\r\n", []),
                "/alternate-redirect" => ("302 Found", $"Location: https://{Alternate}:{Port}/new\r\n", []),
                "/protected-redirect" => ("307 Temporary Redirect", $"Location: https://127.0.0.1:{Port}/new\r\n", []),
                "/encoded" => ("200 OK", "Content-Encoding: gzip\r\n", [0x1f, 0x8b]),
                "/oversize-header" => ("200 OK", $"Content-Length: {ProxyConfigImporter.MaxYamlBytes + 1}\r\n", null),
                "/oversize-body" => ("200 OK", "", new byte[ProxyConfigImporter.MaxYamlBytes + 1]),
                "/invalid-yaml" => ("200 OK", "", "proxies: ["u8.ToArray()),
                _ => ("404 Not Found", "", [])
            };
            if (data is not null && path != "/oversize-body")
            {
                headers += $"Content-Length: {data.Length}\r\n";
            }
            if (browserPage) headers += path == "/image.png" ? "Content-Type: image/png\r\n" : "Content-Type: text/html; charset=utf-8\r\n";
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\n{headers}\r\n"), cancellation);
            if (data is { Length: > 0 })
            {
                await tls.WriteAsync(data, cancellation);
            }
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            try
            {
                await service;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            finally
            {
                listener.Stop();
                stop.Dispose();
            }
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImpersonateAnonymousToken(IntPtr thread);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RevertToSelf();
}
