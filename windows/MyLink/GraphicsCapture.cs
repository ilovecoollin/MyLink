using System.Drawing;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace MyLink;

// Windows Graphics Capture on the same primary display as the visible sharing
// banner. Keep Windows' capture indicator and protected-content handling intact.
internal sealed class GraphicsCapture : IDisposable
{
    private readonly DesktopReadback readback = new();
    private ID3D11Device device = null!;
    private ID3D11DeviceContext context = null!;
    private IDirect3DDevice projected = null!;
    private GraphicsCaptureItem item = null!;
    private Direct3D11CaptureFramePool pool = null!;
    private GraphicsCaptureSession session = null!;
    private volatile bool closed;
    private readonly AutoResetEvent arrival = new(false);
    private bool hasFrame;
    private int checkPlayer;
    private bool fastCapture;

    public static GraphicsCapture Open(Rectangle area, nint window = 0, nint monitor = 0)
    {
        if (!GraphicsCaptureSession.IsSupported()) throw new NotSupportedException();
        var capture = new GraphicsCapture();
        try { capture.Start(area, window, monitor); return capture; }
        catch { capture.Dispose(); throw; }
    }

    private void Start(Rectangle area, nint window, nint monitor)
    {
        var factory = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        var handle = window != 0 ? factory.CreateForWindow(window, ref iid) :
            factory.CreateForMonitor(monitor != 0 ? monitor : MonitorFromPoint(area.Location, 0), ref iid);
        try { item = GraphicsCaptureItem.FromAbi(handle); }
        finally { Marshal.Release(handle); }
        if (item.Size.Width != area.Width || item.Size.Height != area.Height) throw new NotSupportedException();
        item.Closed += OnClosed;

        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0],
            out device, out context).CheckError();
        using (var multithread = context.QueryInterface<ID3D11Multithread>())
            multithread.SetMultithreadProtected(true);
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var ptr));
        try { projected = MarshalInterface<IDirect3DDevice>.FromAbi(ptr); }
        finally { Marshal.Release(ptr); }
        pool = Direct3D11CaptureFramePool.CreateFreeThreaded(projected,
            DirectXPixelFormat.B8G8R8A8UIntNormalized, window == 0 ? 3 : 2, item.Size);
        pool.FrameArrived += FrameReady;
        session = pool.CreateCaptureSession(item);
        session.StartCapture();
    }

    private void OnClosed(GraphicsCaptureItem sender, object args) => closed = true;

    private void FrameReady(Direct3D11CaptureFramePool sender, object args)
    {
        try { arrival.Set(); } catch (ObjectDisposedException) { }
    }

    public byte[] Read(Rectangle area, bool direct, PlayerCapture? player = null, bool highBandwidth = false,
        DesktopVideo? video = null, VideoMotion? motion = null)
    {
        var encoder = video?.CanEncode == true && DesktopVideo.Supported(area.Width, area.Height)
            ? video : null;
        if (fastCapture != (encoder != null))
        {
            fastCapture = encoder != null;
            // Windows 11 24H2 defaults to 16 ms. At 60 Hz normal compositor
            // jitter can put two presents inside that interval and lose one.
            // Only adjust our own WGC session. Earlier Windows keeps its default.
            try { session.As<ICaptureTiming>().SetInterval(TimeSpan.FromMilliseconds(fastCapture ? 2 : 16).Ticks); }
            catch (Exception e) when (e is InvalidCastException or COMException or NotSupportedException) { }
        }
        bool updated = Update(area, true, encoder, player, out var result, motion);
        if (result != null) return result;
        if (!updated && player?.Pending != true) return [];
        var preference = video?.Rate.Settings?.Quality ?? VideoQuality.Auto;
        return WithPixels(area, bitmap => player == null ?
            WindowsSurface.Encode(bitmap, direct, highBandwidth: highBandwidth, preference: preference) :
            player.Encode(bitmap, area, direct, updated, highBandwidth, preference, motion));
    }

    internal byte[] WithPixels(Rectangle area, Func<Bitmap, byte[]> encode) =>
        readback.WithPixels(context, area, encode);

    // A second, optional player window must never stall desktop capture.
    internal bool Update(Rectangle area, bool waitForFirst) => Update(area, waitForFirst, null, null, out _);

    private bool Update(Rectangle area, bool waitForFirst, DesktopVideo? encoder, PlayerCapture? player, out byte[]? result,
        VideoMotion? motion = null)
    {
        result = null;
        arrival.Reset();
        var frame = pool.TryGetNextFrame();
        if (frame == null && hasFrame && encoder != null)
        {
            // Discard stale notifications, but retain the same deadline.
            var deadline = Environment.TickCount64 + 21;
            while (frame == null && !closed && deadline - Environment.TickCount64 is > 0 and var left)
            {
                if (!arrival.WaitOne((int)left)) break;
                frame = pool.TryGetNextFrame();
            }
        }
        if (waitForFirst && !hasFrame)
        {
            long deadline = Environment.TickCount64 + 1200;
            while (frame == null && !closed && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(8);
                frame = pool.TryGetNextFrame();
            }
            if (frame == null && !closed) throw new TimeoutException();
        }
        try
        {
            if (closed) throw new OperationCanceledException();
            if (frame == null) return false;
            // At 60 Hz both slots can be occupied after a single late callback.
            // Keep the earlier present while it is fresh and never queue older
            // content on a slow route or when the user resumes sharing.
            var now = System.Diagnostics.Stopwatch.GetElapsedTime(0);
            for (int drain = 0; drain < 2; ++drain)
            {
                if (encoder?.Rate.Fps == 60 && now - frame.SystemRelativeTime < TimeSpan.FromMilliseconds(26)) break;
                if (pool.TryGetNextFrame() is not { } latest) break;
                if (encoder != null) encoder.Superseded++;
                frame.Dispose();
                frame = latest;
            }
            if (frame.ContentSize.Width != area.Width || frame.ContentSize.Height != area.Height)
                throw new InvalidOperationException("Display changed");
            using var surface = frame.Surface;
            var access = surface.As<IDirect3DDxgiInterfaceAccess>();
            var iid = typeof(ID3D11Texture2D).GUID;
            using var texture = new ID3D11Texture2D(access.GetInterface(ref iid));
            hasFrame = true;
            // Keep the existing protected-window and black-video checks. A
            // periodic probe avoids reading every 4K frame back to the CPU.
            bool probe = player != null && (player.Pending ||
                (encoder != null && checkPlayer++ % 30 == 0 && PlayerWindow.Find(area) != null));
            if (encoder == null || probe) readback.Copy(device, context, texture, area);
            if (encoder != null && probe && !player!.Pending)
            {
                bool dark = false;
                readback.WithPixels(context, area, bitmap =>
                {
                    var window = PlayerWindow.Find(area);
                    dark = window.HasValue && PlayerCapture.Black(bitmap, window.Value.RelativeTo(area));
                    return [];
                });
                probe = dark;
            }
            if (encoder != null && !probe)
            {
                // Feed the leased surface directly to the GPU. Keep the lease
                // until the encoder has consumed it; the pool has two free slots.
                result = encoder.Encode(area.Width, area.Height, device.NativePointer, texture.NativePointer);
                if (result == null) readback.Copy(device, context, texture, area);
                else motion?.Observe(device, context, texture, Environment.TickCount64);
            }
            else encoder?.Dispose();
        }
        finally { frame?.Dispose(); }
        return true;
    }

    public void Dispose()
    {
        if (item != null) item.Closed -= OnClosed;
        session?.Dispose();
        if (pool != null) pool.FrameArrived -= FrameReady;
        pool?.Dispose();
        arrival.Dispose();
        projected?.Dispose();
        readback.Dispose();
        context?.Dispose();
        device?.Dispose();
    }

    // IGraphicsCaptureSession5 inherits IInspectable (three additional slots).
    [ComImport, Guid("67C0EA62-1F85-5061-925A-239BE0AC09CB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICaptureTiming
    {
        void GetIids(out uint count, out nint iids);
        void GetRuntimeClassName(out nint name);
        void GetTrustLevel(out int level);
        long GetInterval();
        void SetInterval(long ticks);
    }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, ref Guid iid);
        nint CreateForMonitor(nint monitor, ref Guid iid);
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        nint GetInterface(ref Guid iid);
    }

    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("d3d11.dll")] private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint device, out nint result);
}
