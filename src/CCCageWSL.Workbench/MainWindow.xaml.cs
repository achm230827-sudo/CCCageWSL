using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CCCageWSL.Management;

namespace CCCageWSL.Workbench;

public partial class MainWindow : Window
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan OnlineFreshness = TimeSpan.FromMilliseconds(1500);
    private static readonly Brush Neutral = BrushFrom(0x15, 0x24, 0x3A);
    private static readonly Brush Checking = BrushFrom(0x78, 0x4B, 0x0B);
    private static readonly Brush Online = BrushFrom(0x0A, 0x65, 0x43);
    private static readonly Brush Fault = BrushFrom(0x9F, 0x28, 0x30);
    private static readonly Brush NeutralSurface = Brushes.White;
    private static readonly Brush CheckingSurface = BrushFrom(0xFF, 0xFA, 0xF0);
    private static readonly Brush OnlineSurface = BrushFrom(0xF0, 0xFA, 0xF5);
    private static readonly Brush FaultSurface = BrushFrom(0xFF, 0xF5, 0xF5);
    private readonly string[] arguments;
    private readonly CancellationTokenSource closed = new();
    private readonly DispatcherTimer expires = new(DispatcherPriority.Normal);
    private WorkbenchClient? attachment;
    private WorkbenchStatus? currentStatus;
    private WorkbenchCompletion? lastCompletion;
    private bool submitting;
    private Process? terminal;

    public MainWindow(string[] arguments)
    {
        this.arguments = arguments;
        InitializeComponent();
        Loaded += WatchHost;
        expires.Tick += (_, _) => ShowUnavailable("宿主状态过期", "等待宿主重新确认出口状态。");
    }

    private async void WatchHost(object sender, RoutedEventArgs args)
    {
        Loaded -= WatchHost;
        var cancellation = closed.Token;
        WorkbenchClient client;
        try
        {
            client = WorkbenchClient.Attach(arguments);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
            or Win32Exception or UnauthorizedAccessException)
        {
            ShowUnavailable("宿主未连接", "请使用可信宿主管理组件发布的连接信息。");
            return;
        }

        attachment = client;
        using (client)
        using (var timer = new PeriodicTimer(PollInterval))
        {
            try
            {
                do
                {
                    long requestedAt = Stopwatch.GetTimestamp();
                    try
                    {
                        WorkbenchStatus snapshot = await client.ReadAsync(cancellation);
                        cancellation.ThrowIfCancellationRequested();
                        ShowStatus(snapshot, requestedAt);
                        await SyncProxyCatalogAsync(client, snapshot.Proxy, cancellation);
                    }
                    catch (Exception error) when (IsManagementFailure(error))
                    {
                        if (cancellation.IsCancellationRequested)
                        {
                            return;
                        }
                        ShowUnavailable("宿主状态不可用", "暂时无法从可信宿主确认出口状态。");
                    }
                } while (await timer.WaitForNextTickAsync(cancellation));
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // Closing the panel only cancels its own observation.
            }
        }
    }

    private async void StartClicked(object sender, RoutedEventArgs e) => await SubmitAsync(WorkbenchAction.Start);

    private async void StopClicked(object sender, RoutedEventArgs e) => await SubmitAsync(WorkbenchAction.Stop);

    private async void RecoverClicked(object sender, RoutedEventArgs e) => await SubmitAsync(WorkbenchAction.Recover);

    private void ProjectClicked(object sender, RoutedEventArgs e)
    {
        if (attachment is { } client && currentStatus?.LifecycleAvailable == true)
        {
            new ProjectWindow(client) { Owner = this }.ShowDialog();
        }
    }

    private void DiagnosticsClicked(object sender, RoutedEventArgs e)
    {
        if (attachment is { } client && currentStatus?.LifecycleAvailable == true)
        {
            new DiagnosticsWindow(client) { Owner = this }.ShowDialog();
        }
    }

    private async void TerminalClicked(object sender, RoutedEventArgs e)
    {
        if (!CanOpenTerminal)
        {
            return;
        }

        var cancellation = closed.Token;
        try
        {
            using var console = NativeTerminal.Open(arguments);
            terminal = console;
            UpdateActions();
            await console.WaitForExitAsync(cancellation);
        }
        catch (Exception error) when (IsManagementFailure(error) || error is ArgumentException)
        {
            if (!cancellation.IsCancellationRequested)
            {
                CommandNotice.Text = "受管终端未能打开。";
            }
        }
        finally
        {
            terminal = null;
            if (!cancellation.IsCancellationRequested)
            {
                UpdateActions();
            }
        }
    }

    private async Task SubmitAsync(WorkbenchAction action)
    {
        if (attachment is not { } client || !CanSubmit)
        {
            return;
        }

        var cancellation = closed.Token;
        submitting = true;
        UpdateActions();
        try
        {
            var admission = await client.SubmitAsync(action, cancellation);
            if (cancellation.IsCancellationRequested)
            {
                return;
            }

            if (admission == WorkbenchAdmission.Accepted)
            {
                lastCompletion = null;
                CommandNotice.Text = "宿主已受理，等待操作结果。";
            }
            else
            {
                CommandNotice.Text = "宿主正在处理另一项操作。";
            }
        }
        catch (Exception error) when (IsManagementFailure(error))
        {
            if (!cancellation.IsCancellationRequested)
            {
                CommandNotice.Text = "未收到宿主确认，请查看当前状态。";
            }
        }
        finally
        {
            submitting = false;
            if (!cancellation.IsCancellationRequested)
            {
                UpdateActions();
            }
        }
    }

    private bool CanSubmit => !submitting && proxySubmitting is null && currentStatus?.Proxy?.Pending is null
        && currentStatus is { LifecycleAvailable: true,
        Operation: WorkbenchOperation.Idle or WorkbenchOperation.Failed };

    private bool CanOpenTerminal => CanSubmit && currentStatus is { Environment: WorkbenchEnvironment.Running } status
        && status.Terminal?.State is not (TerminalSessionState.Connecting or TerminalSessionState.Attached)
        && terminal is null;

    private void UpdateActions()
    {
        StartAction.IsEnabled = CanSubmit;
        StopAction.IsEnabled = CanSubmit;
        RecoverAction.IsEnabled = CanSubmit && currentStatus?.Environment == WorkbenchEnvironment.Fault;
        TerminalAction.IsEnabled = CanOpenTerminal;
        TerminalAction.Content = currentStatus?.Terminal?.State == TerminalSessionState.Detached ? "接回终端" : "终端";
        BrowserAction.IsEnabled = CanSubmit && currentStatus?.Environment == WorkbenchEnvironment.Running
            && browser is null && !requestingBrowser;
        ProjectAction.IsEnabled = currentStatus?.LifecycleAvailable == true;
        DiagnosticsAction.IsEnabled = currentStatus?.LifecycleAvailable == true;
        UpdateProxyActions();
    }

    protected override void OnClosed(EventArgs e)
    {
        expires.Stop();
        closed.Cancel();
        closed.Dispose();
        base.OnClosed(e);
    }

    private void ShowStatus(WorkbenchStatus status, long requestedAt)
    {
        expires.Stop();
        if (status.Network == WorkbenchNetwork.Online)
        {
            TimeSpan remaining = OnlineFreshness - Stopwatch.GetElapsedTime(requestedAt);
            if (remaining <= TimeSpan.Zero)
            {
                ShowUnavailable("宿主状态过期", "等待宿主重新确认出口状态。");
                return;
            }
            expires.Interval = remaining;
            expires.Start();
        }

        HostLink.Text = "宿主已连接";
        currentStatus = status;
        TerminalValue.Text = status.Terminal switch
        {
            { State: TerminalSessionState.Connecting } => "终端正在连接",
            { State: TerminalSessionState.Attached } => "终端已连接",
            { State: TerminalSessionState.Detached } => "终端会话在后台运行",
            { State: TerminalSessionState.Exited, ExitCode: { } code } => $"终端已结束，退出状态 {code}。",
            { State: TerminalSessionState.Failed } => "终端会话已断开",
            _ when status.Environment == WorkbenchEnvironment.Fault => "终端状态未知",
            _ => "终端未运行"
        };
        ShowProxyStatus(status.Proxy);
        UpdateActions();
        if (status.Completion != lastCompletion)
        {
            CommandNotice.Text = status.Completion is { } result ? DescribeResult(result) : "";
            lastCompletion = status.Completion;
        }
        EnvironmentValue.Text = DescribeEnvironment(status.Environment);
        NodeValue.Text = status.Environment == WorkbenchEnvironment.Fault ? "未知" : status.Node?.Name ?? "未选择";
        NodeProtocol.Text = status.Node?.Protocol ?? "";
        OperationValue.Text = status.Operation switch
        {
            WorkbenchOperation.Starting => "启动环境",
            WorkbenchOperation.Stopping => "停止环境",
            WorkbenchOperation.Recovering => "恢复环境",
            WorkbenchOperation.Verifying => "验证出口",
            WorkbenchOperation.Failed => "需要处理",
            _ => "待命"
        };
        switch (status.Network)
        {
            case WorkbenchNetwork.Online when proxySubmitting == WorkbenchProxyAction.Apply || requestedAt < proxyApplyAt:
                ShowNetwork("验证中", "正在提交手选节点，等待宿主核验。", Checking, CheckingSurface);
                break;
            case WorkbenchNetwork.Online:
                ShowNetwork("在线", "宿主已验证手选节点的业务和 DNS 出口。", Online, OnlineSurface);
                break;
            case WorkbenchNetwork.Verifying:
                ShowNetwork("验证中", "正在核验手选节点和 DNS，业务出口处于关闭状态。", Checking, CheckingSurface);
                break;
            case WorkbenchNetwork.Fault:
                ShowNetwork("故障", DescribeIssue(status.Issue), Fault, FaultSurface);
                break;
            default:
                string detail = status.Environment switch
                {
                    WorkbenchEnvironment.Starting => "等待环境启动及出口校验。",
                    WorkbenchEnvironment.Stopping => "正在定向停止受管环境。业务出口保持关闭。",
                    _ => "业务出口已关闭。"
                };
                ShowNetwork("离线", detail, Neutral, NeutralSurface);
                break;
        }
    }

    private void ShowUnavailable(string connection, string detail)
    {
        expires.Stop();
        currentStatus = null;
        ShowProxyStatus(null);
        UpdateActions();
        if (lastCompletion is not null)
        {
            lastCompletion = null;
            CommandNotice.Text = "";
        }
        HostLink.Text = connection;
        EnvironmentValue.Text = "未知";
        NodeValue.Text = "未知";
        NodeProtocol.Text = "";
        OperationValue.Text = "等待宿主状态";
        TerminalValue.Text = "终端状态未知";
        ShowNetwork("未知", detail, Neutral, NeutralSurface);
    }

    private void ShowNetwork(string state, string detail, Brush foreground, Brush background)
    {
        NetworkValue.Text = state;
        NetworkDetail.Text = detail;
        NetworkValue.Foreground = foreground;
        NetworkCard.Background = background;
    }

    internal static string DescribeEnvironment(WorkbenchEnvironment environment) => environment switch
    {
        WorkbenchEnvironment.Stopped => "停止",
        WorkbenchEnvironment.Starting => "启动中",
        WorkbenchEnvironment.Stopping => "停止中",
        WorkbenchEnvironment.Running => "运行中",
        _ => "故障"
    };

    internal static string DescribeIssue(WorkbenchIssue issue) => issue switch
    {
        WorkbenchIssue.EnvironmentUnverified => "宿主无法确认受管环境及出口状态。",
        WorkbenchIssue.ConfigurationChanged => "出口配置发生变化。宿主已关闭业务出口。",
        WorkbenchIssue.CoreExited => "代理核心退出。宿主已关闭业务出口。",
        WorkbenchIssue.ChannelDisconnected => "业务通道断开。宿主已关闭业务出口。",
        WorkbenchIssue.ControlLost => "出口控制失联。宿主已关闭业务出口。",
        WorkbenchIssue.VerificationFailed => "出口验证失败。宿主已关闭业务出口。",
        WorkbenchIssue.DnsUnavailable => "业务 DNS 不可用。宿主已关闭业务出口。",
        WorkbenchIssue.BusinessUnavailable => "业务连通性验证失败。宿主已关闭业务出口。",
        WorkbenchIssue.ProjectUnavailable => "当前项目的目录或授权未通过核验。请在项目中检查授权并恢复环境。",
        WorkbenchIssue.FileChannelDisconnected => "项目文件通道失联。宿主已关闭业务出口，请恢复环境。",
        WorkbenchIssue.GuardLost => "受管会话失联。请恢复环境并重新验证。",
        WorkbenchIssue.ResourceBusy => "产品资源被其他操作占用。操作结束后可恢复。",
        WorkbenchIssue.StartFailed => "宿主无法启动并核验受管环境。",
        WorkbenchIssue.StopFailed => "宿主无法确认受管环境已停止。",
        WorkbenchIssue.RecoveryFailed => "恢复失败。受管环境和出口需要重新核验。",
        _ => "宿主无法确认出口状态。"
    };

    internal static string DescribeResult(WorkbenchCompletion result) => (result.Action, result.Outcome) switch
    {
        (WorkbenchAction.Start, WorkbenchOutcome.Completed) => "环境已启动。",
        (WorkbenchAction.Stop, WorkbenchOutcome.Completed) => "环境已停止，已保存的项目和配置保留。",
        (WorkbenchAction.Recover, WorkbenchOutcome.Completed) => "环境已恢复，等待出口重新验证。",
        (_, WorkbenchOutcome.AlreadyRunning) => "环境已在运行。",
        (_, WorkbenchOutcome.AlreadyStopped) => "环境已经停止。",
        (_, WorkbenchOutcome.RecoveryRequired) => "环境需要通过恢复操作重新核验。",
        (_, WorkbenchOutcome.NoFault) => "当前没有需要恢复的故障。",
        _ => "操作失败，请查看故障说明。"
    };

    internal static bool IsManagementFailure(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or Win32Exception or JsonException or InvalidOperationException
        or TimeoutException or OperationCanceledException;

    private static Brush BrushFrom(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
