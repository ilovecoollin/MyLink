using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace MyLink;

internal sealed partial class DesktopWindow
{
    internal Func<uint>? ClipboardVersion;
    internal Func<bool>? CopyRequested;
    internal Action? PasteRequested, StopPaste;
    private uint? remoteCopy;
    private bool consumingV;
    internal readonly CheckBox LocalPaste = new()
    {
        Content = "Ctrl+V 貼上本機文字或檔案", Foreground = Brushes.White,
        Margin = new Thickness(0, 9, 0, 3), IsEnabled = false, Focusable = false,
        ToolTip = "需要兩端都更新至 v0.2.32 並允許控制"
    };
    internal readonly CheckBox RemoteCopy = new()
    {
        Content = "Ctrl+C 將遠端文字或檔案複製到本機", Foreground = Brushes.White,
        Margin = new Thickness(0, 5, 0, 3), IsEnabled = false, Focusable = false,
        ToolTip = "需要兩端都更新至 v0.2.33 並允許控制"
    };
    internal readonly Button CancelPaste = new()
    {
        Content = "取消傳送", Foreground = Brushes.White, Background = Blue,
        BorderThickness = new Thickness(0), Padding = new Thickness(10, 4, 10, 4),
        Margin = new Thickness(10, 0, 0, 0), Focusable = false
    };
    private readonly TextBlock pasteText = new()
    {
        Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap, MaxWidth = 270
    };
    private readonly Border pasteNotice = new()
    {
        Background = Navy, Padding = new Thickness(14, 9, 14, 9), CornerRadius = new CornerRadius(9),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(4, 0, 4, 44), Visibility = Visibility.Collapsed
    };
    private readonly DispatcherTimer dismissPaste = new() { Interval = TimeSpan.FromSeconds(4) };
    internal string PasteMessage => pasteText.Text;

    private void BuildPaste(Grid root, StackPanel input)
    {
        ToolTipService.SetShowOnDisabled(LocalPaste, true);
        input.Children.Add(LocalPaste);
        ToolTipService.SetShowOnDisabled(RemoteCopy, true);
        input.Children.Add(RemoteCopy);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(pasteText);
        row.Children.Add(CancelPaste);
        pasteNotice.Child = row;
        root.Children.Add(pasteNotice);
        CancelPaste.Click += (_, _) => StopPaste?.Invoke();
        dismissPaste.Tick += (_, _) =>
        {
            dismissPaste.Stop();
            pasteNotice.Visibility = Visibility.Collapsed;
        };
        Closed += (_, _) => dismissPaste.Stop();
    }

    internal void EnablePaste()
    {
        if (ViewOnly || LocalPaste.IsEnabled) return;
        LocalPaste.IsEnabled = true;
        LocalPaste.IsChecked = true;
        LocalPaste.ToolTip = "在遠端畫面按 Ctrl+V 時傳送本機內容。取消勾選可直接使用遠端剪貼簿。";
    }

    internal void EnableCopy()
    {
        if (ViewOnly || RemoteCopy.IsEnabled) return;
        RemoteCopy.IsEnabled = true;
        RemoteCopy.IsChecked = true;
        RemoteCopy.ToolTip = "在遠端畫面選取內容並按 Ctrl+C，等複製完成後回到本機按 Ctrl+V。取消勾選只在遠端複製。";
    }

    internal bool TreeEnabled { get; private set; }
    internal void EnableTree()
    {
        TreeEnabled = true;
        LocalPaste.Content = "Ctrl+V 貼上本機文字、檔案或資料夾";
        RemoteCopy.Content = "Ctrl+C 複製遠端文字、檔案或資料夾";
        LocalPaste.ToolTip = "中斷後 24 小時內，再貼上同一批檔案或資料夾即可續傳。取消傳送會清除進度。";
        RemoteCopy.ToolTip = "中斷後 24 小時內，在遠端重新選取同一批檔案按 Ctrl+C 續傳。完成後回本機按 Ctrl+V。";
    }

    internal bool PlaceEnabled { get; private set; }
    internal void EnablePlace()
    {
        EnableTree();
        PlaceEnabled = true;
        LocalPaste.ToolTip = "在遠端桌面或檔案總管資料夾按 Ctrl+V，才會傳送檔案。中斷後請貼到同一個位置續傳。";
        RemoteCopy.ToolTip = "在遠端按 Ctrl+C 選好檔案，再回本機桌面或檔案總管按 Ctrl+V 開始接收。";
    }

    internal void PasteStatus(string message, bool sending = false)
    {
        dismissPaste.Stop();
        pasteText.Text = message;
        CancelPaste.Visibility = sending ? Visibility.Visible : Visibility.Collapsed;
        pasteNotice.IsHitTestVisible = sending;
        pasteNotice.Visibility = Visibility.Visible;
        if (!sending && IsVisible) dismissPaste.Start();
    }

    internal void UseRemoteClipboard(uint version) => remoteCopy = version;
    internal void UseLocalClipboard() => remoteCopy = null;

    private bool HandlePaste(DesktopInput input)
    {
        bool down = input.Action == DesktopAction.KeyDown;
        if (consumingV && input.Value == 86)
        {
            if (!down) consumingV = false;
            return true;
        }
        if (!down || ViewOnly || ClipboardVersion == null ||
            input.Value is not (67 or 88 or 86 or 45) || held.Count == 0 ||
            !held.All(k => k is 17 or 162 or 163)) return false;
        // Copy/cut in B keeps the next in-session paste native. Only plain
        // Ctrl+C also requests an incoming transfer; never move the source.
        if (input.Value != 86)
        {
            UseRemoteClipboard(ClipboardVersion());
            if (input.Value != 67 || RemoteCopy.IsChecked != true || CopyRequested?.Invoke() != true)
                return false;
            held.Add(67); // The tagged C-down replaces the ordinary C-down. Send the normal C-up.
            return true;
        }
        if (!LocalPaste.IsEnabled || LocalPaste.IsChecked != true || remoteCopy == ClipboardVersion()) return false;
        consumingV = true;
        remoteCopy = null;
        PasteRequested?.Invoke();
        return true;
    }
}
