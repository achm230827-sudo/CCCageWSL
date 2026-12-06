using System.Runtime.Versioning;
using System.Security;
using System.Text.Json;
using CCCageWSL.Management;

namespace CCCageWSL.Host;

internal sealed class WorkbenchProjectException(string message) : IOException(message);

internal sealed record WorkbenchProjectSelection(WorkbenchProjectKind Kind, string? LinuxId = null,
    Guid Profile = default, Guid Main = default)
{
    internal static readonly WorkbenchProjectSelection Empty = new(WorkbenchProjectKind.None);
}

[SupportedOSPlatform("windows")]
internal sealed class WorkbenchProjectStore
{
    private readonly string directory;
    private readonly string record;
    private readonly Guid resource;
    private readonly Guid registration;
    private readonly ManagementIdentity owner;

    internal WorkbenchProjectStore(string directory, Guid resource, Guid registration)
    {
        this.directory = directory;
        this.resource = resource;
        this.registration = registration;
        owner = ManagementIdentity.ReadCurrentHost();
        WslTestStorage.OpenDirectory(directory, owner.User, create: true);
        record = Path.Combine(directory, "selection.json");
    }

    internal WorkbenchProjectSelection Read()
    {
        WslTestStorage.CheckPath(record);
        if (!File.Exists(record)) return WorkbenchProjectSelection.Empty;
        using var source = File.OpenRead(record);
        var snapshot = JsonSerializer.Deserialize<ProjectRecord>(source);
        if (snapshot is not { Project: { } selected } || snapshot.Schema != 1 || snapshot.Resource != resource
            || snapshot.Registration != registration || snapshot.Owner != owner.User.Value)
        {
            throw new SecurityException("The project selection does not belong to this registered resource.");
        }
        if (selected.Kind == WorkbenchProjectKind.Linux && selected.Profile == Guid.Empty && selected.Main == Guid.Empty
            && selected.LinuxId is { } project)
        {
            ProjectArchive.CheckProjectId(project);
            return selected;
        }
        if (selected.Kind == WorkbenchProjectKind.Windows && selected.Profile != Guid.Empty
            && selected.Main != Guid.Empty && selected.LinuxId is null)
        {
            return selected;
        }
        throw new SecurityException("The stored project selection is invalid.");
    }

    internal void Save(WorkbenchProjectSelection project)
    {
        WslTestStorage.CheckPath(record);
        string staging = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, new ProjectRecord(1, resource, registration, owner.User.Value, project));
                output.Flush(flushToDisk: true);
            }
            File.Move(staging, record, overwrite: true);
        }
        finally { File.Delete(staging); }
    }

    internal DirectoryGrants OpenGrants(Guid profile)
    {
        if (profile == Guid.Empty) throw new SecurityException("A selected Windows project is required.");
        return new DirectoryGrants(Path.Combine(directory, $"grants-{profile:N}"), resource, registration);
    }

    private sealed record ProjectRecord(int Schema, Guid Resource, Guid Registration, string Owner, WorkbenchProjectSelection Project);
}
