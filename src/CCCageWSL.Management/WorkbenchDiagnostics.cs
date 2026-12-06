using System.Text.Json;
using System.Text.Json.Serialization;

namespace CCCageWSL.Management;

public enum WorkbenchDiagnosticKind { Lifecycle, Proxy, EnvironmentFault, EgressFault }

public sealed record WorkbenchDiagnosticEvent(
    long Sequence, DateTimeOffset At, WorkbenchDiagnosticKind Kind, WorkbenchIssue Issue,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkbenchCompletion? Lifecycle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkbenchProxyCompletion? Proxy = null)
{
    internal bool IsValid() => Sequence > 0 && At != default && At.Offset == TimeSpan.Zero && Enum.IsDefined(Issue)
        && (Kind switch
        {
            WorkbenchDiagnosticKind.Lifecycle => Proxy is null && Lifecycle is { } completion
                && Enum.IsDefined(completion.Action) && Enum.IsDefined(completion.Outcome),
            WorkbenchDiagnosticKind.Proxy => Lifecycle is null && Proxy is { } completion
                && Enum.IsDefined(completion.Action) && Enum.IsDefined(completion.Result),
            WorkbenchDiagnosticKind.EnvironmentFault or WorkbenchDiagnosticKind.EgressFault
                => Lifecycle is null && Proxy is null && Issue != WorkbenchIssue.None,
            _ => false
        });
}

public sealed record WorkbenchDiagnosticState(
    WorkbenchEnvironment Environment, WorkbenchNetwork Network, WorkbenchOperation Operation,
    WorkbenchIssue Issue, bool EgressVerified)
{
    public static WorkbenchDiagnosticState From(WorkbenchStatus status) =>
        new(status.Environment, status.Network, status.Operation, status.Issue, status.EgressVerified);

    internal bool IsValid() => Enum.IsDefined(Issue)
        && WorkbenchStatus.IsStateValid(Environment, Network, Operation, Issue, EgressVerified);
}

public sealed record WorkbenchHostVersions(Version Host, Version Management, Version DotnetRuntime, Version Windows, Version PinnedMihomo)
{
    internal bool IsValid() => Host is not null && Management is not null && DotnetRuntime is not null
        && Windows is not null && PinnedMihomo is not null;
}

public sealed record WorkbenchDiagnosticReport(
    DateTimeOffset CapturedAt, WorkbenchDiagnosticState State, WorkbenchHostVersions Versions, WorkbenchDiagnosticEvent[] Events)
{
    internal bool IsValid()
    {
        if (CapturedAt == default || CapturedAt.Offset != TimeSpan.Zero || State?.IsValid() != true
            || Versions?.IsValid() != true || Events is null || Events.Length > WorkbenchDiagnosticsProtocol.MaxEvents)
        {
            return false;
        }

        long previous = 0;
        foreach (var entry in Events)
        {
            if (entry is null || !entry.IsValid() || entry.Sequence <= previous) return false;
            previous = entry.Sequence;
        }
        return true;
    }
}

public static class WorkbenchDiagnosticsProtocol
{
    public const string Operation = "workbench-diagnostics";
    public const int MaxEvents = 64;
    public const int MaxReplyBytes = 32 * 1024;
    private static readonly JsonSerializerOptions ExportJson = new(WorkbenchProtocol.WireJson) { WriteIndented = true };

    public static byte[] Encode(Guid instanceId, WorkbenchDiagnosticReport report) =>
        JsonSerializer.SerializeToUtf8Bytes(new Reply(instanceId, report), WorkbenchProtocol.WireJson);

    public static WorkbenchDiagnosticReport Decode(ReadOnlySpan<byte> message, Guid instanceId)
    {
        if (message.Length > MaxReplyBytes) throw new InvalidDataException("The diagnostic response exceeds the size limit.");
        var reply = JsonSerializer.Deserialize<Reply>(message, WorkbenchProtocol.WireJson);
        if (reply is not { Report: { } report } || instanceId == Guid.Empty || reply.InstanceId != instanceId || !report.IsValid())
        {
            throw new InvalidDataException("The host returned an unverifiable diagnostic report.");
        }
        return report;
    }

    public static byte[] EncodeExport(WorkbenchDiagnosticReport report, Version workbench, Version desktopDotnet) =>
        JsonSerializer.SerializeToUtf8Bytes(new Export(1, workbench, desktopDotnet, report), ExportJson);

    private sealed record Reply(Guid InstanceId, WorkbenchDiagnosticReport Report);
    private sealed record Export(int SchemaVersion, Version Workbench, Version DesktopDotnet, WorkbenchDiagnosticReport Host);
}
