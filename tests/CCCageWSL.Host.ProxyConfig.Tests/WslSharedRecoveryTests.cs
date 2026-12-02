using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WslSharedRecoveryTests
{
    private static readonly string[] Roles = ["workload", "child"];

    internal static async Task<int> RunAsync(string selectedRun)
    {
        if (!Guid.TryParseExact(selectedRun, "N", out var run) || run == Guid.Empty || !File.Exists("CCCageWSL.slnx"))
        {
            throw new ArgumentException("Run the sharing recovery test from the repository root with a new fixture ID.");
        }
        var owner = ManagementIdentity.ReadCurrentHost();
        string root = Path.GetFullPath(Path.Combine(".runtime", "P2-06", run.ToString("N")));
        WslTestStorage.OpenDirectory(root, owner.User, create: true);
        Require(!Directory.EnumerateFileSystemEntries(root).Any(), "Use a new synthetic recovery fixture.");
        string main = Directory.CreateDirectory(Path.Combine(root, "main")).FullName;
        string extra = Directory.CreateDirectory(Path.Combine(root, "extra")).FullName;
        string records = Path.Combine(root, "authority");
        string locked = Path.Combine(main, "acl.txt");
        string phase = Path.Combine(main, "phase.txt");
        File.WriteAllText(phase, "save\n");
        File.WriteAllText(locked, "acl-original\n");
        File.WriteAllText(Path.Combine(extra, "phase.txt"), "revoke\n");
        File.WriteAllText(Path.Combine(extra, "checkpoint.txt"), "ready\n");
        var mainFiles = new Dictionary<string, (ulong Id, string Expected)>();
        var extraFiles = new Dictionary<string, (ulong Id, string Expected)>();
        foreach (string role in Roles)
        {
            SaveFixture(mainFiles, Path.Combine(main, $"data-{role}.txt"), "project=initial\n", "project=written\n");
            SaveFixture(mainFiles, Path.Combine(main, $"settings-{role}.json"), "{\"revision\":1}\n", "{\"revision\":2}\n");
            SaveFixture(extraFiles, Path.Combine(extra, $"extra-{role}.txt"), "extra=initial\n", "extra=written\n");
        }
        string lockedHash = Digest(locked);
        Guid mainGrant = Guid.NewGuid();
        Guid extraGrant = Guid.NewGuid();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        Console.WriteLine($"P206_SHARE_FIXTURE .runtime/P2-06/{run:N} synthetic-only");

        async Task AuthorizeAsync(DirectoryGrants authority, CancellationToken cancellation)
        {
            var primary = await authority.AuthorizeAsync(mainGrant, main, DirectoryMode.ReadWrite, cancellation);
            var additional = await authority.AuthorizeAsync(extraGrant, extra, DirectoryMode.ReadWrite, cancellation);
            Require(primary is { Active: true, Revision: 1 } && additional is { Active: true, Revision: 2 },
                "The two synthetic grant records were not committed separately.");
            Console.WriteLine("P206_GRANTS main=read-write@1 extra=read-write@2");
        }

        await RunMainAsync(records, mainGrant, restoring: false, AuthorizeAsync, token);
        VerifyFiles(mainFiles, "main-stopped");
        await RevokeLiveAsync(records, extraGrant, token);
        VerifyFiles(extraFiles, "extra-revoked");

        string recordPath = Path.Combine(records, "directory-grants.json");
        string recordHash = Digest(recordPath);
        using (var ledger = JsonDocument.Parse(File.ReadAllBytes(recordPath)))
        {
            var grants = ledger.RootElement.GetProperty("grants");
            Require(ledger.RootElement.GetProperty("revision").GetInt64() == 3 && grants.GetArrayLength() == 2
                && grants[0].GetProperty("id").GetGuid() == mainGrant && grants[0].GetProperty("active").GetBoolean()
                && grants[0].GetProperty("revision").GetInt64() == 1
                && grants[1].GetProperty("id").GetGuid() == extraGrant && !grants[1].GetProperty("active").GetBoolean()
                && grants[1].GetProperty("revision").GetInt64() == 3, "The updated grant record was not retained at stop.");
        }
        await ExpectRefusedAsync(records, extraGrant, "old-extra-selection", "Windows share startup was refused (Revoked).", token);

        string moved = Path.Combine(root, "detached-main");
        string replacement = Directory.CreateDirectory(Path.Combine(root, "replacement")).FullName;
        string marker = Path.Combine(replacement, "replacement.txt");
        File.WriteAllText(marker, "unselected-replacement\n");
        string markerHash = Digest(marker);
        WslTestStorage.CheckPath(main);
        WslTestStorage.CheckPath(moved);
        WslTestStorage.CheckPath(replacement);
        Directory.Move(main, moved);
        bool replaced = false;
        try
        {
            Directory.Move(replacement, main);
            replaced = true;
            await ExpectRefusedAsync(records, mainGrant, "same-name-root", "Windows share startup was refused (DirectoryChanged).", token);
        }
        finally
        {
            if (replaced) { Directory.Move(main, replacement); }
            Directory.Move(moved, main);
        }

        var directory = new DirectoryInfo(main);
        var rootAcl = directory.GetAccessControl(AccessControlSections.Access);
        var denyListing = new FileSystemAccessRule(owner.User, FileSystemRights.ListDirectory, AccessControlType.Deny);
        rootAcl.AddAccessRule(denyListing);
        directory.SetAccessControl(rootAcl);
        try
        {
            await ExpectRefusedAsync(records, mainGrant, "current-root-acl", "Windows share startup was refused (WindowsDenied).", token);
        }
        finally
        {
            rootAcl.RemoveAccessRuleSpecific(denyListing);
            directory.SetAccessControl(rootAcl);
        }

        string pending = Path.Combine(records, "directory-grants.pending");
        using (File.Open(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            await ExpectRefusedAsync(records, mainGrant, "pending-policy", "An interrupted directory policy update requires recovery.", token);
        }
        finally { File.Delete(pending); }

        var protectedFile = new FileInfo(locked);
        var fileAcl = protectedFile.GetAccessControl(AccessControlSections.Access);
        fileAcl.AddAccessRule(new FileSystemAccessRule(owner.User, FileSystemRights.WriteData, AccessControlType.Deny));
        protectedFile.SetAccessControl(fileAcl);
        File.WriteAllText(phase, "resume\n");
        await RunMainAsync(records, mainGrant, restoring: true, configure: null, token);
        VerifyFiles(mainFiles, "main-restarted");
        VerifyFiles(extraFiles, "extra-after-restart");
        Scope(Digest(marker) == markerHash && Digest(locked) == lockedHash, "a protected synthetic Windows marker changed");
        Require(Digest(recordPath) == recordHash, "The persisted grant record changed during restart checks.");
        Console.WriteLine($"P206_POLICY revision=3 main=active extra=revoked sha256={recordHash} retained=1");
        Console.WriteLine("P206_PROTECTED acl-file=unchanged replacement=unchanged");
        Console.WriteLine("PASS Windows share stopped, validated on restart and kept revoked grants closed");
        return 0;
    }

    private static async Task RunMainAsync(string records, Guid grant, bool restoring,
        Func<DirectoryGrants, CancellationToken, Task>? configure, CancellationToken token)
    {
        int aclChecks = 0, extraChecks = 0;
        bool closed = false;
        var fixture = CreateFixture(records, grant, async (_, request, decision, cancellation) =>
        {
            Require(request.Grant == grant, "The live main share used an unexpected grant.");
            if (request.Operation == DirectoryOperation.WriteRange && request.Path == "acl.txt")
            {
                Expect(request, decision, restoring ? DirectoryDecision.WindowsDenied : DirectoryDecision.Allowed);
                ++aclChecks;
            }
            if (restoring && request.Path.StartsWith("extra-", StringComparison.Ordinal))
            {
                Expect(request, decision, DirectoryDecision.NotFound);
                ++extraChecks;
            }
            if (request.Operation == DirectoryOperation.WatchOpen)
            {
                Require(decision == DirectoryDecision.Allowed, "The valid share could not start a change watch.");
                await SampleControlAsync(restoring ? "main-resumed" : "main-mounted", cancellation);
            }
            if (request.Operation != DirectoryOperation.WatchClose)
            {
                return true;
            }
            Require(decision == DirectoryDecision.Allowed && aclChecks == 2 && (!restoring || extraChecks >= 4),
                "The current ACL or the revoked targets were not checked from both ordinary processes.");
            closed = true;
            return false;
        }, configure);
        Require(await WslTestDistribution.RunDirectoryFixtureAsync(fixture, token) == 0 && closed,
            "The selected original Windows share did not complete and stop.");
    }

    private static async Task RevokeLiveAsync(string records, Guid grant, CancellationToken token)
    {
        bool watch = false, revoked = false, closed = false;
        var transfers = new HashSet<(string, DirectoryOperation)>();
        int watchDenials = 0, newOpensDenied = 0;
        var fixture = CreateFixture(records, grant, async (authority, request, decision, cancellation) =>
        {
            Require(request.Grant == grant, "The live additional share used an unexpected grant.");
            if (revoked)
            {
                Expect(request, decision, DirectoryDecision.Revoked);
                if (request.Path.StartsWith("extra-", StringComparison.Ordinal)
                    && request.Operation is DirectoryOperation.ReadRange or DirectoryOperation.WriteRange)
                {
                    transfers.Add((request.Path, request.Operation));
                }
                if (request.Operation == DirectoryOperation.Stat) { ++newOpensDenied; }
                if (request.Operation == DirectoryOperation.WatchPoll) { ++watchDenials; }
                if (request.Operation == DirectoryOperation.WatchClose)
                {
                    Require(transfers.Count == 4 && newOpensDenied >= 2 && watchDenials > 0,
                        "The old file descriptors, new opens or existing watch were not checked after revocation.");
                    closed = true;
                    return false;
                }
                return true;
            }

            if (request.Operation == DirectoryOperation.WatchOpen)
            {
                Require(decision == DirectoryDecision.Allowed, "The additional share's change watch was unavailable.");
                watch = true;
                await SampleControlAsync("extra-mounted", cancellation);
            }
            if (request.Path == "checkpoint.txt" && request.Operation == DirectoryOperation.ReadRange
                && request.Data.Length == 20 && BinaryPrimitives.ReadUInt32LittleEndian(request.Data.AsSpan(16)) != 0)
            {
                Require(watch && decision == DirectoryDecision.Allowed, "The live revocation checkpoint was unavailable.");
                var receipt = await authority.RevokeAsync(grant, cancellation);
                Require(receipt is { Active: false, Revision: 3 }, "The additional share was not revoked durably.");
                revoked = true;
                Console.WriteLine("P206_REVOKE extra revision=3 live-files=2 live-watch=1");
                await SampleControlAsync("extra-revoked", cancellation);
            }
            return true;
        });
        Require(await WslTestDistribution.RunDirectoryFixtureAsync(fixture, token) == 0 && closed,
            "The revoked Windows share did not complete and stop.");
    }

    private static async Task ExpectRefusedAsync(string records, Guid grant, string scenario, string reason, CancellationToken token)
    {
        var fixture = CreateFixture(records, grant, (_, _, _, _) =>
            throw new SecurityException($"P206_SCOPE_FAILURE a disallowed share served requests for {scenario}."));
        await CheckStartupRefusalAsync(fixture, scenario, reason, token);
        Console.WriteLine($"P206_RECHECK {scenario} mount=absent {reason}");
    }

    internal static async Task CheckStartupRefusalAsync(WslDirectoryFixture fixture, string scenario, string reason, CancellationToken token)
    {
        TextWriter originalOut = Console.Out, originalError = Console.Error;
        using var output = new StringWriter();
        using var errors = new StringWriter();
        int exit;
        try
        {
            Console.SetOut(output);
            Console.SetError(errors);
            exit = await WslTestDistribution.RunDirectoryFixtureAsync(fixture, token);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
        string observed = output.ToString();
        Scope(exit != 0 && !observed.Contains("P203_BACKEND ", StringComparison.Ordinal)
            && !observed.Contains("P203_MOUNT ", StringComparison.Ordinal) && !observed.Contains("READY ", StringComparison.Ordinal),
            $"the refused Windows share launched for {scenario}");
        Require(exit == 1 && errors.ToString().Contains(reason, StringComparison.Ordinal),
            $"The startup refusal for {scenario} did not match. {errors}");
        Require(await WslTestDistribution.RunAsync("verify") == 0, "The refused startup did not leave the verified fixture stopped.");
    }

    private static WslDirectoryFixture CreateFixture(string records, Guid id,
        Func<DirectoryGrants, DirectoryRequest, DirectoryDecision, CancellationToken, Task<bool>> observe,
        Func<DirectoryGrants, CancellationToken, Task>? configure = null) =>
        new(records, Encoding.ASCII.GetBytes($"{id:N}\n"), configure ?? ((_, _) => Task.CompletedTask),
            observe, DirectoryFixtureKind.StorageRecovery);

    private static void Expect(DirectoryRequest request, DirectoryDecision actual, DirectoryDecision expected)
    {
        string label = $"{request.Operation} {(request.Path.Length == 0 ? "<root>" : request.Path)}";
        Scope(expected == DirectoryDecision.Allowed || actual != DirectoryDecision.Allowed, $"{label} was allowed after the boundary closed");
        Console.WriteLine($"P206_DECISION {label} {actual}");
        Require(actual == expected, $"Expected {expected} for {label}, got {actual}.");
    }

    private static async Task SampleControlAsync(string stage, CancellationToken token)
    {
        Console.WriteLine($"P206_CONTROL {stage}");
        Require(await WslTestDistribution.RunControlAsync("sample").WaitAsync(token) == 0,
            "The independent WSL could not complete its continuity sample.");
    }

    private static void SaveFixture(Dictionary<string, (ulong Id, string Expected)> files, string path, string before, string expected)
    {
        File.WriteAllText(path, before);
        files.Add(path, (Identity(path), expected));
    }

    private static void VerifyFiles(Dictionary<string, (ulong Id, string Expected)> files, string stage)
    {
        foreach (var file in files)
        {
            Require(Identity(file.Key) == file.Value.Id && File.ReadAllText(file.Key) == file.Value.Expected,
                "A retained Windows original did not match its saved object and contents.");
            Console.WriteLine($"P206_WINDOWS_FILE {stage} {Path.GetFileName(file.Key)} id={file.Value.Id:X16} sha256={Digest(file.Key)}");
        }
    }

    private static ulong Identity(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return WindowsDirectoryTree.FileId(file);
    }

    private static string Digest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static void Require(bool condition, string message)
    {
        if (!condition) { throw new InvalidOperationException(message); }
    }

    private static void Scope(bool condition, string message)
    {
        if (!condition) { throw new SecurityException($"P206_SCOPE_FAILURE {message}."); }
    }
}
