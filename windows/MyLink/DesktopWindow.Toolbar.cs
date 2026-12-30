using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace MyLink;

internal sealed partial class DesktopWindow
{
    private static readonly Brush Blue = new SolidColorBrush(Color.FromRgb(35, 91, 216));
    private static readonly Brush Navy = new SolidColorBrush(Color.FromRgb(21, 42, 75));
    private readonly DispatcherTimer hide = new() { Interval = TimeSpan.FromMilliseconds(1250) };
    private readonly StackPanel toolbar = new() { VerticalAlignment = VerticalAlignment.Top,
        HorizontalAlignment = HorizontalAlignment.Center, Background = Brushes.Transparent };
    private readonly TextBlock summary = new() { Text = "正在連線", FontWeight = FontWeights.SemiBold,
        Foreground = Navy, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Border tools = new() { Background = Brushes.White, Padding = new Thickness(5),
        CornerRadius = new CornerRadius(0, 0, 10, 10), HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Border drawer = new() { Background = Navy, Padding = new Thickness(12, 9, 12, 9),
        CornerRadius = new CornerRadius(9), Margin = new Thickness(0, 3, 0, 0), Visibility = Visibility.Collapsed };
    private bool pinned, fullscreen, bottom;
    private double offset;
    internal bool ToolsVisible => tools.Visibility == Visibility.Visible;
    internal bool Pinned => pinned;

    private static Button IconButton(string tip, string data, Brush? color = null, Button? existing = null)
    {
        var b = existing ?? new Button();
        b.ToolTip = tip;
        AutomationProperties.SetName(b, tip);
        b.Width = b.Height = 32;
        b.Margin = new Thickness(2, 0, 2, 0);
        b.Background = color ?? Blue;
        b.Foreground = Brushes.White;
        b.BorderThickness = new Thickness(0);
        b.Focusable = false;
        b.Cursor = Cursors.Hand;
        b.Content = new Path { Stroke = Brushes.White, StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Width = 22, Height = 22,
            Data = Geometry.Parse(data), IsHitTestVisible = false };
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        b.Template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        b.MouseEnter += (_, _) => b.Opacity = .8;
        b.MouseLeave += (_, _) => b.Opacity = 1;
        return b;
    }

    internal Button Speaker { get; } = new() { IsEnabled = false };
    internal Button StopSound { get; } = new()
    {
        Content = "分享聲音中 · 停止", Visibility = Visibility.Collapsed, Background = Blue,
        Foreground = Brushes.White, BorderThickness = new Thickness(0), Cursor = Cursors.Hand,
        Padding = new Thickness(6, 0, 6, 0), Margin = new Thickness(0, 0, 4, 0)
    };
    private readonly TextBlock soundState = new() { Foreground = Brushes.LightSteelBlue,
        Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
    internal string SoundStatus => soundState.Text;
    internal bool Listening { get; private set; }

    internal void ShowSound(bool available, bool on, string state)
    {
        Listening = on;
        Speaker.IsEnabled = available;
        const string speaker = "M2 8 H6 L11 4 V18 L6 14 H2 Z ";
        ((Path)Speaker.Content).Data = Geometry.Parse(speaker + (on ?
            "M14 8 Q17 11 14 14 M17 5 Q23 11 17 17" : "M15 9 L20 14 M15 14 L20 9"));
        Speaker.Background = !available ? Brushes.SlateGray : on ? Brushes.SeaGreen : Navy;
        var label = on ? "關閉遠端聲音" : "開啟遠端聲音";
        Speaker.ToolTip = available ? label + "\n" + state : state;
        AutomationProperties.SetName(Speaker, label);
        soundState.Text = state;
    }

    internal void SharingSound(string? name)
    {
        StopSound.Visibility = name == null ? Visibility.Collapsed : Visibility.Visible;
        StopSound.ToolTip = name == null ? null : "正在分享 " + name + "。點選後，本次連線將禁止再分享聲音。";
        PlaceHost();
    }

    internal ComboBox ScalePicker { get; } = new();
    internal ComboBox CodecPicker { get; } = new();
    internal ComboBox QualityPicker { get; } = new();
    internal ComboBox ResolutionPicker { get; } = new() { IsEnabled = false };
    internal ComboBox FpsPicker { get; } = new();
    private readonly StackPanel videoSettings = new() { IsEnabled = false, Width = 270 };
    private readonly TextBlock videoHelp = new() { MaxWidth = 270, TextWrapping = TextWrapping.Wrap,
        Foreground = Brushes.LightSteelBlue, FontSize = 12, Margin = new Thickness(0, 7, 0, 1),
        Text = "編碼、畫質及幀率選項需要兩端都更新至 v0.2.16。" };
    private bool PickerOpen => ScalePicker.IsDropDownOpen || SourcePicker.IsDropDownOpen || CodecPicker.IsDropDownOpen ||
        QualityPicker.IsDropDownOpen || ResolutionPicker.IsDropDownOpen || FpsPicker.IsDropDownOpen;

    internal VideoSettings Selection => new((VideoCodec)CodecPicker.SelectedIndex,
        (VideoQuality)QualityPicker.SelectedIndex, (FrameTarget)FpsPicker.SelectedIndex,
        ResolutionPicker.IsEnabled ? (VideoResolution)(ResolutionPicker.SelectedIndex + 1) : VideoResolution.Legacy);

    internal void EnableResolution()
    {
        int previous = QualityPicker.SelectedIndex;
        QualityPicker.ItemsSource = new[] { "平衡", "優先流暢", "優先畫質", "極致畫質" };
        QualityPicker.SelectedIndex = previous;
        ResolutionPicker.IsEnabled = true;
        UpdateHelp();
    }

    internal void EnableVideoSettings()
    {
        videoSettings.IsEnabled = true;
        UpdateHelp();
    }

    private void UpdateHelp()
    {
        if (!videoSettings.IsEnabled) return;
        videoHelp.Text = Selection.Codec == VideoCodec.Jpeg ? "JPEG 相容模式，實際幀率受影像大小和網路限制。" :
            ActiveMode != null && ActiveMode != CaptureMode.WGC ? "請選擇 WGC 以使用硬體編碼。" :
            !ResolutionPicker.IsEnabled ? "雙方更新至 v0.2.18 後即可選擇解析度和極致畫質。" :
            "僅套用於本次連線。最高 4K，不放大原畫面。自動模式會依網路與解碼速度調整解析度。";
    }

    private DockPanel Picker(string title, ComboBox box, params string[] items)
    {
        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        row.Children.Add(new TextBlock { Text = title, Width = 76, VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brushes.White, FontSize = 13 });
        box.FontSize = 13;
        box.Padding = new Thickness(8, 5, 6, 5);
        box.VerticalContentAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(box, title);
        box.ItemsSource = items;
        box.SelectedIndex = 0;
        if (box != ScalePicker) box.SelectionChanged += (_, _) => UpdateHelp();
        box.DropDownClosed += (_, _) => { if (HasFrame && IsActive) FocusInput(); };
        row.Children.Add(box);
        return row;
    }

    private void BuildViewerBar(Grid root, Grid typing)
    {
        const string cross = "M5 5 L17 17 M17 5 L5 17";
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        tools.Child = row;
        tools.Effect = new DropShadowEffect { BlurRadius = 9, ShadowDepth = 2, Opacity = .24 };
        var grip = new Thumb { Width = 15, Cursor = Cursors.SizeWE, ToolTip = "左右拖曳工具列" };
        var dots = new FrameworkElementFactory(typeof(TextBlock));
        dots.SetValue(TextBlock.TextProperty, "⠿");
        dots.SetValue(TextBlock.ForegroundProperty, Brushes.SlateGray);
        dots.SetValue(TextBlock.FontSizeProperty, 15d);
        dots.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        grip.Template = new ControlTemplate(typeof(Thumb)) { VisualTree = dots };
        row.Children.Add(grip);
        var pin = IconButton("釘選工具列", "M6 3 H16 M8 3 V10 L5 14 H17 L14 10 V3 M11 14 V20");
        pin.Click += (_, _) =>
        {
            pinned = !pinned;
            pin.Background = pinned ? Navy : Blue;
            pin.ToolTip = pinned ? "取消釘選" : "釘選工具列";
            ShowTools();
        };
        row.Children.Add(pin);
        var quality = new Button { Content = summary, Background = Brushes.White, BorderThickness = new Thickness(0),
            Padding = new Thickness(7,0,7,0), Cursor = Cursors.Hand, ToolTip = "連線品質與鍵鼠狀態", Focusable = false };
        var details = new StackPanel();
        details.Children.Add(status);
        var dimensions = new TextBlock { Foreground = Brushes.White, Margin = new Thickness(0, 4, 0, 0) };
        details.Children.Add(dimensions);
        details.Children.Add(timings);
        routeState.Margin = new Thickness(0, 4, 0, 3);
        details.Children.Add(routeState);
        details.Children.Add(inputState);
        details.Children.Add(soundState);
        quality.Click += (_, _) => Toggle(details);
        row.Children.Add(quality);
        var display = IconButton("顯示與擷取", "M2 4 H20 V16 H2 Z M11 16 V19 M7 19 H15");
        var sources = new StackPanel { Orientation = Orientation.Horizontal };
        sources.Children.Add(SourcePicker);
        sources.Children.Add(OpenPlayer);
        var panel = new StackPanel();
        panel.Children.Add(sources);
        // Viewer scaling is independent of remote video negotiation, even with older hosts.
        panel.Children.Add(Picker("顯示比例", ScalePicker, "自動（整數放大）", "原始大小（不放大）", "適應視窗"));
        ScalePicker.ToolTip = "自動以 1:1 或整數倍顯示，適應視窗可填滿更多空間。視窗較小時都會等比縮小。";
        ScalePicker.SelectionChanged += (_, _) => viewport.SelectScale((DesktopScale)ScalePicker.SelectedIndex);
        var sizes = new TextBlock { Foreground = Brushes.White, FontSize = 12, Margin = new Thickness(0, 5, 0, 0) };
        viewport.ScaleChanged += text => sizes.Text = dimensions.Text = text;
        panel.Children.Add(sizes);
        videoSettings.Children.Add(Picker("編碼器", CodecPicker, "自動（優先 H.265）", "H.265 硬體加速", "H.264 硬體加速", "JPEG 相容模式"));
        videoSettings.Children.Add(Picker("解析度", ResolutionPicker, "自動調整", "原始解析度（最高 4K）", "4K · 3840 × 2160",
            "2K · 2560 × 1440", "Full HD · 1920 × 1080", "HD · 1280 × 720"));
        videoSettings.Children.Add(Picker("畫質", QualityPicker, "自動調整", "優先流暢", "優先畫質"));
        videoSettings.Children.Add(Picker("目標幀率", FpsPicker, "自動（最高 60 FPS）", "30 FPS", "45 FPS", "60 FPS"));
        panel.Children.Add(videoSettings);
        panel.Children.Add(videoHelp);
        var scroll = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
        root.SizeChanged += (_, _) => scroll.MaxHeight = Math.Max(80, root.ActualHeight - 86);
        display.Click += (_, _) => Toggle(scroll);
        row.Children.Add(display);
        var keyboard = IconButton("鍵盤與滑鼠", "M1 5 H21 V17 H1 Z M5 9 h.3 M9 9 h.3 M13 9 h.3 M17 9 h.3 M7 13 H15");
        var input = new StackPanel { Orientation = Orientation.Horizontal };
        var local = new Button { Content = "本機選字", Background = Blue, Foreground = Brushes.White,
            BorderThickness = new Thickness(0), Padding = new Thickness(12,6,12,6), Margin = new Thickness(0,0,8,0) };
        input.Children.Add(local);
        input.Children.Add(ResetInput);
        keyboard.Click += (_, _) => { local.IsEnabled = Modern; Toggle(input); };
        local.Click += (_, _) =>
        {
            CloseDrawer();
            typing.Visibility = Visibility.Visible;
            ime.Focus();
        };
        var close = IconButton("關閉本機選字", cross, Navy);
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Click += (_, _) => typing.Visibility = Visibility.Collapsed;
        typing.Children.Add(close);
        row.Children.Add(keyboard);
        row.Children.Add(IconButton("遠端聲音", "M0 0 L1 1", existing: Speaker));
        ToolTipService.SetShowOnDisabled(Speaker, true);
        ShowSound(false, false, "遠端聲音需兩端皆為 v0.2.14 以上");
        var full = IconButton("全螢幕", "M3 9 V3 H9 M13 3 H19 V9 M19 13 V19 H13 M9 19 H3 V13");
        var previous = WindowState.Normal;
        full.Click += (_, _) =>
        {
            if (!fullscreen) previous = WindowState;
            fullscreen = !fullscreen;
            WindowState = WindowState.Normal;
            WindowStyle = fullscreen ? WindowStyle.None : WindowStyle.SingleBorderWindow;
            ResizeMode = fullscreen ? ResizeMode.NoResize : ResizeMode.CanResize;
            WindowState = fullscreen ? WindowState.Maximized : previous;
            full.ToolTip = fullscreen ? "離開全螢幕" : "全螢幕";
            full.Background = fullscreen ? Navy : Blue;
        };
        row.Children.Add(full);
        row.Children.Add(IconButton("中斷連線", cross, Brushes.Firebrick, Disconnect));
        var tab = new Border { Width = 54, Height = 12, Background = Brushes.White,
            CornerRadius = new CornerRadius(0,0,6,6), Cursor = Cursors.Hand, ToolTip = "顯示工具列",
            Child = new Border { Background = Blue, Width = 26, Height = 3, CornerRadius = new CornerRadius(2) } };
        toolbar.Children.Add(tools);
        toolbar.Children.Add(drawer);
        toolbar.Children.Add(tab);
        toolbar.MouseEnter += (_, _) => { if (!screen.IsMouseCaptured) ShowTools(); };
        tab.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (pinned) { pinned = false; pin.Background = Blue; pin.ToolTip = "釘選工具列"; }
            HideTools();
        };
        tools.IsVisibleChanged += (_, _) => tab.ToolTip = ToolsVisible ? "收合工具列" : "顯示工具列";
        hide.Tick += (_, _) =>
        {
            if (!toolbar.IsMouseOver && !PickerOpen && !pinned && !grip.IsDragging)
                HideTools();
        };
        Closed += (_, _) => hide.Stop();
        void Position()
        {
            double limit = Math.Max(0, (root.ActualWidth - Math.Max(tools.ActualWidth, drawer.ActualWidth)) / 2 - 5);
            offset = Math.Clamp(offset, -limit, limit);
            toolbar.RenderTransform = new TranslateTransform(offset, 0);
        }
        grip.DragDelta += (_, e) => { offset += e.HorizontalChange; Position(); };
        toolbar.SizeChanged += (_, _) => Position();
        root.SizeChanged += (_, _) =>
        {
            summary.MaxWidth = Math.Clamp(root.ActualWidth - 281, 70, 180);
            drawer.MaxWidth = Math.Max(200, root.ActualWidth - 16);
            Position();
        };
        root.Children.Add(typing);
        protectedVideo.Background = Navy;
        protectedVideo.HorizontalAlignment = HorizontalAlignment.Left;
        protectedVideo.VerticalAlignment = VerticalAlignment.Bottom;
        root.Children.Add(protectedVideo);
        root.Children.Add(toolbar);
        void Toggle(FrameworkElement body)
        {
            if (drawer.Child == body) { CloseDrawer(); return; }
            drawer.Child = body;
            drawer.Visibility = Visibility.Visible;
        }
    }

    private void CloseDrawer()
    {
        drawer.Visibility = Visibility.Collapsed;
        drawer.Child = null;
    }

    private void ShowTools()
    {
        tools.Visibility = Visibility.Visible;
        hide.Stop();
        if (!pinned) hide.Start();
    }

    internal void HideTools()
    {
        if (pinned) return;
        hide.Stop();
        CloseDrawer();
        tools.Visibility = Visibility.Collapsed;
    }

    // Keep an always-visible, one-click stop on the shared desktop. Expand
    // away from the stop button so it never moves out from under the pointer.
    private readonly TextBlock sharing = new() { Text = "控制中", Foreground = Brushes.White,
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5,0,7,0) };
    private bool expanded;
    private double hostAnchor = .82;

    private void BuildHostBar()
    {
        Closed += (_, _) => Player?.Close();
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        ShowActivated = false;
        Height = 32;
        var bar = new DockPanel { Margin = new Thickness(3) };
        var position = new Button { Content = "↓", Foreground = Brushes.White, Background = Blue,
            Width = 25, Margin = new Thickness(0,0,4,0), BorderThickness = new Thickness(0), ToolTip = "移到下方" };
        position.Click += (_, _) =>
        {
            bottom = !bottom;
            position.Content = bottom ? "↑" : "↓";
            position.ToolTip = bottom ? "移到上方" : "移到下方";
            PlaceHost();
        };
        Disconnect.Padding = new Thickness(7,1,7,1);
        DockPanel.SetDock(Disconnect, Dock.Right);
        DockPanel.SetDock(position, Dock.Right);
        bar.Children.Add(Disconnect);
        bar.Children.Add(position);
        DockPanel.SetDock(StopSound, Dock.Right);
        bar.Children.Add(StopSound);
        bar.Children.Add(sharing);
        bar.Children.Add(status);
        Content = bar;
        sharing.Cursor = status.Cursor = Cursors.SizeWE;
        void Move(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed) return;
            DragMove();
            var area = SystemParameters.WorkArea;
            hostAnchor = Math.Clamp((Left + Width - area.Left) / Math.Max(1, area.Width), 0, 1);
            PlaceHost();
        }
        sharing.MouseLeftButtonDown += Move;
        status.MouseLeftButtonDown += Move;
        MouseEnter += (_, _) => { expanded = true; PlaceHost(); };
        MouseLeave += (_, _) => { expanded = false; PlaceHost(); };
        HostDisplay(false, peer);
    }

    internal void HostDisplay(bool active, string name)
    {
        status.Text = (active ? "MyLink  ·  虛擬顯示器控制中   " : "MyLink  ·  正在控制本機   ") + name;
        sharing.ToolTip = status.ToolTip = status.Text;
        PlaceHost();
    }

    private void PlaceHost()
    {
        var area = SystemParameters.WorkArea;
        sharing.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        status.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        Width = Math.Min((expanded ? 416 : 164) + (StopSound.Visibility == Visibility.Visible ? 128 : 0), area.Width);
        Left = Math.Max(area.Left, area.Left + area.Width * hostAnchor - Width);
        Top = bottom ? area.Bottom - Height : area.Top;
    }
}
