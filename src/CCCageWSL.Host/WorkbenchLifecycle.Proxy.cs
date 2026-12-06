using CCCageWSL.Management;

namespace CCCageWSL.Host;

internal sealed partial class WorkbenchLifecycle
{
    private sealed record Draft(ProxyImportResult Catalog, WorkbenchProxyCatalog Display);

    private readonly BootstrapNetwork bootstrap;
    private readonly WorkbenchEgressFixture? proxyFixture;
    private SubscriptionApproval? subscription;
    private Draft? draft;
    private WorkbenchNode? applied;
    private WorkbenchProxyAction? proxyPending;
    private WorkbenchProxyCompletion? proxyCompletion;
    private WorkbenchEgress? egress;
    private EgressStatus proxyFailure;

    internal WorkbenchProxyCatalog ReadProxyCatalog()
    {
        lock (gate) { return draft?.Display ?? new(Guid.Empty, [], 0); }
    }

    internal WorkbenchProxyAdmission SubmitProxy(WorkbenchProxyAction action, string? url, Guid revision, int number)
    {
        lock (gate)
        {
            if (operation is not null) return WorkbenchProxyAdmission.Busy;
            ObserveGuardExit();
            var currentDraft = draft;
            var currentRun = run;
            ProxyNode? selection = null;
            if (action == WorkbenchProxyAction.Apply)
            {
                if (currentRun is null || failure != WorkbenchIssue.None) return WorkbenchProxyAdmission.Unavailable;
                if (currentDraft is null || currentDraft.Display.Revision != revision) return WorkbenchProxyAdmission.StaleCatalog;
                int index = Array.FindIndex(currentDraft.Display.Nodes, node => node.Number == number);
                if (index == -1) return WorkbenchProxyAdmission.StaleCatalog;
                var item = currentDraft.Display.Nodes[index];
                applied = new(item.Label, item.Protocol);
                selection = currentDraft.Catalog.Nodes[index];
                egress?.Revoke();
            }
            else if (action == WorkbenchProxyAction.Refresh && subscription is null)
            {
                return WorkbenchProxyAdmission.Unavailable;
            }

            proxyPending = action;
            proxyCompletion = null;
            operation = selection is null
                ? Task.Run(() => LoadCatalogAsync(action, url))
                : Task.Run(() => ApplyProxyAsync(currentRun!, currentDraft!.Catalog, selection));
            return WorkbenchProxyAdmission.Accepted;
        }
    }

    private async Task LoadCatalogAsync(WorkbenchProxyAction action, string? url)
    {
        WorkbenchProxyResult result;
        try
        {
            var approval = action == WorkbenchProxyAction.Import ? bootstrap.ApproveSubscription(url!) : subscription!;
            var catalog = await bootstrap.FetchSubscriptionAsync(approval);
            var skipped = catalog.Skipped.Select(diagnostic => diagnostic.NodeIndex).ToHashSet();
            var options = new WorkbenchProxyOption[catalog.Nodes.Count];
            int position = 0;
            for (int index = 0; index < options.Length; index++)
            {
                do { ++position; } while (skipped.Contains(position));
                options[index] = new(position, catalog.Nodes[index].Protocol.ToString());
            }
            lock (gate)
            {
                subscription = approval;
                draft = new(catalog, new(Guid.NewGuid(), options, skipped.Count));
            }
            result = WorkbenchProxyResult.Loaded;
        }
        catch (Exception error)
        {
            result = error switch
            {
                BootstrapNetworkException { Code: "invalid_subscription_url" } => WorkbenchProxyResult.InvalidSubscription,
                ProxyImportException { Diagnostic.Code: "no_supported_nodes" } => WorkbenchProxyResult.NoSupportedNodes,
                _ => WorkbenchProxyResult.SubscriptionFailed
            };
            await CloseProxyEgressAsync();
            lock (gate)
            {
                draft = null;
                proxyFailure = new(EgressState.ConfigurationFailed, EgressFault.ConfigurationChanged);
            }
            Console.Error.WriteLine($"Workbench subscription {action} failed ({result}).");
        }
        CompleteProxy(action, result);
    }

    private async Task ApplyProxyAsync(WslTestLifecycle.WorkbenchRun currentRun, ProxyImportResult catalog, ProxyNode selected)
    {
        WorkbenchProxyResult result = WorkbenchProxyResult.ApplyFailed;
        try
        {
            await CloseProxyEgressAsync();
            var candidate = new WorkbenchEgress(currentRun, bootstrap, catalog, selected, proxyFixture, diagnostics.RecordEgressFault);
            lock (gate) { egress = candidate; }
            if (await candidate.Ready && candidate.Status.State == EgressState.Online)
            {
                result = WorkbenchProxyResult.Applied;
            }
        }
        catch (Exception)
        {
            await CloseProxyEgressAsync();
            lock (gate) { proxyFailure = new(EgressState.ConfigurationFailed, EgressFault.ConfigurationChanged); }
            Console.Error.WriteLine("Workbench proxy application closed before it could be verified.");
        }
        CompleteProxy(WorkbenchProxyAction.Apply, result);
    }

    private void CompleteProxy(WorkbenchProxyAction action, WorkbenchProxyResult result)
    {
        lock (gate)
        {
            proxyPending = null;
            proxyCompletion = new(action, result);
            var issue = WorkbenchIssue.None;
            if (result is not (WorkbenchProxyResult.Loaded or WorkbenchProxyResult.Applied))
            {
                issue = failure != WorkbenchIssue.None
                    ? failure : WorkbenchObservation.ToIssue((egress?.Status ?? proxyFailure).Fault);
            }
            diagnostics.Record(proxyCompletion, issue);
            operation = null;
        }
    }

    private async Task CloseProxyEgressAsync()
    {
        WorkbenchEgress? retiring;
        lock (gate)
        {
            retiring = egress;
            retiring?.Revoke();
            egress = null;
        }
        if (retiring is not null) await retiring.DisposeAsync();
    }
}
