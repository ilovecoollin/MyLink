using System.Windows;

namespace MyLink;

public partial class MainWindow
{
    private IDisplayLink? display;
    private bool configuringDisplay;

    // The packaged app supplies the verified-driver probe. Test windows never start a real helper.
    internal Func<bool> HasDisplayDriver { get; init; } = () => false;
    internal Func<bool, Task<IDisplayLink>> StartDisplay { get; init; } = async setup => await DisplayLink.Start(setup);
    internal bool CanPrepareDisplay => call == null && !configuringDisplay && !busy && !StandaloneHome && target != null;
    private bool attemptedDisplay;
    private int displayGeneration;

    private void ConfigureDisplay()
    {
        RefreshDisplay();
        if (display != null || configuringDisplay || attemptedDisplay || call != null) return;
        try
        {
            if (HasDisplayDriver()) _ = EnableDisplay(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Notice("無法驗證顯示器驅動，仍可使用一般遠端桌面。", true);
        }
    }

    private void RefreshDisplay()
    {
        IdleOptions.IsEnabled = call is not { Viewer: false };
        RefreshSharing();
    }

    private void StopDisplay()
    {
        displayGeneration++;
        attemptedDisplay = false;
        display?.Dispose();
        display = null;
    }

    private async void PrepareDisplay()
    {
        if (!CanPrepareDisplay || display is { Failed: false }) return;
        await Run(async () =>
        {
            if (!ConfirmAction("準備虛擬顯示器驅動？\n\n需要管理員權限。首次使用會從 GitHub 下載 Virtual Display Driver 26.12.3（SignPath Foundation 簽署）並加入 Windows 驅動程式庫。驅動會保留在電腦上。\n\n僅在分享且沒有螢幕時建立顯示器。切換時可能短暫閃屏或改變視窗位置。")) return;
            StopDisplay();
            await EnableDisplay(true);
        }, "準備虛擬顯示器…");
    }

    private async Task EnableDisplay(bool setup)
    {
        configuringDisplay = attemptedDisplay = true;
        var generation = displayGeneration;
        try
        {
            var link = await StartDisplay(setup);
            if (generation != displayGeneration || call != null)
            {
                link.Dispose();
                return;
            }
            display = link;
            if (setup) Notice("虛擬顯示器驅動已就緒。");
        }
        catch (ClientError error) { Notice(error.Message, true); }
        catch { Notice("虛擬顯示器尚未就緒，請確認 Windows 已授權。仍可使用一般遠端桌面。", true); }
        finally
        {
            configuringDisplay = false;
            RefreshDisplay();
            if (generation != displayGeneration && (OnHome || AcceptPersonalControl)) ConfigureDisplay();
        }
    }
}
