using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal sealed partial class WindowsDirectoryTree : IDisposable
{
    private const uint ListDirectory = 0x00000001;
    private const uint ReadData = 0x00000001;
    private const uint WriteData = 0x00000002;
    private const uint Traverse = 0x00000020;
    private const uint ReadAttributes = 0x00000080;
    private const uint Synchronize = 0x00100000;
    private const uint FileOpen = 1;
    private const uint FileCreate = 2;
    private const uint DeleteAccess = 0x00010000;
    private const uint DirectoryFile = 0x00000001;
    private const uint NonDirectoryFile = 0x00000040;
    private const uint SynchronousNonAlert = 0x00000020;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint CaseInsensitive = 0x00000040;
    private static readonly char[] InvalidName = Path.GetInvalidFileNameChars();

    internal readonly record struct ObjectId(uint Volume, ulong File);

    private readonly List<(SafeFileHandle Handle, ObjectId Id)> chain = [];
    private readonly List<SafeFileHandle> descendants = [];
    private uint Volume => chain[0].Id.Volume;
    public ObjectId[] Ids => chain.Select(entry => entry.Id).ToArray();
    public string PathName { get; }

    private WindowsDirectoryTree(string path) => PathName = path;

    public static WindowsDirectoryTree Open(string selection)
    {
        if (selection.Length < 4 || !char.IsAsciiLetter(selection[0]) || selection[1..3] != @":\"
            || selection.Contains('/'))
        {
            throw new ArgumentException("Select an absolute directory on a local NTFS drive below its root.");
        }
        string root = char.ToUpperInvariant(selection[0]) + @":\";
        var drive = new DriveInfo(root);
        if (drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
        {
            throw new SecurityException("Directory authorization requires a fixed local NTFS drive.");
        }

        string path = Path.TrimEndingDirectorySeparator(selection);
        string[] parts = path[3..].Split('\\');
        if (parts.Any(part => !IsComponent(part)))
        {
            throw new ArgumentException("Select a directory with ordinary path components.");
        }

        var tree = new WindowsDirectoryTree(root + string.Join('\\', parts));
        try
        {
            var volumePath = new StringBuilder(64);
            if (!GetVolumeNameForVolumeMountPointW(root, volumePath, volumePath.Capacity))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            string volume = volumePath.ToString();
            if (!volume.StartsWith(@"\\?\Volume{", StringComparison.Ordinal))
            {
                throw new SecurityException("The selected drive lacks a confirmed local volume root.");
            }
            tree.AddDirectory(@"\??\" + volume[4..]);
            using (var driveRoot = OpenDirectoryHandle(null, @"\??\" + root))
            {
                var actual = WslTestStorage.ReadInformation(driveRoot);
                if ((actual.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory
                    || Identity(actual) != tree.chain[0].Id)
                {
                    throw new SecurityException("The drive letter does not identify the confirmed volume root.");
                }
            }
            foreach (string part in parts)
            {
                tree.AddDirectory(part);
            }
            return tree;
        }
        catch
        {
            tree.Dispose();
            throw;
        }
    }

    public SafeFileHandle OpenFile(string path, bool write) =>
        OpenRegular(path, ReadData | (write ? WriteData : 0), write ? FileShare.None : FileShare.Read);

    internal void VerifyRootWriteAccess()
    {
        using var writable = OpenHandle(chain[^2].Handle, Path.GetFileName(PathName), ListDirectory | Traverse | WriteData,
            DirectoryFile, FileShare.ReadWrite);
        var info = WslTestStorage.ReadInformation(writable);
        if (Identity(info) != chain[^1].Id || (info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new SecurityException("The writable directory no longer matches the selected object.");
        }
    }

    private void AddDirectory(string component)
    {
        // Excluding share-delete keeps each opened directory in place for this operation.
        var directory = OpenDirectoryHandle(chain.Count == 0 ? null : chain[^1].Handle, component);
        try
        {
            var info = WslTestStorage.ReadInformation(directory);
            if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory
                || (chain.Count != 0 && info.VolumeSerial != Volume))
            {
                throw new SecurityException("Selected directory crosses a reparse point or volume.");
            }
            chain.Add((directory, Identity(info)));
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    internal static bool IsComponent(string part) => part.Length is > 0 and <= 255
        && part is not ("." or "..") && part[^1] is not ('.' or ' ')
        && part.IndexOfAny(InvalidName) < 0 && !part.Any(char.IsControl);

    private static SafeFileHandle OpenDirectoryHandle(SafeFileHandle? parent, string name) =>
        OpenHandle(parent, name, ListDirectory | Traverse, DirectoryFile, FileShare.ReadWrite);

    private static ObjectId Identity(WslTestStorage.FileInformation info) =>
        new(info.VolumeSerial, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);

    private static SafeFileHandle OpenHandle(SafeFileHandle? parent, string name, uint access, uint kind, FileShare share,
        uint disposition = FileOpen, bool asynchronous = false)
    {
        IntPtr nameBuffer = Marshal.StringToHGlobalUni(name);
        IntPtr descriptor = IntPtr.Zero;
        try
        {
            ushort bytes = checked((ushort)(name.Length * sizeof(char)));
            descriptor = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            Marshal.StructureToPtr(new UnicodeString
                { Length = bytes, MaximumLength = checked((ushort)(bytes + sizeof(char))), Buffer = nameBuffer }, descriptor, false);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent?.DangerousGetHandle() ?? IntPtr.Zero,
                ObjectName = descriptor,
                Attributes = CaseInsensitive
            };
            // The relative name is one validated component. Open the final entry itself
            // and reject reparse attributes on the returned handle before using it.
            uint options = kind | OpenReparsePoint | (asynchronous ? 0 : SynchronousNonAlert);
            int status = NtCreateFile(out var handle, access | ReadAttributes | Synchronize, in attributes, out _,
                IntPtr.Zero, 0, share, disposition, options, IntPtr.Zero, 0);
            GC.KeepAlive(parent);
            if (status != 0 || handle.IsInvalid)
            {
                handle.Dispose();
                throw WindowsError(status);
            }
            return handle;
        }
        finally
        {
            Marshal.FreeHGlobal(descriptor);
            Marshal.FreeHGlobal(nameBuffer);
        }
    }

    public void Dispose()
    {
        for (int index = descendants.Count - 1; index >= 0; --index)
        {
            descendants[index].Dispose();
        }
        for (int index = chain.Count - 1; index >= 0; --index)
        {
            chain[index].Handle.Dispose();
        }
    }

    private static Win32Exception WindowsError(int status) => new((int)RtlNtStatusToDosError(status));

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public UIntPtr Information;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder name, int size);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out SafeFileHandle file, uint access, in ObjectAttributes attributes,
        out IoStatusBlock ioStatus, IntPtr allocationSize, uint fileAttributes, FileShare share, uint disposition,
        uint options, IntPtr eaBuffer, uint eaLength);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint RtlNtStatusToDosError(int status);
}
