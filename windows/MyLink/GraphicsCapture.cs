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
            DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
        session = pool.CreateCaptureSession(item);
        session.StartCapture();
    }

    private void OnClosed(GraphicsCaptureItem sender, object args) => closed = true;

    public byte[] Read(Rectangle area, bool direct, PlayerCapture? player = null, bool highBandwidth = false)
    {
        bool updated = Update(area, true);
        if (!updated && player?.Pending != true) return [];
        return WithPixels(area, bitmap => player == null ? WindowsSurface.Encode(bitmap, direct, highBandwidth: highBandwidth) :
            player.Encode(bitmap, area, direct, updated, highBandwidth));
    }

    internal byte[] WithPixels(Rectangle area, Func<Bitmap, byte[]> encode) =>
        readback.WithPixels(context, area, encode);

    // A second, optional player window must never stall desktop capture.
    internal bool Update(Rectangle area, bool waitForFirst)
    {
        // The producer is free-threaded. Drain at most two buffers so the
        // displayed frame is fresh even on slower relay connections.
        var frame = pool.TryGetNextFrame();
        if (waitForFirst && !readback.HasFrame)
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
            if (pool.TryGetNextFrame() is { } latest)
            {
                frame.Dispose();
                frame = latest;
            }
            if (frame.ContentSize.Width != area.Width || frame.ContentSize.Height != area.Height)
                throw new InvalidOperationException("Display changed");
            using var surface = frame.Surface;
            var access = surface.As<IDirect3DDxgiInterfaceAccess>();
            var iid = typeof(ID3D11Texture2D).GUID;
            using var texture = new ID3D11Texture2D(access.GetInterface(ref iid));
            readback.Copy(device, context, texture, area);
        }
        finally { frame?.Dispose(); }
        return true;
    }

    public void Dispose()
    {
        if (item != null) item.Closed -= OnClosed;
        session?.Dispose();
        pool?.Dispose();
        projected?.Dispose();
        readback.Dispose();
        context?.Dispose();
        device?.Dispose();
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
