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
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);

    internal sealed record DiskIdentity(uint VolumeSerial, ulong FileIndex, string OwnerSid);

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
        using var disk = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            OpenExisting, OpenReparsePoint, IntPtr.Zero);
        if (disk.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        if (!GetFileInformationByHandle(disk, out var info))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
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

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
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
