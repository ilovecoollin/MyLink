using System.Runtime.InteropServices;
using System.Windows;
using MyLink;
using NAudio.Wave;

internal static partial class Program
{
    private sealed class TestOutput(bool fail = false) : IDesktopAudio
    {
        internal Action<byte[], int>? Emit;
        internal RemoteSound? Sink;
        internal bool Closed;
        public string Capture(Action<byte[], int> pcm, Action failed)
        {
            if (fail) throw new InvalidOperationException("No default playback device");
            Emit = pcm;
            return "測試喇叭";
        }
        public void Play(IWaveProvider pcm, Action failed) => Sink = (RemoteSound)pcm;
        public void Dispose() => Closed = true;
    }

    private sealed class Tone : IWaveProvider
    {
        public WaveFormat WaveFormat => RemoteSound.Format;
        private int frame;

        public int Read(byte[] buffer, int offset, int count)
        {
            var samples = MemoryMarshal.Cast<byte,short>(buffer.AsSpan(offset, count));
            for (int i = 0; i < samples.Length; i += 2, ++frame)
            {
                // A quiet, time-limited 750 Hz device test. No media file is read.
                var fade = Math.Clamp(Math.Min(frame, 86400 - frame) / 480d, 0, 1);
                var sample = (short)(Math.Sin(2 * Math.PI * frame / 64) * 1250 * fade);
                samples[i] = samples[i+1] = sample;
            }
            return count;
        }
    }

    private static bool HasTone(RemoteSound sound)
    {
        var pcm = new byte[RemoteSound.Bytes];
        sound.Read(pcm, 0, pcm.Length);
        var samples = MemoryMarshal.Cast<byte, short>(pcm);
        double x = 0, y = 0, energy = 0;
        for (int i = 0; i < RemoteSound.Samples; ++i)
        {
            double f = samples[2*i];
            x += f * Math.Cos(2 * Math.PI * i / 64);
            y += f * Math.Sin(2 * Math.PI * i / 64);
            energy += f*f;
        }
        return energy > RemoteSound.Samples * 4 && 2 * (x*x+y*y) > .4 * energy * RemoteSound.Samples;
    }

    // Explicit opt-in only. Neither the network nor the filesystem is used.
    private static async Task TestSpeakers()
    {
        using var receiver = new RemoteSound(true, new TestOutput());
        using var sender = new RemoteSound(false, new WindowsAudio());
        using var speaker = new WindowsAudio();
        int count = 0, good = 0, failed = 0;
        void Failed() => Interlocked.Exchange(ref failed, 1);
        receiver.Play(Failed);
        sender.Capture(packet =>
        {
            receiver.Enqueue(packet);
            if (receiver.Buffered < 2) return;
            if (HasTone(receiver)) Interlocked.Increment(ref good);
            Interlocked.Increment(ref count);
        }, Failed);
        speaker.Play(new Tone(), Failed);
        await Task.Delay(2040);
        Console.WriteLine($"Output to loopback and Opus decoder: {good}/{count} frames matched, endpoint errors={failed}");
        Expect(good >= 20 && failed == 0, "Could not verify the tone from the default output");
    }

    private static async Task VerifyDefaultSound(MainWindow viewer, MainWindow host, FakeSurface peer, bool mute)
    {
        var window = viewer.RemoteWindow!;
        await Until(() => window.SoundStatus.Contains("測試喇叭") && host.TrayStopSound!.Available,
            "Remote audio did not start automatically");
        Expect(window.HasFrame && window.Listening && window.Speaker.IsEnabled && peer.Audio is {Closed:false} &&
            host.SharingLabel.Text.Contains("聲音"), "Missing default audio or sharing indicator");
        if (!mute) return;
        await Click(viewer, window.Speaker);
        await Until(() => !window.Listening && peer.Audio!.Closed && !host.TrayStopSound!.Available, "Mute failed");
    }

    private static async Task VerifySound(MainWindow viewer, MainWindow host, FakeSurface local, FakeSurface peer)
    {
        var window = viewer.RemoteWindow!;
        await Until(() => window.Speaker.IsEnabled, "Missing sound support");
        Expect(!window.Listening && host.StopSound.Visibility != Visibility.Visible &&
            local.Audio is not { Closed: false } && peer.Audio is not { Closed: false }, "Mute did not persist");

        peer.NoOutput = true;
        await Click(viewer, window.Speaker);
        await Until(() => !window.Listening && window.SoundStatus.Contains("無法使用"), "Missing device not reported");
        Expect(local.Audio!.Closed && peer.Audio!.Closed && viewer.RemoteWindow == window, "Device error lost the call");
        peer.NoOutput = false;
        await Click(viewer, window.Speaker);
        await Until(() => window.SoundStatus.Contains("測試喇叭"), "Missing audio endpoint confirmation");
        var source = peer.Audio!;
        var sink = local.Audio!.Sink!;
        Expect(host.StopSound.IsVisible && host.TrayStopSound!.Available &&
            host.SharingLabel.Text.Contains("聲音") && window.Listening, "No visible sound sharing state");
        var test = new Tone();
        var raw = new byte[RemoteSound.Bytes / 2];
        for (int i = 0; i < 8; ++i)
        {
            test.Read(raw, 0, raw.Length);
            source.Emit!(raw, raw.Length);
        }
        await Until(() => sink.Buffered >= 3, "Audio not delivered");
        Expect(HasTone(sink), "Remote output did not match 750 Hz");
        await Click(viewer, window.Speaker);
        Expect(!window.Listening && sink.Buffered == 0 && !HasTone(sink), "Muted playback retained samples");
        await Until(() => source.Closed && host.StopSound.Visibility != Visibility.Visible, "Host still capturing");
        await Click(viewer, window.Speaker);
        await Until(() => window.SoundStatus.Contains("測試喇叭"), "Unmute failed");
        source.Emit!(raw, raw.Length);
        Expect(local.Audio!.Sink!.Buffered == 0, "Old capture entered new stream");
        if (window.Direct) return; // keep this stream open across LAN failover
        if (Environment.GetEnvironmentVariable("MYLINK_H264_CHECK") == "1")
        {
            int frames = peer.CloudFrames;
            await MeasureSound(peer.Audio!, local.Audio!.Sink!, System.Diagnostics.Stopwatch.StartNew(), 5, "Relay");
            Expect(!window.Direct && peer.CloudFrames > frames + 5, "Relay video stalled during audio playback");
        }
        await VerifyHostStop(viewer, host, local, peer);
    }

    // Drive the normal audio path alongside the optional GPU and input benchmark.
    private static async Task MeasureSound(TestOutput source, RemoteSound sink, System.Diagnostics.Stopwatch clock,
        double end, string route = "H264")
    {
        var tone = new Tone();
        var buffer = new byte[RemoteSound.Bytes];
        int sent = 0, received = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
        while (clock.Elapsed.TotalSeconds < end && !source.Closed && await timer.WaitForNextTickAsync())
        {
            if (++sent % 45 == 0) tone = new Tone();
            tone.Read(buffer, 0, buffer.Length);
            source.Emit!(buffer, buffer.Length);
            if (sink.Buffered > 1 && HasTone(sink)) ++received;
        }
        await Task.Delay(100);
        for (int i = 0; i < 6 && sink.Buffered > 0; ++i)
            if (HasTone(sink)) ++received;
        Console.WriteLine($"{route} concurrent audio: {received}/{sent} frames matched");
        Expect(!source.Closed && sent >= 100 && received >= sent * 0.95, $"Audio lost during {route} stream");
    }

    private static async Task CheckAudioRoute(MainWindow viewer, FakeSurface local, FakeSurface peer, bool direct)
    {
        var stream = local.Audio!.Sink!;
        var tone = new Tone();
        var buffer = new byte[RemoteSound.Bytes];
        Expect(stream.Buffered == 0 && viewer.RemoteWindow?.Listening == true &&
            viewer.RemoteWindow.Direct == direct, "Sound state did not survive route change");
        for (int i = 0; i < 3; i++)
        {
            tone.Read(buffer, 0, buffer.Length);
            peer.Audio!.Emit!(buffer, buffer.Length);
            await Task.Delay(40);
        }
        await Until(() => stream.Buffered >= 3, "Lost sound on route change");
        Expect(HasTone(stream), "Corrupt audio after route change");
        for (int i = 0; i < 6 && stream.Buffered > 0; ++i) HasTone(stream);
        Expect(stream.Buffered == 0, "Audio buffer did not drain");
        Console.WriteLine($"PASS live audio after route change, direct={direct}");
    }

    private static async Task VerifyHostStop(MainWindow viewer, MainWindow host, FakeSurface local, FakeSurface peer)
    {
        var window = viewer.RemoteWindow!;
        if (window.Direct)
        {
            host.WindowState = WindowState.Minimized;
            await Until(() => host.InTray && !host.IsVisible, "Missing tray while sharing audio");
            Expect(host.HostControlsAvailable && host.TrayStopSound!.Available, "Tray missing audio control");
            host.TrayStopSound!.PerformClick();
            host.RestoreWindow();
        }
        else await Click(host, host.StopSound);
        await Until(() => !window.Speaker.IsEnabled && !window.Listening && local.Audio!.Closed, "Host stop lost");
        Expect(peer.Audio!.Closed && viewer.RemoteWindow == window && host.HostControlsAvailable &&
            !host.TrayStopSound!.Available && !host.StopSound.IsVisible &&
            !host.SharingLabel.Text.Contains("聲音"), "Stop should leave only video running");
        Console.WriteLine($"PASS Opus 48 kHz stereo, output failure, speaker toggle, host stop and cleanup, direct={window.Direct}");
    }
}
