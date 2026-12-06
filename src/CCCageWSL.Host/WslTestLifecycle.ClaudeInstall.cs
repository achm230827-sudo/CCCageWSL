using System.Formats.Tar;
using System.Globalization;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace CCCageWSL.Host;

internal sealed partial class WslTestLifecycle
{
    private static string ClaudeLock => ReadScript("P308.releases.lock");
    private static string ClaudeBuild => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(ClaudeLock)));
    private string ClaudeReceipt => Path.Combine(runtime, "claude-runtime");
    private string ClaudeIdentity => $"{resourceId:D} {registrationId:D} {ClaudeBuild}";

    private string? ReadClaudeBuild()
    {
        WslTestStorage.CheckPath(ClaudeReceipt);
        return File.Exists(ClaudeReceipt) && File.ReadAllText(ClaudeReceipt).TrimEnd('\r', '\n') == ClaudeIdentity
            ? ClaudeBuild : null;
    }

    internal async Task<int> PrepareClaudeAsync()
    {
        var release = ClaudeLock.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (release[0].Split(' ') is not ["claude-linux-x64-musl", var version, var bytes, var sha]
            || !Version.TryParse(version, out _) || !long.TryParse(bytes, NumberStyles.None, CultureInfo.InvariantCulture, out long length))
        {
            throw new InvalidDataException("Invalid Claude Code release lock.");
        }
        string cache = Path.Combine(repository, ".artifacts", "P3-08");
        string staging = Path.Combine(runtime, $"claude-install-{Guid.NewGuid():N}.tar");
        using var archive = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        using (var writer = new TarWriter(archive, leaveOpen: true))
        {
            AddVerifiedClaudeFile(writer, Path.Combine(cache, "claude-linux-x64-musl"), "claude-code", sha, length);
            foreach (var line in release.Skip(1))
            {
                if (line.Split(' ') is not [var filename, var hash] || filename.Length > 100
                    || Path.GetFileName(filename) != filename || !filename.EndsWith(".apk", StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Invalid Claude Code dependency lock.");
                }
                AddVerifiedClaudeFile(writer, Path.Combine(cache, "apk", filename), filename, hash);
            }
        }
        archive.Position = 0;
        var receipt = await ClaimStoppedAsync();
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            using var process = WslHost.StartPrivateMountGuard(name,
                ReadScript("P308.storage.sh") + "\n" + ReadScript("P308.install.sh"),
                [resourceId.ToString("D"), receipt.Generation.ToString("N"), ClaudeBuild, bytes, sha]);
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await using (var input = process.StandardInput.BaseStream)
            {
                await archive.CopyToAsync(input, deadline.Token);
            }
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode != 0)
            {
                throw new IOException($"Claude Code staging failed ({process.ExitCode}).\n{await errors}");
            }
            string observed = await output;
            if (!HasLine(observed, "P308_RUNTIME_INSTALLED pinned=verified signed-apk=offline profile=ext4")
                && !HasLine(observed, "P308_RUNTIME_PRESENT pinned=verified"))
            {
                throw new SecurityException("The managed Claude Code runtime did not verify.");
            }
            Console.Write(observed);
        }
        finally { await StopClaimedAsync(); }

        WslTestStorage.CheckPath(ClaudeReceipt);
        string pending = Path.Combine(runtime, $"claude-receipt-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(pending, ClaudeIdentity + "\n");
            File.Move(pending, ClaudeReceipt, overwrite: true);
        }
        finally { File.Delete(pending); }
        return 0;
    }

    private static void AddVerifiedClaudeFile(TarWriter writer, string path, string name, string hash, long? length = null)
    {
        WslTestStorage.CheckPath(path);
        using var source = File.OpenRead(path);
        if (length is { } expected && source.Length != expected
            || !Convert.ToHexStringLower(SHA256.HashData(source)).Equals(hash, StringComparison.Ordinal))
        {
            throw new SecurityException($"The pinned Claude Code input failed verification: {name}");
        }
        source.Position = 0;
        WriteEntry(writer, name, source, executable: false);
    }
}
