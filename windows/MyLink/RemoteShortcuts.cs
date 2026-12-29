using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MyLink;

// Windows may consume a shortcut before it reaches a focused WPF control.
// Offer an explicit alternative without installing a global keyboard hook.
internal sealed class RemoteShortcuts : WrapPanel
{
    private readonly List<(CheckBox Box, short Code)> modifiers = [];
    private readonly ComboBox key = new()
    {
        MinWidth = 118, MaxDropDownHeight = 340, Margin = new Thickness(4, 2, 6, 2),
        VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "選擇最後一個按鍵，或只勾選修飾鍵"
    };
    private readonly Button send = ActionButton("送出");
    private sealed record Choice(short Code, string Label);

    private static Button ActionButton(string label) => new()
    {
        Content = label, Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromRgb(42, 83, 130)),
        Margin = new Thickness(0, 2, 6, 2), Padding = new Thickness(10, 4, 10, 4), BorderThickness = new Thickness(0)
    };

    internal RemoteShortcuts(Action<short[]> submit)
    {
        Margin = new Thickness(14, 0, 6, 6);
        Visibility = Visibility.Collapsed;
        void Preset(string label, params short[] codes)
        {
            var button = ActionButton(label);
            button.Click += (_, _) => submit(codes);
            Children.Add(button);
        }
        Preset("Shift", 160);
        Preset("Win + Space", 91, 32);
        Preset("Alt + Tab", 164, 9);
        Preset("Ctrl + Shift + Esc", 162, 160, 27);
        foreach (var (name, code) in new[] { ("Ctrl", 162), ("Alt", 164), ("Shift", 160), ("Win", 91) })
        {
            var box = new CheckBox { Content = name, Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 4, 3, 4) };
            modifiers.Add((box, (short)code));
            Children.Add(box);
            box.Checked += (_, _) => Validate();
            box.Unchecked += (_, _) => Validate();
        }
        var choices = new List<Choice> { new(0, "只送勾選鍵") };
        for (short code = 8; code <= 226; code++)
        {
            if (DesktopInput.Modifier(code) || !new DesktopInput(DesktopAction.KeyDown, Value: code).Valid) continue;
            string label = code switch
            {
                >= 48 and <= 57 => ((char)code).ToString(),
                13 => "Enter", 27 => "Esc", 33 => "Page Up", 34 => "Page Down", 44 => "Print Screen",
                186 => ";", 187 => "=", 188 => ",", 189 => "-", 190 => ".", 191 => "/", 192 => "`",
                219 => "[", 220 => "\\", 221 => "]", 222 => "'",
                _ => KeyInterop.KeyFromVirtualKey(code).ToString()
            };
            choices.Add(new(code, label));
        }
        key.ItemsSource = choices;
        key.DisplayMemberPath = nameof(Choice.Label);
        key.SelectedValuePath = nameof(Choice.Code);
        key.SelectedIndex = 0;
        key.SelectionChanged += (_, _) => Validate();
        Children.Add(key);
        Children.Add(send);
        send.Click += (_, _) => { if (send.IsEnabled) submit(Selected()); };
        Validate();
    }

    private short[] Selected()
    {
        var codes = modifiers.Where(m => m.Box.IsChecked == true).Select(m => m.Code).ToList();
        if (key.SelectedItem is Choice { Code: > 0 } last) codes.Add(last.Code);
        return codes.ToArray();
    }

    private void Validate()
    {
        var codes = Selected();
        bool reserved = codes.Length != 0 && DesktopInput.SecureAttention(codes, codes[^1]);
        send.IsEnabled = codes.Length != 0 && !reserved;
        send.Foreground = send.IsEnabled ? Brushes.White : Brushes.DimGray;
        send.ToolTip = reserved ? "Ctrl + Alt + Del 由 Windows 保留" : "送到被控端目前的視窗";
        ToolTipService.SetShowOnDisabled(send, true);
    }
}
