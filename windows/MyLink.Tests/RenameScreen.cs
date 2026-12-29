using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using MyLink;
using Drawing = System.Drawing;

internal static partial class Program
{
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Drawing.Point point);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dest, int x, int y, int width,
        int height, IntPtr source, int left, int top, int operation);

    private static TextBlock? NameLabel(DependencyObject root)
    {
        if (root is TextBlock { ToolTip: not null } title) return title;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); ++i)
            if (NameLabel(VisualTreeHelper.GetChild(root, i)) is { } child) return child;
        return null;
    }

    private static TextBlock LabelAt(MainWindow view, int index) =>
        NameLabel(view.Rows.ItemContainerGenerator.ContainerFromIndex(index)) ??
            throw new InvalidOperationException("No device title");

    // Read only the test HWND's title or tooltip, without asking WPF to repaint it first.
    private static Drawing.Bitmap ReadPixels(FrameworkElement label)
    {
        var window = (HwndSource)PresentationSource.FromVisual(label);
        var origin = label.PointToScreen(new Point()) - window.RootVisual.PointToScreen(new Point());
        var dpi = VisualTreeHelper.GetDpi(label);
        var bitmap = new Drawing.Bitmap((int)Math.Round(label.ActualWidth * dpi.DpiScaleX),
            (int)Math.Round(label.ActualHeight * dpi.DpiScaleY));
        using var graphics = Drawing.Graphics.FromImage(bitmap);
        var handle = window.Handle;
        const int copy = 0x00CC0020, includeLayered = 0x40000000;
        if (label is ToolTip tip)
        {
            // A WPF popup is layered. Its private DC is blank, so sample the
            // composed rectangle only while it lies over this test window.
            var parent = (HwndSource)PresentationSource.FromVisual(tip.PlacementTarget);
            origin = (Vector)label.PointToScreen(new Point());
            var root = (FrameworkElement)parent.RootVisual;
            var bounds = new Rect(root.PointToScreen(new Point()),
                root.PointToScreen(new Point(root.ActualWidth, root.ActualHeight)));
            foreach (var x in new[] { 0, bitmap.Width - 1 })
                foreach (var y in new[] { 0, bitmap.Height - 1 })
                {
                    var point = new Drawing.Point((int)Math.Round(origin.X) + x, (int)Math.Round(origin.Y) + y);
                    var visible = WindowFromPoint(point);
                    Expect(bounds.Contains(point.X, point.Y) && (visible == handle || visible == parent.Handle),
                        "Test tooltip is obscured");
                }
            handle = IntPtr.Zero;
        }
        var source = GetDC(handle);
        Expect(source != IntPtr.Zero, "Missing test window");
        var dest = graphics.GetHdc();
        try
        {
            Expect(BitBlt(dest, 0, 0, bitmap.Width, bitmap.Height, source,
                (int)Math.Round(origin.X), (int)Math.Round(origin.Y),
                label is ToolTip ? copy | includeLayered : copy), "Cannot read test label");
        }
        finally { graphics.ReleaseHdc(dest); ReleaseDC(handle, source); }
        return bitmap;
    }

    private static int InkWidth(Drawing.Bitmap image)
    {
        for (int x = image.Width - 1; x >= 0; --x)
            for (int y = 0; y < image.Height; ++y)
                if (image.GetPixel(x, y).R < 100) return x + 1;
        return 0;
    }

    private static bool SameInk(Drawing.Bitmap image, Drawing.Bitmap reference)
    {
        if (image.Size != reference.Size) return false;
        int different = 0;
        for (int x = 0; x < image.Width; ++x)
            for (int y = 0; y < image.Height; ++y)
                if ((image.GetPixel(x, y).R < 128) != (reference.GetPixel(x, y).R < 128) && ++different > 8)
                    return false;
        return true;
    }

    // Explicit opt-in. Uses a fresh local test worker, never the installed user's profile.
    private static async Task RenameScreen(MainWindow view, MainWindow peer)
    {
        const string shorter = "school-7950", longer = shorter + "x3d";
        view.Title = "MyLink  ·  測試裝置名稱顯示";
        view.ShowActivated = false;
        view.ShowInTaskbar = false;
        view.Topmost = true;
        view.WindowStartupLocation = WindowStartupLocation.Manual;
        view.Left = view.Top = 12;
        view.Height = 650;
        ToolTip? tip = null;
        try
        {
            view.RenameBox.Text = shorter;
            await Click(view, view.SaveNameButton);
            peer.RenameBox.Text = longer;
            await Click(peer, peer.SaveNameButton);
            await Until(() => Card(view, 0) == shorter && Card(view, 1) == longer, "Missing references");
            view.Show();
            await Task.Delay(700);
            using var shortRef = ReadPixels(LabelAt(view, 0));
            using var longRef = ReadPixels(LabelAt(view, 1));
            longRef.Save("artifacts/screen-before.png", Drawing.Imaging.ImageFormat.Png);
            var small = InkWidth(shortRef);
            var large = InkWidth(longRef);
            Console.WriteLine($"DPI {VisualTreeHelper.GetDpi(view).PixelsPerInchX}, reference ink {small} / {large} px, tier {RenderCapability.Tier >> 16}");
            Expect(small > 30 && large > small + 12, "Missing screen reference");
            var title = LabelAt(view, 1);
            tip = (ToolTip)title.ToolTip;
            tip.PlacementTarget = title;
            tip.Placement = PlacementMode.Bottom;
            tip.IsOpen = true;
            await Until(() => tip.IsVisible && tip.ActualWidth > 0 && tip.Content as string == longer, "No initial tooltip");
            var longTipWidth = tip.ActualWidth;
            foreach (var (name, tray) in new[] {
                (shorter, false), (longer, false), (shorter, false), (longer, true), (shorter, false)
            })
            {
                await Task.Delay(350);
                if (tray)
                {
                    tip.IsOpen = false;
                    view.WindowState = WindowState.Minimized;
                    await Until(() => view.InTray && !view.IsVisible, "Expected hidden receiver");
                }
                peer.RenameBox.Text = name;
                var watch = Stopwatch.StartNew();
                var save = Click(peer, peer.SaveNameButton);
                await Until(() => Card(view, 1) == name, "No rename event");
                var received = watch.ElapsedMilliseconds;
                if (tray) view.RestoreWindow();
                await Until(() => title.IsVisible && title.Text == name && tip.Content as string == name, "Tooltip and label disagree");
                Expect(title == LabelAt(view, 1), "Name change replaced the hovered label");
                var reference = name == shorter ? shortRef : longRef;
                int width;
                while (true)
                {
                    using var actual = ReadPixels(title);
                    width = InkWidth(actual);
                    if (SameInk(actual, reference) && (!tip.IsOpen || (tip.ActualWidth < longTipWidth) == (name == shorter))) break;
                    Expect(watch.ElapsedMilliseconds < 3000, $"Stale pixels on test window, ink width {width}");
                    await Task.Delay(25);
                }
                Console.WriteLine($"Rename {name}, model {received} ms, pixels {watch.ElapsedMilliseconds} ms, ink {width} px, tooltip {tip.IsVisible}, tray {tray}");
                Expect(watch.ElapsedMilliseconds < 3000, "Late name on screen");
                await save;
                await Task.Delay(200);
                using var settled = ReadPixels(title);
                Expect(SameInk(settled, reference), "Old name reappeared");
                if (name == shorter && tip.IsVisible)
                {
                    settled.Save("artifacts/screen-after.png", Drawing.Imaging.ImageFormat.Png);
                    using var popup = ReadPixels(tip);
                    popup.Save("artifacts/screen-tooltip.png", Drawing.Imaging.ImageFormat.Png);
                }
            }
        }
        finally
        {
            if (tip != null) tip.IsOpen = false;
            view.Hide();
        }
    }
}
