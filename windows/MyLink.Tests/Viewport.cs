using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyLink;

internal static partial class Program
{
    private static void TestViewport()
    {
        var dpi = new DpiScale(2.25, 2.25);
        var window = new Size(3838 / 2.25, 1998 / 2.25);
        var full = new Size(3840 / 2.25, 2160 / 2.25);
        Int32Rect Place(int w, Size size, DesktopScale mode = DesktopScale.Automatic) =>
            DesktopViewport.Bounds(w, w * 9 / 16, size, dpi, mode);
        Expect(Place(1920, window) == new Int32Rect(959, 459, 1920, 1080), "Fractional desktop enlargement");
        Expect(Place(1920, window, DesktopScale.Fit) == new Int32Rect(143, 0, 3552, 1998), "Fit aspect");
        var example = new Size(3611 / 2.25, 2001 / 2.25);
        Expect(Place(2560, example, DesktopScale.Fit) == new Int32Rect(27, 0, 3557, 2001), "1440p fit");
        Expect(Place(1920, full, DesktopScale.Native) == new Int32Rect(960, 540, 1920, 1080), "Native enlarged");
        foreach (int w in new[] { 1280, 1920, 3840 })
            Expect(Place(w, full) == new Int32Rect(0, 0, 3840, 2160), "Full-screen integer scaling");
        foreach (var mode in Enum.GetValues<DesktopScale>())
            Expect(Place(3840, window, mode) == new Int32Rect(143, 0, 3552, 1998), "Cropped desktop");
        Expect(Place(1920, new Size()) == Int32Rect.Empty, "Hidden viewport");
        var host = new DesktopOutput(0, new(0, 0, 1920, 1080), new(0, 0, 1920, 1080));
        foreach (double scale in new[] { 1, 1.25, 1.5, 2, 2.25 })
        {
            for (int x = 0; x < 1920; x++)
            {
                ushort Map(int px, int size) => DesktopViewport.Map(px / scale, size / scale, scale, 1920);
                Expect(host.Pixel(Map(x, 1920), 0).X == x && host.Pixel(Map(2*x, 3840), 0).X == x &&
                    host.Pixel(Map(2*x+1, 3840), 0).X == x, "Pixel mapping mismatch");
            }
            Expect(DesktopViewport.Map(0, 640 / scale, scale, 3840) == 0 &&
                DesktopViewport.Map(639 / scale, 640 / scale, scale, 3840) == ushort.MaxValue, "Unreachable edge");
            CheckPixels(scale);
        }
        Console.WriteLine("PASS pixel matching, integer zoom, fit, input and letterboxing at 100–225% DPI");
    }

    private static void CheckPixels(double scale)
    {
        // Compare rendered pixels, including high-contrast strokes and small text,
        // against the decoded bitmap without reading the user's screen.
        const int w = 192, h = 108;
        var chart = new DrawingVisual();
        using (var dc = chart.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
            for (int i = 0; i < w; i += 2) dc.DrawRectangle(Brushes.Black, null, new Rect(i, 0, 1, 48));
            var text = new FormattedText("螢幕擷取畫面 0123456789", System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, new Typeface("Microsoft JhengHei UI"), 12, Brushes.MidnightBlue, 1);
            dc.DrawText(text, new Point(3, 60));
        }
        var source = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        source.Render(chart);
        var expected = new int[w*h];
        source.CopyPixels(expected, w*4, 0);
        if (scale == 2.25) CompareScaling(source, scale);
        var view = new DesktopViewport();
        VisualTreeHelper.SetRootDpi(view, new DpiScale(scale, scale));
        string info = "";
        view.ScaleChanged += s => info = s;
        view.Display(source);
        var initial = new Size(383 / scale, 199 / scale);
        view.Measure(initial);
        view.Arrange(new Rect(initial));
        view.UpdateLayout();
        Expect(view.Scale == DesktopScale.Fit && info.Contains("354 × 199"), "First frame not fitted");
        view.SelectScale(DesktopScale.Automatic);
        foreach (var (width, height, zoom) in new[] { (385, 217, 2), (383, 199, 1) })
        {
            var size = new Size(width / scale, height / scale);
            view.Measure(size);
            view.Arrange(new Rect(size));
            view.UpdateLayout();
            var rendered = new RenderTargetBitmap(width, height, 96*scale, 96*scale, PixelFormats.Pbgra32);
            rendered.Render(view);
            int left = (width - w*zoom) / 2, top = (height - h*zoom) / 2;
            var pixels = new int[width * height];
            rendered.CopyPixels(pixels, width*4, 0);
            int errors = 0;
            for (int y = 0; y < h*zoom; y++)
                for (int x = 0; x < w*zoom; x++)
                    if (pixels[(top+y)*width+left+x] != expected[y/zoom*w+x/zoom]) errors++;
            Expect(errors == 0, $"Text/stripe pixels changed: DPI={scale}, zoom={zoom}, differences={errors}, {info}");
            Expect(info.Contains($"{w*zoom} × {h*zoom}") &&
                VisualTreeHelper.HitTest(view, new Point((left+1)/scale, (top+1)/scale))?.VisualHit == view.Screen,
                $"Wrong image size or hit test at {scale}: {info}");
            if (left > 0) Expect(VisualTreeHelper.HitTest(view, new Point(1, 1))?.VisualHit != view.Screen, "Letterbox takes remote input");
        }
        view.SelectScale(DesktopScale.Fit);
        view.UpdateLayout();
        Expect(info.Contains("354 × 199") && RenderOptions.GetBitmapScalingMode(view.Screen) == BitmapScalingMode.Linear,
            "Fit did not refresh on static frame");
        view.SelectScale(DesktopScale.Native);
        view.UpdateLayout();
        Expect(info.Contains("1:1"), "Native size unavailable");
        var other = BitmapSource.Create(96, 54, 144, 144, PixelFormats.Pbgra32, null, expected, 96*4);
        view.Display(other);
        view.UpdateLayout();
        Expect(info.Contains("96 × 54") && Math.Abs(view.Screen.ActualWidth * scale - 96) < .01,
            "Frame switch used image metadata DPI");
    }

    private static void CompareScaling(BitmapSource source, double dpi)
    {
        // Same decoded stripes, same physical viewport. Sample the middle of the
        // stripe field so neither letterboxing nor the first/last column counts.
        var old = new Grid();
        old.Children.Add(new Image { Source = source, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        var current = new DesktopViewport();
        current.SelectScale(DesktopScale.Automatic);
        current.Display(source);
        foreach (var element in new FrameworkElement[] { old, current })
            VisualTreeHelper.SetRootDpi(element, new DpiScale(dpi, dpi));
        foreach (var (width, height) in new[] { (356, 200), (384, 216) })
        {
            int CountGray(FrameworkElement element)
            {
                var size = new Size(width / dpi, height / dpi);
                element.Measure(size);
                element.Arrange(new Rect(size));
                element.UpdateLayout();
                var bitmap = new RenderTargetBitmap(width, height, dpi*96, dpi*96, PixelFormats.Pbgra32);
                bitmap.Render(element);
                var row = new int[160];
                bitmap.CopyPixels(new Int32Rect((width-row.Length)/2, 70, row.Length, 1), row, row.Length*4, 0);
                Expect(row.All(p => (uint)p >> 24 == 255), "Blank chart");
                return row.Count(p => (p & 255) is > 0 and < 255);
            }
            int before = CountGray(old), after = CountGray(current);
            Console.WriteLine($"Black/white 1px stripes in {width}x{height}: gray samples v0.2.18={before}/160, auto={after}/160");
            Expect(after == 0, "Interpolation on integer-aligned stripes");
        }
    }
}
