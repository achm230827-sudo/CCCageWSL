using System.Windows;
using CCCageWSL.Management;

namespace CCCageWSL.Workbench;

public partial class MainWindow
{
    private BrowserWindow? browser;
    private bool requestingBrowser;

    private async void BrowserClicked(object sender, RoutedEventArgs args)
    {
        if (attachment is not { } client || !BrowserAction.IsEnabled) return;
        var cancellation = closed.Token;
        requestingBrowser = true;
        UpdateActions();
        try
        {
            var offer = await client.RequestBrowserAsync(cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (offer.Admission != BrowserAdmission.Accepted)
            {
                CommandNotice.Text = offer.Admission == BrowserAdmission.Busy
                    ? "已有隔离浏览器，或上一会话正在退出。" : "受管环境尚未就绪，无法打开浏览器。";
                return;
            }
            browser = new BrowserWindow(client, offer) { Owner = this };
            browser.Closed += (_, _) =>
            {
                browser = null;
                if (!cancellation.IsCancellationRequested) UpdateActions();
            };
            browser.Show();
        }
        catch (Exception error) when (IsManagementFailure(error))
        {
            if (!cancellation.IsCancellationRequested) CommandNotice.Text = "无法连接隔离浏览器。";
        }
        finally
        {
            requestingBrowser = false;
            if (!cancellation.IsCancellationRequested) UpdateActions();
        }
    }
}
