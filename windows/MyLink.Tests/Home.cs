using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using MyLink;

internal static partial class Program
{
    private static async Task UnifiedHome(Uri origin, Profile owner, Profile peer)
    {
        var root = Directory.CreateDirectory(Path.GetFullPath($"artifacts/home-{Guid.NewGuid():N}"));
        var opened = new List<MainWindow>();
        var password = "Test!" + Guid.NewGuid().ToString("N");
        int port;
        using (var reserve = new TcpListener(IPAddress.Loopback, 0))
        {
            reserve.Start();
            port = ((IPEndPoint)reserve.LocalEndpoint).Port;
        }
        var receiver = IpReceiver.Create(password, port, null);
        void CheckLegacyOptOut()
        {
            // Recreate a protected v0.2.43 record after "switch to management".
            var path = Path.Combine(root.FullName, "legacy");
            var identity = new AssistIdentity(path);
            identity.Load();
            identity.Bind("123456789");
            identity.SetAccess(receiver.Credential);
            const DataProtectionScope user = DataProtectionScope.CurrentUser;
            var old = JsonNode.Parse(ProtectedData.Unprotect(File.ReadAllBytes(path), null, user))!;
            old["PreferQuick"] = false;
            File.WriteAllBytes(path, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(old), null, user));
            var next = new AssistIdentity(path);
            next.Load();
            next.MigrateStandby();
            Expect(next.Paused && next.Credential != null, "Legacy opt-out lost");
            var restarted = new AssistIdentity(path);
            restarted.Load();
            Expect(restarted.Paused, "Legacy opt-out not persisted");
            restarted.Pause(false);
            restarted.MigrateStandby();
            Expect(!restarted.Paused, "Explicit re-enable lost");
        }

        MainWindow Open(string name, Profile? profile, bool receive = false)
        {
            var store = new ProfileStore(Path.Combine(root.FullName, name));
            var id = store.Companion;
            id.Features.Save(new FeatureState(profile != null, true, receive ? receiver : null));
            var surface = new FakeSurface();
            var view = new MainWindow(store, _ => new PersonalService(origin))
            {
                QuickIdentity = id, AssistUri = new Uri("ws://127.0.0.1:8813/v1/live"),
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000, Top = -20000, Opacity = 0, CreateSurface = () => surface,
                PasteBoard = new TestClipboard(), CreateAudio = () => surface.Audio = new TestOutput(),
                LocalNetworks = () => [new LanAddress(profile == null ? IPAddress.Parse("127.0.1.2") : IPAddress.Loopback, 24, 1000)]
            };
            view.OpeningDesktop += w =>
            {
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.ShowActivated = w.ShowInTaskbar = false;
                w.Left = w.Top = -20000;
                w.Opacity = 0;
            };
            opened.Add(view);
            view.Show();
            view.StartHome(profile ?? owner with { Address = "https://unavailable.test.invalid" });
            return view;
        }

        try
        {
            CheckLegacyOptOut();
            var a = Open("teacher", owner, true);
            var b = Open("classroom", peer);
            var c = Open("offline", null);
            Expect(c.ManagementHint.Text.Contains("重試") && c.AssistDial.IsVisible, "Unavailable management blocked offline IP");
            bool Ready(MainWindow v) => v.Status.Text == "即時同步" && v.AssistState.Text.Contains("已連線") &&
                v.AssistPage.IsVisible && v.AccountBanner.IsVisible && v.DevicesPage.IsVisible &&
                v.Rows.Items.OfType<MainWindow.DeviceCard>().Any(x => x.CanConnect && x.Device.DeviceControl);
            await Until(() => Ready(a) && Ready(b), "ID and management did not come online together", 300);
            Expect(a.IdCard.IsVisible && a.IpCard.IsVisible && a.CopyHomeIp.IsEnabled &&
                (string)a.HomeIp.SelectedItem == $"127.0.0.1:{port}" && !c.IdCard.IsVisible, "Receiver address missing");
            await Click(a, a.IpSwitch);
            Expect(Ready(a) && a.AccessPassword.IsVisible, "IP shortcut replaced directory");
            await Click(a, a.AssistSwitch);
            Expect(Ready(a) && !a.AccessPassword.IsVisible, "ID shortcut replaced directory");
            var remote = a.Rows.Items.OfType<MainWindow.DeviceCard>().Single(x => x.CanConnect);
            CardAction(a, remote, "設定別名");
            a.NicknameBox.Text = "六年甲班";
            await Click(a, a.SaveAliasButton);
            await Until(() => remote.Device.AssistId == b.QuickIdentity.Number, "ID not reported to live management service");
            a.Width = 1216;
            a.Height = 888;
            await a.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Preview(a, "unified-home", 1200, 840);
            MainWindow.DeviceCard Classroom() => a.Rows.Items.OfType<MainWindow.DeviceCard>().Single(d => d.Title == "六年甲班");
            CardAction(a, Classroom(), "加入我的最愛");
            Choose(a.CardMenu(Classroom()), "移至分組", "新增分組");
            a.GroupName.Text = "六年級";
            await Click(a, a.SaveGroupButton);
            Expect(Classroom() is { Favorite:true, GroupTitle:"六年級" } && Ready(a), "Lost managed favorite");
            var grade = Classroom().Tag!.Group;
            b.AssistInput.Text = a.MyAssistId.Text;
            await Click(b,b.DialAssist);
            await Until(() => a.AssistOffer.IsVisible, "ID consent missing in management");
            Expect(!a.HostControlsAvailable && !a.AssistDial.IsVisible, "Premature sharing or additional dial");
            DoubleClick(a, "六年甲班");
            Expect(a.RemoteWindow == null, "Management dial during ID invitation");
            await Until(() => a.ControlAssist.IsEnabled, "ID control unavailable");
            await Click(a, a.ControlAssist);
            await Until(() => b.RemoteWindow?.HasFrame == true, "ID session did not start");
            async Task DialIp()
            {
                c.AssistInput.Text = $"127.0.0.1:{port}";
                c.AccessPassword.Password = password;
                await Click(c, c.DialAssist);
            }
            await DialIp();
            await Until(() => c.AssistDial.IsVisible, "Concurrent IP was not rejected");
            Expect(c.RemoteWindow == null && b.RemoteWindow?.HasFrame == true && a.HostControlsAvailable,
                "IP displaced an active ID call");
            await Click(a, a.StopControl);
            await Until(() => b.RemoteWindow == null && a.AssistDial.IsVisible, "ID stop");
            await DialIp();
            await Until(() => c.RemoteWindow?.HasFrame == true, "IP standby did not recover");
            b.AssistInput.Text = a.MyAssistId.Text;
            await Click(b, b.DialAssist);
            await Until(() => b.AssistDial.IsVisible, "ID did not decline busy request");
            Expect(c.RemoteWindow?.HasFrame == true && !a.AssistOffer.IsVisible, "ID displaced IP");
            await Click(a, a.StopControl);
            await Until(() => c.RemoteWindow == null && a.AssistDial.IsVisible, "IP stop");
            a.AssistInput.Text = "六年甲班";
            await Click(a, a.DialAssist);
            await Until(() => a.RemoteWindow?.HasFrame == true && b.HostControlsAvailable, "Management alias failed");
            Expect(Ready(a) && Ready(b) && !b.AssistOffer.IsVisible, "Management replaced ID listener");
            await Click(b, b.StopControl);
            await Until(() => a.RemoteWindow == null && a.AssistDial.IsVisible, "Management stop");
            a.QuickIdentity.Recents.Connected(b.QuickIdentity.Number!, false, null);
            a.QuickIdentity.Recents.SetAlias(b.QuickIdentity.Number!, "六年甲班");
            var oldId = a.MyAssistId.Text;
            a.FeatureButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Expect(a.FeatureMenu.IsVisible && !a.Body.IsEnabled, "Settings did not isolate the dashboard");
            void ToggleId()
            {
                a.IdFeature.IsChecked = a.IdFeature.IsChecked != true;
                a.IdFeature.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            }
            ToggleId();
            Expect(!a.IdCard.IsVisible && a.IpCard.IsVisible && a.Status.Text == "即時同步", "Feature isolation");
            ToggleId();
            await Click(a,a.CloseMenu);
            await Until(() => Ready(a) && a.MyAssistId.Text == oldId, "Stable ID after toggling");
            var recent = (RecentConnections.Entry)a.RecentRows.Items[0];
            CardAction(a, recent, "編輯別名");
            a.NicknameBox.Text = "教室投影機";
            await Click(a, a.SaveAliasButton);
            Choose(a.CardMenu(a.RecentRows.Items[0]), "移至分組", "六年級");
            CardAction(a, a.RecentRows.Items[0], "加入我的最愛");
            Choose(a.CardMenu(a.Rows.Items[0]), "移至分組", "新增分組");
            a.GroupName.Text = "行政處室";
            await Click(a, a.SaveGroupButton);
            a.AssistInput.Clear();
            a.Height = 958;
            a.Scroll.ScrollToTop();
            await a.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Preview(a, "device-groups", 1200, 910);
            await Click(a, a.Favorites);
            a.GroupFilter.SelectedValue = grade;
            Expect(a.Rows.Items.Count == 1 && a.RecentRows.Items.Count == 1 && Classroom().Favorite, "Unified filter failed");
            Preview(a, "device-favorites", 1200, 910);
            CardAction(a, a.RecentRows.Items[0], "編輯別名");
            a.NicknameBox.Text = "六年甲班";
            await Click(a, a.SaveAliasButton);
            CardAction(a, a.RecentRows.Items[0], "從我的最愛移除");
            Expect(!a.RecentSection.IsVisible && a.Rows.Items.Count == 1 && Classroom().Favorite, "ID favorite affected managed card");
            a.AssistInput.Text = "六年甲班";
            await Click(a, a.DialAssist);
            Expect(a.AssistInfo.Text.Contains("多台") && a.RemoteWindow == null && !b.AssistOffer.IsVisible, "Ambiguous name dialled");
            // The personal service rejects repeat connection requests within three seconds.
            await Task.Delay(3100);
            DoubleClick(a, "六年甲班");
            await Until(() => a.RemoteWindow?.HasFrame == true && b.HostControlsAvailable, "Filtered double click failed");
            await Click(b, b.StopControl);
            await Until(() => a.RemoteWindow == null && a.Organizer.IsVisible, "Filtered session failed to stop");
            Expect(a.Rows.Items.Count == 1 && Classroom().Tag?.Group == grade && Classroom().Favorite, "Refresh lost filter");
            Console.WriteLine("PASS combined favorites, cross-mode groups, hidden alias ambiguity, filtered double-click and reconnection");
            Console.WriteLine("PASS unified home: simultaneous ID/IP/management, consent, password, alias, exclusivity, independent switches");
        }
        finally
        {
            foreach (var w in opened) w.Close();
            root.Delete(true);
        }
    }
}
