using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal sealed class MihomoProcess : IAsyncDisposable
{
    internal const string Version = "v1.19.34";
    private const string ImageHash = "513EC525D782E29E00DD92B25F25623B3811A9B2FC5C51D95E1190BCC7FA0D3C";
    private static readonly TimeSpan StopDeadline = TimeSpan.FromSeconds(8);
    private readonly Process process;
    private readonly SafeFileHandle job;
    private readonly Task drain;
    private bool disposed;

    private MihomoProcess(Process process, SafeFileHandle job, string home)
    {
        this.process = process;
        this.job = job;
        Home = home;
        Id = process.Id;
        drain = Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null),
            process.StandardError.BaseStream.CopyToAsync(Stream.Null));
    }

    internal int Id { get; }
    internal string Home { get; }
    internal bool IsAlive
    {
        get
        {
            try { return !process.HasExited; }
            catch (InvalidOperationException) { return false; }
        }
    }

    internal static async Task<MihomoProcess> StartAsync(
        string executable, string root, SecurityIdentifier owner, ReadOnlyMemory<byte> config, CancellationToken cancellation)
    {
        if (config.IsEmpty)
        {
            throw new InvalidDataException("A complete Mihomo configuration is required.");
        }
        cancellation.ThrowIfCancellationRequested();
        executable = Path.GetFullPath(executable);
        root = Path.GetFullPath(root);
        WslTestStorage.CheckPath(executable);
        using var image = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!Convert.ToHexString(SHA256.HashData(image)).Equals(ImageHash, StringComparison.Ordinal))
        {
            throw new SecurityException("The Mihomo image does not match the pinned Windows release.");
        }

        string home = Path.Combine(root, Guid.NewGuid().ToString("N"));
        WslTestStorage.OpenDirectory(home, owner, create: true);
        if (Directory.EnumerateFileSystemEntries(home).Any())
        {
            throw new SecurityException("The new Mihomo home is not empty.");
        }

        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = home,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in new[] { "-d", home, "-f", "-" })
        {
            start.ArgumentList.Add(argument);
        }
        foreach (string key in start.Environment.Keys.ToArray())
        {
            if (key.StartsWith("CLASH_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("MIHOMO_", StringComparison.OrdinalIgnoreCase)
                || key.EndsWith("_PROXY", StringComparison.OrdinalIgnoreCase))
            {
                start.Environment.Remove(key);
            }
        }
        start.Environment["CLASH_HOME_DIR"] = home;

        SafeFileHandle job = WindowsKillJob.Create();
        Process? process = null;
        MihomoProcess? child = null;
        try
        {
            process = Process.Start(start) ?? throw new IOException("Could not start the pinned Mihomo image.");
            // Keep stdin open and empty until Windows owns the process lifetime.
            WindowsKillJob.Add(job, process.SafeHandle);
            child = new MihomoProcess(process, job, home);
            await using (var input = process.StandardInput.BaseStream)
            {
                await input.WriteAsync(config, cancellation);
            }
            return child;
        }
        catch
        {
            if (child is not null)
            {
                await child.DisposeAsync();
            }
            else
            {
                job.Dispose();
                using (process)
                {
                    if (process is not null && !process.HasExited)
                    {
                        process.Kill();
                        await process.WaitForExitAsync().WaitAsync(StopDeadline);
                    }
                }
            }
            throw;
        }
    }

    internal async Task<int> WaitForExitAsync(CancellationToken cancellation)
    {
        await process.WaitForExitAsync(cancellation);
        return process.ExitCode;
    }

    internal void StopOwnedJob() => job.Dispose();

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }
        StopOwnedJob();
        await process.WaitForExitAsync().WaitAsync(StopDeadline);
        try
        {
            await drain.WaitAsync(StopDeadline);
        }
        finally
        {
            process.Dispose();
            disposed = true;
        }
    }
}
