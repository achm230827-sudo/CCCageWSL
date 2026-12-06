using System.ComponentModel;
using System.Security;
using CCCageWSL.Management;

namespace CCCageWSL.Host;

internal sealed partial class WorkbenchLifecycle
{
    private WorkbenchProjectAction? projectPending;
    private WorkbenchProjectCompletion? projectCompletion;
    private WorkbenchProjectStatus projectSnapshot = new(WorkbenchProjectKind.None, null, Guid.Empty, [], null, null, false, false);

    internal WorkbenchProjectAdmission SubmitProject(WorkbenchProjectProtocol.CommandRequest command)
    {
        lock (gate)
        {
            if (operation is not null) return WorkbenchProjectAdmission.Busy;
            ObserveGuardExit();
            projectCompletion = null;
            projectPending = command.Action;
            operation = Task.Run(() => ExecuteProjectAsync(command));
            return WorkbenchProjectAdmission.Accepted;
        }
    }

    internal async Task<WorkbenchProjectStatus> ReadProjectAsync(CancellationToken cancellation)
    {
        WslTestLifecycle.WorkbenchRun? attached;
        lock (gate)
        {
            if (operation is not null)
            {
                return projectSnapshot with { Pending = projectPending, Completion = projectCompletion, Available = false };
            }
            attached = run;
        }
        try
        {
            var snapshot = attached is not null
                ? await ProjectViewAsync(attached.Project, attached.Share?.Grants, true, cancellation)
                : await WslTestDistribution.WithWorkbenchLifecycleAsync(async lifecycle =>
                {
                    var store = lifecycle.Projects();
                    var project = store.Read();
                    using var grants = project.Kind == WorkbenchProjectKind.Windows ? store.OpenGrants(project.Profile) : null;
                    return await ProjectViewAsync(project, grants, await lifecycle.IsVerifiedRunningAsync(), cancellation);
                });
            lock (gate)
            {
                projectSnapshot = snapshot;
                return snapshot with { Pending = projectPending, Completion = projectCompletion };
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or Win32Exception
            or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
        {
            lock (gate)
            {
                return projectSnapshot with { Pending = projectPending, Completion = projectCompletion, Available = false };
            }
        }
    }

    private static async Task<WorkbenchProjectStatus> ProjectViewAsync(WorkbenchProjectSelection project, DirectoryGrants? grants,
        bool running, CancellationToken cancellation)
    {
        var directories = grants is null ? [] : (await grants.ReadWorkbenchAsync(cancellation)).Select(entry =>
            new WorkbenchDirectory(entry.Grant.Id, entry.Grant.WindowsPath, "/share/files/" +
                DirectoryGrants.WorkbenchName(entry.Grant.Id, project.Main), (WorkbenchDirectoryAccess)entry.Grant.Mode,
                entry.Grant.Id == project.Main, entry.Grant.Active, entry.Verified)).ToArray();
        if (project.Kind == WorkbenchProjectKind.Windows && !directories.Any(directory => directory.Primary && directory.Active))
        {
            throw new SecurityException("The selected project has no primary directory grant.");
        }
        return new(project.Kind, project.LinuxId, project.Profile, directories, null, null, true, running);
    }

    private async Task ExecuteProjectAsync(WorkbenchProjectProtocol.CommandRequest command)
    {
        WorkbenchProjectOutcome outcome;
        try
        {
            var attached = run;
            if (attached is not null)
            {
                outcome = command.Action is WorkbenchProjectAction.AddDirectory or WorkbenchProjectAction.RevokeDirectory
                    ? await EditShareAsync(attached.Project, attached.Share?.Grants, command) : WorkbenchProjectOutcome.RequiresStop;
            }
            else
            {
                outcome = await WslTestDistribution.WithWorkbenchLifecycleAsync(lifecycle => ChangeProjectAsync(lifecycle, command));
            }
        }
        catch (ArgumentException) { outcome = WorkbenchProjectOutcome.InvalidSelection; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or SecurityException)
        {
            outcome = WorkbenchProjectOutcome.AuthorizationRejected;
        }
        catch (Exception) { outcome = WorkbenchProjectOutcome.Unavailable; }
        lock (gate)
        {
            projectPending = null;
            projectCompletion = new(command.Action, outcome);
            operation = null;
        }
    }

    private static async Task<WorkbenchProjectOutcome> ChangeProjectAsync(WslTestLifecycle lifecycle,
        WorkbenchProjectProtocol.CommandRequest command)
    {
        if (await lifecycle.IsVerifiedRunningAsync()) return WorkbenchProjectOutcome.RequiresStop;
        var store = lifecycle.Projects();
        if (command.Action is WorkbenchProjectAction.SelectLinux or WorkbenchProjectAction.CreateLinux)
        {
            ProjectArchive.CheckProjectId(command.Selection!);
            await lifecycle.TransferProjectAsync(command.Action == WorkbenchProjectAction.CreateLinux ? "create" : "check",
                command.Selection!, ReadOnlyMemory<byte>.Empty);
            store.Save(new(WorkbenchProjectKind.Linux, LinuxId: command.Selection));
        }
        else if (command.Action == WorkbenchProjectAction.SelectWindows)
        {
            var profile = Guid.NewGuid();
            var main = Guid.NewGuid();
            using var grants = store.OpenGrants(profile);
            await AuthorizeProjectDirectoryAsync(grants, main, command);
            store.Save(new(WorkbenchProjectKind.Windows, Profile: profile, Main: main));
        }
        else
        {
            var selected = store.Read();
            using var grants = selected.Kind == WorkbenchProjectKind.Windows ? store.OpenGrants(selected.Profile) : null;
            return await EditShareAsync(selected, grants, command);
        }
        return WorkbenchProjectOutcome.Completed;
    }

    private static async Task<WorkbenchProjectOutcome> EditShareAsync(WorkbenchProjectSelection project, DirectoryGrants? grants,
        WorkbenchProjectProtocol.CommandRequest command)
    {
        if (grants is null || command.Profile != project.Profile || command.Grant == project.Main)
        {
            return WorkbenchProjectOutcome.InvalidSelection;
        }
        if (command.Action == WorkbenchProjectAction.RevokeDirectory)
        {
            await grants.RevokeAsync(command.Grant, CancellationToken.None);
        }
        else
        {
            await AuthorizeProjectDirectoryAsync(grants, Guid.NewGuid(), command);
        }
        return WorkbenchProjectOutcome.Completed;
    }

    private static Task<DirectoryGrants.Grant> AuthorizeProjectDirectoryAsync(DirectoryGrants grants, Guid id,
        WorkbenchProjectProtocol.CommandRequest command) =>
        grants.AuthorizeAsync(id, command.Selection!, (DirectoryMode)command.Access!.Value, CancellationToken.None, verifyMode: true);
}
