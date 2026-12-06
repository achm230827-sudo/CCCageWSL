using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WslHost
{
    private const string RegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Lxss";

    internal sealed record Registration(Guid Id, string Name, string BasePath, string VhdFileName, int Version, int State)
    {
        public bool Installed => State == 1; // LxssDistributionStateInstalled in WSL 3.0.5.
    }

    internal sealed record Snapshot(Guid? DefaultId, List<Registration> Registrations);

    public static Snapshot ReadRegistrations()
    {
        using var root = Registry.CurrentUser.OpenSubKey(RegistryPath);
        var registrations = new List<Registration>();
        if (root is null)
        {
            return new Snapshot(null, registrations);
        }

        Guid? defaultId = Guid.TryParse(root.GetValue("DefaultDistribution") as string, out var parsed) ? parsed : null;
        foreach (string key in root.GetSubKeyNames())
        {
            if (!Guid.TryParse(key, out var id))
            {
                continue;
            }

            using var entry = root.OpenSubKey(key) ?? throw new IOException("A WSL registration changed during enumeration.");
            registrations.Add(new Registration(
                id,
                entry.GetValue("DistributionName") as string ?? string.Empty,
                entry.GetValue("BasePath") as string ?? string.Empty,
                entry.GetValue("VhdFileName", "ext4.vhdx") as string ?? string.Empty,
                entry.GetValue("Version") is int version ? version : 0,
                entry.GetValue("State") is int state ? state : 0));
        }
        return new Snapshot(defaultId, registrations);
    }

    public static async Task<HashSet<string>> ListNamesAsync(bool runningOnly = false, CancellationToken cancellation = default)
    {
        string[] arguments = runningOnly ? ["--list", "--running", "--quiet"] : ["--list", "--quiet"];
        string output = await RunAsync(TimeSpan.FromSeconds(20), ReadOnlyMemory<byte>.Empty, cancellation, arguments);
        if (output.Contains('\0'))
        {
            throw new IOException("WSL enumeration did not return the expected UTF-8 output.");
        }
        return new HashSet<string>(output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);
    }

    public static Task ImportAsync(string name, string directory, string archive) =>
        RunAsync(TimeSpan.FromMinutes(3), "--import", name, directory, archive, "--version", "2");

    public static async Task<bool> IsRunningAsync(string name)
    {
        if (!(await ListNamesAsync()).Contains(name))
        {
            throw new SecurityException("The verified fixture is absent from WSL.");
        }
        return (await ListNamesAsync(runningOnly: true)).Contains(name);
    }

    public static async Task StopVerifiedAsync(string name, Action verifyOwnership)
    {
        verifyOwnership();
        if (!await IsRunningAsync(name))
        {
            return;
        }

        verifyOwnership();
        await RunAsync(TimeSpan.FromSeconds(30), "--terminate", name);
        for (int attempt = 0; attempt < 20; ++attempt)
        {
            if (!await IsRunningAsync(name))
            {
                verifyOwnership();
                return;
            }
            await Task.Delay(250);
        }
        throw new IOException("WSL did not report the fixture stopped.");
    }

    public static Task<string> RunGuardAsync(
        string name, string script, ReadOnlyMemory<byte> bundle, params string[] guardArguments) =>
        RunAsync(TimeSpan.FromSeconds(60), bundle, GuardArguments(name, script, guardArguments));

    internal static Process StartGuard(string name, string script, params string[] guardArguments) =>
        Start(GuardArguments(name, script, guardArguments));

    internal static Process StartPrivateMountGuard(string name, string script, string[] guardArguments) =>
        Start(GuardArguments(name, script, guardArguments, privateMounts: true));

    internal static async Task<byte[]> RunGuardExportAsync(string name, string script, string[] guardArguments)
    {
        using var process = StartGuard(name, script, guardArguments);
        process.StandardInput.Close();
        Task<string> error = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var archive = new MemoryStream();
        try
        {
            var output = process.StandardOutput.BaseStream;
            var buffer = new byte[64 * 1024];
            int length;
            while ((length = await output.ReadAsync(buffer, deadline.Token)) > 0)
            {
                if (archive.Length + length > ProjectArchive.MaxBytes)
                {
                    throw new InvalidDataException("The selected project exceeds the 32 MiB export limit.");
                }
                archive.Write(buffer, 0, length);
            }
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode != 0)
            {
                throw new IOException($"Project export failed in the verified fixture. {(await error).Trim()}");
            }
            archive.Position = 0;
            return ProjectArchive.Normalize(archive);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The project export did not complete in time.");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
        }
    }

    private static string[] GuardArguments(string name, string script, string[] arguments, bool privateMounts = false) =>
        ["--distribution", name, "--user", "root", "--cd", "/", "--exec",
            "/bin/busybox", .. privateMounts ? new[] { "unshare", "-m", "/bin/busybox" } : Array.Empty<string>(),
            "ash", "-c", script, "cccage-p104", .. arguments];

    private static Task<string> RunAsync(TimeSpan deadline, params string[] arguments) =>
        RunAsync(deadline, ReadOnlyMemory<byte>.Empty, arguments);

    private static Task<string> RunAsync(TimeSpan deadline, ReadOnlyMemory<byte> input, string[] arguments) =>
        RunAsync(deadline, input, CancellationToken.None, arguments);

    private static async Task<string> RunAsync(
        TimeSpan deadline, ReadOnlyMemory<byte> input, CancellationToken cancellation, string[] arguments)
    {
        cancellation.ThrowIfCancellationRequested();
        using var process = Start(arguments);
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        Task send = SendAsync(process.StandardInput.BaseStream, input);
        try
        {
            await process.WaitForExitAsync().WaitAsync(deadline, cancellation);
        }
        catch (Exception failure) when (failure is TimeoutException or OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
            throw;
        }

        if (process.ExitCode != 0)
        {
            try
            {
                await send;
            }
            catch (IOException)
            {
                // A failed guard can close stdin before consuming the package.
            }
            string detail = $"{await output}\n{await error}".Trim();
            throw new IOException($"wsl.exe {arguments[0]} exited with {process.ExitCode}. {detail}");
        }

        await send;
        return await output;
    }

    private static Process Start(string[] arguments)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.Environment["WSL_UTF8"] = "1";
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
        return Process.Start(startInfo) ?? throw new IOException("Could not invoke wsl.exe.");
    }

    internal static async Task SendAsync(Stream destination, ReadOnlyMemory<byte> input, CancellationToken cancellation = default)
    {
        await using (destination)
        {
            await destination.WriteAsync(input, cancellation);
        }
    }
}
