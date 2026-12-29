using System.IO;
using System.Runtime.InteropServices;
using Concentus;
using Concentus.Enums;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MyLink;

// One output endpoint per direction, opened only for the current call.
internal interface IDesktopAudio : IDisposable
{
    string Capture(Action<byte[], int> pcm, Action failed);
    void Play(IWaveProvider pcm, Action failed);
}

internal sealed class WindowsAudio : IDesktopAudio
{
    // Always pass a render endpoint. Never use the default WasapiCapture
    // constructor, which would open a microphone.
    private sealed class Loopback(MMDevice device) : WasapiCapture(device, true, 40)
    {
        protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
            base.GetAudioClientStreamFlags() | AudioClientStreamFlags.Loopback;
    }

    private MMDevice? device;
    private Loopback? source;
    private WasapiOut? output;

    private MMDevice RenderDevice()
    {
        using var devices = new MMDeviceEnumerator();
        return device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
    }

    public string Capture(Action<byte[], int> pcm, Action failed)
    {
        var speaker = RenderDevice();
        var name = speaker.FriendlyName;
        source = new Loopback(speaker) { WaveFormat = RemoteSound.Format };
        source.DataAvailable += (_, e) => pcm(e.Buffer, e.BytesRecorded);
        source.RecordingStopped += (_, _) => failed();
        source.StartRecording();
        return name;
    }

    public void Play(IWaveProvider pcm, Action failed)
    {
        output = new WasapiOut(RenderDevice(), AudioClientShareMode.Shared, true, 40);
        output.PlaybackStopped += (_, _) => failed();
        output.Init(pcm);
        output.Play();
    }

    public void Dispose()
    {
        source?.Dispose();
        output?.Dispose();
        device?.Dispose();
    }
}

// Packet framing is independent of the video clock. Use the managed codec
// shipped with the app even if another Opus DLL exists on the search path.
internal sealed class RemoteSound : IWaveProvider, IDisposable
{
    internal const int Rate = 48000, Channels = 2, Samples = 1920; // 40 ms
    internal const int Bytes = Samples * Channels * 2, MaxPacket = 1275;
    internal static WaveFormat Format => new(Rate, 16, Channels);
    public WaveFormat WaveFormat => Format;
    private readonly IDesktopAudio audio;
    private readonly byte[] pcm = new byte[Bytes];
    private readonly byte[] compressed = new byte[MaxPacket];
    private readonly Queue<byte[]> incoming = new();
    private readonly IOpusDecoder? decoder;
    private readonly IOpusEncoder? encoder;
    private int used;
    private long first;
    private bool buffering = true;
    private volatile bool closed;

    static RemoteSound() => OpusCodecFactory.AttemptToUseNativeLibrary = false;

    internal RemoteSound(bool viewer, IDesktopAudio device)
    {
        audio = device;
        if (viewer)
        {
            decoder = OpusCodecFactory.CreateDecoder(Rate, Channels);
            used = Bytes;
        }
        else
        {
            encoder = OpusCodecFactory.CreateEncoder(Rate, Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
            encoder.Bitrate = 96000;
            encoder.Complexity = 5;
        }
    }

    internal string Capture(Action<byte[]> send, Action failed) =>
        audio.Capture((data, count) =>
        {
            var input = data.AsSpan(0, count);
            while (!closed && !input.IsEmpty)
            {
                int take = Math.Min(input.Length, Bytes - used);
                input[..take].CopyTo(pcm.AsSpan(used));
                input = input[take..];
                used += take;
                if (used != Bytes) continue;
                used = 0;
                int bytes = encoder!.Encode(MemoryMarshal.Cast<byte, short>(pcm), Samples, compressed, MaxPacket);
                if (bytes > 0 && !closed) send(compressed.AsSpan(0, bytes).ToArray());
            }
        }, failed);

    internal void Play(Action failed) => audio.Play(this, failed);

    internal void Enqueue(ReadOnlySpan<byte> packet)
    {
        if (closed || decoder == null || packet.Length is < 1 or > MaxPacket) return;
        lock (incoming)
        {
            if (closed) return;
            // Bound latency after network stalls. Leave room for one burst
            // while a cloud video frame is being transmitted.
            if (incoming.Count >= 6)
                while (incoming.Count > 2) incoming.Dequeue();
            if (incoming.Count == 0) first = Environment.TickCount64;
            incoming.Enqueue(packet.ToArray());
        }
    }

    internal int Buffered { get { lock (incoming) return incoming.Count; } }

    public int Read(byte[] buffer, int offset, int count)
    {
        var output = buffer.AsSpan(offset, count);
        while (!closed && !output.IsEmpty)
        {
            if (used == Bytes)
            {
                byte[] packet;
                lock (incoming)
                {
                    if (incoming.Count == 0) { buffering = true; break; }
                    if (buffering && incoming.Count == 1 && Environment.TickCount64 - first < 60) break;
                    packet = incoming.Dequeue();
                    buffering = false;
                }
                int n = decoder!.Decode(packet, MemoryMarshal.Cast<byte, short>(pcm.AsSpan()), Samples, false);
                if (n != Samples) throw new InvalidDataException("Invalid audio duration");
                used = 0;
            }
            int take = Math.Min(output.Length, Bytes - used);
            pcm.AsSpan(used, take).CopyTo(output);
            output = output[take..];
            used += take;
        }
        output.Clear();
        return count;
    }

    public void Dispose()
    {
        if (closed) return;
        closed = true;
        try { audio.Dispose(); } // join the audio worker before freeing the codec
        finally
        {
            lock (incoming) incoming.Clear();
            encoder?.Dispose();
            decoder?.Dispose();
            Array.Clear(pcm);
            Array.Clear(compressed);
        }
    }
}
