using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Windows.Storage.Pickers;

namespace MyLink;

// Local, visible, call-scoped fallback when the renderer supplies a black image
// to both Windows capture targets. Render video into the WPF software window.
// The only outgoing media remains the normal shared desktop.
internal sealed class LocalVideoWindow : Window
{
    private readonly MediaElement video = new()
    {
        LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close,
        IsMuted = true, Stretch = Stretch.Uniform, ScrubbingEnabled = true
    };
    private readonly Button play = Command("播放");
    private readonly Button choose = Command("選擇 MP4");
    private readonly Slider seek = new()
    {
        IsMoveToPointEnabled = true, Margin = new Thickness(12, 0, 12, 0),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock clock = new() { VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White };
    private readonly TextBlock hint = new()
    {
        Text = "請按「選擇 MP4」或將這台電腦的 MP4 拖到這裡。\n播放時只分享畫面，請先暫停原播放器。",
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(18),
        FontSize = 17, Foreground = Brushes.White, IsHitTestVisible = false
    };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    internal bool IsPlaying => playing && !closed;
    private bool playing, updating, closed, ended;
    internal bool Ready => seek.IsEnabled;

    private static Button Command(string name) => new()
    {
        Content = name, Background = new SolidColorBrush(Color.FromRgb(45, 86, 182)), Foreground = Brushes.White,
        FontSize = 14, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 6, 12, 6),
        BorderThickness = new Thickness(0)
    };

    internal LocalVideoWindow()
    {
        Title = "MyLink  ·  相容播放（靜音）";
        Background = new SolidColorBrush(Color.FromRgb(17, 32, 58));
        FontFamily = new FontFamily("Microsoft JhengHei UI");
        Width = Math.Min(920, SystemParameters.WorkArea.Width * .85);
        Height = Math.Min(610, SystemParameters.WorkArea.Height * .8);
        Left = SystemParameters.WorkArea.Left + (SystemParameters.WorkArea.Width - Width) / 2;
        Top = SystemParameters.WorkArea.Top + (SystemParameters.WorkArea.Height - Height) / 2;
        MinWidth = 430;
        MinHeight = 240;
        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this)?.CompositionTarget is HwndTarget target)
                target.RenderMode = RenderMode.SoftwareOnly;
        };
        var panel = new DockPanel();
        var controls = new DockPanel { Margin = new Thickness(12, 9, 12, 9) };
        controls.Children.Add(choose);
        controls.Children.Add(play);
        DockPanel.SetDock(clock, Dock.Right);
        controls.Children.Add(clock);
        controls.Children.Add(seek);
        DockPanel.SetDock(controls, Dock.Bottom);
        panel.Children.Add(controls);
        var stage = new Grid { Background = Brushes.Black };
        stage.Children.Add(video);
        stage.Children.Add(hint);
        panel.Children.Add(stage);
        Content = panel;
        seek.IsEnabled = play.IsEnabled = false;
        choose.Click += async (_, _) =>
        {
            choose.IsEnabled = false;
            try
            {
                var picker = new FileOpenPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker, new WindowInteropHelper(this).Handle);
                picker.FileTypeFilter.Add(".mp4");
                var file = await picker.PickSingleFileAsync();
                if (!closed && file != null) Open(file.Path);
            }
            catch { if (!closed) Fail("無法開啟選檔視窗，請將 MP4 拖到這裡。"); }
            finally { choose.IsEnabled = true; }
        };
        AllowDrop = true;
        Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files) Open(files[0]);
        };
        play.Click += (_, _) => Toggle();
        stage.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Space || !Ready) return;
            e.Handled = true;
            if (!e.IsRepeat) Toggle();
        };
        video.MediaOpened += (_, _) =>
        {
            if (closed) return;
            if (!video.HasVideo || !video.NaturalDuration.HasTimeSpan)
            {
                Fail("無法播放這個檔案，請選擇 Windows 可解碼的 MP4。");
                return;
            }
            seek.Maximum = video.NaturalDuration.TimeSpan.TotalSeconds;
            seek.IsEnabled = play.IsEnabled = true;
            hint.Visibility = Visibility.Collapsed;
            SetPlaying(true);
            timer.Start();
        };
        video.MediaEnded += (_, _) => { ended = true; SetPlaying(false); };
        video.MediaFailed += (_, _) => Fail("無法播放這個檔案，請選擇 Windows 可解碼的 MP4。");
        seek.ValueChanged += (_, _) =>
        {
            if (Ready && !updating)
            {
                ended = false;
                video.Position = TimeSpan.FromSeconds(seek.Value);
            }
        };
        timer.Tick += (_, _) =>
        {
            if (seek.IsMouseCaptureWithin) return;
            updating = true;
            seek.Value = video.Position.TotalSeconds;
            updating = false;
            clock.Text = $"{Stamp(seek.Value)} / {Stamp(seek.Maximum)}";
        };
        Closed += (_, _) => { closed = true; Stop(); };
    }

    private static string Stamp(double seconds) => $"{(int)seconds / 60:00}:{(int)seconds % 60:00}";

    private void SetPlaying(bool value)
    {
        playing = value;
        play.Content = playing ? "暫停" : "播放";
        if (playing) video.Play(); else video.Pause();
    }

    private void Toggle()
    {
        if (ended) { video.Position = TimeSpan.Zero; ended = false; }
        SetPlaying(!playing);
    }

    private void Stop()
    {
        timer.Stop();
        seek.IsEnabled = play.IsEnabled = playing = ended = false;
        play.Content = "播放";
        seek.Value = 0;
        clock.Text = "";
        video.Close();
    }

    private void Fail(string message)
    {
        Stop();
        hint.Text = message;
        hint.Visibility = Visibility.Visible;
    }

    internal void Open(string path)
    {
        if (closed) return;
        try
        {
            if (!Path.IsPathFullyQualified(path) || path[1] != ':' ||
                !Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable) ||
                !File.Exists(path)) { Fail("請選擇本機磁碟上的 MP4 檔案。"); return; }
            Stop();
            hint.Text = "正在開啟影片…";
            hint.Visibility = Visibility.Visible;
            video.Source = new Uri(Path.GetFullPath(path));
            video.Play();
        }
        catch { Fail("無法開啟影片，請重新選擇。"); }
    }
}
