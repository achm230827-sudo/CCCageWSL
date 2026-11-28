using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace CCCageWSL.Host;

internal static class DnsWire
{
    internal const ushort A = 1;
    internal const ushort Aaaa = 28;
    internal const int MaxMessage = 4095; // One byte in a guest request frame identifies the local transport.
    internal const int ServerFailure = 2;
    internal const int Refused = 5;
    internal sealed record Question(string Name, ushort Type, ushort Id, bool RecursionDesired = true);

    internal static string RequireName(string name)
    {
        string? normalized = ProxyConfigImporter.NormalizeDnsName(name, allowTrailingDot: true)?.TrimEnd('.');
        if (normalized is null || !normalized.Contains('.') || IPAddress.TryParse(normalized, out _)
            || normalized.EndsWith(".localhost", StringComparison.Ordinal) || normalized.EndsWith(".local", StringComparison.Ordinal)
            || normalized.EndsWith(".home.arpa", StringComparison.Ordinal) || normalized is "home.arpa" or "localhost.localdomain")
        {
            throw InvalidMessage();
        }
        return normalized;
    }

    internal static Question ReadQuery(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 12 or > 1232 || (At(data, 2) & ~0x0100) != 0
            || At(data, 4) != 1 || At(data, 6) != 0 || At(data, 8) != 0 || At(data, 10) > 1)
        {
            throw InvalidMessage();
        }
        int offset = 12;
        var query = ReadQuestion(data, ref offset, (At(data, 2) & 0x0100) != 0);
        RequireName(query.Name);
        if (At(data, 10) == 1)
        {
            // Accept a plain EDNS0 size announcement. No flags or options are sent upstream.
            if (offset + 11 != data.Length || data[offset] != 0 || At(data, offset + 1) != 41
                || At(data, offset + 5) != 0 || At(data, offset + 7) != 0 || At(data, offset + 9) != 0)
            {
                throw InvalidMessage();
            }
            offset += 11;
        }
        if (offset != data.Length)
        {
            throw InvalidMessage();
        }
        return query;
    }

    internal static IPAddress[] ReadAnswer(ReadOnlySpan<byte> data, Question expected, BootstrapAddressPolicy addresses)
    {
        if (data.Length is < 12 or > MaxMessage || At(data, 0) != expected.Id
            || (At(data, 2) & 0xfa0f) != 0x8000 || At(data, 4) != 1)
        {
            throw InvalidMessage();
        }
        int answerCount = At(data, 6);
        int records = answerCount + At(data, 8) + At(data, 10);
        if (records > 96)
        {
            throw InvalidMessage();
        }
        int offset = 12;
        var actual = ReadQuestion(data, ref offset, recursionDesired: true);
        if (!actual.Name.Equals(expected.Name, StringComparison.OrdinalIgnoreCase) || actual.Type != expected.Type)
        {
            throw InvalidMessage();
        }

        var allAddresses = new List<IPAddress>();
        var answers = new List<(string Owner, IPAddress Address)>();
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < records; index++)
        {
            string owner = ReadName(data, ref offset, compressed: true);
            ushort type = At(data, offset);
            ushort classCode = At(data, offset + 2);
            int length = At(data, offset + 8);
            offset += 10;
            if (offset + length > data.Length)
            {
                throw InvalidMessage();
            }
            bool answer = index < answerCount;
            if (type is A or Aaaa)
            {
                if (classCode != 1 || length != (type == A ? 4 : 16) || answer && type != expected.Type)
                {
                    throw InvalidMessage();
                }
                var address = new IPAddress(data.Slice(offset, length));
                allAddresses.Add(address);
                if (answer)
                {
                    answers.Add((owner, address));
                }
            }
            else if (answer)
            {
                int aliasOffset = offset;
                if (type != 5 || classCode != 1 || length == 0)
                {
                    throw InvalidMessage();
                }
                string alias = RequireName(ReadName(data, ref aliasOffset, compressed: true));
                if (aliasOffset != offset + length || !aliases.TryAdd(owner, alias))
                {
                    throw InvalidMessage();
                }
            }
            offset += length;
        }
        if (offset != data.Length)
        {
            throw InvalidMessage();
        }
        if (allAddresses.Count != 0)
        {
            addresses.Select(allAddresses.ToArray());
        }

        string current = expected.Name;
        int followed = 0;
        while (aliases.TryGetValue(current, out string? alias))
        {
            if (++followed > aliases.Count)
            {
                throw InvalidMessage();
            }
            current = alias;
        }
        if (followed != aliases.Count || answers.Any(answer => !answer.Owner.Equals(current, StringComparison.OrdinalIgnoreCase))
            || answerCount != 0 && answers.Count == 0)
        {
            throw InvalidMessage();
        }
        return answers.Select(answer => answer.Address).Distinct().ToArray();
    }

    internal static byte[] EncodeQuery(Question question)
    {
        using var output = new MemoryStream();
        byte[] header = Header(question.Id, question.RecursionDesired ? 0x0100 : 0, 1);
        output.Write(header);
        foreach (string label in question.Name.Split('.'))
        {
            output.WriteByte((byte)label.Length);
            output.Write(Encoding.ASCII.GetBytes(label));
        }
        output.WriteByte(0);
        Span<byte> tail = stackalloc byte[4];
        Put(tail, 0, question.Type);
        Put(tail, 2, 1);
        output.Write(tail);
        return output.ToArray();
    }

    internal static byte[] Error(ReadOnlySpan<byte> request)
    {
        ushort id = request.Length >= 2 ? At(request, 0) : (ushort)0;
        return Header(id, 0x8081, 0); // FORMERR
    }

    internal static byte[] Reply(Question question, IReadOnlyList<IPAddress> addresses, int status = 0, bool tcp = false)
    {
        byte[] query = EncodeQuery(question);
        int addressBytes = question.Type == A ? 4 : 16;
        int recordLength = 12 + addressBytes;
        int flags = 0x8080 | (question.RecursionDesired ? 0x0100 : 0) | status;
        int length = query.Length + recordLength * addresses.Count;
        if (length > (tcp ? MaxMessage : 512))
        {
            Put(query, 2, flags | 0x0200);
            return query;
        }

        byte[] message = new byte[length];
        query.CopyTo(message, 0);
        Put(message, 2, flags);
        Put(message, 6, addresses.Count);
        int offset = query.Length;
        foreach (var address in addresses)
        {
            Put(message, offset, 0xc00c);
            Put(message, offset + 2, question.Type);
            Put(message, offset + 4, 1);
            // Use a zero TTL so results are not cached across a manual node change.
            Put(message, offset + 10, addressBytes);
            if (!address.TryWriteBytes(message.AsSpan(offset + 12, addressBytes), out int written) || written != addressBytes)
            {
                throw InvalidMessage();
            }
            offset += recordLength;
        }
        return message;
    }

    private static Question ReadQuestion(ReadOnlySpan<byte> data, ref int offset, bool recursionDesired)
    {
        string name = ReadName(data, ref offset, compressed: false);
        ushort type = At(data, offset);
        if (type is not (A or Aaaa) || At(data, offset + 2) != 1)
        {
            throw InvalidMessage();
        }
        offset += 4;
        return new(name, type, At(data, 0), recursionDesired);
    }

    private static string ReadName(ReadOnlySpan<byte> data, ref int offset, bool compressed)
    {
        var name = new StringBuilder();
        int cursor = offset;
        bool jumped = false;
        int pointers = 0;
        while ((uint)cursor < (uint)data.Length)
        {
            int length = data[cursor++];
            if (length == 0)
            {
                if (!jumped)
                {
                    offset = cursor;
                }
                return name.ToString();
            }
            if (compressed && (length & 0xc0) == 0xc0)
            {
                if (++pointers > 32 || cursor == data.Length)
                {
                    throw InvalidMessage();
                }
                int target = ((length & 0x3f) << 8) | data[cursor++];
                if (target < 12 || target >= cursor - 2)
                {
                    throw InvalidMessage();
                }
                if (!jumped)
                {
                    offset = cursor;
                    jumped = true;
                }
                cursor = target;
                continue;
            }
            if (length > 63 || cursor + length > data.Length || name.Length + length + (name.Length == 0 ? 0 : 1) > 253)
            {
                throw InvalidMessage();
            }
            if (name.Length != 0)
            {
                name.Append('.');
            }
            foreach (byte value in data.Slice(cursor, length))
            {
                if (!char.IsAsciiLetterOrDigit((char)value) && value is not ((byte)'-') and not ((byte)'_'))
                {
                    throw InvalidMessage();
                }
                name.Append((char)value);
            }
            cursor += length;
        }
        throw InvalidMessage();
    }

    private static byte[] Header(ushort id, int flags, int questions)
    {
        var result = new byte[12];
        Put(result, 0, id);
        Put(result, 2, flags);
        Put(result, 4, questions);
        return result;
    }

    private static ushort At(ReadOnlySpan<byte> data, int offset) =>
        offset >= 0 && offset <= data.Length - 2
            ? BinaryPrimitives.ReadUInt16BigEndian(data[offset..])
            : throw InvalidMessage();

    private static void Put(Span<byte> data, int offset, int value) =>
        BinaryPrimitives.WriteUInt16BigEndian(data[offset..], checked((ushort)value));

    private static InvalidDataException InvalidMessage() => new("Invalid or unsupported business DNS message.");
}
