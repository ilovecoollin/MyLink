using MyLink;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Pixel = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

internal static partial class Program
{
    private static async Task ClickHostMinimize(MainWindow host, DesktopWindow viewer, FakeSurface fake,
        bool ambiguousRelease = false)
    {
        // Separate the offscreen host from the other test windows so Windows
        // performs the real window lookup and non-client hit test.
        host.Left = host.Top = -6000;
        host.UpdateLayout();
        // Wait for the offscreen move to reach the compositor before hit testing.
        await host.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        var hwnd = new WindowInteropHelper(host).Handle;
        Expect(GetWindowRect(hwnd, out var box), "Missing host window");
        var bounds = Rectangle.FromLTRB(box.Left, box.Top, box.Right, box.Bottom);
        var screen = new DesktopOutput(1, bounds, bounds);
        var top = host.PointToScreen(new Point(0, 0));
        int y = (int)(top.Y - 14 * VisualTreeHelper.GetDpi(host).DpiScaleY);
        // Repeated synchronous WM_NCHITTEST over every caption pixel can
        // starve the same dispatcher that is decoding both test endpoints.
        // Sample each position just once and use a real hit near each centre.
        var buttons = new List<(int X, int Hit)>();
        for (int x = bounds.Right - 1; x >= bounds.Left; x -= 4)
        {
            if (CaptionButton.At(new Pixel(x, y)) is { } button && button.Window == host)
                buttons.Add((x, button.Hit));
            else if (buttons.Any(p => p.Hit == 8) && buttons.Any(p => p.Hit == 9) &&
                buttons.Any(p => p.Hit == 20)) break;
        }
        DesktopInput Press(int hit)
        {
            var points = buttons.Where(p => p.Hit == hit).Select(p => p.X).ToArray();
            Expect(points.Length > 0, $"Missing native caption button {hit}, bounds={bounds}, top={top}, y={y}, capture={Mouse.Captured?.GetType().Name}");
            return new DesktopInput(DesktopAction.Down,
                (ushort)Math.Round((points[points.Length / 2] - bounds.Left) * 65535d / (bounds.Width - 1)),
                (ushort)Math.Round((y - bounds.Top) * 65535d / (bounds.Height - 1)));
        }
        var minimize = Press(8);
        var maximize = Press(9);
        var close = Press(20);
        var up = minimize with { Action = DesktopAction.Up };
        int moves = 0;
        uint Record(uint count, ref WindowsSurface.Input first, int size)
        {
            Expect(count == 1 && first.Mouse.Flags == 0xc001, "Native button press would block the dispatcher");
            ++moves;
            return count;
        }
        using var surface = new WindowsSurface(Record, () => screen, screen);
        Expect(surface.Apply(close) && surface.Apply(up), "Drag-off failed");
        Expect(surface.Apply(maximize) && surface.Apply(DesktopInput.Reset) && surface.Apply(up), "Reset failed");
        Expect(surface.Apply(minimize), "Minimize press failed");
        await Task.Delay(80);
        Expect(host.IsVisible && !host.InTray && host.WindowState == WindowState.Normal, "Cancelled press took effect");
        surface.Release();

        // Keep real desktop input untouched. Route the viewer's encrypted left
        // button events to the native minimize button on our synthetic display.
        var image = FindVisual<Image>(viewer, i => i.Source != null) ??
            throw new InvalidOperationException($"No frame before minimize. Viewer open={viewer.IsVisible}, " +
                $"host sharing={host.HostControlsAvailable}, direct={viewer.Direct}, host status={host.Message.Text}");
        // Exercise a transient HTCAPTION on release at the same pixel. The native
        // title-bar button rectangles still identify the actual minimize target.
        var source = HwndSource.FromHwnd(hwnd)!;
        bool simulated = false;
        nint CaptionOnRelease(nint window, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message != 0x84) return 0;
            simulated = handled = true;
            return 2;
        }
        int sent = 0, received = 0;
        void CountInput(DesktopInput message)
        {
            if (message.Action is DesktopAction.Down or DesktopAction.Up) sent++;
        }
        viewer.Control += CountInput;
        fake.DashboardButton = input =>
        {
            received++;
            bool inject = ambiguousRelease && input.Action == DesktopAction.Up;
            if (inject) source.AddHook(CaptionOnRelease);
            try { return surface.Apply(minimize with { Action = input.Action }); }
            finally { if (inject) source.RemoveHook(CaptionOnRelease); }
        };
        try
        {
            foreach (var routed in new[] { UIElement.MouseDownEvent, UIElement.MouseUpEvent })
                image.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = routed });
            try { await Until(() => host.InTray && !host.IsVisible, "Minimize command failed"); }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"Minimize failed after {moves} moves, state {host.WindowState}, " +
                    $"in tray {host.InTray}, visible {host.IsVisible}, sharing {host.HostControlsAvailable}, " +
                    $"last input {viewer.LastInput}, sent={sent}, received={received}, direct={viewer.Direct}, " +
                    $"view only={viewer.ViewOnly}, image={image.ActualWidth}x{image.ActualHeight}", ex);
            }
            Expect(moves == 6, "Unexpected number of caption input events");
            Expect(!ambiguousRelease || simulated, "Did not exercise ambiguous title-bar hit");
        }
        finally { fake.DashboardButton = null; viewer.Control -= CountInput; }
    }
}
