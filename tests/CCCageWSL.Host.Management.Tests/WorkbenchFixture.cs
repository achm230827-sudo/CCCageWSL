using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using CCCageWSL.Host;
using CCCageWSL.Management;

[SupportedOSPlatform("windows")]
internal static class WorkbenchFixture
{
    private const string FixtureCredential = "synthetic-fixture-credential";
    private static readonly ProxyNode Selected = new(
        "测试节点 A", ProxyProtocol.Shadowsocks, "workbench-fixture.invalid", 443, FixtureCredential, false);
    private static readonly Dictionary<string, WorkbenchObservation> Observations = new(StringComparer.Ordinal)
    {
        ["stopped"] = new(WorkbenchEnvironment.Stopped),
        ["starting"] = new(WorkbenchEnvironment.Starting, new(EgressState.Online, EgressFault.None), Selected),
        ["verifying"] = new(WorkbenchEnvironment.Running, new(EgressState.Verifying, EgressFault.None), Selected),
        ["online"] = new(WorkbenchEnvironment.Running, new(EgressState.Online, EgressFault.None), Selected),
        ["offline"] = new(WorkbenchEnvironment.Running, new(EgressState.Offline, EgressFault.None), Selected),
        ["fault"] = new(WorkbenchEnvironment.Running, new(EgressState.Fault, EgressFault.DnsUnavailable), Selected),
        ["recovering"] = new(WorkbenchEnvironment.Running, new(EgressState.Recovering, EgressFault.None), Selected),
        ["environment-fault"] = new(WorkbenchEnvironment.Fault, new(EgressState.Online, EgressFault.None), Selected)
    };

    internal static async Task ServeAsync()
    {
        string phase = "stopped";
        using var stop = new CancellationTokenSource();
        Task<int> serve = ManagementChannel.ServeAsync((pipeName, instanceId) => Console.WriteLine(
            JsonSerializer.Serialize(new { pipeName, instanceId, processId = Environment.ProcessId })),
            stop.Token, async cancellation =>
            {
                string sample = Volatile.Read(ref phase);
                if (sample == "unresponsive")
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
                }
                return Observations[sample];
            });
        try
        {
            while (await Console.In.ReadLineAsync() is { } next && next != "quit")
            {
                if (next != "unresponsive" && !Observations.ContainsKey(next))
                {
                    throw new ArgumentException("Unexpected workbench fixture phase.");
                }

                Volatile.Write(ref phase, next);
                Console.WriteLine($"READY {next}");
            }
        }
        finally
        {
            stop.Cancel();
            await serve;
        }
    }

    internal static void CheckProtocol()
    {
        var id = Guid.NewGuid();
        WorkbenchStatus online = Observations["online"].ToStatus();
        byte[] bytes = WorkbenchProtocol.Encode(id, online);
        string json = Encoding.UTF8.GetString(bytes);
        if (WorkbenchProtocol.Decode(bytes, id) != online || online.Node?.Name != Selected.Name
            || json.Contains(FixtureCredential, StringComparison.Ordinal)
            || json.Contains(Selected.Server, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The status response did not round-trip as a display-only snapshot.");
        }
        Console.WriteLine("PASS verified status round-trip, credentials and server excluded");

        Reject("online without verification", WorkbenchProtocol.Encode(id, online with { EgressVerified = false }), id);
        Reject("online without a selected node", WorkbenchProtocol.Encode(id, online with { Node = null }), id);
        Reject("stopped environment marked online",
            WorkbenchProtocol.Encode(id, online with { Environment = WorkbenchEnvironment.Stopped }), id);
        Reject("foreign status response", bytes, Guid.NewGuid());
        Reject("unsupported network state", Encoding.UTF8.GetBytes(json.Replace("\"online\"", "\"unexpected\"")), id);
        Reject("missing verification flag", Encoding.UTF8.GetBytes(json.Replace(",\"egressVerified\":true", "")), id);
        Reject("duplicate verification flag", Encoding.UTF8.GetBytes(json.Replace("\"egressVerified\":true",
            "\"egressVerified\":true,\"egressVerified\":false")), id);
        Reject("truncated snapshot", bytes[..^1], id);

        var detached = Observations["offline"].ToStatus() with
        {
            LifecycleAvailable = true,
            Terminal = new(TerminalSessionState.Detached)
        };
        if (WorkbenchProtocol.Decode(WorkbenchProtocol.Encode(id, detached), id) != detached)
            throw new InvalidOperationException("The detached terminal state did not round-trip.");
        Console.WriteLine("PASS trusted detached terminal state round-trip");
        Reject("terminal attached to a stopped environment", WorkbenchProtocol.Encode(id, detached with
        {
            Environment = WorkbenchEnvironment.Stopped
        }), id);
        Reject("terminal without lifecycle authority", WorkbenchProtocol.Encode(id, detached with
        {
            LifecycleAvailable = false
        }), id);
        Reject("exit code on a running terminal", WorkbenchProtocol.Encode(id, detached with
        {
            Terminal = new(TerminalSessionState.Detached, 47)
        }), id);
        Reject("completed terminal without its exit code", WorkbenchProtocol.Encode(id, detached with
        {
            Terminal = new(TerminalSessionState.Exited)
        }), id);
    }

    internal static void CheckDiagnostics()
    {
        var id = Guid.NewGuid();
        var history = new WorkbenchDiagnosticHistory();
        int capacity = WorkbenchDiagnosticsProtocol.MaxEvents;
        for (int i = 0; i < capacity + 1; i++)
        {
            history.Record(new WorkbenchCompletion(WorkbenchAction.Start, WorkbenchOutcome.Failed), WorkbenchIssue.ResourceBusy);
        }
        history.RecordEgressFault(EgressFault.DnsUnavailable);
        var online = Observations["online"].ToStatus() with { Node = new(FixtureCredential, "Shadowsocks") };
        var report = history.Capture(online);
        byte[] reply = WorkbenchDiagnosticsProtocol.Encode(id, report);
        var verified = WorkbenchDiagnosticsProtocol.Decode(reply, id);
        if (verified.State != WorkbenchDiagnosticState.From(online) || verified.Events.Length != capacity
            || verified.Events[0].Sequence != 3 || verified.Events[^1].Sequence != capacity + 2
            || verified.Events[^1].Kind != WorkbenchDiagnosticKind.EgressFault
            || verified.Events[^1].Issue != WorkbenchIssue.DnsUnavailable)
        {
            throw new InvalidOperationException("The bounded diagnostics history did not round-trip.");
        }
        Console.WriteLine("PASS bounded diagnostic history retains typed results in sequence");

        string exported = Encoding.UTF8.GetString(WorkbenchDiagnosticsProtocol.EncodeExport(verified, new(1, 0), new(10, 0)));
        if (Encoding.UTF8.GetString(reply).Contains(FixtureCredential, StringComparison.Ordinal)
            || exported.Contains(FixtureCredential, StringComparison.Ordinal)
            || exported.Contains("instanceId", StringComparison.Ordinal) || exported.Contains(Selected.Server, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The diagnostic projection exposed node data or the management identity.");
        }
        Console.WriteLine("PASS diagnostic wire and export exclude untrusted display data and export excludes instance ID");

        RejectDiagnostic("foreign diagnostics reply", reply, Guid.NewGuid());
        RejectDiagnostic("diagnostics showing unverified online", WorkbenchDiagnosticsProtocol.Encode(id,
            report with { State = report.State with { EgressVerified = false } }), id);
        RejectDiagnostic("duplicate diagnostic sequence", WorkbenchDiagnosticsProtocol.Encode(id,
            report with { Events = [report.Events[0], report.Events[0]] }), id);
        RejectDiagnostic("too many diagnostic events", WorkbenchDiagnosticsProtocol.Encode(id,
            report with { Events = [.. report.Events, report.Events[^1] with { Sequence = capacity + 3 }] }), id);
        RejectDiagnostic("extra diagnostic field", Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(reply)
            .Replace("\"capturedAt\":", "\"rawLog\":\"fixture\",\"capturedAt\":", StringComparison.Ordinal)), id);
    }

    private static void RejectDiagnostic(string name, byte[] bytes, Guid id)
    {
        try
        {
            WorkbenchDiagnosticsProtocol.Decode(bytes, id);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            Console.WriteLine($"PASS rejected {name}");
            return;
        }
        throw new InvalidOperationException($"The workbench accepted {name}.");
    }

    private static void Reject(string name, byte[] bytes, Guid id)
    {
        try
        {
            WorkbenchProtocol.Decode(bytes, id);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            Console.WriteLine($"PASS rejected {name}");
            return;
        }
        throw new InvalidOperationException($"The workbench accepted {name}.");
    }
}
