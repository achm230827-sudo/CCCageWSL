using System.Buffers.Binary;
using System.Text;

namespace CCCageWSL.Host;

internal sealed partial class DirectoryGrants
{
    private const int ListAndEventBytes = 3072;
    private static readonly UTF8Encoding StrictName = new(false, true);
    private readonly Dictionary<Guid, WindowsDirectoryWatch> watches = [];

    private (DirectoryDecision Decision, byte[] Data) ExecuteSharing(WindowsDirectoryTree tree, DirectoryRequest request)
    {
        ReadOnlySpan<byte> input = request.Data;
        switch (request.Operation)
        {
            case DirectoryOperation.Stat when input.IsEmpty:
                return (DirectoryDecision.Allowed, Describe(tree.GetEntry(request.Path)));
            case DirectoryOperation.List when input.Length == 4:
                return (DirectoryDecision.Allowed, tree.List(request.Path, BinaryPrimitives.ReadUInt32LittleEndian(input), ListAndEventBytes));
            case DirectoryOperation.Create when input.IsEmpty:
                return (DirectoryDecision.Allowed, Describe(tree.Create(request.Path)));
            case DirectoryOperation.Rename when input.Length is > 0 and <= 1024:
                try
                {
                    tree.Rename(request.Path, StrictName.GetString(input));
                    return (DirectoryDecision.Allowed, []);
                }
                catch (DecoderFallbackException) { return (DirectoryDecision.InvalidRequest, []); }
            case DirectoryOperation.Delete when input.IsEmpty:
                tree.Delete(request.Path);
                return (DirectoryDecision.Allowed, []);
            case DirectoryOperation.ReadRange when input.Length == 20:
            case DirectoryOperation.WriteRange when input.Length is >= 16 and <= 16 + MaxFileBytes:
            case DirectoryOperation.Resize when input.Length == 16:
                return Transfer(tree, request);
            case DirectoryOperation.WatchOpen when input.IsEmpty && request.Path.Length == 0:
                if (watches.ContainsKey(request.Grant)) { return (DirectoryDecision.Busy, []); }
                watches.Add(request.Grant, new WindowsDirectoryWatch(tree.OpenWatch()));
                return (DirectoryDecision.Allowed, []);
            case DirectoryOperation.WatchPoll when input.IsEmpty && request.Path.Length == 0:
                return watches.TryGetValue(request.Grant, out var watch)
                    ? (DirectoryDecision.Allowed, watch.Read(ListAndEventBytes)) : (DirectoryDecision.InvalidRequest, []);
            case DirectoryOperation.WatchClose when input.IsEmpty && request.Path.Length == 0:
                CloseWatch(request.Grant);
                return (DirectoryDecision.Allowed, []);
            default:
                return (DirectoryDecision.InvalidRequest, []);
        }
    }

    private static (DirectoryDecision Decision, byte[] Data) Transfer(WindowsDirectoryTree tree, DirectoryRequest request)
    {
        ReadOnlySpan<byte> input = request.Data;
        long offset = BinaryPrimitives.ReadInt64LittleEndian(input[8..]);
        int count = request.Operation switch
        {
            DirectoryOperation.ReadRange => BinaryPrimitives.ReadInt32LittleEndian(input[16..]),
            DirectoryOperation.WriteRange => input.Length - 16,
            _ => 0
        };
        if (offset < 0 || count is < 0 or > MaxFileBytes || offset > long.MaxValue - count)
        {
            return (DirectoryDecision.InvalidRequest, []);
        }
        bool write = request.Operation != DirectoryOperation.ReadRange;
        using var file = tree.OpenFile(request.Path, write);
        if (WindowsDirectoryTree.FileId(file) != BinaryPrimitives.ReadUInt64LittleEndian(input))
        {
            return (DirectoryDecision.DirectoryChanged, []);
        }
        using var content = new FileStream(file, write ? FileAccess.ReadWrite : FileAccess.Read);
        if (request.Operation == DirectoryOperation.Resize)
        {
            content.SetLength(offset);
            content.Flush(flushToDisk: true);
        }
        else if (count != 0)
        {
            content.Position = offset;
            if (write)
            {
                content.Write(input[16..]);
                content.Flush(flushToDisk: true);
            }
            else
            {
                byte[] bytes = new byte[count];
                int read = content.ReadAtLeast(bytes, count, false);
                return (DirectoryDecision.Allowed, bytes[..read]);
            }
        }
        return (DirectoryDecision.Allowed, []);
    }

    private static byte[] Describe(WindowsDirectoryTree.FileEntry entry)
    {
        byte[] data = new byte[25];
        BinaryPrimitives.WriteUInt64LittleEndian(data, entry.Id);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8), entry.Size);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(16), entry.Modified);
        data[24] = entry.Directory ? (byte)2 : (byte)1;
        return data;
    }

    private void CloseWatch(Guid id)
    {
        if (watches.Remove(id, out var watch))
        {
            watch.Dispose();
        }
    }
}
