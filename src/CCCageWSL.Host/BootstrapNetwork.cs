using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography.X509Certificates;

namespace CCCageWSL.Host;

internal sealed class BootstrapNetworkException(string code, string message) : IOException(message)
{
    internal string Code { get; } = code;
}

// The credential-bearing URL stays in the issuing Windows component.
internal sealed class SubscriptionApproval;

[SupportedOSPlatform("windows")]
internal sealed class BootstrapNetwork
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private readonly ManagementIdentity owner = ManagementIdentity.ReadCurrentHost();
    private readonly ConditionalWeakTable<SubscriptionApproval, Uri> approvals = new();
    private readonly BootstrapAddressPolicy addresses;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> resolve;
    private readonly Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connect;
    private readonly X509Certificate2? fixtureRoot;

    internal BootstrapNetwork()
        : this(Dns.GetHostAddressesAsync, WindowsBootstrapRoutes.ReadProtected, ConnectSocketAsync)
    {
    }

    // The synthetic transport and trust root are supplied only by the in-process acceptance fixture.
    internal BootstrapNetwork(
        Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<IReadOnlyList<IPNetwork>> readProtectedRoutes,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connect,
        X509Certificate2? fixtureRoot = null)
    {
        this.resolve = resolve;
        addresses = new BootstrapAddressPolicy(readProtectedRoutes);
        this.connect = connect;
        this.fixtureRoot = fixtureRoot;
    }

    internal SubscriptionApproval ApproveSubscription(string url)
    {
        RequireOwner();
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '\\' or '#')
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()
            || uri.Port is <= 0 or > 65535)
        {
            throw InvalidUrl();
        }

        var authority = url.AsSpan("https://".Length);
        int authorityEnd = authority.IndexOfAny('/', '?');
        if (authorityEnd >= 0)
        {
            var requested = authority[authorityEnd..];
            var escaped = uri.PathAndQuery.AsSpan();
            // An empty path is sent as "/" in the HTTP request target.
            if (!requested.SequenceEqual(requested[0] == '?' ? escaped[1..] : escaped))
            {
                throw InvalidUrl();
            }
            authority = authority[..authorityEnd];
        }
        if (authority.IndexOfAny('@', '%') >= 0
            || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
        {
            throw InvalidUrl();
        }

        var approval = new SubscriptionApproval();
        approvals.Add(approval, uri);
        return approval;
    }

    internal async Task<ProxyImportResult> FetchSubscriptionAsync(
        SubscriptionApproval approval, CancellationToken cancellation = default)
    {
        RequireOwner();
        if (!approvals.TryGetValue(approval, out var target))
        {
            throw new BootstrapNetworkException("subscription_unapproved", "Approve this HTTPS subscription in the current host component.");
        }

        using var deadline = StartDeadline(cancellation);
        try
        {
            var address = await ResolveTargetAsync(target.IdnHost, deadline.Token);
            return await FetchAtAddressAsync(target, address, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new BootstrapNetworkException("subscription_timeout", "The approved HTTPS subscription request timed out.");
        }
    }

    internal async Task<MihomoProxyEndpoint> ResolveSelectedNodeAsync(
        ProxyImportResult catalog, ProxyNode? selected, CancellationToken cancellation = default)
    {
        RequireOwner();
        if (selected is null || !catalog.Nodes.Any(node => ReferenceEquals(node, selected)))
        {
            throw new BootstrapNetworkException("selection_required", "Select a node from the current imported catalog.");
        }

        using var deadline = StartDeadline(cancellation);
        try
        {
            var address = await ResolveTargetAsync(selected.Server, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return new MihomoProxyEndpoint(selected, address, selected.Port);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new BootstrapNetworkException("node_resolution_timeout", "The selected node lookup timed out.");
        }
    }

    private async Task<IPAddress> ResolveTargetAsync(string host, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (IPAddress.TryParse(host, out var literal))
        {
            return addresses.RequireExternal(literal);
        }

        string? name = ProxyConfigImporter.NormalizeDnsName(host, allowTrailingDot: true)?.TrimEnd('.');
        if (name is null || !name.Contains('.') || name.EndsWith(".localhost", StringComparison.Ordinal)
            || name.EndsWith(".local", StringComparison.Ordinal) || name.EndsWith(".home.arpa", StringComparison.Ordinal)
            || name is "localhost.localdomain" or "home.arpa")
        {
            throw new BootstrapNetworkException("invalid_dns_name", "Bootstrap resolution requires a qualified external DNS name.");
        }

        try
        {
            var answers = await resolve(name + ".", cancellation);
            cancellation.ThrowIfCancellationRequested();
            return addresses.Select(answers);
        }
        catch (SocketException)
        {
            throw new BootstrapNetworkException("dns_failed", "Could not resolve the approved bootstrap name.");
        }
    }

    private async Task<ProxyImportResult> FetchAtAddressAsync(Uri target, IPAddress address, CancellationToken cancellation)
    {
        string connectHost = target.HostNameType == UriHostNameType.IPv6 ? target.Host : target.IdnHost;
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ActivityHeadersPropagator = null,
            AutomaticDecompression = DecompressionMethods.None,
            MaxResponseHeadersLength = 16,
            MaxResponseDrainSize = 0,
            ConnectCallback = async (context, token) =>
            {
                if (context.InitialRequestMessage.RequestUri != target
                    || !string.Equals(context.DnsEndPoint.Host, connectHost, StringComparison.OrdinalIgnoreCase)
                    || context.DnsEndPoint.Port != target.Port)
                {
                    throw new BootstrapNetworkException("target_changed", "The connection target differs from the approved HTTPS subscription.");
                }

                addresses.RequireExternal(address);
                var stream = await connect(new IPEndPoint(address, target.Port), token);
                try
                {
                    addresses.RequireExternal(address);
                    return stream;
                }
                catch
                {
                    await stream.DisposeAsync();
                    throw;
                }
            }
        };
        handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
        {
            DisableCertificateDownloads = true,
            RevocationMode = X509RevocationMode.NoCheck
        };
        if (fixtureRoot is not null)
        {
            handler.SslOptions.CertificateChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            handler.SslOptions.CertificateChainPolicy.CustomTrustStore.Add(fixtureRoot);
        }

        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Get, target)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Headers.AcceptEncoding.ParseAdd("identity");

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                throw new BootstrapNetworkException("redirect_denied", "Approve the new subscription URL before requesting it.");
            }
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentEncoding.Any(
                value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            {
                throw new BootstrapNetworkException("invalid_response", "The subscription must return a complete, uncompressed HTTPS response.");
            }
            if (response.Content.Headers.ContentLength > ProxyConfigImporter.MaxYamlBytes)
            {
                throw TooLarge();
            }

            using var content = await response.Content.ReadAsStreamAsync(cancellation);
            using var buffer = new MemoryStream();
            await ReadBodyAsync(content, buffer, cancellation);
            buffer.Position = 0;
            var catalog = ProxyConfigImporter.FromSubscription(buffer);
            cancellation.ThrowIfCancellationRequested();
            return catalog;
        }
        catch (HttpRequestException error) when (error.InnerException is BootstrapNetworkException policy)
        {
            throw policy;
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            throw new BootstrapNetworkException("tls_failed", "The approved HTTPS subscription did not pass TLS checks.");
        }
        catch (Exception error) when (error is HttpRequestException || error is IOException and not BootstrapNetworkException)
        {
            throw new BootstrapNetworkException("https_failed", "The approved HTTPS request failed its connection or response checks.");
        }
    }

    private static async Task ReadBodyAsync(Stream content, MemoryStream buffer, CancellationToken cancellation)
    {
        byte[] block = new byte[8192];
        while (true)
        {
            int size = await content.ReadAsync(block, cancellation);
            if (size == 0)
            {
                return;
            }
            if (buffer.Length + size > ProxyConfigImporter.MaxYamlBytes)
            {
                throw TooLarge();
            }
            buffer.Write(block, 0, size);
        }
    }

    internal static async ValueTask<Stream> ConnectSocketAsync(IPEndPoint target, CancellationToken cancellation)
    {
        var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(target, cancellation);
            if (!target.Equals(socket.RemoteEndPoint))
            {
                throw new BootstrapNetworkException("peer_mismatch", "The connected peer differs from the verified IP endpoint.");
            }
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private void RequireOwner()
    {
        try
        {
            if (ManagementIdentity.ReadCurrentHost() == owner)
            {
                return;
            }
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or Win32Exception)
        {
            // A token that cannot be read is not an authorized host identity.
        }
        throw new BootstrapNetworkException("unauthorized_caller", "Bootstrap networking belongs to the originating Windows host component.");
    }

    private static CancellationTokenSource StartDeadline(CancellationToken cancellation)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(RequestTimeout);
        return deadline;
    }

    private static BootstrapNetworkException InvalidUrl() =>
        new("invalid_subscription_url", "Provide an absolute HTTPS subscription URL without embedded credentials or a fragment.");

    private static BootstrapNetworkException TooLarge() =>
        new("subscription_too_large", "The subscription exceeds the maximum YAML size.");
}
