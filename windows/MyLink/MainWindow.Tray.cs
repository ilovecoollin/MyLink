using System.Runtime.InteropServices;
using System.Windows;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace MyLink;

public partial class MainWindow
{
    private Forms.NotifyIcon? tray;
    private Drawing.Icon? normalIcon, sharingIcon;
    private WindowState restoreState = WindowState.Normal;
    internal bool InTray => tray?.Visible == true && WindowState == WindowState.Minimized;
    internal Forms.ToolStripItem? TrayStopControl { get; private set; }
    internal Forms.ToolStripItem? TrayStopSound { get; private set; }

    // The tray stays available even when the dashboard is hidden. Never make
    // sharing depend on a topmost window over the user's desktop.
    internal bool HostControlsAvailable => tray?.Visible == true &&
        TrayStopControl is { Available: true, Enabled: true } && SharingPanel.Visibility == Visibility.Visible;

    private void StopControlClick(object sender, RoutedEventArgs e) => StopSharing();
    private void StopSoundClick(object sender, RoutedEventArgs e) => StopSharingSound();
    private void MinimizeSharingClick(object sender, RoutedEventArgs e)
    {
        if (call is { Viewer: false } && HostControlsAvailable) WindowState = WindowState.Minimized;
    }

    private void StopSharing()
    {
        if (call is { Viewer: false }) EndDesktop();
    }

    private void StopSharingSound()
    {
        if (call is { Viewer: false } current) BlockSound(current);
    }

    private void RefreshSharing()
    {
        if (call is not { Viewer: false } current)
        {
            if (SharingPanel.Visibility != Visibility.Visible) return;
            SharingPanel.Visibility = StopSound.Visibility = Visibility.Collapsed;
            SharingLabel.Text = "";
            SharingLabel.ToolTip = StopSound.ToolTip = null;
        }
        else
        {
            var audio = current.Sound != null;
            var label = audio ? "分享桌面與聲音中" : "分享桌面中";
            if (current.Ip != null) label = "IP 直連 · " + label;
            else if (current.Once) label = "一次性密碼 · " + label;
            else if (current.PasswordAccess) label = "無人值守 · " + label;
            if (display is { Active: true, Failed: false }) label += " · 虛擬顯示器";
            label += $" · {current.Peer.Name} " + (current.ViewOnly ? "正在觀看本機" : "正在控制本機");
            StopControl.Content = current.ViewOnly ? "停止分享" : "停止控制";
            if (SharingLabel.Text == label) return;
            SharingLabel.ToolTip = SharingLabel.Text = label;
            SharingPanel.Visibility = Visibility.Visible;
            StopSound.Visibility = VisibleIf(audio);
            if (!audio) StopSound.ToolTip = null;
        }
        UpdateTray();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState != WindowState.Minimized) restoreState = WindowState;
        UpdateTray();
        if (WindowState == WindowState.Minimized) Hide();
    }

    private void UpdateTray()
    {
        bool sharing = SharingPanel.Visibility == Visibility.Visible;
        bool visible = sharing || WindowState == WindowState.Minimized;
        if (tray == null)
        {
            if (!visible) return;
            normalIcon = new Drawing.Icon(typeof(MainWindow), "MyLink.ico");
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("開啟 MyLink", null, (_, _) => RestoreWindow());
            TrayStopSound = menu.Items.Add("停止分享聲音", null, (_, _) => StopSharingSound());
            TrayStopControl = menu.Items.Add("停止控制", null, (_, _) => StopSharing());
            menu.Items.Add("結束 MyLink", null, (_, _) =>
            {
                // Keep cancellation and the unsaved administrator key prompt reachable.
                if (busy || KeyPage.Visibility == Visibility.Visible) RestoreWindow();
                Close();
            });
            tray = new Forms.NotifyIcon { ContextMenuStrip = menu };
            tray.MouseClick += (_, args) =>
            {
                if (args.Button == Forms.MouseButtons.Left) RestoreWindow();
            };
        }
        TrayStopControl!.Available = sharing;
        TrayStopControl.Text = call?.ViewOnly == true ? "停止分享" : "停止控制";
        TrayStopSound!.Available = sharing && StopSound.Visibility == Visibility.Visible;
        var text = sharing ? "MyLink · " + SharingLabel.Text : "MyLink Personal";
        tray.Text = text.Length <= 127 ? text : text[..125] + "…";
        tray.Icon = sharing ? sharingIcon ??= SharingIcon(normalIcon!) : normalIcon;
        tray.Visible = visible;
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);

    private static Drawing.Icon SharingIcon(Drawing.Icon source)
    {
        using var image = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(image))
        {
            g.DrawIcon(source, new Drawing.Rectangle(0, 0, 32, 32));
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.FillEllipse(Drawing.Brushes.White, 15, 15, 17, 17);
            g.FillEllipse(Drawing.Brushes.Crimson, 17, 17, 13, 13);
        }
        var handle = image.GetHicon();
        try { return (Drawing.Icon)Drawing.Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    internal void RestoreWindow()
    {
        RestoreLaunchState();
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = restoreState;
        if (ShowActivated) Activate();
    }

    private void DisposeTray()
    {
        if (tray == null) return;
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        normalIcon?.Dispose();
        sharingIcon?.Dispose();
        tray = null;
    }
}
