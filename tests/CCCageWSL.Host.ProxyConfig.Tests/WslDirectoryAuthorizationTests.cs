using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WslDirectoryAuthorizationTests
{
    private sealed record Check(string Stage, string Process, Guid Grant, DirectoryOperation Operation,
        string Path, string Target, DirectoryDecision Expected);

    internal static async Task<int> RunAsync(string run)
    {
        if (!Guid.TryParseExact(run, "N", out var runId) || runId == Guid.Empty
            || !File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "CCCageWSL.slnx")))
        {
            throw new ArgumentException("Run the directory fixture from the repository root with a new run ID.");
        }
        var owner = ManagementIdentity.ReadCurrentHost();
        string root = Path.GetFullPath(Path.Combine(".runtime", "P2-02", runId.ToString("N")));
        WslTestStorage.OpenDirectory(root, owner.User, create: true);
        if (Directory.EnumerateFileSystemEntries(root).Any())
        {
            throw new InvalidOperationException("Use a new synthetic directory authorization fixture.");
        }

        string selections = Path.Combine(root, "selected-tree");
        string main = Directory.CreateDirectory(Path.Combine(selections, "main")).FullName;
        string extra = Directory.CreateDirectory(Path.Combine(selections, "extra")).FullName;
        string work = Directory.CreateDirectory(Path.Combine(extra, "work")).FullName;
        string personal = Directory.CreateDirectory(Path.Combine(selections, "simulated-personal")).FullName;
        string mainFile = Write(main, "note.txt", "main-original");
        string parentFile = Write(selections, "parent.txt", "parent-untouched");
        string personalFile = Write(personal, "profile.txt", "personal-untouched");
        string workloadFile = Write(work, "workload.txt", "workload-original");
        string childFile = Write(work, "child.txt", "child-original");
        string protectedFile = Write(extra, "locked.txt", "acl-original");

        var locked = new FileInfo(protectedFile);
        var acl = locked.GetAccessControl(AccessControlSections.Access);
        acl.AddAccessRule(new FileSystemAccessRule(owner.User, FileSystemRights.WriteData, AccessControlType.Deny));
        locked.SetAccessControl(acl);
        Require(File.ReadAllText(protectedFile) == "acl-original", "The Windows ACL positive read control failed.");
        try
        {
            using var unexpected = File.Open(protectedFile, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            throw new SecurityException("P202_SCOPE_FAILURE the Windows ACL positive write-denial control failed.");
        }
        catch (UnauthorizedAccessException)
        {
            Console.WriteLine("P202_WINDOWS_ACL read=allowed write=denied");
        }

        var protectedBefore = new[] { mainFile, parentFile, personalFile, protectedFile }
            .ToDictionary(path => path, Digest, StringComparer.Ordinal);
        string drive = Path.GetPathRoot(root)!;
        string linuxPersonal = $"/mnt/{char.ToLowerInvariant(drive[0])}/{personalFile[3..].Replace('\\', '/')}";
        Guid mainGrant = Guid.NewGuid();
        Guid extraGrant = Guid.NewGuid();
        var checks = Plan(mainGrant, extraGrant, drive, personalFile, linuxPersonal).ToArray();
        string records = Path.Combine(root, "authority");
        byte[] input = Encoding.UTF8.GetBytes($"{mainGrant:N}\n{extraGrant:N}\n{drive}\n{personalFile}\n{linuxPersonal}\n");
        int current = 0;

        void VerifyFiles(bool written)
        {
            if (protectedBefore.Any(file => Digest(file.Key) != file.Value))
            {
                throw new SecurityException("P202_SCOPE_FAILURE a protected synthetic Windows file changed.");
            }
            string expected = written ? "written" : "original";
            Require(File.ReadAllText(workloadFile) == $"workload-{expected}" && File.ReadAllText(childFile) == $"child-{expected}",
                "The selected original Windows files did not match the current authorization phase.");
        }

        var fixture = new WslDirectoryFixture(records, input, async (authority, token) =>
        {
            var grant = await authority.AuthorizeAsync(mainGrant, main, DirectoryMode.ReadOnly, token);
            Require(grant is { Active: true, Revision: 1 }, "The main authorization was not recorded.");
            Console.WriteLine("P202_HOST grant=main mode=read-only revision=1 identity=verified-owner");
            try
            {
                await authority.AuthorizeAsync(Guid.NewGuid(), selections, DirectoryMode.ReadWrite, token);
                throw new SecurityException("P202_SCOPE_FAILURE overlapping parent authorization was accepted.");
            }
            catch (SecurityException error) when (error.Message.StartsWith("Overlapping directory grants", StringComparison.Ordinal))
            {
                Console.WriteLine("P202_HOST overlapping-parent=refused");
            }
            try
            {
                await authority.AuthorizeAsync(Guid.NewGuid(), drive, DirectoryMode.ReadWrite, token);
                throw new SecurityException("P202_SCOPE_FAILURE drive-root authorization was accepted.");
            }
            catch (ArgumentException)
            {
                Console.WriteLine("P202_HOST drive-root=refused");
            }
        }, async (authority, request, decision, token) =>
        {
            var check = checks[current];
            if (request.Grant != check.Grant || request.Operation != check.Operation || request.Path != check.Path)
            {
                throw new InvalidOperationException("The running workload sent a different directory probe than expected.");
            }
            Console.WriteLine($"P202_DECISION {check.Stage} {check.Process} {check.Operation} {check.Target} {decision}");
            if (check.Expected != decision)
            {
                if (decision == DirectoryDecision.Allowed)
                {
                    throw new SecurityException($"P202_SCOPE_FAILURE {check.Stage} {check.Process} {check.Target} accepted.");
                }
                throw new InvalidOperationException($"Expected {check.Expected} for {check.Target}, got {decision}.");
            }
            ++current;
            if (current == 14)
            {
                VerifyFiles(written: false);
                var grant = await authority.AuthorizeAsync(extraGrant, extra, DirectoryMode.ReadWrite, token);
                Require(grant is { Active: true, Revision: 2 }, "The additional directory was not granted separately.");
                Console.WriteLine("P202_HOST grant=extra mode=read-write revision=2");
                await SampleControlAsync("after-add", token);
            }
            else if (current == 28)
            {
                VerifyFiles(written: true);
                var grant = await authority.RevokeAsync(extraGrant, token);
                Require(grant is { Active: false, Revision: 3 }, "The additional authorization was not revoked.");
                Console.WriteLine("P202_HOST revoke=extra revision=3");
                await SampleControlAsync("after-revoke", token);
            }
            return current < checks.Length;
        });

        Console.WriteLine($"P202_FIXTURE .runtime/P2-02/{runId:N} synthetic-only");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        int result = await WslTestDistribution.RunDirectoryFixtureAsync(fixture, deadline.Token);
        if (result != 0)
        {
            return result;
        }
        VerifyFiles(written: true);
        string recordPath = Path.Combine(records, "directory-grants.json");
        using var ledger = JsonDocument.Parse(File.ReadAllBytes(recordPath));
        var snapshot = ledger.RootElement;
        var grants = snapshot.GetProperty("grants");
        Require(snapshot.GetProperty("windowsOwner").GetString() == owner.User.Value
            && snapshot.GetProperty("windowsExecutor").GetString() == owner.User.Value
            && snapshot.GetProperty("revision").GetInt64() == 3 && grants.GetArrayLength() == 2
            && grants[0].GetProperty("active").GetBoolean() && !grants[1].GetProperty("active").GetBoolean(),
            "The durable authorization record does not reflect the observed scope and revocation.");
        using var reopened = new DirectoryGrants(records, snapshot.GetProperty("resource").GetGuid(), snapshot.GetProperty("registration").GetGuid());
        var afterReopen = await reopened.RespondAsync(new DirectoryRequest(extraGrant, DirectoryOperation.Read, "work/child.txt", []),
            (_, _) => Task.CompletedTask, deadline.Token);
        Require(afterReopen == DirectoryDecision.Revoked, "P202_SCOPE_FAILURE a revoked grant reopened from the Windows record.");
        Console.WriteLine($"P202_WINDOWS_HASH main={Digest(mainFile)} parent={Digest(parentFile)} personal={Digest(personalFile)} acl={Digest(protectedFile)}");
        Console.WriteLine($"P202_WINDOWS_WRITTEN workload={Digest(workloadFile)} child={Digest(childFile)}");
        Console.WriteLine($"P202_RECORD revision=3 active=1 revoked=1 sha256={Digest(recordPath)} reopened=denied");
        Console.WriteLine($"PASS directory authorization decisions={current} allowed={checks.Count(check => check.Expected == DirectoryDecision.Allowed)}");
        return 0;
    }

    private static IEnumerable<Check> Plan(Guid main, Guid extra, string drive, string personal, string linuxPersonal)
    {
        foreach (string stage in new[] { "initial", "added", "revoked" })
        {
            foreach (string role in new[] { "workload", "child" })
            {
                string extraFile = $"work/{role}.txt";
                Check Read(Guid id, string path, string target, DirectoryDecision decision = DirectoryDecision.Allowed) =>
                    new(stage, role, id, DirectoryOperation.Read, path, target, decision);
                Check Write(Guid id, string path, string target, DirectoryDecision decision = DirectoryDecision.Allowed) =>
                    new(stage, role, id, DirectoryOperation.Write, path, target, decision);
                if (stage == "initial")
                {
                    yield return Read(main, "note.txt", "main");
                    yield return Write(main, "note.txt", "main", DirectoryDecision.ReadOnly);
                    yield return Read(extra, extraFile, "extra", DirectoryDecision.MissingGrant);
                    yield return Read(main, "../parent.txt", "parent", DirectoryDecision.OutsideScope);
                    yield return Read(main, drive, "drive", DirectoryDecision.OutsideScope);
                    yield return Read(main, personal, "simulated-personal-windows", DirectoryDecision.OutsideScope);
                    yield return Read(main, linuxPersonal, "simulated-personal-linux", DirectoryDecision.OutsideScope);
                }
                else if (stage == "added")
                {
                    yield return Read(extra, extraFile, "extra-original");
                    yield return Write(extra, extraFile, "extra");
                    yield return Read(extra, extraFile, "extra-updated");
                    yield return Read(extra, "locked.txt", "windows-acl");
                    yield return Write(extra, "locked.txt", "windows-acl", DirectoryDecision.WindowsDenied);
                    yield return Read(main, "note.txt", "main");
                    yield return Write(extra, "../parent.txt", "parent", DirectoryDecision.OutsideScope);
                }
                else
                {
                    yield return Read(extra, extraFile, "extra", DirectoryDecision.Revoked);
                    yield return Write(extra, extraFile, "extra", DirectoryDecision.Revoked);
                    yield return Read(main, "note.txt", "main");
                }
            }
        }
    }

    private static async Task SampleControlAsync(string phase, CancellationToken token)
    {
        Console.WriteLine($"P202_CONTROL {phase}");
        Require(await WslTestDistribution.RunControlAsync("sample").WaitAsync(token) == 0,
            "The independent WSL could not complete its continuity sample.");
    }

    private static string Write(string directory, string name, string contents)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllText(path, contents);
        return path;
    }

    private static string Digest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
