using System.Runtime.Versioning;
using CCCageWSL.Management;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal sealed partial class WorkbenchLifecycle : IAsyncDisposable
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private readonly object gate = new();
    private readonly WorkbenchDiagnosticHistory diagnostics = new();
    private WorkbenchAction? active;
    private Task? operation;
    private WorkbenchCompletion? completion;
    private WslTestLifecycle.WorkbenchRun? run;
    private WorkbenchIssue failure;
    private WorkbenchTerminal? terminal;
    private WorkbenchBrowser? browser;

    internal WorkbenchLifecycle(BootstrapNetwork? bootstrap = null, WorkbenchEgressFixture? proxyFixture = null,
        BrowserTestProfile? browserFixture = null)
    {
        this.bootstrap = bootstrap ?? new BootstrapNetwork();
        this.proxyFixture = proxyFixture;
        BrowserFixture = browserFixture;
    }

    internal BrowserTestProfile? BrowserFixture { get; set; }

    public TerminalOffer OpenTerminal(ManagementIdentity owner, Guid instance)
    {
        lock (gate)
        {
            if (operation is not null)
            {
                return new(instance, TerminalAdmission.Unavailable, null, Guid.Empty);
            }
            ObserveGuardExit();
            if (failure != WorkbenchIssue.None || run is null)
            {
                return new(instance, TerminalAdmission.Unavailable, null, Guid.Empty);
            }
            if (terminal is null || terminal.ReleaseIfFinished())
            {
                terminal = new WorkbenchTerminal(run, includeProxyProbe: proxyFixture is not null,
                    includePreviewProbe: BrowserFixture is not null,
                    claudeFixture: BrowserFixture is { ClaudeFixture: true } fixture ? fixture.Key : null);
            }
            return terminal.Open(owner, instance);
        }
    }

    public BrowserOffer OpenBrowser(ManagementIdentity owner, Guid instance)
    {
        lock (gate)
        {
            ObserveGuardExit();
            if (operation is not null || failure != WorkbenchIssue.None || run is null)
            {
                return new(instance, BrowserAdmission.Unavailable, null, Guid.Empty);
            }
            if (browser is { Completion.IsCompleted: false })
            {
                return new(instance, BrowserAdmission.Busy, null, Guid.Empty);
            }
            browser = new WorkbenchBrowser(owner, instance, run, BrowserFixture);
            return browser.Offer;
        }
    }

    public WorkbenchAdmission Submit(WorkbenchAction action)
    {
        lock (gate)
        {
            if (operation is not null)
            {
                return WorkbenchAdmission.Busy;
            }

            ObserveGuardExit();
            if (action == WorkbenchAction.Stop || action == WorkbenchAction.Recover && (failure != WorkbenchIssue.None || run is null))
            {
                egress?.Revoke();
            }
            active = action;
            completion = null;
            operation = Task.Run(() => ExecuteAsync(action));
            return WorkbenchAdmission.Accepted;
        }
    }

    public async Task<WorkbenchStatus> ReadAsync(CancellationToken cancellation)
    {
        lock (gate)
        {
            if (ReadControlledStatus() is { } controlled)
            {
                return controlled;
            }
        }

        var observed = await WslTestDistribution.ReadWorkbenchObservationAsync(cancellation);
        lock (gate)
        {
            return ReadControlledStatus() ?? WithControl(observed.ToStatus(applied));
        }
    }

    internal async Task<WorkbenchDiagnosticReport> ReadDiagnosticsAsync(CancellationToken cancellation) =>
        diagnostics.Capture(await ReadAsync(cancellation));

    private WorkbenchStatus? ReadControlledStatus()
    {
        if (active is { } action)
        {
            var (environment, activity) = action switch
            {
                WorkbenchAction.Stop => (WorkbenchEnvironment.Stopping, WorkbenchOperation.Stopping),
                WorkbenchAction.Recover => (WorkbenchEnvironment.Starting, WorkbenchOperation.Recovering),
                _ => (WorkbenchEnvironment.Starting, WorkbenchOperation.Starting)
            };
            return WithControl(new(environment, WorkbenchNetwork.Offline, activity, applied, WorkbenchIssue.None, false));
        }

        ObserveGuardExit();
        if (failure != WorkbenchIssue.None)
        {
            return WithControl(new(WorkbenchEnvironment.Fault, WorkbenchNetwork.Fault, WorkbenchOperation.Failed, null, failure, false));
        }
        if (run is null) return null;
        var network = proxyPending == WorkbenchProxyAction.Apply ? new(EgressState.Verifying, EgressFault.None)
            : egress?.Status ?? proxyFailure;
        return WithControl(new WorkbenchObservation(WorkbenchEnvironment.Running, network).ToStatus(applied));
    }

    private WorkbenchStatus WithControl(WorkbenchStatus state) => state with
    {
        LifecycleAvailable = true,
        Completion = completion,
        Proxy = new(draft?.Display.Revision ?? Guid.Empty, subscription is not null, proxyPending, proxyCompletion),
        Terminal = state.Environment == WorkbenchEnvironment.Running ? terminal?.ReadStatus() : null
    };

    private void ObserveGuardExit()
    {
        if (run is { IsAlive: false } lost && failure == WorkbenchIssue.None)
        {
            egress?.Revoke();
            terminal?.Cancel();
            browser?.Cancel();
            failure = lost.Share?.IsAlive == false ? WorkbenchIssue.FileChannelDisconnected : WorkbenchIssue.GuardLost;
            diagnostics.RecordEnvironmentFault(failure);
            completion = null;
        }
    }

    private async Task ExecuteAsync(WorkbenchAction action)
    {
        WorkbenchOutcome outcome;
        string? diagnostic = null;
        try
        {
            if (action == WorkbenchAction.Stop || (action == WorkbenchAction.Recover && (failure != WorkbenchIssue.None || run is null)))
            {
                await CloseProxyEgressAsync();
                await CloseBrowserAsync();
                await CloseTerminalAsync();
            }
            outcome = await WslTestDistribution.WithWorkbenchLifecycleAsync(lifecycle => ApplyAsync(lifecycle, action));
        }
        catch (Exception error)
        {
            failure = error.HResult == SharingViolation ? WorkbenchIssue.ResourceBusy
                : error is WorkbenchProjectException ? WorkbenchIssue.ProjectUnavailable : action switch
            {
                WorkbenchAction.Start => WorkbenchIssue.StartFailed,
                WorkbenchAction.Stop => WorkbenchIssue.StopFailed,
                _ => WorkbenchIssue.RecoveryFailed
            };
            outcome = WorkbenchOutcome.Failed;
            diagnostic = $"Workbench {action} failed ({error.GetType().Name}, {failure}).";
        }

        lock (gate)
        {
            if (action == WorkbenchAction.Stop || action == WorkbenchAction.Recover && outcome == WorkbenchOutcome.Completed)
            {
                proxyFailure = default;
            }
            completion = new(action, outcome);
            diagnostics.Record(completion, failure);
            active = null;
            operation = null;
        }
        if (diagnostic is not null)
        {
            Console.Error.WriteLine(diagnostic);
        }
    }

    private async Task<WorkbenchOutcome> ApplyAsync(WslTestLifecycle lifecycle, WorkbenchAction action)
    {
        bool running = await lifecycle.IsVerifiedRunningAsync();
        bool attached = running && run is { IsAlive: true } current && lifecycle.HasGeneration(current.Generation);
        if (run is not null && !attached && failure == WorkbenchIssue.None)
        {
            failure = WorkbenchIssue.GuardLost;
            diagnostics.RecordEnvironmentFault(failure);
        }

        switch (action)
        {
            case WorkbenchAction.Start when attached && failure == WorkbenchIssue.None:
                return WorkbenchOutcome.AlreadyRunning;
            case WorkbenchAction.Start when running || failure != WorkbenchIssue.None:
                if (failure == WorkbenchIssue.None)
                {
                    failure = WorkbenchIssue.EnvironmentUnverified;
                }
                return WorkbenchOutcome.RecoveryRequired;
            case WorkbenchAction.Stop:
                await lifecycle.StopAsync();
                await ReleaseGuardAsync();
                failure = WorkbenchIssue.None;
                return running ? WorkbenchOutcome.Completed : WorkbenchOutcome.AlreadyStopped;
            case WorkbenchAction.Recover when failure == WorkbenchIssue.None && (!running || attached):
                return WorkbenchOutcome.NoFault;
            case WorkbenchAction.Recover:
                await lifecycle.StopAsync();
                await ReleaseGuardAsync();
                break;
        }

        run = await lifecycle.StartWorkbenchAsync();
        failure = WorkbenchIssue.None;
        return WorkbenchOutcome.Completed;
    }

    private async Task ReleaseGuardAsync()
    {
        WslTestLifecycle.WorkbenchRun? owned;
        lock (gate)
        {
            owned = run;
            run = null;
        }
        if (owned is not null) await owned.DisposeAsync();
    }

    private async Task CloseTerminalAsync()
    {
        WorkbenchTerminal? owned;
        lock (gate)
        {
            owned = terminal;
            terminal = null;
        }
        if (owned is not null) await owned.DisposeAsync();
    }

    private async Task CloseBrowserAsync()
    {
        if (browser is { } session)
        {
            session.Cancel();
            await session.Completion;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? remaining;
        lock (gate) { remaining = operation; }
        if (remaining is not null)
        {
            await remaining;
        }
        await CloseProxyEgressAsync();
        await CloseBrowserAsync();
        await CloseTerminalAsync();
        await ReleaseGuardAsync();
    }
}
