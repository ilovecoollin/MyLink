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
        var player = new LocalVideoWindow();
        player.Show();
        try
        {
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
        finally { player.Close(); }
        Console.WriteLine("PASS local compatible playback");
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

    private static void CheckInputBatches()
    {
        // Never send test input to the workstation. Substitute the Win32 boundary.
        var events = new List<WindowsSurface.Input>();
        uint accepted = 2;
        uint Record(uint count, ref WindowsSurface.Input first, int size)
        {
            Expect(size == 40, "Unexpected Windows x64 INPUT layout");
            var batch = System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref first, (int)count);
            events.AddRange(batch.ToArray());
            return Math.Min(count, accepted);
        }
        var box = new System.Drawing.Rectangle(0, 0, 1920, 1080);
        var live = new DesktopOutput(1, box, box, "WinDisc");
        using var surface = new WindowsSurface(Record, () => live, live with { Device = "DISPLAY1" });
        var down = new DesktopInput(DesktopAction.Down, 50000, 11000);
        var up = down with { Action = DesktopAction.Up };
        Expect(!surface.OutputReady && !surface.Apply(down) &&
            !surface.Apply(new(DesktopAction.KeyDown, Value: 65)) && events.Count == 0,
            "Input was sent to a disconnected desktop");
        live = live with { Device = "DISPLAY1" };
        Expect(surface.OutputReady, "Input did not resume with an active primary");
        accepted = 1;
        Expect(!surface.Apply(down) && surface.Apply(up) && surface.Release() && events.Count == 2,
            "Partial click counted as a pressed button");
        var expected = live.Map(down.X, down.Y);
        Expect(events[0].Mouse.Flags == 0xC001 && events[0].Mouse.X == expected.X &&
            events[0].Mouse.Y == expected.Y && events[1].Mouse.Flags == 2,
            "Absolute motion must precede the click");
        accepted = 2;
        Expect(surface.Apply(down) && surface.Apply(new(DesktopAction.KeyDown, Value: 160)), "Press rejected");
        accepted = 0;
        Expect(!surface.Apply(up) && !surface.Release(), "Blocked release lost");
        accepted = 2;
        events.Clear();
        Expect(surface.Apply(DesktopInput.Reset) && surface.Release() && events.Count == 2 &&
            events[0].Keyboard is { VirtualKey: 0, Scan: 0x2A, Flags: 10 } && events[1].Mouse.Flags == 4,
            "Reset must release each held key or button exactly once");
        foreach (var (code, scan, flags) in new[] { (160, 0x2A, 8), (161, 0x36, 8), (162, 0x1D, 8),
            (163, 0x1D, 9), (164, 0x38, 8), (165, 0x38, 9), (91, 0x5B, 9), (92, 0x5C, 9) })
        {
            events.Clear();
            var press = new DesktopInput(DesktopAction.KeyDown, Value: (short)code);
            var lift = press with { Action = DesktopAction.KeyUp };
            Expect(surface.Apply(press) && surface.Apply(press) && surface.Apply(lift) && surface.Apply(lift),
                "Modifier tap rejected");
            Expect(events.Count == 2 && events.All(e => e.Type == 1 && e.Keyboard.VirtualKey == 0 &&
                e.Keyboard.Scan == scan) && events[0].Keyboard.Flags == flags && events[1].Keyboard.Flags == (flags | 2),
                "Missing physical modifier scan or repeated key " + code);
        }
        events.Clear();
        Expect(surface.Apply(new(DesktopAction.KeyDown, Value: 163)) &&
            surface.Apply(new(DesktopAction.KeyDown, Value: 164)) &&
            !surface.Apply(new(DesktopAction.KeyDown, Value: 46)) &&
            surface.Apply(new(DesktopAction.KeyUp, Value: 46)) && surface.Release() &&
            events.Count == 4 && events.All(e => e.Keyboard.VirtualKey != 46), "Secure attention forwarded");
        Console.WriteLine("PASS physical left/right Shift, Ctrl, Alt, Win, repeat suppression and secure attention rejection");
        events.Clear();
        live = live with { Monitor = 2 };
        Expect(!surface.Apply(down) && events.Count == 0, "Input on unseen replacement monitor");
        live = live with { Monitor = 1 };
        surface.DisplayLost();
        Expect(!surface.Apply(down) && events.Count == 0, "Reused monitor before new frame");
        Console.WriteLine("PASS Windows click positioning, partial input, failed release and reset");
    }

    private static void CheckRoutedLan()
    {
        // Fixtures for two ordinary private LANs and a faster, unrelated virtual adapter.
        var office = new LanAddress(IPAddress.Parse("10.11.12.7"), 24, 1000, 11, true);
        var lab = new LanAddress(IPAddress.Parse("10.42.23.15"), 22, 2500, 13, true);
        var guest = new LanAddress(IPAddress.Parse("192.168.128.1"), 20, 10000, 54);
        foreach (var (own, peer) in new[] { (office, lab), (lab, office) })
        {
            var advertised = new[] { peer.Address.ToString() };
            DesktopLan.Route[] Check(int via) => DesktopLan.Routes([guest, own], advertised, [peer.Prefix],
                [peer.Mbps], 1, _ => via).ToArray();
            Expect(Check(own.Interface) is [{ Routed: true, Mbps: 1000 } entry] &&
                entry.Local.Equals(own.Address) && entry.Peer.Equals(peer.Address), "Routed interface or link speed mismatch");
            Expect(Check(guest.Interface).Length == 0 && Check(0).Length == 0, "Used wrong or missing route");
            Expect(!DesktopLan.Routes([own], advertised).Any(), "Routed to a legacy peer");
            Expect(!DesktopLan.Routes([own], advertised, [peer.Prefix], [1000], 0, _ => own.Interface).Any(),
                "Proposed a remote interface with no gateway");
        }
        foreach (var ip in new[] { "8.8.8.8", "::1", "127.0.0.1", "169.254.2.3", "10.11.12.7",
            "10.11.12.0", "10.11.12.255", "10.42.20.0", "10.42.23.255", "10.1", "224.0.0.1" })
            Expect(!DesktopLan.Routes([office], [ip], [22], [1000], 1, _ => 11).Any(), "Invalid routed peer " + ip);
        var same = new LanAddress(IPAddress.Parse("172.16.5.7"), 24, 2500, 4, true);
        var options = DesktopLan.Routes([office, same], ["10.42.23.15", "10.11.12.8", "172.16.5.12"],
            [22, 24, 24], [2500, 100, 1000], 7, ip => ip.Equals(lab.Address) ? 11 : 0).ToArray();
        Expect(options is [{ Routed: false, Mbps: 1000 }, { Routed: false, Mbps: 100 }, { Routed: true }],
            "Expected fastest same-subnet pair, then remaining local and routed pairs");
        Expect(!DesktopLan.Routes([office], ["10.42.23.15"], [], [1000], 1, _ => 11).Any() &&
            !DesktopLan.Routes([office], ["10.42.23.15"], [32], [1000], 1, _ => 11).Any(),
            "Malformed interface metadata");
        Console.WriteLine("PASS routed private subnets both ways, best Windows interface, link ranking, legacy and invalid route rejection");
    }

    private static async Task Transport()
    {
        CheckInputBatches();
        CheckRoutedLan();
        foreach (var full in new[] { new System.Drawing.Rectangle(0, 0, 1920, 1080),
            new System.Drawing.Rectangle(-3840, -720, 5760, 2160), new System.Drawing.Rectangle(0, 0, 4480, 1440) })
        {
            var target = new DesktopOutput(1, new System.Drawing.Rectangle(0, 0, 1920, 1080), full);
            foreach (ushort x in new ushort[] { 0, 32768, 65535 })
            foreach (ushort y in new ushort[] { 0, 32768, 65535 })
            {
                var mapped = target.Map(x, y);
                Expect((mapped.X * full.Width >> 16) + full.Left == (int)Math.Round(x * 1919d / 65535) &&
                    (mapped.Y * full.Height >> 16) + full.Top == (int)Math.Round(y * 1079d / 65535),
                    "Input outside captured primary");
            }
            Expect(target != (target with { Monitor = 2 }), "Same-resolution hot-plug lost");
        }
        Expect(!WindowsSurface.TryDuplication(CaptureMode.WGC, true) &&
            WindowsSurface.TryDuplication(CaptureMode.WGC, false) &&
            WindowsSurface.TryDuplication(CaptureMode.DXGI, true) &&
            !WindowsSurface.TryDuplication(CaptureMode.GDI, true), "Unexpected virtual capture fallback");
        Console.WriteLine("PASS primary pixel mapping, negative desktop origins, same-size hot-plug, VDD fallback");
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
        var legacy = new DesktopWindow("Legacy")
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000, Opacity = 0
        };
        try
        {
            legacy.Show();
            legacy.EnableText();
            legacy.Display(decoded, 1, frame.Length);
            var image = FindVisual<Image>(legacy, i => i.Source != null)!;
            var events = new List<DesktopInput>();
            legacy.Control += events.Add;
            image.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
            foreach (Key k in new[] { Key.LWin, Key.F24, Key.LeftShift })
                foreach (var routed in new[] { UIElement.PreviewKeyDownEvent, UIElement.PreviewKeyUpEvent })
                    image.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(image)!, 0, k)
                        { RoutedEvent = routed });
            Expect(!legacy.ShortcutsReady && events is [{ Value: 160, Action: DesktopAction.KeyDown },
                { Value: 160, Action: DesktopAction.KeyUp }], "Sent newer key codes before host support");
            Console.WriteLine("PASS older host receives Shift but no unsupported shortcut packets");
        }
        finally { legacy.Close(); }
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
        using (var separate = new DesktopLan(instance, id, false, [new(IPAddress.Parse("10.0.0.6"), 24)]))
        using (var noAddress = new DesktopLan(instance, id, false, []))
        {
            Expect(!await separate.Connect(viewer.Invitation(), _ => throw new Exception("Unexpected offer")) &&
                separate.Status == RouteStatus.DifferentNetwork, "Missing subnet diagnosis");
            Expect(!await noAddress.Connect(viewer.Invitation(), _ => throw new Exception("Unexpected offer")) &&
                noAddress.Status == RouteStatus.NoRemote, "Missing interface diagnosis");
        }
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
        private static readonly System.Drawing.Rectangle Bounds = new(0, 0, 1920, 1080);
        private DesktopOutput primary = new(1, Bounds, Bounds);
        public DesktopOutput? CapturedOutput { get; private set; }
        public volatile bool SwapDuringCapture;
        public bool MonitorEnabled;
        public void MonitorPlayback() => MonitorEnabled = true;
        public VideoMotion? Film;
        public volatile bool PauseFilm;
        public bool PlayingVideo => Film?.TakeActivity() == true;
        public bool OutputReady { get; set; } = true;
        public List<DesktopInput> Inputs { get; } = [];
        public bool Available { get; set; } = true;
        public bool ProtectedContent { get; set; }
        public VideoStatus Video { get; set; }
        public int Releases;
        public int DirectFrames;
        public int CloudFrames;
        public volatile int CloudDelay;
        public int NetworkDelay, DownloadKbps;
        public volatile Func<DesktopVideo, byte[]>? RelayStream;
        public TestOutput? Audio;
        public bool NoOutput;
        public volatile Func<byte[]>? Pattern;
        public volatile Func<DesktopVideo, byte[]>? Stream;
        public bool ControlHeld { get; private set; }
        public Action? CopySelection;
        public bool Release() { Releases++; ControlHeld = false; return true; }
        public bool BlockInput;
        public Func<DesktopInput, bool>? DashboardButton;
        public long LastMove, LastKey;
        public bool Apply(DesktopInput input)
        {
            if (BlockInput) return false;
            if (input.Action == DesktopAction.Release) ControlHeld = false;
            if (input.Value is 17 or 162 or 163 && input.Action is DesktopAction.KeyDown or DesktopAction.KeyUp)
                ControlHeld = input.Action == DesktopAction.KeyDown;
            if (ControlHeld && input.Action == DesktopAction.KeyDown && input.Value == 67)
                CopySelection?.Invoke();
            if (DashboardButton != null && input.Action is DesktopAction.Down or DesktopAction.Up)
                return DashboardButton(input);
            if (input.Action == DesktopAction.Move) LastMove = System.Diagnostics.Stopwatch.GetTimestamp();
            if (input.Action == DesktopAction.KeyDown) LastKey = System.Diagnostics.Stopwatch.GetTimestamp();
            Inputs.Add(input);
            return true;
        }
        public CaptureMode ActiveMode { get; private set; }
        public bool VirtualDisplay;
        public volatile bool HighBandwidth;
        public byte[] Capture(bool direct, CaptureMode mode, bool virtualDisplay = false, bool highBandwidth = false,
            DesktopVideo? video = null)
        {
            HighBandwidth = highBandwidth;
            VirtualDisplay = virtualDisplay;
            ActiveMode = mode;
            if (SwapDuringCapture)
            {
                SwapDuringCapture = false;
                primary = primary with { Monitor = 2 };
                CapturedOutput = null;
                return [];
            }
            CapturedOutput = primary;
            if (!direct && RelayStream is { } relay && video != null) return relay(video);
            if (direct && Stream is { } stream && video != null) return stream(video);
            if (direct && Pattern is { } pattern) return pattern();
            if (!direct && CloudDelay > 0) Thread.Sleep(CloudDelay);
            using var sample = new System.Drawing.Bitmap(1920, 1080);
            using (var canvas = System.Drawing.Graphics.FromImage(sample))
            {
                canvas.Clear(Film != null && !PauseFilm && Environment.TickCount64 / 1500 % 2 == 0
                    ? System.Drawing.Color.Orange : System.Drawing.Color.SteelBlue);
                int frame = direct ? Interlocked.Increment(ref DirectFrames) : Interlocked.Increment(ref CloudFrames);
                canvas.FillEllipse(System.Drawing.Brushes.Gold, 200 + frame % 250, 200, 100, 100);
            }
            if (MonitorEnabled) Film?.Observe(sample, Environment.TickCount64);
            return WindowsSurface.Encode(sample, direct, highBandwidth: highBandwidth);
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
        DoubleClickTile(tile);
    }

    private static void DoubleClickTile(Border tile)
    {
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

    private sealed class TestDisplayLink : IDisplayLink
    {
        public bool Active { get; private set; }
        public bool Failed => false;
        public bool Headless { get; set; }
        public int Renewals { get; private set; }
        public void Renew() { Renewals++; Active = Headless; }
        public void Release() => Active = false;
        public void Dispose() => Release();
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
        TestViewport();
        TestPatch();
        TestDesktopActivity();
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
        VideoPolicy();
        RelayPolicy();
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
        var ids = new List<string>();
        MainWindow Open(FakeSurface fake, bool loopback = true, TestDisplayLink? link = null)
        {
            var store = new ProfileStore(Path.GetFullPath($"artifacts/desktop-{Guid.NewGuid():N}.dat"));
            stores.Add(store);
            var file = Path.GetFullPath($"artifacts/id-{Guid.NewGuid():N}.dat");
            ids.Add(file);
            var quick = new AssistIdentity(file);
            quick.Load();
            quick.Bind((123456788 + ids.Count).ToString());
            var view = new MainWindow(store, _ => new PersonalService(origin))
            {
                QuickIdentity = quick,
                HasDisplayDriver = () => link != null,
                StartDisplay = setup => !setup && link != null ? Task.FromResult<IDisplayLink>(link) :
                    throw new InvalidOperationException("Unexpected driver installation"),
                PasteBoard = new TestClipboard(),
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000, Top = -20000, Opacity = 0, CreateSurface = () => fake,
                RelayReceiver = receiver => DelayRelay(receiver, fake),
                CreateAudio = () => fake.Audio = new TestOutput(fake.NoOutput),
                LocalNetworks = () => loopback ? [new LanAddress(IPAddress.Loopback, 32, 1000)] : []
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
            Expect(viewer?.HasFrame == true && to.RemoteWindow == null && to.HostControlsAvailable,
                "No viewer or sharing controls: " + from.Message.Text + " / " + to.Message.Text);
            var screen = FindVisual<Image>(viewer!, i => i.Source != null)!;
            Expect(viewer!.ScalePicker.SelectedIndex == (int)DesktopScale.Fit &&
                ((DesktopViewport)screen.Parent).Scale == DesktopScale.Fit, "Viewer did not start fitted");
            Expect(viewer!.Modern && screen.Source.Width > 0 && screen.Source.Width <= 1920, "Bad display");
            if (direct)
                await Until(() => viewer.Direct && screen.Source is System.Windows.Media.Imaging.BitmapSource { PixelWidth: 1920 }, "No authenticated direct desktop");
            else Expect(!viewer.Direct && screen.Source.Width <= 1440, "Relay should stay active");
            // The first decoded frame can precede WPF's first layout of the Image.
            viewer.UpdateLayout();
            Expect(screen.ActualWidth > 0 && screen.ActualHeight > 0, "Remote image has no input area");
            Expect(!InputMethod.GetIsInputMethodEnabled(screen), "Local IME intercepts remote keys");
            var ime = FindVisual<TextBox>(viewer, _ => true)!;
            Expect(InputMethod.GetIsInputMethodEnabled(ime), "Explicit local composition disabled");
            void Hover(RoutedEvent routed) => screen.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0)
                { RoutedEvent = routed });
            void Stroke(Key key)
            {
                foreach (var routed in new[] { UIElement.PreviewKeyDownEvent, UIElement.PreviewKeyUpEvent })
                    screen.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(screen)!, 0, key)
                        { RoutedEvent = routed });
            }
            fake.Inputs.Clear();
            Hover(UIElement.MouseEnterEvent);
            Key[] remoteKeys = [Key.A, Key.D1, Key.OemComma, Key.Space, Key.Down, Key.Enter, Key.LeftShift, Key.RightShift];
            foreach (var key in remoteKeys) Stroke(key);
            Hover(UIElement.MouseLeaveEvent);
            Stroke(Key.Z);
            Hover(UIElement.MouseEnterEvent);
            var lateCommit = new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, ime, "遲到的選字"))
                { RoutedEvent = TextCompositionManager.PreviewTextInputEvent };
            ime.RaiseEvent(lateCommit);
            Expect(lateCommit.Handled, "Stale local IME commit escaped after pointer reentry");
            Stroke(Key.B);
            var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.MouseWheelEvent };
            screen.RaiseEvent(wheel);
            Expect(wheel.Handled, "Viewer ignored wheel input");
            await Until(() => fake.Inputs.Any(i => i.Action == DesktopAction.Wheel && i.Value == 120),
                "Wheel did not reach " + name);
            var strokes = fake.Inputs.Where(i => i.Action is DesktopAction.KeyDown or DesktopAction.KeyUp or DesktopAction.Text);
            Expect(strokes.SequenceEqual(remoteKeys.Append(Key.B).SelectMany(key => new[] {
                new DesktopInput(DesktopAction.KeyDown, Value: (short)KeyInterop.VirtualKeyFromKey(key)),
                new DesktopInput(DesktopAction.KeyUp, Value: (short)KeyInterop.VirtualKeyFromKey(key))
            })), "Remote IME key lost, reordered, committed locally or sent outside the image");
            Console.WriteLine($"PASS remote IME keys, candidate selection and pointer boundary, direct={viewer.Direct}");
            await Until(() => viewer.ShortcutsReady, "Missing shortcut capability");
            await CheckShortcuts(viewer, screen, fake);
            Expect(!to.Topmost && to.SharingLabel.Text.Contains("正在控制本機") &&
                (to.InTray || to.StopControl.IsVisible) && to.TrayStopControl!.Available, "Missing host controls");
            Expect(!from.CanPrepareDisplay && !to.CanPrepareDisplay, "Display setup during session");
            Hover(UIElement.MouseLeaveEvent);
            fake.Inputs.Clear();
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
            await VerifyButtons(viewer, fake);
        }

        async Task CheckShortcuts(DesktopWindow viewer, Image screen, FakeSurface fake)
        {
            void KeyEvent(Key key, RoutedEvent action) => screen.RaiseEvent(new KeyEventArgs(
                Keyboard.PrimaryDevice, PresentationSource.FromVisual(screen)!, 0, key) { RoutedEvent = action });

            async Task Verify(params short[] codes)
            {
                await Until(() => fake.Inputs.Count(i => i.Action == DesktopAction.KeyUp) >= codes.Length,
                    "Lost chord " + string.Join("+", codes));
                var received = fake.Inputs.Where(i => i.Action is DesktopAction.KeyDown or DesktopAction.KeyUp)
                    .Select(i => i.Action == DesktopAction.KeyDown ? i.Value : -i.Value);
                Expect(received.SequenceEqual(codes.Select(c => (int)c).Concat(codes.Reverse().Select(c => -c))),
                    "Wrong chord order, duplicate modifier or reserved Delete");
                fake.Inputs.Clear();
            }
            fake.Inputs.Clear();
            foreach (Key[] chord in new Key[][] {
                [Key.LeftCtrl, Key.C], [Key.RightCtrl, Key.V], [Key.LeftShift, Key.A],
                [Key.LeftCtrl, Key.RightShift, Key.Escape], [Key.LeftAlt, Key.F4],
                [Key.RightAlt, Key.Left], [Key.LWin, Key.Space], [Key.LeftCtrl, Key.F24],
                [Key.LeftAlt, Key.Tab], [Key.LWin, Key.E], [Key.LWin, Key.D], [Key.LeftAlt, Key.LeftShift, Key.Tab] })
            {
                KeyEvent(chord[0], UIElement.PreviewKeyDownEvent);
                foreach (var k in chord) KeyEvent(k, UIElement.PreviewKeyDownEvent);
                foreach (var k in chord.Reverse()) KeyEvent(k, UIElement.PreviewKeyUpEvent);
                await Verify(chord.Select(k => (short)KeyInterop.VirtualKeyFromKey(k)).ToArray());
            }
            KeyEvent(Key.LeftCtrl, UIElement.PreviewKeyDownEvent);
            KeyEvent(Key.RightAlt, UIElement.PreviewKeyDownEvent);
            KeyEvent(Key.Delete, UIElement.PreviewKeyDownEvent);
            KeyEvent(Key.Delete, UIElement.PreviewKeyUpEvent);
            KeyEvent(Key.RightAlt, UIElement.PreviewKeyUpEvent);
            KeyEvent(Key.LeftCtrl, UIElement.PreviewKeyUpEvent);
            await Verify(162, 165);
            KeyEvent(Key.LeftAlt, UIElement.PreviewKeyDownEvent);
            screen.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseLeaveEvent });
            KeyEvent(Key.Tab, UIElement.PreviewKeyDownEvent);
            KeyEvent(Key.LeftAlt, UIElement.PreviewKeyUpEvent);
            await Until(() => fake.Inputs.Any(i => i.Action == DesktopAction.Release), "Modifier stuck on pointer leave");
            screen.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
            KeyEvent(Key.LeftAlt, UIElement.PreviewKeyUpEvent);
            KeyEvent(Key.LeftCtrl, UIElement.PreviewKeyDownEvent);
            screen.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, screen, null)
                { RoutedEvent = UIElement.LostKeyboardFocusEvent });
            await Until(() => fake.Inputs.Count(i => i.Action == DesktopAction.Release) == 2, "Focus loss kept Ctrl");
            Expect(fake.Inputs.Count == 4 && fake.Inputs[0].Value == 164 && fake.Inputs[2].Value == 162,
                "Input outside viewer or orphaned release");
            fake.Inputs.Clear();
            Expect(!viewer.ForwardingModifiers, "Background test window took local modifiers");
            Expect(DesktopModifiers.SystemModifier(91) && DesktopModifiers.SystemModifier(165)
                && !DesktopModifiers.SystemModifier(65) && !DesktopModifiers.SystemModifier(9) &&
                !DesktopModifiers.SystemModifier(46), "Native filter should only process system modifiers");
            var before = screen.RenderSize;
            Button Tool(string tip) => FindVisual<Button>(viewer, b => Equals(b.ToolTip, tip))!;
            void Press(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Press(Tool("釘選工具列"));
            viewer.HideTools();
            Expect(viewer.Pinned && viewer.ToolsVisible, "Pinned tools hidden");
            Press(Tool("顯示與擷取"));
            await Until(() => viewer.SourcePicker.IsVisible && viewer.OpenPlayer.IsVisible, "Capture menu missing");
            viewer.UpdateLayout();
            var original = viewer.Selection;
            Expect(viewer.ScalePicker.IsVisible && viewer.ScalePicker.Items.Count == 3, "Scale selector missing");
            viewer.ScalePicker.SelectedIndex = (int)DesktopScale.Automatic;
            viewer.UpdateLayout();
            Expect(viewer.Selection == original && ((DesktopViewport)screen.Parent).Scale == DesktopScale.Automatic,
                "Local zoom did not switch independently of stream settings");
            viewer.ScalePicker.SelectedIndex = (int)DesktopScale.Fit;
            viewer.UpdateLayout();
            Expect(viewer.CodecPicker.IsVisible && viewer.CodecPicker.Items.Count == 4 &&
                viewer.QualityPicker.IsVisible && viewer.QualityPicker.Items.Count is 3 or 4 &&
                viewer.ResolutionPicker.IsVisible && viewer.ResolutionPicker.Items.Count == 6 &&
                viewer.FpsPicker.IsVisible && viewer.FpsPicker.Items.Count == 4 &&
                viewer.FpsPicker.TranslatePoint(new Point(0, viewer.FpsPicker.ActualHeight), viewer).Y <= viewer.ActualHeight,
                "Video settings missing or clipped");
            Press(Tool("鍵盤與滑鼠"));
            viewer.UpdateLayout();
            Expect(viewer.ResetInput.IsVisible && !viewer.SourcePicker.IsVisible, "Keyboard tools missing");
            Press(Tool("取消釘選"));
            viewer.HideTools();
            viewer.UpdateLayout();
            Expect(!viewer.ToolsVisible && screen.RenderSize == before, "Floating bar changed desktop size");
            Console.WriteLine($"PASS direct chords, reserved Delete, compact menus, pin and collapse, direct={viewer.Direct}");
        }

        async Task VerifyHostDashboard(MainWindow host, MainWindow controller, FakeSurface surface)
        {
            var viewer = controller.RemoteWindow!;
            var direct = viewer.Direct;
            async Task StillSharing(string action)
            {
                long before = viewer.FramesPresented;
                await Until(() => controller.RemoteWindow != viewer || viewer.FramesPresented >= before + 4,
                    $"Frames stopped during {action}");
                Expect(host.RemoteWindow == null && host.HostControlsAvailable && !host.Topmost &&
                    (host.InTray || host.StopControl.IsVisible) && controller.RemoteWindow == viewer && viewer.Direct == direct,
                    $"Host dashboard {action} interrupted sharing. controls={host.HostControlsAvailable}, " +
                    $"tray={host.InTray}, topmost={host.Topmost}, stop={host.StopControl.IsVisible}, " +
                    $"viewer={controller.RemoteWindow == viewer}, direct={viewer.Direct}/{direct}. " +
                    $"Host {host.Message.Text}, viewer {controller.Message.Text}");
                await VerifyButtons(viewer, surface);
            }

            CardAction(host, host.Rows.Items[0], "重新命名");
            Expect(host.RenameForm.IsVisible, "Rename did not open");
            await StillSharing("open rename");
            await Click(host, FindVisual<Button>(host.RenameForm, b => Equals(b.Content, "取消"))!);
            await StillSharing("cancel rename");
            foreach (var action in new[] { host.CollabButton, host.ChangeButton })
            {
                await Click(host, action);
                Expect(host.LeaveDesktopPanel.IsVisible && host.DevicesPage.IsVisible, "Unconfirmed navigation");
                await Click(host, host.StayButton);
                Expect(!host.LeaveDesktopPanel.IsVisible, "Navigation still pending");
                await StillSharing(action.Name);
            }
            await ClickHostMinimize(host, viewer, surface);
            await Task.Delay(1100);
            await StillSharing("minimize");
            host.RestoreWindow();
            await Until(() => !host.InTray && host.IsVisible, "Host did not restore from tray");
            await StillSharing("restore");
            Console.WriteLine($"PASS host dashboard actions, minimize and restore, direct={direct}");
        }

        async Task VerifyButtons(DesktopWindow viewer, FakeSurface fake)
        {
            var screen = FindVisual<Image>(viewer, i => i.Source != null)!;
            fake.Inputs.Clear();
            foreach (var button in new[] { MouseButton.Left, MouseButton.Right })
            {
                screen.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseMoveEvent });
                foreach (var routed in new[] { UIElement.MouseDownEvent, UIElement.MouseUpEvent })
                {
                    var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, button) { RoutedEvent = routed };
                    screen.RaiseEvent(args);
                    Expect(args.Handled, "Dropped viewer click");
                }
            }
            await Until(() => fake.Inputs.Count(i => i.Action == DesktopAction.Up) >= 2, "Button up lost");
            var clicks = fake.Inputs.Where(i => i.Action is DesktopAction.Down or DesktopAction.Up).ToArray();
            Expect(clicks.Select(i => (i.Action, (int)i.Value)).SequenceEqual(new[] {
                (DesktopAction.Down, 0), (DesktopAction.Up, 0), (DesktopAction.Down, 1), (DesktopAction.Up, 1)
            }), "Wrong click sequence");
            Console.WriteLine($"PASS left and right buttons, direct={viewer.Direct}");
        }

        try
        {
            await UnifiedHome(origin, admin, previous);
            var left = new FakeSurface();
            var right = new FakeSurface();
            var displayA = new TestDisplayLink { Headless = true };
            var displayB = new TestDisplayLink { Headless = true };
            var a = Open(left, link: displayA);
            var b = Open(right, link: displayB);
            await a.ResumeProfile(admin);
            await Until(() => a.Status.Text == "即時同步", "No original owner");
            Expect(a.AcceptPersonalControl && !a.DesktopTip.IsVisible, "Unexpected second authorization");
            Expect(a.PairButton.IsVisible && a.Rows.Items.Cast<MainWindow.DeviceCard>().First().Device.Id == original.Current,
                "Lost owner or duplicate device");
            await b.ResumeProfile(previous);
            await Until(() => b.Status.Text == "即時同步", "Original peer did not resume");
            Expect(b.AcceptPersonalControl && !b.IdleOptions.IsVisible, "Original peer required opt-in");
            Expect(b.IdleMinutesBox.Text == "30" && b.NeverIdle.IsChecked == false,
                "New or upgraded profile must default to 30 minutes");
            async Task SetIdle(string text, bool never, int expected)
            {
                CardAction(b, b.Rows.Items[0], "閒置斷線設定");
                Expect(b.IdleOptions.IsVisible, "Missing idle settings");
                b.NeverIdle.IsChecked = never;
                b.IdleMinutesBox.Text = text;
                await Click(b, b.SaveIdleButton);
                Expect(b.HostIdleMinutes == expected && b.IdleMinutesBox.IsEnabled == !never &&
                    b.Status.Text == "即時同步", "Idle setting changed presence or failed to persist");
            }
            await SetIdle("47", false, 47);
            await SetIdle("0", false, 47);
            await SetIdle("1441", false, 47);
            await SetIdle("abc", false, 47);
            await SetIdle("", true, 0);
            await SetIdle("30", false, 30);
            Console.WriteLine("PASS host idle settings, custom minutes, invalid limits, never and default");
            Expect(b.FindName("AllowDesktop") == null && b.FindName("UseVirtualDisplay") == null,
                "Old checkboxes still present");
            await Until(() => a.Rows.Items.Cast<MainWindow.DeviceCard>().Count(c => c.Device.DeviceControl) == 2, "Missing verified clients");
            await Until(() => a.Rows.Items.Cast<MainWindow.DeviceCard>().Any(c =>
                c.Device.Id == member.Current && c.Number == "ID 123 456 790") &&
                b.Rows.Items.Cast<MainWindow.DeviceCard>().Any(c =>
                c.Device.Id == original.Current && c.Number == "ID 123 456 789"), "Peer IDs did not sync");
            Expect(a.Rows.Items.Cast<MainWindow.DeviceCard>().First().Number == "ID 123 456 789", "Lost own ID");
            Console.WriteLine("PASS personal card IDs synchronized both ways");
            var before = a.Rows.Items.Cast<MainWindow.DeviceCard>().Single(d => d.Device.Id == member.Current);
            CardAction(a, before, "設定別名");
            var third = new FakeSurface();
            var c = Open(third, false);
            await c.ResumeProfile(paired);
            await Until(() => c.Rows.Items.Cast<MainWindow.DeviceCard>().Any(d => d.Title == "新辦公室" && d.CanConnect),
                "Third client did not receive the owner's presence");
            await Until(() => a.Rows.Items.Cast<MainWindow.DeviceCard>().Any(d => d.Title == "Code only" && d.Device.Online),
                "No backup client");
            await Until(() => a.Rows.Items.Cast<MainWindow.DeviceCard>().Any(d =>
                d.Title == "Code only" && d.Number == "ID 123 456 791"), "Missing paired computer ID");
            Expect(!a.Rows.Items.Cast<MainWindow.DeviceCard>().Single(d => d.Title == "Code only").Device.DeviceControl,
                "Client flag granted desktop access without email");
            DoubleClick(c, "新辦公室");
            await Until(() => c.RemoteWindow == null, "Unverified connection accepted");
            Expect(!a.HostControlsAvailable, "Unauthorized offer");
            a.NicknameBox.Text = "  六年甲班  ";
            await Click(a, a.SaveAliasButton);
            MainWindow.DeviceCard Peer() => a.Rows.Items.Cast<MainWindow.DeviceCard>().Single(d => d.Device.Id == member.Current);
            Expect(Peer().Title == "六年甲班" && Peer().Subtitle == "測試電腦 B" && Peer().Number == "ID 123 456 790" &&
                Card(b, 0) == "測試電腦 B" && (await service.Me(admin)).Devices.Single(d => d.Id == member.Current).Name == "測試電腦 B",
                "Alias changed remote identity, ID, or wrong row");
            Preview(a, "windows-desktop");
            CardAction(a, Peer(), "編輯別名");
            a.NicknameBox.Text = "  ";
            await Click(a, a.SaveAliasButton);
            Expect(a.NicknameForm.IsVisible && Peer().Title == "六年甲班", "Empty alias accepted");
            a.NicknameBox.Text = "六甲講桌";
            await Click(a, a.SaveAliasButton);
            Expect(Peer().Title == "六甲講桌", "Edit did not persist");
            CardAction(a, Peer(), "清除別名");
            Expect(Peer().Title == "測試電腦 B", "Missing original name after clear");
            Console.WriteLine("PASS personal aliases after list changes, edit, validation, unchanged service name, clear");
            Expect(a.Status.Text == "即時同步" && b.Status.Text == "即時同步", "Display preference interrupted presence");
            await Connect(a, b, "測試電腦 B", right, true);
            await VerifyDefaultSound(a, b, right, mute:true);
            Expect(!b.IdleOptions.IsEnabled && right.MonitorEnabled, "Missing host idle negotiation or unlocked settings");
            Expect(right.CloudFrames == 0 && right.HighBandwidth, "Direct startup leaked frames to the relay or missed fast link");
            Console.WriteLine("PASS first frame direct, zero relayed images and gigabit quality");
            await CheckPaste(a, b, right, true);
            Expect(displayB.Active && right.VirtualDisplay && displayA.Renewals == 0, "Virtual screen must be active on the host only");
            var remote = a.RemoteWindow!;
            await Until(() => remote.LastInput != null, "No diagnostics negotiation");
            var control = FindVisual<Image>(remote, i => i.Source != null)!;
            right.BlockInput = true;
            control.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.MouseWheelEvent });
            await Until(() => remote.LastInput == InputStatus.Failed, "Blocked mouse not reported");
            right.BlockInput = false;
            await Click(a, remote.ResetInput);
            await Until(() => remote.LastInput == InputStatus.Reset, "No reset feedback");
            await VerifyButtons(remote, right);
            await Until(() => remote.LastInput == InputStatus.Mouse, "Missing click confirmation");
            Console.WriteLine("PASS failed input reported, reset, mouse recovered in same session");
            await VerifyHostDashboard(b, a, right);
            int releases = right.Releases;
            control.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
            control.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(control)!, 0, Key.LeftShift)
                { RoutedEvent = UIElement.PreviewKeyDownEvent });
            await Until(() => right.Inputs.Any(i => i.Action == DesktopAction.KeyDown && i.Value == 160),
                "No held modifier before display change");
            right.OutputReady = false;
            await Until(() => right.Releases > releases, "Did not release on disconnect");
            int wheels = right.Inputs.Count(i => i.Action == DesktopAction.Wheel);
            control.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.MouseWheelEvent });
            await Until(() => remote.LastInput == InputStatus.Failed, "Invisible input not blocked");
            int lastFrame = right.DirectFrames;
            right.OutputReady = true;
            await Until(() => right.DirectFrames > lastFrame + 2, "Did not resume after display change");
            Expect(right.Inputs.Count(i => i.Action == DesktopAction.Wheel) == wheels &&
                right.Releases == releases + 1 && a.RemoteWindow == remote, "Replayed input or reconnected");
            await VerifyButtons(remote, right);
            Console.WriteLine("PASS disconnected display releases held input, rejects blind input and resumes on same connection");
            await Until(() => remote.ActiveMode == CaptureMode.WGC && remote.SourcePicker.Visibility == Visibility.Visible,
                "Capture mode not advertised");
            await Until(() => remote.OpenPlayer.Visibility == Visibility.Visible, "No video capabilities reply");
            right.Video = VideoStatus.Restored;
            await Until(() => remote.Video == VideoStatus.Restored || a.RemoteWindow == null || !b.HostControlsAvailable,
                "Missing restored indicator");
            Expect(remote.Video == VideoStatus.Restored, $"Video interrupted: {a.Message.Text} / {b.Message.Text}");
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
            await VerifySound(a, b, left, right);
            if (Environment.GetEnvironmentVariable("MYLINK_H264_CHECK") == "1")
            {
                if (Environment.GetEnvironmentVariable("MYLINK_TEST_PLAYER") == null)
                {
                    Expect(remote.ResolutionPicker.IsEnabled && remote.QualityPicker.Items.Count == 4,
                        "UHD handshake failed");
                    await MeasureStream(remote, right, left, true);
                }
                remote.ResolutionPicker.SelectedIndex = (int)VideoResolution.FullHd - 1;
                remote.CodecPicker.SelectedIndex = (int)VideoCodec.Avc;
                await Task.Delay(250);
                try { await MeasureStream(remote, right, left); }
                catch
                {
                    Console.WriteLine($"AVC failure: viewer={a.Message.Text}, host={b.Message.Text}, direct={remote.Direct}, visible={remote.IsVisible}");
                    throw;
                }
            }
            var relayed = right.CloudFrames;
            right.CloudDelay = 90;
            a.DropLocalRoute();
            await Until(() => a.RemoteWindow == null || !b.HostControlsAvailable ||
                (!remote.Direct && right.CloudFrames >= relayed + 3), "Relay failover stalled");
            Expect(a.RemoteWindow == remote && b.HostControlsAvailable,
                $"Disconnected on failover: {a.Message.Text} / {b.Message.Text}");
            await Until(() => !remote.Direct && a.PendingFrames == 2, "No pipelining on a delayed relay");
            Expect(!right.HighBandwidth, "Retained direct quality on relay");
            await CheckAudioRoute(a, left, right, false);
            await VerifyButtons(remote, right);
            right.BlockInput = true;
            // The real pointer is always outside these offscreen test windows
            // after releasing mouse capture. Simulate moving back onto the image.
            control.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
            var pressed = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(control)!, 0, Key.A)
                { RoutedEvent = UIElement.PreviewKeyDownEvent };
            control.RaiseEvent(pressed);
            Expect(pressed.Handled, "Key ignored after pointer reentry");
            await Until(() => remote.LastInput == InputStatus.Failed, "Blocked relay keyboard not reported");
            right.BlockInput = false;
            foreach (var routed in new[] { UIElement.PreviewKeyDownEvent, UIElement.PreviewKeyUpEvent })
                control.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(control)!, 0, Key.A)
                    { RoutedEvent = routed });
            await Until(() => remote.LastInput == InputStatus.Keyboard, "No relay keyboard confirmation");
            Console.WriteLine("PASS relay input refusal and recovery");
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
            await CheckAudioRoute(a, left, right, true);
            await VerifyHostStop(a, b, left, right);
            right.Video = VideoStatus.Black;
            await Until(() => remote.Video == VideoStatus.Black, "Missing black frame warning");
            await Click(a, remote.OpenPlayer);
            await Until(() => b.HostPlayer?.IsVisible == true, "Missing host player");
            var player = b.HostPlayer!;
            Expect(!player.Ready, "A remote command opened a file");
            await Click(a, remote.OpenPlayer);
            await Task.Delay(150);
            Expect(player == b.HostPlayer, "Duplicate player");
            await Click(b, b.StopControl);
            await Until(() => a.RemoteWindow == null && !b.HostControlsAvailable, "Stop did not disconnect both");
            Expect(!displayB.Active, "Virtual display retained after stop");
            Expect(!player.IsVisible, "Player left open");
            Console.WriteLine("PASS live video reporting, empty player on demand and stop");
            Expect(right.Releases == 3, "Inputs not released on screen change, fallback and stop");
            await Connect(b, a, "新辦公室", left, true);
            Expect(displayA.Active && left.VirtualDisplay && !displayB.Active, "Reversed virtual display roles");
            Console.WriteLine("PASS immediate two-way desktop after enabling virtual display on both live profiles");
            Expect(await http.GetFromJsonAsync<string>("fixture") == "", "Connection sent a redundant login message");
            await VerifyDefaultSound(b, a, left, mute:false);
            left.Available = false;
            await Until(() => !a.HostControlsAvailable && b.RemoteWindow == null, "Lock did not disconnect");
            Expect(left.Releases == 1, "Inputs not released on lock");
            Expect(left.Audio!.Closed && right.Audio!.Closed, "Lock did not stop audio");
            await b.ResumeProfile(previous with { PauseDesktop = true });
            await Until(() => b.Status.Text == "即時同步" && !b.AcceptPersonalControl, "Legacy pause ignored");
            await Task.Delay(3100);
            DoubleClick(a, "測試電腦 B");
            await Until(() => a.RemoteWindow == null, "Pause ignored");
            Expect(!b.HostControlsAvailable && right.Releases == 3, "Unexpected share while paused");
            // Once the third computer verifies the mailbox, the two non-owner
            // computers can take turns in either direction without the owner.
            await c.ResumeProfile(paired with { Session = null });
            await Until(() => a.Rows.Items.Cast<MainWindow.DeviceCard>().Any(d =>
                d.Title == "Code only" && !d.Device.Online && d.Number == "ID 123 456 791"),
                "Disconnected peer lost its ID");
            Console.WriteLine("PASS offline ID preserved on device card");
            c.DeviceBox.Text = "Code only";
            await Verify(c);
            await b.ResumeProfile(previous);
            await Until(() => b.Status.Text == "即時同步" && b.AcceptPersonalControl, "Default sharing missing");
            Expect(!b.PairButton.IsVisible && !c.PairButton.IsVisible, "Unexpected change in device roles");
            await Until(() => b.Rows.Items.Cast<MainWindow.DeviceCard>().Count(r => r.Device.DeviceControl) == 3,
                "Missing third verified device");
            await Connect(c, b, "測試電腦 B", right);
            await VerifyDefaultSound(c, b, right, mute:true);
            await CheckPaste(c, b, right, true);
            var relayedWindow = c.RemoteWindow!;
            int beforeSwap = right.CloudFrames, beforeRelease = right.Releases;
            right.SwapDuringCapture = true;
            await Until(() => right.Releases > beforeRelease && right.CloudFrames > beforeSwap + 2,
                "Relay failed to refresh after mid-capture swap");
            Expect(c.RemoteWindow == relayedWindow && right.CapturedOutput?.Monitor == 2 &&
                right.Releases == beforeRelease + 1, "Relay reconnected or retained old output");
            await VerifyButtons(relayedWindow, right);
            Console.WriteLine("PASS relay input after same-size monitor replacement during capture");
            await VerifyHostDashboard(b, c, right);
            if (Environment.GetEnvironmentVariable("MYLINK_RELAY_CHECK") == "1")
                await CompareRelay(c, b, third, right);
            await VerifySound(c, b, third, right);
            DoubleClick(a, "Code only");
            await Until(() => a.RemoteWindow == null, "Busy client accepted second call");
            Expect(c.RemoteWindow?.HasFrame == true, "Busy rejection interrupted original call");
            await Click(c, c.RemoteWindow!.Disconnect);
            await Until(() => !b.HostControlsAvailable && c.RemoteWindow == null, "Viewer stop did not end session");
            await SetIdle("", true, 0);
            right.MonitorEnabled = false;
            b.WindowState = WindowState.Minimized;
            await Until(() => b.InTray && !b.IsVisible, "Host did not minimize before request");
            await Connect(c, b, "測試電腦 B", right);
            Expect(b.InTray && !b.IsVisible && b.RemoteWindow == null, "Sharing opened a host window");
            Expect(!right.MonitorEnabled && !b.IdleOptions.IsEnabled, "Never mode started a video probe");
            b.TrayStopControl!.PerformClick();
            await Until(() => !b.HostControlsAvailable && c.RemoteWindow == null, "Tray stop did not end session");
            Expect(b.InTray && !b.IsVisible && !b.TrayStopControl.Available && !b.TrayStopSound!.Available,
                "Tray controls not reset after stop");
            b.RestoreWindow();
            Expect(!b.InTray && b.IsVisible && !b.SharingPanel.IsVisible, "Sharing status survived disconnect");
            Console.WriteLine("PASS incoming call while minimized, tray stop and restore without a floating host window");
            if (Environment.GetEnvironmentVariable("MYLINK_IDLE_CHECK") == "relay")
            {
                await SetIdle("1", false, 1);
                await Task.Delay(3100);
                await Connect(c, b, "測試電腦 B", right);
                var session = c.RemoteWindow!;
                // The host sends frames constantly but has no playback activity.
                // One click after 15 s must extend the deadline past 60 s.
                await Task.Delay(15_000);
                await VerifyButtons(session, right);
                long clicked = Environment.TickCount64;
                while (c.RemoteWindow != null && Environment.TickCount64 - clicked < 66_000) await Task.Delay(100);
                long elapsed = Environment.TickCount64 - clicked;
                Expect(elapsed is >= 59_000 and < 66_000 && c.RemoteWindow == null && !b.HostControlsAvailable &&
                    c.Message.Text.Contains("閒置 1 分鐘") && b.Message.Text.Contains("閒置 1 分鐘"),
                    $"Unexpected relay idle end at {elapsed}: {c.Message.Text} / {b.Message.Text}");
                Console.WriteLine($"PASS relay input extends timeout and static transport expires after {elapsed}ms");
            }
            if (Environment.GetEnvironmentVariable("MYLINK_IDLE_CHECK") == "1")
            {
                await SetIdle("1", false, 1);
                using var motion = right.Film = new VideoMotion();
                await Connect(a, b, "測試電腦 B", right, true);
                await Task.Delay(68_000);
                Expect(a.RemoteWindow?.Direct == true && b.HostControlsAvailable,
                    $"Playing video disconnected: {a.Message.Text} / {b.Message.Text}");
                right.PauseFilm = true;
                var paused = Environment.TickCount64;
                while (a.RemoteWindow != null && Environment.TickCount64 - paused < 68_000) await Task.Delay(100);
                long elapsed = Environment.TickCount64 - paused;
                Expect(elapsed is > 51_000 and < 68_000 && a.RemoteWindow == null && !b.HostControlsAvailable &&
                    a.Message.Text.Contains("閒置 1 分鐘") && b.Message.Text.Contains("閒置 1 分鐘") && b.IdleOptions.IsEnabled,
                    $"Unexpected idle end at {elapsed}: {a.Message.Text} / {b.Message.Text}");
                right.Film = null;
                Console.WriteLine($"PASS silent synthetic video 68s on direct, idle after pause {elapsed}ms on both peers");
            }
            // Pausing inbound control must still allow outgoing calls.
            await b.ResumeProfile(previous with { PauseDesktop = true });
            await Until(() => b.Status.Text == "即時同步" && !b.AcceptPersonalControl, "Legacy pause ignored");
            await Connect(b, c, "Code only", third);
            await service.Logout(previous);
            await Until(() => !c.HostControlsAvailable && b.RemoteWindow == null, "Remote client exit did not stop sharing");
            Expect(third.Releases == 1, "Held keys not released after disconnect");
            Expect(!(await service.Me(admin)).Devices.Single(d => d.Id == member.Current).DesktopEnrolled, "Logout retained grant");
            Console.WriteLine("PASS two-way desktop, old sessions without re-login or mail, logout revoked, WPF double-click, JPEG, keyboard, wheel, stop, lock, pause, disconnect, backup denial, owner preservation, non-owner pair both ways, busy rejection");
        }
        finally
        {
            foreach (var window in windows) window.Close();
            foreach (var store in stores) store.Forget();
            foreach (var file in ids)
            {
                File.Delete(file);
                File.Delete(file + ".security.log");
            }
        }
    }
}
