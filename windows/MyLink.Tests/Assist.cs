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
        async Task<MainWindow> Open(string name, FakeSurface fake)
        {
            var view = new MainWindow(new ProfileStore(Path.Combine(dir,name+".profile")),
                _=>throw new InvalidOperationException("Unexpected Personal access"))
            {
                ShowActivated=false, ShowInTaskbar=false, WindowStartupLocation=WindowStartupLocation.Manual,
                Left=-20000,Top=-20000, Opacity=0, CreateSurface=()=>fake,
                QuickIdentity=new AssistIdentity(Path.Combine(dir,name+".dat")),
                AssistUri=uri,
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
            var left = new FakeSurface();
            var right = new FakeSurface();
            var a = await Open("a",left);
            var b = await Open("b",right);
            var number = a.QuickIdentity.Number;
            Expect(AssistIdentity.Valid(number) && number!=b.QuickIdentity.Number,"Duplicate/invalid IDs");
            a.Close();
            devices.Remove(a);
            a = await Open("a",left);
            Expect(a.QuickIdentity.Number == number,"Changed registration");
            if (uri.IsLoopback) Preview(a,"assist-home");
            await Click(a,a.PersonalMode);
            Expect(a.WelcomePage.IsVisible && !a.AssistPage.IsVisible,"Personal welcome unavailable");
            await Click(a,a.AssistSwitch);
            await Until(()=>a.DialAssist.IsEnabled,"Switch back failed");
            a.AssistInput.Text = a.MyAssistId.Text;
            await Click(a,a.DialAssist);
            Expect(a.AssistInfo.Text.Contains("另一台"),"Self request");
            await Ask(a,b);
            if (uri.IsLoopback) Preview(b,"assist-consent");
            await Click(b,b.RejectAssist);
            await Until(()=>a.AssistDial.IsVisible,"Reject did not end request");
            Expect(right.CloudFrames+right.DirectFrames==0 && right.Inputs.Count==0,"Data before consent");
            Console.WriteLine("PASS fixed ID, isolated Personal mode, self, deny and no pre-approval capture");
            await Ask(b,a);
            await Accept(b,a,true);
            await Until(()=>b.RemoteWindow!.ShortcutsReady,"Input negotiation");
            Wheel(b);
            await Until(()=>left.Inputs.Any(i=>i.Action==DesktopAction.Wheel) &&
                left.Inputs.Any(i=>i.Action==DesktopAction.KeyDown),"No direct input");
            Expect(left.DirectFrames>0 && b.RemoteWindow!.Direct,"LAN not selected");
            await Click(a,a.StopControl);
            await Until(()=>b.RemoteWindow==null && !a.HostControlsAvailable,"Stop failed");
            Console.WriteLine("PASS attended control, encrypted loopback LAN, keyboard/mouse and host stop");
            direct=false;
            await Task.Delay(3600);
            await Ask(a,b);
            await Accept(a,b,false);
            Wheel(a);
            await Task.Delay(500);
            Expect(right.Inputs.Count==0 && right.CloudFrames>0 && a.RemoteWindow is {Direct:false,ShortcutsReady:false},
                "View-only allowed input");
            Expect(b.HostControlsAvailable,"Viewer lost host before stop: "+b.AssistInfo.Text);
            await Click(a,a.RemoteWindow!.Disconnect);
            await Until(()=>!b.HostControlsAvailable,"Viewer did not stop");
            Console.WriteLine("PASS relay view-only, controls disabled and viewer stop");
            await Ask(b,a);
            await Accept(b,a,true);
            Wheel(b);
            await Until(()=>left.Inputs.Count(i=>i.Action==DesktopAction.Wheel)>=2,"No relay input");
            a.Close();
            devices.Remove(a);
            await Until(()=>b.RemoteWindow==null,"Lost host kept session",260);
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
            Console.WriteLine("PASS blocked request and mode-switch teardown");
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
            async Task Dial(string value, bool ok)
            {
                viewer.UseAccess.IsChecked = true;
                viewer.UseAccess.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                viewer.AssistInput.Text = host.MyAssistId.Text;
                viewer.AccessPassword.Password = value;
                await Click(viewer,viewer.DialAssist);
                Expect(viewer.AccessPassword.Password.Length==0,"Password still on screen");
                await Until(()=>viewer.AssistDial.IsVisible || host.AssistOffer.IsVisible ||
                    viewer.RemoteWindow?.HasFrame==true, "No password result", 380);
                Expect(!host.AssistOffer.IsVisible && (viewer.RemoteWindow?.HasFrame==true) == ok &&
                    host.HostControlsAvailable==ok,"Unattended result: "+viewer.AssistInfo.Text+" / "+host.AssistInfo.Text);
                if (ok) Expect(host.SharingLabel.Text.Contains("無人值守") && !host.EditAccess.IsEnabled &&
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
            host.DisplayReady(new TestDisplayLink {Headless=true},false);
            Expect(host.QuickIdentity.Number==savedNumber && host.QuickIdentity.Credential!=null,"Settings lost");
            if (uri.IsLoopback) Preview(host,"access-enabled");
            await Dial(updated,false);
            Expect(hostSurface.CloudFrames+hostSurface.DirectFrames==0 && hostSurface.Inputs.Count==0 &&
                hostSurface.Audio==null && viewerSurface.Audio==null &&
                host.AssistInfo.Text.Contains("失敗"),"Wrong password reached desktop or no authentication attempt");
            Console.WriteLine("PASS opt-in, rules, confirmation, restart and wrong password without any frames");
            await Task.Delay(3700);
            direct=true;
            host.WindowState=WindowState.Minimized;
            await Dial(password,true);
            await Until(()=>viewer.RemoteWindow?.Direct==true && viewer.RemoteWindow.ShortcutsReady,"Password LAN unavailable");
            await VerifyDefaultSound(viewer,host,hostSurface,mute:false);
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
            viewer.DropLocalRoute();
            await Until(()=>!remote.Direct && hostSurface.CloudFrames>2,"No muted relay");
            Expect(!remote.Listening && hostSurface.Audio!.Closed,"Relay unmuted sound");
            await Until(()=>remote.Direct,"No muted LAN recovery",260);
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
            await Click(host,host.EditAccess);
            await SetPassword(updated);
            Console.WriteLine("PASS minimized password access, LAN input, local stop and password change");
            await Task.Delay(3700);
            await Dial(password,false);
            await Task.Delay(3700);
            direct=false;
            await Dial(updated,true);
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
                for(int i=0;i<5;i++)host.QuickIdentity.FailedAccess();
                host.Close();
                devices.Remove(host);
                host=await Open("host",hostSurface);
                Expect(host.QuickIdentity.Locked,"Lockout lost after restart");
                await Dial(password,false);
                Console.WriteLine("PASS persisted retry limit");
            }
        }
        finally
        {
            foreach(var view in devices) view.Close();
            foreach(var name in new[]{"a.dat","b.dat","host.dat","viewer.dat"}) File.Delete(Path.Combine(dir,name));
            Directory.Delete(dir);
        }
    }
}
