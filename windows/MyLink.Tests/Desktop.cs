using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MyLink;
using CaptureMode = MyLink.CaptureMode;

internal static partial class Program
{
    // Explicit interactive smoke test only. Never save or transmit screen data.
    private static async Task TestVideo(int x, int y)
    {
        var area = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        using var capture = GraphicsCapture.Open(area);
        var colors = new[] { Colors.SteelBlue, Colors.Goldenrod, Colors.SeaGreen };
        int previous = -1, changes = 0;
        for (int i = 0; i < 60; i++)
        {
            await Task.Delay(35);
            var image = await Task.Run(() => capture.Read(area, true));
            if (image.Length == 0) continue;
            var frame = DesktopWindow.Decode(image, true);
            var pixel = new byte[4];
            frame.CopyPixels(new Int32Rect(x * frame.PixelWidth / area.Width, y * frame.PixelHeight / area.Height,
                1, 1), pixel, 4, 0);
            var next = Array.FindIndex(colors, color =>
                Math.Abs(pixel[0] - color.B) + Math.Abs(pixel[1] - color.G) + Math.Abs(pixel[2] - color.R) < 38);
            if (next < 0 || next == previous) continue;
            previous = next;
            if (++changes == 5)
            {
                Console.WriteLine("PASS five color changes from playing video through WGC and remote JPEG decoder");
                return;
            }
        }
        throw new InvalidOperationException("Expected video color transitions not seen");
    }

    private static async Task TestPattern()
    {
        var patch = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowActivated = false,
            ShowInTaskbar = false, Width = 96, Height = 96, Left = 40, Top = 40, Topmost = true,
            Background = Brushes.SteelBlue, IsHitTestVisible = false
        };
        var area = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        using var dx = DesktopDuplication.Open(area);
        try
        {
            patch.Show();
            var center = patch.PointToScreen(new Point(48, 48));
            foreach (var color in new[] { Colors.SteelBlue, Colors.Goldenrod, Colors.SeaGreen })
            {
                patch.Background = new SolidColorBrush(color);
                bool matched = false;
                for (int i = 0; i < 12 && !matched; i++)
                {
                    await Task.Delay(40);
                    var bytes = await Task.Run(() => dx.Read(area, true));
                    if (bytes.Length == 0) continue;
                    var frame = DesktopWindow.Decode(bytes, true);
                    var pixel = new byte[4];
                    var rect = new Int32Rect((int)(center.X * frame.PixelWidth / area.Width),
                        (int)(center.Y * frame.PixelHeight / area.Height), 1, 1);
                    frame.CopyPixels(rect, pixel, 4, 0);
                    matched = Math.Abs(pixel[0] - color.B) + Math.Abs(pixel[1] - color.G) + Math.Abs(pixel[2] - color.R) < 25;
                }
                Expect(matched, "Test patch was not captured");
            }
            Console.WriteLine("PASS DXGI live WPF color changes, encode and decode");
        }
        finally { patch.Close(); }
    }

    private static async Task Transport()
    {
        var phrase = new string('中', 319) + "𠀀。\t" + new string('文', 500);
        var committed = DesktopInput.Commit(phrase).Select(i => DesktopInput.Decode(i.Encode()).Text);
        Expect(string.Concat(committed) == phrase.Replace("\t", ""), "Long text split or invalid control");
        var id = Guid.NewGuid();
        var instance = Guid.NewGuid();
        LanAddress[] net = [new(IPAddress.Loopback, 32)];
        using var viewer = new DesktopLan(instance, id, true, net);
        using var host = new DesktopLan(instance, id, false, net);
        Task<bool>? client = null;
        var ok = await host.Connect(viewer.Invitation(), offer =>
        {
            client = viewer.Connect(offer, _ => throw new InvalidOperationException());
            return Task.CompletedTask;
        });
        Expect(ok && client != null && await client, "Handshake failed");
        var frame = new FakeSurface().Capture(true, CaptureMode.WGC);
        var pending = viewer.Read(2 * 1024 * 1024);
        await host.Write(frame);
        var decoded = DesktopWindow.Decode(await pending, true);
        Expect(decoded.PixelWidth == 1920, "Bad size");
        Console.WriteLine($"PASS Direct IPC {decoded.Width} DIP, {decoded.PixelWidth} pixels");

        using var impostor = new DesktopLan(instance, Guid.NewGuid(), true, net);
        using var destination = new DesktopLan(instance, id, false, net);
        Task<bool>? rejected = null;
        try
        {
            var success = await destination.Connect(impostor.Invitation(), offer =>
            {
                rejected = impostor.Connect(offer, _ => throw new InvalidOperationException());
                return Task.CompletedTask;
            });
            Expect(!success, "Unrelated call accepted");
        }
        catch (System.Security.Cryptography.CryptographicException) { }
        destination.Dispose();
        if (rejected != null)
        {
            try { Expect(!await rejected, "Unexpected direct session"); }
            catch (IOException) { }
        }
        Console.WriteLine("PASS mismatched call rejected and long Unicode text roundtrip");
    }

    private sealed class FakeSurface : IDesktopSurface
    {
        public List<DesktopInput> Inputs { get; } = [];
        public bool Available { get; set; } = true;
        public bool ProtectedContent { get; set; }
        public int Releases;
        public int DirectFrames;
        public int CloudFrames;
        public void Release() => Releases++;
        public void Apply(DesktopInput input) => Inputs.Add(input);
        public CaptureMode ActiveMode { get; private set; }
        public byte[] Capture(bool direct, CaptureMode mode)
        {
            ActiveMode = mode;
            using var sample = new System.Drawing.Bitmap(1920, 1080);
            using (var canvas = System.Drawing.Graphics.FromImage(sample))
            {
                canvas.Clear(System.Drawing.Color.SteelBlue);
                int frame = direct ? Interlocked.Increment(ref DirectFrames) : Interlocked.Increment(ref CloudFrames);
                canvas.FillEllipse(System.Drawing.Brushes.Gold, 200 + frame % 250, 200, 100, 100);
            }
            return WindowsSurface.Encode(sample, direct);
        }
    }

    private static T? FindVisual<T>(DependencyObject item, Func<T, bool> filter) where T : DependencyObject
    {
        if (item is T typed && filter(typed)) return typed;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
            if (FindVisual(VisualTreeHelper.GetChild(item, i), filter) is { } result) return result;
        return null;
    }

    private static void DoubleClick(MainWindow view, string name)
    {
        view.UpdateLayout();
        var tile = FindVisual<Border>(view.Rows, b => b.Focusable &&
            b.DataContext is MainWindow.DeviceCard card && card.Title == name) ?? throw new Exception("Tile not found: " + name);
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent };
        typeof(MouseButtonEventArgs).GetProperty(nameof(args.ClickCount))!.SetValue(args, 2);
        tile.RaiseEvent(args);
        Expect(args.Handled, "Double click not handled");
    }

    private static async Task Desktop()
    {
        var lan = new LanAddress(IPAddress.Parse("192.168.5.8"), 24);
        Expect(lan.Contains(IPAddress.Parse("192.168.5.45")) &&
            !new[] { "192.168.5.0", "192.168.5.8", "192.168.5.255", "192.168.4.1", "127.0.0.1", "8.8.8.8", "169.254.1.2" }
                .Any(ip => lan.Contains(IPAddress.Parse(ip))), "Bad LAN boundary");
        Expect(!new DesktopInput(DesktopAction.Text, Text: "abc\0").Valid &&
            !new DesktopInput(DesktopAction.Text, Text: new string('字', 513)).Valid, "Unbounded text packet");
        var origin = new Uri("http://127.0.0.1:8812");
        using var http = new HttpClient { BaseAddress = origin };
        http.DefaultRequestHeaders.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
        var service = new PersonalService(origin);
        var instance = (await service.Inspect()).Instance;
        var admin = new Profile(service.Address, instance, Environment.GetEnvironmentVariable("FIXTURE_OWNER_BROWSER"),
            Environment.GetEnvironmentVariable("FIXTURE_OWNER_SESSION"));
        var original = await service.Me(admin);
        var (paired, _) = await service.SignIn(new Profile(service.Address, instance), Entry.Join, "Code only", "desktop",
            (await service.Pair(admin)).Code);
        // Simulate two old sessions that did not yet carry desktop permission.
        var (previous, member) = await service.SignIn(new Profile(service.Address, instance), Entry.Join,
            "測試電腦 B", "desktop", (await service.Pair(admin)).Code);
        var existing = new[] { original.Current, member.Current };
        Expect(!member.Devices.Any(d => existing.Contains(d.Id) && d.DesktopEnrolled), "Not legacy sessions");
        (await http.PostAsJsonAsync("fixture?upgrade", existing)).EnsureSuccessStatusCode();
        var stores = new List<ProfileStore>();
        var windows = new List<MainWindow>();
        MainWindow Open(FakeSurface fake, bool loopback = true)
        {
            var store = new ProfileStore(Path.GetFullPath($"artifacts/desktop-{Guid.NewGuid():N}.dat"));
            stores.Add(store);
            var view = new MainWindow(store, _ => new PersonalService(origin))
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000, Top = -20000, Opacity = 0, CreateSurface = () => fake,
                LocalNetworks = () => loopback ? [new LanAddress(IPAddress.Loopback, 32)] : []
            };
            view.OpeningDesktop += w =>
            {
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.ShowActivated = w.ShowInTaskbar = false;
                w.Left = w.Top = -20000;
                w.Opacity = 0;
            };
            windows.Add(view);
            view.Show();
            return view;
        }

        async Task Verify(MainWindow view)
        {
            (await http.PostAsync("fixture", null)).EnsureSuccessStatusCode();
            view.EmailBox.Text = "Teacher@example.com";
            var login = Click(view, view.EnterButton);
            string mail = "";
            for (int i = 0; i < 50 && mail == ""; ++i)
            {
                await Task.Delay(50);
                mail = await http.GetFromJsonAsync<string>("fixture") ?? "";
            }
            Expect(mail.Contains("操作鍵盤"), "Missing control disclosure: " + view.Message.Text);
            var token = Regex.Match(mail, "#approve=([A-Za-z0-9_-]{43})").Groups[1].Value;
            (await http.PostAsJsonAsync("api/email/approve", new { instance, token })).EnsureSuccessStatusCode();
            await login;
            await Until(() => view.Status.Text == "即時同步", "Verification failed: " + view.Message.Text);
        }

        async Task Connect(MainWindow from, MainWindow to, string name, FakeSurface fake, bool direct = false)
        {
            DoubleClick(from, name);
            await Until(() => from.RemoteWindow?.HasFrame == true || from.RemoteWindow == null, "No image");
            var viewer = from.RemoteWindow;
            Expect(viewer?.HasFrame == true && to.RemoteWindow?.IsVisible == true,
                "No visible pair: " + from.Message.Text + " / " + to.Message.Text);
            var screen = FindVisual<Image>(viewer!, i => i.Source != null)!;
            Expect(viewer!.Modern && screen.Source.Width > 0 && screen.Source.Width <= 1920, "Bad display");
            if (direct)
                await Until(() => viewer.Direct && screen.Source is System.Windows.Media.Imaging.BitmapSource { PixelWidth: 1920 }, "No authenticated direct desktop");
            else Expect(!viewer.Direct && screen.Source.Width <= 1440, "Relay should stay active");
            fake.Inputs.Clear();
            foreach (var routed in new[] { UIElement.PreviewKeyDownEvent, UIElement.PreviewKeyUpEvent })
                screen.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(screen)!, 0, Key.A)
                { RoutedEvent = routed });
            screen.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.MouseWheelEvent });
            await Until(() => fake.Inputs.Any(i => i.Action == DesktopAction.Wheel && i.Value == 120), "No input");
            Expect(fake.Inputs.Take(2).SequenceEqual(new[] {
                new DesktopInput(DesktopAction.KeyDown, Value: 65),
                new DesktopInput(DesktopAction.KeyUp, Value: 65)
            }), "Key events missing or reordered");
            Expect(to.RemoteWindow!.Topmost, "No visible stop indicator");
            var ime = FindVisual<TextBox>(viewer, _ => true)!;
            var composition = new TextComposition(InputManager.Current, ime, "中文測試，𠀀。");
            ime.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition)
                { RoutedEvent = TextCompositionManager.PreviewTextInputStartEvent });
            ime.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(ime)!, 0, Key.Space)
                { RoutedEvent = UIElement.PreviewKeyDownEvent });
            ime.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition)
                { RoutedEvent = TextCompositionManager.PreviewTextInputEvent });
            await Until(() => fake.Inputs.Any(i => i.Action == DesktopAction.Text), "No IME commit");
            Expect(fake.Inputs.Count(i => i.Action == DesktopAction.Text) == 1 &&
                fake.Inputs.Last(i => i.Action == DesktopAction.Text).Text == "中文測試，𠀀。" &&
                !fake.Inputs.Any(i => i.Action == DesktopAction.KeyDown && i.Value == 32), "Preedit leaked or duplicate text");
        }

        try
        {
            var left = new FakeSurface();
            var right = new FakeSurface();
            var a = Open(left);
            var b = Open(right);
            await a.ResumeProfile(admin);
            await Until(() => a.Status.Text == "即時同步", "No original owner");
            Expect(a.AllowDesktop.IsChecked == true && !a.DesktopTip.Text.Contains("Email"), "Unexpected second authorization");
            Expect(a.PairButton.IsVisible && a.Rows.Items.Cast<MainWindow.DeviceCard>().First().Device.Id == original.Current,
                "Lost owner or duplicate device");
            await b.ResumeProfile(previous);
            await Until(() => b.Status.Text == "即時同步", "Original peer did not resume");
            Expect(b.AllowDesktop.IsChecked == true, "Original peer required opt-in");
            await Until(() => a.Rows.Items.Cast<MainWindow.DeviceCard>().Count(c => c.Device.DeviceControl) == 2, "Missing verified clients");
            var third = new FakeSurface();
            var c = Open(third, false);
            await c.ResumeProfile(paired);
            await Until(() => a.Rows.Items.Cast<MainWindow.DeviceCard>().Any(d => d.Title == "Code only" && d.Device.Online),
                "No backup client");
            Expect(!a.Rows.Items.Cast<MainWindow.DeviceCard>().Single(d => d.Title == "Code only").Device.DeviceControl,
                "Client flag granted desktop access without email");
            DoubleClick(c, "新辦公室");
            await Until(() => c.RemoteWindow == null, "Unverified connection accepted");
            Expect(a.RemoteWindow == null, "Unauthorized offer");
            Preview(a, "windows-desktop");
            await Connect(a, b, "測試電腦 B", right, true);
            var remote = a.RemoteWindow!;
            await Until(() => remote.ActiveMode == CaptureMode.WGC && remote.SourcePicker.IsVisible,
                "Capture mode not advertised");
            foreach (var next in new[] { CaptureMode.DXGI, CaptureMode.GDI, CaptureMode.WGC })
            {
                remote.SourcePicker.SelectedIndex = (int)next;
                await Until(() => remote.ActiveMode == next && remote.SourcePicker.IsEnabled &&
                    right.ActiveMode == next && remote.Direct, "Source change failed");
            }
            Console.WriteLine("PASS in-call WGC/DXGI/GDI switching and host confirmation");
            right.ProtectedContent = true;
            await Until(() => a.RemoteWindow != null &&
                FindVisual<TextBlock>(a.RemoteWindow, t => t.IsVisible && t.Text.Contains("遮蔽")) != null, "Masked video warning missing");
            Expect(!remote.SourcePicker.IsEnabled, "Protected video should disable source changes");
            right.ProtectedContent = false;
            var start = right.DirectFrames;
            await Task.Delay(2000);
            Expect(a.RemoteWindow != null &&
                FindVisual<TextBlock>(a.RemoteWindow, t => t.IsVisible && t.Text.Contains("遮蔽")) == null, "Stale protection warning");
            Expect(a.RemoteWindow?.Direct == true && right.DirectFrames > start + 1, "LAN stream stalled");
            Console.WriteLine($"PASS authenticated loopback, 1080p synthetic frames in 2 s: {right.DirectFrames-start}");
            var relayed = right.CloudFrames;
            a.DropLocalRoute();
            await Until(() => a.RemoteWindow is { Direct: false } && right.CloudFrames >= relayed + 3, "Relay failover stalled");
            remote.SourcePicker.SelectedIndex = (int)CaptureMode.DXGI;
            await Until(() => remote.ActiveMode == CaptureMode.DXGI && remote.SourcePicker.IsEnabled &&
                !remote.Direct && right.ActiveMode == CaptureMode.DXGI, "Relay source change failed");
            Console.WriteLine("PASS live LAN to relay fallback, IME composition and Unicode");
            await Click(b, b.RemoteWindow!.Disconnect);
            await Until(() => a.RemoteWindow == null && b.RemoteWindow == null, "Stop did not disconnect both");
            Expect(right.Releases == 2, "Inputs not released on fallback and stop");
            await Connect(b, a, "新辦公室", left, true);
            Expect(await http.GetFromJsonAsync<string>("fixture") == "", "Connection sent a redundant login message");
            left.Available = false;
            await Until(() => a.RemoteWindow == null && b.RemoteWindow == null, "Lock did not disconnect");
            Expect(left.Releases == 1, "Inputs not released on lock");
            b.AllowDesktop.IsChecked = false;
            await Task.Delay(3100);
            DoubleClick(a, "測試電腦 B");
            await Until(() => a.RemoteWindow == null, "Pause ignored");
            Expect(b.RemoteWindow == null && right.Releases == 2, "Unexpected share while paused");
            // Once the third computer verifies the mailbox, the two non-owner
            // computers can take turns in either direction without the owner.
            await c.ResumeProfile(paired with { Session = null });
            c.DeviceBox.Text = "Code only";
            await Verify(c);
            b.AllowDesktop.IsChecked = true;
            Expect(!b.PairButton.IsVisible && !c.PairButton.IsVisible, "Unexpected change in device roles");
            await Until(() => b.Rows.Items.Cast<MainWindow.DeviceCard>().Count(r => r.Device.DeviceControl) == 3,
                "Missing third verified device");
            await Connect(c, b, "測試電腦 B", right);
            DoubleClick(a, "Code only");
            await Until(() => a.RemoteWindow == null, "Busy client accepted second call");
            Expect(c.RemoteWindow?.HasFrame == true, "Busy rejection interrupted original call");
            await Click(c, c.RemoteWindow!.Disconnect);
            await Until(() => b.RemoteWindow == null && c.RemoteWindow == null, "Viewer stop did not end session");
            await Connect(b, c, "Code only", third);
            await service.Logout(previous);
            await Until(() => c.RemoteWindow == null, "Remote client exit did not stop sharing");
            Expect(third.Releases == 1, "Held keys not released after disconnect");
            Expect(!(await service.Me(admin)).Devices.Single(d => d.Id == member.Current).DesktopEnrolled, "Logout retained grant");
            Console.WriteLine("PASS two-way desktop, old sessions without re-login or mail, logout revoked, WPF double-click, JPEG, keyboard, wheel, stop, lock, pause, disconnect, backup denial, owner preservation, non-owner pair both ways, busy rejection");
        }
        finally
        {
            foreach (var window in windows) window.Close();
            foreach (var store in stores) store.Forget();
        }
    }
}
