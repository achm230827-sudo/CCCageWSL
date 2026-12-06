using System.Buffers.Binary;
using System.Text.Json;

namespace CCCageWSL.Management;

public enum TerminalAdmission { Accepted, Busy, Unavailable }
public enum TerminalFrameKind : byte { Input = 1, Resize, Ready, Output, Exit, BrokerReady }
public enum TerminalSessionState { Connecting, Attached, Detached, Exited, Failed }

public sealed record TerminalOffer(Guid InstanceId, TerminalAdmission Admission, string? PipeName, Guid Ticket);
public sealed record TerminalFrame(TerminalFrameKind Kind, byte[] Payload);
public sealed record TerminalSessionStatus(TerminalSessionState State, byte? ExitCode = null)
{
    internal bool IsValid() => Enum.IsDefined(State) && (State == TerminalSessionState.Exited) == ExitCode.HasValue;
}

public static class TerminalProtocol
{
    public const string Operation = "workbench-terminal";
    public const string PipePrefix = "cccagewsl-terminal-";
    public const int MaxPayload = 4096;
    // Keep native connection failures outside the Linux exit-status range.
    public const int ConnectionClosedExitCode = byte.MaxValue + 1;

    public static byte[] EncodeOffer(TerminalOffer offer) => JsonSerializer.SerializeToUtf8Bytes(offer, WorkbenchProtocol.WireJson);

    public static TerminalOffer DecodeOffer(ReadOnlySpan<byte> message, Guid instance)
    {
        var offer = JsonSerializer.Deserialize<TerminalOffer>(message, WorkbenchProtocol.WireJson);
        if (offer is null || offer.InstanceId != instance || instance == Guid.Empty || !Enum.IsDefined(offer.Admission)
            || (offer.Admission == TerminalAdmission.Accepted
                ? offer.Ticket == Guid.Empty || offer.PipeName is not { } pipe
                    || !pipe.StartsWith(PipePrefix, StringComparison.Ordinal)
                    || !Guid.TryParseExact(pipe.AsSpan(PipePrefix.Length), "N", out _)
                : offer.PipeName is not null || offer.Ticket != Guid.Empty))
        {
            throw new InvalidDataException("The terminal offer is not from the attached manager.");
        }
        return offer;
    }

    public static byte[] Size(int columns, int rows)
    {
        if (columns is < 1 or > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(columns));
        }
        if (rows is < 1 or > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(rows));
        }
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, (ushort)columns);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2), (ushort)rows);
        return payload;
    }

    public static async ValueTask<TerminalFrame?> ReadAsync(Stream stream, CancellationToken cancellation)
    {
        var header = new byte[3];
        int count = await stream.ReadAsync(header.AsMemory(0, 1), cancellation);
        if (count == 0)
        {
            return null;
        }
        await stream.ReadExactlyAsync(header.AsMemory(1), cancellation);
        var kind = (TerminalFrameKind)header[0];
        int length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(1));
        CheckLength(kind, length);
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellation);
        if (kind == TerminalFrameKind.Resize)
        {
            ushort columns = BinaryPrimitives.ReadUInt16LittleEndian(payload);
            ushort rows = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(2));
            if (columns == 0 || rows == 0)
            {
                throw new InvalidDataException("The remote terminal size is outside the supported range.");
            }
        }
        return new TerminalFrame(kind, payload);
    }

    public static ValueTask WriteAsync(Stream stream, TerminalFrameKind kind, ReadOnlyMemory<byte> payload,
        CancellationToken cancellation)
    {
        CheckLength(kind, payload.Length);
        var data = new byte[payload.Length + 3];
        data[0] = (byte)kind;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(1), (ushort)payload.Length);
        payload.CopyTo(data.AsMemory(3));
        return stream.WriteAsync(data, cancellation);
    }

    private static void CheckLength(TerminalFrameKind kind, int length)
    {
        bool valid = kind switch
        {
            TerminalFrameKind.Input or TerminalFrameKind.Output => length is > 0 and <= MaxPayload,
            TerminalFrameKind.Resize => length == 4,
            TerminalFrameKind.Ready or TerminalFrameKind.BrokerReady => length == 0,
            TerminalFrameKind.Exit => length == 1,
            _ => false
        };
        if (!valid)
        {
            throw new InvalidDataException("Malformed terminal frame.");
        }
    }
}
