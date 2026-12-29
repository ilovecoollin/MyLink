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
    private bool bottom;
    internal void HostDisplay(bool active, string name)
    {
        status.Text = (active ? "MyLink  ·  虛擬顯示器控制中    " : "MyLink  ·  正在控制本機    ") + name;
        // Keep the stop button reachable after unplugging a high-DPI monitor.
        var area = SystemParameters.WorkArea;
        Width = Math.Min(540, area.Width);
        Left = area.Left + (area.Width - Width) / 2;
        Top = bottom ? area.Bottom - ActualHeight : area.Top;
    }
    private readonly TextBlock status = new() { Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock inputState = new()
    {
        Text = "點選遠端畫面後操作", Foreground = Brushes.LightSteelBlue, VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 12, 0), TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly TextBlock routeState = new()
    {
        Foreground = Brushes.LightSteelBlue, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 12, 0)
    };
    internal Button ResetInput { get; } = new()
    {
        Content = "重設鍵鼠", IsEnabled = false, Focusable = false,
        Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromRgb(42, 83, 130)),
        BorderThickness = new Thickness(0), Padding = new Thickness(10, 3, 10, 3),
        ToolTip = "釋放本次控制按住的按鍵和滑鼠鍵，並將焦點移回遠端畫面。"
    };
    internal InputStatus? LastInput { get; private set; }
    internal RouteStatus? Route { get; private set; }
    internal Button Shortcuts { get; } = new()
    {
        Content = "傳送組合鍵", Visibility = Visibility.Collapsed, Focusable = false,
        Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromRgb(42, 83, 130)),
        BorderThickness = new Thickness(0), Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 8, 0),
        ToolTip = "將本機 Windows 優先處理的組合鍵送到被控端。Ctrl + Alt + Del 除外。"
    };
    private readonly HashSet<short> held = [];
    internal void EnableShortcuts() => Shortcuts.Visibility = Visibility.Visible;
    private long waitingSince, lastReply, checkingSince;

    internal void ReportRoute(RouteStatus result)
    {
        Route = result;
        if (result == RouteStatus.Checking) checkingSince = Environment.TickCount64;
        routeState.Text = result switch
        {
            RouteStatus.NoLocal => "本機沒有可用的私有 IPv4 位址",
            RouteStatus.NoRemote => "對方沒有可用的私有 IPv4 位址",
            RouteStatus.DifferentNetwork => "沒有可用的私有 IPv4 路徑，請確認兩端已更新",
            RouteStatus.InvalidPort => "區網連接埠不在允許範圍",
            RouteStatus.TimedOut => "區網連線逾時，將自動重試",
            RouteStatus.Denied => "系統拒絕區網連線",
            RouteStatus.Unreachable => "區網無法連到對方",
            RouteStatus.Lost => "直連中斷，已切回雲端",
            RouteStatus.Connected => "已建立加密直連",
            RouteStatus.Checking => "正在確認區網路徑",
            _ => "區網協商未完成"
        };
        routeState.ToolTip = routeState.Text;
    }

    internal void ReportInput(InputStatus result)
    {
        LastInput = result;
        waitingSince = 0;
        lastReply = Environment.TickCount64;
        inputState.Foreground = result == InputStatus.Failed ? Brushes.Gold : Brushes.LightSteelBlue;
        inputState.Text = result switch
        {
            InputStatus.Mouse => "被控端已接收滑鼠操作",
            InputStatus.Keyboard => "被控端已接收鍵盤操作",
            InputStatus.Reset => "已重設，請再點選遠端畫面",
            InputStatus.Failed => "被控端無法套用輸入，請確認螢幕已就緒並切回一般視窗",
            _ => "鍵鼠已就緒"
        };
        inputState.ToolTip = inputState.Text;
    }

    internal void ExpectInput(DesktopInput input)
    {
        if (LastInput == null || waitingSince != 0) return;
        if (input != DesktopInput.Reset && (Environment.TickCount64 - lastReply < 1200 ||
            input.Action is not (DesktopAction.Down or DesktopAction.Wheel or DesktopAction.KeyDown or DesktopAction.Text)))
            return;
        waitingSince = Environment.TickCount64;
    }

    internal void CheckInput(long now)
    {
        if (Route == RouteStatus.Checking && now - checkingSince >= 5000)
        {
            routeState.Text = "尚未收到直連結果，請確認兩端版本";
            routeState.ToolTip = routeState.Text;
        }
        if (waitingSince == 0 || now - waitingSince < 3000) return;
        waitingSince = 0;
        inputState.Foreground = Brushes.Gold;
        inputState.Text = "未收到鍵鼠回應，請重設鍵鼠或重新連線";
        inputState.ToolTip = inputState.Text;
    }
    private readonly TextBlock protectedVideo = new()
    {
        Text = "Windows 已遮蔽部分受保護的畫面。", Foreground = Brushes.Gold,
        Padding = new Thickness(14, 4, 10, 6), Visibility = Visibility.Collapsed
    };
    internal void ShowProtection(bool masked)
    {
        protectedVideo.Visibility = masked ? Visibility.Visible : Visibility.Collapsed;
        SourcePicker.IsEnabled = !masked && !changingSource;
        OpenPlayer.IsEnabled = !masked;
    }
    internal Button OpenPlayer { get; } = new()
    {
        Content = "相容播放", Visibility = Visibility.Collapsed, Foreground = Brushes.White,
        Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 0),
        Background = new SolidColorBrush(Color.FromRgb(42, 83, 163)), BorderThickness = new Thickness(0),
        ToolTip = "若 MPC-HC 仍全黑，請先暫停原播放器，再於被控端選擇 MP4。只分享畫面，不傳送原檔或聲音。"
    };
    internal VideoStatus Video { get; private set; }
    internal void ReportVideo(VideoStatus video)
    {
        Video = video;
        OpenPlayer.Visibility = Visibility.Visible;
    }

    internal LocalVideoWindow? Player { get; private set; }
    internal void ShowPlayer()
    {
        if (Player == null)
        {
            Player = new LocalVideoWindow { Icon = Icon };
            Player.Closed += (_, _) => Player = null;
            Player.Show();
        }
        else if (Player.WindowState == WindowState.Minimized) Player.WindowState = WindowState.Normal;
        Player.Activate();
    }
    internal ComboBox SourcePicker { get; } = new()
    {
        Visibility = Visibility.Collapsed, MinWidth = 120, FontSize = 13,
        Margin = new Thickness(0, 0, 10, 0), Padding = new Thickness(8, 5, 6, 5),
        VerticalContentAlignment = VerticalAlignment.Center,
        ToolTip = "使用 WGC 時會嘗試修復前景 MPC-HC 的全黑影片。"
    };
    private bool changingSource;
    internal CaptureMode? ActiveMode { get; private set; }
    internal event Action<CaptureMode>? SelectSource;

    internal void ReportSource(CaptureMode requested, CaptureMode actual)
    {
        changingSource = true;
        ActiveMode = actual;
        SourcePicker.SelectedIndex = (int)requested;
        SourcePicker.Visibility = Visibility.Visible;
        SourcePicker.IsEnabled = protectedVideo.Visibility != Visibility.Visible;
        changingSource = false;
        if (requested != actual)
        {
            status.Text = $"目前使用 {actual}（{requested} 無法使用）";
            status.ToolTip = $"被控端無法使用 {requested}，已改用 {actual}。";
        }
        else status.ToolTip = FrameTip;
    }
    private const string FrameTip = "FPS 只計算有變化的畫面。Mbps 是實際收到的影像資料量。畫面回應從要求畫面算到解碼完成，包含網路和擷取。";
    private readonly Image screen = new() { Stretch = Stretch.Uniform, Focusable = true, ClipToBounds = true };
    private readonly DispatcherTimer moves = new() { Interval = TimeSpan.FromMilliseconds(24) };
    private readonly TextBox ime = new()
    {
        FontSize = 15, Padding = new Thickness(10, 4, 10, 4), IsUndoEnabled = false,
        BorderThickness = new Thickness(0), Visibility = Visibility.Collapsed,
        ToolTip = "若需本機選字，先點遠端文件，再點此欄輸入。選字後自動送出。"
    };
    private bool composing, pointerInside;
    private long sampledAt = Environment.TickCount64;
    private int frames;
    private long receivedBytes, lastMove;
    private int response;
    private readonly string peer;
    internal bool Direct { get; private set; }
    internal bool Modern => ime.Visibility == Visibility.Visible;
    private DesktopInput? move;
    internal bool HasFrame => screen.Source != null;
    internal event Action<DesktopInput>? Control;
    internal Button Disconnect { get; }

    internal DesktopWindow(string name, bool viewer)
    {
        peer = name;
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
        if (viewer)
        {
            SourcePicker.ItemsSource = new[] { "擷取　WGC", "擷取　DXGI", "擷取　GDI" };
            SourcePicker.SelectionChanged += (_, _) =>
            {
                if (changingSource || !SourcePicker.IsEnabled || SourcePicker.SelectedIndex is < 0 or > 2) return;
                changingSource = true;
                SourcePicker.IsEnabled = false;
                SelectSource?.Invoke((CaptureMode)SourcePicker.SelectedIndex);
            };
            SourcePicker.DropDownClosed += (_, _) => { if (HasFrame && IsActive) FocusInput(); };
            DockPanel.SetDock(SourcePicker, Dock.Right);
            bar.Children.Add(SourcePicker);
            DockPanel.SetDock(OpenPlayer, Dock.Right);
            bar.Children.Add(OpenPlayer);
        }
        status.Text = viewer ? "正在連接  " + name + "…" : "MyLink  ·  正在控制本機    " + name;
        status.TextTrimming = TextTrimming.CharacterEllipsis;
        status.ToolTip = name;
        status.FontSize = 14;
        status.Margin = new Thickness(0, 0, 16, 0);
        bar.Children.Add(status);
        if (!viewer)
        {
            Closed += (_, _) => Player?.Close();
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
        var diagnostics = new DockPanel { Margin = new Thickness(14, 0, 12, 6) };
        DockPanel.SetDock(diagnostics, Dock.Top);
        DockPanel.SetDock(ResetInput, Dock.Right);
        diagnostics.Children.Add(ResetInput);
        DockPanel.SetDock(Shortcuts, Dock.Right);
        diagnostics.Children.Add(Shortcuts);
        diagnostics.Children.Add(inputState);
        diagnostics.Children.Add(routeState);
        root.Children.Add(diagnostics);
        var shortcuts = new RemoteShortcuts(SendShortcut);
        DockPanel.SetDock(shortcuts, Dock.Top);
        root.Children.Add(shortcuts);
        Shortcuts.Click += (_, _) =>
        {
            if (!HasFrame) return;
            shortcuts.Visibility = shortcuts.IsVisible ? Visibility.Collapsed : Visibility.Visible;
        };
        ResetInput.Click += (_, _) =>
        {
            if (!HasFrame) return;
            move = null;
            held.Clear();
            moves.Stop();
            composing = false;
            ime.Clear();
            if (screen.IsMouseCaptured) screen.ReleaseMouseCapture();
            if (IsActive) screen.Focus();
            Control?.Invoke(DesktopInput.Reset);
        };
        DockPanel.SetDock(protectedVideo, Dock.Top);
        root.Children.Add(protectedVideo);
        var typing = new Grid { Background = Brushes.White };
        DockPanel.SetDock(typing, Dock.Bottom);
        typing.Children.Add(ime);
        typing.Children.Add(new TextBlock
        {
            Text = "畫面內使用被控端輸入法　·　按 Shift 切換微軟注音中英模式　·　本機選字請點此欄",
            Margin = new Thickness(12, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brushes.SlateGray, IsHitTestVisible = false, TextTrimming = TextTrimming.CharacterEllipsis
        });
        typing.Visibility = Visibility.Collapsed;
        ime.IsVisibleChanged += (_, _) => { if (!ime.IsVisible) composing = false; };
        ime.TextChanged += (_, _) => typing.Children[1].Visibility =
            ime.Text.Length == 0 && !composing ? Visibility.Visible : Visibility.Hidden;
        InputMethod.SetIsInputMethodEnabled(ime, true);
        TextCompositionManager.AddPreviewTextInputStartHandler(ime, (_, _) =>
        {
            composing = true;
            typing.Children[1].Visibility = Visibility.Hidden;
        });
        ime.PreviewTextInput += (_, e) =>
        {
            composing = false;
            // Changing focus can cause TSF to finish a pending local composition.
            // Never deliver that text on top of the remote key stream.
            if (pointerInside) e.Handled = true;
            else if (HasFrame && !string.IsNullOrEmpty(e.Text))
            {
                e.Handled = true;
                foreach (var packet in DesktopInput.Commit(e.Text)) Control?.Invoke(packet);
            }
            // Let the Windows text store finish the composition before clearing pre-edit text.
            Dispatcher.InvokeAsync(() =>
            {
                if (composing) return;
                ime.Clear();
                typing.Children[1].Visibility = Visibility.Visible;
            });
        };
        DataObject.AddPastingHandler(ime, (_, e) => e.CancelCommand());
        ime.PreviewKeyDown += KeyboardEvent;
        ime.PreviewKeyUp += KeyboardEvent;
        ime.LostKeyboardFocus += (_, _) => { composing = false; ime.Clear(); Release(); };
        root.Children.Add(typing);
        root.Children.Add(screen);
        Content = root;
        screen.HorizontalAlignment = HorizontalAlignment.Center;
        screen.VerticalAlignment = VerticalAlignment.Center;
        // The remote image is a key target, never a local IME text store.
        // Only an explicit click in the separate text box opts into local composition.
        InputMethod.SetIsInputMethodEnabled(screen, false);
        screen.MouseEnter += (_, _) =>
        {
            pointerInside = true;
            if (HasFrame && IsActive && !SourcePicker.IsDropDownOpen) FocusInput();
        };
        screen.MouseLeave += (_, _) =>
        {
            pointerInside = false;
            if (!screen.IsMouseCaptured && screen.IsKeyboardFocused) Release();
        };
        Activated += (_, _) =>
        {
            pointerInside = screen.IsMouseOver;
            if (HasFrame && pointerInside && !SourcePicker.IsDropDownOpen) FocusInput();
        };
        screen.MouseDown += (_, e) =>
        {
            if (!HasFrame || ButtonId(e.ChangedButton) is not short id) return;
            pointerInside = true;
            FocusInput();
            screen.CaptureMouse();
            Pointer(e, DesktopAction.Down, id);
        };
        screen.MouseUp += (_, e) =>
        {
            if (ButtonId(e.ChangedButton) is not short id) return;
            Pointer(e, DesktopAction.Up, id);
            if (e.LeftButton == MouseButtonState.Released && e.RightButton == MouseButtonState.Released &&
                e.MiddleButton == MouseButtonState.Released)
            {
                screen.ReleaseMouseCapture();
                if (!pointerInside && held.Count > 0) Release();
            }
        };
        screen.MouseWheel += (_, e) => Pointer(e, DesktopAction.Wheel, (short)Math.Clamp(e.Delta, -1200, 1200));
        screen.MouseMove += (_, e) => Pointer(e, DesktopAction.Move, 0);
        moves.Tick += (_, _) =>
        {
            moves.Stop();
            if (move is { } point)
            {
                move = null;
                lastMove = Environment.TickCount64;
                Control?.Invoke(point);
            }
        };
        screen.LostMouseCapture += (_, _) =>
        {
            if (Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed ||
                Mouse.MiddleButton == MouseButtonState.Pressed) Release();
        };
        screen.PreviewKeyDown += KeyboardEvent;
        screen.PreviewKeyUp += KeyboardEvent;
        screen.LostKeyboardFocus += (_, _) => Release();
        Deactivated += (_, _) => { pointerInside = false; Release(); };
        Closed += (_, _) => { moves.Stop(); screen.Source = null; };
    }

    internal void EnableText()
    {
        ime.Visibility = ((Grid)ime.Parent).Visibility = Visibility.Visible;
    }

    private void FocusInput()
    {
        if (pointerInside) screen.Focus();
    }

    private static short? ButtonId(MouseButton button) => button switch
    {
        MouseButton.Left => 0, MouseButton.Right => 1, MouseButton.Middle => 2, _ => null
    };

    private void Release()
    {
        move = null;
        held.Clear();
        if (screen.IsMouseCaptured) screen.ReleaseMouseCapture();
        if (HasFrame) Control?.Invoke(new(DesktopAction.Release));
    }

    private void SendShortcut(short[] codes)
    {
        if (!HasFrame || Shortcuts.Visibility != Visibility.Visible || codes.Length == 0 ||
            DesktopInput.SecureAttention(codes, codes[^1])) return;
        // A toolbar command must never combine with a previous held key.
        Release();
        foreach (short code in codes) Control?.Invoke(new(DesktopAction.KeyDown, Value: code));
        for (int i = codes.Length - 1; i >= 0; --i)
            Control?.Invoke(new(DesktopAction.KeyUp, Value: codes[i]));
    }

    private void KeyboardEvent(object sender, KeyEventArgs e)
    {
        if (!HasFrame) return;
        if (sender == screen && !pointerInside) return;
        if (sender == ime && (pointerInside || composing || e.Key is Key.ImeProcessed or Key.DeadCharProcessed)) return;
        var key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.DeadCharProcessed => e.DeadCharProcessedKey,
            _ => e.Key
        };
        var input = new DesktopInput(e.RoutedEvent == PreviewKeyDownEvent ? DesktopAction.KeyDown : DesktopAction.KeyUp,
            Value: (short)KeyInterop.VirtualKeyFromKey(key));
        if (!input.Valid || (input.ExtendedKey && Shortcuts.Visibility != Visibility.Visible)) return;
        if (sender == screen)
        {
            e.Handled = true;
            if (input.Action == DesktopAction.KeyDown)
            {
                if (DesktopInput.SecureAttention(held, input.Value)) return;
                if (!held.Add(input.Value) && DesktopInput.Modifier(input.Value)) return;
            }
            else if (!held.Remove(input.Value)) return;
            Control?.Invoke(input);
            return;
        }
        // Local composition owns Shift taps. Do not also toggle the host IME.
        if (input.Value is 16 or 160 or 161) return;
        // Let the local text store commit printable text, including uppercase
        // English. Forward shortcuts and navigation separately.
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0
            && input.Value is 32 or >= 48 and <= 90 or >= 96 and <= 111 or >= 186 and <= 222 or 226)
            return;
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
        // Send the first movement immediately. Coalesce only subsequent mouse
        // samples in a burst, never button transitions, wheel events or keys.
        long now = Environment.TickCount64;
        long remaining = (Direct ? 6 : 24) - (now - lastMove);
        if (action == DesktopAction.Move && remaining > 0)
        {
            move = input;
            if (!moves.IsEnabled)
            {
                moves.Interval = TimeSpan.FromMilliseconds(remaining);
                moves.Start();
            }
            return;
        }
        moves.Stop();
        move = null;
        lastMove = now;
        Control?.Invoke(input);
    }

    internal static BitmapSource Decode(byte[] jpeg, bool direct = false)
    {
        using var stream = new MemoryStream(jpeg, writable: false);
        var image = new JpegBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
        if (image.PixelWidth <= 0 || image.PixelWidth > (direct ? 1920 : 1440) ||
            image.PixelHeight <= 0 || image.PixelHeight > (direct ? 1080 : 900)) throw new InvalidDataException();
        var result = new WriteableBitmap(image);
        result.Freeze();
        return result;
    }

    private string path = "";
    internal void SetPath(bool direct, DesktopLan.Route route = default, bool checking = false)
    {
        Direct = direct;
        path = !direct ? "雲端中繼" : route.Routed ? "跨子網直連" : "區網直連";
        ReportRoute(direct ? RouteStatus.Connected : RouteStatus.Checking);
        receivedBytes = lastMove = 0;
        sampledAt = Environment.TickCount64;
        frames = response = 0;
        status.Text = peer + "    ·    " + (checking ? "正在嘗試直連" : path);
        if (direct && route.Mbps > 0)
        {
            routeState.Text = $"已建立加密直連 · 網卡 {route.Mbps} Mbps";
            routeState.ToolTip = "兩端網卡較低的標稱速率，實際影像流量顯示在上方。";
        }
        status.ToolTip = FrameTip;
    }

    internal void Display(BitmapSource? frame, long elapsed, int bytes)
    {
        bool first = !HasFrame;
        if (frame != null)
        {
            screen.Source = frame;
            frames++;
            receivedBytes += bytes;
            if (first)
            {
                ResetInput.IsEnabled = true;
                if (IsActive) FocusInput();
            }
        }
        response = (int)(response == 0 ? elapsed : .8 * response + .2 * elapsed);
        var now = Environment.TickCount64;
        if (first) status.Text = peer + "    ·    " + path;
        if (now - sampledAt < 1000) return;
        var fps = frames * 1000.0 / (now - sampledAt);
        var capture = ActiveMode == null ? "" : $"  ·  實際 {ActiveMode}";
        capture += Video switch
        {
            VideoStatus.Restored => "  ·  MPC-HC 已補圖",
            VideoStatus.Black => "  ·  影片全黑，可試相容播放",
            _ => ""
        };
        double rate = receivedBytes * .008 / (now - sampledAt);
        status.Text = $"{path}{capture}  ·  {fps:0.#} FPS  ·  畫面回應 {response} ms  ·  {rate:0.#} Mbps  ·  {peer}";
        sampledAt = now;
        receivedBytes = 0;
        frames = 0;
    }
}
