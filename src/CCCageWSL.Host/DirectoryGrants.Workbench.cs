using System.Buffers.Binary;
using System.ComponentModel;
using System.Security;
using System.Text;

namespace CCCageWSL.Host;

internal sealed partial class DirectoryGrants
{
    private HashSet<Guid>? workbenchVerified;

    internal static string WorkbenchName(Guid grant, Guid main) => grant == main ? "main" : $"extra-{grant:N}";

    internal async Task<(Grant Grant, bool? Verified)[]> ReadWorkbenchAsync(CancellationToken cancellation)
    {
        await policy.WaitAsync(cancellation);
        try
        {
            RequireOwner();
            return state.Grants.Select(grant => (grant, workbenchVerified?.Contains(grant.Id))).ToArray();
        }
        finally { policy.Release(); }
    }

    internal async Task PrepareWorkbenchAsync(Guid main, CancellationToken cancellation)
    {
        await policy.WaitAsync(cancellation);
        try
        {
            RequireOwner();
            workbenchVerified = [];
            foreach (var grant in state.Grants.Where(item => item.Active))
            {
                try
                {
                    using var tree = WindowsDirectoryTree.Open(grant.WindowsPath);
                    if (!tree.Ids.SequenceEqual(grant.Ancestry)) continue;
                    VerifyWorkbenchRoot(tree, grant.Mode);
                    workbenchVerified.Add(grant.Id);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException
                    or Win32Exception or ArgumentException)
                {
                    // An unverifiable directory is omitted from this generation.
                }
            }
            if (!workbenchVerified.Contains(main)) throw new WorkbenchProjectException("The primary Windows grant did not revalidate.");
        }
        finally { policy.Release(); }
    }

    private static void VerifyWorkbenchRoot(WindowsDirectoryTree tree, DirectoryMode mode)
    {
        using var product = WindowsDirectoryTree.Open(Directory.GetCurrentDirectory());
        var ids = tree.Ids;
        var productIds = product.Ids;
        if (ids.Contains(productIds[^1]) || productIds.Contains(ids[^1]))
        {
            throw new SecurityException("The shared scope overlaps the trusted product repository.");
        }
        static string Prefix(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + '\\';
        string selected = Prefix(tree.PathName);
        foreach (var registration in WslHost.ReadRegistrations().Registrations)
        {
            string registered = registration.BasePath;
            if (registered.StartsWith(@"\\?\", StringComparison.Ordinal)) registered = registered[4..];
            if (!Path.IsPathFullyQualified(registered)) continue;
            string protectedPath = Prefix(registered);
            if (selected.StartsWith(protectedPath, StringComparison.OrdinalIgnoreCase)
                || protectedPath.StartsWith(selected, StringComparison.OrdinalIgnoreCase))
            {
                throw new SecurityException("The shared scope overlaps a registered WSL disk.");
            }
        }
        if (mode == DirectoryMode.ReadWrite) tree.VerifyRootWriteAccess();
    }

    internal async Task RespondWorkbenchAsync(Guid binding, Guid main, DirectoryRequest request,
        Func<DirectoryDecision, ReadOnlyMemory<byte>, Task> send, CancellationToken cancellation)
    {
        await policy.WaitAsync(cancellation);
        try
        {
            RequireOwner();
            var (decision, data) = ProjectRequest(binding, main, request);
            await send(decision, data);
        }
        finally { policy.Release(); }
    }

    private (DirectoryDecision, byte[] Data) ProjectRequest(Guid binding, Guid main, DirectoryRequest request)
    {
        if (request.Grant != binding || workbenchVerified is null)
        {
            return (DirectoryDecision.InvalidRequest, []);
        }
        if (request.Path.Length == 0)
        {
            return request.Operation switch
            {
                DirectoryOperation.Stat when request.Data.Length == 0 => (DirectoryDecision.Allowed, Describe(new(0, 0, 0, true))),
                DirectoryOperation.List when request.Data.Length == 4 => (DirectoryDecision.Allowed,
                    WorkbenchEntries(main, BinaryPrimitives.ReadUInt32LittleEndian(request.Data))),
                DirectoryOperation.WatchOpen or DirectoryOperation.WatchPoll or DirectoryOperation.WatchClose =>
                    Execute(request with { Grant = main }),
                _ => (DirectoryDecision.ReadOnly, [])
            };
        }

        var (scope, relative) = SplitWorkbenchPath(request.Path);
        var source = Array.Find(state.Grants, grant => WorkbenchName(grant.Id, main) == scope);
        if (source is null) return (DirectoryDecision.MissingGrant, []);
        if (!source.Active) return (DirectoryDecision.Revoked, []);
        if (!workbenchVerified.Contains(source.Id)) return (DirectoryDecision.WindowsDenied, []);
        if (relative.Length == 0 && request.Operation is not (DirectoryOperation.Stat or DirectoryOperation.List))
        {
            return (DirectoryDecision.ReadOnly, []);
        }
        if (request.Operation == DirectoryOperation.Rename)
        {
            try
            {
                var (destination, path) = SplitWorkbenchPath(StrictName.GetString(request.Data));
                if (destination != scope || path.Length == 0) return (DirectoryDecision.OutsideScope, []);
                request = request with { Data = StrictName.GetBytes(path) };
            }
            catch (DecoderFallbackException) { return (DirectoryDecision.InvalidRequest, []); }
        }
        return Execute(request with { Grant = source.Id, Path = relative });
    }

    private byte[] WorkbenchEntries(Guid main, uint start)
    {
        using var output = new MemoryStream();
        if (start >= state.Grants.Length) return [];
        foreach (var grant in state.Grants.Where(grant => grant.Active && workbenchVerified!.Contains(grant.Id)).Skip((int)start))
        {
            byte[] name = Encoding.ASCII.GetBytes(WorkbenchName(grant.Id, main));
            if (output.Length + 3 + name.Length > ListAndEventBytes) break;
            output.WriteByte(2);
            output.WriteByte((byte)name.Length);
            output.WriteByte(0);
            output.Write(name);
        }
        return output.ToArray();
    }

    private static (string Scope, string Relative) SplitWorkbenchPath(string path)
    {
        int slash = path.IndexOf('/');
        return slash < 0 ? (path, "") : (path[..slash], path[(slash + 1)..]);
    }
}
