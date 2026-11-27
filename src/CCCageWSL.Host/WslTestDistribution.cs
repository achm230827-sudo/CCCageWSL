using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WslTestDistribution
{
    private const string DiskName = "ext4.vhdx";
    private const string RuntimeDirectory = ".runtime/P1-03";
    private const string RecordName = "resource.json";
    private static readonly JsonSerializerOptions RecordJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private sealed record ResourceRecord(
        int SchemaVersion, Guid ResourceId, string WindowsUserSid, string AlpineVersion, string SourceSha256,
        string FixtureSha256, string LinuxUser, int LinuxUid, int LinuxGid, RegisteredResource? Registration);

    private sealed record RegisteredResource(Guid Id, string BasePath, int Version, WslTestStorage.DiskIdentity Disk);

    public static async Task<int> RunAsync(string operation)
    {
        try
        {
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

            string runtime = Path.GetFullPath(Path.Combine(repository, RuntimeDirectory));
            WslTestStorage.OpenDirectory(runtime, owner, create: operation != "verify");
            string lockPath = Path.Combine(runtime, "resource.lock");
            WslTestStorage.CheckPath(lockPath);
            using var resourceLock = new FileStream(lockPath, operation == "verify" ? FileMode.Open : FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            string recordPath = Path.Combine(runtime, RecordName);
            WslTestStorage.CheckPath(recordPath);
            var record = File.Exists(recordPath)
                ? ReadRecord(recordPath, owner)
                : operation == "verify" ? throw new InvalidOperationException("The WSL fixture is not registered.")
                : PrepareImage(repository, runtime, recordPath, owner);

            string name = $"CCCageWSL-P1-Test-{record.ResourceId:N}";
            string fixturePath = GetFixturePath(runtime, record.ResourceId);
            WslTestStorage.CheckPath(fixturePath);
            using var image = File.OpenRead(fixturePath);
            if (Convert.ToHexString(SHA256.HashData(image)) != record.FixtureSha256)
            {
                throw new InvalidDataException("The prepared WSL fixture did not match its recorded SHA-256.");
            }

            if (operation == "prepare")
            {
                Report(record, name, "Prepared");
                return 0;
            }

            string installPath = Path.Combine(runtime, "distro");
            WslTestStorage.CheckPath(installPath);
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

            Report(record, name, "Stopped");
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or SecurityException or Win32Exception or InvalidOperationException or JsonException or TimeoutException or ArgumentException)
        {
            Console.Error.WriteLine($"WSL test fixture failed. {error.Message}");
            return 1;
        }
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
        var current = Identify(WslHost.ReadRegistrations(), installPath, name, owner);
        if (current.Id != expected.Id || current.Version != expected.Version
            || !NameEquals(current.BasePath, expected.BasePath) || current.Disk != expected.Disk)
        {
            throw new SecurityException("The WSL registration or disk identity does not match the product record.");
        }

        if (!(await WslHost.ListNamesAsync()).Contains(name) || (await WslHost.ListNamesAsync(runningOnly: true)).Contains(name))
        {
            throw new InvalidOperationException("The WSL fixture is absent or running.");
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

    private static void Report(ResourceRecord record, string name, string state)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            distribution = name,
            state,
            version = 2,
            linuxUser = record.LinuxUser,
            uid = record.LinuxUid,
            gid = record.LinuxGid,
            recordPath = $"{RuntimeDirectory}/{RecordName}"
        }));
    }
}
