using System.Text.Json;

namespace CCCageWSL.Management;

public enum WorkbenchProjectKind { None, Linux, Windows }
public enum WorkbenchDirectoryAccess { ReadOnly, ReadWrite }
public enum WorkbenchProjectAction { SelectLinux, CreateLinux, SelectWindows, AddDirectory, RevokeDirectory }
public enum WorkbenchProjectAdmission { Accepted, Busy }
public enum WorkbenchProjectOutcome { Completed, InvalidSelection, RequiresStop, AuthorizationRejected, Unavailable }

public sealed record WorkbenchProjectCompletion(WorkbenchProjectAction Action, WorkbenchProjectOutcome Outcome);
public sealed record WorkbenchDirectory(Guid Id, string WindowsPath, string LinuxPath,
    WorkbenchDirectoryAccess Access, bool Primary, bool Active, bool? Verified);
public sealed record WorkbenchProjectStatus(WorkbenchProjectKind Kind, string? LinuxId, Guid Profile,
    WorkbenchDirectory[] Directories, WorkbenchProjectAction? Pending, WorkbenchProjectCompletion? Completion,
    bool Available, bool IsRunning);

public static class WorkbenchProjectProtocol
{
    public const int MaxSelectionLength = 4096;
    public const int MaxStatusBytes = 256 * (6 * MaxSelectionLength + 256) + 2048;
    public const string Status = "workbench-project-status";
    public const string Command = "workbench-project-command";

    public static byte[] EncodeStatus(Guid instanceId, WorkbenchProjectStatus status) =>
        JsonSerializer.SerializeToUtf8Bytes(new StatusReply(instanceId, status), WorkbenchProtocol.WireJson);

    public static WorkbenchProjectStatus DecodeStatus(ReadOnlySpan<byte> message, Guid instanceId)
    {
        var reply = JsonSerializer.Deserialize<StatusReply>(message, WorkbenchProtocol.WireJson);
        if (reply?.Status is not { Directories: { Length: <= 256 } directories } value || instanceId == Guid.Empty
            || reply.InstanceId != instanceId || !Enum.IsDefined(value.Kind)
            || (value.Pending is { } pending && !Enum.IsDefined(pending))
            || (value.Completion is { } completed && (!Enum.IsDefined(completed.Action) || !Enum.IsDefined(completed.Outcome)))
            || directories.Any(item => item is null || item.Id == Guid.Empty || string.IsNullOrEmpty(item.WindowsPath)
                || !Enum.IsDefined(item.Access)
                || item.LinuxPath != (item.Primary ? "/share/files/main" : $"/share/files/extra-{item.Id:N}"))
            || (value.Kind == WorkbenchProjectKind.Windows
                ? value.Profile == Guid.Empty || value.LinuxId is not null || directories.Count(item => item.Primary) != 1
                : value.Profile != Guid.Empty || directories.Length != 0
                    || (value.Kind == WorkbenchProjectKind.Linux) != (value.LinuxId is { Length: > 0 and <= 63 })))
        {
            throw new InvalidDataException("The project status does not match the trusted runtime.");
        }
        return value;
    }

    public static byte[] EncodeCommand(Guid instanceId, WorkbenchProjectAction action, string? selection,
        WorkbenchDirectoryAccess? access, Guid profile, Guid grant) =>
        JsonSerializer.SerializeToUtf8Bytes(new CommandRequest(Command, instanceId, action, selection, access, profile, grant),
            WorkbenchProtocol.WireJson);

    public static byte[] EncodeAdmission(Guid instanceId, WorkbenchProjectAction action, WorkbenchProjectAdmission admission) =>
        JsonSerializer.SerializeToUtf8Bytes(new AdmissionReply(instanceId, action, admission), WorkbenchProtocol.WireJson);

    public static WorkbenchProjectAdmission DecodeAdmission(ReadOnlySpan<byte> message, Guid instanceId, WorkbenchProjectAction action)
    {
        var reply = JsonSerializer.Deserialize<AdmissionReply>(message, WorkbenchProtocol.WireJson);
        if (reply is null || instanceId == Guid.Empty || reply.InstanceId != instanceId
            || reply.Action != action || !Enum.IsDefined(reply.Admission))
        {
            throw new InvalidDataException("The project admission could not be verified.");
        }
        return reply.Admission;
    }

    public static CommandRequest? DecodeCommand(ReadOnlySpan<byte> message)
    {
        var value = JsonSerializer.Deserialize<CommandRequest>(message, WorkbenchProtocol.WireJson);
        if (value is null || value.Operation != Command || value.InstanceId == Guid.Empty || !Enum.IsDefined(value.Action))
        {
            return null;
        }
        bool selection = value.Selection is { Length: > 0 and <= MaxSelectionLength };
        bool mode = value.Access is { } access && Enum.IsDefined(access);
        bool valid = value.Action switch
        {
            WorkbenchProjectAction.CreateLinux or WorkbenchProjectAction.SelectLinux =>
                selection && value.Selection!.Length <= 63 && value.Access is null && value.Profile == Guid.Empty && value.Grant == Guid.Empty,
            WorkbenchProjectAction.SelectWindows => selection && mode && value.Profile == Guid.Empty && value.Grant == Guid.Empty,
            WorkbenchProjectAction.AddDirectory => selection && mode && value.Profile != Guid.Empty && value.Grant == Guid.Empty,
            WorkbenchProjectAction.RevokeDirectory => value.Selection is null && value.Access is null
                && value.Profile != Guid.Empty && value.Grant != Guid.Empty,
            _ => false
        };
        return valid ? value : null;
    }

    public sealed record CommandRequest(string Operation, Guid InstanceId, WorkbenchProjectAction Action,
        string? Selection, WorkbenchDirectoryAccess? Access, Guid Profile, Guid Grant);
    private sealed record StatusReply(Guid InstanceId, WorkbenchProjectStatus Status);
    private sealed record AdmissionReply(Guid InstanceId, WorkbenchProjectAction Action, WorkbenchProjectAdmission Admission);
}
