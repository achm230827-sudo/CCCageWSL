using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WslResourceTests
{
    private const int Repeats = 3;
    private const int Payload = 9 * 128 * 1024;
    private const string InputHash = "bb9f8df61474d25e71fa00722318cd387396ca1736605e1248821cc0de3d3af8";
    private sealed record WorkerInput(ushort Peer, ushort Echo, ushort Doh, byte[] Certificate);

    internal static async Task<int> RunAsync(string executable, string home, string output, string product, string control)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = limit.Token;
        if (!await WslHost.IsRunningAsync(control) || await WslHost.IsRunningAsync(product))
        {
            throw new IOException("The project control must be running and the product fixture stopped.");
        }
        var registered = WslHost.ReadRegistrations().Registrations;
        var productPath = ProjectPath(registered.Single(item => item.Name == product), ".runtime/P1-03/distro");
        ProjectPath(registered.Single(item => item.Name == control), ".runtime/P1-05/control/distro");
        string vhd = Path.Combine(productPath, "ext4.vhdx");
        WslTestStorage.CheckPath(vhd);
        using var root = BootstrapNetworkTests.CreateRoot();
        using var certificate = BootstrapNetworkTests.CreateLeaf(root, IPAddress.Loopback);
        await using var dns = new DohFixture(certificate);
        await using var echo = new MihomoRuntimeTests.EchoProbe("CAGE\0\r\n!"u8.ToArray());
        ushort peerPort;
        using (var reserved = MihomoRuntimeTests.Reserve()) { peerPort = MihomoRuntimeTests.Port(reserved); }
        var node = Catalog(peerPort).Nodes.Single();
        await using var peer = await MihomoRuntimeTests.StartPeerAsync(executable, home, ManagementIdentity.ReadCurrentHost().User,
            node, echo.Port, token, dns.Port);
        var fixture = new WorkerInput(peerPort, echo.Port, dns.Port, root.Export(X509ContentType.Cert));
        await using var samples = new WslResourceSamples(output, control, vhd);
        await samples.WaitForVmAsync(token);
        using var runs = File.CreateText(Path.Combine(output, "runs.csv"));
        runs.WriteLine("run,guard_ready_ms,online_ms,work_ms,stop_ms,worker_pid,core_pid,launcher_pid,retention,input_inode,tcp_bytes,business_dns,lease_and_health_doh");
        string? retainedInode = null;
        for (int run = 1; run <= Repeats; ++run)
        {
            Console.WriteLine($"P117_RUN {run} baseline");
            await CheckControlAsync();
            var clock = Stopwatch.StartNew();
            await SampleWithoutProductAsync("baseline");
            int priorEcho = echo.Count(peer.Id);
            long priorBytes = echo.Received(peer.Id);
            int priorQueries = dns.Queries.Count;
            double started = clock.Elapsed.TotalMilliseconds;
            double guard = -1, online = -1, done = -1, work = -1;
            int core = 0, launcher = 0, idleSamples = 0, runSamples = 0;
            string retention = "";
            using var worker = StartWorker(executable, home);
            try
            {
                var errors = worker.StandardError.ReadToEndAsync(token);
                await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(fixture));
                worker.StandardInput.Close();
                while (await worker.StandardOutput.ReadLineAsync(token) is { } line)
                {
                    Console.WriteLine(line);
                    if (!line.StartsWith("P117_LIVE ", StringComparison.Ordinal)) { continue; }
                    string[] fields = WslResourceSamples.Fields(line[10..]);
                    switch (fields[0])
                    {
                        case "P117_INPUT":
                            string inode = fields[2]["inode=".Length..];
                            retention = fields[1];
                            Require(fields[3] == "bytes=4194304" && fields[4] == $"sha256={InputHash}"
                                && (retainedInode is null || (retention == "retained" && inode == retainedInode)),
                                "The synthetic input did not survive the previous targeted stop.");
                            retainedInode = inode;
                            break;
                        case "P117_READY":
                            guard = clock.Elapsed.TotalMilliseconds - started;
                            break;
                        case "P117_ONLINE":
                            online = clock.Elapsed.TotalMilliseconds - started;
                            launcher = int.Parse(fields[1]);
                            core = int.Parse(fields[2]);
                            break;
                        case "P117_GUEST":
                            Require(Guid.Parse(fields[1]) == samples.Boot, "Product and control were observed in different guest kernels.");
                            break;
                        case "P117_SAMPLE":
                            Require(fields.Length == 11 && core > 0 && launcher > 0, "A guest sample lacked product ownership or fields.");
                            int index = int.Parse(fields[2]);
                            Require(fields[1] switch
                            {
                                "idle" => index == ++idleSamples && runSamples == 0,
                                "running" => idleSamples == WslResourceSamples.WindowSamples && index == ++runSamples,
                                _ => false
                            }, "A measured phase has missing or unordered observations.");
                            samples.Capture(run, fields[1], index, clock, Environment.ProcessId, peer.Id, worker.Id, core, launcher, fields);
                            break;
                        case "P117_DONE":
                            done = clock.Elapsed.TotalMilliseconds;
                            work = (double.Parse(fields[2], CultureInfo.InvariantCulture) - double.Parse(fields[1], CultureInfo.InvariantCulture)) * 1000;
                            Require(fields.Length == 7 && fields[3] == "rounds=9" && fields[4] == $"bytes={Payload}"
                                && fields[5] == "dns=10" && fields[6] == "digest=b01c9dc5", "Unexpected work result.");
                            break;
                    }
                }
                await worker.WaitForExitAsync(token);
                string stderr = await errors;
                if (stderr.Length != 0) { Console.Error.Write(stderr); }
                Require(worker.ExitCode == 0 && guard >= 0 && online > guard && work > 0 && done > started
                    && idleSamples == WslResourceSamples.WindowSamples && runSamples == WslResourceSamples.WindowSamples && retention.Length > 0,
                    "The guarded run did not produce all resource windows.");
            }
            finally
            {
                if (!worker.HasExited)
                {
                    worker.Kill();
                    await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            double stopped = clock.Elapsed.TotalMilliseconds - done;
            Require(!await WslHost.IsRunningAsync(product), "The guarded product fixture remained running.");
            var queries = dns.Queries.Skip(priorQueries).ToArray();
            int business = queries.Count(entry => entry.Name == "ordinary.p111.test");
            Require(echo.Count(peer.Id) == priorEcho + 1 && echo.Total == echo.Count(peer.Id) && echo.Closed(peer.Id) == echo.Total
                && echo.Received(peer.Id) - priorBytes == Payload && business == 10 && queries.Length > business + 1
                && queries.All(entry => entry.Pid == peer.Id && (entry.Name is "lease-check.p112.test" or "ordinary.p111.test"))
                && dns.Connections.All(pid => pid == peer.Id), "The independent endpoints did not match the measured workload and node.");
            await SampleWithoutProductAsync("stopped");
            await CheckControlAsync();
            runs.WriteLine(WslResourceSamples.Csv(run, guard, online, work, stopped, worker.Id, core, launcher, retention,
                retainedInode, Payload, business, queries.Length - business));
            runs.Flush();
            Console.WriteLine($"PASS P117 run={run} phases=4 samples=24 tcpBytes={Payload} businessDns={business}");

            async Task SampleWithoutProductAsync(string phase)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token);
                for (int index = 1; index <= WslResourceSamples.WindowSamples; ++index)
                {
                    samples.Capture(run, phase, index, clock, Environment.ProcessId, peer.Id);
                    if (index < WslResourceSamples.WindowSamples) { await Task.Delay(TimeSpan.FromSeconds(1), token); }
                }
            }
        }
        return 0;
    }

    internal static async Task<int> RunWorkerAsync(string executable, string home)
    {
        var fixture = JsonSerializer.Deserialize<WorkerInput>(Console.ReadLine() ?? "") ?? throw new InvalidDataException("Missing fixture input.");
        if (fixture.Peer == 0 || fixture.Echo == 0 || fixture.Doh == 0 || fixture.Certificate.Length is 0 or > 8192)
        {
            throw new InvalidDataException("Invalid synthetic endpoint information.");
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        using var management = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        bool pipeReady = false;
        var server = ManagementChannel.ServeAsync((_, _) => pipeReady = true, management.Token);
        try
        {
            if (!pipeReady) { await server; throw new IOException("The management component did not start."); }
            using var root = X509CertificateLoader.LoadCertificate(fixture.Certificate);
            using var policy = new EgressPolicy();
            await using var core = new MihomoCore(executable, home);
            var catalog = Catalog(fixture.Peer);
            var node = catalog.Nodes.Single();
            await core.ApplyLoopbackFixtureAsync(catalog, node, new(node, IPAddress.Loopback, fixture.Peer),
                MihomoRuntimeTests.NewSettings(), deadline.Token);
            var gateway = MihomoRuntimeTests.RequireGateway(core, node);
            var settings = new WslEgressFixture(policy, new(new(IPAddress.Loopback, fixture.Doh), root), EnableDns: true,
                ObserveResources: line => Console.WriteLine($"P117_LIVE {line}"));
            return await WslTestDistribution.RunBusinessFixtureAsync(gateway, new(IPAddress.Loopback, fixture.Echo), deadline.Token, settings);
        }
        finally
        {
            await management.CancelAsync();
            await server;
        }
    }

    private static ProxyImportResult Catalog(ushort peerPort)
    {
        using var json = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
        {
            proxies = new[] { MihomoRuntimeTests.FixtureNode("resources-A", peerPort) }
        }));
        return ProxyConfigImporter.FromSubscription(json);
    }

    private static Process StartWorker(string executable, string home)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string argument in new[] { typeof(WslResourceTests).Assembly.Location, "wsl-resource-worker", executable, home })
        {
            start.ArgumentList.Add(argument);
        }
        return Process.Start(start) ?? throw new IOException("Unable to start the owned resource worker.");
    }

    private static string ProjectPath(WslHost.Registration entry, string expected)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.BasePath.StartsWith(@"\\?\", StringComparison.Ordinal)
            ? entry.BasePath[4..] : entry.BasePath));
        Require(entry.Installed && entry.Version == 2 && entry.VhdFileName == "ext4.vhdx"
            && path.Equals(Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase), "Unexpected project distribution registration.");
        return path;
    }

    private static async Task CheckControlAsync() => Require(await WslTestDistribution.RunControlAsync("sample") == 0,
        "The independent project WSL control failed.");

    private static void Require(bool valid, string error)
    {
        if (!valid) { throw new IOException(error); }
    }
}
