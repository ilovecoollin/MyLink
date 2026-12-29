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
    // Interactive only. Test a local, moving MP4 without saving or sending a screen capture.
    private static async Task TestPlayback(string path)
    {
        var host = new DesktopWindow("測試", false);
        host.Show();
        try
        {
            host.ShowPlayer();
            var player = host.Player!;
            player.Open("https://example.invalid/sample.mp4");
            Expect(!player.Ready, "URL allowed");
            player.Open(Path.GetFullPath(path));
            await Until(() => player.Ready, "Player failed to open");
            player.UpdateLayout();
            var video = FindVisual<MediaElement>(player, _ => true)!;
            Expect(video.IsMuted, "Unexpected playback audio");
            if (video.NaturalDuration.TimeSpan.TotalSeconds > 30) video.Position = TimeSpan.FromSeconds(17);
            await Task.Delay(500);
            var point = video.PointToScreen(new Point(video.ActualWidth / 2, video.ActualHeight / 2));
            var area = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
            using var surface = new WindowsSurface();
            foreach (var (mode, direct) in new[] { (CaptureMode.WGC, false), (CaptureMode.WGC, true),
                (CaptureMode.DXGI, false), (CaptureMode.GDI, false) })
            {
                int bright = 0, changes = 0;
                byte[]? before = null;
                for (int i = 0; i < 16; ++i)
                {
                    await Task.Delay(70);
                    var jpeg = await Task.Run(() => surface.Capture(direct, mode));
                    Expect(surface.ActiveMode == mode, "Unexpected capture fallback");
                    if (jpeg.Length == 0) continue;
                    var frame = DesktopWindow.Decode(jpeg, direct);
                    var rect = new Int32Rect((int)(point.X * frame.PixelWidth / area.Width) - 40,
                        (int)(point.Y * frame.PixelHeight / area.Height) - 40, 80, 80);
                    var pixels = new byte[80 * 80 * 4];
                    frame.CopyPixels(rect, pixels, 80 * 4, 0);
                    int light = 0, moved = 0;
                    for (int y = 0; y < 80; y++)
                        for (int x = 0; x < 80 * frame.Format.BitsPerPixel / 8; x++)
                        {
                            if (frame.Format.BitsPerPixel == 32 && x % 4 == 3) continue;
                            int j = y * 320 + x;
                            if (pixels[j] > 24) light++;
                            if (before != null && Math.Abs(pixels[j] - before[j]) > 10) moved++;
                        }
                    if (light > 500) bright++;
                    if (moved > 40) changes++;
                    before = pixels;
                }
                Console.WriteLine($"{mode} direct={direct} visible={bright} moving={changes}");
                Expect(bright >= 4 && changes >= 3, "No visible motion from software player");
            }
        }
        finally { host.Close(); }
        Expect(host.Player == null, "Playback survived disconnect");
        Console.WriteLine("PASS local compatible playback and disconnect");
    }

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
        foreach (int attempt in new[] { 0, 2, 3 })
        {
            using var controller = new DesktopLan(instance, id, true, net, attempt);
            using var shared = new DesktopLan(instance, id, false, net);
            Task<bool>? dial = null;
            var established = await shared.Connect(controller.Invitation(), offer =>
            {
                dial = controller.Connect(offer, response =>
                {
                    Expect(attempt == 2, "Unexpected reverse listener");
                    shared.ReceivePort(response);
                    return Task.CompletedTask;
                });
                return Task.CompletedTask;
            });
            Expect(established && dial != null && await dial && controller.SupportsRetry == (attempt != 0),
                "Legacy or reverse TCP connection failed");
            await shared.Write(frame);
            Expect((await controller.Read(2 * 1024 * 1024)).SequenceEqual(frame), "Corrupt frame after negotiation");
            await controller.Write(DesktopInput.Next);
            Expect((await shared.Read(1025)).SequenceEqual(DesktopInput.Next), "Control lost after negotiation");
        }
        Console.WriteLine("PASS legacy, reverse and new LAN handshakes with two-way payloads");
        using (var source = new System.Drawing.Bitmap(3840, 2160, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
        {
            using (var canvas = System.Drawing.Graphics.FromImage(source))
            {
                canvas.Clear(System.Drawing.Color.Navy);
                canvas.FillRectangle(System.Drawing.Brushes.Lime, 1920, 1080, 1920, 1080);
            }
            using var stream = new MemoryStream(WindowsSurface.Encode(source, true));
            using var reduced = new System.Drawing.Bitmap(stream);
            Expect(reduced.Width == 1920 && reduced.Height == 1080 && reduced.GetPixel(0, 0).B > 100 &&
                reduced.GetPixel(1890, 1070).G > 220 && reduced.GetPixel(920, 1050).G < 15 &&
                reduced.GetPixel(1800, 500).G < 15, "Bad 4K region or color");
        }
        Console.WriteLine($"PASS 4K to 1080p corners and colors, local candidate count={LanAddress.Local().Length}");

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
        public VideoStatus Video { get; set; }
        public int Releases;
        public int DirectFrames;
        public int CloudFrames;
        public volatile int CloudDelay;
        public volatile Func<byte[]>? Pattern;
        public void Release() => Releases++;
        public long LastMove;
        public void Apply(DesktopInput input)
        {
            if (input.Action == DesktopAction.Move) LastMove = System.Diagnostics.Stopwatch.GetTimestamp();
            Inputs.Add(input);
        }
        public CaptureMode ActiveMode { get; private set; }
        public byte[] Capture(bool direct, CaptureMode mode)
        {
            ActiveMode = mode;
            if (direct && Pattern is { } video) return video();
            if (!direct && CloudDelay > 0) Thread.Sleep(CloudDelay);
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

    private static void TestPatch()
    {
        var desktop = new System.Drawing.Rectangle(0, 0, 2560, 1440);
        var window = new PlayerWindow(1, new(420, 180, 1500, 1020), new(460, 260, 1400, 840));
        var source = window.RelativeTo(window.Bounds);
        var dest = window.RelativeTo(desktop);
        using var screen = new System.Drawing.Bitmap(desktop.Width, desktop.Height);
        using var player = new System.Drawing.Bitmap(window.Bounds.Width, window.Bounds.Height);
        using (var g = System.Drawing.Graphics.FromImage(screen))
        {
            g.Clear(System.Drawing.Color.RoyalBlue);
            g.FillRectangle(System.Drawing.Brushes.Black, dest);
        }
        using (var g = System.Drawing.Graphics.FromImage(player))
        {
            g.Clear(System.Drawing.Color.Red);
            g.FillRectangle(System.Drawing.Brushes.Lime, source);
        }
        Expect(PlayerCapture.Black(screen, dest) && !PlayerCapture.Black(player, source), "Black detection");
        foreach (bool direct in new[] { false, true })
        {
            var bytes = WindowsSurface.Encode(screen, direct, patch: new(player, source, dest));
            using var buffer = new MemoryStream(bytes);
            using var image = new System.Drawing.Bitmap(buffer);
            System.Drawing.Color Pixel(int x, int y) =>
                image.GetPixel(x * image.Width / screen.Width, y * image.Height / screen.Height);
            Expect(Pixel(600, 300).G > 205 && Pixel(1820, 1040).G > 205 &&
                Pixel(440, 600).B > 180 && Pixel(1200, 1140).B > 180, "Bad playback crop or scaling");
            Expect(PlayerCapture.Black(screen, dest), "Monitor source modified");
        }
        Console.WriteLine("PASS black plane detection and region-only composite");
    }

    private sealed class TestMonitor : IDisposable
    {
        public int Releases;
        public void Dispose() => Releases++;
    }

    private static void TestDisplay()
    {
        var devices = new List<TestMonitor>();
        int modes = 0;
        using var lease = new DisplayLease(() =>
        {
            var device = new TestMonitor();
            devices.Add(device);
            return device;
        }, () => modes++);
        MonitorState real = new(true, false, false), vdd = new(false, true, true);
        lease.Update(false, default, 0);
        lease.Update(true, real, 1000);
        lease.Update(true, default, 1100);
        lease.Update(true, real, 1400);
        lease.Update(true, vdd, 2000);
        lease.Update(true, default, 2500);
        Expect(devices.Count == 0, "Touched a real screen, existing display or short disconnect");
        lease.Update(true, default, 3000);
        lease.Update(true, default, 3100);
        Expect(lease.Update(true, vdd, 3500) == DisplayStatus.Active, "Display did not come online");
        lease.Update(true, vdd, 3800);
        Expect(devices.Count == 1 && modes == 1, "Duplicate display or repeated mode change");
        lease.Update(true, real with { Virtual = true }, 4000);
        Expect(devices.Single().Releases == 1, "Display not released on reconnect");
        lease.Update(true, default, 5000);
        lease.Update(true, default, 5600);
        lease.Update(false, default, 5650);
        Expect(devices.Count == 2 && devices[1].Releases == 1, "Leaked pending display after hangup");
        lease.Update(true, default, 6000);
        lease.Update(true, default, 6500);
        Expect(lease.Update(true, new(false, true, false), 15000) == DisplayStatus.Failed, "Non-primary claimed as ready");
        lease.Update(true, default, 16000);
        Expect(devices.Count == 3 && devices.All(d => d.Releases == 1), "Display timeout loop");
        using var denied = new DisplayLease(() => throw new UnauthorizedAccessException(), () => modes++);
        denied.Update(true, default, 0);
        Expect(denied.Update(true, default, 500) == DisplayStatus.Failed, "Driver error was not handled");
        try { DisplayDriver.Unpack([0], ""); throw new Exception("Bad driver accepted"); }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS virtual display lifecycle, reconnect, ownership, startup failure and invalid package");
    }

    private static async Task Desktop()
    {
        TestDisplay();
        TestPatch();
        var lan = new LanAddress(IPAddress.Parse("192.168.5.8"), 24);
        Expect(lan.Contains(IPAddress.Parse("192.168.5.45")) &&
            !new[] { "192.168.5.0", "192.168.5.8", "192.168.5.255", "192.168.4.1", "127.0.0.1", "8.8.8.8", "169.254.1.2" }
                .Any(ip => lan.Contains(IPAddress.Parse(ip))), "Bad LAN boundary");
        Expect(!new DesktopInput(DesktopAction.Text, Text: "abc\0").Valid &&
            !new DesktopInput(DesktopAction.Text, Text: new string('字', 513)).Valid, "Unbounded text packet");
        var routes = DesktopLan.Routes([lan, new(IPAddress.Parse("10.8.1.3"), 24)],
            ["192.168.5.45", "10.8.1.10", "192.168.5.255", "8.8.8.8", "10.8.1.3"]).ToArray();
        Expect(routes.Length == 2 && routes[0].Local.Equals(lan.Address) && routes[1].Peer.Equals(IPAddress.Parse("10.8.1.10")),
            "Invalid LAN route priority or scope");
        Expect(MainWindow.CaptureGap(true, true, 50) <= 16 && MainWindow.CaptureGap(true, true, 500) >= 40,
            "Video gaps confused with idle desktop");
        Expect(MainWindow.RelayDepth(true, 120, 50000) == 2 &&
            MainWindow.RelayDepth(false, 120, 50000) == 1 && MainWindow.RelayDepth(true, 120, 1) == 1 &&
            MainWindow.RelayDepth(true, 320, 50000) == 1 && MainWindow.RelayDepth(true, 120, 210000) == 1,
            "Unexpected relay queue depth");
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
            // The first decoded frame can precede WPF's first layout of the Image.
            viewer.UpdateLayout();
            Expect(screen.ActualWidth > 0 && screen.ActualHeight > 0, "Remote image has no input area");
            fake.Inputs.Clear();
            foreach (var routed in new[] { UIElement.PreviewKeyDownEvent, UIElement.PreviewKeyUpEvent })
                screen.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(screen)!, 0, Key.A)
                { RoutedEvent = routed });
            var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.MouseWheelEvent };
            screen.RaiseEvent(wheel);
            Expect(wheel.Handled, "Viewer ignored wheel input");
            await Until(() => fake.Inputs.Any(i => i.Action == DesktopAction.Wheel && i.Value == 120),
                "Wheel did not reach " + name);
            Expect(fake.Inputs.Take(2).SequenceEqual(new[] {
                new DesktopInput(DesktopAction.KeyDown, Value: 65),
                new DesktopInput(DesktopAction.KeyUp, Value: 65)
            }), "Key events missing or reordered");
            Expect(to.RemoteWindow!.Topmost, "No visible stop indicator");
            Expect(!from.UseVirtualDisplay.IsEnabled && !to.UseVirtualDisplay.IsEnabled, "Display setup during session");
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
            Expect(b.DisplayOptions.IsVisible && b.UseVirtualDisplay.IsChecked == false &&
                b.UseVirtualDisplay.IsEnabled, "Display settings should be local and opt-in");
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
            // Exercise the same preference change made after the local helper is ready.
            // Never install a driver or switch the test computer's actual monitor.
            a.SaveDisplay(true);
            b.SaveDisplay(true);
            Expect(a.Status.Text == "即時同步" && b.Status.Text == "即時同步", "Display preference interrupted presence");
            await Connect(a, b, "測試電腦 B", right, true);
            var remote = a.RemoteWindow!;
            await Until(() => remote.ActiveMode == CaptureMode.WGC && remote.SourcePicker.IsVisible,
                "Capture mode not advertised");
            await Until(() => remote.OpenPlayer.IsVisible, "No video capabilities reply");
            right.Video = VideoStatus.Restored;
            await Until(() => remote.Video == VideoStatus.Restored, "Missing restored indicator");
            right.Video = VideoStatus.Normal;
            await Until(() => remote.Video == VideoStatus.Normal, "Stale video indicator");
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
            Expect(!remote.SourcePicker.IsEnabled && !remote.OpenPlayer.IsEnabled,
                "Protected video should disable source changes and playback");
            right.ProtectedContent = false;
            var start = right.DirectFrames;
            await Task.Delay(2000);
            Expect(a.RemoteWindow != null &&
                FindVisual<TextBlock>(a.RemoteWindow, t => t.IsVisible && t.Text.Contains("遮蔽")) == null, "Stale protection warning");
            Expect(a.RemoteWindow?.Direct == true && right.DirectFrames > start + 1, "LAN stream stalled");
            Console.WriteLine($"PASS authenticated loopback, 1080p synthetic frames in 2 s: {right.DirectFrames-start}");
            if (Environment.GetEnvironmentVariable("MYLINK_VIDEO_CHECK") == "1")
                await MeasureVideo(remote, right);
            var relayed = right.CloudFrames;
            right.CloudDelay = 90;
            a.DropLocalRoute();
            await Until(() => a.RemoteWindow is { Direct: false } && right.CloudFrames >= relayed + 3, "Relay failover stalled");
            await Until(() => !remote.Direct && a.PendingFrames == 2, "No pipelining on a delayed relay");
            right.CloudDelay = 0;
            remote.SourcePicker.SelectedIndex = (int)CaptureMode.DXGI;
            await Until(() => a.RemoteWindow == null || remote.Direct ||
                (remote.ActiveMode == CaptureMode.DXGI && remote.SourcePicker.IsEnabled &&
                right.ActiveMode == CaptureMode.DXGI), "Relay source change failed");
            Expect(a.RemoteWindow == remote && !remote.Direct, $"Relay interrupted during source change: {remote.ActiveMode}/{right.ActiveMode} {a.Message.Text}/{b.Message.Text}");
            Console.WriteLine("PASS live LAN to relay fallback, IME composition and Unicode");
            var beforeRetry = right.DirectFrames;
            await Until(() => remote.Direct && right.DirectFrames > beforeRetry + 2, "LAN never recovered");
            Expect(remote.HasFrame && remote.ActiveMode == CaptureMode.DXGI, "Recovery reset the viewer");
            Console.WriteLine("PASS automatic return to LAN on same call with reversed TCP direction");
            right.Video = VideoStatus.Black;
            await Until(() => remote.Video == VideoStatus.Black, "Missing black frame warning");
            await Click(a, remote.OpenPlayer);
            await Until(() => b.RemoteWindow?.Player?.IsVisible == true, "Missing host player");
            var player = b.RemoteWindow!.Player!;
            Expect(!player.Ready, "A remote command opened a file");
            await Click(a, remote.OpenPlayer);
            await Task.Delay(150);
            Expect(player == b.RemoteWindow?.Player, "Duplicate player");
            await Click(b, b.RemoteWindow!.Disconnect);
            await Until(() => a.RemoteWindow == null && b.RemoteWindow == null, "Stop did not disconnect both");
            Expect(!player.IsVisible, "Player left open");
            Console.WriteLine("PASS live video reporting, empty player on demand and stop");
            Expect(right.Releases == 2, "Inputs not released on fallback and stop");
            await Connect(b, a, "新辦公室", left, true);
            Console.WriteLine("PASS immediate two-way desktop after enabling virtual display on both live profiles");
            Expect(await http.GetFromJsonAsync<string>("fixture") == "", "Connection sent a redundant login message");
            left.Available = false;
            await Until(() => a.RemoteWindow == null && b.RemoteWindow == null, "Lock did not disconnect");
            Expect(left.Releases == 1, "Inputs not released on lock");
            b.AllowDesktop.IsChecked = false;
            b.AllowDesktop.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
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
            b.AllowDesktop.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Expect(!b.PairButton.IsVisible && !c.PairButton.IsVisible, "Unexpected change in device roles");
            await Until(() => b.Rows.Items.Cast<MainWindow.DeviceCard>().Count(r => r.Device.DeviceControl) == 3,
                "Missing third verified device");
            await Connect(c, b, "測試電腦 B", right);
            DoubleClick(a, "Code only");
            await Until(() => a.RemoteWindow == null, "Busy client accepted second call");
            Expect(c.RemoteWindow?.HasFrame == true, "Busy rejection interrupted original call");
            await Click(c, c.RemoteWindow!.Disconnect);
            await Until(() => b.RemoteWindow == null && c.RemoteWindow == null, "Viewer stop did not end session");
            // Pausing inbound control must still allow outgoing calls.
            b.AllowDesktop.IsChecked = false;
            b.AllowDesktop.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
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
