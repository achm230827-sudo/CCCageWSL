using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security;
using System.Text.Json;

namespace CCCageWSL.Host;

internal enum DirectoryMode { ReadOnly, ReadWrite }
internal enum DirectoryOperation : byte
{
    Read = (byte)'R', Write = (byte)'W', Stat = (byte)'S', List = (byte)'L',
    ReadRange = (byte)'r', WriteRange = (byte)'w', Resize = (byte)'T',
    Create = (byte)'C', Rename = (byte)'N', Delete = (byte)'D', WatchOpen = (byte)'B',
    WatchPoll = (byte)'P', WatchClose = (byte)'U'
}
internal enum DirectoryDecision
{
    Allowed, InvalidRequest, OutsideScope, MissingGrant, Revoked, ReadOnly, WindowsDenied, DirectoryChanged, SizeLimit,
    NotFound, AlreadyExists, Busy, IoFailure, NotDirectory
}
internal sealed record DirectoryRequest(Guid Grant, DirectoryOperation Operation, string Path, byte[] Data);

[SupportedOSPlatform("windows")]
internal sealed partial class DirectoryGrants : IDisposable
{
    internal const int MaxFileBytes = 2048;
    private const int MaxRecords = 256;
    private static readonly JsonSerializerOptions RecordJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly ManagementIdentity owner;
    private readonly SemaphoreSlim policy = new(1);
    private readonly FileStream ownershipLock;
    private readonly string path;
    private readonly string pending;
    private Snapshot state;
    private bool closed;

    internal sealed record Grant(Guid Id, string WindowsPath, WindowsDirectoryTree.ObjectId[] Ancestry,
        DirectoryMode Mode, bool Active, long Revision, string AuthorizedByLogon);

    private sealed record Snapshot(int Schema, Guid Resource, Guid Registration, string WindowsOwner, string WindowsExecutor,
        long Revision, Grant[] Grants);

    public DirectoryGrants(string directory, Guid resource, Guid registration)
    {
        if (resource == Guid.Empty || registration == Guid.Empty)
        {
            throw new SecurityException("Directory permissions require a registered product instance.");
        }
        owner = ManagementIdentity.ReadCurrentHost();
        WslTestStorage.OpenDirectory(directory, owner.User, create: true);
        string lockPath = Path.Combine(directory, "directory-grants.lock");
        WslTestStorage.CheckPath(lockPath);
        ownershipLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            path = Path.Combine(directory, "directory-grants.json");
            pending = Path.Combine(directory, "directory-grants.pending");
            WslTestStorage.CheckPath(path);
            WslTestStorage.CheckPath(pending);
            if (File.Exists(pending))
            {
                throw new SecurityException("An interrupted directory policy update requires recovery.");
            }
            if (File.Exists(path))
            {
                using var input = File.OpenRead(path);
                state = JsonSerializer.Deserialize<Snapshot>(input, RecordJson)
                    ?? throw new SecurityException("The directory grant record is absent.");
                ValidateRecord(resource, registration);
            }
            else
            {
                state = new Snapshot(1, resource, registration, owner.User.Value, owner.User.Value, 0, []);
                Save(state);
            }
        }
        catch
        {
            ownershipLock.Dispose();
            throw;
        }
    }

    public async Task<Grant> AuthorizeAsync(Guid id, string selection, DirectoryMode mode, CancellationToken cancellation,
        bool verifyMode = false)
    {
        await policy.WaitAsync(cancellation);
        try
        {
            RequireOwner();
            if (id == Guid.Empty || !Enum.IsDefined(mode) || state.Grants.Length >= MaxRecords
                || state.Grants.Any(grant => grant.Id == id))
            {
                throw new ArgumentException("An explicit directory mode and a new grant ID are required.");
            }
            using var root = WindowsDirectoryTree.Open(selection);
            if (verifyMode) VerifyWorkbenchRoot(root, mode);
            var ancestry = root.Ids;
            if (state.Grants.Any(grant => grant.Active && (grant.Ancestry.Contains(ancestry[^1])
                || ancestry.Contains(grant.Ancestry[^1]))))
            {
                throw new SecurityException("Overlapping directory grants require revoking the existing grant first.");
            }
            var grant = new Grant(id, root.PathName, ancestry, mode, true, checked(state.Revision + 1), owner.LogonSid.Value);
            Commit(state with { Revision = grant.Revision, Grants = [.. state.Grants, grant] });
            workbenchVerified?.Add(id);
            return grant;
        }
        finally { policy.Release(); }
    }

    public async Task<Grant> RevokeAsync(Guid id, CancellationToken cancellation)
    {
        await policy.WaitAsync(cancellation);
        try
        {
            RequireOwner();
            int index = Array.FindIndex(state.Grants, grant => grant.Id == id);
            if (index < 0)
            {
                throw new ArgumentException("The selected directory grant does not exist.");
            }
            var grant = state.Grants[index];
            if (!grant.Active)
            {
                return grant;
            }
            var revoked = grant with { Active = false, Revision = checked(state.Revision + 1) };
            var grants = (Grant[])state.Grants.Clone();
            grants[index] = revoked;
            Commit(state with { Revision = revoked.Revision, Grants = grants });
            CloseWatch(id);
            return revoked;
        }
        finally { policy.Release(); }
    }

    internal async Task<DirectoryDecision> RespondAsync(DirectoryRequest request,
        Func<DirectoryDecision, ReadOnlyMemory<byte>, Task> send, CancellationToken cancellation)
    {
        await policy.WaitAsync(cancellation);
        try
        {
            RequireOwner();
            var (decision, data) = Execute(request);
            // The reply completes inside the same policy turn as authorization and I/O.
            await send(decision, data);
            return decision;
        }
        finally { policy.Release(); }
    }

    private (DirectoryDecision Decision, byte[] Data) Execute(DirectoryRequest request)
    {
        bool legacy = request.Operation is DirectoryOperation.Read or DirectoryOperation.Write;
        bool write = request.Operation is DirectoryOperation.Write or DirectoryOperation.WriteRange or DirectoryOperation.Resize
            or DirectoryOperation.Create or DirectoryOperation.Rename or DirectoryOperation.Delete;
        if (!Enum.IsDefined(request.Operation) || (legacy && ((!write && request.Data.Length != 0)
            || request.Data.Length > MaxFileBytes)))
        {
            return (DirectoryDecision.InvalidRequest, []);
        }
        var grant = Array.Find(state.Grants, grant => grant.Id == request.Grant);
        if (grant is null)
        {
            return (DirectoryDecision.MissingGrant, []);
        }
        if (!grant.Active)
        {
            return (DirectoryDecision.Revoked, []);
        }
        if (write && grant.Mode != DirectoryMode.ReadWrite)
        {
            return (DirectoryDecision.ReadOnly, []);
        }
        try
        {
            using var tree = WindowsDirectoryTree.Open(grant.WindowsPath);
            if (!tree.Ids.SequenceEqual(grant.Ancestry))
            {
                return (DirectoryDecision.DirectoryChanged, []);
            }
            if (!legacy)
            {
                return ExecuteSharing(tree, request);
            }
            using var file = tree.OpenFile(request.Path, write);
            using var content = new FileStream(file, write ? FileAccess.ReadWrite : FileAccess.Read);
            if (content.Length > MaxFileBytes)
            {
                return (DirectoryDecision.SizeLimit, []);
            }
            if (write)
            {
                UpdateFile(content, request.Data);
                return (DirectoryDecision.Allowed, []);
            }
            byte[] bytes = new byte[content.Length];
            content.ReadExactly(bytes);
            return (DirectoryDecision.Allowed, bytes);
        }
        catch (SecurityException)
        {
            return (DirectoryDecision.OutsideScope, []);
        }
        catch (Win32Exception error)
        {
            return (error.NativeErrorCode switch
            {
                2 or 3 => DirectoryDecision.NotFound,
                5 => DirectoryDecision.WindowsDenied,
                32 or 33 => DirectoryDecision.Busy,
                80 or 183 => DirectoryDecision.AlreadyExists,
                267 => DirectoryDecision.NotDirectory,
                _ => DirectoryDecision.IoFailure
            }, []);
        }
        catch (UnauthorizedAccessException)
        {
            return (DirectoryDecision.WindowsDenied, []);
        }
        catch (IOException)
        {
            return (DirectoryDecision.IoFailure, []);
        }
    }

    private void UpdateFile(FileStream content, byte[] data)
    {
        var original = new byte[content.Length];
        content.ReadExactly(original);
        try
        {
            StoreFile(content, data);
        }
        catch (IOException updateError)
        {
            try
            {
                StoreFile(content, original);
            }
            catch (IOException restoreError)
            {
                closed = true;
                throw new InvalidOperationException("Directory writes are closed because the original contents could not be restored.",
                    new AggregateException(updateError, restoreError));
            }
            throw;
        }
    }

    private static void StoreFile(FileStream file, byte[] data)
    {
        file.Position = 0;
        file.Write(data);
        file.SetLength(data.Length);
        file.Flush(flushToDisk: true);
    }

    private void RequireOwner()
    {
        if (closed || owner != ManagementIdentity.ReadCurrentHost())
        {
            throw new SecurityException("Directory grants are closed or belong to a different host session.");
        }
    }

    private void ValidateRecord(Guid resource, Guid registration)
    {
        if (state.Schema != 1 || state.Resource != resource || state.Registration != registration
            || state.WindowsOwner != owner.User.Value || state.WindowsExecutor != owner.User.Value
            || state.Revision < 0 || state.Grants is null || state.Grants.Length > MaxRecords
            || state.Grants.Any(grant => grant is null || grant.Id == Guid.Empty || string.IsNullOrEmpty(grant.WindowsPath)
                || grant.Ancestry is null || grant.Ancestry.Length < 2 || !Enum.IsDefined(grant.Mode)
                || grant.Revision < 1 || grant.Revision > state.Revision || string.IsNullOrEmpty(grant.AuthorizedByLogon))
            || state.Grants.DistinctBy(grant => grant.Id).Count() != state.Grants.Length)
        {
            throw new SecurityException("The directory authorization record does not match the fixture and Windows owner.");
        }
    }

    private void Commit(Snapshot next)
    {
        try
        {
            using (var marker = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                marker.Flush(flushToDisk: true);
            }
            Save(next);
            File.Delete(pending);
            state = next;
        }
        catch
        {
            closed = true;
            throw;
        }
    }

    private void Save(Snapshot next)
    {
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, next, RecordJson);
            output.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    public void Dispose()
    {
        closed = true;
        foreach (var watch in watches.Values)
        {
            watch.Dispose();
        }
        ownershipLock.Dispose();
        policy.Dispose();
    }
}
