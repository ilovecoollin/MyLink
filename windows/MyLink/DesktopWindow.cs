using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MyLink;

internal sealed class DesktopWindow : Window
{
    private readonly TextBlock status = new() { Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
    private readonly Image screen = new() { Stretch = Stretch.Uniform, Focusable = true, ClipToBounds = true };
    private readonly DispatcherTimer moves = new() { Interval = TimeSpan.FromMilliseconds(45) };
    private DesktopInput? move;
    internal bool HasFrame => screen.Source != null;
    internal event Action<DesktopInput>? Control;
    internal Button Disconnect { get; }

    internal DesktopWindow(string name, bool viewer)
    {
        Title = viewer ? name + "  ·  MyLink 遠端桌面" : "MyLink  ·  正在分享主螢幕";
        Background = new SolidColorBrush(Color.FromRgb(17, 32, 58));
        FontFamily = new FontFamily("Microsoft JhengHei UI");
        Disconnect = new Button
        {
            Content = viewer ? "中斷連線" : "停止控制",
            Padding = new Thickness(14, 6, 14, 6), Background = Brushes.Firebrick,
            Foreground = Brushes.White, BorderThickness = new Thickness(0), FontWeight = FontWeights.Bold
        };
        Disconnect.Click += (_, _) => Close();
        var bar = new DockPanel { Margin = new Thickness(14, 8, 12, 8) };
        DockPanel.SetDock(Disconnect, Dock.Right);
        bar.Children.Add(Disconnect);
        status.Text = viewer ? "正在連接  " + name + "…" : "MyLink  ·  正在控制本機    " + name;
        status.TextTrimming = TextTrimming.CharacterEllipsis;
        status.ToolTip = name;
        status.FontSize = 14;
        status.Margin = new Thickness(0, 0, 16, 0);
        bar.Children.Add(status);
        if (!viewer)
        {
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            WindowStyle = WindowStyle.None;
            ShowActivated = false;
            Width = Math.Min(540, SystemParameters.WorkArea.Width);
            SizeToContent = SizeToContent.Height;
            Left = SystemParameters.WorkArea.Left + (SystemParameters.WorkArea.Width - Width) / 2;
            Top = SystemParameters.WorkArea.Top;
            var position = new Button
            {
                Content = "移到下方", Padding = new Thickness(9, 6, 9, 6),
                Background = Brushes.Transparent, Foreground = Brushes.White,
                BorderThickness = new Thickness(0), Margin = new Thickness(0, 0, 8, 0)
            };
            DockPanel.SetDock(position, Dock.Right);
            bar.Children.Insert(1, position);
            bool bottom = false;
            position.Click += (_, _) =>
            {
                bottom = !bottom;
                Top = bottom ? SystemParameters.WorkArea.Bottom - ActualHeight : SystemParameters.WorkArea.Top;
                position.Content = bottom ? "移到上方" : "移到下方";
            };
            Content = bar;
            return;
        }
        Width = Math.Min(1180, SystemParameters.WorkArea.Width * .92);
        Height = Math.Min(800, SystemParameters.WorkArea.Height * .92);
        MinWidth = 420;
        MinHeight = 280;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(screen);
        Content = root;
        screen.HorizontalAlignment = HorizontalAlignment.Center;
        screen.VerticalAlignment = VerticalAlignment.Center;
        screen.MouseDown += (_, e) =>
        {
            if (!HasFrame || ButtonId(e.ChangedButton) is not short id) return;
            screen.Focus();
            screen.CaptureMouse();
            Pointer(e, DesktopAction.Down, id);
        };
        screen.MouseUp += (_, e) =>
        {
            if (ButtonId(e.ChangedButton) is not short id) return;
            Pointer(e, DesktopAction.Up, id);
            if (e.LeftButton == MouseButtonState.Released && e.RightButton == MouseButtonState.Released &&
                e.MiddleButton == MouseButtonState.Released) screen.ReleaseMouseCapture();
        };
        screen.MouseWheel += (_, e) => Pointer(e, DesktopAction.Wheel, (short)Math.Clamp(e.Delta, -1200, 1200));
        screen.MouseMove += (_, e) => Pointer(e, DesktopAction.Move, 0);
        moves.Tick += (_, _) => { if (move is { } point) { move = null; Control?.Invoke(point); } };
        moves.Start();
        screen.LostMouseCapture += (_, _) =>
        {
            if (Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed ||
                Mouse.MiddleButton == MouseButtonState.Pressed) Release();
        };
        screen.PreviewKeyDown += KeyboardEvent;
        screen.PreviewKeyUp += KeyboardEvent;
        screen.LostKeyboardFocus += (_, _) => Release();
        Deactivated += (_, _) => Release();
        Closed += (_, _) => { moves.Stop(); screen.Source = null; };
    }

    private static short? ButtonId(MouseButton button) => button switch
    {
        MouseButton.Left => 0, MouseButton.Right => 1, MouseButton.Middle => 2, _ => null
    };

    private void Release()
    {
        move = null;
        if (screen.IsMouseCaptured) screen.ReleaseMouseCapture();
        if (HasFrame) Control?.Invoke(new(DesktopAction.Release));
    }

    private void KeyboardEvent(object sender, KeyEventArgs e)
    {
        if (!HasFrame) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var input = new DesktopInput(e.RoutedEvent == PreviewKeyDownEvent ? DesktopAction.KeyDown : DesktopAction.KeyUp,
            Value: (short)KeyInterop.VirtualKeyFromKey(key));
        if (!input.Valid) return;
        e.Handled = true;
        Control?.Invoke(input);
    }

    private void Pointer(MouseEventArgs e, DesktopAction action, short value)
    {
        if (!HasFrame || screen.ActualWidth <= 0 || screen.ActualHeight <= 0) return;
        var p = e.GetPosition(screen);
        static ushort Map(double pos, double size) => (ushort)(Math.Clamp(pos / Math.Max(1, size - 1), 0, 1) * ushort.MaxValue);
        var input = new DesktopInput(action, Map(p.X, screen.ActualWidth), Map(p.Y, screen.ActualHeight), value);
        e.Handled = true;
        move = action == DesktopAction.Move ? input : null;
        if (move == null) Control?.Invoke(input);
    }

    internal static BitmapSource Decode(byte[] jpeg)
    {
        using var stream = new MemoryStream(jpeg, writable: false);
        var image = new JpegBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
        if (image.PixelWidth is <= 0 or > 1440 || image.PixelHeight is <= 0 or > 900) throw new InvalidDataException();
        var result = new WriteableBitmap(image);
        result.Freeze();
        return result;
    }

    internal void Display(BitmapSource frame, string name)
    {
        bool first = !HasFrame;
        screen.Source = frame;
        status.Text = name + "    ·    主螢幕    ·    " + (screen.IsKeyboardFocused ? "可操作鍵盤與滑鼠" : "點一下畫面即可操作");
        if (first && IsActive) screen.Focus();
    }
}
