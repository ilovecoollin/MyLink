using System.Windows;

namespace MyLink;

public partial class MainWindow
{
    private IDisplayLink? display;
    private bool configuringDisplay;

    private void ConfigureDisplay()
    {
        DisplayOptions.Visibility = AllowDesktop.Visibility;
        RefreshDisplay();
        if (DisplayOptions.Visibility == Visibility.Visible && target?.VirtualDisplay == true &&
            DisplayLink.Elevated && display == null)
            _ = EnableDisplay(false);
    }

    private void RefreshDisplay()
    {
        bool host = call is { Viewer: false };
        UseVirtualDisplay.IsEnabled = call == null && !configuringDisplay;
        UseVirtualDisplay.IsChecked = display != null || configuringDisplay;
        DisplayInfo.Text = configuringDisplay ? "正在準備虛擬顯示器…" :
            display == null ? (call != null ? "請在本機結束連線後設定。" :
                target?.VirtualDisplay == true ? "請在本機重新勾選，允許 Windows 啟動顯示器輔助程式。" :
                "適用於切換螢幕訊號或未接螢幕的電腦。首次啟用需要管理員權限。") :
            display.Failed ? "無法建立虛擬顯示器，請在結束連線後重新勾選。" :
            host && display.Active ? "正在使用虛擬顯示器。接回螢幕或停止分享後會自動移除。" :
            "已就緒，僅在分享本機且偵測不到螢幕時啟用。";
        if (call is { Viewer: false } current)
            current.Window.HostDisplay(display is { Active: true, Failed: false }, current.Peer.Name);
    }

    private void StopDisplay()
    {
        display?.Dispose();
        display = null;
    }

    private async void ToggleDisplay(object sender, RoutedEventArgs e)
    {
        if (call != null || configuringDisplay || target == null) { RefreshDisplay(); return; }
        if (UseVirtualDisplay.IsChecked == true)
        {
            await Run(async () =>
            {
                if (!ConfirmAction("在本機啟用虛擬顯示器？\n\n需要管理員權限。首次使用會從 GitHub 下載 Virtual Display Driver 26.12.3（SignPath Foundation 簽署）並加入 Windows 驅動程式庫。驅動會保留在電腦上。\n\n僅在分享且沒有螢幕時建立顯示器。切換時可能短暫閃屏或改變視窗位置。"))
                { RefreshDisplay(); return; }
                await EnableDisplay(true);
            }, "準備虛擬顯示器…");
        }
        else
        {
            StopDisplay();
            SaveDisplay(false);
            RefreshDisplay();
        }
    }

    private async Task EnableDisplay(bool setup)
    {
        configuringDisplay = true;
        RefreshDisplay();
        var profile = target;
        try
        {
            var link = await DisplayLink.Start(setup);
            if (target?.Instance != profile?.Instance || target == null || call != null)
            {
                link.Dispose();
                return;
            }
            DisplayReady(link, setup);
        }
        catch (ClientError error) { Notice(error.Message, true); }
        catch { Notice("未啟用虛擬顯示器，請確認管理員權限。", true); }
        finally { configuringDisplay = false; RefreshDisplay(); }
    }

    internal void DisplayReady(IDisplayLink link, bool setup)
    {
        display = link;
        if (setup) SaveDisplay(true);
    }

    internal void SaveDisplay(bool enable)
    {
        target = target! with { VirtualDisplay = enable, PauseDesktop = AllowDesktop.IsChecked != true };
        try { store.Save(target); saved = target; }
        catch { Notice("無法儲存顯示器設定，變更只在本次執行有效。", true); }
    }
}
