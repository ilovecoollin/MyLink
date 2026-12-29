using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MyLink;

// The DLL is optional. MF or the hardware driver may be unavailable even
// when the other end of a direct connection supports this feature.
internal sealed class VideoHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private VideoHandle() : base(true) { }
    protected override bool ReleaseHandle() { VideoClose(handle); return true; }

    private const string Library = "MyLinkVideo.dll";
    private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.System32;

    [DefaultDllImportSearchPaths(Search), DllImport(Library, ExactSpelling = true)]
    internal static extern int VideoBridgeVersion();
    [DefaultDllImportSearchPaths(Search), DllImport(Library, ExactSpelling = true)]
    private static extern int VideoOpen(int encoding, int width, int height, int rate, nint device, out VideoHandle result);
    [DefaultDllImportSearchPaths(Search), DllImport(Library, ExactSpelling = true)]
    private static extern void VideoClose(nint stream);
    [DefaultDllImportSearchPaths(Search), DllImport(Library, ExactSpelling = true)]
    internal static extern unsafe int VideoEncode(VideoHandle stream, nint texture, nint pixels, int pitch, int rate,
        byte* output, int capacity, out int size);
    [DefaultDllImportSearchPaths(Search), DllImport(Library, ExactSpelling = true)]
    internal static extern unsafe int VideoDecode(VideoHandle stream, byte* data, int length, byte* pixels, int pitch);

    internal static VideoHandle Open(bool encode, int w, int h, int rate = 0, nint device = 0)
    {
        Marshal.ThrowExceptionForHR(VideoOpen(encode ? 1 : 0, w, h, rate, device, out var stream));
        return stream;
    }
}

// All feedback is piggybacked on ordinary frame requests. A pre-0.2.13 host
// ignores their coordinates and continues serving independent JPEG images.
internal sealed class VideoRate
{
    private static readonly int[] Rates = [48, 32, 20, 12, 8, 5];
    private static readonly int[] Speeds = [60, 60, 60, 50, 40, 30];
    private int level, best, pressure, good, slowDecoder;
    private int relay = -1;
    internal int Mbps => relay < 0 ? Rates[level] : RelayVideo.Profiles[relay].Mbps;
    internal int Fps => relay < 0 ? Speeds[level] : RelayVideo.Profiles[relay].Fps;
    // The MF transform consumes 60 Hz timestamps even for a paced relay.
    internal int EncoderBps => (int)(Mbps * 60_000_000L / Fps);
    internal void Relay(int profile) => relay = profile;
    internal void Start(int link)
    {
        relay = -1;
        best = level = link >= 1000 ? 0 : link >= 100 ? 1 : 3;
        pressure = good = slowDecoder = 0;
    }

    // Reduce bitrate first for send stalls. If the decoder cannot keep up,
    // reduce the frame rate too. Use hysteresis to ignore occasional spikes.
    internal void Observe(int decodeMs, double writeMs)
    {
        double budget = 1000.0 / Fps;
        bool slow = decodeMs > budget;
        slowDecoder = slow ? slowDecoder + 1 : Math.Max(0, slowDecoder - 1);
        if (slow || writeMs > budget * .8)
        {
            good = 0;
            if (++pressure >= 4)
            {
                level = Math.Min(Rates.Length - 1, Math.Max(level + 1, slowDecoder >= 4 ? 3 : 0));
                pressure = slowDecoder = 0;
            }
        }
        else
        {
            pressure = Math.Max(0, pressure - 1);
            if (decodeMs < budget * .7 && writeMs < budget * .5 && ++good >= 120)
            {
                level = Math.Max(best, level - 1);
                good = 0;
            }
        }
    }
}

internal sealed class DesktopVideo : IDisposable
{
    internal const int Width = 1920, Height = 1080, Header = 16, Limit = 2 * 1024 * 1024;
    private VideoHandle? stream;
    private byte[]? storage;
    private bool failed;
    private int frames;
    internal readonly VideoRate Rate = new();
    internal bool Enabled { get; set; }
    internal int? Failure { get; private set; }
    internal bool Running => stream != null;
    internal bool CanEncode => Enabled && !failed;
    internal long CaptureStart;
    internal int Superseded;
    internal double WriteMs;
    internal static bool IsVideo(ReadOnlySpan<byte> data) => data.StartsWith("MLV1"u8);
    internal static bool Supported(int w, int h) => w >= Width && w <= 7680 && h * 16L == w * 9L;
    internal static double ReadMs(byte[] packet, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(offset)) / 10d;
    private static void PutMs(byte[] packet, int offset, double ms) =>
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(offset), (ushort)Math.Clamp(Math.Round(ms * 10), 0, 65535));

    public void Dispose()
    {
        stream?.Dispose();
        stream = null;
        storage = null;
        frames = 0;
    }

    internal unsafe byte[]? Encode(int w, int h, nint device, nint texture, nint pixels = 0, int pitch = 0)
    {
        if (!CanEncode || !Supported(w, h) || (texture == 0 && (pixels == 0 || pitch < w * 4))) return null;
        var start = Stopwatch.GetTimestamp();
        try
        {
            int bps = Rate.EncoderBps;
            stream ??= VideoHandle.Open(true, w, h, bps, device);
            storage ??= new byte[Limit];
            int length;
            fixed (byte* dst = storage)
                Marshal.ThrowExceptionForHR(VideoHandle.VideoEncode(stream, texture, pixels, pitch, bps,
                    dst + Header, Limit - Header, out length));
            if (length <= 4 || length > Limit - Header) throw new InvalidOperationException();
            "MLV1"u8.CopyTo(storage);
            storage[4] = (byte)(frames++ == 0 ? 1 : 0);
            storage[5] = (byte)Rate.Fps;
            storage[6] = (byte)Rate.Mbps;
            PutMs(storage, 8, Stopwatch.GetElapsedTime(CaptureStart, start).TotalMilliseconds);
            PutMs(storage, 10, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            PutMs(storage, 12, WriteMs);
            return storage.AsSpan(0, Header + length).ToArray();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Failure = ex.HResult;
            failed = true;
            Dispose();
            return null;
        }
    }

    // The receiver owns one reusable buffer. ReadLocal awaits the UI copy
    // before it hands this decoder another complete access unit.
    internal unsafe byte[]? Decode(byte[] packet)
    {
        if (failed) return null;
        try
        {
            if (packet.Length is <= Header + 4 or > Limit || !IsVideo(packet) || packet[4] > 1)
                throw new InvalidOperationException();
            if (packet[4] == 1) Dispose();
            else if (stream == null) throw new InvalidOperationException();
            stream ??= VideoHandle.Open(false, Width, Height);
            storage ??= new byte[Width * Height * 4];
            fixed (byte* src = packet, dst = storage)
                Marshal.ThrowExceptionForHR(VideoHandle.VideoDecode(stream, src + Header, packet.Length - Header,
                    dst, Width * 4));
            return storage;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Failure = ex.HResult;
            failed = true;
            Dispose();
            return null;
        }
    }
}
