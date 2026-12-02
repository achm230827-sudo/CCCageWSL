using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CCCageWSL.Host;

internal sealed partial class WindowsDirectoryTree
{
    internal readonly record struct FileEntry(ulong Id, ulong Size, long Modified, bool Directory);

    private static string[] RelativeParts(string path)
    {
        string[] parts = path.Split('/');
        if (parts.Length > 32 || parts.Any(part => !IsComponent(part)))
        {
            throw new SecurityException("Use a path relative to the selected directory.");
        }
        return parts;
    }

    private SafeFileHandle Resolve(ReadOnlySpan<string> parts)
    {
        SafeFileHandle parent = chain[^1].Handle;
        foreach (string component in parts)
        {
            var directory = OpenDirectoryHandle(parent, component);
            descendants.Add(directory);
            var info = CheckObject(directory);
            if ((info.Attributes & FileAttributes.Directory) == 0)
            {
                throw new SecurityException("An intermediate component is not an authorized directory.");
            }
            parent = directory;
        }
        return parent;
    }

    private WslTestStorage.FileInformation CheckObject(SafeFileHandle file)
    {
        var info = WslTestStorage.ReadInformation(file);
        if (info.VolumeSerial != Volume || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
            || ((info.Attributes & FileAttributes.Directory) == 0 && info.NumberOfLinks != 1))
        {
            throw new SecurityException("The object is outside the allowed Windows directory scope.");
        }
        return info;
    }

    private SafeFileHandle OpenRegular(string path, uint access, FileShare share, uint disposition = FileOpen)
    {
        string[] parts = RelativeParts(path);
        var file = OpenHandle(Resolve(parts.AsSpan(0, parts.Length - 1)), parts[^1], access, NonDirectoryFile, share, disposition);
        try
        {
            CheckObject(file);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    internal FileEntry GetEntry(string path)
    {
        if (path.Length == 0)
        {
            return Entry(CheckObject(chain[^1].Handle));
        }
        string[] parts = RelativeParts(path);
        using var file = OpenHandle(Resolve(parts.AsSpan(0, parts.Length - 1)), parts[^1], 0, 0, FileShare.ReadWrite);
        return Entry(CheckObject(file));
    }

    internal FileEntry Create(string path)
    {
        using var file = OpenRegular(path, ReadData | WriteData, FileShare.None, FileCreate);
        return Entry(CheckObject(file));
    }

    internal void Rename(string path, string newPath)
    {
        string[] destination = RelativeParts(newPath);
        var parent = Resolve(destination.AsSpan(0, destination.Length - 1));
        using var file = OpenRegular(path, DeleteAccess, FileShare.None);
        byte[] name = Encoding.Unicode.GetBytes(destination[^1]);
        int nameOffset = 2 * IntPtr.Size + sizeof(int);
        int length = Math.Max(nameOffset + name.Length, 3 * IntPtr.Size);
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.WriteIntPtr(buffer, IntPtr.Zero); // ReplaceIfExists is false.
            Marshal.WriteIntPtr(buffer, IntPtr.Size, parent.DangerousGetHandle());
            Marshal.WriteInt32(buffer, 2 * IntPtr.Size, name.Length);
            Marshal.Copy(name, 0, buffer + nameOffset, name.Length);
            SetInformation(file, buffer, length, 10); // FileRenameInformation
            GC.KeepAlive(parent);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal void Delete(string path)
    {
        using var file = OpenRegular(path, DeleteAccess, FileShare.None);
        IntPtr buffer = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(buffer, 1);
            SetInformation(file, buffer, 1, 13); // FileDispositionInformation
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal byte[] List(string path, uint offset, int limit)
    {
        var directory = path.Length == 0 ? chain[^1].Handle : Resolve(RelativeParts(path));
        using var output = new MemoryStream(limit);
        byte[] buffer = new byte[4096];
        Span<byte> header = stackalloc byte[3];
        while (true)
        {
            int status = NtQueryDirectoryFile(directory, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var io,
                buffer, buffer.Length, 1, false, IntPtr.Zero, false); // FileDirectoryInformation
            if (status is unchecked((int)0x80000006) or unchecked((int)0xC000000F)) // No more entries or no file.
            {
                break;
            }
            if (status != 0)
            {
                throw WindowsError(status);
            }
            int length = checked((int)io.Information);
            if (length is < 64 || length > buffer.Length)
            {
                throw new IOException("Incomplete Windows directory entries.");
            }
            for (int index = 0; ;)
            {
                var record = buffer.AsSpan(index, length - index);
                int next = BinaryPrimitives.ReadInt32LittleEndian(record);
                var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(record[56..]);
                int nameLength = BinaryPrimitives.ReadInt32LittleEndian(record[60..]);
                if (nameLength < 0 || nameLength % 2 != 0 || nameLength > record.Length - 64
                    || (next != 0 && (next < 64 + nameLength || next > record.Length - 64)))
                {
                    throw new IOException("Invalid Windows directory entry.");
                }
                string name = Encoding.Unicode.GetString(record.Slice(64, nameLength));
                if (IsComponent(name) && Encoding.UTF8.GetByteCount(name) <= 255
                    && (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0)
                {
                    if (offset != 0)
                    {
                        --offset;
                    }
                    else
                    {
                        byte[] encoded = Encoding.UTF8.GetBytes(name);
                        if (output.Length + header.Length + encoded.Length > limit)
                        {
                            return output.ToArray();
                        }
                        header[0] = (attributes & FileAttributes.Directory) != 0 ? (byte)2 : (byte)1;
                        BinaryPrimitives.WriteUInt16LittleEndian(header[1..], (ushort)encoded.Length);
                        output.Write(header);
                        output.Write(encoded);
                    }
                }
                if (next == 0) { break; }
                index += next;
            }
        }
        return output.ToArray();
    }

    internal SafeFileHandle OpenWatch()
    {
        var directory = OpenHandle(chain[^2].Handle, Path.GetFileName(PathName), ListDirectory, DirectoryFile,
            FileShare.ReadWrite, asynchronous: true);
        try
        {
            if (Identity(CheckObject(directory)) != chain[^1].Id)
            {
                throw new SecurityException("The watched directory has changed.");
            }
            return directory;
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    internal static ulong FileId(SafeFileHandle file) => Identity(WslTestStorage.ReadInformation(file)).File;

    private static FileEntry Entry(WslTestStorage.FileInformation info)
    {
        long stamp = (long)(uint)info.Written.dwHighDateTime << 32 | (uint)info.Written.dwLowDateTime;
        return new(Identity(info).File, ((ulong)info.FileSizeHigh << 32) | info.FileSizeLow,
            DateTimeOffset.FromFileTime(stamp).ToUnixTimeSeconds(), (info.Attributes & FileAttributes.Directory) != 0);
    }

    private static void SetInformation(SafeFileHandle file, IntPtr buffer, int length, int kind)
    {
        int status = NtSetInformationFile(file, out _, buffer, length, kind);
        if (status != 0) { throw WindowsError(status); }
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock io, IntPtr buffer, int length, int kind);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQueryDirectoryFile(SafeFileHandle file, IntPtr signal, IntPtr apc, IntPtr context,
        out IoStatusBlock io, [Out] byte[] buffer, int length, int kind, [MarshalAs(UnmanagedType.U1)] bool single, IntPtr name,
        [MarshalAs(UnmanagedType.U1)] bool restart);
}
