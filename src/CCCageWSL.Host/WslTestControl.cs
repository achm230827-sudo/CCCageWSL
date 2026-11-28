using System.Formats.Tar;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal sealed class WslTestControl(
    string repository, string runtime, string name, Guid resourceId, Guid registrationId, Action verifyOwnership)
{
    private readonly string receiptPath = Path.Combine(runtime, "control-run.json");
    internal sealed record ProtectedPorts(ushort Wsl, ushort Lan);
    private sealed record Receipt(Guid RegistrationId, Guid Generation, string? Config, ProtectedPorts? Protected = null);

    public async Task<string> StartAsync(bool online = false)
    {
        verifyOwnership();
        if (await WslHost.IsRunningAsync(name))
        {
            throw new InvalidOperationException("The control fixture is already running.");
        }

        if (ReadReceipt() is not null)
        {
            File.Delete(receiptPath);
        }
        var (package, digests) = PreparePackage(online);
        var receipt = new Receipt(registrationId, Guid.NewGuid(), null);
        SaveReceipt(receipt, replace: false);
        try
        {
            verifyOwnership();
            if (await WslHost.IsRunningAsync(name))
            {
                throw new InvalidOperationException("The control fixture started before the test launch.");
            }
        }
        catch
        {
            File.Delete(receiptPath);
            throw;
        }
        try
        {
            string result = await InvokeAsync(receipt, online ? "start-online" : "start", package, digests);
            verifyOwnership();
            var (config, protectedPorts) = ParseConfig(result, receipt.Generation);
            if (online != (protectedPorts is not null))
            {
                throw new InvalidDataException("The control fixture did not start the requested endpoints.");
            }
            if (!await WslHost.IsRunningAsync(name))
            {
                throw new IOException("WSL did not keep the control fixture running.");
            }
            SaveReceipt(receipt with { Config = config, Protected = protectedPorts }, replace: true);
            return result;
        }
        catch (Exception startError)
        {
            try
            {
                await WslHost.StopVerifiedAsync(name, verifyOwnership);
                File.Delete(receiptPath);
            }
            catch (Exception cleanupError)
            {
                throw new IOException($"Control start failed. {startError.Message} Targeted cleanup failed. {cleanupError.Message}",
                    cleanupError);
            }
            throw;
        }
    }

    public async Task<(string Result, string Config, ProtectedPorts? Protected)> SampleAsync()
    {
        verifyOwnership();
        var receipt = ReadReceipt();
        if (receipt?.Config is null || !await WslHost.IsRunningAsync(name))
        {
            throw new SecurityException("The registered control endpoints are not running.");
        }
        string result = await InvokeAsync(receipt, "sample");
        var (config, protectedPorts) = ParseConfig(result, receipt.Generation);
        if (receipt.Config != config || receipt.Protected != protectedPorts)
        {
            throw new SecurityException("The live endpoints do not match the control receipt.");
        }
        return (result, config, protectedPorts);
    }

    public async Task StopAsync()
    {
        verifyOwnership();
        var receipt = ReadReceipt();
        if (await WslHost.IsRunningAsync(name))
        {
            if (receipt is null)
            {
                throw new SecurityException("The control fixture has no recorded live generation.");
            }
            string result = await InvokeAsync(receipt, "stop");
            if (result.Trim() != $"OWNED {receipt.Generation:N}")
            {
                throw new SecurityException("The control fixture generation changed.");
            }
            await WslHost.StopVerifiedAsync(name, verifyOwnership);
        }
        if (receipt is not null)
        {
            File.Delete(receiptPath);
        }
    }

    private Task<string> InvokeAsync(
        Receipt receipt, string mode, ReadOnlyMemory<byte> package = default, string[]? digests = null)
    {
        using var source = WslTestLifecycle.OpenResource("P105.control.sh");
        using var reader = new StreamReader(source);
        return WslHost.RunGuardAsync(name, reader.ReadToEnd().ReplaceLineEndings("\n"), package,
            [resourceId.ToString("D"), receipt.Generation.ToString("N"), mode, .. (digests ?? [])]);
    }

    private static (string Config, ProtectedPorts? Protected) ParseConfig(string result, Guid generation)
    {
        string[] lines = result.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string[] endpoints = (lines.SingleOrDefault(line => line.StartsWith("ENDPOINTS ", StringComparison.Ordinal)) ?? "")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (endpoints.Length != 10 || endpoints[1] != generation.ToString("N")
            || endpoints.Skip(2).Any(port => !ushort.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                || value <= 1024)
            || !lines.Any(line => line.StartsWith("CONTROL tick=", StringComparison.Ordinal)
                && line.EndsWith(" held=1 business=4 dns=4 uid=20001", StringComparison.Ordinal))
            || !lines.Contains("PRODUCT_HITS 0"))
        {
            throw new InvalidDataException("The test endpoints lack a valid positive control or recorded a product request.");
        }
        ProtectedPorts? protectedPorts = null;
        if (lines.SingleOrDefault(line => line.StartsWith("P113_ENDPOINTS ", StringComparison.Ordinal)) is { } online)
        {
            string[] fields = online.Split(' ');
            if (fields.Length != 3 || !TryReadPort(fields[1], out ushort wsl) || !TryReadPort(fields[2], out ushort lan))
            {
                throw new InvalidDataException("The protected endpoint ports could not be verified.");
            }
            protectedPorts = new ProtectedPorts(wsl, lan);
        }
        return (string.Join(' ', endpoints.Skip(1)), protectedPorts);
    }

    private static bool TryReadPort(string field, out ushort port) =>
        ushort.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port > 1024;

    private Receipt? ReadReceipt()
    {
        WslTestStorage.CheckPath(receiptPath);
        if (!File.Exists(receiptPath))
        {
            return null;
        }
        using var input = File.OpenRead(receiptPath);
        var receipt = JsonSerializer.Deserialize<Receipt>(input);
        if (receipt is null || receipt.RegistrationId != registrationId || receipt.Generation == Guid.Empty)
        {
            throw new SecurityException("The control lifecycle record belongs to a different fixture.");
        }
        return receipt;
    }

    private void SaveReceipt(Receipt receipt, bool replace)
    {
        string temporary = $"{receiptPath}.{receipt.Generation:N}.tmp";
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, receipt);
            output.Flush(flushToDisk: true);
        }
        File.Move(temporary, receiptPath, overwrite: replace);
    }

    private (byte[] Data, string[] Digests) PreparePackage(bool online)
    {
        using var data = new MemoryStream();
        var digests = new List<string>();
        using (var writer = new TarWriter(data, leaveOpen: true))
        {
            digests.Add(WriteExecutable(writer, "P1-05", "control"));
            if (online)
            {
                digests.Add(WriteExecutable(writer, "P1-13", "protected"));
                using var script = new StreamReader(WslTestLifecycle.OpenResource("P113.protected.sh"));
                using var supervisor = new MemoryStream(Encoding.UTF8.GetBytes(script.ReadToEnd().ReplaceLineEndings("\n")));
                WslTestLifecycle.WriteEntry(writer, "protected.sh", supervisor, executable: false);
            }
        }
        return (data.ToArray(), digests.ToArray());
    }

    private string WriteExecutable(TarWriter writer, string phase, string name)
    {
        string path = Path.Combine(repository, ".artifacts", phase, name);
        WslTestStorage.CheckPath(path);
        using var source = File.OpenRead(path);
        Span<byte> signature = stackalloc byte[4];
        if (source.Length is < 4 or > 4 * 1024 * 1024)
        {
            throw new InvalidDataException("The control executable has an unexpected size.");
        }
        source.ReadExactly(signature);
        if (!signature.SequenceEqual("\u007fELF"u8))
        {
            throw new InvalidDataException("The expected control ELF executable was absent.");
        }
        source.Position = 0;
        string digest = Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant();
        source.Position = 0;
        WslTestLifecycle.WriteEntry(writer, name, source, executable: true);
        return digest;
    }
}
