using System.Windows;
using static MyLink.StartupSettings;

namespace MyLink;

public partial class MainWindow
{
    internal StartupSettings LaunchSettings { get; init; } = StartupSettings.Current;
    private bool launchToTray, shortcutAvailable;
    private bool initialActivation, initialTaskbar;

    // Let WPF create and load the real dashboard so all three listeners follow
    // the same lifecycle as a manual launch. Avoid taking focus at sign-in.
    internal void PrepareLaunch(bool setup)
    {
        if (setup || !LaunchSettings.Minimize) return;
        launchToTray = true;
        initialActivation = ShowActivated;
        initialTaskbar = ShowInTaskbar;
        ShowActivated = ShowInTaskbar = false;
        Opacity = 0;
        Loaded += MinimizeOnLaunch;
    }

    private void MinimizeOnLaunch(object sender, RoutedEventArgs e)
    {
        Loaded -= MinimizeOnLaunch;
        if (!launchToTray) return;
        WindowState = WindowState.Minimized;
        if (InTray) Hide();
        else RestoreWindow();
    }

    private void RestoreLaunchState()
    {
        if (!launchToTray) return;
        launchToTray = false;
        ShowActivated = initialActivation;
        ShowInTaskbar = initialTaskbar;
        Opacity = 1;
    }

    private void LoadLaunchSettings(string? failure = null)
    {
        var state = LaunchSettings.Status();
        AutoStart.IsChecked = state == Registration.Enabled;
        StartInTray.IsChecked = LaunchSettings.Minimize;
        bool free = call == null && !savingIp && IpSetup.Visibility != Visibility.Visible;
        shortcutAvailable = state is Registration.Enabled or Registration.None;
        AutoStart.IsEnabled = free && shortcutAvailable;
        StartInTray.IsEnabled = free;
        LaunchNotice.Text = failure ?? (state switch
        {
            Registration.Conflict => "啟動資料夾有其他同名捷徑，未變更該檔案。",
            Registration.Unavailable => "無法存取 Windows 啟動資料夾或捷徑。",
            _ when call != null => "請先結束遠端連線，再變更啟動設定。",
            _ => ""
        });
        LaunchNotice.Visibility = VisibleIf(LaunchNotice.Text.Length > 0);
    }

    private void ChangeLaunchSetting(object sender, RoutedEventArgs e)
    {
        if (FeatureMenu.Visibility != Visibility.Visible || call != null || savingIp ||
            IpSetup.Visibility == Visibility.Visible) { LoadLaunchSettings(); return; }
        try
        {
            if (sender == AutoStart) LaunchSettings.SetEnabled(AutoStart.IsChecked == true);
            else if (sender == StartInTray) LaunchSettings.SetMinimize(StartInTray.IsChecked == true);
            LoadLaunchSettings();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LoadLaunchSettings("無法儲存啟動設定，請檢查資料夾權限後再試。");
        }
    }
}
