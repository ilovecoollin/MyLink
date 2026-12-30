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
                CreateAudio=()=>throw new InvalidOperationException("Unexpected audio"),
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
        }
        finally
        {
            foreach(var view in devices) view.Close();
            foreach(var name in new[]{"a.dat","b.dat"}) File.Delete(Path.Combine(dir,name));
            Directory.Delete(dir);
        }
    }
}
