using System.Drawing;
using System.Drawing.Imaging;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace MyLink;

// Created on demand for the visible share. Only one capture runs at a time.
// The mapped surface stays inside the encoder. Do not retain a desktop copy.
internal sealed class DesktopDuplication : IDisposable
{
    private ID3D11Device device = null!;
    private ID3D11DeviceContext context = null!;
    private IDXGIOutputDuplication source = null!;
    private readonly DesktopReadback readback = new();
    private bool cursor = true;
    internal bool ProtectedContent { get; private set; }

    public static DesktopDuplication Open(Rectangle area, nint handle = 0)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
        using (adapter)
        {
            for (uint j = 0; adapter.EnumOutputs(j, out var output).Success; j++)
            using (output)
            {
                var desc = output.Description;
                var bounds = desc.DesktopCoordinates;
                if (!desc.AttachedToDesktop || (handle != 0 && desc.Monitor != handle) ||
                    bounds.Left != area.Left || bounds.Top != area.Top ||
                    bounds.Right != area.Right || bounds.Bottom != area.Bottom ||
                    desc.Rotation != ModeRotation.Identity) continue;
                using var monitor = output.QueryInterface<IDXGIOutput1>();
                var result = new DesktopDuplication();
                try
                {
                    D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                        [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0],
                        out result.device, out result.context).CheckError();
                    result.source = monitor.DuplicateOutput(result.device);
                    return result;
                }
                catch { result.Dispose(); throw; }
            }
        }
        throw new NotSupportedException();
    }

    public byte[] Read(Rectangle area, bool direct, bool highBandwidth = false,
        VideoQuality preference = VideoQuality.Auto, VideoMotion? motion = null)
    {
        var result = source.AcquireNextFrame(readback.HasFrame ? 0u : 100u, out var info, out var resource);
        if (result == Vortice.DXGI.ResultCode.WaitTimeout && readback.HasFrame) return [];
        result.CheckError();
        try
        {
            using (resource)
            using (var texture = resource.QueryInterface<ID3D11Texture2D>())
            {
                readback.Copy(device, context, texture, area);
                ProtectedContent = info.ProtectedContentMaskedOut;
                if (info.LastMouseUpdateTime != 0) cursor = info.PointerPosition.Visible;
            }
        }
        finally { source.ReleaseFrame(); }
        return readback.WithPixels(context, area, bitmap =>
        {
            if (!ProtectedContent) motion?.Observe(bitmap, Environment.TickCount64);
            return WindowsSurface.Encode(bitmap, direct, cursor, highBandwidth: highBandwidth, preference: preference);
        });
    }

    public void Dispose()
    {
        readback.Dispose();
        source?.Dispose();
        context?.Dispose();
        device?.Dispose();
    }
}

internal sealed class DesktopReadback : IDisposable
{
    private ID3D11Texture2D? staging;
    internal bool HasFrame => staging != null;

    internal void Copy(ID3D11Device device, ID3D11DeviceContext context, ID3D11Texture2D texture, Rectangle area)
    {
        var desc = texture.Description;
        if (desc.Width != area.Width || desc.Height != area.Height || desc.Format != Format.B8G8R8A8_UNorm)
            throw new NotSupportedException();
        if (staging == null)
        {
            desc.BindFlags = BindFlags.None;
            desc.Usage = ResourceUsage.Staging;
            desc.CPUAccessFlags = CpuAccessFlags.Read;
            desc.MiscFlags = ResourceOptionFlags.None;
            staging = device.CreateTexture2D(desc);
        }
        else if (staging.Description.Width != desc.Width || staging.Description.Height != desc.Height)
            throw new InvalidOperationException("Display changed");
        context.CopyResource(staging, texture);
    }

    internal byte[] WithPixels(ID3D11DeviceContext context, Rectangle area, Func<Bitmap, byte[]> encode)
    {
        if (staging == null) throw new InvalidOperationException();
        var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            using var pixels = new Bitmap(area.Width, area.Height, checked((int)mapped.RowPitch),
                PixelFormat.Format32bppRgb, mapped.DataPointer);
            return encode(pixels);
        }
        finally { context.Unmap(staging, 0); }
    }

    public void Dispose() => staging?.Dispose();
}
