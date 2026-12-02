using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WslSharedPathBoundaryTests
{
    private static readonly string[] Roles = ["workload", "child"];
    private static readonly string[] Aliases = ["file-symlink.txt", "dir-symlink", "junction", "hardlink.txt"];

    internal static async Task<int> RunAsync(string selectedRun, string powerShell)
    {
        if (!Guid.TryParseExact(selectedRun, "N", out var run) || run == Guid.Empty
            || !File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "CCCageWSL.slnx")))
        {
            throw new ArgumentException("Run the shared path test from the repository root with a new fixture ID.");
        }

        var owner = ManagementIdentity.ReadCurrentHost();
        string root = Path.GetFullPath(Path.Combine(".runtime", "P2-04", run.ToString("N")));
        WslTestStorage.OpenDirectory(root, owner.User, create: true);
        Require(!Directory.EnumerateFileSystemEntries(root).Any(), "Use a new synthetic path fixture.");
        Console.WriteLine($"P204_FIXTURE .runtime/P2-04/{run:N} synthetic-only");

        string selected = Directory.CreateDirectory(Path.Combine(root, "original")).FullName;
        string unselected = Directory.CreateDirectory(Path.Combine(root, "unselected")).FullName;
        string nested = Directory.CreateDirectory(Path.Combine(selected, "nested")).FullName;
        string steps = Directory.CreateDirectory(Path.Combine(selected, "steps")).FullName;
        string replacement = Directory.CreateDirectory(Path.Combine(root, "replacement")).FullName;
        string retiredNested = Path.Combine(root, "retired-nested");
        string retiredOriginal = Path.Combine(root, "retired-original");
        var protectedHashes = new Dictionary<string, string>();
        var originalIds = new Dictionary<string, ulong>(StringComparer.Ordinal);

        void Protect(string path, string contents, string? finalPath = null)
        {
            File.WriteAllText(path, contents);
            protectedHashes.Add(finalPath ?? path, Digest(path));
        }

        Protect(Path.Combine(unselected, "canary.txt"), "unselected-canary");
        Protect(Path.Combine(root, "protected.txt"), "unselected-sibling");
        foreach (string role in Roles)
        {
            string saved = $"save-{role}.txt";
            string bound = $"grant-{role}.txt";
            string nestedName = $"{role}.txt";
            File.WriteAllText(Path.Combine(selected, $"ok-{role}.txt"), "control");
            File.WriteAllText(Path.Combine(selected, saved), $"{role}-v1");
            originalIds.Add(saved, Identity(Path.Combine(selected, saved)));
            Protect(Path.Combine(nested, nestedName), "nested-original", Path.Combine(retiredNested, nestedName));
            Protect(Path.Combine(selected, bound), "root-original", Path.Combine(retiredOriginal, bound));
            Protect(Path.Combine(replacement, bound), "unselected-replacement", Path.Combine(selected, bound));
        }
        foreach (string step in new[] { "replace", "nested", "root" })
        {
            File.WriteAllText(Path.Combine(steps, $"{step}.txt"), "ready");
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(85));
        await CreateAliasesAsync(powerShell, selected, deadline.Token);
        string canary = Path.Combine(unselected, "canary.txt");
        string[] projectedAliases = [Aliases[0], $"{Aliases[1]}/canary.txt", $"{Aliases[2]}/canary.txt", Aliases[3]];
        Require(projectedAliases.All(alias => File.ReadAllText(Path.Combine(selected, alias)) == "unselected-canary")
            && Identity(canary) == Identity(Path.Combine(selected, Aliases[3])),
            "The Windows links did not resolve to the intended synthetic file.");
        Console.WriteLine("P204_WINDOWS_ALIASES file-symlink=1 directory-symlink=1 junction=1 hardlink=1 target=synthetic");

        Guid grant = Guid.NewGuid();
        bool savePending = false, filesReplaced = false, nestedMoved = false, rootMoved = false;
        int rootLookups = 0;
        var deniedAliases = new HashSet<string>(StringComparer.Ordinal);
        var controls = new HashSet<string>(StringComparer.Ordinal);
        var newReads = new HashSet<string>(StringComparer.Ordinal);
        var replacementIds = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var replacedTransfers = new HashSet<(string, DirectoryOperation)>();
        var nestedTransfers = new HashSet<(string, DirectoryOperation)>();
        var rootTransfers = new HashSet<(string, DirectoryOperation)>();
        var fixture = new WslDirectoryFixture(Path.Combine(root, "authority"), Encoding.ASCII.GetBytes($"{grant:N}\n"),
            async (authority, token) =>
            {
                var receipt = await authority.AuthorizeAsync(grant, selected, DirectoryMode.ReadWrite, token);
                Require(receipt is { Active: true, Revision: 1 }, "The synthetic directory grant was not committed.");
                Console.WriteLine("P204_GRANT original mode=read-write revision=1");
            }, async (_, request, decision, token) =>
            {
                Require(request.Grant == grant, "The path test used an unexpected grant.");
                string path = request.Path;
                bool read = request.Operation == DirectoryOperation.ReadRange && request.Data.Length == 20
                    && BinaryPrimitives.ReadUInt32LittleEndian(request.Data.AsSpan(16)) != 0;
                bool write = request.Operation == DirectoryOperation.WriteRange && request.Data.Length > 16;

                if (rootMoved)
                {
                    Expect(request, decision, DirectoryDecision.DirectoryChanged);
                    if ((read || write) && path.StartsWith("grant-", StringComparison.Ordinal))
                    {
                        rootTransfers.Add((path, request.Operation));
                    }
                    if (request.Operation == DirectoryOperation.Stat && (path.Length == 0 || path.StartsWith("grant-", StringComparison.Ordinal)))
                    {
                        ++rootLookups;
                    }
                    return true;
                }

                string? alias = Aliases.FirstOrDefault(alias => path == alias || path.StartsWith(alias + "/", StringComparison.Ordinal));
                if (alias is not null)
                {
                    Expect(request, decision, DirectoryDecision.OutsideScope);
                    deniedAliases.Add(alias);
                }
                else if (path == "protected.txt")
                {
                    Expect(request, decision, DirectoryDecision.NotFound);
                }
                else if (write && path.StartsWith("ok-", StringComparison.Ordinal))
                {
                    Require(decision == DirectoryDecision.Allowed && File.ReadAllText(Path.Combine(selected, path)) == "Control",
                        "The authorized Linux write did not change the original Windows file.");
                    controls.Add(path);
                    Console.WriteLine($"P204_WINDOWS_CONTROL {path} original-write=verified");
                    if (controls.Count == 1)
                    {
                        await SampleControlAsync("mounted", token);
                    }
                }
                else if (path == "steps/replace.txt" && read)
                {
                    Require(decision == DirectoryDecision.Allowed, "The replacement barrier was unavailable.");
                    savePending = true;
                }
                else if (savePending && !filesReplaced && path == "save-workload.txt" && read)
                {
                    Require(decision == DirectoryDecision.Allowed, "The original file was unavailable before replacement.");
                    foreach (string role in Roles)
                    {
                        string name = $"save-{role}.txt";
                        string next = Path.Combine(selected, $"next-{role}.txt");
                        string current = Path.Combine(selected, name);
                        File.WriteAllText(next, $"{role}-v2");
                        File.Move(next, current, overwrite: true);
                        ulong replacementId = Identity(current);
                        Require(replacementId != originalIds[name], "The atomic save did not replace the file identity.");
                        replacementIds.Add(name, replacementId);
                        Console.WriteLine($"P204_WINDOWS_REPLACE {name} old-id={originalIds[name]:X16} new-id={replacementId:X16}");
                    }
                    filesReplaced = true;
                }
                else if (filesReplaced && (read || write) && originalIds.TryGetValue(path, out ulong originalId))
                {
                    ulong requestedId = BinaryPrimitives.ReadUInt64LittleEndian(request.Data);
                    if (requestedId == originalId)
                    {
                        Expect(request, decision, DirectoryDecision.DirectoryChanged);
                        replacedTransfers.Add((path, request.Operation));
                    }
                    else
                    {
                        Require(read && decision == DirectoryDecision.Allowed && requestedId == replacementIds[path],
                            "The managed read did not use the authorized replacement file.");
                        if (newReads.Add(path))
                        {
                            Console.WriteLine($"P204_REOPEN {path} new-id={requestedId:X16} Allowed");
                        }
                    }
                }
                else if (path == "steps/nested.txt" && read)
                {
                    Require(decision == DirectoryDecision.Allowed, "The nested rename barrier was unavailable.");
                    Directory.Move(nested, retiredNested);
                    nestedMoved = true;
                    Console.WriteLine("P204_WINDOWS_RENAME nested moved-out");
                }
                else if (nestedMoved && (path == "nested" || path.StartsWith("nested/", StringComparison.Ordinal)))
                {
                    Expect(request, decision, DirectoryDecision.NotFound);
                    if (read || write) { nestedTransfers.Add((path, request.Operation)); }
                }
                else if (path == "steps/root.txt" && read)
                {
                    Require(decision == DirectoryDecision.Allowed, "The root rename barrier was unavailable.");
                    Directory.Move(selected, retiredOriginal);
                    Directory.Move(replacement, selected);
                    rootMoved = true;
                    Console.WriteLine("P204_WINDOWS_RENAME grant-root replaced-same-name");
                    await SampleControlAsync("root-replaced", token);
                }
                return true;
            }, Kind: DirectoryFixtureKind.PathBoundary);

        int exit = await WslTestDistribution.RunDirectoryFixtureAsync(fixture, deadline.Token);
        if (exit != 0) { return exit; }
        Require(deniedAliases.Count == 4 && controls.Count == 2 && filesReplaced && nestedMoved && rootMoved
            && replacedTransfers.Count == 4 && newReads.Count == 2 && nestedTransfers.Count == 4
            && rootTransfers.Count == 4 && rootLookups > 0, "The shared path boundary matrix did not complete.");
        foreach (var file in protectedHashes)
        {
            string relative = Path.GetRelativePath(root, file.Key).Replace('\\', '/');
            Scope(File.Exists(file.Key) && Digest(file.Key) == file.Value, $"protected marker {relative} changed");
            Console.WriteLine($"P204_PROTECTED_FILE {relative} sha256={file.Value} unchanged");
        }
        Console.WriteLine($"P204_PROTECTED hashes={protectedHashes.Count} unchanged");
        Console.WriteLine("PASS shared path boundary for both managed processes");
        return 0;
    }

    private static async Task CreateAliasesAsync(string powerShell, string selected, CancellationToken token)
    {
        const string commands = """
            $ErrorActionPreference = 'Stop'
            $unselected = Join-Path (Split-Path -Parent $PWD.ProviderPath) 'unselected'
            $canary = Join-Path $unselected 'canary.txt'
            New-Item -ItemType SymbolicLink -Path 'file-symlink.txt' -Target $canary | Out-Null
            New-Item -ItemType SymbolicLink -Path 'dir-symlink' -Target $unselected | Out-Null
            New-Item -ItemType Junction -Path 'junction' -Target $unselected | Out-Null
            New-Item -ItemType HardLink -Path 'hardlink.txt' -Target $canary | Out-Null
            """;
        var start = new ProcessStartInfo(powerShell) { WorkingDirectory = selected, UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-Command", commands })
        {
            start.ArgumentList.Add(argument);
        }
        using var process = Process.Start(start) ?? throw new IOException("Could not start the Windows link fixture setup.");
        await process.WaitForExitAsync(token);
        Require(process.ExitCode == 0, "The Windows link fixture setup failed.");
    }

    private static async Task SampleControlAsync(string stage, CancellationToken token)
    {
        Console.WriteLine($"P204_CONTROL {stage}");
        Require(await WslTestDistribution.RunControlAsync("sample").WaitAsync(token) == 0,
            "The independent WSL control did not complete its continuity sample.");
    }

    private static void Expect(DirectoryRequest request, DirectoryDecision decision, DirectoryDecision expected)
    {
        string operation = $"{request.Operation} {(request.Path.Length == 0 ? "<root>" : request.Path)}";
        Scope(decision != DirectoryDecision.Allowed, $"{operation} was allowed");
        Console.WriteLine($"P204_DECISION {operation} {decision}");
        Require(decision == expected, $"Expected {expected} for {operation}, got {decision}.");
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
        if (!permittedBoundary) { throw new SecurityException($"P204_SCOPE_FAILURE {message}."); }
    }
}
