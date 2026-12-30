using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MyLink;
using CaptureMode = MyLink.CaptureMode;

internal static partial class Program
{
    private static unsafe void Hardware()
    {
        VideoPolicy();
        Console.WriteLine($"Worker primary resolution {DesktopOutput.Read()?.Area}");
        foreach (var hevc in new[] { true, false }) HardwareCodec(hevc);
    }

    private static unsafe void HardwareCodec(bool hevc)
    {
        Console.WriteLine(hevc ? "Testing HEVC" : "Testing AVC");
        using var encoder = new DesktopVideo { Enabled = true };
        encoder.Configure(new VideoSettings(hevc ? VideoCodec.Hevc : VideoCodec.Avc, VideoQuality.Auto, FrameTarget.Auto));
        using var decoder = new DesktopVideo();
        var input = new byte[1920 * 1080 * 4];
        for (int i = 0; i < 150; i++)
        {
            encoder.CaptureStart = Stopwatch.GetTimestamp();
            Array.Fill(input, (byte)((i % 2) * 255), 0, 1920 * 400);
            byte[] frame;
            fixed (byte* p = input)
                frame = encoder.Encode(1920, 1080, 0, 0, (nint)p, 7680)
                    ?? throw new InvalidOperationException($"Encode error {encoder.Failure:X8} at {i}");
            Expect(DesktopVideo.IsHevc(frame) == hevc, $"Unexpected codec fallback {encoder.Failure:X8}");
            var output = decoder.Decode(frame) ?? throw new InvalidOperationException($"Decode error {decoder.Failure:X8} at {i}");
            Expect(Math.Abs(output[200] - input[200]) < 20 && output[^4] < 20, $"Wrong frame at {i}");
        }
        Console.WriteLine("PASS hardware frame order, 150 frames including GOP transition");
        encoder.Dispose();
        decoder.Dispose();
        Vortice.Direct3D11.D3D11.D3D11CreateDevice(null, Vortice.Direct3D.DriverType.Hardware,
            Vortice.Direct3D11.DeviceCreationFlags.BgraSupport, [Vortice.Direct3D.FeatureLevel.Level_11_0],
            out var device, out Vortice.Direct3D11.ID3D11DeviceContext context).CheckError();
        using (device)
        using (context)
        using (var tex = device.CreateTexture2D(new Vortice.Direct3D11.Texture2DDescription(
            Vortice.DXGI.Format.B8G8R8A8_UNorm, 3840, 2160, 1, 1, Vortice.Direct3D11.BindFlags.RenderTarget)))
        using (var target = device.CreateRenderTargetView(tex))
        {
            for (int i = 0; i < 60; i++)
            {
                context.ClearRenderTargetView(target, new Vortice.Mathematics.Color4(1, i%2, 0, 1));
                encoder.CaptureStart = Stopwatch.GetTimestamp();
                var packet = encoder.Encode(3840, 2160, device.NativePointer, tex.NativePointer)
                    ?? throw new InvalidOperationException($"4K encode failure {encoder.Failure:X8}");
                var output = decoder.Decode(packet) ?? throw new InvalidOperationException($"4K decode failure {decoder.Failure:X8}");
                Expect(output[2] > 200 && Math.Abs(output[1] - i % 2 * 255) < 35, "Incorrect color conversion");
            }
        }
        Console.WriteLine("PASS 4K texture to 1080p hardware, 60 color transitions");
        encoder.Dispose();
        decoder.Dispose();
        using var pattern = new TestTexture(true);
        encoder.Rate.Start(1000);
        foreach (var (choice, w) in new[] { (VideoResolution.Original, 3840), (VideoResolution.Qhd, 2560),
            (VideoResolution.FullHd, 1920), (VideoResolution.Hd, 1280), (VideoResolution.Uhd, 3840) })
        {
            var quality = choice == VideoResolution.Uhd ? VideoQuality.Ultra : VideoQuality.Auto;
            encoder.Configure(new VideoSettings(hevc ? VideoCodec.Hevc : VideoCodec.Avc, quality, FrameTarget.Fps60, choice));
            for (int i = 0; i < 6; ++i)
            {
                var packet = pattern.Encode(encoder, i);
                Expect(packet[4] == (i == 0 ? 1 : 0) && DesktopVideo.FrameWidth(packet) == w &&
                    DesktopVideo.IsHevc(packet) == hevc, $"Unexpected stream at {w} / {hevc}");
                var pixels = decoder.Decode(packet);
                int index = 4 * ((430 * w / 1920) * w + 140 * w / 1920);
                Expect(pixels != null && pixels.Length == w * (w * 9 / 16) * 4 &&
                    (pixels[index] > 128) == (i % 2 == 1), $"Bad fallback pixels at {w}");
            }
        }
        Console.WriteLine("PASS 4K/1440p/1080p/720p/4K Ultra, keyframe transitions and CPU presentation fallback");
    }

    private static void VideoPolicy()
    {
        var rate = new VideoRate();
        rate.Start(1000);
        Expect(rate.Fps == 60 && rate.Mbps == 48, "Wrong fast LAN quality");
        for (int i = 0; i < 4; i++) rate.Observe(4, 32);
        Expect(rate.Mbps == 32 && rate.Fps == 60, "Should reduce bitrate before FPS");
        for (int i = 0; i < 12; i++) rate.Observe(60, 2);
        Expect(rate.Fps == 30, "Slow decoder ignored");
        for (int i = 0; i < 720; i++) rate.Observe(3, 1);
        Expect(rate.Mbps == 48 && rate.Fps == 60, "Good link did not recover");
        var auto = new VideoSettings(VideoCodec.Hevc, VideoQuality.Auto, FrameTarget.Auto, VideoResolution.Auto);
        rate.Settings = auto;
        rate.SourceWidth = 3840;
        Expect(rate.Width == 3840 && rate.Mbps == 96 && rate.Fps == 60, "Wrong 4K LAN budget");
        rate.Settings = auto with { Quality = VideoQuality.Ultra };
        Expect(rate.Mbps == 120 && rate.Settings.Value.EncoderQuality == 90, "Ultra LAN budget");
        rate.Start(1000, true);
        Expect(rate.Mbps == 100, "Routed LAN budget");
        rate.Settings = auto;
        for (int i = 0; i < 32; ++i) rate.Observe(4, 30);
        Expect(rate.Width == 2560 && rate.Fps == 60, "UHD congestion did not reduce resolution");
        for (int i = 0; i < 240; ++i) rate.Observe(4, 1);
        Expect(rate.Width == 3840 && rate.Mbps == 80, "No UHD recovery");
        rate.Relay(0);
        Expect(rate.Mbps == 32 && rate.Width == 3840, "Fast relay");
        rate.Relay(1);
        Expect(rate.Width == 2560 && rate.Mbps == 12, "General relay");
        rate.Relay(4);
        Expect(rate.Width == 1280 && rate.Mbps == 1, "Constrained relay");
        Expect(default(VideoSettings).OutputWidth(3840, false, 0) == 1920 &&
            auto.OutputWidth(1920, false, 0) == 1920, "Legacy or source ceiling");
        var bad = new byte[20];
        bad[7] = 8;
        Expect(DesktopVideo.FrameWidth(bad) == 0, "Unknown size accepted");
        using var decoder = new DesktopVideo();
        Expect(decoder.Decode("MLV1"u8.ToArray()) == null && !decoder.Running, "Truncated video");
        Expect(!DesktopVideo.Supported(1920, 1200) && DesktopVideo.Supported(3840, 2160), "Aspect ratio");
        Console.WriteLine("PASS video feedback, recovery, bounds and aspect ratios");
    }

    // The regular tests use synthetic pixels. An explicit, local-only playback
    // run can feed the same pipe from a full-screen, numbered test pattern.
    private static async Task MeasureStream(DesktopWindow viewer, FakeSurface host, FakeSurface local, bool uhd = false)
    {
        string? player = Environment.GetEnvironmentVariable("MYLINK_TEST_PLAYER");
        using var test = player == null ? null : StartPattern(player);
        try
        {
            if (test != null)
            {
                await Task.Delay(2300);
                test.Refresh();
                Expect(PlayerActive(test), "Test player must be in the foreground");
            }
            using var source = new WindowsSurface();
            var screen = FindVisual<Image>(viewer, i => i.Source != null)!;
            var samples = new List<(double Time, int Index, int Bytes, double Capture, double Encode, double Write, double Decode, double Copy, int Rate)>();
            var moves = new List<double>();
            var keys = new List<double>();
            // Exercise the same scaling path as a physical 4K desktop.
            using var synthetic = test == null ? new TestTexture(uhd) : null;
            var watch = Stopwatch.StartNew();
            var sync = new object();
            int last = -1;
            int lastWidth = 0, lastRate = 0;
            bool done = false;
            bool broken = false;
            DesktopVideo? sending = null;
            int active = 0, attempts = 0, packets = 0, encoded = 0;
            string? bounds = null;
            unsafe byte[] Frame(DesktopVideo video)
            {
                lock (sync)
                {
                    if (done) return [];
                    sending = video;
                    if (!video.Enabled) return host.Capture(true, CaptureMode.WGC, false, true, null);
                    if (broken) return "MLV1"u8.ToArray();
                    if (test != null)
                    {
                        ++attempts;
                        bounds ??= DesktopOutput.Read()?.Area.ToString();
                        if (!PlayerActive(test)) return [];
                        ++active;
                        var output = source.Capture(true, CaptureMode.WGC, false, true, video);
                        if (output.Length > 0) packets++;
                        if (DesktopVideo.IsVideo(output)) encoded++;
                        return PlayerActive(test) ? output : [];
                    }
                    int i = (int)(watch.Elapsed.TotalSeconds * 60);
                    if (i == last)
                    {
                        var left = (last + 1) * (1000d / 60) - watch.Elapsed.TotalMilliseconds;
                        if (left > 0) FrameDelay.Wait((int)Math.Ceiling(left), Task.Delay(40)).GetAwaiter().GetResult();
                        i = (int)(watch.Elapsed.TotalSeconds * 60);
                    }
                    last = i;
                    return synthetic!.Encode(video, i);
                }
            }
            void Presented(byte[] frame, DesktopVideo decoder, double decode, double copy)
            {
                int w = DesktopVideo.FrameWidth(frame);
                if (uhd && (lastWidth != w || frame[6] != lastRate))
                {
                    Console.WriteLine($"LAN t={watch.Elapsed.TotalSeconds:F1}s width={w} target={frame[6]} n={samples.Count} shared={decoder.Surface != 0}");
                    (lastWidth, lastRate) = (w, frame[6]);
                }
                var row = decoder.ReadRows(430 * w / 1920, 1);
                if (decoder.Surface != 0 && row[3] != 255) throw new InvalidOperationException("Transparent shared texture");
                int index = 0;
                for (int bit = 0; bit < 12; ++bit)
                    if (row[4 * ((140 + bit * 100) * w / 1920)] > 128) index |= 1 << bit;
                samples.Add((watch.Elapsed.TotalMilliseconds, index, frame.Length, DesktopVideo.ReadMs(frame, 8),
                    DesktopVideo.ReadMs(frame, 10), DesktopVideo.ReadMs(frame, 12), decode, copy, w == (uhd ? 3840 : 1920) ? frame[5] : 0));
            }
            viewer.VideoPresented += Presented;
            host.Stream = Frame;
            try
            {
                await Task.Delay(1700);
                Expect(samples.Count > 8 && viewer.Direct, $"No H264 frames: {samples.Count}, encoder {sending?.Failure:X8} enabled={sending?.Enabled}, mode={source.ActiveMode}, status={source.Video}, connected={viewer.Direct}, bounds={bounds} active={active}/{attempts} H264={encoded}/{packets}");
                samples.Clear();
                screen.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
                double end = watch.Elapsed.TotalSeconds + (uhd ? 30 : test == null ? 6 : 18);
                Expect(viewer.ActualCodec == (uhd ? "H.265" : "H.264"), "Unexpected LAN encoder");
                var viewport = (DesktopViewport)screen.Parent;
                var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(screen);
                int width = uhd ? 3840 : 1920;
                var displayRect = DesktopViewport.Bounds(width, width * 9 / 16, viewport.RenderSize, dpi, DesktopScale.Automatic);
                Expect(displayRect.Width > 0 && Math.Round(screen.ActualWidth * dpi.DpiScaleX) == displayRect.Width &&
                    Math.Round(screen.ActualHeight * dpi.DpiScaleY) == displayRect.Height, "Live video size mismatch");
                var audio = MeasureSound(host.Audio!, local.Audio!.Sink!, watch, end, viewer.ActualCodec);
                while (watch.Elapsed.TotalSeconds < end)
                {
                    await Task.Delay(95);
                    host.Inputs.Clear();
                    long sent = Stopwatch.GetTimestamp();
                    screen.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseMoveEvent });
                    while (host.LastMove < sent && Stopwatch.GetElapsedTime(sent).TotalMilliseconds < 300)
                        await Task.Delay(1);
                    Expect(host.LastMove >= sent, "Lost input during live stream");
                    moves.Add(Stopwatch.GetElapsedTime(sent, host.LastMove).TotalMilliseconds);
                    // The offscreen viewer can lose pointer focus when Windows re-evaluates layout.
                    screen.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
                    var pressed = Stopwatch.GetTimestamp();
                    foreach (var routed in new[] { UIElement.PreviewKeyDownEvent, UIElement.PreviewKeyUpEvent })
                        screen.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(screen)!, 0, Key.A)
                            { RoutedEvent = routed });
                    while (host.LastKey < pressed && Stopwatch.GetElapsedTime(pressed).TotalMilliseconds < 300)
                        await Task.Delay(1);
                    Expect(host.LastKey >= pressed, "Lost keystroke during live stream");
                    keys.Add(Stopwatch.GetElapsedTime(pressed, host.LastKey).TotalMilliseconds);
                }
                await audio;
                Expect(samples.Count > 60, "Stream stalled");
                var gaps = samples.Zip(samples.Skip(1), (a,b) => b.Time - a.Time).Order().ToArray();
                var elapsed = samples.Last().Time - samples.First().Time;
                var unique = samples.Select(s => s.Index).Distinct().Count();
                moves.Sort();
                keys.Sort();
                Console.WriteLine($"p95 decode={samples.Select(s=>s.Decode).Order().ElementAt((int)(samples.Count*.95)):F2}");
                Console.WriteLine($"LAN {sending?.Rate.Width} target={sending?.Rate.Mbps} Mbps");
                Console.WriteLine($"{viewer.ActualCodec} {(test == null ? "synthetic" : "MPC-HC")} {(uhd ? "2160p" : "1080p")} " +
                    $"{1000 * gaps.Length / elapsed:F2} FPS, {1000 * (unique - 1) / elapsed:F2} unique FPS, " +
                    $"gap p95={gaps[(int)(gaps.Length*.95)]:F1} p99={gaps[(int)(gaps.Length*.99)]:F1} ms, " +
                    $"{samples.Sum(s => (long)s.Bytes) * .008 / elapsed:F1} Mbps, capture={samples.Average(s=>s.Capture):F2} " +
                    $"encode={samples.Average(s=>s.Encode):F2} write={samples.Average(s=>s.Write):F2} ms, " +
                    $"move median={moves[moves.Count/2]:F2} p95={moves[(int)(moves.Count*.95)]:F2} ms");
                Console.WriteLine($"key median={keys[keys.Count/2]:F2} p95={keys[(int)(keys.Count*.95)]:F2} ms, " +
                    $"decode={samples.Average(s=>s.Decode):F1}, copy={samples.Average(s=>s.Copy):F1}, " +
                    $"encode p95={samples.Select(s=>s.Encode).Order().ElementAt((int)(samples.Count * .95)):F1}, " +
                    $"min target={samples.Min(s=>s.Rate)}, attempts={attempts}, active={active}, encoded={encoded}, " +
                    $"gaps >33.4 ms={gaps.Count(g=>g > 33.4)}, frame sequence {samples[0].Index}-{samples[^1].Index}, " +
                    $"superseded={sending?.Superseded}");
                var uniqueFps = 1000 * (unique - 1) / elapsed;
                var p99 = gaps[(int)(gaps.Length * .99)];
                Expect(samples.Zip(samples.Skip(1)).All(p => p.Second.Index >= p.First.Index), "Out-of-order video");
                // This opt-in test uses a 60 Hz source. Allow 1% drift across
                // the measurement and at most 1% of gaps over two refreshes.
                Expect(uniqueFps >= 59.4 && p99 <= 33.4 && samples.All(s => s.Rate == 60),
                    $"{(uhd ? "2160p" : "1080p")}60 missed: {uniqueFps:F2} unique FPS, p99={p99:F1} ms, " +
                    $"encode={samples.Average(s=>s.Encode):F2} ms, decode={samples.Average(s=>s.Decode):F2} ms, " +
                    $"min target={samples.Min(s=>s.Rate)}, active={active}/{attempts}, encoded={encoded}, " +
                    $"superseded={sending?.Superseded}, duplicates={samples.Count-unique}, sequence {samples[0].Index}-{samples[^1].Index}");
                Expect(moves[(int)(moves.Count*.95)] < 16.7 && keys[(int)(keys.Count*.95)] < 16.7,
                    "Loopback input p95 exceeds one refresh interval");
                if (test != null) Expect(attempts == active && PlayerActive(test), "Playback interrupted");
                if (uhd) return;
                var before = host.DirectFrames;
                lock (sync) broken = true;
                await Until(() => host.DirectFrames >= before + 3, "Decoder error did not recover to JPEG");
                Expect(viewer.Direct && viewer.HasFrame, "Lost route after fallback");
                Console.WriteLine("PASS H264 to JPEG fallback on the same authenticated connection");
            }
            finally
            {
                host.Stream = null;
                lock (sync) done = true;
                viewer.VideoPresented -= Presented;
            }
        }
        finally
        {
            if (test is { HasExited: false }) test.CloseMainWindow();
        }
    }

    private sealed class TestTexture : IDisposable
    {
        private readonly Vortice.Direct3D11.ID3D11Device device;
        private readonly Vortice.Direct3D11.ID3D11DeviceContext1 ctx;
        private readonly Vortice.Direct3D11.ID3D11Texture2D frame;
        private readonly Vortice.Direct3D11.ID3D11RenderTargetView target;
        private readonly Vortice.Direct3D11.ID3D11Texture2D? pattern;
        internal unsafe TestTexture(bool motion)
        {
            Vortice.Direct3D11.D3D11.D3D11CreateDevice(null, Vortice.Direct3D.DriverType.Hardware,
                Vortice.Direct3D11.DeviceCreationFlags.BgraSupport, [Vortice.Direct3D.FeatureLevel.Level_11_0],
                out device, out Vortice.Direct3D11.ID3D11DeviceContext context).CheckError();
            using (context) ctx = context.QueryInterface<Vortice.Direct3D11.ID3D11DeviceContext1>();
            frame = device.CreateTexture2D(new Vortice.Direct3D11.Texture2DDescription(
                Vortice.DXGI.Format.B8G8R8A8_UNorm, 3840, 2160, 1, 1, Vortice.Direct3D11.BindFlags.RenderTarget));
            target = device.CreateRenderTargetView(frame);
            if (!motion) return;
            // Upload once. Scroll 16 independent bands of fine detail on the GPU,
            // keeping the source local to the benchmark and independent of WGC.
            const int stride = 4096;
            pattern = device.CreateTexture2D(new Vortice.Direct3D11.Texture2DDescription(
                Vortice.DXGI.Format.B8G8R8A8_UNorm, stride, 2160, 1, 1, Vortice.Direct3D11.BindFlags.RenderTarget));
            var tile = new uint[stride * 2160];
            for (int y = 0; y < 2160; ++y)
                for (int x = 0; x < stride; ++x)
                {
                    int stroke = (x / 7 ^ y / 5) % 9 == 0 ? 85 : 0;
                    int b = (x / 4 + y / 4 + stroke) % 256;
                    int g = (y / 4 + stroke) % 256;
                    int r = (x / 4 + stroke) % 256;
                    tile[y * stride + x] = 0xff000000u | (uint)(r << 16 | g << 8 | b);
                }
            fixed (uint* data = tile) ctx.UpdateSubresource(pattern, 0, null, (nint)data, stride * 4, 0);
        }
        private void Draw(int index)
        {
            if (pattern == null)
                ctx.ClearRenderTargetView(target, new Vortice.Mathematics.Color4(0, 0, 0, 1));
            else
            {
                for (int i = 0; i < 16; i++)
                {
                    int x = (index * (i + 1)) % 256, y = i * 135;
                    ctx.CopySubresourceRegion(frame, 0, 0, (uint)y, 0, pattern, 0,
                        new Vortice.Mathematics.Box(x, y, 0, x + 3840, y + 135, 1));
                }
                ctx.ClearView(target, new Vortice.Mathematics.Color4(0, 0, 0, 1), [new Vortice.RawRect(100, 740, 2650, 1000)]);
            }
            for (int bit = 0; bit < 12; ++bit)
            {
                if ((index & (1 << bit)) == 0) continue;
                int x = 200 + bit * 200;
                ctx.ClearView(target, new Vortice.Mathematics.Color4(1, 1, 1, 1), [new Vortice.RawRect(x, 760, x + 160, 980)]);
            }
        }
        internal void SampleMotion(VideoMotion motion, int index, long now)
        {
            Draw(index);
            motion.Observe(device, ctx, frame, now);
        }
        internal byte[] Encode(DesktopVideo video, int index)
        {
            Draw(index);
            return video.Encode(3840, 2160, device.NativePointer, frame.NativePointer)
                ?? throw new InvalidOperationException($"Hardware encoder unavailable {video.Failure:X8}");
        }
        public void Dispose()
        {
            pattern?.Dispose();
            target.Dispose();
            frame.Dispose();
            ctx.Dispose();
            device.Dispose();
        }
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out TestBounds bounds);
    [StructLayout(LayoutKind.Sequential)] private struct TestBounds { public int Left, Top, Right, Bottom; }
    private static bool PlayerActive(Process player)
    {
        var h = player.MainWindowHandle;
        return h != 0 && GetForegroundWindow() == h && GetWindowRect(h, out var rect) &&
            DesktopOutput.Read() is { } output && rect.Left <= output.Area.Left && rect.Top <= output.Area.Top &&
            rect.Right >= output.Area.Right && rect.Bottom >= output.Area.Bottom;
    }

    private static Process StartPattern(string player)
    {
        var start = new ProcessStartInfo(player) { UseShellExecute = false };
        foreach (var arg in new[] { "/new", "/play", "/fullscreen", "/volume", "0",
            System.IO.Path.GetFullPath("artifacts/clock313.mp4") }) start.ArgumentList.Add(arg);
        return Process.Start(start)!;
    }
}
