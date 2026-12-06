using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CCCageWSL.Management;
using Microsoft.Win32;

namespace CCCageWSL.Workbench;

public partial class ProjectWindow : Window
{
    private sealed record DirectoryRow(WorkbenchDirectory Grant)
    {
        public string WindowsPath => Grant.WindowsPath;
        public string LinuxPath => Grant.LinuxPath;
        public string Mode => Grant.Access == WorkbenchDirectoryAccess.ReadOnly ? "只读" : "读写";
        public string State => !Grant.Active ? "已撤销" : Grant.Verified switch
        {
            true => "已核验",
            false => "核验失败",
            _ => "待启动复核"
        };
    }

    private readonly WorkbenchClient client;
    private readonly CancellationTokenSource closed = new();
    private WorkbenchProjectStatus? status;
    private WorkbenchProjectCompletion? shownCompletion;
    private bool sending;

    internal ProjectWindow(WorkbenchClient client)
    {
        this.client = client;
        InitializeComponent();
        UpdateActions();
        Loaded += WatchAsync;
    }

    private async void WatchAsync(object sender, RoutedEventArgs args)
    {
        Loaded -= WatchAsync;
        var token = closed.Token;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(700));
        try
        {
            do
            {
                try
                {
                    var update = await client.ReadProjectAsync(token);
                    if (!token.IsCancellationRequested) Show(update);
                }
                catch (Exception error) when (ConnectionFailure(error))
                {
                    if (token.IsCancellationRequested) return;
                    status = null;
                    Directories.ItemsSource = null;
                    SelectedProject.Text = "暂无可信的项目状态。";
                    UpdateActions();
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void Show(WorkbenchProjectStatus update)
    {
        if (status is null || !status.Directories.SequenceEqual(update.Directories))
        {
            var selected = (Directories.SelectedItem as DirectoryRow)?.Grant.Id;
            var rows = update.Directories.Select(grant => new DirectoryRow(grant)).ToArray();
            Directories.ItemsSource = rows;
            Directories.SelectedItem = rows.FirstOrDefault(row => row.Grant.Id == selected);
        }
        status = update;
        SelectedProject.Text = update.Kind switch
        {
            WorkbenchProjectKind.Linux => $"当前项目  Linux · {update.LinuxId} · /project",
            WorkbenchProjectKind.Windows => "当前项目  Windows 原目录 · /share/files/main",
            _ => "当前项目  未选择"
        };
        if (update.Pending is not null)
        {
            ProjectNotice.Text = "宿主正在核验项目或目录授权。";
        }
        else if (update.Completion is { } completed && completed != shownCompletion)
        {
            shownCompletion = completed;
            ProjectNotice.Text = completed.Outcome switch
            {
                WorkbenchProjectOutcome.Completed => completed.Action switch
                {
                    WorkbenchProjectAction.AddDirectory => "已单独授权附加目录。",
                    WorkbenchProjectAction.RevokeDirectory => "已撤销附加目录的访问权限。",
                    _ => "已选择项目。启动环境后可从终端进入。"
                },
                WorkbenchProjectOutcome.RequiresStop => "切换主项目需先停止当前环境。",
                WorkbenchProjectOutcome.InvalidSelection => "请检查项目 ID 或明确选择要操作的目录。",
                WorkbenchProjectOutcome.AuthorizationRejected => "宿主拒绝该项目或授权。请核对目录范围、当前权限及是否已有相同项目。",
                _ => "宿主无法完成操作。请重新核对当前项目状态。"
            };
        }
        UpdateActions();
    }

    private void InputsChanged(object sender, TextChangedEventArgs args) => UpdateActions();
    private void DirectoriesChanged(object sender, SelectionChangedEventArgs args) => UpdateActions();

    private void UpdateActions()
    {
        if (RevokeDirectory is null) return;
        bool ready = !sending && status is { Available: true, Pending: null };
        bool stopped = ready && status?.IsRunning == false;
        bool windows = ready && status?.Kind == WorkbenchProjectKind.Windows;
        SelectLinux.IsEnabled = CreateLinux.IsEnabled = stopped && LinuxId.Text.Length > 0;
        WindowsPath.IsEnabled = Browse.IsEnabled = AccessMode.IsEnabled = stopped || windows;
        SelectWindows.IsEnabled = stopped && WindowsPath.Text.Length > 0;
        AddDirectory.IsEnabled = windows && WindowsPath.Text.Length > 0;
        RevokeDirectory.IsEnabled = windows && Directories.SelectedItem is DirectoryRow { Grant: { Primary: false, Active: true } };
    }

    private void BrowseClicked(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFolderDialog { Title = "选择要授权的 Windows 目录", AddToRecent = false, DereferenceLinks = false };
        if (picker.ShowDialog(this) == true) WindowsPath.Text = picker.FolderName;
    }

    private async void CreateLinuxClicked(object sender, RoutedEventArgs args) =>
        await SubmitAsync(WorkbenchProjectAction.CreateLinux, LinuxId.Text.Trim());

    private async void SelectLinuxClicked(object sender, RoutedEventArgs args) =>
        await SubmitAsync(WorkbenchProjectAction.SelectLinux, LinuxId.Text.Trim());

    private async void SelectWindowsClicked(object sender, RoutedEventArgs args) =>
        await SubmitAsync(WorkbenchProjectAction.SelectWindows, WindowsPath.Text, (WorkbenchDirectoryAccess)AccessMode.SelectedIndex);

    private async void AddDirectoryClicked(object sender, RoutedEventArgs args)
    {
        if (status is { } view)
        {
            await SubmitAsync(WorkbenchProjectAction.AddDirectory, WindowsPath.Text,
                (WorkbenchDirectoryAccess)AccessMode.SelectedIndex, view.Profile);
        }
    }

    private async void RevokeDirectoryClicked(object sender, RoutedEventArgs args)
    {
        if (status is { } view && Directories.SelectedItem is DirectoryRow row)
        {
            await SubmitAsync(WorkbenchProjectAction.RevokeDirectory, profile: view.Profile, grant: row.Grant.Id);
        }
    }

    private async Task SubmitAsync(WorkbenchProjectAction action, string? path = null, WorkbenchDirectoryAccess? mode = null,
        Guid profile = default, Guid grant = default)
    {
        if (sending || status is not { Available: true, Pending: null }) return;
        var token = closed.Token;
        sending = true;
        UpdateActions();
        try
        {
            var reply = await client.SubmitProjectAsync(action, path, mode, profile, grant, token);
            if (token.IsCancellationRequested) return;
            if (reply == WorkbenchProjectAdmission.Accepted)
            {
                status = status with { Pending = action };
                shownCompletion = null;
                ProjectNotice.Text = "宿主已受理，等待核验结果。";
            }
            else ProjectNotice.Text = "宿主正在处理其他操作。";
        }
        catch (Exception error) when (ConnectionFailure(error))
        {
            if (!token.IsCancellationRequested) ProjectNotice.Text = "暂未确认宿主是否受理，请查看可信状态。";
        }
        finally
        {
            sending = false;
            if (!token.IsCancellationRequested) UpdateActions();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        closed.Cancel();
        closed.Dispose();
        base.OnClosed(e);
    }

    private static bool ConnectionFailure(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or Win32Exception or JsonException or InvalidOperationException
        or TimeoutException or OperationCanceledException;
}
