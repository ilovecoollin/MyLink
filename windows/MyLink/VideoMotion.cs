using System.Drawing;
using System.Drawing.Imaging;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace MyLink;

// For players without Windows playback status, look for sustained changes over
// a region of the shared frame. Static redraws, a blinking caret and a single
// window change must not keep a session alive. Only retain sparse luminance.
internal sealed class VideoMotion : IDisposable
{
    private const int Columns = 64, Rows = 24;
    private readonly byte[] luma = new byte[Columns * Rows];
    private long? previous;
    private bool changed;
    private int activity;
    private ID3D11Texture2D? strips;
    private bool disabled;

    internal bool TakeActivity() => Interlocked.Exchange(ref activity, 0) != 0;
    private bool Due(long now) => !disabled && (previous == null || now - previous >= 950);
    private static int Center(int index, int extent, int count) => (2 * index + 1) * extent / (2 * count);

    internal void Observe(Bitmap image, long now)
    {
        if (!Due(now)) return;
        int differences = 0;
        for (int row = 0; row < Rows; row++)
        {
            int y = Center(row, image.Height, Rows);
            for (int col = 0; col < Columns; col++)
            {
                var pixel = image.GetPixel(Center(col, image.Width, Columns), y);
                byte value = (byte)((pixel.R + 2 * pixel.G + pixel.B) / 4);
                int i = row * Columns + col;
                if (Math.Abs(luma[i] - value) >= 14) differences++;
                luma[i] = value;
            }
        }
        bool moving = previous != null && now - previous <= 2800 && differences >= 12;
        if (moving && changed) Interlocked.Exchange(ref activity, 1);
        changed = moving;
        previous = now;
    }

    // Keep the hardware encoder on its zero-copy path. At 4K this samples
    // 24 scanlines once per second, instead of reading back 2160 every frame.
    internal void Observe(ID3D11Device device, ID3D11DeviceContext context, ID3D11Texture2D frame, long now)
    {
        if (!Due(now)) return;
        try
        {
            var desc = frame.Description;
            if (desc.Format != Format.B8G8R8A8_UNorm) return;
            int height = (int)desc.Height, width = (int)desc.Width;
            if (strips == null)
            {
                desc.Height = Rows;
                desc.Usage = ResourceUsage.Staging;
                desc.BindFlags = BindFlags.None;
                desc.CPUAccessFlags = CpuAccessFlags.Read;
                desc.MiscFlags = ResourceOptionFlags.None;
                strips = device.CreateTexture2D(desc);
            }
            for (int row = 0; row < Rows; row++)
            {
                int y = Center(row, height, Rows);
                context.CopySubresourceRegion(strips, 0, 0, (uint)row, 0, frame, 0, new Box(0, y, 0, width, y + 1, 1));
            }
            var mapped = context.Map(strips, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                using var image = new Bitmap(width, Rows, (int)mapped.RowPitch, PixelFormat.Format32bppRgb, mapped.DataPointer);
                Observe(image, now);
            }
            finally { context.Unmap(strips, 0); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An optional playback probe must never interrupt screen sharing.
            disabled = true;
        }
    }

    public void Dispose()
    {
        strips?.Dispose();
        strips = null;
        previous = null;
        disabled = changed = false;
        Array.Clear(luma);
        TakeActivity();
    }
}
