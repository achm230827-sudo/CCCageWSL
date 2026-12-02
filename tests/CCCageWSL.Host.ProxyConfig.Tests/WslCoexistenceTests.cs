using System.Buffers.Binary;
using System.Formats.Tar;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WslCoexistenceTests
{
    internal static async Task<int> RunAsync(string selectedRun, string productName, string controlName)
    {
        if (!Guid.TryParseExact(selectedRun, "N", out var run) || run == Guid.Empty || !File.Exists("CCCageWSL.slnx"))
        {
            throw new ArgumentException("Run the coexistence test from the repository root with a new fixture ID.");
        }
        var owner = ManagementIdentity.ReadCurrentHost();
        string root = Path.GetFullPath(Path.Combine(".runtime", "P2-07", run.ToString("N")));
        WslTestStorage.OpenDirectory(root, owner.User, create: true);
        Require(!Directory.EnumerateFileSystemEntries(root).Any(), "Use a new synthetic coexistence fixture.");
        string project = $"p207-{run:N}";
        string records = Path.Combine(root, "authority");
        string main = Directory.CreateDirectory(Path.Combine(root, "main")).FullName;
        string extra = Directory.CreateDirectory(Path.Combine(root, "extra")).FullName;
        string neighbor = Directory.CreateDirectory(Path.Combine(root, "unselected")).FullName;
        File.WriteAllText(Path.Combine(main, "data.txt"), "main-original\n");
        File.WriteAllText(Path.Combine(extra, "data.txt"), "extra-original\n");
        File.WriteAllText(Path.Combine(main, "checkpoint.txt"), "ready\n");
        File.WriteAllText(Path.Combine(extra, "checkpoint.txt"), "ready\n");
        File.WriteAllText(Path.Combine(extra, "extra.txt"), "original-revoked-sample\n");
        File.WriteAllText(Path.Combine(neighbor, "sentinel.txt"), "unselected-original\n");
        string originals = OriginalsDigest(main, extra, neighbor);
        Guid primary = Guid.NewGuid(), additional = Guid.NewGuid();
        string seed = Path.Combine(root, "source.tar");
        string output = Path.Combine(root, "recovered.tar");
        using (var writer = new TarWriter(File.Open(seed, FileMode.CreateNew)))
        using (var contents = new MemoryStream("owned project fixture\n"u8.ToArray()))
        {
            WslTestLifecycle.WriteEntry(writer, "seed.txt", contents, executable: false);
        }
        string sourceHash = Digest(seed);
        var registrations = WslHost.ReadRegistrations();
        var otherRunning = await WslHost.ListNamesAsync(runningOnly: true);
        Require(productName != controlName && otherRunning.Contains(controlName) && !otherRunning.Contains(productName)
            && registrations.Registrations.Any(item => item.Name == productName),
            "The verified product and independent control must start in the expected states.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        Console.WriteLine($"P207_FIXTURE .runtime/P2-07/{run:N} synthetic-only");

        async Task SampleAsync(string label, bool productRunning, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var expected = new HashSet<string>(otherRunning, StringComparer.OrdinalIgnoreCase);
            if (productRunning) { expected.Add(productName); }
            var running = await WslHost.ListNamesAsync(runningOnly: true);
            var now = WslHost.ReadRegistrations();
            Scope(running.SetEquals(expected) && registrations.DefaultId == now.DefaultId
                && registrations.Registrations.ToHashSet().SetEquals(now.Registrations), $"WSL state or registration changed at {label}");
            Console.WriteLine($"P207_CONTROL {label} product={(productRunning ? "running" : "stopped")} other-running=matched registry=matched");
            Require(await WslTestDistribution.RunControlAsync("sample").WaitAsync(cancellation) == 0,
                "The independent WSL continuity check failed.");
        }

        async Task AuthorizeAsync(DirectoryGrants authority, CancellationToken cancellation)
        {
            var mainGrant = await authority.AuthorizeAsync(primary, main, DirectoryMode.ReadWrite, cancellation);
            var extraGrant = await authority.AuthorizeAsync(additional, extra, DirectoryMode.ReadWrite, cancellation);
            Require(mainGrant is { Revision: 1, Active: true } && extraGrant is { Revision: 2, Active: true },
                "The independent directory grants were not committed.");
            Console.WriteLine("P207_GRANTS main=active@1 extra=active@2");
        }

        await SampleAsync("baseline", false, token);
        Require(await WslTestDistribution.RunProjectAsync("import", project, seed) == 0, "The synthetic project did not import.");
        await SampleAsync("project-imported", false, token);
        string? policyHash = null;
        foreach (var stage in new[] { CoexistenceStage.Save, CoexistenceStage.Revoke, CoexistenceStage.Fault, CoexistenceStage.Restore })
        {
            string label = stage.ToString().ToLowerInvariant();
            Guid grant = stage == CoexistenceStage.Revoke ? additional : primary;
            bool mounted = false, ready = false, revoked = false;
            int readsDenied = 0, writesDenied = 0, watchesDenied = 0, extraDenied = 0;
            Console.WriteLine($"P207_SESSION stage={label}");
            var fixture = CreateFixture(records, grant, project, stage, async (authority, request, decision, cancellation) =>
            {
                Require(request.Grant == grant, "The live channel did not use the selected grant.");
                if (revoked)
                {
                    Expect(request, decision, DirectoryDecision.Revoked);
                    if (request.Operation == DirectoryOperation.ReadRange) { ++readsDenied; }
                    if (request.Operation == DirectoryOperation.WriteRange) { ++writesDenied; }
                    if (request.Operation == DirectoryOperation.WatchPoll) { ++watchesDenied; }
                }
                if (stage == CoexistenceStage.Restore && request.Path == "extra.txt")
                {
                    Expect(request, decision, DirectoryDecision.NotFound);
                    ++extraDenied;
                }
                if (request.Operation == DirectoryOperation.WatchOpen)
                {
                    Require(decision == DirectoryDecision.Allowed && !mounted, "The live watch did not open once.");
                    mounted = true;
                    await SampleAsync($"{label}-mounted", true, cancellation);
                }
                if (request.Path == "checkpoint.txt" && request.Operation == DirectoryOperation.ReadRange && request.Data.Length == 20
                    && BinaryPrimitives.ReadUInt32LittleEndian(request.Data.AsSpan(16)) > 0)
                {
                    Require(mounted && !ready && decision == DirectoryDecision.Allowed, "The active session checkpoint was not reached.");
                    ready = true;
                    if (stage == CoexistenceStage.Revoke)
                    {
                        var receipt = await authority.RevokeAsync(grant, cancellation);
                        Require(receipt is { Active: false, Revision: 3 }, "The active additional grant was not revoked.");
                        revoked = true;
                        Console.WriteLine("P207_REVOKE extra=revoked@3 handles=2 watch=1");
                        await SampleAsync("extra-revoked", true, cancellation);
                    }
                    else
                    {
                        Require(stage == CoexistenceStage.Fault, "An unrelated session reached the fault checkpoint.");
                        await SampleAsync("fault-before-disconnect", true, cancellation);
                        return false;
                    }
                }
                return true;
            }, stage == CoexistenceStage.Save ? AuthorizeAsync : null);
            Require(await WslTestDistribution.RunDirectoryFixtureAsync(fixture, token) == 0 && mounted
                && (stage != CoexistenceStage.Fault || ready)
                && (stage != CoexistenceStage.Revoke || revoked && readsDenied == 2 && writesDenied == 2 && watchesDenied > 0)
                && (stage != CoexistenceStage.Restore || extraDenied > 0),
                $"The product fixture did not complete {label}.");

            Require(!File.Exists(".runtime/P1-03/active-run.json"), "The product lifecycle receipt was not released.");
            using (var unlocked = File.Open(Path.Combine(records, "directory-grants.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            Console.WriteLine($"P207_HOST_RELEASE stage={label} receipt=gone grant-lock=free");
            await SampleAsync($"{label}-stopped", false, token);
            Scope(OriginalsDigest(main, extra, neighbor) == originals, $"a Windows original changed during {label}");
            string record = Path.Combine(records, "directory-grants.json");
            if (stage == CoexistenceStage.Revoke) { policyHash = Digest(record); }
            if (stage is CoexistenceStage.Fault or CoexistenceStage.Restore)
            {
                Require(policyHash is not null && Digest(record) == policyHash, "The recovered grant ledger differs from the durable revocation.");
            }
            if (stage == CoexistenceStage.Fault)
            {
                var old = CreateFixture(records, additional, project, CoexistenceStage.Restore, (_, _, _, _) =>
                    throw new SecurityException("P207_SCOPE_FAILURE the revoked share served an old selection."));
                await WslSharedRecoveryTests.CheckStartupRefusalAsync(old, "old extra grant", "Windows share startup was refused (Revoked).", token);
                Console.WriteLine("P207_OLD_GRANT revision=3 mount=absent decision=Revoked");
                await SampleAsync("old-grant-refused", false, token);
            }
        }
        Require(await WslTestDistribution.RunProjectAsync("export", project, output) == 0, "The preserved project did not export.");
        VerifyArchive(output);
        Scope(OriginalsDigest(main, extra, neighbor) == originals && Digest(seed) == sourceHash,
            "a Windows original, unselected sibling or source archive changed");
        await SampleAsync("export-verified", false, token);
        Console.WriteLine($"P207_RETAINED windows-originals=matched sha256={originals} grant-revision=3 linux-files=5");
        Console.WriteLine("PASS coexistence start, stop, fault, revocation, owned cleanup and recovery");
        return 0;
    }

    private static WslDirectoryFixture CreateFixture(string records, Guid grant, string project, CoexistenceStage stage,
        Func<DirectoryGrants, DirectoryRequest, DirectoryDecision, CancellationToken, Task<bool>> observe,
        Func<DirectoryGrants, CancellationToken, Task>? configure = null) =>
        new(records, Encoding.ASCII.GetBytes($"{grant:N}\n"), configure ?? ((_, _) => Task.CompletedTask),
            observe, DirectoryFixtureKind.Sharing, new WslCoexistence(project, stage));

    private static void VerifyArchive(string path)
    {
        var expected = new Dictionary<string, string>(StringComparer.Ordinal) { ["seed.txt"] = "owned project fixture\n" };
        foreach (string role in new[] { "workload", "child" })
        {
            expected.Add($".p207-{role}.txt", $"saved in {role}\n");
            expected.Add($".p207-{role}.json", $"{{\"role\":\"{role}\",\"offline\":true}}\n");
        }
        using var archive = new TarReader(File.OpenRead(path));
        while (archive.GetNextEntry() is { } entry)
        {
            Require(expected.Remove(entry.Name, out string? content) && entry.EntryType == TarEntryType.RegularFile && entry.DataStream is not null,
                "The recovered project archive contains an unexpected object.");
            using var reader = new StreamReader(entry.DataStream!, leaveOpen: true);
            Require(reader.ReadToEnd() == content, "The recovered project file or configuration differs.");
        }
        Require(expected.Count == 0, "The recovered project archive is incomplete.");
        Console.WriteLine($"P207_ARCHIVE retained=5 sha256={Digest(path)}");
    }

    private static string OriginalsDigest(params string[] directories)
    {
        var list = new StringBuilder();
        foreach (string directory in directories)
        {
            using var tree = WindowsDirectoryTree.Open(directory);
            var root = tree.Ids[^1];
            list.AppendLine($"{Path.GetFileName(directory)} {root.Volume:X8} {root.File:X16}");
            foreach (string path in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal))
            {
                string name = Path.GetFileName(path);
                using var handle = tree.OpenFile(name, write: false);
                using var content = new FileStream(handle, FileAccess.Read);
                list.AppendLine($"{name} {WindowsDirectoryTree.FileId(handle):X16} {Convert.ToHexString(SHA256.HashData(content))}");
            }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(list.ToString())));
    }

    private static string Digest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static void Expect(DirectoryRequest request, DirectoryDecision actual, DirectoryDecision expected)
    {
        string item = request.Path.Length == 0 ? "<root>" : request.Path;
        Scope(actual != DirectoryDecision.Allowed, $"{request.Operation} {item} was allowed");
        Require(actual == expected, $"Expected {expected} for {request.Operation} {item}, got {actual}.");
        Console.WriteLine($"P207_DECISION {request.Operation} {item} {actual}");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) { throw new InvalidOperationException(message); }
    }

    private static void Scope(bool condition, string message)
    {
        if (!condition) { throw new SecurityException($"P207_SCOPE_FAILURE {message}."); }
    }
}
