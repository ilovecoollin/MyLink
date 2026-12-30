using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace MyLink;

public partial class MainWindow
{
    private ConnectionFeatures Features => QuickIdentity.Features;
    private bool idEnabled = true, ipEnabled, savingIp, featuresReady;
    private bool MenuOpen => FeatureMenu.Visibility == Visibility.Visible;
    private bool ConnectionPage => DevicesPage.Visibility == Visibility.Visible ||
        WelcomePage.Visibility == Visibility.Visible || AddressPage.Visibility == Visibility.Visible;
    private bool preferIpDial;
    private bool IpInput => ipEnabled && (!idEnabled || IpTarget.LooksLikeIp(AssistInput.Text) ||
        (preferIpDial && AssistInput.Text.Length == 0));
    private string? oldDestination;
    private readonly DispatcherTimer ipRefresh = new() { Interval = TimeSpan.FromSeconds(5) };

    private void InitializeFeatures()
    {
        if (featuresReady) return;
        try
        {
            var s = Features.Value;
            featuresReady = true;
            idEnabled = s.Id;
            ipEnabled = s.Ip;
            ipRefresh.Tick += (_, _) => RefreshListeners();
            RefreshListeners();
        }
        catch
        {
            featuresReady = idEnabled = ipEnabled = false;
            StopIpReceiver(failed: true);
            FeatureButton.IsEnabled = false;
            FeatureButton.ToolTip = "無法讀取本機功能設定。ID 連線和 IP 直連已停用。";
        }
    }

    private void RefreshButtons()
    {
        bool free = call == null && invitation == null && ipDial == null && !EditingAccess;
        AssistSwitch.Visibility = VisibleIf(!QuickMode && ConnectionPage && idEnabled);
        IpSwitch.Visibility = VisibleIf(!QuickMode && ConnectionPage && ipEnabled);
        IpSwitch.IsEnabled = free;
        IpHostButton.Visibility = VisibleIf(!QuickMode && ConnectionPage && ipEnabled &&
            featuresReady && Features.Value.Receiver != null);
        if (!QuickMode) return;
        IdCard.Visibility = VisibleIf(idEnabled);
        IpCard.Visibility = VisibleIf(ipEnabled);
        ConnectionHeading.Text = ConnectionCaption.Text = !ipEnabled ? "ID 連線" :
            idEnabled ? "ID 連線與 IP 直連" : "IP 直連";
        ConnectionGuide.Text = !ipEnabled ? "免登入、免部署。請先核對雙方 ID。無人值守可控制鍵鼠，預設分享系統聲音。請勿把密碼交給陌生人。" :
            "IP 直連可離線使用。請先核對對方位址，勿將密碼交給陌生人。連入後可控制鍵鼠，預設分享系統聲音。";
        ConnectionNote.Text = !idEnabled ? "IP 直連只使用私有網路，不會改用雲端中繼。" :
            "ID 連線需要 ID 中心，切回「管理模式」會停止接收 ID 連線。" +
            (ipEnabled ? "IP 直連獨立運作，不會改用雲端中繼。" : "無法直連時會透過 Cloudflare 中繼加密資料。");
        DialLabel.Text = !ipEnabled ? "對方的裝置 ID" : idEnabled ? "對方的裝置 ID 或 IP 位址" : "對方的 IP 位址";
        System.Windows.Automation.AutomationProperties.SetName(AssistInput, DialLabel.Text);
        AssistState.Text = !idEnabled ? "本機網路" : CanAssist ? "●  已連線" : ipEnabled ? "ID 連線中…" : "連線中…";
        DialAssist.IsEnabled = free && (IpInput || CanAssist);
        UseAccess.Visibility = VisibleIf(!IpInput);
        IpPasswordLabel.Visibility = VisibleIf(IpInput);
        if (IpInput) AssistHint.Text = "輸入私有 IP 或 IP:連接埠，使用對方的 IP 直連密碼。共用帳戶請勿記住密碼。";
    }

    private void DestinationChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (AccessPassword == null || !QuickMode) return;
        if (oldDestination != AssistInput.Text)
        {
            oldDestination = AssistInput.Text;
            if (IpInput && ipDial == null && call == null) AssistInfo.Text = "";
            RefreshAccessChoice();
        }
        RefreshButtons();
    }

    private void EnterIp(object sender, RoutedEventArgs e)
    {
        if (!ipEnabled || !IpSwitch.IsVisible) return;
        preferIpDial = true;
        EnterAssist();
        if (QuickMode) { AssistInput.Focus(); AssistInput.BringIntoView(); }
        else preferIpDial = false;
    }

    private void OpenFeatures(object sender, RoutedEventArgs e)
    {
        if (busy || !featuresReady || invitation != null || EditingAccess || ipDial != null ||
            (!QuickMode && !ConnectionPage)) { Notice("請先完成目前操作再開啟功能表。", true); return; }
        FeatureStatus.Text = "";
        FeatureMenu.Visibility = Visibility.Visible;
        Dashboard.IsEnabled = false;
        RefreshListeners();
        FeatureScroll.ScrollToTop();
        CloseMenu.Focus();
    }

    private void FeatureKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseFeatures(sender, e);
    }

    private void CloseFeatures(object sender, RoutedEventArgs e)
    {
        if (savingIp) return;
        ResetIpEditor();
        FeatureMenu.Visibility = Visibility.Collapsed;
        Dashboard.IsEnabled = true;
        FeatureButton.Focus();
    }

    private void RefreshFeatures()
    {
        if (!featuresReady) return;
        var r = Features.Value.Receiver;
        bool editing = IpSetup.Visibility == Visibility.Visible;
        IdFeature.IsChecked = idEnabled;
        IpFeature.IsChecked = ipEnabled;
        ReceiveIp.IsChecked = r != null;
        ListenerInfo.Visibility = VisibleIf(!editing);
        IdFeature.IsEnabled = !savingIp && !editing && call == null;
        IpFeature.IsEnabled = !savingIp && !editing && (call == null || call.Ip != null);
        IpOptions.Visibility = VisibleIf(ipEnabled);
        ReceiveIp.IsEnabled = !savingIp && !editing && (call == null || call is { Ip:not null, Viewer:false });
        EditIp.Visibility = VisibleIf(!editing && r != null);
        EditIp.IsEnabled = call == null;
        CloseMenu.IsEnabled = IpSetup.IsEnabled = !savingIp;
        RefreshButtons();
    }

    private void FeatureClick(object sender, RoutedEventArgs e)
    {
        if (savingIp || !MenuOpen || ipDial != null || invitation != null ||
            call != null && (call.Ip == null || sender == IdFeature)) { RefreshFeatures(); return; }
        bool id = IdFeature.IsChecked == true, ip = IpFeature.IsChecked == true;
        var settings = Features.Value;
        if (!SaveFeatures(settings with { Id = id, Ip = ip, Receiver = ip ? settings.Receiver : null })) return;
        bool restart = idEnabled != id;
        idEnabled = id;
        ipEnabled = ip;
        if (!id) registration?.Cancel();
        if (!ip) StopIpReceiver();
        if (QuickMode && restart)
        {
            LeaveAssist();
            if (id || ip) EnterAssist();
        }
        else if (QuickMode)
        {
            AssistInput.Clear();
            RefreshAccessChoice();
            RefreshAssist();
        }
        RefreshListeners();
        RefreshRecent();
    }

    private bool SaveFeatures(FeatureState state)
    {
        try { Features.Save(state); FeatureStatus.Text = ""; return true; }
        catch
        {
            if (state.Receiver == null && Features.Value.Receiver != null) StopIpReceiver(failed: true);
            FeatureStatus.Text = "無法儲存，請確認本機寫入權限。若要停止接收，請關閉程式。";
            RefreshFeatures();
            return false;
        }
    }

    private void ReceiveIpClick(object sender, RoutedEventArgs e)
    {
        if (ReceiveIp.IsChecked == true) { EditIpClick(sender, e); return; }
        if (SaveFeatures(Features.Value with { Receiver = null }))
        {
            StopIpReceiver();
            RefreshListeners();
        }
    }

    private void EditIpClick(object sender, RoutedEventArgs e)
    {
        if (!MenuOpen || !ipEnabled || call != null || savingIp) return;
        FeatureStatus.Text = "";
        IpSetup.Visibility = Visibility.Visible;
        IpPort.Text = (Features.Value.Receiver?.Port ?? IpTarget.DefaultPort).ToString();
        RefreshFeatures();
        NewIpPassword.Focus();
        Dispatcher.InvokeAsync(FeatureScroll.ScrollToEnd, DispatcherPriority.Background);
    }

    private void ResetIpEditor()
    {
        NewIpPassword.Clear();
        RepeatIpPassword.Clear();
        IpSetup.Visibility = Visibility.Collapsed;
    }

    private void CancelIpClick(object sender, RoutedEventArgs e)
    {
        if (savingIp) return;
        ResetIpEditor();
        FeatureStatus.Text = "";
        RefreshFeatures();
    }

    private async void SaveIpClick(object sender, RoutedEventArgs e)
    {
        if (!IpSetup.IsVisible || !ipEnabled || savingIp || call != null || ipDial != null) return;
        var password = NewIpPassword.Password;
        if (!AssistPassword.Valid(password))
            FeatureStatus.Text = "密碼至少 8 碼，需包含大寫英文字母及符號。";
        else if (password != RepeatIpPassword.Password) FeatureStatus.Text = "兩次輸入的密碼不同。";
        else if (!int.TryParse(IpPort.Text, out int port) || port is < 1024 or > 65535)
            FeatureStatus.Text = "連接埠請輸入 1024 到 65535。";
        else
        {
            savingIp = true;
            RefreshFeatures();
            var previous = Features.Value.Receiver?.Certificate ?? Features.Value.InactiveCertificate;
            try
            {
                FeatureStatus.Text = "正在保護密碼…";
                var next = await Task.Run(() => IpReceiver.Create(password, port, previous));
                if (!MenuOpen || call != null || !IsLoaded) return;
                if (SaveFeatures(Features.Value with { Receiver = next, Failures = 0, Until = 0 }))
                {
                    StopIpReceiver();
                    ResetIpEditor();
                    RefreshListeners();
                }
            }
            catch { FeatureStatus.Text = "無法建立本機憑證或儲存密碼。請檢查 Windows 帳戶權限。"; }
            finally { savingIp = false; RefreshFeatures(); }
        }
        if (MenuOpen) FeatureScroll.ScrollToEnd();
    }

    private void CopyIp(object sender, RoutedEventArgs e)
    {
        if (IpList.SelectedItem is not string address) return;
        try { Clipboard.SetText(address); FeatureStatus.Text = "已複製連線位址。"; }
        catch { FeatureStatus.Text = "無法使用剪貼簿。"; }
    }
}
