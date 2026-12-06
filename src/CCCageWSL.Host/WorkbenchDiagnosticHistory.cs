using System.Runtime.Versioning;
using CCCageWSL.Management;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal sealed class WorkbenchDiagnosticHistory
{
    private static readonly WorkbenchHostVersions Versions = new(
        typeof(WorkbenchDiagnosticHistory).Assembly.GetName().Version!,
        typeof(WorkbenchDiagnosticsProtocol).Assembly.GetName().Version!,
        Environment.Version, Environment.OSVersion.Version, Version.Parse(MihomoProcess.Version.AsSpan(1)));
    private readonly object gate = new();
    private readonly Queue<WorkbenchDiagnosticEvent> events = new(WorkbenchDiagnosticsProtocol.MaxEvents);
    private long sequence;

    internal void Record(WorkbenchCompletion completion, WorkbenchIssue issue) =>
        Record(WorkbenchDiagnosticKind.Lifecycle, issue, lifecycle: completion);

    internal void Record(WorkbenchProxyCompletion completion, WorkbenchIssue issue) =>
        Record(WorkbenchDiagnosticKind.Proxy, issue, proxy: completion);

    internal void RecordEnvironmentFault(WorkbenchIssue issue) => Record(WorkbenchDiagnosticKind.EnvironmentFault, issue);

    internal void RecordEgressFault(EgressFault fault) =>
        Record(WorkbenchDiagnosticKind.EgressFault, WorkbenchObservation.ToIssue(fault));

    internal WorkbenchDiagnosticReport Capture(WorkbenchStatus state)
    {
        lock (gate)
        {
            return new(DateTimeOffset.UtcNow, WorkbenchDiagnosticState.From(state), Versions, events.ToArray());
        }
    }

    private void Record(WorkbenchDiagnosticKind kind, WorkbenchIssue issue, WorkbenchCompletion? lifecycle = null,
        WorkbenchProxyCompletion? proxy = null)
    {
        lock (gate)
        {
            if (events.Count == WorkbenchDiagnosticsProtocol.MaxEvents) events.Dequeue();
            events.Enqueue(new(++sequence, DateTimeOffset.UtcNow, kind, issue, lifecycle, proxy));
        }
    }
}
