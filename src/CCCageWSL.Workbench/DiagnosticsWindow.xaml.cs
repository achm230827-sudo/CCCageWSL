using System.IO;
using System.Windows;
using CCCageWSL.Management;
using Microsoft.Win32;

namespace CCCageWSL.Workbench;

public partial class DiagnosticsWindow : Window
{
    private static readonly Version WorkbenchVersion = typeof(DiagnosticsWindow).Assembly.GetName().Version!;
    private readonly WorkbenchClient client;
    private readonly CancellationTokenSource closed = new();
    private WorkbenchDiagnosticReport? report;

    internal DiagnosticsWindow(WorkbenchClient client)
    {
        this.client = client;
        InitializeComponent();
        Loaded += async (_, _) => await RefreshAsync();
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        var cancellation = closed.Token;
        SetBusy(true);
        Notice.Text = "正在读取可信宿主的诊断记录。";
        try
        {
            var snapshot = await client.ReadDiagnosticsAsync(cancellation);
            cancellation.ThrowIfCancellationRequested();
            report = snapshot;
            ShowReport(snapshot);
            Notice.Text = snapshot.Events.Length == 0 ? "本次宿主会话暂无记录。" : $"已读取 {snapshot.Events.Length} 条记录。";
        }
        catch (Exception error) when (MainWindow.IsManagementFailure(error))
        {
            if (cancellation.IsCancellationRequested) return;
            report = null;
            SnapshotState.Text = "宿主快照不可用";
            SnapshotIssue.Text = "";
            ComponentVersions.Text = "";
            Events.ItemsSource = null;
            Notice.Text = "未收到可信诊断记录，请刷新重试。";
        }
        finally
        {
            if (!cancellation.IsCancellationRequested) SetBusy(false);
        }
    }

    private void ShowReport(WorkbenchDiagnosticReport snapshot)
    {
        var state = snapshot.State;
        var network = state.Network switch
        {
            WorkbenchNetwork.Offline => "离线",
            WorkbenchNetwork.Verifying => "验证中",
            WorkbenchNetwork.Online => "在线",
            _ => "故障"
        };
        SnapshotState.Text = $"宿主快照 {snapshot.CapturedAt.ToLocalTime():MM-dd HH:mm:ss}  ·  环境 {MainWindow.DescribeEnvironment(state.Environment)}  ·  出口 {network}";
        SnapshotIssue.Text = DescribeIssue(state.Issue);
        var versions = snapshot.Versions;
        ComponentVersions.Text = $"工作台 {WorkbenchVersion}  ·  宿主 {versions.Host}  ·  管理协议库 {versions.Management}\n"
            + $"面板 .NET {Environment.Version}  ·  宿主 .NET {versions.DotnetRuntime}  ·  Windows {versions.Windows}  ·  固定 Mihomo {versions.PinnedMihomo}";
        Events.ItemsSource = snapshot.Events.Reverse().Select(DescribeEvent).ToArray();
    }

    private async void ExportClicked(object sender, RoutedEventArgs e)
    {
        if (report is not { } snapshot) return;
        var cancellation = closed.Token;
        SetBusy(true);
        try
        {
            var dialog = new SaveFileDialog
            {
                Title = "导出脱敏诊断",
                Filter = "JSON 文件 (*.json)|*.json",
                DefaultExt = ".json",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = $"cccagewsl-diagnostics-{snapshot.CapturedAt:yyyyMMdd-HHmmss}.json"
            };
            if (dialog.ShowDialog(this) != true) return;
            byte[] contents = WorkbenchDiagnosticsProtocol.EncodeExport(snapshot, WorkbenchVersion, Environment.Version);
            await SaveAsync(dialog.FileName, contents, cancellation);
            if (!cancellation.IsCancellationRequested) Notice.Text = "脱敏诊断已导出。";
        }
        catch (Exception error) when (MainWindow.IsManagementFailure(error) || error is ArgumentException)
        {
            if (!cancellation.IsCancellationRequested) Notice.Text = "导出失败，请检查保存位置并重试。";
        }
        finally
        {
            if (!cancellation.IsCancellationRequested) SetBusy(false);
        }
    }

    private static async Task SaveAsync(string path, byte[] contents, CancellationToken cancellation)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, $"cccagewsl-{Guid.NewGuid():N}.tmp");
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true);
        try
        {
            await using (output)
            {
                await output.WriteAsync(contents, cancellation);
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private void SetBusy(bool busy)
    {
        RefreshAction.IsEnabled = !busy;
        ExportAction.IsEnabled = !busy && report is not null;
    }

    protected override void OnClosed(EventArgs e)
    {
        closed.Cancel();
        closed.Dispose();
        base.OnClosed(e);
    }

    private static string DescribeIssue(WorkbenchIssue issue) => issue == WorkbenchIssue.None ? "" : MainWindow.DescribeIssue(issue);

    private static EventRow DescribeEvent(WorkbenchDiagnosticEvent entry)
    {
        var (action, result) = entry.Kind switch
        {
            WorkbenchDiagnosticKind.Lifecycle when entry.Lifecycle is { } lifecycle => (lifecycle.Action switch
            {
                WorkbenchAction.Start => "启动",
                WorkbenchAction.Stop => "停止",
                _ => "恢复"
            }, lifecycle.Outcome == WorkbenchOutcome.Failed ? "失败" : MainWindow.DescribeResult(lifecycle)),
            WorkbenchDiagnosticKind.Proxy when entry.Proxy is { } proxy => (proxy.Action switch
            {
                WorkbenchProxyAction.Import => "导入订阅",
                WorkbenchProxyAction.Refresh => "更新订阅",
                _ => "应用节点"
            }, proxy.Result switch
            {
                WorkbenchProxyResult.Loaded => "订阅已校验",
                WorkbenchProxyResult.Applied => "业务和 DNS 验证通过",
                WorkbenchProxyResult.InvalidSubscription => "订阅地址无效",
                WorkbenchProxyResult.NoSupportedNodes => "无受支持节点",
                WorkbenchProxyResult.SubscriptionFailed => "订阅读取或校验失败",
                _ => "节点应用失败"
            }),
            WorkbenchDiagnosticKind.EnvironmentFault => ("环境", "故障"),
            _ => ("出口", "已关闭")
        };
        return new(entry.At.ToLocalTime().ToString("MM-dd HH:mm:ss"), action, result, DescribeIssue(entry.Issue));
    }

    private sealed record EventRow(string Time, string Action, string Result, string Issue);
}
