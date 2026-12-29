using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using MyLink;

internal static partial class Program
{
    private static void RelayPolicy()
    {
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

    private static async Task CompareRelay(MainWindow viewer, FakeSurface local, FakeSurface peer)
    {
        var window = viewer.RemoteWindow!;
        await Until(() => window.Speaker.IsEnabled, "Relay has no audio support");
        var sync = new object();
        bool done = false, broken = false;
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
                    ++index;
                }
                byte[]? payload = null;
                if (codec.CanEncode)
                {
                    if (broken) return "MLV1"u8.ToArray();
                    Volatile.Write(ref target, codec.Rate.Mbps);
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
        async Task<double> Sample(bool sound)
        {
            await Task.Delay(700);
            var start = window.FramesPresented;
            long before = Interlocked.Read(ref bytes), encoded = Interlocked.Read(ref videoFrames);
            var clock = Stopwatch.StartNew();
            if (sound) await MeasureSound(peer.Audio!, local.Audio!.Sink!, clock, 5, "WAN");
            else await Task.Delay(3200);
            var seconds = clock.Elapsed.TotalSeconds;
            double fps = (window.FramesPresented - start) / seconds;
            Console.WriteLine($"Relay 130 ms RTT, audio={sound}: {fps:F2} displayed FPS, " +
                $"{(Interlocked.Read(ref bytes) - before)*8e-6/seconds:F2} Mbps, H264 frames={videoFrames-encoded}");
            Expect(viewer.RemoteWindow == window && !window.Direct, "Relay lost");
            return fps;
        }
        try
        {
            local.NetworkDelay = peer.NetworkDelay = 65;
            peer.RelayStream = Capture;
            var muted = await Sample(false);
            await Click(viewer, window.Speaker);
            await Until(() => window.SoundStatus.Contains("測試喇叭"), "Relay speaker failed");
            var playing = await Sample(true);
            await Click(viewer, window.Speaker);
            await Until(() => peer.Audio!.Closed, "Relay audio still playing");
            Expect(muted >= 27 && playing >= 27 && videoFrames > 200, "WAN video below 27 FPS");

            local.DownloadKbps = 2500;
            var previous = window.FramesPresented;
            await Until(() => Volatile.Read(ref target) is 1 or 2, "Ignored relay congestion");
            await Task.Delay(1400);
            Expect(window.FramesPresented > previous + 15, "Stalled at 2.5 Mbps");
            Console.WriteLine($"PASS 2.5 Mbps relay adapted to {target} Mbps");
            local.DownloadKbps = 0;
            int old = Volatile.Read(ref jpeg);
            lock (sync) broken = true;
            await Until(() => Volatile.Read(ref jpeg) > old + 4, "No JPEG after relay decoder error");
            Expect(viewer.RemoteWindow == window && !window.Direct, "Relay fallback disconnected");
            Console.WriteLine("PASS H264 relay decoder failure falls back to JPEG");
        }
        finally
        {
            peer.RelayStream = null;
            lock (sync) done = true;
            local.NetworkDelay = peer.NetworkDelay = local.DownloadKbps = 0;
        }
    }
}
