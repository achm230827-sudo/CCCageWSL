using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CCCageWSL.Host;

internal sealed record BusinessDnsFixture(IPEndPoint Endpoint, X509Certificate2 Root);

[SupportedOSPlatform("windows")]
internal sealed class BusinessDns(MihomoGateway gateway, BootstrapAddressPolicy addresses, BusinessDnsFixture? fixture)
{
    private const string MediaType = "application/dns-message";
    private const string Path = "/dns-query";
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(3);

    internal async Task VerifyAsync(EgressDnsProbe probe, CancellationToken cancellation)
    {
        string name = DnsWire.RequireName(probe.Name);
        ushort type = probe.Expected.AddressFamily == AddressFamily.InterNetwork ? DnsWire.A : DnsWire.Aaaa;
        var result = await QueryAsync(name, type, cancellation);
        bool valid = probe.Alternate is null ? result.Length == 1 && result[0].Equals(probe.Expected)
            : result.Length > 0 && result.All(address => address.Equals(probe.Expected) || address.Equals(probe.Alternate));
        if (!valid)
        {
            throw new IOException("Business DNS did not return the expected verification address.");
        }
    }

    internal async Task<byte[]> AnswerAsync(ReadOnlyMemory<byte> request, bool tcp, CancellationToken cancellation,
        Action? upstreamUnavailable = null)
    {
        DnsWire.Question question;
        try
        {
            question = DnsWire.ReadQuery(request.Span);
        }
        catch (InvalidDataException)
        {
            return DnsWire.Error(request.Span);
        }

        try
        {
            var verified = await QueryAsync(question.Name, question.Type, cancellation, upstreamUnavailable);
            return DnsWire.Reply(question, verified, tcp: tcp);
        }
        catch (BootstrapNetworkException error) when (error.Code == "protected_address")
        {
            return DnsWire.Reply(question, [], DnsWire.Refused, tcp);
        }
        catch (Exception error) when (IsLookupFailure(error, cancellation))
        {
            return DnsWire.Reply(question, [], DnsWire.ServerFailure, tcp);
        }
    }

    internal async Task<IPEndPoint?> ResolveEndpointAsync(string name, ushort port, CancellationToken cancellation,
        Action? upstreamUnavailable = null)
    {
        try
        {
            string qualified = DnsWire.RequireName(name);
            var v4 = await QueryAsync(qualified, DnsWire.A, cancellation, upstreamUnavailable);
            var v6 = await QueryAsync(qualified, DnsWire.Aaaa, cancellation, upstreamUnavailable);
            RequireActive();
            return new IPEndPoint(addresses.Select([.. v4, .. v6]), port);
        }
        catch (Exception error) when (IsLookupFailure(error, cancellation))
        {
            return null;
        }
    }

    private async Task<IPAddress[]> QueryAsync(string name, ushort type, CancellationToken cancellation,
        Action? upstreamUnavailable = null)
    {
        RequireActive();
        var endpoint = fixture is null ? new IPEndPoint(addresses.RequireExternal(gateway.DnsAddress), 443) : fixture.Endpoint;
        if (fixture is not null && (!endpoint.Address.Equals(IPAddress.Loopback) || endpoint.Port == 0))
        {
            throw new InvalidDataException("The DoH fixture requires its project loopback endpoint.");
        }
        var uri = new UriBuilder(Uri.UriSchemeHttps, endpoint.Address.ToString(), endpoint.Port, Path).Uri;
        string connectHost = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
        var query = new DnsWire.Question(name, type, (ushort)RandomNumberGenerator.GetInt32(65536));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(QueryTimeout);
        var token = deadline.Token;
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ActivityHeadersPropagator = null,
            MaxResponseDrainSize = 0,
            MaxResponseHeadersLength = 16,
            ConnectCallback = async (context, ct) =>
            {
                if (context.InitialRequestMessage.RequestUri != uri || context.DnsEndPoint.Host != connectHost
                    || context.DnsEndPoint.Port != endpoint.Port)
                {
                    throw new IOException("The DoH request differed from the approved upstream.");
                }
                RequireActive();
                if (fixture is null)
                {
                    addresses.RequireExternal(endpoint.Address);
                }
                return new NetworkStream(await gateway.OpenTcpAsync(endpoint, ct), ownsSocket: true);
            }
        };
        handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
        {
            DisableCertificateDownloads = true,
            RevocationMode = X509RevocationMode.NoCheck
        };
        if (fixture is not null)
        {
            handler.SslOptions.CertificateChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            handler.SslOptions.CertificateChainPolicy.CustomTrustStore.Add(fixture.Root);
        }

        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var post = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(DnsWire.EncodeQuery(query))
        };
        post.Content.Headers.ContentType = new MediaTypeHeaderValue(MediaType);
        post.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaType));
        var bytes = new byte[DnsWire.MaxMessage + 1];
        int length;
        try
        {
            using var reply = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)reply.StatusCode >= 500)
            {
                throw new HttpRequestException("The fixed DoH endpoint is unavailable.", null, reply.StatusCode);
            }
            if (reply.StatusCode != HttpStatusCode.OK
                || !string.Equals(reply.Content.Headers.ContentType?.MediaType, MediaType, StringComparison.OrdinalIgnoreCase)
                || reply.Content.Headers.ContentEncoding.Count != 0 || reply.Content.Headers.ContentLength > DnsWire.MaxMessage)
            {
                throw new InvalidDataException("The fixed DoH endpoint returned an invalid response.");
            }

            using var body = await reply.Content.ReadAsStreamAsync(token);
            length = await body.ReadAtLeastAsync(bytes, bytes.Length, false, token);
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested
            && error is HttpRequestException or IOException or SocketException or OperationCanceledException)
        {
            upstreamUnavailable?.Invoke();
            throw;
        }
        var verified = DnsWire.ReadAnswer(bytes.AsSpan(0, length), query, addresses);
        RequireActive();
        token.ThrowIfCancellationRequested();
        return verified;
    }

    private void RequireActive()
    {
        if (!gateway.IsAvailable)
        {
            throw new IOException("The business DNS node is no longer active.");
        }
    }

    private static bool IsLookupFailure(Exception error, CancellationToken cancellation) =>
        error is IOException or HttpRequestException or SocketException or InvalidDataException
        || error is OperationCanceledException && !cancellation.IsCancellationRequested;
}
