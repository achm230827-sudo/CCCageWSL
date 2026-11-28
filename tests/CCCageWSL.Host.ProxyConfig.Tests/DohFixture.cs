using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal sealed class DohFixture : IAsyncDisposable
{
    internal static readonly IPAddress ExternalV4 = IPAddress.Parse("23.45.67.89");
    private static readonly IPAddress ExternalV6 = IPAddress.Parse("2600:1234::42");
    private readonly Socket listener = MihomoRuntimeTests.Reserve();
    private readonly CancellationTokenSource stop = new();
    private readonly Task accept;
    private PendingReply? pending;

    internal sealed class PendingReply(string name)
    {
        internal string Name { get; } = name;
        internal TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal DohFixture(X509Certificate2 certificate, ushort redirectPort = 0) => accept = ServeAsync(certificate, redirectPort);

    internal ushort Port => MihomoRuntimeTests.Port(listener);
    internal ConcurrentQueue<(int Pid, string Name, ushort Type)> Queries { get; } = new();
    internal ConcurrentQueue<int> Connections { get; } = new();
    internal BusinessDnsFixture AsUpstream(X509Certificate2 root) => new(new IPEndPoint(IPAddress.Loopback, Port), root);
    internal PendingReply Hold(string name)
    {
        var reply = new PendingReply(name);
        if (Interlocked.CompareExchange(ref pending, reply, null) is not null)
        {
            throw new InvalidOperationException("A DNS reply is already held.");
        }
        return reply;
    }

    private async Task ServeAsync(X509Certificate2 certificate, ushort redirectPort)
    {
        try
        {
            while (true)
            {
                using var peer = await listener.AcceptAsync(stop.Token);
                int? source = WindowsLoopback.PeerOwner(peer);
                for (int attempt = 0; source is null && attempt < 5; attempt++)
                {
                    await Task.Delay(10, stop.Token);
                    source = WindowsLoopback.PeerOwner(peer);
                }
                int pid = source ?? -1;
                Connections.Enqueue(pid);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                using var tls = new SslStream(new NetworkStream(peer, ownsSocket: false));
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, deadline.Token);
                await HandleAsync(tls, pid, redirectPort, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private async Task HandleAsync(SslStream tls, int pid, ushort redirectPort, CancellationToken token)
    {
        var header = new byte[8192];
        int size = 0;
        do
        {
            if (size == header.Length)
            {
                throw new InvalidDataException("The fixture HTTPS request exceeded its headers budget.");
            }
            await tls.ReadExactlyAsync(header.AsMemory(size++, 1), token);
        }
        while (!header.AsSpan(0, size).EndsWith("\r\n\r\n"u8));
        string[] fields = Encoding.ASCII.GetString(header, 0, size).Split("\r\n");
        const string lengthHeader = "Content-Length: ";
        string lengthField = fields.Single(line => line.StartsWith(lengthHeader, StringComparison.OrdinalIgnoreCase));
        if (fields[0] != "POST /dns-query HTTP/1.1"
            || !fields.Contains("Content-Type: application/dns-message", StringComparer.OrdinalIgnoreCase)
            || !int.TryParse(lengthField.AsSpan(lengthHeader.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int length)
            || length is < 12 or > 512)
        {
            throw new InvalidDataException("The fixture did not receive the expected DoH POST.");
        }
        var body = new byte[length];
        await tls.ReadExactlyAsync(body, token);
        var question = DnsWire.ReadQuery(body);
        Queries.Enqueue((pid, question.Name, question.Type));
        if (Volatile.Read(ref pending) is { } held && question.Name == held.Name)
        {
            held.Arrived.TrySetResult();
            try
            {
                if (await tls.ReadAsync(new byte[1], token) != 0)
                {
                    throw new InvalidOperationException("The held DoH connection unexpectedly received more data.");
                }
                // Exercise late server output after the client has closed.
                try { await SendReplyAsync(tls, DnsWire.Reply(question, [ExternalV4]), token); }
                catch (IOException) { }
            }
            catch (IOException) { }
            finally
            {
                Interlocked.CompareExchange(ref pending, null, held);
            }
            held.Closed.TrySetResult();
            return;
        }
        if (question.Name == "redirect.p111.test" && redirectPort != 0)
        {
            string redirect = $"HTTP/1.1 307 Temporary Redirect\r\nLocation: https://127.0.0.1:{redirectPort}/dns-query\r\n"
                + "Content-Length: 0\r\nConnection: close\r\n\r\n";
            await tls.WriteAsync(Encoding.ASCII.GetBytes(redirect), token);
            return;
        }

        byte[] reply = question.Name switch
        {
            "ordinary.p111.test" or "tcp.p111.test" or "alternate-control.p111.test" or "lease-check.p112.test" when question.Type == DnsWire.A
                => DnsWire.Reply(question, [ExternalV4]),
            "alias.p111.test" when question.Type == DnsWire.A => AliasAnswer(question),
            "v6.p111.test" when question.Type == DnsWire.Aaaa => DnsWire.Reply(question, [ExternalV6]),
            "mixed.p111.test" when question.Type == DnsWire.A => DnsWire.Reply(question, [ExternalV4, IPAddress.Parse("192.168.20.10")]),
            "failure.p111.test" when question.Type == DnsWire.A => DnsWire.Reply(question, [], DnsWire.ServerFailure),
            "mismatch.p111.test" when question.Type == DnsWire.A
                => DnsWire.Reply(question with { Id = (ushort)(question.Id ^ 1) }, [ExternalV4]),
            "windows.p113.test" or "wsl.p113.test" when question.Type == DnsWire.A => DnsWire.Reply(question, [IPAddress.Loopback]),
            "lan.p113.test" when question.Type == DnsWire.A => DnsWire.Reply(question, [IPAddress.Parse("192.0.2.13")]),
            "proxy.p111.test" or "crossfamily.p111.test" when question.Type == DnsWire.A => DnsWire.Reply(question, [ExternalV4]),
            "proxy.p111.test" when question.Type == DnsWire.Aaaa => DnsWire.Reply(question, []),
            "crossfamily.p111.test" when question.Type == DnsWire.Aaaa => DnsWire.Reply(question, [IPAddress.Loopback.MapToIPv6()]),
            _ => throw new InvalidDataException("An unexpected business question reached the controlled resolver.")
        };
        await SendReplyAsync(tls, reply, token);
    }

    private static async Task SendReplyAsync(SslStream tls, byte[] reply, CancellationToken token)
    {
        string response = $"HTTP/1.1 200 OK\r\nContent-Type: application/dns-message\r\nContent-Length: {reply.Length}\r\nConnection: close\r\n\r\n";
        await tls.WriteAsync(Encoding.ASCII.GetBytes(response), token);
        await tls.WriteAsync(reply, token);
    }

    private static byte[] AliasAnswer(DnsWire.Question question)
    {
        byte[] query = DnsWire.EncodeQuery(question);
        byte[] canonical = DnsWire.EncodeQuery(question with { Name = "canonical.p111.test" })[12..^4];
        var reply = new byte[query.Length + 12 + canonical.Length + 16];
        query.CopyTo(reply, 0);
        reply[2] = 0x81;
        reply[3] = 0x80;
        reply[7] = 2;
        int alias = query.Length;
        byte[] rr = [0xc0, 12, 0, 5, 0, 1, 0, 0, 0, 60, 0, (byte)canonical.Length];
        rr.CopyTo(reply, alias);
        canonical.CopyTo(reply, alias + 12);
        int address = alias + 12 + canonical.Length;
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(address), (ushort)(0xc000 | (alias + 12)));
        byte[] tail = [0, 1, 0, 1, 0, 0, 0, 60, 0, 4, .. ExternalV4.GetAddressBytes()];
        tail.CopyTo(reply, address + 2);
        return reply;
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try { await accept.WaitAsync(TimeSpan.FromSeconds(6)); }
        finally
        {
            listener.Dispose();
            stop.Dispose();
        }
    }
}
