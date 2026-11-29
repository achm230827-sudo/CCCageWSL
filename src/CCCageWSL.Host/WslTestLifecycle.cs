using System.Formats.Tar;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal sealed class WslTestLifecycle(
    string repository, string runtime, string name, Guid resourceId, Guid registrationId, Action verifyOwnership)
{
    private const string RuncSha256 = "50DCC0B257D724FE07F3852C2DDA52340223F038227C7572644EEC870741223E";
    private readonly string receiptPath = Path.Combine(runtime, "active-run.json");
    private sealed record Receipt(Guid RegistrationId, Guid Generation);
    private sealed record Package(byte[] Data, string[] Digests);

    public async Task StartAsync(string check, string? endpoints = null)
    {
        var package = BuildPackage(endpoints);
        string launcher = ReadLauncher();
        var receipt = await ClaimStoppedAsync();
        try
        {
            string result = await WslHost.RunGuardAsync(name, launcher, package.Data,
                [resourceId.ToString("D"), receipt.Generation.ToString("N"), check, .. package.Digests]);
            verifyOwnership();
            if (check != "normal" || !HasLine(result, $"READY {receipt.Generation:N}")
                || !HasLine(result, "VERIFIED namespaces identity handles channels")
                || (endpoints is not null && !HasLine(result, "OFFLINE_PROBE workload=8:EPERM child=8:EPERM"))
                || !await WslHost.IsRunningAsync(name))
            {
                throw new SecurityException("The guarded workload could not be verified.");
            }

            Console.Write(result);
        }
        catch (Exception startError)
        {
            try
            {
                await StopClaimedAsync();
            }
            catch (Exception cleanupError)
            {
                throw new IOException($"Guarded start failed. {startError.Message} Targeted cleanup failed. {cleanupError.Message}",
                    cleanupError);
            }
            throw;
        }
    }

    private async Task<Receipt> ClaimStoppedAsync()
    {
        verifyOwnership();
        if (await WslHost.IsRunningAsync(name))
        {
            throw new InvalidOperationException("The fixture is already running.");
        }

        RetireStoppedReceipt();
        var receipt = new Receipt(registrationId, Guid.NewGuid());
        SaveReceipt(receipt);
        try
        {
            verifyOwnership();
            if (await WslHost.IsRunningAsync(name))
            {
                throw new InvalidOperationException("The fixture started before the guarded launch.");
            }
        }
        catch
        {
            File.Delete(receiptPath);
            throw;
        }
        return receipt;
    }

    private async Task StopClaimedAsync()
    {
        await WslHost.StopVerifiedAsync(name, verifyOwnership);
        File.Delete(receiptPath);
    }

    public async Task StopAsync()
    {
        verifyOwnership();
        var receipt = ReadReceipt();
        if (!await WslHost.IsRunningAsync(name))
        {
            if (receipt is not null)
            {
                File.Delete(receiptPath);
            }
            return;
        }
        if (receipt is null)
        {
            throw new SecurityException("The running fixture has no recorded guarded generation.");
        }

        string result = await WslHost.RunGuardAsync(name, ReadLauncher(), ReadOnlyMemory<byte>.Empty,
            resourceId.ToString("D"), receipt.Generation.ToString("N"), "stop");
        if (!HasLine(result, $"OWNED {receipt.Generation:N}"))
        {
            throw new SecurityException("The live fixture does not match the recorded generation.");
        }

        await WslHost.StopVerifiedAsync(name, verifyOwnership);
        File.Delete(receiptPath);
    }

    private void RetireStoppedReceipt()
    {
        if (ReadReceipt() is not null)
        {
            File.Delete(receiptPath);
        }
    }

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
            throw new SecurityException("The lifecycle record does not belong to the current fixture.");
        }
        return receipt;
    }

    private void SaveReceipt(Receipt receipt)
    {
        string temporary = $"{receiptPath}.{receipt.Generation:N}.tmp";
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, receipt);
            output.Flush(flushToDisk: true);
        }
        File.Move(temporary, receiptPath);
    }

    private Package BuildPackage(string? endpoints)
    {
        string cache = Path.Combine(repository, ".artifacts", "P1-04");
        using var tar = new MemoryStream();
        string[] digests = new string[endpoints is null ? 3 : 4];
        using (var writer = new TarWriter(tar, leaveOpen: true))
        {
            string[] buildFiles = [Path.Combine(cache, "runc.amd64"), Path.Combine(cache, "gate"),
                endpoints is null ? Path.Combine(cache, "workload") : Path.Combine(repository, ".artifacts", "P1-05", "probe")];
            string[] entries = ["runc", "gate", "workload"];
            for (int i = 0; i < buildFiles.Length; ++i)
            {
                digests[i] = WriteExecutable(writer, buildFiles[i], entries[i]);
            }

            using var config = OpenResource("P104.config.json");
            WriteEntry(writer, "config.template", config, executable: false);
            if (endpoints is not null)
            {
                byte[] data = Encoding.ASCII.GetBytes(endpoints + "\n");
                digests[3] = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
                using var input = new MemoryStream(data);
                WriteEntry(writer, "offline.config", input, executable: false);
            }
        }
        return new Package(tar.ToArray(), digests);
    }

    internal async Task RunBusinessFixtureAsync(
        MihomoGateway gateway, IPEndPoint fixtureDestination, ushort controlPort, CancellationToken cancellation,
        WslEgressFixture egress, WslTestControl.ProtectedPorts? protectedPorts, string? isolationEndpoints)
    {
        if (!gateway.IsAvailable || fixtureDestination.Port == 0 || controlPort == 0
            || !fixtureDestination.Address.Equals(IPAddress.Loopback))
        {
            throw new SecurityException("The business fixture requires a bound core and a project loopback endpoint.");
        }
        bool inject = egress.Inject != EgressFault.None || egress.NetworkFault is not null;
        bool online = egress.ProtectedWindowsPort.HasValue;
        if (online && (inject || !egress.EnableDns || protectedPorts is null
            || egress.ProtectedWindowsPort is 0 || egress.ProtectedWindowsPort == protectedPorts.Wsl
            || egress.ProtectedWindowsPort == fixtureDestination.Port))
        {
            throw new SecurityException("Online acceptance requires distinct protected test endpoints and the normal DNS path.");
        }
        if (egress.CheckIsolation && (!online || isolationEndpoints is null))
        {
            throw new SecurityException("Isolation acceptance requires the verified online control endpoints.");
        }
        if (egress.Management is { } management && (!egress.CheckIsolation || management.ControllerPort != gateway.ControllerPort
            || management.GatewayPort != gateway.Port || management.SubscriptionPort == 0 || management.InstanceId == Guid.Empty))
        {
            throw new SecurityException("Management acceptance requires isolated fixtures and the current owned core ports.");
        }
        if (egress.NetworkFault is { } fault && (!egress.EnableDns || fault.HoldDns && egress.WaitForPendingDns is null
            || fault.ExpectedFaults.Length == 0 || (fault.Trigger is null && egress.Inject == EgressFault.None)))
        {
            throw new SecurityException("Network fault acceptance requires an owned fault trigger and DNS observations.");
        }
        if (egress.ObserveResources is not null && (!egress.EnableDns || online || inject || egress.CheckIsolation))
        {
            throw new SecurityException("Resource sampling requires the guarded business and DNS fixture.");
        }
        if (egress.HostRoute is not null && (!egress.EnableDns || online || inject || egress.ObserveResources is not null))
        {
            throw new SecurityException("The host route probe requires an isolated online business and DNS fixture.");
        }
        var (dnsMode, probePhase) = egress.HostRoute is not null ? ("host-route", "P1-18")
            : egress.ObserveResources is not null ? ("resources", "P1-17")
            : egress.Management is not null ? ("management", "P1-15")
            : egress.NetworkFault is { } networkFault ? (networkFault.HoldDns ? "dns-fault" : "dns-idle", "P1-16")
            : (egress.CheckIsolation, online, inject, egress.EnableDns) switch
        {
            (true, _, _, _) => ("isolation", "P1-14"),
            (_, true, _, _) => ("online", "P1-13"),
            (_, _, true, _) => ("permit", "P1-12"),
            (_, _, _, true) => ("dns", "P1-11"),
            _ => ("tcp", "P1-10")
        };
        var package = BuildBusinessPackage(egress.EnableDns, probePhase, isolationEndpoints, egress.Management, egress.HostRoute);
        string launcher = ReadLauncher();
        var receipt = await ClaimStoppedAsync();
        try
        {
            var challenge = Guid.NewGuid();
            using var process = WslHost.StartGuard(name, launcher,
                [resourceId.ToString("D"), receipt.Generation.ToString("N"), "business", .. package.Digests,
                 package.Data.Length.ToString(CultureInfo.InvariantCulture), challenge.ToString("N"),
                 (egress.ProtectedWindowsPort ?? fixtureDestination.Port).ToString(CultureInfo.InvariantCulture),
                 (online ? protectedPorts!.Wsl : controlPort).ToString(CultureInfo.InvariantCulture), dnsMode,
                 .. online ? [protectedPorts!.Lan.ToString(CultureInfo.InvariantCulture)] : Array.Empty<string>()]);
            await WslBusinessSession.RunFixtureAsync(process, package.Data, resourceId, registrationId, receipt.Generation,
                challenge, gateway, fixtureDestination, () =>
                {
                    verifyOwnership();
                    if (ReadReceipt() != receipt)
                    {
                        throw new SecurityException("The active WSL launch no longer matches the channel receipt.");
                    }
                }, cancellation, egress);
        }
        finally
        {
            await StopClaimedAsync();
        }
    }

    private Package BuildBusinessPackage(bool dns, string probePhase, string? isolationEndpoints, WslManagementProbe? management,
        WslHostRouteProbe? hostRoute)
    {
        string previous = Path.Combine(repository, ".artifacts", "P1-04");
        string current = Path.Combine(repository, ".artifacts", "P1-10");
        using var tar = new MemoryStream();
        string[] digests;
        using (var writer = new TarWriter(tar, leaveOpen: true))
        {
            digests =
            [
                WriteExecutable(writer, Path.Combine(previous, "runc.amd64"), "runc"),
                WriteExecutable(writer, Path.Combine(previous, "gate"), "gate"),
                WriteExecutable(writer, Path.Combine(repository, ".artifacts", probePhase, "probe"), "workload"),
                WriteExecutable(writer, Path.Combine(current, "relay"), "relay")
            ];

            using var config = OpenResource("P104.config.json");
            var root = JsonNode.Parse(config) ?? throw new InvalidDataException("Missing product runtime configuration.");
            var rules = root["linux"]!["seccomp"]!["syscalls"]!.AsArray();
            // The ordinary workload gets TCP sockets within its verified loopback-only namespace.
            rules.Add(JsonNode.Parse("""{"names":["connect","setsockopt","shutdown"],"action":"SCMP_ACT_ALLOW"}"""));
            (int Family, int Type)[] sockets = dns ? [(2, 1), (10, 1), (2, 2)] : [(2, 1), (10, 1)];
            if (dns)
            {
                // The private resolver uses UDP and TCP without importing the WSL resolver.
                rules.Add(JsonNode.Parse("""
                    {"names":["bind","sendto","recvfrom","sendmsg","recvmsg","poll","ppoll","getsockname"],"action":"SCMP_ACT_ALLOW"}
                    """));
            }
            foreach (var (family, type) in sockets)
            {
                rules.Add(JsonSerializer.SerializeToNode(new
                {
                    names = new[] { "socket" }, action = "SCMP_ACT_ALLOW",
                    args = new[]
                    {
                        new { index = 0, value = family, valueTwo = 0, op = "SCMP_CMP_EQ" },
                        new { index = 1, value = 15, valueTwo = type, op = "SCMP_CMP_MASKED_EQ" },
                        new { index = 2, value = 0, valueTwo = 0, op = "SCMP_CMP_EQ" }
                    }
                }));
            }
            using var rendered = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(root));
            WriteEntry(writer, "config.template", rendered, executable: false);
            using var script = new StreamReader(OpenResource("P110.business.sh"));
            using var supervisor = new MemoryStream(Encoding.UTF8.GetBytes(script.ReadToEnd().ReplaceLineEndings("\n")));
            WriteEntry(writer, "business.sh", supervisor, executable: false);
            if (probePhase == "P1-17")
            {
                using var resourceScript = new StreamReader(OpenResource("P117.resource.sh"));
                using var commands = new MemoryStream(Encoding.UTF8.GetBytes(resourceScript.ReadToEnd().ReplaceLineEndings("\n")));
                WriteEntry(writer, "resource.sh", commands, executable: false);
            }
            if (isolationEndpoints is not null)
            {
                WriteIsolationInputs(writer, isolationEndpoints);
            }
            if (management is not null)
            {
                WriteManagementInputs(writer, management);
            }
            if (hostRoute is not null)
            {
                WriteHostRouteInputs(writer, hostRoute);
            }
        }
        return new Package(tar.ToArray(), digests);
    }

    private static void WriteHostRouteInputs(TarWriter writer, WslHostRouteProbe probe)
    {
        if (probe.V4.AddressFamily != AddressFamily.InterNetwork || probe.V6.AddressFamily != AddressFamily.InterNetworkV6
            || IPAddress.IsLoopback(probe.V4.Address) || IPAddress.IsLoopback(probe.V6.Address) || probe.V6.Address.IsIPv4MappedToIPv6
            || probe.V4.Address.Equals(IPAddress.Any) || probe.V6.Address.Equals(IPAddress.IPv6Any) || probe.V6.Address.ScopeId != 0
            || probe.V4.Port == 0 || probe.V6.Port == 0)
        {
            throw new SecurityException("The host route fixture requires specific non-loopback endpoints in both families.");
        }
        byte[] metadata = Encoding.ASCII.GetBytes(FormattableString.Invariant(
            $"{probe.V4.Address} {probe.V4.Port} {probe.V6.Address} {probe.V6.Port}\n"));
        using var input = new MemoryStream(metadata);
        WriteEntry(writer, "host-route-inputs", input, executable: false);
        using var checksum = new MemoryStream(Encoding.ASCII.GetBytes(
            $"{Convert.ToHexString(SHA256.HashData(metadata)).ToLowerInvariant()}  host-route-inputs\n"));
        WriteEntry(writer, "host-route.sha256", checksum, executable: false);
    }

    private static void WriteManagementInputs(TarWriter writer, WslManagementProbe probe)
    {
        if (!probe.CredentialPath.StartsWith("/mnt/", StringComparison.Ordinal)
            || probe.CredentialPath.Any(char.IsControl))
        {
            throw new SecurityException("The credential canary path is outside the expected test format.");
        }
        byte[] metadata = Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"{probe.ControllerPort} {probe.GatewayPort} {probe.SubscriptionPort} {probe.InstanceId:D}\n{probe.CredentialPath}\n"));
        using var input = new MemoryStream(metadata);
        WriteEntry(writer, "management-inputs", input, executable: false);
        using var checksum = new MemoryStream(Encoding.ASCII.GetBytes(
            $"{Convert.ToHexString(SHA256.HashData(metadata)).ToLowerInvariant()}  management-inputs\n"));
        WriteEntry(writer, "management.sha256", checksum, executable: false);
    }

    private void WriteIsolationInputs(TarWriter writer, string endpoints)
    {
        string tracePath = Path.Combine(repository, ".artifacts", "P1-14", "interop-trace");
        string traceHash = WriteExecutable(writer, tracePath, "interop-trace");
        string marker = Path.Combine(repository, ".artifacts", "P1-14", "windows-marker.exe");
        WslTestStorage.CheckPath(marker);
        using var source = File.OpenRead(marker);
        if (source.Length is < 2 or > 1024 * 1024 || source.ReadByte() != 'M' || source.ReadByte() != 'Z')
        {
            throw new InvalidDataException("The synthetic Windows executable is invalid.");
        }
        source.Position = 0;
        string markerHash = Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant();
        source.Position = 0;
        WriteEntry(writer, "windows-marker.exe", source, executable: true);
        byte[] endpointData = Encoding.ASCII.GetBytes(endpoints + "\n");
        using var input = new MemoryStream(endpointData);
        WriteEntry(writer, "isolation-endpoints", input, executable: false);
        string endpointHash = Convert.ToHexString(SHA256.HashData(endpointData)).ToLowerInvariant();
        using var digests = new MemoryStream(Encoding.ASCII.GetBytes(
            $"{markerHash}  windows-marker.exe\n{endpointHash}  isolation-endpoints\n{traceHash}  interop-trace\n"));
        WriteEntry(writer, "isolation.sha256", digests, executable: false);
    }

    private static string WriteExecutable(TarWriter writer, string path, string entry)
    {
        WslTestStorage.CheckPath(path);
        using var source = File.OpenRead(path);
        if (source.Length is < 4 or > 16 * 1024 * 1024)
        {
            throw new InvalidDataException("An invalid fixture executable was supplied.");
        }
        Span<byte> signature = stackalloc byte[4];
        source.ReadExactly(signature);
        if (!signature.SequenceEqual("\u007fELF"u8))
        {
            throw new InvalidDataException("An expected ELF executable was absent.");
        }
        source.Position = 0;
        string digest = Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant();
        if (entry == "runc" && !string.Equals(digest, RuncSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The runc binary does not match the pinned release.");
        }
        source.Position = 0;
        WriteEntry(writer, entry, source, executable: true);
        return digest;
    }

    internal static void WriteEntry(TarWriter writer, string name, Stream content, bool executable)
    {
        var mode = UnixFileMode.UserRead;
        if (executable)
        {
            mode |= UnixFileMode.UserExecute;
        }
        writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name) { DataStream = content, Mode = mode });
    }

    internal static Stream OpenResource(string name) =>
        typeof(WslTestLifecycle).Assembly.GetManifestResourceStream(name)
        ?? throw new InvalidDataException($"The bundled fixture resource '{name}' is unavailable.");

    private static string ReadLauncher()
    {
        using var reader = new StreamReader(OpenResource("P104.launch.sh"));
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    private static bool HasLine(string text, string line) =>
        text.Split('\n').Any(value => value.TrimEnd('\r') == line);
}
