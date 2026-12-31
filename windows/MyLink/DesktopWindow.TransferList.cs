using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace MyLink;

internal sealed partial class DesktopWindow
{
    private readonly Border transfers = new()
    {
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
        Width = 316, Margin = new Thickness(10, 72, 16, 10), CornerRadius = new CornerRadius(12),
        Background = Brushes.White, Padding = new Thickness(13, 10, 13, 12),
        Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 2, Opacity = .22 },
        Visibility = Visibility.Collapsed
    };
    private readonly TextBlock listTitle = new() { Foreground = Navy, FontSize = 16,
        FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock listHelp = new() { Foreground = Brushes.SlateGray, FontSize = 12,
        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3, 8, 3, 0) };
    private readonly StackPanel transferRows = new();
    private readonly ScrollViewer transferScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
    internal readonly Button ListButton = new() { Visibility = Visibility.Collapsed };
    internal readonly Button ClearTransfers = ListAction("清空");
    internal readonly Dictionary<int, Button> TransferButtons = [];
    internal Action<int>? ChooseTransfer, RemoveTransfer;
    internal bool ListVisible => transfers.Visibility == Visibility.Visible;

    private static Button ListAction(string label) => new()
    {
        Content = label, Foreground = Blue, Background = Brushes.Transparent, FontSize = 13,
        BorderThickness = new Thickness(0), Padding = new Thickness(7, 5, 7, 5),
        Focusable = false, Cursor = Cursors.Hand
    };

    private void BuildTransferList(Grid root, StackPanel bar)
    {
        bar.Children.Add(IconButton("傳送清單", "M3 5 H19 M3 11 H11 M3 17 H9 M16 10 V20 M12 16 L16 20 L20 16", existing: ListButton));
        var layout = new DockPanel();
        var header = new DockPanel { Margin = new Thickness(3, 0, 0, 6) };
        var collapse = ListAction("收合");
        collapse.Click += (_, _) => transfers.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(collapse, Dock.Right);
        DockPanel.SetDock(ClearTransfers, Dock.Right);
        header.Children.Add(collapse);
        header.Children.Add(ClearTransfers);
        header.Children.Add(listTitle);
        ClearTransfers.Click += (_, _) =>
        {
            foreach (int id in TransferButtons.Keys.ToArray()) RemoveTransfer?.Invoke(id);
        };
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        DockPanel.SetDock(listHelp, Dock.Bottom);
        layout.Children.Add(listHelp);
        transferScroll.Content = transferRows;
        layout.Children.Add(transferScroll);
        root.SizeChanged += (_, _) => transferScroll.MaxHeight = Math.Clamp(root.ActualHeight - 254, 62, 342);
        transfers.Child = layout;
        root.Children.Add(transfers);
        ListButton.Click += (_, _) =>
        {
            CloseDrawer();
            transfers.Visibility = ListVisible ? Visibility.Collapsed : Visibility.Visible;
        };
        ClearTransferRows();
    }

    internal void EnableTransferList()
    {
        if (ViewOnly) return;
        ListButton.Visibility = Visibility.Visible;
        LocalPaste.ToolTip = "在本機桌面或檔案總管按 Ctrl+C 加入傳送清單。在遠端目的地按 Ctrl+V 開始傳送。";
        RemoteCopy.ToolTip = "在遠端按 Ctrl+C 加入傳送清單。在本機目的地按 Ctrl+V 開始接收。";
    }

    internal void AddTransfer(int id, string first, int count)
    {
        var group = new Grid { Margin = new Thickness(0, 2, 0, 2), Tag = id };
        group.ColumnDefinitions.Add(new ColumnDefinition());
        group.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        string direction = id < 0 ? "遠端 → 本機" : "本機 → 遠端";
        var title = new TextBlock { Text = first, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Navy, FontWeight = FontWeights.SemiBold, FontSize = 14 };
        var detail = new TextBlock { FontSize = 12, Foreground = id < 0 ? Blue : Brushes.Teal,
            Margin = new Thickness(0, 3, 0, 0) };
        var labels = new StackPanel();
        labels.Children.Add(title);
        labels.Children.Add(detail);
        var choose = ListAction("");
        choose.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        choose.Content = labels;
        choose.ToolTip = $"{first}\n{direction} · {count} 項 · {DateTime.Now:HH:mm:ss}\n選取後到目的地按 Ctrl+V";
        AutomationProperties.SetName(choose, $"選取 {first}，{direction}，{count} 項");
        choose.Click += (_, _) => ChooseTransfer?.Invoke(id);
        choose.Tag = new Action<bool>(selected =>
        {
            choose.Background = selected ? Brushes.AliceBlue : Brushes.WhiteSmoke;
            choose.BorderBrush = selected ? Blue : Brushes.Transparent;
            choose.BorderThickness = new Thickness(1);
            detail.Text = $"{direction}  ·  {count} 項  ·  " + (selected ? "已選取" : "點選這一筆");
        });
        group.Children.Add(choose);
        var remove = ListAction("×");
        remove.FontSize = 18;
        remove.ToolTip = "從清單移除，保留原檔";
        AutomationProperties.SetName(remove, "移除 " + first);
        Grid.SetColumn(remove, 1);
        remove.Click += (_, _) => RemoveTransfer?.Invoke(id);
        group.Children.Add(remove);
        TransferButtons.Add(id, choose);
        transferRows.Children.Insert(0, group);
        MarkTransfer(marked);
        transfers.Visibility = Visibility.Visible;
        transferScroll.ScrollToTop();
    }

    private int marked;
    internal void MarkTransfer(int id)
    {
        marked = id;
        foreach (var (key, button) in TransferButtons) ((Action<bool>)button.Tag)(key == id);
        int count = TransferButtons.Count;
        listTitle.Text = $"傳送清單  ·  {count}";
        ListButton.Background = count == 0 ? Blue : Brushes.Teal;
        ListButton.ToolTip = $"傳送清單（{count} 筆）";
        ClearTransfers.IsEnabled = count > 0;
        listHelp.Text = (id == 0 ? count == 0 ? "在本機或遠端選取檔案，按 Ctrl+C 加入清單。" :
            "點選要傳送的項目，再到目的地按 Ctrl+V。" :
            $"到{(id < 0 ? "本機" : "遠端")}桌面或資料夾按 Ctrl+V，傳送選取的這一筆。") +
            "\n每筆保留 10 分鐘，斷線後清空。";
    }

    internal void RemoveTransferRow(int id)
    {
        if (!TransferButtons.Remove(id, out var button)) return;
        transferRows.Children.Remove((Grid)button.Parent);
        MarkTransfer(id == marked ? 0 : marked);
        if (TransferButtons.Count == 0) transfers.Visibility = Visibility.Collapsed;
    }

    internal void ClearTransferRows()
    {
        transferRows.Children.Clear();
        TransferButtons.Clear();
        MarkTransfer(0);
        transfers.Visibility = Visibility.Collapsed;
    }
}
