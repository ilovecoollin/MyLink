using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace MyLink;

internal sealed partial class DesktopWindow
{
    internal Func<uint>? ClipboardVersion;
    internal Action? PasteRequested, StopPaste;
    private uint? remoteCopy;
    private bool consumingV;
    internal readonly CheckBox LocalPaste = new()
    {
        Content = "Ctrl+V 貼上本機文字或檔案", Foreground = Brushes.White,
        Margin = new Thickness(0, 9, 0, 3), IsEnabled = false, Focusable = false,
        ToolTip = "需要兩端都更新至 v0.2.32 並允許控制"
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
        LocalPaste.ToolTip = "只在遠端畫面按 Ctrl+V 時傳送。取消勾選可直接使用遠端剪貼簿。";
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
        // Ctrl+C, Ctrl+X and Ctrl+Insert inside the remote desktop leave the
        // host in charge until the controller copies something new.
        if (input.Value != 86) { UseRemoteClipboard(ClipboardVersion()); return false; }
        if (!LocalPaste.IsEnabled || LocalPaste.IsChecked != true || remoteCopy == ClipboardVersion()) return false;
        consumingV = true;
        remoteCopy = null;
        PasteRequested?.Invoke();
        return true;
    }
}
