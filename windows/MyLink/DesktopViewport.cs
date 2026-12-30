using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MyLink;

internal enum DesktopScale { Automatic, Native, Fit }

// The source is measured in decoded pixels. WPF Image.Width and the pointer
// position are in DIPs, which may change when the viewer crosses monitors.
internal sealed class DesktopViewport : Canvas
{
    internal Image Screen { get; } = new() { Stretch = Stretch.Fill, Focusable = true,
        SnapsToDevicePixels = true, ClipToBounds = true };
    internal event Action<string>? ScaleChanged;
    internal DesktopScale Scale { get; private set; } = DesktopScale.Fit;
    private int width, height;

    internal DesktopViewport()
    {
        ClipToBounds = true;
        Children.Add(Screen);
        SizeChanged += (_, _) => ResizeImage(VisualTreeHelper.GetDpi(this));
    }

    internal void SelectScale(DesktopScale value)
    {
        Scale = value;
        ResizeImage(VisualTreeHelper.GetDpi(this));
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ResizeImage(newDpi);
    }

    internal void Display(ImageSource frame)
    {
        Screen.Source = frame;
        // A shared D3DImage can be rebound to a different size in place.
        var (w, h) = frame switch
        {
            BitmapSource bitmap => (bitmap.PixelWidth, bitmap.PixelHeight),
            D3DImage shared => (shared.PixelWidth, shared.PixelHeight),
            _ => ((int)frame.Width, (int)frame.Height)
        };
        if (w == width && h == height) return;
        width = w;
        height = h;
        ResizeImage(VisualTreeHelper.GetDpi(this));
    }

    internal static Int32Rect Bounds(int w, int h, Size available, DpiScale dpi, DesktopScale scale)
    {
        int x = (int)Math.Round(available.Width * dpi.DpiScaleX);
        int y = (int)Math.Round(available.Height * dpi.DpiScaleY);
        if (x <= 0 || y <= 0 || w <= 0 || h <= 0) return Int32Rect.Empty;
        double fit = Math.Min((double)x / w, (double)y / h);
        // Always keep the entire desktop accessible, even on a smaller screen.
        double factor = scale switch
        {
            DesktopScale.Automatic when fit >= 1 => Math.Floor(fit),
            DesktopScale.Native => Math.Min(1, fit),
            _ => fit
        };
        int targetW = Math.Max(1, (int)Math.Round(w * factor));
        int targetH = Math.Max(1, (int)Math.Round(h * factor));
        return new Int32Rect((x - targetW) / 2, (y - targetH) / 2, targetW, targetH);
    }

    private void ResizeImage(DpiScale dpi)
    {
        var rect = Bounds(width, height, RenderSize, dpi, Scale);
        if (rect.IsEmpty) return;
        SetLeft(Screen, rect.X / dpi.DpiScaleX);
        SetTop(Screen, rect.Y / dpi.DpiScaleY);
        Screen.Width = rect.Width / dpi.DpiScaleX;
        Screen.Height = rect.Height / dpi.DpiScaleY;
        bool integer = rect.Width % width == 0 && rect.Height % height == 0 &&
            rect.Width / width == rect.Height / height;
        RenderOptions.SetBitmapScalingMode(Screen, integer ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.Linear);
        var label = rect.Width == width && rect.Height == height ? "1:1" :
            integer ? $"{rect.Width / width} 倍整數放大" : $"{100.0 * rect.Width / width:0.#}%";
        ScaleChanged?.Invoke($"接收 {width} × {height}\n顯示 {rect.Width} × {rect.Height} · {label}");
    }

    internal (ushort X, ushort Y) Map(Point point)
    {
        var dpi = VisualTreeHelper.GetDpi(Screen);
        return (Map(point.X, Screen.ActualWidth, dpi.DpiScaleX, width),
            Map(point.Y, Screen.ActualHeight, dpi.DpiScaleY, height));
    }

    internal static ushort Map(double position, double size, double dpi, int pixels)
    {
        // Sample pixel centres. At 2× both halves of a displayed pixel must
        // land on the same remote pixel, including at the outermost edges.
        double length = Math.Max(1, Math.Round(size * dpi));
        double px = Math.Floor(position * dpi + 1e-6);
        // When shrinking, keep the first and last desktop pixels reachable.
        double normalized = length <= pixels ? px / Math.Max(1, length - 1) :
            ((px + .5) * pixels / length - .5) / Math.Max(1, pixels - 1);
        return (ushort)Math.Round(Math.Clamp(normalized, 0, 1) * ushort.MaxValue);
    }
}
