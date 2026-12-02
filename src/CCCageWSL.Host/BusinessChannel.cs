using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using System.Threading.Channels;

namespace CCCageWSL.Host;

// One TCP flow at a time on a private pair of launcher pipes.
[SupportedOSPlatform("windows")]
internal sealed class BusinessChannel
{
    private const int BlockSize = 4096;
    private readonly BootstrapAddressPolicy addresses = new(WindowsBootstrapRoutes.ReadProtected);
    private readonly MihomoGateway gateway;
    private readonly Func<IPEndPoint, IPEndPoint?>? fixtureTarget;
    private readonly BusinessDns? dns;

    internal BusinessChannel(MihomoGateway gateway, Func<IPEndPoint, IPEndPoint?>? fixtureTarget = null,
        bool enableDns = true, BusinessDnsFixture? dnsFixture = null)
    {
        this.gateway = gateway;
        this.fixtureTarget = fixtureTarget;
        if (enableDns)
        {
            dns = new BusinessDns(gateway, addresses, dnsFixture);
        }
    }

    internal int Denied { get; private set; }
    internal int ProtectedTargetsDenied { get; private set; }
    internal int Opened { get; private set; }
    internal int DnsRequests { get; private set; }
    internal long ToPeer { get; private set; }
    internal long FromPeer { get; private set; }

    internal enum Kind : byte
    {
        Open = 1, Data = 2, Fin = 3, Accepted = 4, Denied = 5, DnsQuery = 6, DnsReply = 7, Begin = 8,
        DirectoryRequest = 9, DirectoryReply = 10
    }
    internal sealed record Frame(Kind Kind, byte[] Body);

    internal static async Task VerifyGreetingAsync(
        Stream input, Guid resource, Guid generation, Guid challenge, CancellationToken cancellation, string service = "P110")
    {
        byte[] expected = Encoding.ASCII.GetBytes($"{service} {resource:D} {generation:N} {challenge:N}\n");
        var actual = new byte[expected.Length];
        await input.ReadExactlyAsync(actual, cancellation);
        if (!actual.AsSpan().SequenceEqual(expected))
        {
            throw new SecurityException("The private pipe greeting does not belong to this product launch.");
        }
    }

    internal async Task ServeAsync(Stream input, Stream output, Action verifyOwnership, CancellationToken cancellation,
        EgressPolicy.Permit? permit = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation, permit?.Token ?? default);
        var token = lifetime.Token;
        using var outputGate = new SemaphoreSlim(1);
        Action? dnsUnavailable = permit is null ? null : () => permit.Fail(EgressFault.DnsUnavailable);
        Func<Task<Frame?>> read = () => ReadFrameAsync(input, token);
        if (permit is not null)
        {
            var transport = permit.Transport;
            if (!ReferenceEquals(input, transport.Input) || !ReferenceEquals(output, transport.Output))
            {
                throw new SecurityException("The egress permission is bound to different streams.");
            }
            permit.RequireOnline(transport, gateway);
            verifyOwnership = permit.VerifyInstance;
            await SendAsync(Kind.Begin, ReadOnlyMemory<byte>.Empty);
            var frames = Channel.CreateBounded<Frame>(64);
            _ = ReadFramesAsync(input, frames.Writer, permit, token);
            read = () => TakeFrameAsync(frames.Reader, token);
        }

        async Task SendAsync(Kind kind, ReadOnlyMemory<byte> body)
        {
            await outputGate.WaitAsync(token);
            try
            {
                if (permit is not null)
                {
                    permit.RequireOnline(permit.Transport, gateway);
                }
                await WriteFrameAsync(output, kind, body, token);
            }
            finally { outputGate.Release(); }
        }

        async Task AnswerAsync(Frame frame)
        {
            if (dns is null || frame.Body.Length < 13 || frame.Body[0] > 1)
            {
                throw new InvalidDataException("Invalid DNS request on the business channel.");
            }
            if (permit is null)
            {
                var question = DnsWire.ReadQuery(frame.Body.AsSpan(1));
                await SendAsync(Kind.DnsReply, DnsWire.Reply(question, [], DnsWire.ServerFailure));
                return;
            }
            verifyOwnership();
            permit.RequireOnline(permit.Transport, gateway);
            var reply = await dns.AnswerAsync(frame.Body.AsMemory(1), tcp: frame.Body[0] == 1, token, dnsUnavailable);
            verifyOwnership();
            await SendAsync(Kind.DnsReply, reply);
            ++DnsRequests;
        }

        try
        {
            while (await read() is { } frame)
            {
                if (frame.Kind == Kind.DnsQuery)
                {
                    await AnswerAsync(frame);
                    continue;
                }
                if (frame.Kind != Kind.Open)
                {
                    throw new InvalidDataException("Unexpected request on the idle business channel.");
                }

                var (literal, domain, port) = ReadTarget(frame.Body);
                if (domain is not null && dns is null)
                {
                    throw new InvalidDataException("Domain targets require a bound business resolver.");
                }
                if (permit is null)
                {
                    ++Denied;
                    await SendAsync(Kind.Denied, ReadOnlyMemory<byte>.Empty);
                    continue;
                }

                verifyOwnership();
                permit.RequireOnline(permit.Transport, gateway);
                var target = domain is not null ? await dns!.ResolveEndpointAsync(domain, port, token, dnsUnavailable) : literal;
                verifyOwnership();
                permit.RequireOnline(permit.Transport, gateway);
                using var socket = target is not null ? await OpenAsync(target, token) : null;
                if (socket is null)
                {
                    ++Denied;
                    await SendAsync(Kind.Denied, ReadOnlyMemory<byte>.Empty);
                    continue;
                }

                using var abort = token.UnsafeRegister(static resource => ((Socket)resource!).Dispose(), socket);
                await SendAsync(Kind.Accepted, ReadOnlyMemory<byte>.Empty);
                ++Opened;
                using var stream = new NetworkStream(socket, ownsSocket: false);
                var upload = UploadAsync(read, stream, socket, AnswerAsync, lifetime);
                var download = DownloadAsync(stream, SendAsync, token);
                var pumps = Task.WhenAll(upload, download);
                try
                {
                    await await Task.WhenAny(upload, download);
                    await pumps;
                }
                catch
                {
                    permit.Fail(EgressFault.ChannelDisconnected);
                    await lifetime.CancelAsync();
                    try { await pumps; }
                    catch { /* Both directions are now retired. Preserve the first failure. */ }
                    throw;
                }
            }
        }
        catch (Exception error) when (permit is not null && error is not OperationCanceledException)
        {
            permit.Fail(EgressFault.ChannelDisconnected);
            throw;
        }
        finally
        {
            await lifetime.CancelAsync();
        }
    }

    private async Task<Socket?> OpenAsync(IPEndPoint target, CancellationToken cancellation)
    {
        try
        {
            target = new IPEndPoint(addresses.RequireExternal(target.Address), target.Port);
            if (fixtureTarget is not null)
            {
                // Acceptance connects only to its own endpoint, after running the native target policy.
                if (fixtureTarget(target) is not { } testEndpoint)
                {
                    return null;
                }
                target = testEndpoint;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            return await gateway.OpenTcpAsync(target, deadline.Token);
        }
        catch (BootstrapNetworkException error) when (error.Code == "protected_address")
        {
            ++ProtectedTargetsDenied;
            return null;
        }
        catch (Exception error) when (error is IOException or SocketException
            || error is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task UploadAsync(Func<Task<Frame?>> read, NetworkStream stream, Socket socket,
        Func<Frame, Task> answer, CancellationTokenSource lifetime)
    {
        Task? pendingDns = null;
        try
        {
            while (true)
            {
                var next = read();
                if (pendingDns is not null && await Task.WhenAny(pendingDns, next) == pendingDns)
                {
                    await pendingDns;
                    pendingDns = null;
                }
                var frame = await next ?? throw new EndOfStreamException("The guest business pipe closed during a flow.");
                if (frame.Kind == Kind.DnsQuery)
                {
                    if (pendingDns is not null)
                    {
                        await pendingDns;
                    }
                    pendingDns = answer(frame);
                    continue;
                }
                if (frame.Kind == Kind.Fin && frame.Body.Length == 0)
                {
                    socket.Shutdown(SocketShutdown.Send);
                    if (pendingDns is not null)
                    {
                        await pendingDns;
                    }
                    return;
                }
                if (frame.Kind != Kind.Data || frame.Body.Length == 0)
                {
                    throw new InvalidDataException("Unexpected message on the active business flow.");
                }

                await stream.WriteAsync(frame.Body, lifetime.Token);
                ToPeer += frame.Body.Length;
            }
        }
        catch
        {
            await lifetime.CancelAsync();
            if (pendingDns is not null)
            {
                try { await pendingDns; }
                catch { /* Do not let the cancelled DNS exchange replace the first failure. */ }
            }
            throw;
        }
    }

    private async Task DownloadAsync(NetworkStream stream, Func<Kind, ReadOnlyMemory<byte>, Task> send, CancellationToken cancellation)
    {
        var block = new byte[BlockSize];
        int count;
        while ((count = await stream.ReadAsync(block, cancellation)) != 0)
        {
            await send(Kind.Data, block.AsMemory(0, count));
            FromPeer += count;
        }
        await send(Kind.Fin, ReadOnlyMemory<byte>.Empty);
    }

    private static (IPEndPoint? Literal, string? Domain, ushort Port) ReadTarget(byte[] body)
    {
        if (body.Length < 4)
        {
            throw new InvalidDataException("A business request requires a valid TCP target.");
        }
        ushort port = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(body.Length - 2));
        if (port == 0)
        {
            throw new InvalidDataException("A business target requires a nonzero TCP port.");
        }
        if ((body[0] == 1 && body.Length == 7) || (body[0] == 4 && body.Length == 19))
        {
            return (new IPEndPoint(new IPAddress(body.AsSpan(1, body.Length - 3)), port), null, port);
        }
        if (body[0] == 3 && body[1] is >= 1 and <= 254 && body[1] == body.Length - 4
            && body.AsSpan(2, body[1]).IndexOfAnyExceptInRange((byte)0x21, (byte)0x7e) < 0)
        {
            return (null, Encoding.ASCII.GetString(body, 2, body[1]), port);
        }
        throw new InvalidDataException("A business request requires a valid TCP target.");
    }

    internal static async Task<Frame?> ReadFrameAsync(Stream input, CancellationToken cancellation)
    {
        var header = new byte[3];
        if (await input.ReadAsync(header.AsMemory(0, 1), cancellation) == 0)
        {
            return null;
        }
        await input.ReadExactlyAsync(header.AsMemory(1), cancellation);
        int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(1));
        if (length > BlockSize)
        {
            throw new InvalidDataException("A private channel frame exceeded the maximum size.");
        }
        var body = new byte[length];
        await input.ReadExactlyAsync(body, cancellation);
        return new Frame((Kind)header[0], body);
    }

    private static async Task ReadFramesAsync(Stream input, ChannelWriter<Frame> frames, EgressPolicy.Permit permit,
        CancellationToken cancellation)
    {
        try
        {
            while (await ReadFrameAsync(input, cancellation) is { } frame)
            {
                if (!frames.TryWrite(frame))
                {
                    throw new InvalidDataException("The bounded business input queue is full.");
                }
            }
            if (!cancellation.IsCancellationRequested)
            {
                permit.Fail(EgressFault.ChannelDisconnected);
            }
            frames.TryComplete();
        }
        catch (Exception error)
        {
            if (!cancellation.IsCancellationRequested)
            {
                permit.Fail(EgressFault.ChannelDisconnected);
            }
            frames.TryComplete(error);
        }
    }

    private static async Task<Frame?> TakeFrameAsync(ChannelReader<Frame> frames, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return await frames.WaitToReadAsync(cancellation) && frames.TryRead(out var frame) ? frame : null;
    }

    internal static async Task WriteFrameAsync(Stream output, Kind kind, ReadOnlyMemory<byte> body, CancellationToken cancellation)
    {
        var frame = new byte[3 + body.Length];
        frame[0] = (byte)kind;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), (ushort)body.Length);
        body.CopyTo(frame.AsMemory(3));
        await output.WriteAsync(frame, cancellation);
        await output.FlushAsync(cancellation);
    }
}
