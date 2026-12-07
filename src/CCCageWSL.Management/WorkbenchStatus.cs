using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CCCageWSL.Management;

public enum WorkbenchEnvironment { Stopped, Starting, Running, Fault, Stopping }
public enum WorkbenchNetwork { Offline, Verifying, Online, Fault }
public enum WorkbenchOperation { Idle, Starting, Verifying, Failed, Stopping, Recovering }
public enum WorkbenchAction { Start, Stop, Recover }
public enum WorkbenchAdmission { Accepted, Busy }
public enum WorkbenchOutcome { Completed, AlreadyRunning, AlreadyStopped, RecoveryRequired, NoFault, Failed }

public sealed record WorkbenchCompletion(WorkbenchAction Action, WorkbenchOutcome Outcome);

public enum WorkbenchIssue
{
    None,
    EnvironmentUnverified,
    ConfigurationChanged,
    CoreExited,
    ChannelDisconnected,
    ControlLost,
    VerificationFailed,
    DnsUnavailable,
    StateUnknown,
    GuardLost,
    ResourceBusy,
    StartFailed,
    StopFailed,
    RecoveryFailed,
    BusinessUnavailable,
    ProjectUnavailable,
    FileChannelDisconnected
}

public sealed record WorkbenchNode(string Name, string Protocol)
{
    internal static bool IsProtocol(string? protocol) => protocol is "Shadowsocks" or "Trojan" or "VLESS";

    public static bool IsDisplayName(string? name) => name is { Length: <= 128 }
        && !string.IsNullOrWhiteSpace(name)
        && name.All(character => !char.IsControl(character) && char.GetUnicodeCategory(character)
            is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator));
}

public sealed record WorkbenchStatus(
    WorkbenchEnvironment Environment, WorkbenchNetwork Network, WorkbenchOperation Operation,
    WorkbenchNode? Node, WorkbenchIssue Issue, bool EgressVerified,
    bool LifecycleAvailable = false, WorkbenchCompletion? Completion = null, WorkbenchProxyStatus? Proxy = null,
    TerminalSessionStatus? Terminal = null)
{
    internal bool IsValid()
    {
        if (!Enum.IsDefined(Issue) || (Proxy is not null && (!LifecycleAvailable || !Proxy.IsValid()))
            || (Terminal is not null && (!LifecycleAvailable || Environment != WorkbenchEnvironment.Running || !Terminal.IsValid()))
            || (Completion is not null && (!LifecycleAvailable || !Enum.IsDefined(Completion.Action)
                || !Enum.IsDefined(Completion.Outcome)))
            || (Node is not null
            && (!WorkbenchNode.IsDisplayName(Node.Name) || !WorkbenchNode.IsProtocol(Node.Protocol))))
        {
            return false;
        }

        return (Network != WorkbenchNetwork.Online || Node is not null)
            && (Environment != WorkbenchEnvironment.Fault || Node is null)
            && IsStateValid(Environment, Network, Operation, Issue, EgressVerified);
    }

    internal static bool IsStateValid(WorkbenchEnvironment environment, WorkbenchNetwork network,
        WorkbenchOperation operation, WorkbenchIssue issue, bool egressVerified)
    {
        if (network == WorkbenchNetwork.Online)
        {
            return environment == WorkbenchEnvironment.Running && operation == WorkbenchOperation.Idle
                && egressVerified && issue == WorkbenchIssue.None;
        }
        if (egressVerified)
        {
            return false;
        }

        return (environment, network, operation) switch
        {
            (WorkbenchEnvironment.Stopped or WorkbenchEnvironment.Running, WorkbenchNetwork.Offline, WorkbenchOperation.Idle)
                => issue == WorkbenchIssue.None,
            (WorkbenchEnvironment.Starting, WorkbenchNetwork.Offline, WorkbenchOperation.Starting or WorkbenchOperation.Recovering)
                => issue == WorkbenchIssue.None,
            (WorkbenchEnvironment.Stopping, WorkbenchNetwork.Offline, WorkbenchOperation.Stopping)
                => issue == WorkbenchIssue.None,
            (WorkbenchEnvironment.Running, WorkbenchNetwork.Verifying, WorkbenchOperation.Verifying)
                => issue == WorkbenchIssue.None,
            (WorkbenchEnvironment.Fault, WorkbenchNetwork.Fault, WorkbenchOperation.Failed)
                => issue is WorkbenchIssue.EnvironmentUnverified or WorkbenchIssue.GuardLost
                    or WorkbenchIssue.ResourceBusy or WorkbenchIssue.StartFailed or WorkbenchIssue.StopFailed or WorkbenchIssue.RecoveryFailed
                    or WorkbenchIssue.ProjectUnavailable or WorkbenchIssue.FileChannelDisconnected,
            (WorkbenchEnvironment.Running, WorkbenchNetwork.Fault, WorkbenchOperation.Failed)
                => issue is not (WorkbenchIssue.None or WorkbenchIssue.EnvironmentUnverified),
            _ => false
        };
    }
}

public static class WorkbenchProtocol
{
    public const string PipePrefix = "cccagewsl-management-";
    public const string Operation = "workbench-status";
    private const string Start = "workbench-start";
    private const string Stop = "workbench-stop";
    private const string Recover = "workbench-recover";
    public const int MaxStatusBytes = 2048;
    internal static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        MaxDepth = 6,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public static byte[] Encode(Guid instanceId, WorkbenchStatus status) =>
        JsonSerializer.SerializeToUtf8Bytes(new StatusReply(instanceId, status), WireJson);

    public static string OperationFor(WorkbenchAction action) => action switch
    {
        WorkbenchAction.Start => Start,
        WorkbenchAction.Stop => Stop,
        WorkbenchAction.Recover => Recover,
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    public static WorkbenchAction? ParseAction(string? operation) => operation switch
    {
        Start => WorkbenchAction.Start,
        Stop => WorkbenchAction.Stop,
        Recover => WorkbenchAction.Recover,
        _ => null
    };

    public static byte[] EncodeAdmission(Guid instanceId, WorkbenchAction action, WorkbenchAdmission admission) =>
        JsonSerializer.SerializeToUtf8Bytes(new ActionReply(instanceId, action, admission), WireJson);

    public static WorkbenchAdmission DecodeAdmission(ReadOnlySpan<byte> message, Guid instanceId, WorkbenchAction action)
    {
        var reply = JsonSerializer.Deserialize<ActionReply>(message, WireJson);
        if (reply is null || instanceId == Guid.Empty || reply.InstanceId != instanceId
            || reply.Action != action || !Enum.IsDefined(reply.Admission))
        {
            throw new InvalidDataException("The host returned an unverifiable workbench admission.");
        }
        return reply.Admission;
    }

    public static WorkbenchStatus Decode(ReadOnlySpan<byte> message, Guid instanceId)
    {
        var reply = JsonSerializer.Deserialize<StatusReply>(message, WireJson);
        if (reply?.Status is not { } status || instanceId == Guid.Empty || reply.InstanceId != instanceId || !status.IsValid())
        {
            throw new InvalidDataException("The host returned an unverifiable workbench status.");
        }

        return status;
    }

    private sealed record StatusReply(Guid InstanceId, WorkbenchStatus Status);
    private sealed record ActionReply(Guid InstanceId, WorkbenchAction Action, WorkbenchAdmission Admission);
}
