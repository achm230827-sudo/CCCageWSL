using System.Buffers.Binary;
using System.IO;

namespace CCCageWSL.Workbench;

internal sealed class RfbClient(Stream stream)
{
    internal const int Width = 1024;
    internal const int Height = 720;
    internal const int Stride = Width * 4;
    internal readonly byte[] Pixels = new byte[Stride * Height];
    private readonly byte[] rectangle = new byte[Stride * Height];
    private readonly byte[] header = new byte[12];
    private readonly SemaphoreSlim output = new(1);

    internal async Task ConnectAsync(CancellationToken cancellation)
    {
        byte[] version = new byte[12];
        await stream.ReadExactlyAsync(version, cancellation).ConfigureAwait(false);
        if (!version.AsSpan().SequenceEqual("RFB 003.008\n"u8)) throw new InvalidDataException("Unsupported display protocol.");
        await SendAsync(version, cancellation).ConfigureAwait(false);
        byte[] auth = new byte[2];
        await stream.ReadExactlyAsync(auth, cancellation).ConfigureAwait(false);
        if (auth is not [1, 1]) throw new InvalidDataException("Unsupported display authentication.");
        await SendAsync(new byte[] { 1 }, cancellation).ConfigureAwait(false);
        byte[] result = new byte[4];
        await stream.ReadExactlyAsync(result, cancellation).ConfigureAwait(false);
        if (U32(result) != 0) throw new InvalidDataException("The private display refused the viewer.");
        await SendAsync(new byte[] { 0 }, cancellation).ConfigureAwait(false);

        byte[] init = new byte[24];
        await stream.ReadExactlyAsync(init, cancellation).ConfigureAwait(false);
        uint nameSize = U32(init.AsSpan(20));
        if (U16(init) != Width || U16(init.AsSpan(2)) != Height || nameSize > 256)
        {
            throw new InvalidDataException("The private framebuffer exceeded the supported geometry or metadata.");
        }
        await stream.ReadExactlyAsync(new byte[nameSize], cancellation).ConfigureAwait(false);
        await SendAsync(new byte[] { 0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 },
            cancellation).ConfigureAwait(false);
        await SendAsync(new byte[] { 2, 0, 0, 1, 0, 0, 0, 0 }, cancellation).ConfigureAwait(false);
    }

    internal async Task ReadFrameAsync(bool incremental, CancellationToken cancellation)
    {
        var request = new byte[10];
        request[0] = 3;
        request[1] = incremental ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(6), Width);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(8), Height);
        await SendAsync(request, cancellation).ConfigureAwait(false);

        // Xvnc can send a one-byte Bell before the requested framebuffer update.
        for (int bells = 0; ; bells++)
        {
            await stream.ReadExactlyAsync(header.AsMemory(0, 1), cancellation).ConfigureAwait(false);
            if (header[0] == 0) break;
            if (header[0] != 2 || bells == 255) throw new InvalidDataException("Unsupported display update.");
        }
        await stream.ReadExactlyAsync(header.AsMemory(1, 3), cancellation).ConfigureAwait(false);
        int count = U16(header.AsSpan(2));
        if (count > 256) throw new InvalidDataException("The framebuffer update exceeded its rectangle budget.");
        int remaining = Pixels.Length;
        for (int i = 0; i < count; ++i)
        {
            await stream.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
            int x = U16(header), y = U16(header.AsSpan(2)), w = U16(header.AsSpan(4)), h = U16(header.AsSpan(6));
            if (U32(header.AsSpan(8)) != 0 || w == 0 || h == 0 || x + w > Width || y + h > Height)
            {
                throw new InvalidDataException("Unsupported framebuffer rectangle.");
            }
            int rowBytes = w * 4;
            int bytes = h * rowBytes;
            if (bytes > remaining) throw new InvalidDataException("The framebuffer update exceeded its byte budget.");
            remaining -= bytes;
            await stream.ReadExactlyAsync(rectangle.AsMemory(0, bytes), cancellation).ConfigureAwait(false);
            for (int row = 0; row < h; ++row)
            {
                rectangle.AsSpan(row * rowBytes, rowBytes).CopyTo(Pixels.AsSpan((y + row) * Stride + x * 4, rowBytes));
            }
        }
    }

    internal async Task SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellation)
    {
        await output.WaitAsync(cancellation).ConfigureAwait(false);
        try { await stream.WriteAsync(bytes, cancellation).ConfigureAwait(false); }
        finally { output.Release(); }
    }

    internal static byte[] Key(uint symbol, bool pressed)
    {
        var packet = new byte[8];
        packet[0] = 4;
        packet[1] = pressed ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), symbol);
        return packet;
    }

    internal static byte[] Pointer(int x, int y, byte buttons)
    {
        var packet = new byte[6];
        packet[0] = 5;
        packet[1] = buttons;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)x);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)y);
        return packet;
    }

    private static int U16(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt16BigEndian(value);
    private static uint U32(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt32BigEndian(value);
}
