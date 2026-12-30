using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows;
using System.Windows.Input;
using MyLink;

internal static partial class Program
{
    private static void RelayPolicy()
    {
        foreach (var codec in Enum.GetValues<VideoCodec>())
        foreach (var quality in Enum.GetValues<VideoQuality>())
        foreach (var fps in Enum.GetValues<FrameTarget>())
        foreach (var size in Enum.GetValues<VideoResolution>())
        {
            if (quality == VideoQuality.Ultra && size == VideoResolution.Legacy) continue;
            var options = new VideoSettings(codec, quality, fps, size);
            var packet = options.Request(5, 255);
            Expect(VideoSettings.Parse(packet) == options && packet.Y == 0x5ff, "Video options round trip");
            for (int l = 0; l < RelayVideo.Levels; ++l)
                Expect(options.RelayTarget(l, codec == VideoCodec.Hevc).Fps <= options.MaxFps, "FPS cap ignored");
        }
        foreach (var bad in new[] { new DesktopInput(DesktopAction.Frame, VideoSettings.Marker | 12, 0),
            new DesktopInput(DesktopAction.Frame, VideoSettings.Marker | 64, 0),
            new DesktopInput(DesktopAction.Frame, 0x6000, 0),
            new DesktopInput(DesktopAction.Frame, 0x61C0, 0),
            new DesktopInput(DesktopAction.Frame, VideoSettings.Marker, RelayVideo.Levels << 8) })
        {
            try
            {
                VideoSettings.Parse(bad);
                throw new InvalidOperationException("Invalid video feedback accepted");
            }
            catch (System.IO.InvalidDataException) { }
        }
        var extended = new RelayVideo();
        int pipeline = 0;
        for (int i = 0; i < 240; ++i)
            pipeline = extended.ObserveStream(default, 165 + i % 70, 35 + i % 70, 4, true);
        Expect(extended.Level == 0 && pipeline is >= 9 and <= RelayVideo.ExtendedLimit, "Steady 130 ms misclassified");
        for (int i = 0; i < 150; ++i) extended.ObserveStream(default, 480, 12, 6, true);
        Expect(extended.Level == RelayVideo.Levels - 1, "Relay ignored network queues");
        for (int i = 0; i < 1000; ++i) extended.ObserveStream(default, 160, 30, 4, true);
        Expect(extended.Level == 0, "Relay did not recover");
        var relay = new RelayVideo();
        var large = new byte[DesktopVideo.Limit];
        "MLV1"u8.CopyTo(large);
        large[^1] = 99;
        byte[]? rebuilt = null;
        foreach (var part in RelayVideo.Split(large))
        {
            Expect(rebuilt == null && part.Length + 60 <= 256 * 1024, "Relay envelope limit");
            rebuilt = relay.Assemble(part);
        }
        Expect(rebuilt != null && rebuilt.SequenceEqual(large), "Incorrect H264 fragments");
        try
        {
            relay.Assemble([RelayVideo.Last, 0]);
            throw new InvalidOperationException("Unexpected fragment accepted");
        }
        catch (System.IO.InvalidDataException) { }
        int depth = 0;
        for (int i = 0; i < 300; ++i)
            depth = relay.Observe(50, 12000, true, 3);
        Expect(relay.Level == 0 && depth is >= 3 and <= RelayVideo.MaxRequests, "Fast relay did not recover");
        for (int i = 0; i < 20; ++i) relay.Observe(550, 25000, true, 68);
        Expect(relay.Level == RelayVideo.Profiles.Length - 1, "Relay ignored slow decoder");
        Console.WriteLine("PASS bounded encrypted relay fragments, rate adaptation and recovery");
    }

    // Delay delivery at each end of the local Worker socket without sleeping
    // on the UI thread or serializing the propagation time of successive packets.
    private static Action<byte[], bool> DelayRelay(Action<byte[], bool> receive, FakeSurface fake)
    {
        Task pending = Task.CompletedTask;
        double available = 0;
        async Task Deliver(Task previous, byte[] data, bool binary)
        {
            double now = Stopwatch.GetTimestamp() * 1000d / Stopwatch.Frequency;
            available = Math.Max(available, now);
            if (fake.DownloadKbps > 0) available += data.Length * 8d / fake.DownloadKbps;
            var transit = Task.Delay(TimeSpan.FromMilliseconds(fake.NetworkDelay + available - now));
            await previous;
            await transit;
            receive(data, binary);
        }
        return (data, binary) =>
        {
            if (fake.NetworkDelay == 0 && pending.IsCompleted) receive(data, binary);
            else pending = Deliver(pending, data, binary);
        };
    }

    private static async Task CompareUhdRelay(DesktopWindow window, FakeSurface local, FakeSurface peer)
    {
        using var texture = new TestTexture(true);
        var sync = new object();
        bool done = false;
        int index = 0, latestWidth = 0;
        var ids = new HashSet<int>();
        long bytes = 0;
        void Presented(byte[] packet, DesktopVideo decoder, double decode, double copy)
        {
            int w = DesktopVideo.FrameWidth(packet);
            if (w != latestWidth)
                Console.WriteLine($"WAN width={w} target={packet[6]} actual={window.ActualCodec} at={index} decode={decode:F1} ms, shared={decoder.Surface != 0}");
            latestWidth = w;
            if (w != 3840 || !DesktopVideo.IsHevc(packet)) return;
            var row = decoder.ReadRows(860, 1);
            int id = 0;
            for (int bit = 0; bit < 12; ++bit)
                if (row[4 * (280 + bit * 200)] > 128)
                    id |= 1 << bit;
            ids.Add(id);
            bytes += packet.Length;
        }
        local.DownloadKbps = 60000;
        window.VideoPresented += Presented;
        peer.RelayStream = video =>
        {
            lock (sync)
                return done || !video.CanEncode ? [] : texture.Encode(video, ++index);
        };
        try
        {
            await Until(() => ids.Count > 20, "Missing auto 4K HEVC on fast relay");
            await Task.Delay(1300);
            ids.Clear();
            bytes = 0;
            var clock = Stopwatch.StartNew();
            await Task.Delay(8000);
            double fps = ids.Count / clock.Elapsed.TotalSeconds;
            Console.WriteLine($"WAN 2160p HEVC, 130 ms RTT: {fps:F2} unique FPS, {bytes * 8e-6 / clock.Elapsed.TotalSeconds:F1} Mbps");
            Expect(fps >= 45, "Fast relay failed to sustain UHD");
            local.DownloadKbps = 9500;
            await Until(() => latestWidth is > 0 and <= 2560, "Relay did not reduce resolution");
            local.DownloadKbps = 60000;
            window.ResolutionPicker.SelectedIndex = (int)VideoResolution.Qhd - 1;
            await Until(() => latestWidth == 2560, "Missing QHD");
            window.ResolutionPicker.SelectedIndex = (int)VideoResolution.Hd - 1;
            await Until(() => latestWidth == 1280, "Missing HD");
            window.ResolutionPicker.SelectedIndex = (int)VideoResolution.Auto - 1;
            await Until(() => latestWidth == 3840, "Auto resolution did not recover");
            Console.WriteLine("PASS automatic relay downshift, manual 1440p/720p and return to 4K");
        }
        finally
        {
            peer.RelayStream = null;
            window.VideoPresented -= Presented;
            lock (sync) done = true;
        }
    }

    private static async Task CompareRelay(MainWindow viewer, MainWindow host, FakeSurface local, FakeSurface peer)
    {
        var window = viewer.RemoteWindow!;
        await Until(() => window.Speaker.IsEnabled, "Relay has no audio support");
        var sync = new object();
        bool done = false, broken = false, breakHevc = false;
        var samples = new List<(long At, int Id, bool Hevc, int Fps, int Mbps)>();
        void Presented(byte[] packet, DesktopVideo decoder, double decode, double copy)
        {
            int w = DesktopVideo.FrameWidth(packet);
            var row = decoder.ReadRows(32 * w / 1920, 1);
            int id = 0;
            for (int bit = 0; bit < 12; ++bit)
                if (row[4 * ((48 + bit * 76) * w / 1920)] > 128) id |= 1 << bit;
            samples.Add((Stopwatch.GetTimestamp(), id, DesktopVideo.IsHevc(packet), packet[5], packet[6]));
        }
        int target = 0, jpeg = 0;
        long bytes = 0, videoFrames = 0;
        int index = 0;
        using var frame = new Bitmap(1920, 1080, PixelFormat.Format32bppArgb);
        using var gradient = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0,0,1920,1080),
            Color.MidnightBlue, Color.Orange, 32);
        byte[] Capture(DesktopVideo codec)
        {
            lock (sync)
            {
                if (done) return [];
                using (var g = Graphics.FromImage(frame))
                {
                    g.FillRectangle(gradient, 0, 0, 1920, 1080);
                    for (int i = 0; i < 48; ++i)
                        g.FillEllipse(i % 2 == 0 ? Brushes.CadetBlue : Brushes.White,
                            (index * 12 + 271 * i) % 1800, 20 + (i * 73) % 920, 96, 96);
                    // Burn in a frame number. Count only distinct decoded images presented to WPF.
                    g.FillRectangle(Brushes.Black, 0, 10, 950, 56);
                    for (int bit = 0; bit < 12; ++bit)
                        if ((index & (1 << bit)) != 0) g.FillRectangle(Brushes.White, 20 + bit * 76, 16, 56, 40);
                    ++index;
                }
                byte[]? payload = null;
                if (codec.CanEncode)
                {
                    if (broken) return "MLV1"u8.ToArray();
                    if (breakHevc && codec.Hevc)
                    {
                        var truncated = new byte[DesktopVideo.Header];
                        "MLV1"u8.CopyTo(truncated);
                        truncated[7] = 1;
                        return truncated;
                    }
                    if (Interlocked.Exchange(ref target, codec.Rate.Mbps) != codec.Rate.Mbps)
                        Console.WriteLine($"WAN target {codec.Rate.Fps} FPS, {codec.Rate.Mbps} Mbps, HEVC={codec.Hevc}, frame {index}");
                    var p = frame.LockBits(new Rectangle(0,0,1920,1080), ImageLockMode.ReadOnly, frame.PixelFormat);
                    try { payload = codec.Encode(1920,1080,0,0,p.Scan0,p.Stride); }
                    finally { frame.UnlockBits(p); }
                }
                if (payload != null) Interlocked.Increment(ref videoFrames);
                else Interlocked.Increment(ref jpeg);
                payload ??= WindowsSurface.Encode(frame);
                Interlocked.Add(ref bytes, payload.Length);
                return payload;
            }
        }
        async Task Sample(bool sound, bool hevc = true)
        {
            await Task.Delay(1400);
            samples.Clear();
            long before = Interlocked.Read(ref bytes), start = Stopwatch.GetTimestamp();
            var clock = Stopwatch.StartNew();
            if (sound)
            {
                var screen = FindVisual<System.Windows.Controls.Image>(window, i => i.Source != null)!;
                screen.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
                var audio = MeasureSound(peer.Audio!, local.Audio!.Sink!, clock, 30, "WAN");
                var moves = new List<double>();
                var keys = new List<double>();
                while (clock.Elapsed.TotalSeconds < 29.5)
                {
                    await Task.Delay(220);
                    screen.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
                    long sent = Stopwatch.GetTimestamp();
                    screen.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseMoveEvent });
                    foreach (var routed in new[] { UIElement.PreviewKeyDownEvent, UIElement.PreviewKeyUpEvent })
                        screen.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(screen)!, 0, Key.A)
                            { RoutedEvent = routed });
                    while (Math.Min(peer.LastMove, peer.LastKey) < sent && Stopwatch.GetElapsedTime(sent).TotalMilliseconds < 400)
                        await Task.Delay(5);
                    Expect(Math.Min(peer.LastMove, peer.LastKey) >= sent, "Lost input during relay video");
                    moves.Add(Stopwatch.GetElapsedTime(sent, peer.LastMove).TotalMilliseconds);
                    keys.Add(Stopwatch.GetElapsedTime(sent, peer.LastKey).TotalMilliseconds);
                }
                await audio;
                double P95(List<double> times) => times.Order().ElementAt((int)(times.Count * .95));
                Console.WriteLine($"WAN input one-way p95: mouse {P95(moves):F1} ms, key {P95(keys):F1} ms");
            }
            else await Task.Delay(3200);
            double seconds = clock.Elapsed.TotalSeconds;
            Expect(viewer.RemoteWindow == window && !window.Direct && samples.Count > 2, "Relay lost");
            var gaps = samples.Zip(samples.Skip(1), (a, b) => Stopwatch.GetElapsedTime(a.At, b.At).TotalMilliseconds)
                .Order().ToArray();
            var buckets = samples.GroupBy(s => (int)Stopwatch.GetElapsedTime(start, s.At).TotalSeconds)
                .ToDictionary(g => g.Key, g => g.Select(s => s.Id).Distinct().Count());
            int min = Enumerable.Range(0, (int)seconds).Min(i => buckets.GetValueOrDefault(i));
            double fps = samples.Select(s => s.Id).Distinct().Count() / seconds;
            Console.WriteLine($"Relay 130 ms RTT, audio={sound}, {window.ActualCodec}: {fps:F2} unique FPS, " +
                $"1s min {min}, gap p95 {gaps[(int)(gaps.Length * .95)]:F1} p99 {gaps[(int)(gaps.Length * .99)]:F1} ms, " +
                $"{(Interlocked.Read(ref bytes) - before)*8e-6/seconds:F2} Mbps, {samples.Count} frames in {seconds:F2} s");
            Expect(samples.All(s => s.Hevc == hevc) && samples.Zip(samples.Skip(1)).All(pair => pair.First.Id < pair.Second.Id),
                "Unexpected codec or duplicate/out-of-order images");
            Expect(hevc ? fps >= 45 && min >= 45 : fps is >= 28 and <= 32, "WAN frame target missed");
        }
        try
        {
            local.NetworkDelay = peer.NetworkDelay = 65;
            await CompareUhdRelay(window, local, peer);
            local.DownloadKbps = 12000;
            peer.RelayStream = Capture;
            window.VideoPresented += Presented;
            await Until(() => window.ActualCodec == "H.265", "Auto did not negotiate HEVC");
            await Sample(false);
            window.QualityPicker.SelectedIndex = (int)VideoQuality.Smooth;
            window.FpsPicker.SelectedIndex = (int)FrameTarget.Fps60;
            await Until(() => samples[^1].Fps == 60 && samples[^1].Mbps == 5, "Smooth 60 FPS target not applied");
            await Click(viewer, window.Speaker);
            await Until(() => window.SoundStatus.Contains("測試喇叭"), "Relay speaker failed");
            await ClickHostMinimize(host, window, peer);
            await Sample(true);
            Expect(host.InTray && window.ActualCodec == "H.265" && !peer.Audio!.Closed,
                "Minimized host lost HEVC or audio");
            host.RestoreWindow();
            await Until(() => !host.InTray && host.IsVisible, "HEVC host restore failed");
            Console.WriteLine("PASS HEVC and audio with host in tray for 30 seconds");
            await Click(viewer, window.Speaker);
            await Until(() => peer.Audio!.Closed, "Relay audio still playing");
            Expect(videoFrames > 600, "WAN stream too short");

            local.DownloadKbps = 2500;
            var previous = window.FramesPresented;
            await Until(() => Volatile.Read(ref target) is 1 or 2, "Ignored relay congestion");
            await Task.Delay(1400);
            Expect(window.FramesPresented > previous + 15, "Stalled at 2.5 Mbps");
            Console.WriteLine($"PASS 2.5 Mbps relay adapted to {target} Mbps");
            local.DownloadKbps = 0;
            window.QualityPicker.SelectedIndex = (int)VideoQuality.Clear;
            window.FpsPicker.SelectedIndex = (int)FrameTarget.Fps30;
            window.CodecPicker.SelectedIndex = (int)VideoCodec.Avc;
            await Until(() => window.ActualCodec == "H.264" && samples[^1].Fps == 30 && samples[^1].Mbps == 12,
                "AVC 30 FPS / clear selection failed");
            await Sample(false, false);
            window.CodecPicker.SelectedIndex = (int)VideoCodec.Jpeg;
            await Until(() => window.ActualCodec == "JPEG", "JPEG selection failed");
            window.FpsPicker.SelectedIndex = (int)FrameTarget.Fps45;
            window.QualityPicker.SelectedIndex = (int)VideoQuality.Smooth;
            window.CodecPicker.SelectedIndex = (int)VideoCodec.Hevc;
            await Until(() => window.ActualCodec == "H.265" && samples[^1].Fps == 45 && samples[^1].Mbps == 5,
                "HEVC 45 FPS / smooth selection failed");
            Console.WriteLine("PASS relay live AVC / JPEG / HEVC, 30 / 45 FPS and smooth / clear selection");
            lock (sync) breakHevc = true;
            await Until(() => window.HevcDecodeFailed && window.ActualCodec == "H.264", "No AVC after HEVC decoder error");
            Console.WriteLine("PASS HEVC relay decoder failure falls back to AVC");
            int old = Volatile.Read(ref jpeg);
            lock (sync) broken = true;
            await Until(() => Volatile.Read(ref jpeg) > old + 4, "No JPEG after relay decoder error");
            Expect(viewer.RemoteWindow == window && !window.Direct, "Relay fallback disconnected");
            Console.WriteLine("PASS H264 relay decoder failure falls back to JPEG");
        }
        finally
        {
            window.VideoPresented -= Presented;
            peer.RelayStream = null;
            lock (sync) done = true;
            local.NetworkDelay = peer.NetworkDelay = local.DownloadKbps = 0;
        }
    }
}
