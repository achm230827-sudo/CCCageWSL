using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace CCCageWSL.Workbench;

internal static class QuickStart
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(8);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    internal static Task<string[]> ConnectAsync() => Task.Run(() =>
    {
        string repository = Directory.GetCurrentDirectory();
        using var identity = WindowsIdentity.GetCurrent();
        using var current = Process.GetCurrentProcess();
        string user = identity.User?.Value ?? throw new InvalidOperationException("The Windows user could not be identified.");
        string session = $"{user}-{current.SessionId}";
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{repository.ToUpperInvariant()}|{session}")));
        using var startup = new Mutex(false, $@"Local\CCCageWSL-QuickStart-{key}");
        try
        {
            if (!startup.WaitOne(StartupTimeout + StartupTimeout))
                throw new TimeoutException("Another launch is still in progress.");
        }
        catch (AbandonedMutexException)
        {
            // The previous launcher exited before releasing the mutex. Recheck the cache.
        }

        try
        {
            return ConnectAsync(repository, session).GetAwaiter().GetResult();
        }
        finally
        {
            startup.ReleaseMutex();
        }
    });

    private static async Task<string[]> ConnectAsync(string repository, string session)
    {
        string dotnet = Path.Combine(repository, ".artifacts", "dotnet", "dotnet.exe");
        string assembly = Path.Combine(repository, "src", "CCCageWSL.Host", "bin", "Release", "net10.0", "CCCageWSL.Host.dll");
        if (!File.Exists(dotnet) || !File.Exists(assembly))
            throw new FileNotFoundException("Build the Release host with the local SDK first.");

        string directory = Path.Combine(repository, ".runtime");
        Directory.CreateDirectory(directory);
        string cache = Path.Combine(directory, $"workbench-quick-start-{session}.json");
        using var deadline = new CancellationTokenSource(StartupTimeout);

        if (File.Exists(cache))
        {
            var saved = JsonSerializer.Deserialize<HostSession>(File.ReadAllText(cache), Json)
                ?? throw new InvalidDataException("The quick-start descriptor is empty.");
            if (IsCurrentProcess(saved))
            {
                // A live host may be busy. Keep its ownership and let the caller retry.
                return await VerifyAsync(saved.Endpoint, deadline.Token);
            }
        }

        var start = new ProcessStartInfo(dotnet)
        {
            WorkingDirectory = repository,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add(assembly);
        start.ArgumentList.Add("serve-management");

        using var host = Process.Start(start) ?? throw new IOException("The management host could not start.");
        try
        {
            string? line = await host.StandardOutput.ReadLineAsync(deadline.Token);
            var endpoint = line is null ? null : JsonSerializer.Deserialize<HostEndpoint>(line, Json);
            if (endpoint is null || endpoint.ProcessId != host.Id)
                throw new InvalidDataException("The management host did not publish its own endpoint.");

            string[] arguments = await VerifyAsync(endpoint, deadline.Token);
            string pending = cache + ".tmp";
            File.WriteAllText(pending, JsonSerializer.Serialize(new HostSession(endpoint, host.StartTime.ToUniversalTime().Ticks), Json));
            File.Move(pending, cache, overwrite: true);
            return arguments;
        }
        catch
        {
            try { host.Kill(); }
            catch (InvalidOperationException) { } // The newly created host already exited.
            throw;
        }
    }

    private static bool IsCurrentProcess(HostSession saved)
    {
        try
        {
            using var process = Process.GetProcessById(saved.Endpoint.ProcessId);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == saved.StartedAt;
        }
        catch (ArgumentException) { return false; } // No process with the saved PID.
        catch (InvalidOperationException) { return false; } // It exited during the check.
    }

    private static async Task<string[]> VerifyAsync(HostEndpoint endpoint, CancellationToken cancellation)
    {
        string[] arguments = [endpoint.PipeName, endpoint.InstanceId.ToString("D"),
            endpoint.ProcessId.ToString(CultureInfo.InvariantCulture)];
        using var client = WorkbenchClient.Attach(arguments);
        await client.ReadAsync(cancellation);
        return arguments;
    }

    private sealed record HostEndpoint(string PipeName, Guid InstanceId, int ProcessId);
    private sealed record HostSession(HostEndpoint Endpoint, long StartedAt);
}
