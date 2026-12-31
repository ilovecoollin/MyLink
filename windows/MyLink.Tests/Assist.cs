using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MyLink;

internal static partial class Program
{
    // No live desktop, sound, user credentials or synthetic OS input. Only the
    // two test installations below ever receive a request or desktop content.
    private static async Task Assist(Uri uri)
    {
        bool direct = true;
        var devices = new List<MainWindow>();
        var dir = Path.GetFullPath($"artifacts/assist-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        async Task<MainWindow> Open(string name, FakeSurface fake, bool inTray = false)
        {
            var view = new MainWindow(new ProfileStore(Path.Combine(dir,name+".profile")),
                _=>throw new InvalidOperationException("Unexpected Personal access"))
            {
                ShowActivated=false, ShowInTaskbar=false, WindowStartupLocation=WindowStartupLocation.Manual,
                Left=-20000,Top=-20000, Opacity=0, CreateSurface=()=>fake,
                LaunchSettings = new StartupSettings(dir, typeof(Program).Assembly.Location, dir),
                QuickIdentity=new AssistIdentity(Path.Combine(dir,name+".dat")),
                PasteBoard=new TestClipboard(),
                AssistUri=uri,
                HasDisplayDriver = () => name == "host",
                StartDisplay = setup => Task.FromResult<IDisplayLink>(new TestDisplayLink { Headless = true }),
                CreateAudio=()=>fake.Audio=new TestOutput(fake.NoOutput),
                LocalNetworks=()=>direct ? [new LanAddress(IPAddress.Loopback,32,1000)] : []
            };
            view.OpeningDesktop += w =>
            {
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.ShowActivated = w.ShowInTaskbar = false;
                w.Left = w.Top = -20000;
                w.Opacity = 0;
            };
            devices.Add(view);
            if (inTray)
            {
                view.LaunchSettings.SetMinimize(true);
                view.PrepareLaunch(false);
                view.LaunchSettings.SetMinimize(false);
            }
            view.Show();
            await view.Start(quickStart:true);
            try { await Until(()=>view.DialAssist.IsEnabled, "registration",360); }
            catch { throw new Exception("Registration failed: "+view.AssistInfo.Text); }
            return view;
        }
        async Task Ask(MainWindow a, MainWindow b)
        {
            Expect(a.DialAssist.IsEnabled && b.DialAssist.IsEnabled,
                $"Not ready to request: {a.AssistState.Text} {a.AssistInfo.Text} / {b.AssistState.Text} {b.AssistInfo.Text}");
            a.AssistInput.Text = b.MyAssistId.Text;
            await Click(a,a.DialAssist);
            await Until(()=>b.AssistOffer.IsVisible || a.AssistDial.IsVisible, "No request");
            Expect(b.AssistOffer.IsVisible && b.AssistCaller.Text.Contains(a.MyAssistId.Text),
                "Sender not identified: "+a.AssistInfo.Text+" / "+b.AssistInfo.Text);
            Expect(a.RemoteWindow == null && !b.HostControlsAvailable,"Pre-consent sharing");
            await Until(()=>b.ControlAssist.IsEnabled,"Approval did not become available");
        }
        static void OpenCard(MainWindow view, string number)
        {
            view.UpdateLayout();
            var tile = FindVisual<Border>(view.RecentRows, b => b.Focusable &&
                b.DataContext is RecentConnections.Entry entry && entry.Number == number);
            Expect(tile?.IsVisible == true, "Missing history card");
            DoubleClickTile(tile!);
        }
        async Task Accept(MainWindow a,MainWindow b,bool control)
        {
            await Click(b,control?b.ControlAssist:b.ViewAssist);
            try { await Until(()=>a.RemoteWindow?.HasFrame==true && a.RemoteWindow.Direct==direct,"No frame",340); }
            catch { throw new Exception("No expected desktop: "+a.AssistInfo.Text+" / "+b.AssistInfo.Text); }
            Expect(b.HostControlsAvailable && b.SharingLabel.Text.Contains(control?"控制":"觀看") &&
                a.RemoteWindow!.ViewOnly!=control,"Missing sharing or permission state");
            await Until(()=>a.RemoteWindow!.ResolutionPicker.IsEnabled,"Negotiation did not finish");
            Expect(a.RemoteWindow!.ScalePicker.SelectedIndex==(int)DesktopScale.Fit,"Assistance did not start fitted");
            Expect(!a.RemoteWindow!.Speaker.IsEnabled && !a.RemoteWindow.Listening,"Unexpected attended audio");
        }
        static void Wheel(MainWindow a)
        {
            var viewer=a.RemoteWindow!;
            viewer.UpdateLayout();
            var screen=FindVisual<Image>(viewer,i=>i.Source!=null)!;
            screen.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice,0){RoutedEvent=UIElement.MouseEnterEvent});
            screen.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice,0,120){RoutedEvent=UIElement.MouseWheelEvent});
            foreach (var ev in new[] {UIElement.PreviewKeyDownEvent,UIElement.PreviewKeyUpEvent})
                screen.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(screen)!,0,Key.A){RoutedEvent=ev});
        }
        try
        {
            // A personal-only install can reserve its number without accepting
            // invitations or opening a remote session. Quick Assist reuses it.
            var personalId = new AssistIdentity(Path.Combine(dir, "a.dat"));
            if (uri.IsLoopback)
            {
                using var registration = new AssistConnection();
                await registration.Register(uri,personalId,CancellationToken.None);
                Expect(AssistIdentity.Valid(personalId.Number) && !personalId.PreferQuick, "ID registration failed");
            }
            var left = new FakeSurface();
            var right = new FakeSurface();
            var a = await Open("a",left);
            var b = await Open("b",right, inTray:uri.IsLoopback);
            var number = a.QuickIdentity.Number;
            if (uri.IsLoopback) Expect(number == personalId.Number, "Personal and Quick IDs differ");
            Expect(AssistIdentity.Valid(number) && number!=b.QuickIdentity.Number,"Duplicate/invalid IDs");
            a.Close();
            devices.Remove(a);
            a = await Open("a",left);
            Expect(a.QuickIdentity.Number == number,"Changed registration");
            Expect(Equals(a.PersonalMode.Content, "管理模式") && Equals(a.AssistSwitch.Content, "ID 連線") &&
                !a.AccountBanner.IsVisible && a.AccountName.Text == "", "ID mode exposed an account or stale mode labels");
            if (uri.IsLoopback) Preview(a,"assist-home");
            await Click(a,a.PersonalMode);
            Expect(a.WelcomePage.IsVisible && !a.AssistPage.IsVisible,"Personal welcome unavailable");
            a.AccountName.Text = "teacher@example.edu.tw";
            a.AccountBanner.Visibility = Visibility.Visible;
            await Click(a,a.AssistSwitch);
            await Until(()=>a.DialAssist.IsEnabled,"Switch back failed");
            Expect(!a.AccountBanner.IsVisible && a.AccountName.Text == "", "Manager account exposed on ID connection page");
            Console.WriteLine("PASS ID connection and management labels, hidden account on mode switch");
            a.AssistInput.Text = a.MyAssistId.Text;
            await Click(a,a.DialAssist);
            Expect(a.AssistInfo.Text.Contains("另一台"),"Self request");
            if (uri.IsLoopback) Expect(b.InTray && !b.IsVisible, "Initial ID listener not in tray");
            await Ask(a,b);
            if (uri.IsLoopback)
            {
                Expect(!b.InTray && b.IsVisible && b.Opacity == 1, "Consent not restored from notification area");
                Console.WriteLine("PASS ID listener starts minimized and restores consent window before sharing");
                Preview(b,"assist-consent");
            }
            await Click(b,b.RejectAssist);
            await Until(()=>a.AssistDial.IsVisible,"Reject did not end request");
            Expect(a.RecentRows.Items.Count == 0 && b.RecentRows.Items.Count == 0,"Rejected request recorded");
            Expect(right.CloudFrames+right.DirectFrames==0 && right.Inputs.Count==0,"Data before consent");
            Console.WriteLine("PASS fixed ID, isolated Personal mode, self, deny and no pre-approval capture");
            await Ask(b,a);
            await Accept(b,a,true);
            await Until(()=>b.RemoteWindow!.ShortcutsReady,"Input negotiation");
            await CheckPaste(b, a, left, files: uri.IsLoopback);
            Wheel(b);
            await Until(()=>left.Inputs.Any(i=>i.Action==DesktopAction.Wheel) &&
                left.Inputs.Any(i=>i.Action==DesktopAction.KeyDown),"No direct input");
            Expect(left.DirectFrames>0 && b.RemoteWindow!.Direct,"LAN not selected");
            await Click(a,a.StopControl);
            await Until(()=>b.RemoteWindow==null && !a.HostControlsAvailable,"Stop failed");
            Expect(b.RecentRows.Items.Count == 1 && a.RecentRows.Items.Count == 0,"Inbound history or lost success");
            Console.WriteLine("PASS attended control, encrypted loopback LAN, keyboard/mouse and host stop");
            direct=false;
            await Task.Delay(3600);
            await Ask(a,b);
            await Accept(a,b,false);
            Expect(!a.RemoteWindow!.LocalPaste.IsEnabled && !a.RemoteWindow.RemoteCopy.IsEnabled,
                "View-only negotiated clipboard");
            var viewerReads=((TestClipboard)a.PasteBoard).Reads;
            var hostReads=((TestClipboard)b.PasteBoard).Reads;
            ClipboardChord(a.RemoteWindow,Key.C);
            ClipboardChord(a.RemoteWindow,Key.V);
            Wheel(a);
            await Task.Delay(500);
            Expect(((TestClipboard)a.PasteBoard).Reads==viewerReads && ((TestClipboard)b.PasteBoard).Reads==hostReads,
                "View-only read clipboard");
            Expect(right.Inputs.Count==0 && right.CloudFrames>0 && a.RemoteWindow is {Direct:false,ShortcutsReady:false},
                "View-only allowed input");
            Expect(b.HostControlsAvailable,"Viewer lost host before stop: "+b.AssistInfo.Text);
            await Click(a,a.RemoteWindow!.Disconnect);
            await Until(()=>!b.HostControlsAvailable,"Viewer did not stop");
            Console.WriteLine("PASS relay view-only, controls disabled and viewer stop");
            OpenCard(b,a.QuickIdentity.Number!);
            await Until(()=>a.AssistOffer.IsVisible && a.ControlAssist.IsEnabled, "Recent bypassed or lost consent");
            Expect(b.RemoteWindow == null && !a.HostControlsAvailable, "Shortcut granted permission");
            await Accept(b,a,true);
            Wheel(b);
            await Until(()=>left.Inputs.Count(i=>i.Action==DesktopAction.Wheel)>=2,"No relay input");
            a.Close();
            devices.Remove(a);
            await Until(()=>b.RemoteWindow==null,"Lost host kept session",260);
            Expect(b.RecentRows.Items.Count == 1, "Duplicate recent device");
            Console.WriteLine("PASS relay input, exit and session revocation");
            a=await Open("a",left);
            await Ask(b,a);
            await Click(a,a.BlockAssist);
            await Until(()=>b.AssistDial.IsVisible,"Block did not reject");
            Expect(a.QuickIdentity.Blocked(b.QuickIdentity.Number!),"Block failed");
            await Click(a,a.PersonalMode);
            await Click(a,a.AssistSwitch);
            await Until(()=>a.DialAssist.IsEnabled,"Reconnect after block");
            b.AssistInput.Text=a.MyAssistId.Text;
            await Click(b,b.DialAssist);
            await Until(()=>b.AssistDial.IsVisible,"Blocked request hanging");
            Expect(!a.AssistOffer.IsVisible && !a.HostControlsAvailable,"Blocked request accepted");
            Console.WriteLine("PASS blocked request survives management navigation");
            b.AcceptAssist.IsChecked=false;
            b.AcceptAssist.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            b.Close();
            devices.Remove(b);
            b=await Open("b",right);
            Expect(b.AcceptAssist.IsChecked==false,"Pause did not survive restart");
            a.QuickIdentity.Unblock();
            a.AssistInput.Text=b.MyAssistId.Text;
            await Click(a,a.DialAssist);
            await Until(()=>a.AssistDial.IsVisible,"Paused request hanging");
            Expect(!b.AssistOffer.IsVisible && !b.HostControlsAvailable,"Paused device accepted request");
            Console.WriteLine("PASS pause survives restart and rejects new requests");

            var hostSurface = new FakeSurface();
            var host = await Open("host",hostSurface);
            var viewerSurface = new FakeSurface();
            var viewer = await Open("viewer",viewerSurface);
            string password = "A!" + Guid.NewGuid().ToString("N");
            string updated = "B@" + Guid.NewGuid().ToString("N");
            Expect(AssistPassword.Valid("A!abcdef") && AssistPassword.Valid("AAAAAAAA!") &&
                AssistPassword.Valid("中英文輸入測A！") && !AssistPassword.Valid("A!abcde") &&
                !AssistPassword.Valid("Aabcde12") && !AssistPassword.Valid("abc!defg") &&
                !AssistPassword.Valid("Abcdefg "),"Incorrect password policy");
            async Task Dial(string value, bool ok, bool remember=false)
            {
                viewer.UseAccess.IsChecked = true;
                viewer.UseAccess.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                viewer.AssistInput.Text = host.MyAssistId.Text;
                Expect(viewer.RememberAccess.IsVisible && viewer.RememberAccess.IsChecked == false, "Remember not opt-in");
                if (uri.IsLoopback && viewer.PersonalMode.IsVisible && remember && ok) Preview(viewer,"assist-remember");
                viewer.RememberAccess.IsChecked = remember;
                viewer.AccessPassword.Password = value;
                await Click(viewer,viewer.DialAssist);
                Expect(viewer.AccessPassword.Password.Length==0,"Password still on screen");
                await Until(()=>viewer.AssistDial.IsVisible || host.AssistOffer.IsVisible ||
                    viewer.RemoteWindow?.HasFrame==true, "No password result", 380);
                Expect(!host.AssistOffer.IsVisible && (viewer.RemoteWindow?.HasFrame==true) == ok &&
                    host.HostControlsAvailable==ok,"Unattended result: "+viewer.AssistInfo.Text+" / "+host.AssistInfo.Text);
                if (ok) Expect(host.SharingLabel.Text.Contains(value.StartsWith("ML!") ? "一次性密碼" : "無人值守") && !host.EditAccess.IsEnabled &&
                    host.TrayStopControl!.Available,"Missing host notice or remote settings unlocked");
            }
            async Task SetPassword(string value)
            {
                host.NewAccessPassword.Password=value;
                host.RepeatAccessPassword.Password=value;
                await Click(host,host.SaveAccess);
                Expect(!host.AccessSetup.IsVisible && host.QuickIdentity.Credential!=null &&
                    host.NewAccessPassword.Password.Length==0 && host.RepeatAccessPassword.Password.Length==0,
                    "Cannot save new password: "+host.Message.Text);
            }
            Expect(host.QuickIdentity.Credential==null && host.EditAccess.IsEnabled,"Unattended enabled by default or unsupported hub");
            await Dial(password,false);
            await Click(host,host.EditAccess);
            if (uri.IsLoopback) Preview(host,"access-setup");
            host.NewAccessPassword.Password=host.RepeatAccessPassword.Password="abcdefg!";
            await Click(host,host.SaveAccess);
            Expect(host.QuickIdentity.Credential==null && host.Message.Text.Contains("8"),"Invalid password accepted");
            host.NewAccessPassword.Password=password;
            await Click(host,host.SaveAccess);
            Expect(host.QuickIdentity.Credential==null && host.Message.Text.Contains("不同"),"Mismatch accepted");
            await SetPassword(password);
            var savedNumber = host.QuickIdentity.Number;
            host.Close();
            devices.Remove(host);
            host=await Open("host",hostSurface);
            Expect(host.QuickIdentity.Number==savedNumber && host.QuickIdentity.Credential!=null,"Settings lost");
            if (uri.IsLoopback) Preview(host,"access-enabled");
            await Dial(updated,false,true);
            Expect(viewer.RecentRows.Items.Count == 0 && !File.Exists(Path.Combine(dir,"viewer.dat.recent")),
                "Wrong password stored");
            Expect(hostSurface.CloudFrames+hostSurface.DirectFrames==0 && hostSurface.Inputs.Count==0 &&
                hostSurface.Audio==null && viewerSurface.Audio==null &&
                host.AssistInfo.Text.Contains("失敗"),"Wrong password reached desktop or no authentication attempt");
            Console.WriteLine("PASS opt-in, rules, confirmation, restart and wrong password without any frames");
            await Task.Delay(3700);
            direct=true;
            host.WindowState=WindowState.Minimized;
            await Dial(password,true,true);
            await Until(()=>viewer.RemoteWindow?.Direct==true && viewer.RemoteWindow.ShortcutsReady,"Password LAN unavailable");
            await VerifyDefaultSound(viewer,host,hostSurface,mute:false);
            await CheckPaste(viewer, host, hostSurface, files: uri.IsLoopback);
            Expect(host.InTray && !host.IsVisible,"Automatic audio restored the host window");
            await CheckAudioRoute(viewer,viewerSurface,hostSurface,true);
            Wheel(viewer);
            await Until(()=>hostSurface.Inputs.Any(i=>i.Action==DesktopAction.Wheel) &&
                hostSurface.Inputs.Any(i=>i.Action==DesktopAction.KeyDown),"No unattended LAN input");
            host.RestoreWindow();
            await Until(()=>host.IsVisible && host.SharingLabel.Text.Contains("虛擬顯示器"),"Virtual display not active");
            var remote=viewer.RemoteWindow!;
            await ClickHostMinimize(host,remote,hostSurface,ambiguousRelease:true);
            Expect(host.HostControlsAvailable && !host.IsVisible && hostSurface.VirtualDisplay, "Lost virtual host in tray");
            Expect(remote.ScalePicker.SelectedIndex==(int)DesktopScale.Fit && remote.Listening, "Missing initial defaults");
            remote.ScalePicker.SelectedIndex=(int)DesktopScale.Native;
            await Click(viewer,remote.Speaker);
            await Until(()=>hostSurface.Audio!.Closed && !host.TrayStopSound!.Available,"Tray mute failed");
            if (uri.IsLoopback) await CheckTransferSwitch(viewer, host, remote, dir);
            else viewer.DropLocalRoute();
            await Until(()=>!remote.Direct && hostSurface.CloudFrames>2,"No muted relay");
            Expect(!remote.Listening && hostSurface.Audio!.Closed,"Relay unmuted sound");
            await Until(()=>remote.Direct,"No muted LAN recovery",260);
            if (uri.IsLoopback)
            {
                var board = (TestClipboard)host.PasteBoard;
                await Until(() => remote.Jobs.Count == 0, "Automatic transfer switch failed", 600);
                var source = Path.Combine(dir, "切換路徑.bin");
                var files = Directory.GetFiles(board.Folder!, "切換路徑*.bin");
                Expect(files.Length == 1 && File.ReadAllBytes(files[0]).SequenceEqual(File.ReadAllBytes(source)),
                    "Duplicated or damaged payload during switch");
                board.Cleanup();
                Console.WriteLine("PASS file transfer survives LAN and relay path changes without second paste");
            }
            Expect(!remote.Listening && hostSurface.Audio!.Closed && remote.ScalePicker.SelectedIndex==(int)DesktopScale.Native,
                "LAN recovery reset mute or scale");
            Console.WriteLine("PASS fit and automatic audio from tray, manual mute and zoom preserved across relay and LAN");
            host.RestoreWindow();
            await VerifySound(viewer,host,viewerSurface,hostSurface);
            if (uri.IsLoopback) Preview(host,"access-sharing");
            await ClickHostMinimize(host,remote,hostSurface);
            long frames=remote.FramesPresented;
            int keys=hostSurface.Inputs.Count(i=>i.Action==DesktopAction.KeyDown);
            Wheel(viewer);
            await Until(()=>remote.FramesPresented>frames+3 && hostSurface.Inputs.Count(i=>i.Action==DesktopAction.KeyDown)>keys,
                "Minimize froze viewer or blocked input");
            await CheckAudioRoute(viewer,viewerSurface,hostSurface,true);
            Expect(host.InTray && !host.IsVisible && host.HostControlsAvailable && host.TrayStopSound!.Available,
                "Minimize did not preserve tray controls");
            await VerifyHostStop(viewer,host,viewerSurface,hostSurface);
            await Click(host,host.MinimizeSharing);
            await Until(()=>host.InTray && !host.IsVisible && host.HostControlsAvailable,"Tray shortcut failed");
            host.RestoreWindow();
            Console.WriteLine("PASS password session, virtual display, title bar fallback, minimize, audio, tray stop and input");
            await Click(host,host.StopControl);
            await Until(()=>viewer.RemoteWindow==null,"Host stop did not revoke access");
            var history = Path.Combine(dir,"viewer.dat.recent");
            CardAction(viewer, viewer.RecentRows.Items[0], "設定別名");
            viewer.NicknameBox.Text = "教室投影機";
            await Click(viewer, viewer.SaveAliasButton);
            CardAction(viewer, viewer.RecentRows.Items[0], "加入我的最愛");
            var encoded = File.ReadAllBytes(history);
            Expect(encoded.AsSpan().IndexOf(System.Text.Encoding.Unicode.GetBytes(password)) < 0 &&
                !System.Text.Encoding.UTF8.GetString(encoded).Contains(password), "Plaintext history");
            viewer.Close();
            devices.Remove(viewer);
            viewer = await Open("viewer",viewerSurface);
            Expect(viewer.RecentRows.Items.Count == 1 && viewer.QuickIdentity.Recents.Items.Single() is { Remembered:true, Favorite:true },
                "Remembered ID lost on restart");
            var savedEntry = viewer.QuickIdentity.Recents.Items.Single();
            Expect(savedEntry.Title == "教室投影機" && savedEntry.Label == "ID " + AssistIdentity.Format(savedNumber!),
                "Alias lost on restart or hid the actual ID");
            try
            {
                using var wrong = RecentConnections.Open(viewer.QuickIdentity.Number!,
                    savedEntry with { Number = b.QuickIdentity.Number! });
                throw new Exception("Remembered password reused for another ID");
            }
            catch (System.Security.Cryptography.CryptographicException) { }
            viewer.Scroll.ScrollToBottom();
            if (uri.IsLoopback) Preview(viewer,"assist-recent");
            // Simulate the underlying personal page with no real profile or
            // live personal service. Exercise the actual switch and reconnect.
            viewer.WelcomePage.Visibility = Visibility.Collapsed;
            viewer.DevicesPage.Visibility = Visibility.Visible;
            await Click(viewer,viewer.PersonalMode);
            Expect(viewer.DevicesPage.IsVisible && viewer.RecentSection.IsVisible,"Personal page lost history");
            await Task.Delay(3700);
            Expect(viewer.AssistPage.IsVisible && viewer.DialAssist.IsEnabled && viewer.MyAssistId.Text != "--- --- ---",
                "ID listener or dialler stopped on management home");
            viewer.AssistInput.Text = "教室投影機";
            await Click(viewer,viewer.DialAssist);
            await Until(()=>viewer.RemoteWindow?.HasFrame==true,"ID alias did not use saved password",360);
            Expect(!host.AssistOffer.IsVisible && host.SharingLabel.Text.Contains("無人值守") &&
                viewer.AccessPassword.Password.Length == 0,"Incorrect saved session");
            await Click(host,host.StopControl);
            await Until(()=>viewer.RemoteWindow==null,"Saved password call did not close");
            Console.WriteLine("PASS protected history after restart, management home alias and fresh host verification");
            await Click(host,host.EditAccess);
            await SetPassword(updated);
            Console.WriteLine("PASS minimized password access, LAN input, local stop and password change");
            await Task.Delay(3700);
            OpenCard(viewer,savedNumber!);
            await Until(()=>viewer.AssistDial.IsVisible && !viewer.QuickIdentity.Recents.Items.Single().Remembered,
                "Password change left stale credential");
            Expect(!host.AssistOffer.IsVisible && viewer.RemoteWindow == null, "Downgraded saved password");
            OpenCard(viewer,savedNumber!);
            Expect(viewer.UseAccess.IsChecked==true && viewer.AccessPassword.IsVisible && viewer.AssistDial.IsVisible,
                "Did not ask for password after change");
            await Task.Delay(3700);
            direct=false;
            await Dial(updated,true,true);
            Expect(viewer.RemoteWindow is {Direct:false},"Relay unavailable");
            Expect(viewer.RemoteWindow!.ScalePicker.SelectedIndex==(int)DesktopScale.Fit,"New call retained prior zoom");
            await VerifyDefaultSound(viewer,host,hostSurface,mute:true);
            await VerifySound(viewer,host,viewerSurface,hostSurface);
            await ClickHostMinimize(host,viewer.RemoteWindow!,hostSurface);
            Expect(host.HostControlsAvailable && host.InTray,"Relay minimize interrupted sharing");
            var count=hostSurface.Inputs.Count(i=>i.Action==DesktopAction.Wheel);
            Wheel(viewer);
            await Until(()=>hostSurface.Inputs.Count(i=>i.Action==DesktopAction.Wheel)>count,"No password relay input");
            host.RestoreWindow();
            await Click(host,host.DisableAccess);
            await Until(()=>viewer.RemoteWindow==null && !host.HostControlsAvailable,"Disable did not stop session");
            Expect(host.QuickIdentity.Credential==null,"Disable did not remove verifier");
            viewer.UpdateLayout();
            Expect(viewer.QuickIdentity.Recents.Items.Single() is { Nickname:"教室投影機", Favorite:true }, "Reconnect lost alias or star");
            CardAction(viewer, viewer.RecentRows.Items[0], "清除別名");
            Expect(new RecentConnections(history).Items.Single() is { Nickname: null, Remembered: true }, "Alias clear affected password");
            Console.WriteLine("PASS recent alias persistence, reconnect, unchanged ID and separate password control");
            CardAction(viewer, viewer.RecentRows.Items[0], "忘記密碼");
            Expect(!new RecentConnections(history).Items.Single().Remembered,"Forget failed");
            viewer.UpdateLayout();
            CardAction(viewer, viewer.RecentRows.Items[0], "移除紀錄");
            Expect(new RecentConnections(history).Items.Count == 0 && !viewer.RecentSection.IsVisible,"Remove failed");
            Console.WriteLine("PASS no automatic retries, consent still required, forgot password and removed history");
            await Task.Delay(3700);
            await Dial(updated,false);
            viewer.UseAccess.IsChecked=false;
            viewer.UseAccess.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(3700);
            await Ask(viewer,host);
            await Click(host,host.RejectAssist);
            Console.WriteLine("PASS old password refused, relay control, disable revokes, manual consent intact");
            if(uri.IsLoopback)
            {
                await Click(host,host.EditAccess);
                await SetPassword(password);
                await Until(() => host.AssistDial.IsVisible && viewer.AssistDial.IsVisible, "Reject not finished");
                // Exercise trust with a new helper, independent of the previous user's
                // saved cards and request budget. Keep the local hub's normal limits.
                viewer.Close();
                devices.Remove(viewer);
                viewer = await Open("helper",new FakeSurface());
                SafetyClick(host.FeatureButton);
                SafetyClick(host.OpenSafety);
                SafetyClick(host.TrustTab);
                SafetyClick(host.TrustedOnly);
                SafetyClick(host.ExitSecurity);
                await Task.Delay(3700);
                await Dial(password, false);
                Expect(host.Security.History.First().Result == "非信任 ID", "Untrusted peer accepted");
                SafetyClick(host.FeatureButton);
                SafetyClick(host.OpenSafety);
                SafetyClick(host.TrustTab);
                host.TrustId.Text = viewer.MyAssistId.Text;
                SafetyClick(host.TrustAdd);
                Expect(host.Security.Policy.AcceptId(viewer.QuickIdentity.Number!), "Not added");
                SafetyClick(host.CodeTab);
                SafetyClick(host.CreateCode);
                await Until(() => host.RevokeCode.IsEnabled, "No code");
                SafetyClick(host.RevokeCode);
                Expect(!host.RevokeCode.IsEnabled, "Not revoked");
                SafetyClick(host.CreateCode);
                await Until(() => host.RevokeCode.IsEnabled, "No replacement code");
                var once = host.CodeText.Text;
                Expect(once.Length == 19 && AssistPassword.Valid(once), "Invalid one-use format");
                SafetyClick(host.ExitSecurity);
                await Task.Delay(3700);
                await Dial(password, false);
                await Task.Delay(3700);
                await Dial(once,true,true);
                await Until(() => viewer.QuickIdentity.Recents.Items.Count == 1, "Missing one-use history");
                Expect(!viewer.QuickIdentity.Recents.Items.Single().Remembered && host.CodeText.Text == "",
                    "One-use password retained");
                await Click(host,host.StopControl);
                await Until(() => viewer.RemoteWindow == null, "Session not closed");
                await Task.Delay(3700);
                await Dial(once,false);
                await Task.Delay(3700);
                await Dial(password,true);
                await Click(host,host.StopControl);
                await Until(() => viewer.RemoteWindow == null, "Password not restored");
                Expect(host.Security.History.Any(x => x.Mode == "ID 一次性密碼" && x.Result == "正常結束") &&
                    host.Security.History.Any(x => x.Result == "驗證失敗"), "Missing ID outcomes");
                Console.WriteLine("PASS trust, code revocation, replacement, one-use, no storage, replay denied, permanent access restored");
                for(int i=0;i<5;i++)host.QuickIdentity.FailedAccess();
                host.Close();
                devices.Remove(host);
                host=await Open("host",hostSurface);
                Expect(host.QuickIdentity.Locked,"Lockout lost after restart");
                await Task.Delay(3700);
                await Dial(password,false);
                Expect(host.Security.History.First().Result == "暫時鎖定", "Request did not reach the locked host");
                Console.WriteLine("PASS persisted retry limit");
            }
        }
        finally
        {
            foreach(var view in devices) view.Close();
            foreach(var name in new[]{"a.dat","b.dat","host.dat","viewer.dat","helper.dat"})
            {
                File.Delete(Path.Combine(dir,name));
                File.Delete(Path.Combine(dir,name+".recent"));
                File.Delete(Path.Combine(dir,name+".security"));
                File.Delete(Path.Combine(dir,name+".security.log"));
            }
            File.Delete(Path.Combine(dir, "切換路徑.bin"));
            Directory.Delete(dir);
        }
    }
}
