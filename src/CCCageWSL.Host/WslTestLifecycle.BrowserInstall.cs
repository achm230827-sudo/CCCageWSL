using System.Formats.Tar;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace CCCageWSL.Host;

internal sealed partial class WslTestLifecycle
{
    private static string BrowserPackageLock => ReadScript("P307.packages.lock");
    private static string BrowserBuild => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(BrowserPackageLock)));

    internal async Task<int> PrepareBrowserAsync()
    {
        string staging = Path.Combine(runtime, $"browser-packages-{Guid.NewGuid():N}.tar");
        using var archive = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        using (var writer = new TarWriter(archive, leaveOpen: true))
        {
            var written = new HashSet<string>(StringComparer.Ordinal);
            foreach (string line in BrowserPackageLock.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Split(' ') is not [("main" or "community"), var filename, var hash] || filename.Length > 100
                    || Path.GetFileName(filename) != filename || !filename.EndsWith(".apk", StringComparison.Ordinal)
                    || hash.Length != 64 || !written.Add(filename))
                {
                    throw new InvalidDataException("The embedded browser package lock is invalid.");
                }
                string path = Path.Combine(repository, ".artifacts", "P3-07", "packages", filename);
                WslTestStorage.CheckPath(path);
                using var source = File.OpenRead(path);
                if (!Convert.ToHexString(SHA256.HashData(source)).Equals(hash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new SecurityException($"The selected Alpine package failed verification: {filename}");
                }
                source.Position = 0;
                WriteEntry(writer, filename, source, executable: false);
            }
        }
        archive.Position = 0;
        var receipt = await ClaimStoppedAsync();
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            using var process = WslHost.StartPrivateMountGuard(name,
                ReadScript("P307.storage.sh") + "\n" + ReadScript("P307.install.sh"),
                [resourceId.ToString("D"), receipt.Generation.ToString("N"), BrowserBuild]);
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await using (var input = process.StandardInput.BaseStream)
            {
                await archive.CopyToAsync(input, deadline.Token);
            }
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode != 0)
            {
                throw new IOException($"Browser package installation failed ({process.ExitCode}).\n{await errors}\n{await output}");
            }
            Console.Write(await output);
            return 0;
        }
        finally { await StopClaimedAsync(); }
    }
}
