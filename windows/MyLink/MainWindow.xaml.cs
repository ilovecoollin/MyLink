using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace MyLink;

public partial class MainWindow : Window
{
    private readonly ProfileStore store;
    private readonly DeploymentWizard wizard;
    private readonly Action<Uri> launch;
    private readonly Func<string, PersonalService> open;
    private Profile? saved, target;
    private DirectoryState? directory;
    private PersonalService service = null!;
    private CancellationTokenSource? live;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Pairing? pairing;
    private string? pendingName, verifiedAddress;
    private const string PairExpired = "配對碼已過期，請重新產生。";
    private bool busy, corrupt, synced;
    private bool emailEnabled;
    private CancellationTokenSource? emailPending;
    private Entry Mode => EmailOption.IsChecked == true ? Entry.Email : CreateOption.IsChecked == true ? Entry.Create :
        LoginOption.IsChecked == true ? Entry.Login : Entry.Join;

    public MainWindow() : this(ProfileStore.Default, address => new PersonalService(Profile.Parse(address)))
    {
        QuickIdentity = AssistIdentity.Default;
        registerNumber = true;
        HasDisplayDriver = DisplayDriver.Staged;
        PrepareLaunch(App.ShowDashboard);
        Loaded += FirstLoad;
    }

    internal MainWindow(ProfileStore store, Func<string, PersonalService> open,
        DeploymentWizard? wizard = null, Action<Uri>? launch = null)
    {
        this.store = store;
        QuickIdentity = store.Companion;
        this.open = open;
        this.wizard = wizard ?? new DeploymentWizard(Path.Combine(AppContext.BaseDirectory, "Deploy"));
        this.launch = launch ?? (uri => Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose());
        InitializeComponent();
        Dashboard.SizeChanged += (_, e) =>
            BrandSuffix.Visibility = VisibleIf(e.NewSize.Width >= 890 || AccountBanner.Visibility != Visibility.Visible);
        // Use a software-backed surface for this small dashboard. A tooltip is a
        // separate HWND and can otherwise show fresh text over a stale GPU frame.
        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is HwndSource { CompositionTarget: { } surface })
                surface.RenderMode = RenderMode.SoftwareOnly;
        };
        if (this.wizard.Available)
        {
            SetupButton.Visibility = ManageButton.Visibility = Visibility.Visible;
            SetupNote.Text = "可在瀏覽器建立個人服務。部署期間請保持 MyLink 開啟，驗證成功後會自動填入網址。";
            this.wizard.Verified += DeploymentReady;
        }
        else NewServiceButton.Tag = "此版本未包含部署精靈。請使用 MyLink 完整安裝檔。";
        Icon = (ImageSource)Resources["Mark"];
        timer.Tick += (_, _) => UpdateClock();
        Closed += (_, _) => codeClock.Stop();
        VersionLabel.Text = "Windows   /   v" + SoftwareUpdate.Current;
        Closing += (_, e) =>
        {
            if (updateStop != null)
            {
                e.Cancel = true;
                closeAfterPause = true;
                PauseUpdate();
                return;
            }
            if (emailPending != null) emailPending.Cancel();
            if (busy || savingIp || (KeyPage.Visibility == Visibility.Visible &&
                !ConfirmAction("關閉後無法再次顯示管理者金鑰。確定已保存並關閉？"))) e.Cancel = true;
        };
        Closed += (_, _) => { updateTimer.Stop(); CancelRestore(); CloseIp(); StopAssistService(); this.wizard.Dispose(); Stop(); DisposeTray(); };
    }

    private async void FirstLoad(object sender, RoutedEventArgs e)
    {
        Loaded -= FirstLoad;
        InitializeFeatures();
        BeginUpdates();
        await Start(App.OpenSetup, quickStart: true);
    }

    private async void SetupClick(object sender, RoutedEventArgs e)
    {
        if (sender == NewServiceButton && wizard.Available) Settings();
        await OpenWizard();
    }

    private Task OpenWizard() => Run(async () =>
    {
        var uri = await wizard.Start();
        try { launch(uri); }
        catch { throw new ClientError("無法開啟瀏覽器。請檢查 Windows 預設瀏覽器後重試。"); }
        Notice("請在瀏覽器完成部署，並保持 MyLink 開啟。可先選「只做本機演練」。");
    }, wizard.Installed ? "開啟部署精靈中…" : "正在準備本機部署精靈，請稍候…");

    internal void DeploymentReady(string address)
    {
        if (saved == null && !corrupt) verifiedAddress = address;
        if (busy || AddressPage.Visibility != Visibility.Visible) return;
        if (string.IsNullOrWhiteSpace(AddressBox.Text)) AddressBox.Text = address;
        Notice(AddressBox.Text == address
            ? "部署驗證成功。請按「檢查網址」，確認服務後即可登入。"
            : "部署驗證成功。若要切換服務，請貼上精靈顯示的新網址。");
    }

    private bool ConfirmAction(string text) => MessageBox.Show(this, text, "MyLink Personal",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void Notice(string text = "", bool warning = false)
    {
        Message.Text = text;
        Banner.Visibility = VisibleIf(text.Length > 0);
        Banner.Background = warning ? Brushes.MistyRose : Brushes.AliceBlue;
        Message.Foreground = warning ? Brushes.Maroon : Brushes.MidnightBlue;
    }

    private static string Explain(Exception ex) => ex switch
    {
        ClientError error => error.Message,
        JsonException => "無法辨識此服務的回應，請核對個人網址。",
        IOException or CryptographicException or UnauthorizedAccessException => "無法讀寫本機設定，請檢查 Windows 使用者與儲存空間。",
        _ => "連線未完成，請檢查網址與網路後重試。"
    };

    private async Task Run(Func<Task> action, string message = "處理中…")
    {
        if (busy) return;
        busy = true;
        Body.IsEnabled = false;
        Notice(message);
        try
        {
            await action();
            if (Message.Text == message) Notice();
        }
        catch (ClientError ex) when (ex.Status == 401 && DevicesPage.Visibility == Visibility.Visible)
        {
            Expired(ex.Message);
        }
        catch (Exception ex) { Notice(Explain(ex), true); }
        finally { Body.IsEnabled = true; busy = false; }
    }

    private static Visibility VisibleIf(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;

    private void RefreshAccountHeader()
    {
        bool devices = !StandaloneHome && DevicesPage.Visibility == Visibility.Visible;
        bool showAccount = !StandaloneHome && directory != null &&
            (devices || CollabPage.Visibility == Visibility.Visible);
        AccountActions.Visibility = VisibleIf(devices);
        Section.Visibility = SideTitle.Visibility = VisibleIf(!StandaloneHome && !showAccount);
        AccountBanner.Visibility = VisibleIf(showAccount);
        BrandSuffix.Visibility = VisibleIf(!showAccount || Dashboard.ActualWidth >= 890);
        AccountRole.Text = showAccount ? (directory!.Owner ? "管理者" : "已配對裝置") : "";
        AccountName.Text = showAccount ? directory!.Workspace : "";
    }

    private void Page(StackPanel panel)
    {
        if (panel != DevicesPage)
        {
            CloseAlias();
            EndDesktop();
            if (OnHome) ClearDial();
        }
        StandaloneHome = false;
        foreach (var page in new[] { WelcomePage, AddressPage, AuthPage, KeyPage, DevicesPage, CollabPage })
            page.Visibility = VisibleIf(page == panel);
        ShowMode();
    }

    private void Connection(string text, bool connected = false)
    {
        Status.Text = text;
        Dot.Fill = connected ? Brushes.SeaGreen : Brushes.SlateGray;
        synced = connected;
        StatusPill.ToolTip = connected ? "管理服務已連線" : "管理服務 · " + text;
        if (!connected && call is { Quick:false, Ip:null }) EndDesktop(false, outcome: LostLink);
    }

    private void Stop()
    {
        CancelRestore();
        if (invitation != null) CancelInvitation("已取消連線請求。");
        ipDial?.Cancel();
        EndDesktop();
        StopDisplay();
        CloseAlias();
        IdleOptions.Visibility = Visibility.Collapsed;
        ResetCollaboration();
        live?.Cancel();
        live?.Dispose();
        live = null;
        pendingName = null;
        HidePair();
        RenameForm.Visibility = Visibility.Collapsed;
        directory = null;
        Rows.ItemsSource = null;
        favoritesOnly = false;
        filterGroup = null;
        GroupFilter.ItemsSource = null;
        SecretBox.Clear();
        OwnerKey.Clear();
        target = null;
        Connection("尚未連線");
    }

    internal async Task Start(bool openSetup = false, bool quickStart = false)
    {
        InitializeFeatures();
        Profile? profile;
        try { profile = store.Read(); }
        catch
        {
            corrupt = true;
            StartAssistService();
            Settings();
            Notice("無法解開已儲存的設定。請使用原 Windows 帳戶，或清除本機設定後重新配對。", true);
            return;
        }
        if (quickStart && !openSetup && (ipEnabled || idEnabled))
        {
            StartHome(profile);
            return;
        }
        StartAssistService();
        if (profile == null && !openSetup) { Welcome(); return; }
        await ResumeProfile(profile);
        if (openSetup) await OpenWizard();
    }

    internal void StartHome(Profile? profile)
    {
        InitializeFeatures();
        StartAssistService();
        saved = profile;
        if (profile == null) Welcome();
        else Settings();
        EnterAssist();
        // Never wait for the management service before enabling offline IP.
        if (profile?.Session != null) _ = RestoreManagement(profile);
    }

    private CancellationTokenSource? restoring;

    private void CancelRestore()
    {
        restoring?.Cancel();
        restoring = null;
    }

    private async Task RestoreManagement(Profile profile)
    {
        using var attempt = new CancellationTokenSource();
        restoring = attempt;
        try
        {
            while (!attempt.IsCancellationRequested)
            {
                ManagementHint.Text = "正在連線到管理服務…";
                var ct = attempt.Token;
                PersonalService client;
                ServiceInfo info;
                DirectoryState state;
                try
                {
                    client = open(profile.Address);
                    info = await client.Inspect(profile, ct);
                    state = await client.Me(profile, ct);
                }
                catch (ClientError ex) when (ex.Status == 401)
                {
                    if (!ct.IsCancellationRequested) ManagementHint.Text = "登入已失效，請按「管理模式」重新登入。";
                    return;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (ct.IsCancellationRequested) return;
                    ManagementHint.Text = "管理服務暫時無法連線，30 秒後重試。";
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    continue;
                }
                if (ct.IsCancellationRequested || !StandaloneHome || saved != profile) return;
                service = client;
                target = profile;
                emailEnabled = info.EmailLogin;
                ShowDevices(state);
                return;
            }
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
        finally { if (restoring == attempt) restoring = null; }
    }

    internal async Task ResumeProfile(Profile? profile)
    {
        saved = profile;
        Settings();
        if (profile != null) await Connect(profile.Address);
    }

    private void Welcome()
    {
        Stop();
        Page(WelcomePage);
        ManagementHint.Text = "管理自己的電腦、登入或建立個人服務。";
        Section.Text = "首次使用";
        SideTitle.Text = "連結你的電腦";
        SideNote.Text = "每個人只需部署一次。換到另一台電腦時，使用原本的服務網址就能登入。";
    }

    private void BackToWelcome(object sender, RoutedEventArgs e) => Welcome();

    private void Settings()
    {
        Stop();
        Page(AddressPage);
        AddressBox.Text = saved?.Address ?? verifiedAddress ?? "";
        WelcomeBackButton.Visibility = VisibleIf(saved == null && !corrupt);
        InspectButton.IsEnabled = !corrupt;
        ResumeButton.Visibility = VisibleIf(saved != null);
        ForgetButton.Visibility = VisibleIf(saved != null || corrupt);
        ManagementHint.Text = saved == null ? "管理自己的電腦、登入或建立個人服務。" : "開啟設定以繼續登入管理服務。";
        Section.Text = "個人服務";
        SideTitle.Text = saved == null ? "連結你的電腦" : "設定服務";
        SideNote.Text = saved == null
            ? "每台電腦都使用同一個個人網址。完成配對後，就能在這裡看見彼此的連線狀態。"
            : "原連線已中斷。新服務登入成功後才會替換設定並嘗試登出原服務。";
        DeviceBox.Clear();
        WorkspaceBox.Clear();
        Laptop.IsChecked = false;
    }

    private void Change(object sender, RoutedEventArgs e) => NavigateAway("更換個人網址", Settings);
    private async void Resume(object sender, RoutedEventArgs e) => await Connect(saved!.Address);
    private async void CheckAddress(object sender, RoutedEventArgs e) => await Connect(AddressBox.Text);

    private Task Connect(string address) => Run(async () =>
    {
        service = open(address);
        var previous = saved?.Address == service.Address ? saved : null;
        var info = await service.Inspect(previous);
        emailEnabled = info.EmailLogin;
        target = previous ?? new Profile(service.Address, info.Instance);
        if (target.Session != null)
        {
            try
            {
                ShowDevices(await service.Me(target));
                return;
            }
            catch (ClientError ex) when (ex.Status == 401) { Expired(ex.Message); return; }
        }
        Auth(info.Registration == true, previous != null);
    }, "正在核對服務…");

    private void Auth(bool registration, bool known)
    {
        Page(AuthPage);
        SideTitle.Text = "確認這台電腦";
        SideNote.Text = "只在自己的 Windows 帳戶登入。程式會記住服務與登入狀態，不會儲存管理者金鑰或配對碼。";
        VerifiedUrl.Text = target!.Address;
        EmailOption.Visibility = VisibleIf(emailEnabled && !registration);
        EmailBox.Clear();
        Confirm.IsChecked = known;
        Confirm.Visibility = VisibleIf(!known);
        EnterButton.IsEnabled = known;
        CreateOption.Visibility = VisibleIf(registration);
        (registration ? CreateOption : emailEnabled ? EmailOption : JoinOption).IsChecked = true;
        UpdateMode();
    }

    private void CanEnter(object sender, RoutedEventArgs e) => EnterButton.IsEnabled = Confirm.IsChecked == true;
    private void ModeChanged(object sender, RoutedEventArgs e) => UpdateMode();

    private void UpdateMode()
    {
        SecretBox.Clear();
        WorkspaceField.Visibility = VisibleIf(Mode == Entry.Create);
        SecretBox.Visibility = VisibleIf(Mode != Entry.Email);
        EmailBox.Visibility = VisibleIf(Mode == Entry.Email);
        (SecretLabel.Text, Hint.Text, EnterButton.Content) = Mode switch
        {
            Entry.Email => ("Cloudflare 登入 Email", service.SupportsDesktop ?
                "這次登入會啟用雙向遠端桌面。請只在自己的電腦上登入，之後雙擊圖示即可連線。" : "請輸入部署服務時使用的信箱。點開信中連結核准後，這台電腦就會自動加入。", "寄送登入連結"),
            Entry.Create => ("一次性啟用碼", service.SupportsDesktop ?
                "貼上部署精靈產生的啟用碼。此電腦將可與同一信箱登入的電腦互相操作桌面，請只在自己的電腦上啟用。" : "貼上部署精靈產生的 mlp_ 啟用碼。", "建立帳號並啟用"),
            Entry.Login => ("管理者登入金鑰", "貼上首次建立帳號時保存的 ml1_ 金鑰。", "登入並註冊本機"),
            _ => ("五分鐘配對碼", emailEnabled ? "請在管理者裝置按「備用配對碼」取得 16 碼。" : "請在管理者裝置按「新增裝置」取得 16 碼。", "配對這台電腦")
        };
    }

    private void CancelEmail(object sender,RoutedEventArgs e) => emailPending?.Cancel();

    private async Task<(Profile Profile,DirectoryState State)> JoinByEmail(Profile profile,string kind)
    {
        using var source = new CancellationTokenSource();
        emailPending = source;
        CancelEmailButton.Visibility = Visibility.Visible;
        try
        {
            return await service.EmailLogin(profile, EmailBox.Text, DeviceBox.Text, kind,
                () => Notice("已寄出登入信，請在 10 分鐘內開啟信中連結，核對電腦名稱並確認。此視窗會自動更新。"),source.Token);
        }
        finally
        {
            emailPending=null;
            CancelEmailButton.Visibility = Visibility.Collapsed;
            Notice();
        }
    }

    private async void SignIn(object sender, RoutedEventArgs e)
    {
        if (Confirm.IsChecked != true || target == null) return;
        await Run(async () =>
        {
            var old = saved;
            var secret = SecretBox.Password;
            SecretBox.Clear();
            string kind = Laptop.IsChecked == true ? "laptop" : "desktop";
            var (profile, state) = Mode == Entry.Email ? await JoinByEmail(target,kind) :
                await service.SignIn(target, Mode, DeviceBox.Text, kind, secret, WorkspaceBox.Text);
            profile = profile with { PauseDesktop = false }; // A new sign-in includes explicit control consent.
            EmailBox.Clear();
            // Never hide a newly issued key if a disk write fails after successful activation.
            target = profile;
            directory = state with { LoginKey = null };
            if (state.LoginKey != null)
            {
                Page(KeyPage);
                OwnerKey.Text = state.LoginKey;
            }
            else ShowDevices(state);
            try { store.Save(profile); saved = profile; verifiedAddress = null; }
            catch
            {
                Notice("已登入，但無法儲存本機設定，請先保存金鑰。關閉後須重新登入。", true);
                return;
            }
            if (old?.Session != null && old.Address != profile.Address)
            {
                try { await open(old.Address).Logout(old); }
                catch { Notice("已切換服務。原服務未能確認登出，請在原服務的管理者清單移除此裝置。", true); }
            }
        }, "正在登入…");
    }

    private void Acknowledge(object sender, RoutedEventArgs e)
    {
        OwnerKey.Clear();
        ShowDevices(directory!);
    }

    private void ShowDevices(DirectoryState state)
    {
        directory = state;
        Page(DevicesPage);
        SideNote.Text = target!.Address;
        ConfigureDesktop();
        PairButton.Content = emailEnabled ? "備用配對碼" : "＋  新增裝置";
        PairButton.Visibility = VisibleIf(state.Owner);
        Connection("連線中");
        RenderRows(state.Devices);
        live = new CancellationTokenSource();
        _ = Observe(target, live.Token);
    }

    internal Func<Action<byte[], bool>, Action<byte[], bool>>? RelayReceiver { get; init; }

    private async Task Observe(Profile profile, CancellationToken ct)
    {
        try
        {
            await service.Watch(profile, devices =>
            {
                if (ct.IsCancellationRequested) return;
                // Both channels can deliver the same snapshot a few milliseconds
                // apart. Keep the already displayed cards and their bindings.
                if (synced && directory != null && devices.SequenceEqual(directory.Devices)) return;
                Connection("即時同步", true);
                RenderRows(devices);
            }, () =>
            {
                if (ct.IsCancellationRequested) return;
                Connection("正在重連");
                RenderRows(directory!.Devices);
            }, ct, RelayReceiver?.Invoke(DesktopMessage) ?? DesktopMessage, PersonalNumber);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            // A failed management service must not tear down an ID or IP
            // session. Disable directory operations until that session ends.
            if (OtherSession || EditingAccess)
            {
                Connection("同步中斷");
                while (!ct.IsCancellationRequested && (OtherSession || EditingAccess))
                    await Task.Delay(500);
                if (ct.IsCancellationRequested) return;
            }
            if (ex is ClientError { Status: 401 }) Expired(ex.Message);
            else { Settings(); Notice(Explain(ex), true); }
        }
    }

    internal static string Lamp(Device device, bool connected) =>
        !connected ? "#93A3BB" : !device.Online ? "#DF4545" : device.Kbps is < 1000 ? "#E5AB0B" : "#109968";

    private static string Quality(Device d, bool synced)
    {
        if (!synced) return "等待同步";
        if (!d.Online)
        {
            if (d.LastSeen < 0 || d.LastSeen > 253402300799999L) return "離線";
            return "離線  ·  " + DateTimeOffset.FromUnixTimeMilliseconds(d.LastSeen).ToLocalTime().ToString("MM/dd HH:mm");
        }
        return d.Kbps switch {
            null => "在線",
            <= 0 => "連線較慢  ·  測速逾時",
            < 1000 => $"連線較慢  ·  {d.Kbps} kbps",
            _ => $"在線  ·  {d.Kbps / 1000.0:0.#} Mbps"
        };
    }

    private void RenderRows(Device[] devices)
    {
        if (directory == null) return;
        if (devices.FirstOrDefault()?.NameRevision < directory.Devices.FirstOrDefault()?.NameRevision) return;
        if ((pairing != null || Message.Text == PairExpired) &&
            devices.Any(d => directory.Devices.All(old => old.Id != d.Id)))
        {
            HidePair();
            if (Message.Text == PairExpired) Notice();
        }
        var me = directory.Current;
        directory = directory with { Devices = devices };
        string? Alias(Device d) => target?.DeviceAliases?.GetValueOrDefault(d.Id);
        CardTag? Tag(Device d) => target?.DeviceTags?.GetValueOrDefault(d.Id);
        var ordered = devices.OrderByDescending(d => d.Id == me).ThenByDescending(d => Tag(d)?.Favorite == true)
            .ThenByDescending(d => d.Online)
            .ThenByDescending(d => d.LastSeen).ToArray();
        if (ordered.FirstOrDefault()?.Id == me && QuickIdentity.Number is { } ownId)
            ordered[0] = ordered[0] with { AssistId = ownId };
        // Keep the rendered controls (and their open tooltips) attached on a
        // rename. Only a membership/order change needs a different item list.
        if (Rows.ItemsSource is DeviceCard[] cards &&
            cards.Select(c => c.Device.Id).SequenceEqual(ordered.Select(d => d.Id)) &&
            cards.All(c => c.Tag == Tag(c.Device) && c.GroupTitle == Groups.Name(c.Tag?.Group)))
        {
            for (int i = 0; i < cards.Length; i++)
                cards[i].Update(ordered[i], synced, pendingName, Alias(ordered[i]));
            RefreshSummary();
            return;
        }
        Rows.ItemsSource = ordered.Select(d => new DeviceCard(d, d.Id == me, directory.Owner, synced, pendingName, Alias(d),
            Tag(d), Groups.Name(Tag(d)?.Group))).ToArray();
        RefreshOrganizer();
    }

    private void Expired(string message)
    {
        var profile = target! with { Session = null };
        Stop();
        target = profile;
        Auth(false, true);
        if (saved?.Address == profile.Address)
        {
            saved = profile;
            try { store.Save(profile); }
            catch { message += " 無法更新本機設定，請在設定頁清除。"; }
        }
        Notice(message, true);
    }

    private async void Logout(object sender, RoutedEventArgs e)
    {
        if (OtherSession || EditingAccess) { Notice("請先結束目前連線或設定。", true); return; }
        if (!ConfirmAction("登出這台電腦？下次需重新登入或配對。")) return;
        await Run(async () =>
        {
            var current = target!;
            try { await service.Logout(current); }
            catch (ClientError ex) when (ex.Status == 401) { }
            if (target == current) Expired("已登出本機。");
        });
    }

    private void Forget(object sender, RoutedEventArgs e)
    {
        if (!ConfirmAction("只清除本機設定，無法撤銷雲端登入。請在管理者清單移除舊裝置。確定要清除？")) return;
        try
        {
            store.Forget();
            saved = null;
            corrupt = false;
            verifiedAddress = null;
            Welcome();
        }
        catch (Exception ex) { Notice(Explain(ex), true); }
    }

    private void DesktopMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || e.ChangedButton != MouseButton.Left) return;
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: RecentConnections.Entry }) OpenRecent(sender);
        else OpenDesktop((FrameworkElement)sender);
    }

    private void DesktopKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.IsRepeat) return;
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: RecentConnections.Entry }) OpenRecent(sender);
        else OpenDesktop((FrameworkElement)sender);
    }

    private void OpenDesktop(FrameworkElement tile)
    {
        if (busy || !synced || directory == null || target == null ||
            DevicesPage.Visibility != Visibility.Visible ||
            tile.DataContext is not DeviceCard { CanConnect: true } card ||
            card.Device.Id == directory.Current || !Rows.Items.Contains(card)) return;
        var device = directory.Devices.FirstOrDefault(d => d.Id == card.Device.Id && d.Online);
        if (device != null) RequestDesktop(device);
    }

    private async void DeviceAction(DeviceCard card)
    {
        if (StandaloneHome || !Rows.Items.Contains(card) || !card.CanManage || busy) return;
        CloseAlias();
        var device = card.Device;
        if (directory?.Current == device.Id)
        {
            RenameBox.Text = device.Name;
            RenameForm.Visibility = Visibility.Visible;
            RenameForm.BringIntoView();
            RenameBox.Focus();
            RenameBox.SelectAll();
        }
        else if (ConfirmAction($"移除「{device.Name}」並中斷它的連線？") && directory != null)
            await Run(async () =>
            {
                RenderRows((await service.Remove(target!, device.Id)).Devices);
                HidePair();
            });
    }

    private void CancelRename(object sender, RoutedEventArgs e) => RenameForm.Visibility = Visibility.Collapsed;
    private async void SaveName(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (directory == null || target == null) return;
        var profile = target;
        var name = PersonalService.Label(RenameBox.Text);
        pendingName = name;
        RenameForm.Visibility = Visibility.Collapsed;
        RenderRows(directory.Devices);
        try
        {
            var confirmed = await service.Rename(profile, name);
            if (directory == null || target != profile) return;
            // Merge only our own label. Other computers may have changed while saving.
            pendingName = null;
            if (directory.Devices.Any(d => d.Id == directory.Current && d.Name == confirmed)) return;
            RenderRows(directory.Devices.Select(d => d.Id == directory.Current ? d with { Name = confirmed } : d).ToArray());
        }
        catch
        {
            pendingName = null;
            if (directory != null && target == profile)
            {
                RenderRows(directory.Devices);
                RenameForm.Visibility = Visibility.Visible;
            }
            throw;
        }
    }, "正在同步電腦名稱…");

    private async void Pair(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var code = await service.Pair(target!);
        if (directory == null) return;
        pairing = code;
        PairText.Text = string.Join("-", code.Code.Chunk(4).Select(chars => new string(chars)));
        PairCard.Visibility = Visibility.Visible;
        PairButton.Content = "重發配對碼";
        timer.Start();
        UpdateClock();
    });

    private void UpdateClock()
    {
        if (pairing == null) return;
        var left = (pairing.Expires - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000;
        if (left <= 0) { HidePair(); Notice(PairExpired); }
        else Countdown.Text = $"剩餘 {left / 60}:{left % 60:00}";
    }

    private void HidePair()
    {
        timer.Stop();
        pairing = null;
        PairText.Text = "";
        PairCard.Visibility = Visibility.Collapsed;
        PairButton.Content = emailEnabled ? "備用配對碼" : "＋  新增裝置";
    }

    private async void CancelPair(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        await service.CancelPair(target!);
        HidePair();
    });

    private void CopyKey(object sender, RoutedEventArgs e) => Copy(OwnerKey.Text);
    private void CopyPair(object sender, RoutedEventArgs e) => Copy(PairText.Text);
    private void Copy(string text)
    {
        try { Clipboard.SetText(text); Notice("已複製。請留意 Windows 剪貼簿記錄及同步設定。"); }
        catch { Notice("無法使用剪貼簿，請稍後再試。", true); }
    }
}
