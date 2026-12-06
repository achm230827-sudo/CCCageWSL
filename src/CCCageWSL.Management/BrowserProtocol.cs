using System.Text.Json;

namespace CCCageWSL.Management;

public enum BrowserAdmission { Accepted, Busy, Unavailable }

public sealed record BrowserOffer(Guid InstanceId, BrowserAdmission Admission, string? PipeName, Guid Ticket);

public static class BrowserProtocol
{
    public const string Operation = "workbench-browser";
    public const string PipePrefix = "cccagewsl-browser-";

    public static byte[] EncodeOffer(BrowserOffer offer) => JsonSerializer.SerializeToUtf8Bytes(offer, WorkbenchProtocol.WireJson);

    public static BrowserOffer DecodeOffer(ReadOnlySpan<byte> body, Guid instance)
    {
        var offer = JsonSerializer.Deserialize<BrowserOffer>(body, WorkbenchProtocol.WireJson);
        if (offer is null || instance == Guid.Empty || offer.InstanceId != instance || !Enum.IsDefined(offer.Admission)
            || (offer.Admission == BrowserAdmission.Accepted
                ? offer.Ticket == Guid.Empty || offer.PipeName is not { } pipe || !pipe.StartsWith(PipePrefix, StringComparison.Ordinal)
                    || !Guid.TryParseExact(pipe.AsSpan(PipePrefix.Length), "N", out _)
                : offer.PipeName is not null || offer.Ticket != Guid.Empty))
        {
            throw new InvalidDataException("Invalid browser attachment offer.");
        }
        return offer;
    }
}
