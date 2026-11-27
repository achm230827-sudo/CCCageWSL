using System.Diagnostics;
using System.Runtime.Versioning;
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

    public static async Task<HashSet<string>> ListNamesAsync(bool runningOnly = false)
    {
        string output = runningOnly
            ? await RunAsync(TimeSpan.FromSeconds(20), "--list", "--running", "--quiet")
            : await RunAsync(TimeSpan.FromSeconds(20), "--list", "--quiet");
        if (output.Contains('\0'))
        {
            throw new IOException("WSL enumeration did not return the expected UTF-8 output.");
        }
        return new HashSet<string>(output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);
    }

    public static Task ImportAsync(string name, string directory, string archive) =>
        RunAsync(TimeSpan.FromMinutes(3), "--import", name, directory, archive, "--version", "2");

    private static async Task<string> RunAsync(TimeSpan deadline, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wsl.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.Environment["WSL_UTF8"] = "1";
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new IOException("Could not invoke wsl.exe.");
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(deadline);
        }
        catch (TimeoutException)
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
            string detail = (await error).Trim();
            if (detail.Length == 0)
            {
                detail = (await output).Trim();
            }
            throw new IOException($"wsl.exe {arguments[0]} exited with {process.ExitCode}. {detail}");
        }

        return await output;
    }
}
