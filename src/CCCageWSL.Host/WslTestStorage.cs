using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WslTestStorage
{
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    private const uint GenericRead = 0x80000000;
    private const uint ListDirectory = 0x00000001;
    private const uint ReadAttributes = 0x00000080;
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);

    internal sealed record DiskIdentity(uint VolumeSerial, ulong FileIndex, string OwnerSid);

    internal sealed class ProjectArchivePath : IDisposable
    {
        private readonly List<SafeFileHandle> directories = [];
        private readonly string path;

        public ProjectArchivePath(string selection)
        {
            path = Path.GetFullPath(selection);
            string root = Path.GetPathRoot(path)!;
            if (root.Length != 3 || root[1..] != @":\" || new DriveInfo(root).DriveType != DriveType.Fixed
                || !path.EndsWith(".tar", StringComparison.OrdinalIgnoreCase) || path.AsSpan(3).Contains(':')
                || path[3..].Split('\\').Any(part => part.EndsWith('.') || part.EndsWith(' ')))
            {
                throw new ArgumentException("Select a .tar file on a fixed local Windows drive.");
            }

            var ancestors = new Stack<string>();
            for (string? parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
            {
                ancestors.Push(parent);
            }
            try
            {
                foreach (string directory in ancestors)
                {
                    // Keep the selected path in place while opening or publishing the archive.
                    var handle = OpenFile(directory, ListDirectory | ReadAttributes, FileShare.ReadWrite,
                        OpenReparsePoint | BackupSemantics);
                    directories.Add(handle);
                    if ((ReadInformation(handle).Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                        != FileAttributes.Directory)
                    {
                        throw new SecurityException("The archive path crosses a reparse point or a non-directory.");
                    }
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public byte[] Read()
        {
            using var handle = OpenFile(path, GenericRead, FileShare.Read, OpenReparsePoint);
            var info = ReadInformation(handle);
            if (info.NumberOfLinks != 1 || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                throw new SecurityException("Select a regular project archive with a single link.");
            }
            using var input = new FileStream(handle, FileAccess.Read);
            return ProjectArchive.Normalize(input);
        }

        public void CheckNew()
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                throw new IOException("The selected Windows archive already exists.");
            }
        }

        public void Publish(ReadOnlySpan<byte> data)
        {
            string staging = Path.Combine(Path.GetDirectoryName(path)!, $".cccage-export-{Guid.NewGuid():N}.tmp");
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                try
                {
                    output.Write(data);
                    output.Flush(flushToDisk: true);
                    output.Dispose();
                    File.Move(staging, path, overwrite: false);
                }
                catch
                {
                    output.Dispose();
                    File.Delete(staging);
                    throw;
                }
            }
        }

        public void Dispose()
        {
            foreach (var handle in directories)
            {
                handle.Dispose();
            }
        }
    }

    public static void CheckPath(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new SecurityException("The WSL fixture path crosses a reparse point.");
                }
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                // Paths that have not been created yet have no attributes to check.
            }
        }
    }

    public static void OpenDirectory(string path, SecurityIdentifier owner, bool create)
    {
        CheckPath(path);
        var directory = new DirectoryInfo(path);
        if (!directory.Exists && create)
        {
            directory.Parent!.Create();
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.SetOwner(owner);
            foreach (var sid in new[] { owner, SystemSid })
            {
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit,
                    PropagationFlags.None, AccessControlType.Allow));
            }
            directory.Create(security);
        }

        var acl = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToArray();
        if (!acl.AreAccessRulesProtected || !owner.Equals(acl.GetOwner(typeof(SecurityIdentifier)))
            || rules.Length != 2
            || !rules.Any(rule => IsOwnerRule(rule, owner)) || !rules.Any(rule => IsOwnerRule(rule, SystemSid)))
        {
            throw new SecurityException("The WSL fixture directory is not protected for the registered Windows user and SYSTEM.");
        }
    }

    private static bool IsOwnerRule(FileSystemAccessRule rule, SecurityIdentifier sid) =>
        rule.IdentityReference.Equals(sid)
        && rule.AccessControlType == AccessControlType.Allow
        && rule.FileSystemRights == FileSystemRights.FullControl
        && rule.InheritanceFlags == (InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit)
        && rule.PropagationFlags == PropagationFlags.None;

    public static DiskIdentity ReadDiskIdentity(string path, SecurityIdentifier user)
    {
        CheckPath(path);
        // Query metadata without requesting disk data access while WSL has the VHDX attached.
        using var disk = OpenFile(path, 0, FileShare.ReadWrite | FileShare.Delete, OpenReparsePoint);
        var info = ReadInformation(disk);
        if (info.NumberOfLinks != 1 || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            throw new SecurityException("The WSL disk is not a single-linked product file.");
        }

        var owner = new FileInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        if (!user.Equals(owner) && !SystemSid.Equals(owner))
        {
            throw new SecurityException("The WSL disk is not owned by the registered Windows user or SYSTEM.");
        }
        return new DiskIdentity(info.VolumeSerial, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow, owner!.Value);
    }

    private static SafeFileHandle OpenFile(string path, uint access, FileShare share, uint flags)
    {
        var handle = CreateFileW(path, access, share, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(error);
        }
        return handle;
    }

    internal static FileInformation ReadInformation(SafeFileHandle handle) =>
        GetFileInformationByHandle(handle, out var info) ? info : throw new Win32Exception(Marshal.GetLastPInvokeError());

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileInformation
    {
        public FileAttributes Attributes;
        public FILETIME Created;
        public FILETIME Accessed;
        public FILETIME Written;
        public uint VolumeSerial;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);
}
