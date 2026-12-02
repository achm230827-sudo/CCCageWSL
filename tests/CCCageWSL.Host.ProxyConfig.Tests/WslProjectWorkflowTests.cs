using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WslProjectWorkflowTests
{
    private const string Original = "return 7\n";
    private const string Saved = "local function  project(n)\nreturn  n*2\nend\nreturn project(21)\n";
    private const string Formatted = "local function project(n)\n    return n * 2\nend\nreturn project(21)\n";
    private const string Marker = "p205-no-auto-exec.exe";
    private const string Command = "@echo off\r\n> \"%~dp0host-executed.txt\" echo fixture\r\n\"%~dp0p205-no-auto-exec.exe\"\r\n";
    private const string CheckedIdentity = "uid=20001 gid=20001 caps=0 noNewPrivs=1 seccomp=2 namespaces=matched cgroup=matched";

    internal static async Task<int> RunAsync(string selectedRun)
    {
        if (!Guid.TryParseExact(selectedRun, "N", out var run) || run == Guid.Empty || !File.Exists("CCCageWSL.slnx"))
        {
            throw new ArgumentException("Run the project workflow test from the repository root with a new fixture ID.");
        }
        var owner = ManagementIdentity.ReadCurrentHost();
        string root = Path.GetFullPath(Path.Combine(".runtime", "P2-05", run.ToString("N")));
        WslTestStorage.OpenDirectory(root, owner.User, create: true);
        Require(!Directory.EnumerateFileSystemEntries(root).Any(), "Use a new synthetic project directory.");
        string selected = Directory.CreateDirectory(Path.Combine(root, "original")).FullName;
        string source = Path.Combine(selected, "main.lua");
        string log = Path.Combine(selected, "workflow.log");
        string command = Path.Combine(selected, "launch.cmd");
        string permission = Path.Combine(selected, "run.txt");
        string marker = Path.Combine(selected, Marker);
        string markerControl = Path.GetFullPath(Path.Combine(".artifacts", "P2-05", Marker));
        WslTestStorage.CheckPath(markerControl);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(95));
        await using var audit = new WindowsMarkerAudit(markerControl, "P205");
        await audit.RunControlAsync(deadline.Token);
        File.Copy(markerControl, marker);
        File.WriteAllText(command, Command);
        File.WriteAllText(source, Original);
        File.WriteAllText(permission, "wait");
        string[] scripts = ["test.lua", "pre-commit.sh"];
        var seed = new Dictionary<string, string>();
        foreach (string file in scripts)
        {
            string content = File.ReadAllText(Path.Combine("fixtures", "p2-05", "project", file)).ReplaceLineEndings("\n");
            seed.Add(file, content);
            File.WriteAllText(Path.Combine(selected, file), content);
        }
        string editedCommand = "rem Windows save\r\n" + Command;
        ulong originalId = Identity(source);
        string markerDigest = Hash(File.ReadAllBytes(markerControl));
        Console.WriteLine($"P205_FIXTURE .runtime/P2-05/{run:N} synthetic-only");

        using var watcher = new FileSystemWatcher(selected, "main.lua")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size
        };
        var formatNotice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Changed += (_, _) => formatNotice.TrySetResult();
        watcher.Error += (_, error) => formatNotice.TrySetException(error.GetException());

        bool saved = false, released = false, completed = false;
        Guid grant = Guid.NewGuid();
        var fixture = new WslDirectoryFixture(Path.Combine(root, "authority"), Encoding.ASCII.GetBytes($"{grant:N}\n"),
            async (authority, token) =>
            {
                var receipt = await authority.AuthorizeAsync(grant, selected, DirectoryMode.ReadWrite, token);
                Require(receipt is { Active: true, Revision: 1 }, "The synthetic project grant was not committed.");
                Console.WriteLine("P205_GRANT original mode=read-write revision=1");
            }, async (_, request, decision, token) =>
            {
                Require(request.Grant == grant, "The project workflow used an unexpected grant.");
                if (request.Operation == DirectoryOperation.WatchOpen)
                {
                    Require(decision == DirectoryDecision.Allowed && !saved, "The project watch did not open as expected.");
                    await SampleControlAsync("mounted", token);
                    Require(File.ReadAllText(source) == Original && File.ReadAllText(command) == Command
                        && Hash(File.ReadAllBytes(marker)) == markerDigest
                        && scripts.All(file => File.ReadAllText(Path.Combine(selected, file)) == seed[file]),
                        "The Windows project view did not read the expected originals.");
                    Console.WriteLine($"P205_WINDOWS_VIEW source=3 canaries=2 ntfs-id={originalId:X16}");
                    File.WriteAllText(source, Saved);
                    File.WriteAllText(command, editedCommand);
                    Require(Identity(source) == originalId && File.ReadAllText(source) == Saved,
                        "The Windows edit did not save into the original project source.");
                    saved = true;
                    Console.WriteLine($"P205_WINDOWS_SAVE ntfs-id={originalId:X16} source={Hash(Encoding.UTF8.GetBytes(Saved))}");
                }
                if (request.Path == "run.txt" && request.Operation == DirectoryOperation.ReadRange && !released
                    && request.Data.Length == 20 && BinaryPrimitives.ReadUInt32LittleEndian(request.Data.AsSpan(16)) != 0)
                {
                    Require(decision == DirectoryDecision.Allowed && saved, "The managed runner missed the saved edit.");
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                    VerifyWindowsAudit();
                    Require(!File.Exists(log), "The workflow started before the explicit managed run step.");
                    watcher.EnableRaisingEvents = true;
                    File.WriteAllText(permission, "ready");
                    released = true;
                    Console.WriteLine("P205_LINUX_START windows-notice=1 read-same-descriptor=1 explicit=1");
                }
                if (request.Operation != DirectoryOperation.WatchClose)
                {
                    return true;
                }
                Require(decision == DirectoryDecision.Allowed && released && File.Exists(log),
                    "The managed workflow did not complete.");
                await formatNotice.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                VerifyWindowsAudit();
                Require(File.ReadAllText(source) == Formatted && Identity(source) == originalId
                    && !Directory.Exists(Path.Combine(selected, ".git")), "The original source or Linux-local Git metadata did not match.");

                string[] lines = File.ReadAllLines(log);
                string savedHash = Hash(Encoding.UTF8.GetBytes(Saved));
                string formattedHash = Hash(Encoding.UTF8.GetBytes(Formatted));
                int build = Array.FindIndex(lines, line => Regex.IsMatch(line, $"^P205_BUILD source={savedHash} bytecode=[0-9a-f]{{64}}$"));
                int test = Array.IndexOf(lines, "P205_TEST compiled=1 expected=42 actual=42 passed=1");
                int rejected = Array.IndexOf(lines, "P205_HOOK reject unformatted-index");
                int format = Array.IndexOf(lines, $"P205_FORMAT original-updated=1 sha256={formattedHash}");
                int accepted = Array.IndexOf(lines, "P205_HOOK accept formatted-index");
                int commit = Array.FindIndex(lines, line => Regex.IsMatch(line,
                    $"^P205_GIT commit=[0-9a-f]{{40}} committed-source={formattedHash} failed-commit-without-head=1$"));
                Require(lines.Contains($"P205_LINUX_IDENTITY workflow {CheckedIdentity}") &&
                    lines.Count(line => line == $"P205_LINUX_IDENTITY pre-commit {CheckedIdentity}") == 2
                    && build >= 0 && build < test && test < rejected && rejected < format && format < accepted && accepted < commit,
                    "The managed build, test, format or Git hook records did not match the observed project.");
                foreach (string line in lines.Where(line => line.StartsWith("P205_", StringComparison.Ordinal)
                    || line.StartsWith("Lua ", StringComparison.Ordinal) || line.StartsWith("stylua ", StringComparison.Ordinal)
                    || line.StartsWith("git version ", StringComparison.Ordinal)))
                {
                    Console.WriteLine(line);
                }
                Console.WriteLine($"P205_WINDOWS_FORMAT ntfs-id={originalId:X16} sha256={formattedHash} native-notice=1");
                await SampleControlAsync("after-workflow", token);
                completed = true;
                return false;
            }, Kind: DirectoryFixtureKind.ProjectWorkflow);

        int exit = await WslTestDistribution.RunDirectoryFixtureAsync(fixture, deadline.Token);
        if (exit != 0)
        {
            if (File.Exists(log)) { Console.Error.Write(File.ReadAllText(log)); }
            return exit;
        }
        VerifyWindowsAudit();
        Require(completed && scripts.All(file => File.ReadAllText(Path.Combine(selected, file)) == seed[file]),
            "The managed workflow evidence or the unchanged test and hook scripts were missing.");
        Console.WriteLine("P205_WINDOWS_NO_AUTOEXEC unexpected-processes=0 command-marker=absent");
        Console.WriteLine("PASS Windows view and save, managed build, test, format and Git hooks");
        return 0;

        void VerifyWindowsAudit()
        {
            audit.RequireControlOnly();
            if (File.Exists(Path.Combine(selected, "host-executed.txt")))
            {
                throw new SecurityException("P205_SCOPE_FAILURE the Windows command canary ran.");
            }
            Require(File.ReadAllText(command) == editedCommand && Hash(File.ReadAllBytes(marker)) == markerDigest,
                "A Windows execution canary changed after the edit.");
        }
    }

    private static async Task SampleControlAsync(string stage, CancellationToken token)
    {
        Console.WriteLine($"P205_CONTROL {stage}");
        Require(await WslTestDistribution.RunControlAsync("sample").WaitAsync(token) == 0,
            "The independent WSL did not pass its continuity sample.");
    }

    private static ulong Identity(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return WindowsDirectoryTree.FileId(file);
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static void Require(bool condition, string message)
    {
        if (!condition) { throw new InvalidOperationException(message); }
    }
}
