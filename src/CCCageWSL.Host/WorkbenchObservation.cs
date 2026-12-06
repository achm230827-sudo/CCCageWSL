using CCCageWSL.Management;

namespace CCCageWSL.Host;

internal readonly record struct WorkbenchObservation(
    WorkbenchEnvironment Environment, EgressStatus Egress = default, ProxyNode? Selected = null)
{
    public WorkbenchStatus ToStatus() => ToStatus(Selected is null ? null : new(
        WorkbenchNode.IsDisplayName(Selected.Name) ? Selected.Name : "名称不可用", Selected.Protocol.ToString()));

    internal WorkbenchStatus ToStatus(WorkbenchNode? node)
    {
        if (Environment == WorkbenchEnvironment.Stopped)
        {
            return new(Environment, WorkbenchNetwork.Offline, WorkbenchOperation.Idle, node, WorkbenchIssue.None, false);
        }
        if (Environment == WorkbenchEnvironment.Starting)
        {
            return new(Environment, WorkbenchNetwork.Offline, WorkbenchOperation.Starting, node, WorkbenchIssue.None, false);
        }
        if (Environment != WorkbenchEnvironment.Running)
        {
            return new(WorkbenchEnvironment.Fault, WorkbenchNetwork.Fault, WorkbenchOperation.Failed,
                null, WorkbenchIssue.EnvironmentUnverified, false);
        }

        return Egress switch
        {
            (EgressState.Offline, EgressFault.None)
                => new(Environment, WorkbenchNetwork.Offline, WorkbenchOperation.Idle, node, WorkbenchIssue.None, false),
            (EgressState.Verifying or EgressState.Recovering, EgressFault.None)
                => new(Environment, WorkbenchNetwork.Verifying, WorkbenchOperation.Verifying, node, WorkbenchIssue.None, false),
            (EgressState.Online, EgressFault.None) when node is not null
                => new(Environment, WorkbenchNetwork.Online, WorkbenchOperation.Idle, node, WorkbenchIssue.None, true),
            _ => new(Environment, WorkbenchNetwork.Fault, WorkbenchOperation.Failed, node, ToIssue(Egress.Fault), false)
        };
    }

    internal static WorkbenchIssue ToIssue(EgressFault fault) => fault switch
    {
        EgressFault.ConfigurationChanged => WorkbenchIssue.ConfigurationChanged,
        EgressFault.CoreExited => WorkbenchIssue.CoreExited,
        EgressFault.ChannelDisconnected => WorkbenchIssue.ChannelDisconnected,
        EgressFault.ControlLost => WorkbenchIssue.ControlLost,
        EgressFault.VerificationFailed => WorkbenchIssue.VerificationFailed,
        EgressFault.DnsUnavailable => WorkbenchIssue.DnsUnavailable,
        EgressFault.BusinessUnavailable => WorkbenchIssue.BusinessUnavailable,
        _ => WorkbenchIssue.StateUnknown
    };
}
