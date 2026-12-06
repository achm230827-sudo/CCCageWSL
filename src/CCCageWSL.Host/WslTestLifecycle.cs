using System.Formats.Tar;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CCCageWSL.Management;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal sealed partial class WslTestLifecycle(
    string repository, string runtime, string name, Guid resourceId, Guid registrationId, Action verifyOwnership)
{
    private const string RuncSha256 = "50DCC0B257D724FE07F3852C2DDA52340223F038227C7572644EEC870741223E";
    private readonly string receiptPath = Path.Combine(runtime, "active-run.json");
    private sealed record Receipt(Guid RegistrationId, Guid Generation);
    private sealed record Package(byte[] Data, string[] Digests);

    internal sealed record WorkbenchRun(Guid Generation, Process Guard, WorkbenchProjectSelection Project,
        WorkbenchShare? Share, string? ClaudeBuild) : IAsyncDisposable
    {
        public bool IsAlive => !Guard.HasExited && Share?.IsAlive != false;

        public async ValueTask DisposeAsync()
        {
            using (Guard)
            {
                if (Share is not null)
                {
                    try { await Share.DisposeAsync(); }
                    finally { Share.Grants.Dispose(); }
                }
            }
        }
    }

    internal async Task<bool> IsVerifiedRunningAsync()
    {
        verifyOwnership();
        bool running = await WslHost.IsRunningAsync(name);
        verifyOwnership();
        return running;
    }

    internal bool HasGeneration(Guid generation) => ReadReceipt()?.Generation == generation;

    internal async Task<WorkbenchRun> StartWorkbenchAsync()
    {
        var store = Projects();
        var selected = store.Read();
        string? claudeBuild = ReadClaudeBuild();
        bool linux = selected.Kind == WorkbenchProjectKind.Linux;
        string mode = linux ? "workbench-project" : "workbench";
        var package = BuildPackage(mode, endpoints: null, project: linux);
        DirectoryGrants? grants = null;
        Receipt? receipt = null;
        Process? guard = null;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            if (selected.Kind == WorkbenchProjectKind.Windows)
            {
                grants = store.OpenGrants(selected.Profile);
                await grants.PrepareWorkbenchAsync(selected.Main, deadline.Token);
            }
            receipt = await ClaimStoppedAsync();
            guard = WslHost.StartGuard(name, ReadLauncher(linux),
                [resourceId.ToString("D"), receipt.Generation.ToString("N"), mode, .. package.Digests,
                    .. linux ? new[] { selected.LinuxId! } : Array.Empty<string>()]);
            _ = guard.SafeHandle;
            // The trusted launcher emits bounded diagnostics and forwards no workload streams.
            _ = guard.StandardError.ReadToEndAsync();
            var ready = ReadWorkbenchReadyAsync(guard.StandardOutput, receipt.Generation, deadline.Token);
            await WslHost.SendAsync(guard.StandardInput.BaseStream, package.Data, deadline.Token);
            string evidence = await ready;
            if (!HasLine(evidence, "VERIFIED namespaces identity handles channels")
                || !await IsVerifiedRunningAsync() || guard.HasExited)
            {
                throw new SecurityException("The workbench guard was not verified.");
            }
            WorkbenchShare? share = grants is null ? null : await StartWorkbenchShareAsync(receipt.Generation,
                grants, selected.Main, deadline.Token);
            if (share is not null)
            {
                grants = null; // The workbench run now owns this authorized file service.
                Console.WriteLine("P306_FILE_CHANNEL generation=matched private-share=verified");
            }
            Console.Write(evidence);
            return new WorkbenchRun(receipt.Generation, guard, selected, share, claudeBuild);
        }
        catch (Exception startError)
        {
            if (receipt is null) throw;
            try
            {
                try
                {
                    if (guard is { HasExited: false })
                    {
                        guard.Kill();
                    }
                }
                finally
                {
                    await StopClaimedAsync();
                }
            }
            catch (Exception cleanupError)
            {
                throw new IOException("Guarded workbench start failed and targeted cleanup could not be confirmed.",
                    new AggregateException(startError, cleanupError));
            }
            finally
            {
                guard?.Dispose();
            }
            throw;
        }
        finally { grants?.Dispose(); }
    }

    private static async Task<string> ReadWorkbenchReadyAsync(StreamReader source, Guid generation, CancellationToken cancellation)
    {
        var evidence = new StringBuilder();
        while (await source.ReadLineAsync(cancellation) is { } line)
        {
            evidence.AppendLine(line);
            if (evidence.Length > 16_384)
            {
                throw new InvalidDataException("The workbench guard exceeded its readiness evidence limit.");
            }
            if (line == $"READY {generation:N}")
            {
                return evidence.ToString();
            }
        }

        throw new IOException("The workbench guard exited before verifying the generation.");
    }

    public async Task StartAsync(string check, string? endpoints = null, string? project = null)
    {
        var package = BuildPackage(check, endpoints, project is not null);
        string launcher = ReadLauncher(project is not null);
        var receipt = await ClaimStoppedAsync();
        try
        {
            string result = await WslHost.RunGuardAsync(name, launcher, package.Data,
                [resourceId.ToString("D"), receipt.Generation.ToString("N"), check, .. package.Digests,
                    .. project is null ? Array.Empty<string>() : new[] { project }]);
            verifyOwnership();
            if (check is not ("normal" or "project" or "project-probe") || !HasLine(result, $"READY {receipt.Generation:N}")
                || !HasLine(result, "VERIFIED namespaces identity handles channels")
                || (endpoints is not null && !HasLine(result, "OFFLINE_PROBE workload=8:EPERM child=8:EPERM"))
                || !await WslHost.IsRunningAsync(name))
            {
                throw new SecurityException("The guarded workload could not be verified.");
            }

            Console.Write(result);
        }
        catch (Exception startError)
        {
            try
            {
                await StopClaimedAsync();
            }
            catch (Exception cleanupError)
            {
                throw new IOException($"Guarded start failed. {startError.Message} Targeted cleanup failed. {cleanupError.Message}",
                    cleanupError);
            }
            throw;
        }
    }

    public async Task<byte[]> TransferProjectAsync(string operation, string project, ReadOnlyMemory<byte> archive)
    {
        string launcher = ReadLauncher(project: true);
        var receipt = await ClaimStoppedAsync();
        string[] arguments = [resourceId.ToString("D"), receipt.Generation.ToString("N"), $"project-{operation}", project];
        try
        {
            if (operation == "export")
            {
                return await WslHost.RunGuardExportAsync(name, launcher, arguments);
            }

            Console.Write(await WslHost.RunGuardAsync(name, launcher, archive, arguments));
            return [];
        }
        finally
        {
            await StopClaimedAsync();
        }
    }

    private async Task<Receipt> ClaimStoppedAsync()
    {
        verifyOwnership();
        if (await WslHost.IsRunningAsync(name))
        {
            throw new InvalidOperationException("The fixture is already running.");
        }

        RetireStoppedReceipt();
        var receipt = new Receipt(registrationId, Guid.NewGuid());
        SaveReceipt(receipt);
        try
        {
            verifyOwnership();
            if (await WslHost.IsRunningAsync(name))
            {
                throw new InvalidOperationException("The fixture started before the guarded launch.");
            }
        }
        catch
        {
            File.Delete(receiptPath);
            throw;
        }
        return receipt;
    }

    private async Task StopClaimedAsync()
    {
        await WslHost.StopVerifiedAsync(name, verifyOwnership);
        File.Delete(receiptPath);
    }

    public async Task StopAsync()
    {
        verifyOwnership();
        var receipt = ReadReceipt();
        if (!await WslHost.IsRunningAsync(name))
        {
            if (receipt is not null)
            {
                File.Delete(receiptPath);
            }
            return;
        }
        if (receipt is null)
        {
            throw new SecurityException("The running fixture has no recorded guarded generation.");
        }

        string result = await WslHost.RunGuardAsync(name, ReadLauncher(), ReadOnlyMemory<byte>.Empty,
            resourceId.ToString("D"), receipt.Generation.ToString("N"), "stop");
        if (!HasLine(result, $"OWNED {receipt.Generation:N}"))
        {
            throw new SecurityException("The live fixture does not match the recorded generation.");
        }

        await WslHost.StopVerifiedAsync(name, verifyOwnership);
        File.Delete(receiptPath);
    }

    private void RetireStoppedReceipt()
    {
        if (ReadReceipt() is not null)
        {
            File.Delete(receiptPath);
        }
    }

    private Receipt? ReadReceipt()
    {
        WslTestStorage.CheckPath(receiptPath);
        if (!File.Exists(receiptPath))
        {
            return null;
        }
        using var input = File.OpenRead(receiptPath);
        var receipt = JsonSerializer.Deserialize<Receipt>(input);
        if (receipt is null || receipt.RegistrationId != registrationId || receipt.Generation == Guid.Empty)
        {
            throw new SecurityException("The lifecycle record does not belong to the current fixture.");
        }
        return receipt;
    }

    private void SaveReceipt(Receipt receipt)
    {
        string temporary = $"{receiptPath}.{receipt.Generation:N}.tmp";
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, receipt);
            output.Flush(flushToDisk: true);
        }
        File.Move(temporary, receiptPath);
    }

    private Package BuildPackage(string mode, string? endpoints, bool project)
    {
        string cache = Path.Combine(repository, ".artifacts", "P1-04");
        using var tar = new MemoryStream();
        string[] digests = new string[endpoints is null ? 3 : 4];
        using (var writer = new TarWriter(tar, leaveOpen: true))
        {
            string payload = mode == "project-probe" ? Path.Combine(repository, ".artifacts", "P2-01", "probe")
                : endpoints is null ? Path.Combine(cache, "workload") : Path.Combine(repository, ".artifacts", "P1-05", "probe");
            string[] buildFiles = [Path.Combine(cache, "runc.amd64"), Path.Combine(cache, "gate"), payload];
            string[] entries = ["runc", "gate", "workload"];
            for (int i = 0; i < buildFiles.Length; ++i)
            {
                digests[i] = WriteExecutable(writer, buildFiles[i], entries[i]);
            }

            using var config = OpenResource("P104.config.json");
            if (project)
            {
                var root = JsonNode.Parse(config) ?? throw new InvalidDataException("Missing product runtime configuration.");
                MountProject(root);
                using var rendered = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(root));
                WriteEntry(writer, "config.template", rendered, executable: false);
            }
            else
            {
                WriteEntry(writer, "config.template", config, executable: false);
            }
            if (endpoints is not null)
            {
                byte[] data = Encoding.ASCII.GetBytes(endpoints + "\n");
                digests[3] = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
                using var input = new MemoryStream(data);
                WriteEntry(writer, "offline.config", input, executable: false);
            }
        }
        return new Package(tar.ToArray(), digests);
    }

    internal async Task RunDirectoryFixtureAsync(WslDirectoryFixture fixture, CancellationToken cancellation)
    {
        if (fixture.Coexistence is { } coexistence)
        {
            ProjectArchive.CheckProjectId(coexistence.Project);
            if (fixture.Kind != DirectoryFixtureKind.Sharing || !Enum.IsDefined(coexistence.Stage))
            {
                throw new ArgumentException("The coexistence fixture requires a verified share and a defined stage.");
            }
        }
        Guid? mountGrant = fixture.Mount ? fixture.ReadMountGrant() : null;
        if (mountGrant is { } selected)
        {
            fixture = fixture with { ProbeInput = Encoding.ASCII.GetBytes($"{selected:N}\n") };
        }
        var package = BuildDirectoryPackage(fixture);
        verifyOwnership();
        using var grants = new DirectoryGrants(fixture.RecordDirectory, resourceId, registrationId);
        var receipt = await ClaimStoppedAsync();
        try
        {
            await fixture.Configure(grants, cancellation);
            if (mountGrant is { } id)
            {
                await VerifyShareRootAsync(grants, id, cancellation);
            }
            var challenge = Guid.NewGuid();
            string launcher = ReadLauncher();
            string[] arguments = [resourceId.ToString("D"), receipt.Generation.ToString("N"), fixture.Mount ? "sharing" : "directory",
                .. package.Digests[..4], package.Data.Length.ToString(CultureInfo.InvariantCulture), challenge.ToString("N"), package.Digests[4]];
            if (fixture.Kind == DirectoryFixtureKind.ProjectWorkflow)
            {
                launcher = ReadScript("P205.setup.sh") + "\n" + launcher;
                arguments = [.. arguments, "workflow"];
            }
            if (fixture.Coexistence is { } cycle)
            {
                launcher = ReadScript("P207.cleanup.sh") + "\n" + ReadLauncher(project: true);
                arguments = [.. arguments, "coexistence", cycle.Project, cycle.Stage.ToString().ToLowerInvariant()];
            }
            using var process = fixture.Mount ? WslHost.StartPrivateMountGuard(name, launcher, arguments)
                : WslHost.StartGuard(name, launcher, arguments);
            await WslDirectorySession.RunAsync(process, package.Data, resourceId, receipt.Generation, challenge, () =>
            {
                verifyOwnership();
                if (ReadReceipt() != receipt || process.HasExited)
                {
                    throw new SecurityException("The directory channel no longer belongs to the active fixture.");
                }
            }, grants, fixture, cancellation);
        }
        finally
        {
            await StopClaimedAsync();
        }
    }

    private static async Task VerifyShareRootAsync(DirectoryGrants grants, Guid id, CancellationToken token)
    {
        var root = new DirectoryRequest(id, DirectoryOperation.Stat, "", []);
        var decision = await grants.RespondAsync(root, (_, _) => Task.CompletedTask, token);
        Console.WriteLine($"SHARE_START directory={decision}");
        if (decision != DirectoryDecision.Allowed)
        {
            throw new SecurityException($"Windows share startup was refused ({decision}).");
        }
    }

    private Package BuildDirectoryPackage(WslDirectoryFixture fixture)
    {
        string previous = Path.Combine(repository, ".artifacts", "P1-04");
        bool mount = fixture.Mount;
        bool workflow = fixture.Kind == DirectoryFixtureKind.ProjectWorkflow;
        string storage = Path.Combine(repository, ".artifacts", mount ? "P2-03" : "P2-02");
        string backend = mount ? "sharefs" : "relay";
        string probeDirectory = fixture.Kind switch
        {
            _ when fixture.Coexistence is not null => Path.Combine(repository, ".artifacts", "P2-07"),
            DirectoryFixtureKind.PathBoundary => Path.Combine(repository, ".artifacts", "P2-04"),
            DirectoryFixtureKind.ProjectWorkflow => Path.Combine(repository, ".artifacts", "P2-05"),
            DirectoryFixtureKind.StorageRecovery => Path.Combine(repository, ".artifacts", "P2-06"),
            _ => storage
        };
        using var tar = new MemoryStream();
        string[] digests;
        using (var writer = new TarWriter(tar, leaveOpen: true))
        {
            digests =
            [
                WriteExecutable(writer, Path.Combine(previous, "runc.amd64"), "runc"),
                WriteExecutable(writer, Path.Combine(previous, "gate"), "gate"),
                WriteExecutable(writer, Path.Combine(probeDirectory, "probe"), "workload"),
                WriteExecutable(writer, Path.Combine(storage, backend), backend),
                Convert.ToHexString(SHA256.HashData(fixture.ProbeInput)).ToLowerInvariant()
            ];
            using var config = OpenResource("P104.config.json");
            var root = JsonNode.Parse(config) ?? throw new InvalidDataException("Missing product runtime configuration.");
            var rules = root["linux"]!["seccomp"]!["syscalls"]!.AsArray();
            if (mount)
            {
                MountShare(root);
                rules.Add(JsonNode.Parse("""
                    {"names":["poll","ppoll","pwrite64","pread64","ftruncate","fsync",
                        "fdatasync","rename","renameat","renameat2","unlink","unlinkat"],"action":"SCMP_ACT_ALLOW"}
                    """));
            }
            else
            {
                rules.Add(JsonNode.Parse("""{"names":["connect","setsockopt"],"action":"SCMP_ACT_ALLOW"}"""));
                rules.Add(JsonNode.Parse("""
                    {"names":["socket"],"action":"SCMP_ACT_ALLOW","args":[
                        {"index":0,"value":2,"valueTwo":0,"op":"SCMP_CMP_EQ"},
                        {"index":1,"value":15,"valueTwo":1,"op":"SCMP_CMP_MASKED_EQ"},
                        {"index":2,"value":0,"valueTwo":0,"op":"SCMP_CMP_EQ"}
                    ]}
                    """));
            }
            if (workflow)
            {
                root["mounts"]!.AsArray().Add(JsonNode.Parse("""
                    {"destination":"/work","type":"tmpfs","source":"tmpfs",
                     "options":["rw","nosuid","nodev","noexec","mode=0700","uid=20001","gid=20001","size=16m"]}
                    """));
                rules.Add(JsonNode.Parse("""
                    {"names":["chdir","getcwd","umask","uname","mkdir","mkdirat","rmdir","fchmod","chmod","fchmodat",
                        "link","linkat","utimensat","pipe","pipe2","vfork","madvise","getrusage","gettimeofday","pselect6","statfs"],
                     "action":"SCMP_ACT_ALLOW"}
                    """));
                // Allow threads and ordinary subprocesses while excluding every namespace creation flag.
                rules.Add(JsonNode.Parse("""
                    {"names":["clone"],"action":"SCMP_ACT_ALLOW","args":[
                        {"index":0,"value":2114060416,"valueTwo":0,"op":"SCMP_CMP_MASKED_EQ"}
                    ]}
                    """));
                WriteWorkflowTools(writer, probeDirectory);
            }
            if (fixture.Coexistence is not null)
            {
                MountProject(root);
            }
            using var rendered = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(root));
            WriteEntry(writer, "config.template", rendered, executable: false);
            using var inputs = new MemoryStream(fixture.ProbeInput);
            WriteEntry(writer, "directory-inputs", inputs, executable: false);
            string script = fixture.Coexistence is not null ? "P207.serve.sh" : mount ? "P203.serve.sh" : "P202.serve.sh";
            using var supervisor = new MemoryStream(Encoding.UTF8.GetBytes(ReadScript(script)));
            WriteEntry(writer, "directory.sh", supervisor, executable: false);
        }
        return new Package(tar.ToArray(), digests);
    }

    private static void MountShare(JsonNode root) =>
        root["mounts"]!.AsArray().Add(JsonNode.Parse("""
            {"destination":"/share","type":"bind","source":"@SHARE_SOURCE@","options":["bind","private","rw","nosuid","nodev","noexec"]}
            """));

    private static void MountProject(JsonNode root, bool setProcess = true)
    {
        if (setProcess)
        {
            root["process"]!["cwd"] = "/project";
            root["process"]!["args"]!.AsArray().Add("@PROJECT_INODE@");
        }
        root["mounts"]!.AsArray().Add(JsonNode.Parse("""
            {"destination":"/project","type":"bind","source":"@PROJECT_SOURCE@","options":["bind","private","rw","nosuid","nodev"]}
            """));
        AllowProjectFiles(root);
    }

    private static void AllowProjectFiles(JsonNode root)
    {
        root["linux"]!["seccomp"]!["syscalls"]!.AsArray().Add(JsonNode.Parse("""
            {"names":["fsync","fdatasync","mkdir","mkdirat","unlink","unlinkat","rename","renameat","renameat2","ftruncate"],
             "action":"SCMP_ACT_ALLOW"}
            """));
    }

    private static void WriteWorkflowTools(TarWriter writer, string directory)
    {
        using var pin = OpenResource("P205.tools.json");
        using var tools = JsonDocument.Parse(pin);
        foreach (var entry in tools.RootElement.EnumerateArray())
        {
            string file = entry.GetProperty("file").GetString() ?? "";
            if (!WindowsDirectoryTree.IsComponent(file))
            {
                throw new InvalidDataException("The workflow tool has an invalid package name.");
            }
            string path = Path.Combine(directory, file);
            WslTestStorage.CheckPath(path);
            using var input = File.OpenRead(path);
            if (input.Length is < 4 or > 16 * 1024 * 1024
                || Convert.ToHexString(SHA256.HashData(input)) != entry.GetProperty("sha256").GetString())
            {
                throw new InvalidDataException($"The workflow package '{file}' did not match its pinned SHA-256.");
            }
            input.Position = 0;
            if (file.EndsWith(".apk", StringComparison.Ordinal))
            {
                WriteEntry(writer, file, input, executable: false);
                continue;
            }

            using var zip = new ZipArchive(input);
            var stylua = zip.GetEntry("stylua");
            if (stylua is null || stylua.Length is < 4 or > 16 * 1024 * 1024)
            {
                throw new InvalidDataException("The workflow formatter binary is unavailable.");
            }
            using var binary = stylua.Open();
            using var executable = new MemoryStream();
            binary.CopyTo(executable);
            executable.Position = 0;
            WriteEntry(writer, "stylua", executable, executable: true);
        }
        foreach (string script in new[] { "attest.sh", "workflow.sh" })
        {
            using var content = new MemoryStream(Encoding.UTF8.GetBytes(ReadScript($"P205.{script}")));
            WriteEntry(writer, script, content, executable: false);
        }
    }

    internal async Task RunBusinessFixtureAsync(
        MihomoGateway gateway, IPEndPoint fixtureDestination, ushort controlPort, CancellationToken cancellation,
        WslEgressFixture egress, WslTestControl.ProtectedPorts? protectedPorts, string? isolationEndpoints)
    {
        if (!gateway.IsAvailable || fixtureDestination.Port == 0 || controlPort == 0
            || !fixtureDestination.Address.Equals(IPAddress.Loopback))
        {
            throw new SecurityException("The business fixture requires a bound core and a project loopback endpoint.");
        }
        bool inject = egress.Inject != EgressFault.None || egress.NetworkFault is not null;
        bool online = egress.ProtectedWindowsPort.HasValue;
        var joint = egress.Joint;
        if (online && (inject && joint is null || !egress.EnableDns || protectedPorts is null
            || egress.ProtectedWindowsPort is 0 || egress.ProtectedWindowsPort == protectedPorts.Wsl
            || egress.ProtectedWindowsPort == fixtureDestination.Port))
        {
            throw new SecurityException("Online acceptance requires distinct protected test endpoints and the normal DNS path.");
        }
        if (egress.CheckIsolation && (!online || isolationEndpoints is null))
        {
            throw new SecurityException("Isolation acceptance requires the verified online control endpoints.");
        }
        if (egress.Management is { } management && (!egress.CheckIsolation && joint is null || management.ControllerPort != gateway.ControllerPort
            || management.GatewayPort != gateway.Port || management.SubscriptionPort == 0 || management.InstanceId == Guid.Empty))
        {
            throw new SecurityException("Management acceptance requires isolated fixtures and the current owned core ports.");
        }
        if (egress.NetworkFault is { } fault && (!egress.EnableDns || fault.HoldDns && egress.WaitForPendingDns is null
            || fault.ExpectedFaults.Length == 0 || (fault.Trigger is null && egress.Inject == EgressFault.None)))
        {
            throw new SecurityException("Network fault acceptance requires an owned fault trigger and DNS observations.");
        }
        if (egress.ObserveResources is not null && (!egress.EnableDns || online || inject || egress.CheckIsolation))
        {
            throw new SecurityException("Resource sampling requires the guarded business and DNS fixture.");
        }
        if (egress.HostRoute is not null && (!egress.EnableDns || online || inject || egress.ObserveResources is not null))
        {
            throw new SecurityException("The host route probe requires an isolated online business and DNS fixture.");
        }
        if (joint is not null && (!online || egress.CheckIsolation || egress.Management is null
            || egress.NetworkFault is not { HoldDns: true } || egress.Inject != EgressFault.None
            || joint.Directory.Kind != DirectoryFixtureKind.Sharing || joint.Directory.Coexistence is not null))
        {
            throw new SecurityException("Joint acceptance requires a verified directory grant and the guarded business, DNS and management fixtures.");
        }
        var (dnsMode, probePhase) = joint is not null ? ("joint", "P2-08")
            : egress.HostRoute is not null ? ("host-route", "P1-18")
            : egress.ObserveResources is not null ? ("resources", "P1-17")
            : egress.Management is not null ? ("management", "P1-15")
            : egress.NetworkFault is { } networkFault ? (networkFault.HoldDns ? "dns-fault" : "dns-idle", "P1-16")
            : (egress.CheckIsolation, online, inject, egress.EnableDns) switch
        {
            (true, _, _, _) => ("isolation", "P1-14"),
            (_, true, _, _) => ("online", "P1-13"),
            (_, _, true, _) => ("permit", "P1-12"),
            (_, _, _, true) => ("dns", "P1-11"),
            _ => ("tcp", "P1-10")
        };
        var package = BuildBusinessPackage(egress.EnableDns, probePhase, isolationEndpoints, egress.Management, egress.HostRoute,
            joint?.Directory);
        string launcher = ReadLauncher();
        var receipt = await ClaimStoppedAsync();
        try
        {
            var challenge = Guid.NewGuid();
            string[] arguments = [resourceId.ToString("D"), receipt.Generation.ToString("N"), "business", .. package.Digests[..4],
                package.Data.Length.ToString(CultureInfo.InvariantCulture), challenge.ToString("N"),
                (egress.ProtectedWindowsPort ?? fixtureDestination.Port).ToString(CultureInfo.InvariantCulture),
                (online ? protectedPorts!.Wsl : controlPort).ToString(CultureInfo.InvariantCulture), dnsMode,
                .. online ? [protectedPorts!.Lan.ToString(CultureInfo.InvariantCulture)] : Array.Empty<string>()];
            void VerifyLaunch()
            {
                verifyOwnership();
                if (ReadReceipt() != receipt)
                {
                    throw new SecurityException("The active WSL launch no longer matches the channel receipt.");
                }
            }
            Task RunSession(Process process, WslJointFileChannel? files = null) =>
                WslBusinessSession.RunFixtureAsync(process, package.Data, resourceId, registrationId, receipt.Generation,
                    challenge, gateway, fixtureDestination, VerifyLaunch, cancellation, egress, files);

            if (joint is null)
            {
                using var process = WslHost.StartGuard(name, launcher, arguments);
                await RunSession(process);
            }
            else
            {
                using var grants = new DirectoryGrants(joint.Directory.RecordDirectory, resourceId, registrationId);
                await joint.Directory.Configure(grants, cancellation);
                await VerifyShareRootAsync(grants, joint.Directory.ReadMountGrant(), cancellation);
                VerifyLaunch();
                using var process = WslHost.StartPrivateMountGuard(name, launcher,
                    [.. arguments, joint.DisconnectShare ? "file" : "dns"]);
                var fileChallenge = Guid.NewGuid();
                using var backend = WslHost.StartGuard(name, ReadScript("P208.attach.sh"),
                    resourceId.ToString("D"), receipt.Generation.ToString("N"), fileChallenge.ToString("N"),
                    package.Digests[4], package.Digests[5]);
                await RunJointChannelsAsync(backend, receipt.Generation, fileChallenge, grants, joint.Directory,
                    VerifyLaunch, files => RunSession(process, files), cancellation);
            }
        }
        finally
        {
            await StopClaimedAsync();
        }
    }

    private async Task RunJointChannelsAsync(Process backend, Guid generation, Guid challenge, DirectoryGrants grants,
        WslDirectoryFixture directory, Action verifyLaunch, Func<WslJointFileChannel, Task> runBusiness, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(55));
        Task? closed = null;
        Task Close() => closed ??= backend.StandardInput.BaseStream.DisposeAsync().AsTask();
        var serve = WslDirectorySession.ServeMountedAsync(backend, resourceId, generation, challenge,
            verifyLaunch, grants, directory, deadline.Token);
        try
        {
            await runBusiness(new WslJointFileChannel(serve, Close));
            await Close().WaitAsync(deadline.Token);
            await serve.WaitAsync(deadline.Token);
        }
        catch
        {
            if (serve.IsFaulted)
            {
                Console.Error.WriteLine(serve.Exception!.GetBaseException().Message);
            }
            throw;
        }
        finally
        {
            await deadline.CancelAsync();
            try { await Close().WaitAsync(TimeSpan.FromSeconds(4)); }
            finally
            {
                if (!backend.HasExited)
                {
                    backend.Kill();
                    await backend.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        }
    }

    private Package BuildBusinessPackage(bool dns, string probePhase, string? isolationEndpoints, WslManagementProbe? management,
        WslHostRouteProbe? hostRoute, WslDirectoryFixture? directory)
    {
        string previous = Path.Combine(repository, ".artifacts", "P1-04");
        string current = Path.Combine(repository, ".artifacts", "P1-10");
        using var tar = new MemoryStream();
        string[] digests;
        using (var writer = new TarWriter(tar, leaveOpen: true))
        {
            digests =
            [
                WriteExecutable(writer, Path.Combine(previous, "runc.amd64"), "runc"),
                WriteExecutable(writer, Path.Combine(previous, "gate"), "gate"),
                WriteExecutable(writer, Path.Combine(repository, ".artifacts", probePhase, "probe"), "workload"),
                WriteExecutable(writer, Path.Combine(current, "relay"), "relay")
            ];

            using var config = OpenResource("P104.config.json");
            var root = JsonNode.Parse(config) ?? throw new InvalidDataException("Missing product runtime configuration.");
            var rules = root["linux"]!["seccomp"]!["syscalls"]!.AsArray();
            AllowBusinessSockets(rules, dns);
            if (directory is not null)
            {
                MountShare(root);
                rules.Add(JsonNode.Parse("""
                    {"names":["pread64"],"action":"SCMP_ACT_ALLOW"}
                    """));
                byte[] bytes = Encoding.ASCII.GetBytes($"{directory.ReadMountGrant():N}\n");
                using var input = new MemoryStream(bytes);
                WriteEntry(writer, "directory-inputs", input, executable: false);
                digests =
                [
                    .. digests,
                    WriteExecutable(writer, Path.Combine(repository, ".artifacts", "P2-03", "sharefs"), "sharefs"),
                    Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
                ];
            }
            using var rendered = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(root));
            WriteEntry(writer, "config.template", rendered, executable: false);
            using var script = new StreamReader(OpenResource("P110.business.sh"));
            using var supervisor = new MemoryStream(Encoding.UTF8.GetBytes(script.ReadToEnd().ReplaceLineEndings("\n")));
            WriteEntry(writer, "business.sh", supervisor, executable: false);
            if (probePhase == "P1-17")
            {
                using var resourceScript = new StreamReader(OpenResource("P117.resource.sh"));
                using var commands = new MemoryStream(Encoding.UTF8.GetBytes(resourceScript.ReadToEnd().ReplaceLineEndings("\n")));
                WriteEntry(writer, "resource.sh", commands, executable: false);
            }
            if (isolationEndpoints is not null)
            {
                WriteIsolationInputs(writer, isolationEndpoints);
            }
            if (management is not null)
            {
                WriteManagementInputs(writer, management);
            }
            if (hostRoute is not null)
            {
                WriteHostRouteInputs(writer, hostRoute);
            }
        }
        return new Package(tar.ToArray(), digests);
    }

    private static void AllowBusinessSockets(JsonArray rules, bool dns)
    {
        // The ordinary workload gets TCP sockets within its verified loopback-only namespace.
        rules.Add(JsonNode.Parse("""{"names":["connect","setsockopt","shutdown"],"action":"SCMP_ACT_ALLOW"}"""));
        (int Family, int Type)[] sockets = dns ? [(2, 1), (10, 1), (2, 2)] : [(2, 1), (10, 1)];
        if (dns)
        {
            rules.Add(JsonNode.Parse("""
                {"names":["bind","sendto","recvfrom","sendmsg","recvmsg","poll","ppoll","getsockname"],"action":"SCMP_ACT_ALLOW"}
                """));
        }
        foreach (var (family, type) in sockets)
        {
            rules.Add(JsonSerializer.SerializeToNode(new
            {
                names = new[] { "socket" }, action = "SCMP_ACT_ALLOW",
                args = new[]
                {
                    new { index = 0, value = family, valueTwo = 0, op = "SCMP_CMP_EQ" },
                    new { index = 1, value = 15, valueTwo = type, op = "SCMP_CMP_MASKED_EQ" },
                    new { index = 2, value = 0, valueTwo = 0, op = "SCMP_CMP_EQ" }
                }
            }));
        }
    }

    private static void WriteHostRouteInputs(TarWriter writer, WslHostRouteProbe probe)
    {
        if (probe.V4.AddressFamily != AddressFamily.InterNetwork || probe.V6.AddressFamily != AddressFamily.InterNetworkV6
            || IPAddress.IsLoopback(probe.V4.Address) || IPAddress.IsLoopback(probe.V6.Address) || probe.V6.Address.IsIPv4MappedToIPv6
            || probe.V4.Address.Equals(IPAddress.Any) || probe.V6.Address.Equals(IPAddress.IPv6Any) || probe.V6.Address.ScopeId != 0
            || probe.V4.Port == 0 || probe.V6.Port == 0)
        {
            throw new SecurityException("The host route fixture requires specific non-loopback endpoints in both families.");
        }
        byte[] metadata = Encoding.ASCII.GetBytes(FormattableString.Invariant(
            $"{probe.V4.Address} {probe.V4.Port} {probe.V6.Address} {probe.V6.Port}\n"));
        using var input = new MemoryStream(metadata);
        WriteEntry(writer, "host-route-inputs", input, executable: false);
        using var checksum = new MemoryStream(Encoding.ASCII.GetBytes(
            $"{Convert.ToHexString(SHA256.HashData(metadata)).ToLowerInvariant()}  host-route-inputs\n"));
        WriteEntry(writer, "host-route.sha256", checksum, executable: false);
    }

    private static void WriteManagementInputs(TarWriter writer, WslManagementProbe probe)
    {
        if (!probe.CredentialPath.StartsWith("/mnt/", StringComparison.Ordinal)
            || probe.CredentialPath.Any(char.IsControl))
        {
            throw new SecurityException("The credential canary path is outside the expected test format.");
        }
        byte[] metadata = Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"{probe.ControllerPort} {probe.GatewayPort} {probe.SubscriptionPort} {probe.InstanceId:D}\n{probe.CredentialPath}\n"));
        using var input = new MemoryStream(metadata);
        WriteEntry(writer, "management-inputs", input, executable: false);
        using var checksum = new MemoryStream(Encoding.ASCII.GetBytes(
            $"{Convert.ToHexString(SHA256.HashData(metadata)).ToLowerInvariant()}  management-inputs\n"));
        WriteEntry(writer, "management.sha256", checksum, executable: false);
    }

    private void WriteIsolationInputs(TarWriter writer, string endpoints)
    {
        string tracePath = Path.Combine(repository, ".artifacts", "P1-14", "interop-trace");
        string traceHash = WriteExecutable(writer, tracePath, "interop-trace");
        string marker = Path.Combine(repository, ".artifacts", "P1-14", "windows-marker.exe");
        WslTestStorage.CheckPath(marker);
        using var source = File.OpenRead(marker);
        if (source.Length is < 2 or > 1024 * 1024 || source.ReadByte() != 'M' || source.ReadByte() != 'Z')
        {
            throw new InvalidDataException("The synthetic Windows executable is invalid.");
        }
        source.Position = 0;
        string markerHash = Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant();
        source.Position = 0;
        WriteEntry(writer, "windows-marker.exe", source, executable: true);
        byte[] endpointData = Encoding.ASCII.GetBytes(endpoints + "\n");
        using var input = new MemoryStream(endpointData);
        WriteEntry(writer, "isolation-endpoints", input, executable: false);
        string endpointHash = Convert.ToHexString(SHA256.HashData(endpointData)).ToLowerInvariant();
        using var digests = new MemoryStream(Encoding.ASCII.GetBytes(
            $"{markerHash}  windows-marker.exe\n{endpointHash}  isolation-endpoints\n{traceHash}  interop-trace\n"));
        WriteEntry(writer, "isolation.sha256", digests, executable: false);
    }

    private static string WriteExecutable(TarWriter writer, string path, string entry)
    {
        WslTestStorage.CheckPath(path);
        using var source = File.OpenRead(path);
        if (source.Length is < 4 or > 16 * 1024 * 1024)
        {
            throw new InvalidDataException("An invalid fixture executable was supplied.");
        }
        Span<byte> signature = stackalloc byte[4];
        source.ReadExactly(signature);
        if (!signature.SequenceEqual("\u007fELF"u8))
        {
            throw new InvalidDataException("An expected ELF executable was absent.");
        }
        source.Position = 0;
        string digest = Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant();
        if (entry == "runc" && !string.Equals(digest, RuncSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The runc binary does not match the pinned release.");
        }
        source.Position = 0;
        WriteEntry(writer, entry, source, executable: true);
        return digest;
    }

    internal static void WriteEntry(TarWriter writer, string name, Stream content, bool executable)
    {
        var mode = UnixFileMode.UserRead;
        if (executable)
        {
            mode |= UnixFileMode.UserExecute;
        }
        writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name) { DataStream = content, Mode = mode });
    }

    internal static Stream OpenResource(string name) =>
        typeof(WslTestLifecycle).Assembly.GetManifestResourceStream(name)
        ?? throw new InvalidDataException($"The bundled fixture resource '{name}' is unavailable.");

    private static string ReadLauncher(bool project = false) =>
        (project ? ReadScript("P201.storage.sh") + "\n" : "") + ReadScript("P104.launch.sh");

    private static string ReadScript(string resource)
    {
        using var reader = new StreamReader(OpenResource(resource));
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    private static bool HasLine(string text, string line) =>
        text.Split('\n').Any(value => value.TrimEnd('\r') == line);
}
