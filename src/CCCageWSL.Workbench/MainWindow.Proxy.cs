using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using CCCageWSL.Management;

namespace CCCageWSL.Workbench;

public partial class MainWindow
{
    private WorkbenchProxyAction? proxySubmitting;
    private WorkbenchProxyStatus? lastProxyStatus;
    private WorkbenchProxyCatalog? proxyCatalog;
    private bool hasSubscriptionAddress;
    private long proxyApplyAt;

    private void SubscriptionEdited(object sender, RoutedEventArgs args)
    {
        using var password = SubscriptionAddress.SecurePassword;
        hasSubscriptionAddress = password.Length > 0;
        UpdateProxyActions();
    }

    private void ProxyChoiceChanged(object sender, SelectionChangedEventArgs args) => UpdateProxyActions();

    private async void ImportSubscriptionClicked(object sender, RoutedEventArgs args)
    {
        string url = SubscriptionAddress.Password;
        SubscriptionAddress.Clear();
        await SubmitProxyAsync(WorkbenchProxyAction.Import, url);
    }

    private async void RefreshSubscriptionClicked(object sender, RoutedEventArgs args) => await SubmitProxyAsync(WorkbenchProxyAction.Refresh);

    private async void ApplyProxyClicked(object sender, RoutedEventArgs args)
    {
        if (ProxyChoices.SelectedItem is WorkbenchProxyOption option && proxyCatalog is { } catalog)
        {
            await SubmitProxyAsync(WorkbenchProxyAction.Apply, revision: catalog.Revision, number: option.Number);
        }
    }

    private async Task SubmitProxyAsync(WorkbenchProxyAction action, string? url = null, Guid revision = default, int number = 0)
    {
        if (attachment is not { } client || currentStatus?.Proxy is null || !CanSubmit) return;

        var cancellation = closed.Token;
        proxySubmitting = action;
        ProxyNotice.Text = "正在提交给可信宿主。";
        if (action == WorkbenchProxyAction.Apply)
        {
            proxyApplyAt = Stopwatch.GetTimestamp();
            ShowNetwork("验证中", "正在提交手选节点，等待宿主核验。", Checking, CheckingSurface);
        }
        UpdateActions();
        try
        {
            var admission = await client.SubmitProxyAsync(action, url, revision, number, cancellation);
            if (cancellation.IsCancellationRequested) return;
            if (action == WorkbenchProxyAction.Apply) proxyApplyAt = Stopwatch.GetTimestamp();
            if (admission == WorkbenchProxyAdmission.Accepted)
            {
                lastProxyStatus = null;
            }
            ProxyNotice.Text = admission switch
            {
                WorkbenchProxyAdmission.Accepted => "宿主已受理，等待结果。",
                WorkbenchProxyAdmission.Busy => "宿主正在处理其他操作。",
                WorkbenchProxyAdmission.StaleCatalog => "节点列表已更新，请重新选择。",
                _ => "当前环境或订阅状态无法执行此操作。"
            };
        }
        catch (Exception error) when (IsManagementFailure(error))
        {
            if (!cancellation.IsCancellationRequested) ProxyNotice.Text = "暂未确认宿主是否受理，请等待状态更新。";
        }
        finally
        {
            proxySubmitting = null;
            if (!cancellation.IsCancellationRequested) UpdateActions();
        }
    }

    private void ShowProxyStatus(WorkbenchProxyStatus? status)
    {
        if (status?.Revision != proxyCatalog?.Revision)
        {
            proxyCatalog = null;
            ProxyChoices.ItemsSource = null;
        }
        if (status != lastProxyStatus)
        {
            lastProxyStatus = status;
            ProxyNotice.Text = DescribeProxyStatus(status);
        }
    }

    private async Task SyncProxyCatalogAsync(WorkbenchClient client, WorkbenchProxyStatus? status, CancellationToken cancellation)
    {
        if (status is not { } report || report.Revision == Guid.Empty || proxyCatalog?.Revision == report.Revision) return;
        try
        {
            var received = await client.ReadProxyCatalogAsync(cancellation);
            if (received.Revision != currentStatus?.Proxy?.Revision || cancellation.IsCancellationRequested) return;
            proxyCatalog = received;
            ProxyChoices.ItemsSource = received.Nodes;
            ProxyNotice.Text = DescribeProxyStatus(currentStatus.Proxy);
            UpdateProxyActions();
        }
        catch (Exception error) when (IsManagementFailure(error))
        {
            if (!cancellation.IsCancellationRequested) ProxyNotice.Text = "暂无可核验的节点列表，等待宿主重试。";
        }
    }

    private void UpdateProxyActions()
    {
        if (ApplyProxy is null) return;
        bool editable = CanSubmit && currentStatus?.Proxy is not null;
        SubscriptionAddress.IsEnabled = editable;
        ImportSubscription.IsEnabled = editable && hasSubscriptionAddress;
        RefreshSubscription.IsEnabled = editable && currentStatus?.Proxy?.CanRefresh == true;
        ProxyChoices.IsEnabled = editable && proxyCatalog?.Nodes.Length > 0;
        ApplyProxy.IsEnabled = ProxyChoices.IsEnabled && currentStatus?.Environment == WorkbenchEnvironment.Running
            && ProxyChoices.SelectedItem is WorkbenchProxyOption;
    }

    private string DescribeProxyStatus(WorkbenchProxyStatus? status)
    {
        if (status?.Pending is { } action)
        {
            return action == WorkbenchProxyAction.Apply ? "正在应用手选节点并验证业务与 DNS。" : "正在读取并校验 HTTPS 订阅。";
        }
        return status?.Completion?.Result switch
        {
            WorkbenchProxyResult.Loaded when proxyCatalog is { } list => $"已校验 {list.Nodes.Length} 个节点，跳过 {list.Skipped} 个。按订阅序号显示。",
            WorkbenchProxyResult.Loaded => "订阅已校验，正在读取节点列表。",
            WorkbenchProxyResult.InvalidSubscription => "订阅地址无效，请输入完整的 HTTPS 地址。",
            WorkbenchProxyResult.NoSupportedNodes => "订阅中没有可用的受支持节点，业务出口已关闭。",
            WorkbenchProxyResult.SubscriptionFailed => "订阅读取或校验失败，业务出口已关闭。",
            WorkbenchProxyResult.Applied => "应用完成。当前出口以宿主状态为准。",
            WorkbenchProxyResult.ApplyFailed => "节点应用失败，业务出口已关闭。",
            _ => status is null ? "连接可信宿主后可管理订阅。" : "输入 HTTPS 订阅地址后导入。"
        };
    }
}
