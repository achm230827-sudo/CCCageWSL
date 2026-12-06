using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using CCCageWSL.Management;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WslTestDistribution
{
    private const string DiskName = "ext4.vhdx";
    private const string RuntimeDirectory = ".runtime/P1-03";
    private const string ControlDirectory = ".runtime/P1-05/control";
    private const string RecordName = "resource.json";
    private static readonly JsonSerializerOptions RecordJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private sealed record ResourceRecord(
        int SchemaVersion, Guid ResourceId, string WindowsUserSid, string AlpineVersion, string SourceSha256,
        string FixtureSha256, string LinuxUser, int LinuxUid, int LinuxGid, RegisteredResource? Registration);

    private sealed record RegisteredResource(Guid Id, string BasePath, int Version, WslTestStorage.DiskIdentity Disk);

    private sealed record BusinessFixture(MihomoGateway Gateway, IPEndPoint Echo, CancellationToken Cancellation, WslEgressFixture Egress);
    private sealed record ProjectRequest(string Operation, string Id, string? Archive);

    public static Task<int> RunAsync(string operation, string check = "normal") =>
        RunAsync(operation, check, control: false);

    public static Task<int> RunControlAsync(string operation) =>
        RunAsync(operation, "normal", control: true);

    public static Task<int> RunProjectAsync(string operation, string id, string? archive = null) =>
        RunAsync("project", "normal", control: false, project: new ProjectRequest(operation, id, archive));

    internal static async Task<int> PrepareBrowserAsync()
    {
        try
        {
            return await WithWorkbenchLifecycleAsync(lifecycle => lifecycle.PrepareBrowserAsync());
        }
        catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException
            or InvalidOperationException or OperationCanceledException or Win32Exception)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    internal static async Task<int> PrepareClaudeAsync()
    {
        try
        {
            return await WithWorkbenchLifecycleAsync(lifecycle => lifecycle.PrepareClaudeAsync());
        }
        catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException
            or InvalidOperationException or OperationCanceledException or Win32Exception)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    internal static Task<int> RunBusinessFixtureAsync(
        MihomoGateway gateway, IPEndPoint echo, CancellationToken cancellation, WslEgressFixture egress) =>
        RunAsync("business-fixture", "normal", control: false, new BusinessFixture(gateway, echo, cancellation, egress));

    internal static Task<int> RunDirectoryFixtureAsync(WslDirectoryFixture fixture, CancellationToken cancellation) =>
        RunAsync("directory-fixture", "normal", control: false, directory: fixture, cancellation: cancellation);

    internal static async Task<TResult> WithWorkbenchLifecycleAsync<TResult>(Func<WslTestLifecycle, Task<TResult>> operation)
    {
        string repository = Directory.GetCurrentDirectory();
        if (!File.Exists(Path.Combine(repository, "CCCageWSL.slnx")))
        {
            throw new SecurityException("Open the management host from the product repository.");
        }

        var owner = ManagementIdentity.ReadCurrentHost().User;
        string runtime = Path.GetFullPath(Path.Combine(repository, RuntimeDirectory));
        using var resourceLock = LockResource(runtime, owner, mayPrepare: false);
        string recordPath = Path.Combine(runtime, RecordName);
        WslTestStorage.CheckPath(recordPath);
        var record = ReadRecord(recordPath, owner);
        using var image = OpenVerifiedImage(runtime, record);
        return await operation(OpenLifecycle(repository, runtime, WorkloadName(record), record, owner));
    }

    internal static async Task<WorkbenchObservation> ReadWorkbenchObservationAsync(CancellationToken cancellation)
    {
        try
        {
            string repository = Directory.GetCurrentDirectory();
            if (!File.Exists(Path.Combine(repository, "CCCageWSL.slnx")))
            {
                return new(WorkbenchEnvironment.Fault);
            }

            string runtime = Path.GetFullPath(Path.Combine(repository, RuntimeDirectory));
            WslTestStorage.CheckPath(runtime);
            try { _ = File.GetAttributes(runtime); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return new(WorkbenchEnvironment.Stopped);
            }

            var owner = ManagementIdentity.ReadCurrentHost().User;
            WslTestStorage.OpenDirectory(runtime, owner, create: false);
            string recordPath = Path.Combine(runtime, RecordName);
            WslTestStorage.CheckPath(recordPath);
            var record = ReadRecord(recordPath, owner);
            if (record.Registration is not { } registration)
            {
                return new(WorkbenchEnvironment.Stopped);
            }

            string name = WorkloadName(record);
            string installPath = Path.Combine(runtime, "distro");
            VerifyOwnership(registration, installPath, name, owner);
            bool running = (await WslHost.ListNamesAsync(runningOnly: true, cancellation)).Contains(name);
            VerifyOwnership(registration, installPath, name, owner);
            // The read-only host has no live guard or egress permit for a fixture launched elsewhere.
            return new(running ? WorkbenchEnvironment.Fault : WorkbenchEnvironment.Stopped);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException
            or Win32Exception or JsonException or InvalidOperationException or TimeoutException or ArgumentException)
        {
            return new(WorkbenchEnvironment.Fault);
        }
    }

    private static async Task<int> RunAsync(
        string operation, string check, bool control, BusinessFixture? business = null, ProjectRequest? project = null,
        WslDirectoryFixture? directory = null, CancellationToken cancellation = default)
    {
        try
        {
            if (project is not null)
            {
                ProjectArchive.CheckProjectId(project.Id);
            }
            using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            if (identity.ImpersonationLevel != TokenImpersonationLevel.None)
            {
                throw new SecurityException("Use a Windows process running as the fixture owner.");
            }

            var owner = ManagementIdentity.Read(identity).User;
            string repository = Directory.GetCurrentDirectory();
            if (!File.Exists(Path.Combine(repository, "CCCageWSL.slnx")))
            {
                throw new InvalidOperationException("Run the WSL fixture command from the repository root.");
            }

            string relativeDirectory = control ? ControlDirectory : RuntimeDirectory;
            string runtime = Path.GetFullPath(Path.Combine(repository, relativeDirectory));
            bool mayPrepare = operation is "prepare" or "provision";
            using var resourceLock = LockResource(runtime, owner, mayPrepare);
            string recordPath = Path.Combine(runtime, RecordName);
            WslTestStorage.CheckPath(recordPath);
            var record = File.Exists(recordPath)
                ? ReadRecord(recordPath, owner)
                : !mayPrepare ? throw new InvalidOperationException("The WSL fixture is not registered.")
                : PrepareImage(repository, runtime, recordPath, owner);

            string name = control ? ControlName(record) : WorkloadName(record);
            string fixturePath = GetFixturePath(runtime, record.ResourceId);
            using var image = OpenVerifiedImage(runtime, record);

            if (operation == "prepare")
            {
                Report(record, name, "Prepared", relativeDirectory);
                return 0;
            }

            string installPath = Path.Combine(runtime, "distro");
            WslTestStorage.CheckPath(installPath);
            if (control && operation is ("start" or "start-online" or "sample" or "stop"))
            {
                var fixture = OpenControl(repository, runtime, record, owner);
                if (operation is "start" or "start-online")
                {
                    Console.Write(await fixture.StartAsync(online: operation == "start-online"));
                }
                else if (operation == "sample")
                {
                    Console.Write((await fixture.SampleAsync()).Result);
                }
                else
                {
                    await fixture.StopAsync();
                    Report(record, name, "Stopped", relativeDirectory);
                }
                return 0;
            }
            if (project is not null || business is not null || directory is not null || operation is "start" or "start-offline" or "stop")
            {
                var lifecycle = OpenLifecycle(repository, runtime, name, record, owner);
                if (project is not null)
                {
                    string state = await RunProjectAsync(lifecycle, project);
                    Report(record, name, state, relativeDirectory);
                }
                else if (directory is not null)
                {
                    await lifecycle.RunDirectoryFixtureAsync(directory, cancellation);
                    Report(record, name, "Stopped", relativeDirectory);
                }
                else if (business is not null)
                {
                    var (config, protectedPorts) = await ControlConfigAsync(repository, owner);
                    if (business.Egress.ProtectedWindowsPort is not null && protectedPorts is null)
                    {
                        throw new SecurityException("Start the protected control endpoints for the online acceptance.");
                    }
                    ushort controlPort = ushort.Parse(config.Split(' ')[1], CultureInfo.InvariantCulture);
                    await lifecycle.RunBusinessFixtureAsync(business.Gateway, business.Echo, controlPort, business.Cancellation,
                        business.Egress, protectedPorts, business.Egress.CheckIsolation ? config : null);
                    Report(record, name, "Stopped", relativeDirectory);
                }
                else if (operation != "stop")
                {
                    string? endpoints = operation == "start-offline" ? (await ControlConfigAsync(repository, owner)).Config : null;
                    await lifecycle.StartAsync(check, endpoints);
                    Report(record, name, "RunningOffline", relativeDirectory);
                }
                else
                {
                    await lifecycle.StopAsync();
                    Report(record, name, "Stopped", relativeDirectory);
                }
                return 0;
            }

            if (record.Registration is null && operation == "provision")
            {
                record = await RegisterAsync(record, recordPath, installPath, name, fixturePath, owner);
            }
            else
            {
                var registered = record.Registration
                    ?? throw new InvalidOperationException("The prepared WSL fixture has not been registered.");
                await VerifyAsync(registered, installPath, name, owner);
            }

            Report(record, name, "Stopped", relativeDirectory);
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or SecurityException or Win32Exception or InvalidOperationException or JsonException or TimeoutException or ArgumentException)
        {
            Console.Error.WriteLine($"WSL test fixture failed. {error.Message}");
            return 1;
        }
    }

    private static async Task<string> RunProjectAsync(WslTestLifecycle lifecycle, ProjectRequest project)
    {
        if (project.Operation is "start" or "probe")
        {
            await lifecycle.StartAsync(project.Operation == "probe" ? "project-probe" : "project", project: project.Id);
            return "RunningOffline";
        }
        using var archive = project.Archive is null ? null : new WslTestStorage.ProjectArchivePath(project.Archive);
        if (project.Operation == "export")
        {
            archive!.CheckNew();
            byte[] data = await lifecycle.TransferProjectAsync(project.Operation, project.Id, ReadOnlyMemory<byte>.Empty);
            archive.Publish(data);
        }
        else
        {
            byte[] data = project.Operation == "import" ? archive!.Read() : [];
            await lifecycle.TransferProjectAsync(project.Operation, project.Id, data);
        }
        return "Stopped";
    }

    private static string ControlName(ResourceRecord record) => $"CCCageWSL-P1-05-Control-{record.ResourceId:N}";

    private static string WorkloadName(ResourceRecord record) => $"CCCageWSL-P1-Test-{record.ResourceId:N}";

    private static FileStream LockResource(string runtime, SecurityIdentifier owner, bool mayPrepare)
    {
        WslTestStorage.OpenDirectory(runtime, owner, create: mayPrepare);
        string lockPath = Path.Combine(runtime, "resource.lock");
        WslTestStorage.CheckPath(lockPath);
        return new FileStream(lockPath, mayPrepare ? FileMode.OpenOrCreate : FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    private static FileStream OpenVerifiedImage(string runtime, ResourceRecord record)
    {
        string fixturePath = GetFixturePath(runtime, record.ResourceId);
        WslTestStorage.CheckPath(fixturePath);
        var image = File.OpenRead(fixturePath);
        try
        {
            if (Convert.ToHexString(SHA256.HashData(image)) != record.FixtureSha256)
            {
                throw new InvalidDataException("The prepared WSL fixture did not match its recorded SHA-256.");
            }
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static WslTestLifecycle OpenLifecycle(
        string repository, string runtime, string name, ResourceRecord record, SecurityIdentifier owner)
    {
        var target = record.Registration
            ?? throw new InvalidOperationException("The prepared WSL fixture has not been registered.");
        string installPath = Path.Combine(runtime, "distro");
        WslTestStorage.CheckPath(installPath);
        return new WslTestLifecycle(repository, runtime, name, record.ResourceId, target.Id,
            () => VerifyOwnership(target, installPath, name, owner));
    }

    private static WslTestControl OpenControl(string repository, string runtime, ResourceRecord record, SecurityIdentifier owner)
    {
        var registration = record.Registration ?? throw new SecurityException("The control fixture has no verified registration.");
        string name = ControlName(record);
        string installPath = Path.Combine(runtime, "distro");
        return new WslTestControl(repository, runtime, name, record.ResourceId, registration.Id,
            () => VerifyOwnership(registration, installPath, name, owner));
    }

    private static async Task<(string Config, WslTestControl.ProtectedPorts? Protected)> ControlConfigAsync(
        string repository, SecurityIdentifier owner)
    {
        string runtime = Path.GetFullPath(Path.Combine(repository, ControlDirectory));
        WslTestStorage.OpenDirectory(runtime, owner, create: false);
        string lockPath = Path.Combine(runtime, "resource.lock");
        WslTestStorage.CheckPath(lockPath);
        using var resourceLock = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        string recordPath = Path.Combine(runtime, RecordName);
        WslTestStorage.CheckPath(recordPath);
        var control = OpenControl(repository, runtime, ReadRecord(recordPath, owner), owner);
        var (_, config, protectedPorts) = await control.SampleAsync();
        return (config, protectedPorts);
    }

    private static ResourceRecord PrepareImage(string repository, string runtime, string recordPath, SecurityIdentifier owner)
    {
        var id = Guid.NewGuid();
        string source = Path.Combine(repository, ".artifacts", "P1-03", WslTestImage.ArchiveName);
        WslTestStorage.CheckPath(source);
        string digest = WslTestImage.Build(source, GetFixturePath(runtime, id), id);
        var record = new ResourceRecord(1, id, owner.Value, WslTestImage.Version, WslTestImage.ArchiveSha256, digest,
            WslTestImage.LinuxUser, WslTestImage.LinuxUid, WslTestImage.LinuxGid, null);
        SaveRecord(recordPath, record);
        return record;
    }

    private static async Task<ResourceRecord> RegisterAsync(
        ResourceRecord record, string recordPath, string installPath, string name, string fixturePath, SecurityIdentifier owner)
    {
        var before = WslHost.ReadRegistrations();
        if (before.Registrations.Any(registration => NameEquals(registration.Name, name)))
        {
            throw new SecurityException("A WSL registration already uses the planned fixture name. Ownership is unconfirmed.");
        }

        var defaultRegistration = before.Registrations.SingleOrDefault(
            registration => registration.Id == before.DefaultId && registration.Installed);
        var listedBefore = await WslHost.ListNamesAsync();
        if (defaultRegistration is null || !listedBefore.Contains(defaultRegistration.Name) || listedBefore.Contains(name))
        {
            throw new InvalidOperationException("WSL requires a visible existing default to preserve the current default during import.");
        }

        var runningBefore = await WslHost.ListNamesAsync(runningOnly: true);
        if (Directory.Exists(installPath) && Directory.EnumerateFileSystemEntries(installPath).Any())
        {
            throw new SecurityException("The fixture installation directory already contains data.");
        }

        Directory.CreateDirectory(installPath);
        await WslHost.ImportAsync(name, installPath, fixturePath);
        var after = WslHost.ReadRegistrations();
        var runningAfter = await WslHost.ListNamesAsync(runningOnly: true);
        var registered = Identify(after, installPath, name, owner);
        if (runningAfter.Contains(name) || !(await WslHost.ListNamesAsync()).Contains(name))
        {
            throw new InvalidOperationException("The imported fixture could not be confirmed as installed and stopped.");
        }

        record = record with { Registration = registered };
        SaveRecord(recordPath, record);
        if (after.DefaultId != before.DefaultId || !runningAfter.SetEquals(runningBefore)
            || after.Registrations.Count != before.Registrations.Count + 1
            || before.Registrations.Any(registration => !after.Registrations.Contains(registration)))
        {
            throw new InvalidOperationException("A pre-existing WSL registration, default, or running state changed during import.");
        }

        return record;
    }

    private static async Task VerifyAsync(
        RegisteredResource expected, string installPath, string name, SecurityIdentifier owner)
    {
        VerifyOwnership(expected, installPath, name, owner);
        if (!(await WslHost.ListNamesAsync()).Contains(name) || (await WslHost.ListNamesAsync(runningOnly: true)).Contains(name))
        {
            throw new InvalidOperationException("The WSL fixture is absent or running.");
        }
    }

    private static void VerifyOwnership(
        RegisteredResource expected, string installPath, string name, SecurityIdentifier owner)
    {
        var current = Identify(WslHost.ReadRegistrations(), installPath, name, owner);
        if (current.Id != expected.Id || current.Version != expected.Version
            || !NameEquals(current.BasePath, expected.BasePath) || current.Disk != expected.Disk)
        {
            throw new SecurityException("The WSL registration or disk identity does not match the product record.");
        }

    }

    private static RegisteredResource Identify(
        WslHost.Snapshot snapshot, string installPath, string name, SecurityIdentifier owner)
    {
        var entry = snapshot.Registrations.SingleOrDefault(registration => NameEquals(registration.Name, name));
        if (entry is null || !entry.Installed || entry.Version != 2 || entry.Id == snapshot.DefaultId
            || !NameEquals(entry.VhdFileName, DiskName) || !NameEquals(NormalizePath(entry.BasePath), NormalizePath(installPath)))
        {
            throw new SecurityException("The expected non-default WSL 2 fixture registration and storage path could not be verified.");
        }

        var disk = WslTestStorage.ReadDiskIdentity(Path.Combine(installPath, DiskName), owner);
        return new RegisteredResource(entry.Id, Path.GetFullPath(installPath), entry.Version, disk);
    }

    private static bool NameEquals(string left, string right) => StringComparer.OrdinalIgnoreCase.Equals(left, right);

    private static string NormalizePath(string path)
    {
        // WSL can record a local Windows path with the extended-length prefix.
        string local = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
        return Path.IsPathFullyQualified(local) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(local)) : string.Empty;
    }

    private static string GetFixturePath(string runtime, Guid id) => Path.Combine(runtime, $"rootfs-{id:N}.tar");

    private static ResourceRecord ReadRecord(string path, SecurityIdentifier owner)
    {
        using var input = File.OpenRead(path);
        var record = JsonSerializer.Deserialize<ResourceRecord>(input, RecordJson);
        if (record is null || record.SchemaVersion != 1 || record.ResourceId == Guid.Empty
            || record.AlpineVersion != WslTestImage.Version || record.SourceSha256 != WslTestImage.ArchiveSha256
            || record.LinuxUser != WslTestImage.LinuxUser || record.LinuxUid != WslTestImage.LinuxUid
            || record.LinuxGid != WslTestImage.LinuxGid)
        {
            throw new InvalidDataException("The WSL resource record does not match the prototype fixture.");
        }
        if (record.WindowsUserSid != owner.Value)
        {
            throw new SecurityException("The WSL resource record belongs to a different Windows user.");
        }
        return record;
    }

    private static void SaveRecord(string path, ResourceRecord record)
    {
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, record, RecordJson);
            output.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: record.Registration is not null);
    }

    private static void Report(ResourceRecord record, string name, string state, string relativeDirectory)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            distribution = name,
            state,
            version = 2,
            linuxUser = record.LinuxUser,
            uid = record.LinuxUid,
            gid = record.LinuxGid,
            recordPath = $"{relativeDirectory}/{RecordName}"
        }));
    }
}
