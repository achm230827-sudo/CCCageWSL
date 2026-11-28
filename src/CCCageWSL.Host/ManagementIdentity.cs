using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal sealed record ManagementIdentity(SecurityIdentifier User, SecurityIdentifier LogonSid)
{
    private const int TokenLogonSid = 28;

    internal static ManagementIdentity ReadCurrentHost()
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        if (identity.ImpersonationLevel != TokenImpersonationLevel.None)
        {
            throw new SecurityException("Use the trusted Windows host process identity.");
        }

        return Read(identity);
    }

    public static ManagementIdentity Read(WindowsIdentity identity)
    {
        var user = identity.User ?? throw new SecurityException("The Windows token has no user SID.");

        GetTokenInformation(identity.AccessToken, TokenLogonSid, IntPtr.Zero, 0, out int size);
        if (size < Marshal.SizeOf<TokenLogonGroups>())
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(identity.AccessToken, TokenLogonSid, buffer, size, out _))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            var groups = Marshal.PtrToStructure<TokenLogonGroups>(buffer);
            if (groups.Count != 1 || groups.Sid == IntPtr.Zero)
            {
                throw new SecurityException("The Windows token has no unique logon SID.");
            }

            return new ManagementIdentity(user, new SecurityIdentifier(groups.Sid));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public bool MatchesClient(NamedPipeServerStream pipe)
    {
        // Reading a message gives Windows the client security context for this call.
        bool matches = false;
        try
        {
            pipe.RunAsClient(() =>
            {
                using var client = WindowsIdentity.GetCurrent(ifImpersonating: true);
                if (client is not null && client.ImpersonationLevel >= TokenImpersonationLevel.Identification)
                {
                    matches = this == Read(client);
                }
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or Win32Exception)
        {
            using var impersonating = WindowsIdentity.GetCurrent(ifImpersonating: true);
            if (impersonating is not null)
            {
                throw new SecurityException("Could not restore the management thread identity.", error);
            }

            return false;
        }

        return matches;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenLogonGroups
    {
        public uint Count;
        public IntPtr Sid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        SafeAccessTokenHandle tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        int tokenInformationLength,
        out int returnLength);
}
