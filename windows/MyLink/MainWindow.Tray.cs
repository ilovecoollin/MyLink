using System.Windows;
using Forms = System.Windows.Forms;

namespace MyLink;

public partial class MainWindow
{
    private Forms.NotifyIcon? tray;
    private WindowState restoreState = WindowState.Normal;
    internal bool InTray => tray?.Visible == true;

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState != WindowState.Minimized)
        {
            restoreState = WindowState;
            return;
        }
        if (tray == null)
        {
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("開啟 MyLink", null, (_, _) => RestoreWindow());
            menu.Items.Add("結束 MyLink", null, (_, _) =>
            {
                // Keep cancellation and the unsaved administrator key prompt reachable.
                if (busy || KeyPage.Visibility == Visibility.Visible) RestoreWindow();
                Close();
            });
            tray = new Forms.NotifyIcon
            {
                Icon = new System.Drawing.Icon(typeof(MainWindow), "MyLink.ico"),
                Text = "MyLink Personal",
                ContextMenuStrip = menu
            };
            tray.MouseClick += (_, args) =>
            {
                if (args.Button == Forms.MouseButtons.Left) RestoreWindow();
            };
        }
        tray.Visible = true;
        Hide();
    }

    internal void RestoreWindow()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = restoreState;
        if (tray != null) tray.Visible = false;
        if (ShowActivated) Activate();
    }

    private void DisposeTray()
    {
        if (tray == null) return;
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Icon?.Dispose();
        tray.Dispose();
        tray = null;
    }
}
