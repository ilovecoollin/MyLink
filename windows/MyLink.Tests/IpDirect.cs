using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MyLink;

internal static partial class Program
{
    // Two real TCP/TLS peers on different loopback addresses, isolated profiles,
    // synthetic pixels, speakers, clipboard and input. No public service or LAN bind.
    private static async Task IpDirect(bool largePaste = false)
    {
        Expect(IpTarget.TryParse("192.168.1.7", out var same) && same.Port == 21118, "Default port");
        Expect(IpTarget.TryParse("10.12.0.7:21234", out var other) && other.Port == 21234, "Custom port");
        var local = new LanAddress(IPAddress.Parse("192.168.1.2"), 24, 1000, 3);
        var second = new LanAddress(IPAddress.Parse("172.18.2.2"), 24, 100, 7);
        Expect(same.Source([second, local], _ => 3) == local && local.OnLink(same.Address) &&
            other.Source([local, second], _ => 7) == second && !second.OnLink(other.Address), "Route selection");
        foreach (var invalid in new[] { "192.168.1.2", "192.168.1.255", "127.0.0.1", "1.1.1.1",
            "example.net", "10.1", "10.0.0.1:80", "10.0.0.1:65536", "10.1.2.3:9999:9", "10.0.0.1/8" })
        {
            if (!IpTarget.TryParse(invalid, out var endpoint)) continue;
            try { endpoint.Source([local], _ => 3); throw new Exception("Bad endpoint " + invalid); }
            catch (ClientError) { }
        }
        try { other.Source([local], _ => 7); throw new Exception("No route accepted"); }
        catch (ClientError) { }
        Console.WriteLine("PASS private IPv4, custom port, same and routed subnets, wrong interface, invalid targets");

        var dir = Directory.CreateDirectory(Path.GetFullPath($"artifacts/ip-{Guid.NewGuid():N}")).FullName;
        var windows = new List<MainWindow>();
        var surface = new FakeSurface();
        var remote = IPAddress.Parse("127.0.1.2");
        var address = remote.ToString();
        int port;
        using (var reserve = new TcpListener(remote, 0))
        {
            reserve.Start();
            port = ((IPEndPoint)reserve.LocalEndpoint).Port;
        }
        address += ":" + port;
        var password = "Pw!" + Guid.NewGuid().ToString("N");
        async Task<MainWindow> Open(string name, bool restart = false, bool tray = false)
        {
            var fake = name == "viewer" ? new FakeSurface() : surface;
            var view = new MainWindow(new ProfileStore(Path.Combine(dir,name)), _ => throw new Exception("Unexpected cloud"))
            {
                ShowActivated = false, ShowInTaskbar = false, Left = -20000, Top = -20000, Opacity = 0,
                LaunchSettings = new StartupSettings(dir, typeof(Program).Assembly.Location, dir),
                WindowStartupLocation = WindowStartupLocation.Manual, CreateSurface = () => fake,
                PasteBoard = new TestClipboard(), CreateAudio = () => fake.Audio = new TestOutput(),
                AssistUri = new Uri("ws://127.0.0.1:1/"),
                LocalNetworks = () => [new LanAddress(name == "viewer" ? IPAddress.Loopback : remote, 24, 1000)]
            };
            view.OpeningDesktop += w =>
            {
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.ShowActivated = w.ShowInTaskbar = false;
                w.Left = w.Top = -20000;
                w.Opacity = 0;
            };
            windows.Add(view);
            if (tray)
            {
                view.LaunchSettings.SetMinimize(true);
                view.PrepareLaunch(false);
            }
            view.Show();
            await view.Start(quickStart:restart);
            return view;
        }
        static void Press(ButtonBase button)
        {
            Window.GetWindow(button)?.UpdateLayout();
            Expect(button.IsVisible && button.IsEnabled, $"Not available: {button.Name} {button.IsVisible} {button.IsEnabled}");
            if (button is CheckBox check) check.IsChecked = check.IsChecked != true;
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }
        static void Enable(MainWindow v, bool checkButtons = false)
        {
            Expect(v.AssistSwitch.IsVisible && !v.IpSwitch.IsVisible, "Unrequested IP access");
            Press(v.FeatureButton);
            Press(v.IpFeature);
            Preview(v, "ip-features");
            Expect(v.IpSwitch.IsVisible && v.AssistSwitch.IsVisible && v.ReceiveIp.IsChecked == false, "Activate IP");
            if (checkButtons)
            {
                Press(v.CloseMenu);
                Press(v.IpSwitch);
                Expect(v.AccessPassword.IsVisible && !v.UseAccess.IsVisible && !v.IpSwitch.IsVisible &&
                    !v.AssistSwitch.IsVisible, "IP action did not select the IP password prompt");
                Press(v.PersonalMode);
                Press(v.AssistSwitch);
                Expect(v.UseAccess.IsVisible && !v.AccessPassword.IsVisible, "ID action retained the IP password prompt");
                Press(v.PersonalMode);
                Press(v.FeatureButton);
                Console.WriteLine("PASS switch between the two header actions with both features enabled");
            }
            Press(v.IdFeature);
            Expect(!v.AssistSwitch.IsVisible && v.IpSwitch.IsVisible, "Mode buttons out of sync");
        }
        async Task Configure(MainWindow v)
        {
            Press(v.ReceiveIp);
            Preview(v, "ip-setup");
            v.IpPort.Text = port.ToString();
            v.NewIpPassword.Password = v.RepeatIpPassword.Password = "lowercase";
            Press(v.SaveIp);
            Expect(v.QuickIdentity.Features.Value.Receiver == null && v.FeatureStatus.Text.Contains("8"), "Weak password");
            v.NewIpPassword.Password = v.RepeatIpPassword.Password = password;
            Press(v.SaveIp);
            await Until(() => v.CloseMenu.IsEnabled, "Save did not finish", 400);
            Expect(v.ReceiveIp.IsChecked == true && v.IpList.Items.Contains(address), v.FeatureStatus.Text + v.ListenerInfo.Text);
            Press(v.CloseMenu);
        }
        static void Double(MainWindow v)
        {
            v.UpdateLayout();
            var tile = FindVisual<Border>(v.RecentRows, b => b.Focusable && b.DataContext is RecentConnections.Entry);
            Expect(tile?.IsVisible == true, "Missing recent tile");
            DoubleClickTile(tile!);
        }
        try
        {
            var viewer = await Open("viewer");
            var host = await Open("host");
            host.WelcomePage.Visibility = Visibility.Collapsed;
            host.SideTitle.Visibility = host.Section.Visibility = Visibility.Collapsed;
            host.DevicesPage.Visibility = host.AccountBanner.Visibility = host.AccountActions.Visibility = Visibility.Visible;
            host.AccountRole.Text = "管理者";
            host.AccountName.Text = "teacher@example.org";
            host.SideNote.Text = "https://mylink.example.workers.dev";
            host.Summary.Text = "1 台在線  /  共 2 台";
            host.Rows.ItemsSource = new[] { "教師機", "教室電腦" }.Select((name, i) => new MainWindow.DeviceCard(
                new Device(Guid.NewGuid(), $"classroom-{i+1:00}", "desktop", 0, i == 0, i == 0,
                    AssistId: (123456781+i).ToString()), i == 0, true, true, null, name)).ToArray();
            Enable(host);
            await Configure(host);
            Preview(host, "ip-management");
            Expect(host.IpHostButton.IsVisible, "Missing receiver settings in management mode");
            Enable(viewer, checkButtons: true);
            Press(viewer.CloseMenu);
            Press(viewer.IpSwitch);
            Preview(viewer,"ip-dial");
            Expect(viewer.AccessPassword.IsVisible && !viewer.IdCard.IsVisible && viewer.DialAssist.IsEnabled, "Offline UI");
            viewer.AssistInput.Text = address;
            async Task Dial(string value, bool remember)
            {
                viewer.AccessPassword.Password = value;
                viewer.RememberAccess.IsChecked = remember;
                Press(viewer.DialAssist);
                await Until(() => viewer.AssistDial.IsVisible || viewer.RemoteWindow?.HasFrame == true, "No response", 400);
            }
            await Dial("Wrong!00", true);
            Expect(viewer.AssistInfo.Text.Contains("不正確") && !host.HostControlsAvailable &&
                viewer.RecentRows.Items.Count == 0 && surface.DirectFrames == 0, "Bad password: " + viewer.AssistInfo.Text);
            Press(host.IpHostButton);
            await Dial(password, true);
            Expect(!host.FeatureMenu.IsVisible && viewer.RemoteWindow?.Direct == true && host.HostControlsAvailable && surface.CloudFrames == 0,
                "Offline desktop: " + viewer.AssistInfo.Text + " " + host.Message.Text);
            await Until(() => viewer.RemoteWindow!.ShortcutsReady && viewer.RemoteWindow.ResolutionPicker.IsEnabled, "Capabilities");
            await VerifyDefaultSound(viewer,host,surface,mute:true);
            await CheckPaste(viewer,host,surface,true);
            var clipboard = (TestClipboard)viewer.PasteBoard;
            Expect(clipboard.FilesCopied != null, "Missing local copy watch");
            Expect(host.SharingLabel.Text.Contains("IP 直連") && host.TrayStopControl!.Available, "Missing sharing notice");
            Press(host.StopControl);
            await Until(() => viewer.RemoteWindow == null, "Remote stop");
            Expect(clipboard.FilesCopied == null && clipboard.PasteHere == null, "Clipboard watch survived disconnect");
            var recent = (RecentConnections.Entry)viewer.RecentRows.Items[0];
            Expect(recent.Remembered && recent.IsIp && recent.Number == address, "Missing remembered IP");
            CardAction(viewer,recent,"設定別名");
            viewer.NicknameBox.Text = "電腦教室";
            viewer.NicknameBox.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(viewer)!,0,Key.Enter){ RoutedEvent=UIElement.KeyDownEvent });
            Expect(viewer.QuickIdentity.Recents.Items.Single().Nickname == "電腦教室", "Missing IP alias");
            CardAction(viewer, viewer.RecentRows.Items[0], "加入我的最愛");
            Choose(viewer.CardMenu(viewer.RecentRows.Items[0]), "移至分組", "新增分組");
            viewer.GroupName.Text = "教學";
            await Click(viewer, viewer.SaveGroupButton);
            viewer.Close();
            host.Close();
            host = await Open("host", true);
            viewer = await Open("viewer", true);
            await Click(viewer, viewer.Favorites);
            Expect(viewer.RecentRows.Items[0] is RecentConnections.Entry { GroupTitle:"教學", Favorite:true, Remembered:true },
                "Lost favorite, group or remembered IP after restart");
            Expect(host.IpCard.IsVisible && viewer.RecentSection.IsVisible && viewer.QuickIdentity.Number == null &&
                host.QuickIdentity.Number == null && viewer.QuickIdentity.Recents.Items.Single().Nickname == "電腦教室", "Offline restart");
            Double(viewer);
            await Until(() => viewer.RemoteWindow?.HasFrame == true, "Saved login",300);
            Expect(viewer.RemoteWindow!.Direct, "Not direct");
            if (largePaste)
            {
                await LargePaste(viewer, host, surface, () => Double(viewer), dir);
                return;
            }
            viewer.DropLocalRoute();
            await Until(() => viewer.RemoteWindow == null && !host.HostControlsAvailable, "No fail-closed on socket loss");
            Expect(surface.CloudFrames == 0,"IP fell back to relay");
            Console.WriteLine("PASS TLS/SRP, no ID, offline frames, sound, controls, password, alias, restart, double click, no relay");
            Expect(host.Security.History.First() is { Mode:"IP 直連", Outgoing:false, Result:"網路中斷" } &&
                viewer.Security.History.Any(r => r.Result == "驗證失敗"), "Missing IP events");
            host.Close();
            host = await Open("host", restart:true, tray:true);
            await Until(() => host.InTray && !host.IsVisible, "Host not minimized at startup");
            Double(viewer);
            await Until(() => viewer.RemoteWindow?.HasFrame == true, "Tray host not ready",300);
            Expect(host.InTray && !host.IsVisible && host.HostControlsAvailable && viewer.RemoteWindow!.Direct,
                "Sharing changed tray visibility or lost stop controls");
            host.TrayStopControl!.PerformClick();
            await Until(() => viewer.RemoteWindow == null && !host.HostControlsAvailable, "Tray stop failed");
            host.RestoreWindow();
            host.LaunchSettings.SetMinimize(false);
            Expect(host.IsVisible && host.IpCard.IsVisible, "IP dashboard not restored");
            Console.WriteLine("PASS minimized-on-launch IP host, direct control, visible tray stop and restore");
            host.Security.Save(HostPolicy.Default with { Screen = false });
            int originalFrames = surface.DirectFrames;
            Double(viewer);
            await Until(() => viewer.AssistDial.IsVisible, "Blocked IP attempt pending");
            Expect(viewer.RemoteWindow == null && !host.HostControlsAvailable && surface.DirectFrames == originalFrames,
                "Blocked screen sharing transmitted pixels");
            host.Security.Save(HostPolicy.Default with { Input = false });
            Double(viewer);
            await Until(() => viewer.RemoteWindow is { HasFrame:true, ViewOnly:true }, "View restriction not negotiated");
            var readOnly = viewer.RemoteWindow!;
            Expect(!readOnly.Speaker.IsEnabled && !readOnly.LocalPaste.IsEnabled && host.SharingLabel.Text.Contains("觀看"),
                "View-only offered control features");
            Press(host.StopControl);
            await Until(() => viewer.RemoteWindow == null, "View-only stop");
            Expect(viewer.Security.History.First().Result == "正常結束", "Normal close classified as socket loss");
            host.Security.Save(HostPolicy.Default with { Export=false, Import=false, Audio=false });
            Double(viewer);
            await Until(() => viewer.RemoteWindow is { HasFrame:true, PlaceEnabled:true }, "Limited paste unavailable");
            var limited = viewer.RemoteWindow!;
            Expect(!limited.Speaker.IsEnabled && limited.Title.Contains("取出檔案"), "Missing remote restrictions");
            var here = (TestClipboard)viewer.PasteBoard;
            var there = (TestClipboard)host.PasteBoard;
            here.Write(new("allowed", []));
            ClipboardChord(limited, Key.V);
            await Until(() => there.Value.Text == "allowed", "Allowed text blocked");
            var custom = Path.Combine(dir, "private-test.txt");
            File.WriteAllText(custom, "test");
            surface.CopySelection = () => there.Select(new(null, [custom]));
            ClipboardChord(limited, Key.C);
            await Until(() => limited.PasteMessage.Contains("無法複製"), "Export restriction failed");
            Expect(here.PasteHere == null && here.Value.Text == "allowed", "Offer leaked");
            here.Select(new(null, [custom]));
            ClipboardChord(limited, Key.V);
            await Until(() => limited.PasteMessage.Contains("無法貼上"), "Import restriction failed");
            Expect(!Directory.Exists(there.Folder), "Blocked transfer created destination");
            Press(host.StopControl);
            await Until(() => viewer.RemoteWindow == null, "Restricted stop");
            host.Security.Save(HostPolicy.Default with { Text = false, Export = false });
            Double(viewer);
            await Until(() => viewer.RemoteWindow is { HasFrame:true, PlaceEnabled:true }, "File-only paste unavailable");
            var onlyFiles = viewer.RemoteWindow!;
            here.Write(new("blocked", []));
            int writes = there.Writes;
            ClipboardChord(onlyFiles, Key.V);
            await Until(() => onlyFiles.PasteMessage.Contains("無法貼上"), "Text restriction failed");
            Expect(there.Writes == writes, "Blocked text touched clipboard");
            here.Select(new(null, [custom]));
            ClipboardChord(onlyFiles, Key.V);
            var savedPath = Path.Combine(there.Folder!, Path.GetFileName(custom));
            await Until(() => File.Exists(savedPath), "Allowed file blocked");
            Expect(File.ReadAllText(savedPath) == "test", "File changed");
            Press(host.StopControl);
            await Until(() => viewer.RemoteWindow == null, "File-only stop");
            there.Cleanup();
            here.Cleanup();
            surface.CopySelection = null;
            host.Security.Save(HostPolicy.Default);
            Console.WriteLine("PASS IP policy, no pixels, view only, audio off, denied file import/export, allowed text, allowed import with text off");
            // Keep ID mode enabled but point it at a disconnected local test center.
            Press(viewer.FeatureButton);
            Press(viewer.IdFeature);
            Press(viewer.CloseMenu);
            viewer.AssistInput.Text = "123 456 789";
            Expect(viewer.UseAccess.IsVisible && !viewer.DialAssist.IsEnabled, "Offline ID should not dial");
            viewer.AssistInput.Text = address;
            Preview(viewer, "ip-combined");
            Expect(viewer.AccessPassword.IsVisible && !viewer.UseAccess.IsVisible && viewer.DialAssist.IsEnabled,
                "Cannot dial IP from the shared offline input");
            viewer.AssistInput.Text = "電腦教室";
            Press(viewer.DialAssist);
            await Until(() => viewer.RemoteWindow?.HasFrame == true, "Saved IP alias cannot reconnect with hub offline");
            await Task.Delay(3400);
            Expect(viewer.RemoteWindow?.Direct == true && host.HostControlsAvailable && surface.CloudFrames == 0,
                "An ID-center reconnect interrupted IP");
            Press(host.FeatureButton);
            Press(host.ReceiveIp);
            await Until(() => viewer.RemoteWindow == null && !host.HostControlsAvailable, "Revoke active");
            Expect(host.QuickIdentity.Features.Value.Receiver == null, "Retained local verifier");
            await Configure(host);
            Double(viewer);
            await Until(() => viewer.RemoteWindow?.HasFrame == true, "Re-enable changed the device identity");
            Press(host.StopControl);
            await Until(() => viewer.RemoteWindow == null, "Re-enabled receiver failed to stop");
            host.Close();
            host = await Open("different-device");
            Enable(host);
            await Configure(host);
            Double(viewer);
            await Until(() => viewer.AssistDial.IsVisible, "Wrong device pending");
            Expect(!host.HostControlsAvailable && viewer.AssistInfo.Text.Contains("身分已變更") &&
                host.QuickIdentity.Features.Value.Failures == 0, "New host accepted saved login: " + viewer.AssistInfo.Text);
            CardAction(viewer,viewer.RecentRows.Items[0],"移除紀錄");
            for (int i = 0; i < 5; ++i) await Dial("Wrong!00",false);
            Expect(host.QuickIdentity.Features.Value.Locked, "Missing lock: " + viewer.AssistInfo.Text);
            host.Close();
            host = await Open("different-device",true);
            await Dial(password,false);
            Expect(!host.HostControlsAvailable && host.QuickIdentity.Features.Value.Locked &&
                viewer.AssistInfo.Text.Contains("暫停"), "Lock did not persist");
            Press(host.FeatureButton);
            Press(host.IpFeature);
            Expect(!host.IpSwitch.IsVisible && !host.AssistSwitch.IsVisible && host.QuickIdentity.Features.Value.Receiver == null,
                "Disabled features still active");
            using var verifyClosed = new TcpListener(remote,port);
            verifyClosed.Start();
            Console.WriteLine("PASS disable disconnects and closes port, pin mismatch refused, cooldown persists across restart");
        }
        finally
        {
            foreach (var v in windows.Where(w => w.IsLoaded)) v.Close();
            Directory.Delete(dir,true);
        }
    }
}
