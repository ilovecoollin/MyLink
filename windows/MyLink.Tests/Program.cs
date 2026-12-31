using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyLink;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--clipboard"]) return IsolatedClipboard();
        // dotnet.exe doesn't inherit the packaged client's PerMonitorV2 manifest.
        if (args is ["--hardware"] || (args is ["--desktop"] && Environment.GetEnvironmentVariable("MYLINK_TEST_PLAYER") != null))
            System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        int result = 1;
        dispatcher.InvokeAsync(async () =>
        {
            try
            {
                if (args is ["--installed", var folder]) await Installed(folder);
                else if (args is ["--shell-paste"]) await ShellPaste();
                else if (args is ["--cards"]) CardLayouts();
                else if (args is ["--ip"]) await IpDirect();
                else if (args is ["--large-paste"]) await IpDirect(largePaste:true);
                else if (args is ["--rename-cloud"]) await RenameCloud();
                else if (args is ["--receiver", var receiver]) await VerifyReceiver(int.Parse(receiver));
                else if (args is ["--desktop"]) await Desktop();
                else if (args is ["--assist", var center]) await Assist(new Uri(center));
                else if (args is ["--viewport"]) TestViewport();
                else if (args is ["--hardware"]) await Task.Run(Hardware);
                else if (args is ["--test-speakers"]) await TestSpeakers();
                else if (args is ["--transport"]) await Transport();
                else if (args is ["--test-pattern"]) await TestPattern();
                else if (args is ["--test-video", var x, var y]) await TestVideo(int.Parse(x), int.Parse(y));
                else if (args is ["--test-playback", var mp4]) await TestPlayback(mp4);
                else if (args is ["--email"]) await Email();
                else if (args is ["--rename", var port]) await VerifyRenameFallback(int.Parse(port));
                else if (args is ["--release-check"])
                {
                    var release = await SoftwareUpdate.Check(new Version(0,2,38));
                    Expect(release?.Version == SoftwareUpdate.Current, "Wrong latest version");
                    Expect(await SoftwareUpdate.Check() == null, "Update loop");
                    Console.WriteLine("PASS GitHub latest release and upgrade detection");
                    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                    var file = await release!.Download(new Progress<int>(), deadline.Token);
                    try
                    {
                        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine("artifacts", Path.GetFileName(file)))));
                        Expect(hash.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase), "Release differs from local build");
                        using var http = new HttpClient();
                        var published = await http.GetStringAsync(release.Url.AbsoluteUri + ".sha256");
                        Expect(published.Trim() == release.Sha256 + "  " + Path.GetFileName(file), "Checksum file differs");
                        Console.WriteLine("PASS published installer download, SHA-256 and checksum file");
                    }
                    finally
                    {
                        File.Delete(file);
                        Directory.Delete(Path.GetDirectoryName(file)!);
                    }
                }
                else { await Run(int.Parse(args[0])); await Recover(int.Parse(args[1])); }
                result = 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { dispatcher.InvokeShutdown(); }
        });
        Dispatcher.Run();
        return result;
    }

    private static void Expect(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    private static async Task Installed(string folder)
    {
        using var wizard = new DeploymentWizard(Path.Combine(folder, "Deploy"),
            Path.Combine(Directory.GetParent(folder)!.FullName, "MyLink", "WizardBackups"));
        bool installed = wizard.Installed;
        Uri? opened = null;
        var store = new ProfileStore(Path.Combine(folder, "unused.dat"));
        var view = new MainWindow(store,
            _ => throw new InvalidOperationException("Unexpected network connection"), wizard, uri => opened = uri);
        await view.Start();
        Expect(view.WelcomePage.Visibility == Visibility.Visible && wizard.Available &&
            view.AddressPage.Visibility == Visibility.Collapsed && opened == null, "Missing welcome");
        Preview(view, "windows-welcome");
        await Click(view, view.WelcomeGuestButton);
        Expect(view.ReceivedInvite.Visibility == Visibility.Visible && view.CollabPage.Visibility == Visibility.Visible &&
            view.InviteBox.Text == "" && view.CollabModes.Visibility == Visibility.Collapsed, "Direct guest path");
        Preview(view, "windows-welcome-guest");
        await Click(view, view.ReturnButton);
        Expect(view.WelcomePage.Visibility == Visibility.Visible, "Guest did not return to welcome");
        await Click(view, view.ExistingServiceButton);
        Expect(view.AddressPage.Visibility == Visibility.Visible && view.WelcomePage.Visibility == Visibility.Collapsed &&
            view.AddressBox.Text == "" && view.InspectButton.IsEnabled, "Existing service path");
        Preview(view, "windows-address");
        await Click(view, view.GuestButton);
        await Click(view, view.ReturnButton);
        Expect(view.AddressPage.Visibility == Visibility.Visible, "Wrong return target");
        await Click(view, view.WelcomeBackButton);
        Expect(view.WelcomePage.Visibility == Visibility.Visible && opened == null && wizard.Installed == installed,
            "Guest and existing service must not open or extract the wizard");
        Console.WriteLine("PASS first launch, existing service, guest invitation and return routes");
        await Click(view, view.NewServiceButton);
        Expect(view.AddressPage.Visibility == Visibility.Visible && view.SetupButton.Visibility == Visibility.Visible &&
            wizard.Installed && opened != null && opened.IsLoopback, view.Message.Text);
        Preview(view, "windows-wizard-started");
        Console.WriteLine("PASS automatic local wizard launch, previously extracted = " + installed);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        var origin = opened!.GetLeftPart(UriPartial.Authority);
        Expect((await http.GetStringAsync(origin)).Contains("Cloudflare 部署精靈"), "Missing wizard HTML");
        await Click(view, view.SetupButton);
        Expect(opened.GetLeftPart(UriPartial.Authority) == origin, "Second wizard started");

        http.DefaultRequestHeaders.Add("Origin", origin);
        http.DefaultRequestHeaders.Add("X-MyLink-Session", opened.Fragment[1..]);
        using var body = new StringContent("{}");
        body.Headers.ContentType = new("application/json");
        using var run = await http.PostAsync(origin + "/setup/dry", body);
        var message = await run.Content.ReadAsStringAsync();
        Expect(run.IsSuccessStatusCode && message.Contains("演練通過"), "Installed dry run failed: " + message);
        Expect(view.AddressBox.Text == "", "A dry run must not set the address");
        const string address = "https://mylink.test-teacher.workers.dev";
        view.DeploymentReady(address);
        Expect(view.AddressBox.Text == address, "Empty address was not filled");
        view.DeploymentReady("https://other.test-teacher.workers.dev");
        Expect(view.AddressBox.Text == address, "Current address overwritten");
        view.Close();
        await Task.Delay(500);
        try { await http.GetAsync(origin); throw new InvalidOperationException("Service still running after window close"); }
        catch (HttpRequestException) { }
        Console.WriteLine("PASS installed WPF wizard launch, reuse, offline Wrangler deployment, address and shutdown");

        var profile = new Profile(address, Guid.NewGuid(), new string('b', 43), new string('a', 43));
        store.Save(profile);
        bool attempted = false;
        var offline = new MainWindow(store, _ => { attempted = true; throw new ClientError("offline"); },
            new DeploymentWizard(Path.Combine(folder, "Deploy")), _ => throw new InvalidOperationException());
        await offline.Start();
        Expect(attempted && offline.AddressBox.Text == address && offline.WelcomePage.Visibility == Visibility.Collapsed &&
            offline.WelcomeBackButton.Visibility == Visibility.Collapsed && offline.Message.Text == "offline" &&
            store.Read() == profile, "Offline profile must bypass setup and keep credentials");
        offline.Close();
        File.WriteAllText(Path.Combine(folder, "unused.dat"), "invalid");
        var corrupt = new MainWindow(store, _ => throw new InvalidOperationException());
        await corrupt.Start();
        Expect(corrupt.WelcomePage.Visibility == Visibility.Collapsed && !corrupt.InspectButton.IsEnabled &&
            corrupt.ForgetButton.Visibility == Visibility.Visible, "Damaged profile was treated as first run");
        corrupt.Close();
        store.Forget();
        Console.WriteLine("PASS offline and damaged profiles never fall through to onboarding");
    }

    private static async Task Denied(Func<Task> operation, int status)
    {
        try { await operation(); }
        catch (ClientError e) when (e.Status == status) { return; }
        throw new InvalidOperationException($"Expected rejection with {status}");
    }

    private static async Task Until(Func<bool> complete, string reason, int attempts = 160)
    {
        for (int i = 0; i < attempts; ++i)
        {
            if (complete()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException(reason);
    }

    private static void CardAction(MainWindow view, object card, string label)
    {
        var command = view.CardMenu(card).Items.OfType<MenuItem>().Single(i => Equals(i.Header, label));
        Expect(command.IsEnabled, "Disabled menu item " + label);
        command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    private static async Task Click(MainWindow view, Button button)
    {
        Expect(button.IsEnabled, $"Unexpected disabled button {button.Name}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Until(() => view.Body.IsEnabled, button.Name + " timed out", button == view.NewServiceButton ? 900 : 160);
    }

    // Render the local XAML into an image offline. No capture of the user's desktop.
    private static void Preview(MainWindow view, string filename, int width = 944, int height = 672)
    {
        var root = (FrameworkElement)view.Content;
        var size = new Size(width, height);
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();
        var image = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        image.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(Path.Combine("artifacts", filename + ".png"));
        encoder.Save(stream);
    }

    private static void CardLayouts()
    {
        var view = new MainWindow(new ProfileStore(Path.GetFullPath("artifacts/layout.dat")), _ =>
            throw new InvalidOperationException("Layout must be offline"));
        try
        {
            view.WelcomePage.Visibility = view.AddressPage.Visibility = Visibility.Collapsed;
            view.AssistSwitch.Visibility = view.DevicesPage.Visibility = view.AccountActions.Visibility = Visibility.Visible;
            view.SideTitle.Visibility = view.Section.Visibility = Visibility.Collapsed;
            view.AccountBanner.Visibility = Visibility.Visible;
            view.AccountName.Text = "teacher.office@example.edu.tw";
            view.SideNote.Text = "https://mylink.example.workers.dev";
            view.AccountRole.Text = "管理者";
            view.Status.Text = "即時同步";
            view.Dot.Fill = Brushes.SeaGreen;
            view.Summary.Text = "10 台在線  /  共 12 台";
            string[] names = ["辦公室", "六年甲班", "六年乙班", "五年甲班", "五年乙班", "電腦教室",
                "圖書館", "自然教室", "音樂教室", "多功能教室", "會議室", "視聽教室"];
            view.Rows.ItemsSource = names.Select((name, i) => new MainWindow.DeviceCard(
                new Device(Guid.NewGuid(), $"school-pc-{i+1:00}", "desktop", 0, i < 10, i == 0, i == 7 ? 800 : 2500,
                    AssistId: (123456780 + i).ToString()), i == 0, true, true, null, name)).ToArray();
            foreach (var (width, columns) in new[] { (764, 2), (944, 3), (1580, 6) })
            {
                Preview(view, "windows-cards-" + width, width);
                Expect(view.AccountName.ActualWidth >= 200 && view.AccountName.ActualHeight <= 25 &&
                    view.AccountName.TextWrapping == TextWrapping.NoWrap &&
                    Equals(view.AccountName.ToolTip, view.AccountName.Text) &&
                    view.AccountName.TranslatePoint(new Point(view.AccountName.ActualWidth,0), view.StatusPill).X <= 0,
                    $"Account overlaps toolbar at {width}: {view.AccountName.ActualWidth}");
                var panel = FindVisual<WrapPanel>(view.Rows, _ => true)!;
                double Top(int i) => ((FrameworkElement)panel.Children[i]).TranslatePoint(new Point(), panel).Y;
                Expect(panel.Children.Count == 12 && Top(columns - 1) == Top(0) && Top(columns) > Top(0) &&
                    panel.ItemWidth * columns <= panel.ActualWidth + 1, $"Unexpected columns at {width}: {panel.ActualWidth} / {panel.ItemWidth}");
            }
            view.IpSwitch.Visibility = Visibility.Visible;
            foreach (var width in new[] { 764, 944, 1580 })
            {
                Preview(view, "ip-actions-" + width, width);
                var gap = view.IpSwitch.TranslatePoint(new Point(), view.AssistSwitch);
                Expect(Math.Abs(gap.Y) < 1 && Math.Abs(gap.X - view.AssistSwitch.ActualWidth - view.IpSwitch.Margin.Left) < 1 &&
                    view.IpSwitch.ActualWidth > 50 && view.AssistSwitch.ActualWidth > 50 &&
                    view.IpSwitch.TranslatePoint(new Point(view.IpSwitch.ActualWidth, 0), view.UpdateButton).X <= 0 &&
                    view.AccountName.ActualWidth > 100 &&
                    view.AccountName.TranslatePoint(new Point(view.AccountName.ActualWidth, 0), view.StatusPill).X <= 0,
                    $"ID and IP actions or account layout at {width}: {gap}, {view.AccountName.ActualWidth}");
            }
            Console.WriteLine("PASS adjacent ID and IP actions at minimum, default and wide widths");
            view.AccountName.Text = "classroom.teacher.with.a.very.long.account@example.edu.tw";
            view.SharingPanel.Visibility = Visibility.Visible;
            view.UpdateButton.Content = "更新至 v0.2.39";
            Preview(view, "windows-header-compact", 764);
            Expect(view.AccountName.ActualWidth > 60 && view.AccountName.ActualHeight <= 25 &&
                view.AccountName.TextTrimming == TextTrimming.CharacterEllipsis &&
                Equals(view.AccountName.ToolTip, view.AccountName.Text) &&
                view.UpdateButton.TranslatePoint(new Point(view.UpdateButton.ActualWidth, 0), (FrameworkElement)view.Content).X <= 764 &&
                view.IpSwitch.TranslatePoint(new Point(view.IpSwitch.ActualWidth, 0), view.MinimizeSharing).X <= 0 &&
                view.MinimizeSharing.ActualWidth > 65, $"Compact header obscured account or sharing actions: {view.AccountName.ActualWidth}");
            Console.WriteLine("PASS long account and sharing actions in the compact header");
            Console.WriteLine("PASS 12-device card layouts at minimum, default and wide widths (2, 3 and 6 columns)");
        }
        finally { view.Close(); }
    }

    private static void CheckStorage(string file)
    {
        var store = new ProfileStore(file);
        var profile = new Profile("https://mylink.example.workers.dev", Guid.NewGuid(),
            new string('b', 43), new string('a', 43));
        store.Save(profile);
        Expect(store.Read() == profile, "DPAPI round trip");
        var id = Guid.NewGuid();
        var withAlias = profile with { DeviceAliases = new() { [id] = "六年甲班" } };
        store.Save(withAlias);
        Expect(store.Read()?.DeviceAliases?[id] == "六年甲班" && withAlias.Connection == profile.Connection,
            "Lost personal alias on restart or changed socket identity");
        var legacy = JsonSerializer.Deserialize<Profile>(JsonSerializer.Serialize(new { profile.Address, profile.Instance }));
        Expect(legacy?.IdleMinutes == 30 && (profile with { DesktopIdleMinutes = -1 }).IdleMinutes == 30,
            "An old or malformed profile disabled the timeout");
        var key = profile.Connection;
        foreach (int minutes in new[] { 0, 47, 1440 })
        {
            store.Save(profile with { DesktopIdleMinutes = minutes });
            Expect(store.Read() is { } loaded && loaded.IdleMinutes == minutes && loaded.Connection == key,
                "Persistent idle setting changed socket identity");
        }
        Expect(key == (profile with { PauseDesktop = true }).Connection, "Local setting changed the live socket key");
        Expect(key != (profile with { Address = "https://other.example.workers.dev" }).Connection &&
            key != (profile with { Instance = Guid.NewGuid() }).Connection &&
            key != (profile with { Browser = new string('c', 43) }).Connection &&
            key != (profile with { Session = new string('d', 43) }).Connection &&
            key != (profile with { Session = null }).Connection, "Socket identity crossed login or device boundary");
        Expect(key.ToString() == profile.Address, "Connection key leaked credentials");
        store.Save(profile with { PauseDesktop = true });
        Expect(store.Read() is { PauseDesktop: true }, "Lost legacy pause setting");
        var bytes = File.ReadAllBytes(file);
        Expect(!Encoding.UTF8.GetString(bytes).Contains(profile.Session!), "Plaintext session");
        bytes[^1] ^= 1;
        File.WriteAllBytes(file, bytes);
        try { store.Read(); throw new InvalidOperationException("Damaged data was accepted"); }
        catch (CryptographicException) { }
        store.Save(profile with { Session = null });
        Expect(store.Read() == profile with { Session = null }, "Preserve only registration after logout");
        store.Forget();
        Expect(store.Read() == null, "Forget local settings");
    }

    private static async Task Recover(int port)
    {
        var service = new PersonalService(new Uri($"http://127.0.0.1:{port}"));
        var session = new Profile(service.Address, (await service.Inspect()).Instance, null, new string('s', 43));
        var updates = 0;
        var interruptions = 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await Denied(() => service.Watch(session, _ => updates++, () => interruptions++, deadline.Token), 401);
        Expect(updates >= 2 && interruptions == 2, "Handshake redirect and transient disconnect must both recover");
        Console.WriteLine("PASS interrupted socket recovery, heartbeat and revocation");
    }

    private static async Task Email()
    {
        var cloud = new PersonalService(new Uri("http://127.0.0.1:8812"));
        var store = new ProfileStore(Path.GetFullPath($"artifacts/mail-{Guid.NewGuid():N}.dat"));
        var view = new MainWindow(store, _ => cloud);
        try
        {
            await view.Start();
            await Click(view, view.ExistingServiceButton);
            view.AddressBox.Text = cloud.Address;
            await Click(view, view.InspectButton);
            Expect(view.EmailOption.IsChecked == true, "Email should be the first option: " + view.Message.Text);
            view.Confirm.IsChecked = true;
            view.DeviceBox.Text = "測試筆電";
            view.EmailBox.Text = "teacher@example.com";
            Preview(view,"windows-email");
            await Click(view,view.EnterButton);
            await Until(() => view.Status.Text == "即時同步", "No sync: " + view.Message.Text);
            Expect(view.PairButton.Visibility == Visibility.Collapsed && view.Rows.Items.Count == 3, "Unexpected admin rights or device count");
            Console.WriteLine("PASS Windows email login and sync");
        }
        finally { view.Close(); store.Forget(); }
    }

    private static async Task Updates()
    {
        var bytes = new byte[]{1,2,3};
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        const string name="MyLink-Setup-0.2.0-win-x64.exe";
        const string url="https://github.com/ilovecoollin/MyLink/releases/download/v0.2.0/"+name;
        JsonElement Release(string location=url,bool prerelease=false) => JsonSerializer.SerializeToElement(new {
            draft=false,prerelease,tag_name="v0.2.0",
            assets=new[]{new {name,state="uploaded",size=3,digest,browser_download_url=location}}
        });
        Expect(SoftwareUpdate.Read(Release(),new Version(0,2,0))==null &&
            SoftwareUpdate.Read(Release(prerelease:true),new Version(0,1,5))==null,"Invalid update");
        try { SoftwareUpdate.Read(Release("https://example.com/update"),new Version(0,1,5)); throw new Exception("Unexpected URL accepted"); }
        catch (InvalidDataException) { }
        var update=SoftwareUpdate.Read(Release(),new Version(0,1,5))!;
        var file = Path.Combine(Path.GetTempPath(), "MyLink test", Path.GetFileName(update.Url.AbsolutePath));
        var installer = SoftwareUpdate.InstallClient(file);
        Expect(installer.FileName == file && installer.WorkingDirectory == Path.GetDirectoryName(file) &&
            installer.UseShellExecute && installer.Arguments == "/UPDATE", "Wrong installer mode");
        var progress=new Progress<int>();
        await update.CopyVerified(new MemoryStream(bytes),Stream.Null,progress,default);
        bytes[0]=0;
        try { await update.CopyVerified(new MemoryStream(bytes),Stream.Null,progress,default); throw new Exception("Bad checksum"); }
        catch(InvalidDataException) { }
        var device = new Device(Guid.NewGuid(),"Test","desktop",0,true,false,1000);
        Expect(MainWindow.Lamp(device,true)=="#109968" &&
               MainWindow.Lamp(device with { Kbps=999 },true)=="#E5AB0B" &&
               MainWindow.Lamp(device with { Online=false },true)=="#DF4545" &&
               MainWindow.Lamp(device,false)=="#93A3BB","Status colors");
        Console.WriteLine("PASS device status colors, release rules and download checksum");
    }

    private static string Card(MainWindow view, int index) => ((MainWindow.DeviceCard)view.Rows.Items[index]).Title;

    private static async Task VerifyRenameFallback(int port)
    {
        var service = new PersonalService(new Uri($"http://127.0.0.1:{port}"));
        var profile = new Profile(service.Address, (await service.Inspect()).Instance, null, new string('s', 43));
        var store = new ProfileStore(Path.GetFullPath($"artifacts/mock-{Guid.NewGuid():N}.dat"));
        var view = new MainWindow(store, _ => service);
        try
        {
            await view.ResumeProfile(profile);
            await Until(() => view.Status.Text == "即時同步", "No mock connection");
            foreach (var name in new[] { "即時", "備援", "拒絕" })
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                view.RenameBox.Text = name;
                var saving = Click(view, view.SaveNameButton);
                Expect(Card(view, 0) == name, "Missing pending name");
                await saving;
                if (name == "拒絕")
                {
                    Expect(view.RenameForm.Visibility == Visibility.Visible && Card(view, 0) == "備援"
                        && view.RenameBox.Text == name, "Rejected name not reverted");
                    continue;
                }
                Expect(Card(view, 0) == name && watch.ElapsedMilliseconds < 3000, "Rename failed or late");
                var path = name == "即時" ? "WebSocket" : "HTTP fallback";
                Console.WriteLine($"PASS {path} rename {watch.ElapsedMilliseconds} ms");
            }
        }
        finally { view.Close(); store.Forget(); }
    }

    private static async Task RenameAcrossWindows(MainWindow owner, Profile paired)
    {
        var store = new ProfileStore(Path.GetFullPath($"artifacts/second-{Guid.NewGuid():N}.dat"));
        var service = new PersonalService(new Uri(paired.Address));
        var peer = new MainWindow(store, _ => service)
        {
            ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000, Opacity = 0
        };
        try
        {
            peer.Show();
            await peer.ResumeProfile(paired);
            Expect(peer.DevicesPage.Visibility == Visibility.Visible, peer.Message.Text);
            Expect(peer.AccountRole.Text == "已配對裝置" && peer.AccountBanner.IsVisible &&
                peer.AccountName.Text == owner.AccountName.Text && !peer.SideTitle.IsVisible,
                "Paired device received incorrect banner role or workspace");
            await Until(() => peer.Status.Text == "即時同步" && owner.Summary.Text.StartsWith("2 台"), "Second WPF connection");
            if (Environment.GetEnvironmentVariable("MYLINK_CHECK_DISPLAY") == "1")
                await RenameScreen(owner, peer);
            async Task Rename(MainWindow from, MainWindow to, string name)
            {
                from.RenameForm.Visibility = Visibility.Visible;
                from.RenameBox.Text = name;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var save = Click(from, from.SaveNameButton);
                Expect(Card(from, 0) == name, "No immediate local feedback");
                await Until(() => Card(to, 1) == name, "Other computer did not update");
                var elapsed = watch.ElapsedMilliseconds;
                await save;
                Expect(elapsed <= 3000 && watch.ElapsedMilliseconds <= 3000, "Rename exceeded three seconds");
                Expect(from.RenameForm.Visibility == Visibility.Collapsed && Card(from, 0) == name, from.Message.Text);
                Console.WriteLine($"PASS WPF peer rename in {elapsed} ms, recipient in tray = {to.InTray}");
            }
            await Rename(peer, owner, "家中桌機");
            var saved = await service.Me(paired);
            Expect(saved.Devices.Single(d => d.Id == saved.Current).Name == "家中桌機", "Rename not persisted");
            await Denied(() => service.Rename(paired with { Instance = Guid.NewGuid() }, "錯誤服務"), 0);
            await Rename(peer, owner, "書房電腦");
            peer.WindowState = WindowState.Minimized;
            await Until(() => peer.InTray && !peer.IsVisible, "Minimize should leave only the tray icon");
            await Task.Delay(2200);
            await Rename(owner, peer, "教室");
            Expect(peer.InTray && peer.Summary.Text.StartsWith("2 台"), "Tray did not stay connected");
            peer.RestoreWindow();
            await Until(() => peer.IsVisible && !peer.InTray && peer.WindowState == WindowState.Normal, "Restore from tray");
            await Rename(owner, peer, "辦公室");
            await Rename(peer, owner, "家中筆電");
            peer.WindowState = WindowState.Minimized;
            await Until(() => peer.InTray && !peer.IsVisible, "Second minimize to tray failed");
        }
        finally { peer.Close(); store.Forget(); }
        Expect(!peer.InTray, "Stale tray icon");
        await Until(() => owner.Summary.Text.StartsWith("1 台"), "Closing hidden client must disconnect");
        Console.WriteLine("PASS minimize, online background, restore, second minimize and exit");
    }

    private static async Task Run(int redirectPort)
    {
        await Updates();
        Directory.CreateDirectory("artifacts");
        string file = Path.Combine("artifacts", $"profile-{Guid.NewGuid():N}.dat");
        CheckStorage(file);
        CardLayouts();
        string host = "https://mylink.teacher.workers.dev";
        Expect(Profile.Parse(host.ToUpperInvariant() + "/").AbsoluteUri == host + "/", "Normalize address");
        foreach (var bad in new[] { "http://mylink.teacher.workers.dev", host + ":443", host + "/api",
            host + "/../", host + "?", host + "#", host + ".example.org", host + @"\@example.org",
            "https://user:pass@mylink.teacher.workers.dev", "https://x.workers.dev", "https://127.0.0.1",
            "https://a..workers.dev", "https://-x.y.workers.dev", "https://x.教室.workers.dev" })
        {
            try { Profile.Parse(bad); throw new InvalidOperationException("Bad origin accepted"); }
            catch (ClientError) { }
        }
        var redirect = new PersonalService(new Uri($"http://127.0.0.1:{redirectPort}"));
        await Denied(() => redirect.Inspect(), 302);
        Console.WriteLine("PASS origin validation, redirect rejection, encrypted storage and tampering");

        var a = new PersonalService(new Uri("http://127.0.0.1:8797"));
        var b = new PersonalService(new Uri("http://127.0.0.1:8798"));
        var first = new Profile(a.Address, (await a.Inspect()).Instance);
        var second = new Profile(b.Address, (await b.Inspect()).Instance);
        var boot = "mlp_" + new string('x', 43);
        var store = new ProfileStore(file);
        var view = new MainWindow(store, s => s == b.Address ? b : a);
        await view.Start();
        Expect(view.WelcomePage.Visibility == Visibility.Visible, "Fresh profile must open welcome");
        await Click(view, view.ExistingServiceButton);
        Preview(view, "windows-start");
        view.AddressBox.Text = a.Address;
        await Click(view, view.InspectButton);
        Expect(view.CreateOption.IsChecked == true && !view.EnterButton.IsEnabled, "Confirm before activation");
        view.Confirm.IsChecked = true;
        view.WorkspaceBox.Text = "我的個人空間";
        view.DeviceBox.Text = "辦公室";
        Preview(view, "windows-activation");
        view.SecretBox.Password = boot;
        await Click(view, view.EnterButton);
        Expect(view.KeyPage.Visibility == Visibility.Visible && view.SecretBox.Password.Length == 0,
            "First owner key screen: " + view.Message.Text);
        var key = view.OwnerKey.Text;
        Expect(key.StartsWith("ml1_") && (await a.Inspect()).Registration == false, "Close registration");
        await Click(view, view.SavedKeyButton);
        await Until(() => view.Status.Text == "即時同步", "WebSocket: " + view.Message.Text);
        Expect(view.OwnerKey.Text == "" && view.Rows.Items.Count == 1, "Do not retain key");
        Expect(view.AccountBanner.Visibility == Visibility.Visible && view.AccountName.Text == "我的個人空間" &&
            view.AccountRole.Text == "管理者" && view.Section.Visibility == Visibility.Collapsed &&
            view.SideTitle.Visibility == Visibility.Collapsed, "Manager identity is not in the header");
        await Click(view, view.PairButton);
        var code = view.PairText.Text;
        var (guest, member) = await a.SignIn(first, Entry.Join, "家中筆電", "laptop", code);
        await Denied(() => a.SignIn(first, Entry.Join, "重複", "desktop", code), 401);
        await Denied(() => a.Pair(guest), 403);
        await Denied(() => a.Remove(guest, member.Devices.First(d => d.Owner).Id), 403);
        await Denied(() => b.Me(guest), 0);
        await Denied(() => a.Me(guest with { Instance = Guid.NewGuid() }), 0);
        await Until(() => view.Rows.Items.Count == 2 && view.PairCard.Visibility == Visibility.Collapsed,
            "Updated peer count and consumed code");
        Console.WriteLine("PASS native activation, single-use pairing, permission and instance isolation");
        await RenameAcrossWindows(view, guest);

        var visible = new List<Device[]>();
        using var stop = new CancellationTokenSource();
        var watching = a.Watch(guest, visible.Add, () => { }, stop.Token);
        await Until(() => view.Summary.Text.StartsWith("2 台"), "Both clients must be online");
        Preview(view, "windows-devices");
        await a.Rename(guest, "書房");
        await Until(() => visible.LastOrDefault()?.Any(d => d.Name == "書房") == true, "Rename broadcast");
        var encrypted = File.ReadAllBytes(file);
        await Click(view, view.ChangeButton);
        Expect(view.AccountBanner.Visibility == Visibility.Collapsed && view.AccountName.Text == "" &&
            view.SideTitle.Visibility == Visibility.Visible, "Previous account exposed on service switch");
        await Until(() => visible.Last().Count(d => d.Online) == 1, "Switch must take original client offline");
        view.AddressBox.Text = b.Address;
        await Click(view, view.InspectButton);
        Expect(!view.EnterButton.IsEnabled && view.SecretBox.Password == "", "Do not carry credentials or confirmation");
        view.LoginOption.IsChecked = true;
        view.Confirm.IsChecked = true;
        view.DeviceBox.Text = "另一台";
        view.SecretBox.Password = "ml1_" + new string('x', 43);
        await Click(view, view.EnterButton);
        Expect(view.AuthPage.Visibility == Visibility.Visible && File.ReadAllBytes(file).SequenceEqual(encrypted),
            "Failed login must leave original profile intact");
        await Click(view, view.BackButton);
        await Click(view, view.ResumeButton);
        await Until(() => view.Summary.Text.StartsWith("2 台") && view.Status.Text == "即時同步", "Restore original service");
        Expect((await b.Inspect()).Registration == true, "Second service still isolated");
        Console.WriteLine("PASS presence, rename, failed switch, resume and reconnect");

        var (admin, state) = await a.SignIn(first, Entry.Login, "工作站", "desktop", key);
        await a.Remove(admin, member.Current);
        await Denied(() => watching.WaitAsync(TimeSpan.FromSeconds(6)), 401);
        await Denied(() => a.Me(guest), 401);
        var canceled = await a.Pair(admin);
        await a.CancelPair(admin);
        await Denied(() => a.SignIn(first, Entry.Join, "測試", "desktop", canceled.Code), 401);
        var original = state.Devices.Single(d => d.Name == "辦公室");
        await a.Remove(admin, original.Id);
        await Until(() => view.AuthPage.Visibility == Visibility.Visible, "Removed WPF device must leave live screen");
        await a.Logout(admin);
        await Denied(() => a.Me(admin), 401);
        var (again, updated) = await a.SignIn(admin with { Session = null }, Entry.Login, "工作站", "desktop", key);
        Expect(updated.Current == state.Current && updated.Devices.Length == 1, "Same device after re-login");
        Console.WriteLine("PASS removal, forced disconnect, cancellation, logout and re-login");

        view.LoginOption.IsChecked = true;
        view.DeviceBox.Text = "舊服務";
        view.SecretBox.Password = key;
        await Click(view, view.EnterButton);
        await Until(() => view.Status.Text == "即時同步", "Sign in after removal");
        var oldId = (await a.Me(again)).Devices.Single(d => d.Name == "舊服務").Id;
        await Click(view, view.PairButton);
        var pending = view.PairText.Text;
        Expect(pending.Length == 19, "Issue a pairing before switching");
        await Click(view, view.ChangeButton);
        view.AddressBox.Text = b.Address;
        await Click(view, view.InspectButton);
        view.Confirm.IsChecked = true;
        view.WorkspaceBox.Text = "另一個空間";
        view.DeviceBox.Text = "新服務";
        view.SecretBox.Password = boot;
        await Click(view, view.EnterButton);
        Expect(view.KeyPage.Visibility == Visibility.Visible, "Switch to second service");
        await Click(view, view.SavedKeyButton);
        await Until(() => view.Status.Text == "即時同步", "Second service presence");
        Expect(view.Rows.Items.Count == 1 && view.SideNote.Text == b.Address && view.AccountName.Text == "另一個空間", "Second service only");
        await Denied(() => a.SignIn(first, Entry.Join, "舊配對", "desktop", pending), 401);
        await a.Remove(again, oldId);
        await CheckCollaboration(view, a, b, again);
        await Click(view, view.ChangeButton);
        store.Forget();
        Console.WriteLine("PASS successful service switch and old session revocation");
        Console.WriteLine("WEB-PAIR=" + (await a.Pair(again)).Code);
    }

    private static async Task CheckCollaboration(MainWindow host, PersonalService a, PersonalService b, Profile admin)
    {
        const string example = "https://colleague.teacher.workers.dev";
        var guestStore = new ProfileStore(Path.Combine("artifacts", $"colleague-{Guid.NewGuid():N}.dat"));
        var guest = new MainWindow(guestStore, s => s == example ? b : a);
        await guest.Start();
        await Click(guest, guest.ExistingServiceButton);
        guest.AddressBox.Text = a.Address;
        await Click(guest, guest.InspectButton);
        guest.Confirm.IsChecked = true;
        guest.DeviceBox.Text = "私人裝置";
        guest.SecretBox.Password = (await a.Pair(admin)).Code;
        await Click(guest, guest.EnterButton);
        await Until(() => guest.Status.Text == "即時同步", "Guest own service online");
        var device = (await a.Me(admin)).Devices.Single(d => d.Name == "私人裝置");
        await Click(host, host.CollabButton);
        host.HelpPurpose.IsChecked = true;
        host.AliasBox.Text = "林老師・教室電腦";
        await Click(host, host.SendButton);
        Expect(host.ShareLink.Text.StartsWith(b.Address + "/#mli1="), "Invitation link: " + host.Message.Text);
        var link = host.ShareLink.Text.Replace(b.Address, example);
        foreach (var invalid in new[] { link.Replace("https:", "http:"), link.Replace(example, example + "/other"),
            link + "&more", "1234-5678", link.Replace("colleague.", "x@colleague.") })
        {
            try { InvitationLink.Parse(invalid); throw new InvalidOperationException("Accepted malformed link"); }
            catch (ClientError) { }
        }
        await Click(guest, guest.CollabButton);
        guest.ReceiveOption.IsChecked = true;
        guest.InviteBox.Text = link;
        await Click(guest, guest.PreviewButton);
        Expect(guest.InviteParties.Text.Contains("林老師") && guest.InvitePurpose.Text.StartsWith("請求協助"),
            "Isolated preview: " + guest.Message.Text);
        guest.AliasBox.Text = "陳老師・辦公室";
        await Click(guest, guest.SendButton);
        await Until(() => host.CheckDigits.Text.Length == 6, "Host sees verification");
        Expect(guest.CheckDigits.Text == host.CheckDigits.Text && host.ShareLink.Text == "", "Same code on both sides");
        Preview(host, "windows-collaboration");
        await Click(host, host.MatchButton);
        Expect(host.InviteStatus.Text.Contains("等候"), "Host cannot approve unilaterally");
        await Click(guest, guest.MatchButton);
        await Until(() => host.InviteStatus.Text.Contains("成立") && guest.InviteStatus.Text.Contains("成立"), "Mutual consent");
        await Click(guest, guest.EndButton);
        await Until(() => host.Message.Text.Contains("結束"), "Remote stop");
        await Click(host, host.ReturnButton);
        await Click(guest, guest.ReturnButton);
        Expect(host.Rows.Items.Count == 1 && guest.Rows.Items.Count == 2, "Independent private directories");
        await a.Remove(admin, device.Id);
        await Until(() => guest.AuthPage.Visibility == Visibility.Visible, "Guest still connected to own service");
        guestStore.Forget();
        Console.WriteLine("PASS WPF invitation between independent services, consent, stop and directory isolation");
    }
}
