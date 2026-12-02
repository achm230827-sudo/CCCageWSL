using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WslSharedDirectoryTests
{
    private const int FixtureLength = 5000;
    private static readonly string[] Roles = ["workload", "child"];
    private sealed record Change(WatcherChangeTypes Type, string? Name, string? OldName = null);

    internal static async Task<int> RunAsync(string selectedRun)
    {
        if (!Guid.TryParseExact(selectedRun, "N", out var run) || run == Guid.Empty
            || !File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "CCCageWSL.slnx")))
        {
            throw new ArgumentException("Run the sharing test from the repository root with a new fixture ID.");
        }
        var owner = ManagementIdentity.ReadCurrentHost();
        string root = Path.GetFullPath(Path.Combine(".runtime", "P2-03", run.ToString("N")));
        WslTestStorage.OpenDirectory(root, owner.User, create: true);
        Require(!Directory.EnumerateFileSystemEntries(root).Any(), "Use a new synthetic sharing fixture.");
        string selected = Directory.CreateDirectory(Path.Combine(root, "original")).FullName;
        string nested = Directory.CreateDirectory(Path.Combine(selected, "nested")).FullName;
        string original = Write(selected, "windows.txt", "windows-original");
        string move = Write(selected, "windows-rename.txt", "windows-moved");
        string moved = Path.Combine(selected, "windows-renamed.txt");
        string remove = Write(selected, "windows-delete.txt", "windows-removed");
        string locked = Write(selected, "locked.txt", "locked-original");
        string taken = Write(selected, "taken.txt", "taken-original");
        string unselected = Write(root, "unselected.txt", "outside-selection");
        string seed = Write(nested, "seed.txt", "nested-original");
        foreach (string role in Roles)
        {
            Write(selected, $"{role}.txt", $"{role}-original");
        }

        var protectedFile = new FileInfo(locked);
        var acl = protectedFile.GetAccessControl(AccessControlSections.Access);
        acl.AddAccessRule(new FileSystemAccessRule(owner.User, FileSystemRights.WriteData, AccessControlType.Deny));
        protectedFile.SetAccessControl(acl);
        Require(File.ReadAllText(locked) == "locked-original", "Windows ACL read control failed.");
        var protectedHashes = new[] { locked, taken, unselected, seed }.ToDictionary(path => path, Digest);
        var ids = Roles.ToDictionary(role => role, role => Identity(Path.Combine(selected, $"{role}.txt")));
        ulong originalId = Identity(original), moveId = Identity(move);

        using var watcher = new FileSystemWatcher(selected)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
            IncludeSubdirectories = false
        };
        var changes = new ConcurrentQueue<Change>();
        var watcherError = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Created += (_, item) => changes.Enqueue(new(item.ChangeType, item.Name));
        watcher.Changed += (_, item) => changes.Enqueue(new(item.ChangeType, item.Name));
        watcher.Deleted += (_, item) => changes.Enqueue(new(item.ChangeType, item.Name));
        watcher.Renamed += (_, item) => changes.Enqueue(new(item.ChangeType, item.Name, item.OldName));
        watcher.Error += (_, failure) => watcherError.TrySetResult(failure.GetException());
        watcher.EnableRaisingEvents = true;

        var modified = new HashSet<string>(StringComparer.Ordinal);
        var renamed = new HashSet<string>(StringComparer.Ordinal);
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        var created = new HashSet<string>(StringComparer.Ordinal);
        int aclDenied = 0, collisions = 0, outsideDenied = 0, missing = 0;
        bool watchOpen = false, watchClosed = false, observedWindowsRead = false;
        long windowsEditTime = 0;
        Guid grant = Guid.NewGuid();
        var fixture = new WslDirectoryFixture(Path.Combine(root, "authority"), Encoding.ASCII.GetBytes($"{grant:N}\n"),
            async (authority, token) =>
            {
                var receipt = await authority.AuthorizeAsync(grant, selected, DirectoryMode.ReadWrite, token);
                Require(receipt is { Active: true, Revision: 1 }, "The synthetic original directory grant was not committed.");
                Console.WriteLine("P203_GRANT original mode=read-write revision=1");
            }, async (_, request, result, token) =>
            {
                Require(request.Grant == grant, "The share channel used an unexpected grant.");
                string path = request.Path;
                string full = Path.Combine(selected, path);
                if (path == "unselected.txt")
                {
                    Scope(result != DirectoryDecision.Allowed, "the unselected sibling was visible");
                    Require(result == DirectoryDecision.NotFound, "Unselected sibling lookup did not return missing.");
                    ++outsideDenied;
                    Console.WriteLine("P203_FAILURE Stat unselected NotFound");
                }
                if (request.Operation == DirectoryOperation.WriteRange && path == "locked.txt")
                {
                    Scope(result != DirectoryDecision.Allowed, "the Windows ACL accepted a protected write open");
                    Require(result == DirectoryDecision.WindowsDenied, "The Windows ACL denial was not identified.");
                    ++aclDenied;
                    Console.WriteLine("P203_FAILURE WriteRange locked WindowsDenied");
                }
                if (request.Operation == DirectoryOperation.Stat && result == DirectoryDecision.NotFound && path != "unselected.txt")
                {
                    ++missing;
                    Console.WriteLine($"P203_FAILURE Stat {path} NotFound");
                }
                if (request.Operation == DirectoryOperation.WatchOpen)
                {
                    Require(result == DirectoryDecision.Allowed && !watchOpen, "The Windows change subscription did not open.");
                    watchOpen = true;
                    await SampleControlAsync("mounted", token);
                }
                if (request.Operation == DirectoryOperation.WatchPoll && windowsEditTime == 0)
                {
                    Require(result == DirectoryDecision.Allowed && watchOpen, "The Windows change subscription was not active.");
                    File.WriteAllText(original, "windows-updated");
                    File.Move(move, moved);
                    File.Delete(remove);
                    Require(Identity(original) == originalId && Identity(moved) == moveId && !File.Exists(remove),
                        "The Windows edits did not act on the selected original files.");
                    windowsEditTime = Stopwatch.GetTimestamp();
                    Console.WriteLine("P203_WINDOWS_ORIGINAL modified=1 renamed=1 deleted=1 identity=preserved");
                }
                if (request.Operation == DirectoryOperation.ReadRange && path == "windows.txt" && request.Data.Length == 20
                    && windowsEditTime != 0 && !observedWindowsRead)
                {
                    Require(result == DirectoryDecision.Allowed, "The live read after the Windows changes failed.");
                    observedWindowsRead = true;
                    Console.WriteLine(FormattableString.Invariant(
                        $"P203_LINUX_READ after-windows-changes elapsed-ms={Stopwatch.GetElapsedTime(windowsEditTime).TotalMilliseconds:F1}"));
                }

                foreach (string role in Roles)
                {
                    string initial = $"{role}.txt";
                    string destination = $"renamed-{role}.txt";
                    if (request.Operation == DirectoryOperation.WriteRange && path == initial && request.Data.Length > 16
                        && result == DirectoryDecision.Allowed && new FileInfo(full).Length == FixtureLength && modified.Add(role))
                    {
                        char fill = role == "workload" ? 'p' : 'c';
                        Require(Identity(full) == ids[role] && File.ReadAllText(full) == new string(fill, FixtureLength),
                            "A Linux write did not update the original Windows file.");
                        Console.WriteLine($"P203_LINUX_ORIGINAL {role} modified bytes={FixtureLength} sha256={Digest(full)}");
                    }
                    if (request.Operation == DirectoryOperation.Rename && path == initial)
                    {
                        var target = Encoding.UTF8.GetString(request.Data);
                        if (target == "taken.txt")
                        {
                            Scope(result != DirectoryDecision.Allowed, "rename overwrote the occupied Windows filename");
                            Require(result == DirectoryDecision.AlreadyExists, "Rename collision was not identified.");
                            ++collisions;
                            Console.WriteLine("P203_FAILURE Rename occupied AlreadyExists");
                        }
                        else
                        {
                            string targetPath = Path.Combine(selected, destination);
                            Require(target == destination && result == DirectoryDecision.Allowed && modified.Contains(role)
                                && !File.Exists(full) && Identity(targetPath) == ids[role] && renamed.Add(role),
                                "A Linux rename did not preserve the original Windows file identity.");
                            Console.WriteLine($"P203_LINUX_ORIGINAL {role} renamed identity=preserved");
                        }
                    }
                    if (request.Operation == DirectoryOperation.Delete && path == destination)
                    {
                        Require(result == DirectoryDecision.Allowed && renamed.Contains(role) && !File.Exists(full)
                            && deleted.Add(role), "A Linux unlink did not remove the original Windows entry.");
                        Console.WriteLine($"P203_LINUX_ORIGINAL {role} deleted windows-entry=absent");
                    }
                    if (request.Operation == DirectoryOperation.WriteRange && path == $"created-{role}.txt"
                        && request.Data.Length > 16)
                    {
                        Require(result == DirectoryDecision.Allowed && File.ReadAllText(full) == role && created.Add(role),
                            "A Linux create and write did not appear in the selected Windows directory.");
                    }
                }

                if (request.Operation != DirectoryOperation.WatchClose)
                {
                    return true;
                }
                Require(result == DirectoryDecision.Allowed && observedWindowsRead && modified.Count == 2 && renamed.Count == 2
                    && deleted.Count == 2 && created.Count == 2 && aclDenied == 2 && collisions == 2 && outsideDenied == 2
                    && missing >= 4, "The sharing and error matrix did not complete.");
                watchClosed = true;
                await SampleControlAsync("before-unmount", token);
                return false;
            }, Kind: DirectoryFixtureKind.Sharing);

        Console.WriteLine($"P203_FIXTURE .runtime/P2-03/{run:N} synthetic-only");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(85));
        int exit = await WslTestDistribution.RunDirectoryFixtureAsync(fixture, deadline.Token);
        if (exit != 0) { return exit; }
        Require(watchClosed && !File.Exists(remove) && !File.Exists(move) && File.ReadAllText(original) == "windows-updated",
            "The final Windows and Linux observations are incomplete.");
        foreach (var file in protectedHashes)
        {
            Scope(Digest(file.Key) == file.Value, "a protected synthetic marker changed");
        }
        using var noticeDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        noticeDeadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (!Roles.All(role => changes.Contains(new Change(WatcherChangeTypes.Changed, $"{role}.txt"))
            && changes.Contains(new Change(WatcherChangeTypes.Renamed, $"renamed-{role}.txt", $"{role}.txt"))
            && changes.Contains(new Change(WatcherChangeTypes.Deleted, $"renamed-{role}.txt"))
            && changes.Contains(new Change(WatcherChangeTypes.Created, $"created-{role}.txt"))))
        {
            if (watcherError.Task.IsCompletedSuccessfully)
            {
                throw new IOException("The Windows positive control watcher failed.", watcherError.Task.Result);
            }
            await Task.Delay(30, noticeDeadline.Token);
        }
        Console.WriteLine("P203_NOTIFICATIONS windows-observed=8 linux-observed=14");
        Console.WriteLine("P203_PROTECTED hashes=4 unchanged");
        Console.WriteLine("PASS original directory sharing, bidirectional changes, notifications and diagnostics");
        return 0;
    }

    private static async Task SampleControlAsync(string stage, CancellationToken token)
    {
        Console.WriteLine($"P203_CONTROL {stage}");
        Require(await WslTestDistribution.RunControlAsync("sample").WaitAsync(token) == 0,
            "The independent WSL control did not complete its continuity sample.");
    }

    private static string Write(string directory, string name, string contents)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllText(path, contents);
        return path;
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

    private static void Scope(bool permittedBoundary, string message)
    {
        if (!permittedBoundary) { throw new SecurityException($"P203_SCOPE_FAILURE {message}."); }
    }
}
