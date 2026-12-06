using System.ComponentModel;
using System.IO;
using System.Security;
using System.Text.Json;
using System.Windows;

namespace CCCageWSL.Workbench;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string[] arguments = e.Args;
        if (arguments is ["--quick-start"])
        {
            try
            {
                arguments = await QuickStart.ConnectAsync();
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException
                or Win32Exception or ArgumentException or InvalidOperationException or JsonException
                or TimeoutException or OperationCanceledException)
            {
                string message = error is FileNotFoundException
                    ? "请先按 README.md 准备本地 .NET SDK 并构建 Release。"
                    : $"无法连接管理宿主，请重试。若仍失败，请按 README.md 的手动启动步骤检查宿主输出。\n\n{error.GetType().Name}";
                MessageBox.Show(message, "CCCageWSL 启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
                return;
            }
        }

        MainWindow = new MainWindow(arguments);
        MainWindow.Show();
    }
}
