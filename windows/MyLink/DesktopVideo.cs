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
    private static extern int VideoOpenSized(int encoding, int hevc, int width, int height, int rate, nint device,
        int targetWidth, int targetHeight, int quality, out VideoHandle result);
    [DefaultDllImportSearchPaths(Search), DllImport(Library, ExactSpelling = true)]
    private static extern void VideoClose(nint stream);
    [DefaultDllImportSearchPaths(Search), DllImport(Library, ExactSpelling = true)]
    internal static extern unsafe int VideoEncode(VideoHandle stream, nint texture, nint pixels, int pitch, int rate,
        byte* output, int capacity, out int size);
    [DefaultDllImportSearchPaths(Search), DllImport(Library, ExactSpelling = true)]
    internal static extern unsafe int VideoDecode(VideoHandle stream, byte* data, int length, int present);
    [DefaultDllImportSearchPaths(Search), DllImport(Library, ExactSpelling = true)]
    internal static extern nint VideoSurface(VideoHandle stream);
    [DefaultDllImportSearchPaths(Search), DllImport(Library, ExactSpelling = true)]
    internal static extern unsafe int VideoRead(VideoHandle stream, byte* output, int stride, int y, int lines, int shared);

    internal static VideoHandle Open(bool encode, int w, int h, int rate = 0, nint device = 0, bool hevc = false,
        int targetWidth = 1920, int quality = 50)
    {
        Marshal.ThrowExceptionForHR(VideoOpenSized(encode ? 1 : 0, hevc ? 1 : 0, w, h, rate, device,
            targetWidth, targetWidth * 9 / 16, quality, out var stream));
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
    private bool routed;
    internal int SourceWidth = 1920;
    internal int MaxWidth = 3840;
    internal int Width => Math.Min(MaxWidth, Settings?.OutputWidth(SourceWidth, relay >= 0,
        relay >= 0 ? relay : level) ?? 1920);
    internal VideoSettings? Settings;
    internal bool Hevc;
    private (int Fps, int Mbps) Profile
    {
        get
        {
            if (relay >= 0) return Settings?.RelayTarget(relay, Hevc, Width) ?? RelayVideo.Profiles[relay];
            int fps = Math.Min(Settings?.MaxFps ?? 60, Speeds[level]);
            int mbps = Width switch
            {
                3840 => level switch { 0 => routed ? 80 : 96, 1 => 60, 2 => 40, _ => Rates[level] },
                2560 => level switch { 0 => 64, 1 => 44, 2 => 28, _ => Rates[level] },
                1280 => Rates[level] / 2,
                _ => Rates[level]
            };
            if (Settings?.Quality == VideoQuality.Smooth) mbps = Math.Max(2, mbps * 2 / 3);
            if (Settings?.Quality == VideoQuality.Clear) mbps = mbps * 5 / 4;
            if (Settings?.Quality == VideoQuality.Ultra) mbps = mbps * 3 / 2;
            mbps = Math.Min(mbps, level == 0 ? (routed ? 100 : 120) : 72);
            return (fps, Math.Max(1, mbps * fps / Speeds[level]));
        }
    }
    internal int Mbps => Profile.Mbps;
    internal int Fps => Profile.Fps;
    // The MF transform consumes 60 Hz timestamps even for a paced relay.
    internal int EncoderBps => (int)(Mbps * 60_000_000L / Fps);
    internal void Relay(int profile) => relay = profile;
    internal void Start(int link, bool acrossSubnets = false)
    {
        routed = acrossSubnets;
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
            if (++pressure >= (Settings?.Resolution is > VideoResolution.Legacy ? 16 : 4))
            {
                level = Math.Min(Rates.Length - 1, Math.Max(level + 1, slowDecoder >= 4 && Width <= 1920 ? 3 : 0));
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
    internal const int Header = 16, Limit = 2 * 1024 * 1024;
    private VideoHandle? stream;
    private byte[]? storage;
    private bool failed, hevcFailed;
    private int frames, width, sourceWidth, quality;
    private nint sourceDevice;
    internal readonly VideoRate Rate = new();
    internal bool Enabled { get; set; }
    internal bool Hevc { get => Rate.Hevc; private set => Rate.Hevc = value; }
    internal bool HevcFailed => hevcFailed;

    internal void Configure(VideoSettings? settings)
    {
        Rate.Settings = settings;
        bool next = !hevcFailed && settings?.Codec is VideoCodec.Auto or VideoCodec.Hevc;
        if (next == Hevc) return;
        Dispose();
        Hevc = next;
    }
    internal int? Failure { get; private set; }
    internal bool Running => stream != null;
    internal bool CanEncode => Enabled && (Hevc ? !hevcFailed : !failed);
    internal long CaptureStart;
    internal int Superseded;
    internal double WriteMs;
    internal static bool IsVideo(ReadOnlySpan<byte> data) => data.StartsWith("MLV1"u8);
    internal static bool IsHevc(ReadOnlySpan<byte> data) => data.Length >= Header && (data[7] & 1) != 0;
    // IDs 0 and 1 are the original 1080p AVC/HEVC packets. Reject unknown
    // dimensions before allocating or passing a target buffer to the decoder.
    internal static int FrameWidth(ReadOnlySpan<byte> data) => data.Length < Header ? 0 :
        (data[7] >> 1) switch { 0 => 1920, 1 => 1280, 2 => 2560, 3 => 3840, _ => 0 };
    internal static bool Supported(int w, int h) => w >= 1280 && w <= 7680 && h * 16L == w * 9L;
    internal static int ServiceTime(byte[] packet) => BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(14));
    internal static void SetServiceTime(byte[] packet, long ms) =>
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(14), (ushort)Math.Clamp(ms, 0, 65535));
    internal static double ReadMs(byte[] packet, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(offset)) / 10d;
    private static void PutMs(byte[] packet, int offset, double ms) =>
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(offset), (ushort)Math.Clamp(Math.Round(ms * 10), 0, 65535));

    public void Dispose()
    {
        stream?.Dispose();
        stream = null;
        Surface = 0;
        storage = null;
        frames = 0;
    }

    internal unsafe byte[]? Encode(int w, int h, nint device, nint texture, nint pixels = 0, int pitch = 0)
    {
        if (!CanEncode || !Supported(w, h) || (texture == 0 && (pixels == 0 || pitch < w * 4))) return null;
        if (w < 1920 && (Rate.Settings?.Resolution ?? VideoResolution.Legacy) == VideoResolution.Legacy)
            return null;
        Rate.SourceWidth = w;
        var start = Stopwatch.GetTimestamp();
        try
        {
            int target = Rate.Width;
            int speed = Rate.Settings?.EncoderQuality ?? 50;
            if (stream != null && (width != target || quality != speed || sourceWidth != w || sourceDevice != device))
                Dispose();
            width = target;
            quality = speed;
            sourceWidth = w;
            sourceDevice = device;
            int bps = Rate.EncoderBps;
            stream ??= VideoHandle.Open(true, w, h, bps, device, Hevc, width, quality);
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
            storage[7] = (byte)((Hevc ? 1 : 0) | (width switch { 1280 => 2, 2560 => 4, 3840 => 6, _ => 0 }));
            PutMs(storage, 8, Stopwatch.GetElapsedTime(CaptureStart, start).TotalMilliseconds);
            PutMs(storage, 10, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            PutMs(storage, 12, WriteMs);
            return storage.AsSpan(0, Header + length).ToArray();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Failure = ex.HResult;
            Dispose();
            if (width > 1920)
            {
                Rate.MaxWidth = width == 3840 ? 2560 : 1920;
                return Encode(w, h, device, texture, pixels, pitch);
            }
            if (Hevc)
            {
                hevcFailed = true;
                Hevc = false;
                return Encode(w, h, device, texture, pixels, pitch);
            }
            failed = true;
            return null;
        }
    }

    internal nint Surface { get; private set; }
    internal long DecodeCompleted { get; private set; }

    internal unsafe byte[] ReadRows(int row, int lines)
    {
        if (stream == null || row < 0 || lines < 1 || lines > width * 9 / 16 - row)
            throw new ArgumentOutOfRangeException(nameof(row));
        int size = width * 4 * lines;
        if (storage?.Length != size) storage = new byte[size];
        fixed (byte* dst = storage)
            Marshal.ThrowExceptionForHR(VideoHandle.VideoRead(stream, dst, width * 4, row, lines, Surface != 0 ? 1 : 0));
        return storage;
    }

    internal byte[]? Decode(byte[] packet) =>
        DecodeFrame(packet, false) ? ReadRows(0, width * 9 / 16) : null;

    internal unsafe bool DecodeFrame(byte[] packet, bool present, nint pixels = 0, int stride = 0)
    {
        bool hevc = IsHevc(packet);
        if (hevc ? hevcFailed : failed) return false;
        try
        {
            int w = FrameWidth(packet);
            if (w == 0 || packet.Length is <= Header + 4 or > Limit || !IsVideo(packet) || packet[4] > 1)
                throw new InvalidOperationException();
            if (packet[4] == 1) { Dispose(); Hevc = hevc; width = w; }
            else if (stream == null || Hevc != hevc || width != w) throw new InvalidOperationException();
            stream ??= VideoHandle.Open(false, w, w * 9 / 16, hevc: hevc, targetWidth: w);
            Surface = present ? VideoHandle.VideoSurface(stream) : 0;
            fixed (byte* src = packet)
                Marshal.ThrowExceptionForHR(VideoHandle.VideoDecode(stream, src + Header, packet.Length - Header, Surface != 0 ? 1 : 0));
            DecodeCompleted = Stopwatch.GetTimestamp();
            if (Surface == 0 && pixels != 0)
                Marshal.ThrowExceptionForHR(VideoHandle.VideoRead(stream, (byte*)pixels, stride, 0, w * 9 / 16, 0));
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Failure = ex.HResult;
            if (FrameWidth(packet) <= 1920)
            {
                if (hevc) hevcFailed = true;
                else failed = true;
            }
            Dispose();
            return false;
        }
    }
}
