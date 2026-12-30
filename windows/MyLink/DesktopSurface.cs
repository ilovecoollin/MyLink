using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;

namespace MyLink;

internal enum DesktopAction : byte { Frame = 1, Move, Down, Up, Wheel, KeyDown, KeyUp, Release, Text }

internal readonly record struct DesktopInput(DesktopAction Action, ushort X = 0, ushort Y = 0, short Value = 0,
    string? Text = null)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    // Old hosts ignore frame coordinates and will simply send a JPEG.
    internal static readonly DesktopInput Negotiate = new(DesktopAction.Frame, 0x4D4C, 2);
    internal static readonly DesktopInput CaptureOptions = new(DesktopAction.Frame, 0x4D4C, 3);
    internal static readonly DesktopInput VideoOptions = new(DesktopAction.Frame, 0x4D4C, 4);
    internal static readonly DesktopInput StreamOptions = new(DesktopAction.Frame, 0x4D4C, 5);
    internal static readonly DesktopInput Diagnostics = new(DesktopAction.Frame, 0x4D4C, 6);
    internal static readonly DesktopInput Reset = new(DesktopAction.Release, 0x4D4C, 7);
    internal static readonly DesktopInput KeyboardOptions = new(DesktopAction.Frame, 0x4D4C, 8);
    internal static readonly DesktopInput SoundOptions = new(DesktopAction.Frame, 0x4D4C, 9);
    internal static readonly DesktopInput RelayOptions = new(DesktopAction.Frame, 0x4D4C, 10);
    internal static readonly byte[] Next = new DesktopInput(DesktopAction.Frame).Encode();

    internal static IEnumerable<DesktopInput> Commit(string text)
    {
        // A composition can commit a whole phrase at once. Never split a surrogate pair.
        var chunk = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsControl(rune)) continue;
            if (chunk.Length + rune.Utf16SequenceLength > 320)
            {
                yield return new DesktopInput(DesktopAction.Text, Text: chunk.ToString());
                chunk.Clear();
            }
            chunk.Append(rune.ToString());
        }
        if (chunk.Length > 0) yield return new DesktopInput(DesktopAction.Text, Text: chunk.ToString());
    }

    public byte[] Encode()
    {
        if (!Valid) throw new InvalidDataException();
        if (Action == DesktopAction.Text) return [(byte)Action, .. Utf8.GetBytes(Text!)];
        byte[] data = new byte[7];
        data[0] = (byte)Action;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(1), X);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(3), Y);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(5), Value);
        return data;
    }

    public static DesktopInput Decode(byte[] data)
    {
        if (data.Length is >= 2 and <= 1025 && data[0] == (byte)DesktopAction.Text)
        {
            var text = new DesktopInput(DesktopAction.Text, Text: Utf8.GetString(data.AsSpan(1)));
            return text.Valid ? text : throw new InvalidDataException();
        }
        if (data.Length != 7) throw new InvalidDataException();
        var action = (DesktopAction)data[0];
        short value = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(5));
        var input = new DesktopInput(action, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(1)),
            BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(3)), value);
        return input.Valid ? input : throw new InvalidDataException();
    }

    // Older receivers reject an unknown virtual key by closing the session.
    internal bool ExtendedKey => Action is DesktopAction.KeyDown or DesktopAction.KeyUp &&
        Value is 19 or 44 or 91 or 92 or 93 or >= 124 and <= 135 or 144 or 145 or 226;

    internal static bool Modifier(short value) => value is 16 or 17 or 18 or 91 or 92 or >= 160 and <= 165;
    internal static bool SecureAttention(IEnumerable<short> held, short value) => value == 46 &&
        held.Any(k => k is 17 or 162 or 163) && held.Any(k => k is 18 or 164 or 165);

    public bool Valid => Action switch
        {
            DesktopAction.Text => Text is { Length: > 0 and <= 512 } && !Text.Any(char.IsControl) &&
                Utf8.GetByteCount(Text) <= 1024,
            DesktopAction.Frame or DesktopAction.Move or DesktopAction.Release => Value == 0,
            DesktopAction.Down or DesktopAction.Up => Value is >= 0 and <= 2,
            DesktopAction.Wheel => Value is >= -1200 and <= 1200,
            DesktopAction.KeyDown or DesktopAction.KeyUp => ExtendedKey || Value is 8 or 9 or 13 or 16 or 17 or 18 or 20 or 27
                or >= 32 and <= 40 or 45 or 46 or >= 48 and <= 57 or >= 65 and <= 90 or >= 96 and <= 123
                or >= 160 and <= 165 or >= 186 and <= 192 or >= 219 and <= 222,
            _ => false
        };
}

internal enum CaptureMode : byte { WGC, DXGI, GDI }

internal interface IDesktopSurface
{
    bool Available { get; }
    bool OutputReady { get; }
    bool ControlHeld => false;
    DesktopOutput? CapturedOutput { get; }
    void DisplayLost() => Release();
    void MonitorPlayback() { }
    bool PlayingVideo => false;
    bool ProtectedContent => false;
    VideoStatus Video => VideoStatus.Normal;
    CaptureMode ActiveMode { get; }
    byte[] Capture(bool direct, CaptureMode mode, bool virtualDisplay = false, bool highBandwidth = false,
        DesktopVideo? video = null);
    bool Apply(DesktopInput input);
    bool Release();
}

// Only used for a live, visibly indicated share of the current interactive desktop.
// Never switch desktops, elevate privileges, or open a locked/secure desktop.
internal sealed class WindowsSurface : IDesktopSurface, IDisposable
{
    private PlaybackMonitor? playback;
    public void MonitorPlayback() => playback = new();
    public bool PlayingVideo => playback?.Poll(Environment.TickCount64) == true;
    private DesktopDuplication? duplication;
    private GraphicsCapture? graphics;
    private PlayerCapture? player;
    private CaptureMode requested;
    private bool graphicsFailed;
    private DesktopOutput? source;
    private volatile DesktopOutput? captured;
    public DesktopOutput? CapturedOutput => captured;
    public bool OutputReady => output() is { Disconnected: false };
    private bool sourceVirtual;
    public CaptureMode ActiveMode { get; private set; }
    public bool ProtectedContent => duplication?.ProtectedContent ?? false;
    public VideoStatus Video => player?.Status ?? VideoStatus.Normal;
    private long retryAt;
    private readonly HashSet<short> keys = [], buttons = [];
    public bool ControlHeld => keys.Contains(17) || keys.Contains(162) || keys.Contains(163);
    internal delegate uint Insert(uint count, ref Input first, int size);
    private readonly Insert insert;
    private CaptionButton? pressedCaption;
    private readonly Func<DesktopOutput?> output;
    public WindowsSurface() : this(SendInput, DesktopOutput.Read) { }
    internal WindowsSurface(Insert insert, Func<DesktopOutput?> output, DesktopOutput? initialFrame = null)
    {
        this.insert = insert;
        this.output = output;
        captured = initialFrame;
    }
    private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().Single(c => c.FormatID == ImageFormat.Jpeg.Guid);
    public bool Available
    {
        get
        {
            var input = OpenInputDesktop(0, false, 1);
            if (input == 0) return false;
            try
            {
                var name = new StringBuilder(64);
                return GetUserObjectInformation(input, 2, name, name.Capacity * 2, out _) &&
                    name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
            }
            finally { CloseDesktop(input); }
        }
    }

    private void CloseSource()
    {
        playback?.Motion.Dispose();
        player?.Dispose();
        player = null;
        graphics?.Dispose();
        graphics = null;
        duplication?.Dispose();
        duplication = null;
    }

    public void Dispose() => CloseSource();

    public void DisplayLost()
    {
        Release();
        // Reopen on the capture thread even if Windows recycled the handle.
        captured = null;
    }

    private byte[] DropSource()
    {
        captured = null;
        CloseSource();
        source = null;
        return [];
    }

    public byte[] Capture(bool direct, CaptureMode mode, bool virtualDisplay = false, bool highBandwidth = false,
        DesktopVideo? video = null)
    {
        if (!Available) throw new InvalidOperationException();
        var screen = output();
        if (screen is not { Disconnected: false }) return DropSource();
        bool changed = captured == null || screen != source || virtualDisplay != sourceVirtual;
        // Only the capture worker switches and disposes sources, never the UI thread.
        if (mode != requested || changed || video is { Running: true, Enabled: false })
        {
            video?.Dispose();
            CloseSource();
            requested = mode;
            source = screen;
            sourceVirtual = virtualDisplay;
            graphicsFailed = false;
            retryAt = 0;
        }
        byte[] bytes;
        try { bytes = CaptureOutput(screen, direct, mode, highBandwidth, video); }
        catch (System.ComponentModel.Win32Exception) when (output() != screen)
        {
            // CopyFromScreen lost its source while Windows changed displays.
            return DropSource();
        }
        if (output() != screen) return DropSource();
        if (bytes.Length > 0) captured = screen;
        return bytes;
    }

    private byte[] CaptureOutput(DesktopOutput screen, bool direct, CaptureMode mode, bool highBandwidth,
        DesktopVideo? video)
    {
        var area = screen.Area;
        if (mode == CaptureMode.WGC && !graphicsFailed)
        {
            try
            {
                graphics ??= GraphicsCapture.Open(area, monitor: screen.Monitor);
                ActiveMode = CaptureMode.WGC;
                return graphics.Read(area, direct, player ??= new PlayerCapture(), highBandwidth, video, playback?.Motion);
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or UnauthorizedAccessException or OperationCanceledException))
            {
                // Unsupported device, failed first frame or output mode change.
                // Never restart a capture the OS has explicitly closed or denied.
                CloseSource();
                video?.Dispose();
                graphicsFailed = true;
            }
        }
        if (TryDuplication(mode, sourceVirtual) && Environment.TickCount64 >= retryAt)
        {
            try
            {
                duplication ??= DesktopDuplication.Open(area, screen.Monitor);
                ActiveMode = CaptureMode.DXGI;
                return duplication.Read(area, direct, highBandwidth, video?.Rate.Settings?.Quality ?? VideoQuality.Auto, playback?.Motion);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Driver, screen mode or session changed. Retry without closing the call.
                duplication?.Dispose();
                duplication = null;
                retryAt = Environment.TickCount64 + 15_000;
            }
        }
        ActiveMode = CaptureMode.GDI;
        using var full = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(full)) g.CopyFromScreen(area.Location, Point.Empty, area.Size);
        playback?.Motion.Observe(full, Environment.TickCount64);
        return Encode(full, direct, true, highBandwidth: highBandwidth, preference: video?.Rate.Settings?.Quality ?? VideoQuality.Auto);
    }

    // A headless indirect display may expose a DXGI output that never
    // presents subsequent frames. Keep WGC first and manual DXGI available.
    internal static bool TryDuplication(CaptureMode mode, bool virtualDisplay) =>
        mode == CaptureMode.DXGI || (mode == CaptureMode.WGC && !virtualDisplay);

    internal static byte[] Encode(Bitmap full, bool direct = false, bool cursorVisible = false,
        PlayerPatch? patch = null, bool highBandwidth = false, VideoQuality preference = VideoQuality.Auto)
    {
        double ratio = Math.Min(1, Math.Min((direct ? 1920d : 1440d) / full.Width, (direct ? 1080d : 900d) / full.Height));
        ReadOnlySpan<long> qualities = preference switch
        {
            VideoQuality.Smooth => direct ? [72, 60, 45] : [45, 32, 24],
            VideoQuality.Clear or VideoQuality.Ultra => direct ? [96, 90, 80, 65] : [80, 65, 48, 30],
            _ => !direct ? [60, 42, 30] : highBandwidth ? [94, 88, 72, 52] : [88, 72, 52]
        };
        foreach (long quality in qualities)
        {
            // WGC already contains the cursor. Encode its read-only pixels directly
            // unless we actually need to draw or change size.
            using var scaled = ratio == 1 && patch == null && !cursorVisible ? null :
                new Bitmap(Math.Max(1, (int)(full.Width * ratio)), Math.Max(1, (int)(full.Height * ratio)),
                    PixelFormat.Format32bppRgb);
            if (scaled != null)
            {
                bool reduced = ratio == .5 && TryHalfSize(full, scaled);
                using var g = Graphics.FromImage(scaled);
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                if (ratio == 1) g.DrawImageUnscaled(full, 0, 0);
                else if (!reduced) g.DrawImage(full, 0, 0, scaled.Width, scaled.Height);
                patch?.Draw(g, full.Size, scaled.Size);
                var cursor = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
                if (cursorVisible && GetCursorInfo(ref cursor) && cursor.Flags == 1)
                {
                    var dc = g.GetHdc();
                    try { DrawIconEx(dc, (int)(cursor.X * ratio), (int)(cursor.Y * ratio), cursor.Icon, 0, 0, 0, 0, 3); }
                    finally { g.ReleaseHdc(dc); }
                }
            }
            using var stream = new MemoryStream();
            using var options = new EncoderParameters(1);
            options.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            (scaled ?? full).Save(stream, Jpeg, options);
            if (stream.Length <= (direct ? 2048 : 255) * 1024) return stream.ToArray();
            if (quality != 94) ratio *= .72;
        }
        throw new InvalidDataException();
    }

    // Common 4K -> 1080p path. Average each 2x2 block of BGRA pixels, respecting
    // the GPU's row pitch. Other layouts and CPUs keep the GDI+ resampler.
    private static unsafe bool TryHalfSize(Bitmap full, Bitmap scaled)
    {
        if (!Avx2.IsSupported || full.Width % 8 != 0 || full.Width != 2 * scaled.Width ||
            full.Height != 2 * scaled.Height || full.PixelFormat != PixelFormat.Format32bppRgb) return false;
        var src = full.LockBits(new Rectangle(Point.Empty, full.Size), ImageLockMode.ReadOnly, full.PixelFormat);
        try
        {
            var dst = scaled.LockBits(new Rectangle(Point.Empty, scaled.Size), ImageLockMode.WriteOnly, scaled.PixelFormat);
            try
            {
                var even = Vector256.Create(0, 2, 4, 6, 0, 0, 0, 0);
                for (int y = 0; y < dst.Height; y++)
                {
                    byte* row = (byte*)src.Scan0 + 2 * y * src.Stride;
                    byte* output = (byte*)dst.Scan0 + y * dst.Stride;
                    for (int x = 0; x < src.Width; x += 8)
                    {
                        var vertical = Avx2.Average(Vector256.Load(row + 4 * x), Vector256.Load(row + src.Stride + 4 * x));
                        var pixels = Avx2.Average(vertical, Avx2.ShiftRightLogical128BitLane(vertical, 4));
                        Avx2.PermuteVar8x32(pixels.AsInt32(), even).GetLower().AsByte().Store(output + 2 * x);
                    }
                }
            }
            finally { scaled.UnlockBits(dst); }
        }
        finally { full.UnlockBits(src); }
        return true;
    }

    public bool Apply(DesktopInput input)
    {
        if (!Available) throw new InvalidOperationException();
        var (action, x, y, value, _) = input;
        if (action == DesktopAction.Release) return Release();
        var screen = output();
        if (screen is not { Disconnected: false } || captured != screen)
        {
            // Never replay input on a different screen after hot-plug.
            Release();
            return false;
        }
        if (action == DesktopAction.Text)
        {
            // Send only committed UTF-16 units. No clipboard changes or IME replay.
            var batch = UnicodeKeys(input.Text!);
            return insert((uint)batch.Length, ref batch[0], Marshal.SizeOf<Input>()) == batch.Length;
        }
        if (action is DesktopAction.KeyDown or DesktopAction.KeyUp)
        {
            bool up = action == DesktopAction.KeyUp;
            if (up && !keys.Contains(value)) return true;
            if (!up && DesktopInput.SecureAttention(keys, value)) return false;
            // Auto-repeat belongs to the character/function key, not the modifier.
            if (!up && DesktopInput.Modifier(value) && keys.Contains(value)) return true;
            if (!Key(value, up)) return false;
            if (up) keys.Remove(value);
            else keys.Add(value);
            return true;
        }
        if (action == DesktopAction.Up && !buttons.Contains(value) && !(value == 0 && pressedCaption != null))
            return true;
        var flags = action switch
        {
            DesktopAction.Down => 2u << (2 * value),
            DesktopAction.Up => 4u << (2 * value),
            DesktopAction.Wheel => 0x800u,
            _ => 0u
        };
        // A movement sample may have been coalesced. Position first, then
        // deliver the button or wheel transition in the same ordered batch.
        var point = screen.Map(x, y);
        var position = new Input { Mouse = new MouseInput { X = point.X, Y = point.Y, Flags = 0xC001u } };
        if (action == DesktopAction.Move) return Send(position);
        if (value == 0 && action == DesktopAction.Down && buttons.Count == 0)
        {
            if (pressedCaption != null) return true;
            if (CaptionButton.At(screen.Pixel(x, y)) is { } button)
            {
                if (!Send(position)) return false;
                pressedCaption = button;
                return true;
            }
        }
        if (value == 0 && action == DesktopAction.Up && pressedCaption is { } pressed)
        {
            pressedCaption = null;
            if (!Send(position)) return false;
            if (CaptionButton.At(screen.Pixel(x, y)) == pressed) pressed.Invoke();
            return true;
        }
        Span<Input> batchMouse = stackalloc Input[2];
        batchMouse[0] = position;
        batchMouse[1] = new Input { Mouse = new MouseInput { Flags = flags,
            Data = action == DesktopAction.Wheel ? value : 0 } };
        if (insert(2, ref batchMouse[0], Marshal.SizeOf<Input>()) != 2) return false;
        if (action == DesktopAction.Down) buttons.Add(value);
        if (action == DesktopAction.Up) buttons.Remove(value);
        return true;
    }

    public bool Release()
    {
        pressedCaption = null;
        // Only release keys this session successfully pressed. Keep failed
        // releases available for an explicit reset, never replay a click.
        keys.RemoveWhere(value => Key(value, true));
        buttons.RemoveWhere(value =>
            Send(new Input { Mouse = new MouseInput { Flags = 4u << (2 * value) } }));
        return keys.Count == 0 && buttons.Count == 0;
    }

    private bool Key(short value, bool up)
    {
        // Microsoft Bopomofo ignores a Shift tap with a zero scan code.
        // Use physical left/right modifiers on both press and release.
        ushort scan = value switch
        {
            16 or 160 => 0x2A, 161 => 0x36,
            17 or 162 or 163 => 0x1D,
            18 or 164 or 165 => 0x38,
            91 => 0x5B, 92 => 0x5C,
            _ => 0
        };
        uint release = up ? 2u : 0u;
        if (scan != 0)
            return Send(new Input { Type = 1, Keyboard = new KeyboardInput { Scan = scan,
                Flags = 8u | release | (value is 91 or 92 or 163 or 165 ? 1u : 0u) } });
        bool extended = value is >= 33 and <= 40 or >= 44 and <= 46 or 93 or 111 or 144;
        return Send(new Input { Type = 1, Keyboard = new KeyboardInput { VirtualKey = (ushort)value,
            Scan = (ushort)(MapVirtualKeyW((uint)value, 0) & 0xff),
            Flags = release | (extended ? 1u : 0u) } });
    }

    private static Input[] UnicodeKeys(string text)
    {
        var batch = new Input[text.Length * 2];
        for (int i = 0; i < batch.Length; i++)
            batch[i] = new Input { Type = 1, Keyboard = new KeyboardInput { Scan = text[i / 2],
                Flags = (i & 1) == 0 ? 4u : 6u } };
        return batch;
    }

    private bool Send(Input input) => insert(1, ref input, Marshal.SizeOf<Input>()) == 1;

    // MyLink ships for Windows x64. INPUT's union starts at the 8-byte alignment boundary.
    [StructLayout(LayoutKind.Explicit)]
    internal struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public MouseInput Mouse;
        [FieldOffset(8)] public KeyboardInput Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct MouseInput { public int X, Y, Data; public uint Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct KeyboardInput { public ushort VirtualKey, Scan; public uint Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo { public int Size, Flags; public nint Icon; public int X, Y; }

    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint code, uint mapType);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, ref Input input, int size);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(nint handle, int index, StringBuilder name, int size, out int needed);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo cursor);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(nint dc, int x, int y, nint icon,
        int width, int height, uint step, nint brush, uint flags);
}
