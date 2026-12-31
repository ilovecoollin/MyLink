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
    internal Action<int[]>? ChooseTransfer;
    internal Action<int>? RemoveTransfer;
    private readonly StackPanel batchBar = new()
    {
        Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed,
        Margin = new Thickness(0, 0, 0, 6)
    };
    internal readonly Button AllToLocal = ListAction("全部到本機");
    internal readonly Button AllToRemote = ListAction("全部到遠端");
    internal readonly Button CustomOrder = ListAction("自訂順序");
    private bool ordering;
    private int[] marked = [];
    internal IReadOnlyList<int> TransferOrder => marked;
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
            if (jobs.Length > 0) JobAction?.Invoke(0, "清空");
            foreach (int id in TransferButtons.Keys.ToArray()) RemoveTransfer?.Invoke(id);
        };
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        DockPanel.SetDock(batchBar, Dock.Top);
        layout.Children.Add(batchBar);
        foreach (var button in new[] { AllToLocal, AllToRemote, CustomOrder })
        {
            button.Margin = new Thickness(0, 0, 5, 0);
            button.Background = Brushes.AliceBlue;
            button.Padding = new Thickness(7, 6, 7, 6);
            batchBar.Children.Add(button);
        }
        ContinueQueue.Visibility = Visibility.Collapsed;
        batchBar.Children.Add(ContinueQueue);
        ContinueQueue.Click += (_, _) => JobAction?.Invoke(0, "繼續");
        AllToLocal.Click += (_, _) => All(true);
        AllToRemote.Click += (_, _) => All(false);
        CustomOrder.Click += (_, _) =>
        {
            ordering = !ordering;
            ChooseTransfer?.Invoke([]);
            MarkTransfer(marked);
        };
        CustomOrder.ToolTip = "依序點選要傳送的項目，再點一次可取消該筆";
        AllToLocal.ToolTip = "按複製先後選取所有遠端項目，再到本機按 Ctrl+V";
        AllToRemote.ToolTip = "按複製先後選取所有本機項目，再到遠端按 Ctrl+V";
        DockPanel.SetDock(listHelp, Dock.Bottom);
        layout.Children.Add(listHelp);
        transferScroll.Content = transferRows;
        layout.Children.Add(transferScroll);
        root.SizeChanged += (_, _) =>
        {
            transfers.Margin = new Thickness(10, root.ActualHeight < 345 ? 48 : 72, 16, 6);
            transferScroll.MaxHeight = Math.Clamp(root.ActualHeight - 270, 58, 342);
        };
        transfers.Child = layout;
        root.Children.Add(transfers);
        ListButton.Click += (_, _) =>
        {
            CloseDrawer();
            transfers.Visibility = ListVisible ? Visibility.Collapsed : Visibility.Visible;
        };
        ClearTransferRows();
    }

    internal void EnableTransferList(bool batches = true)
    {
        if (ViewOnly) return;
        ListButton.Visibility = Visibility.Visible;
        batchBar.Visibility = batches ? Visibility.Visible : Visibility.Collapsed;
        LocalPaste.ToolTip = "在本機桌面或檔案總管按 Ctrl+C 加入傳送清單。在遠端目的地按 Ctrl+V 開始傳送。";
        RemoteCopy.ToolTip = "在遠端按 Ctrl+C 加入傳送清單。在本機目的地按 Ctrl+V 開始接收。";
    }

    internal void AddTransfer(int id, string first, int count)
    {
        var group = new Grid { Margin = new Thickness(0, 2, 0, 2), Tag = id };
        group.ColumnDefinitions.Add(new ColumnDefinition());
        group.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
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
        if (center)
        {
            var content = new DockPanel();
            var grip = new TextBlock { Text = "⠿", FontSize = 16, Foreground = Brushes.SlateGray,
                Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.SizeNS, ToolTip = "拖曳調整傳送順序" };
            content.Children.Add(grip);
            content.Children.Add(labels);
            choose.Content = content;
        }
        else choose.Content = labels;
        choose.ToolTip = $"{first}\n{direction} · {count} 項 · {DateTime.Now:HH:mm:ss}\n選取後到目的地按 Ctrl+V";
        AutomationProperties.SetName(choose, $"選取 {first}，{direction}，{count} 項");
        choose.Click += (_, _) => SelectRow(id);
        choose.Tag = new Action<int>(position =>
        {
            bool selected = position > 0;
            choose.Background = selected ? Brushes.AliceBlue : Brushes.WhiteSmoke;
            choose.BorderBrush = selected ? Blue : Brushes.Transparent;
            choose.BorderThickness = new Thickness(1);
            detail.Text = $"{direction}  ·  {count} 項  ·  " + (selected ?
                (ordering || marked.Length > 1 ? $"第 {position} 筆" : "已選取") :
                (ordering ? "加入順序" : "點選這一筆"));
        });
        group.Children.Add(choose);
        var action = ListAction("暫停");
        action.Visibility = Visibility.Collapsed;
        action.Click += (_, _) => JobAction?.Invoke(id, (string)action.Content);
        Grid.SetColumn(action, 1);
        group.Children.Add(action);
        rowTools.Add(id, (detail, action));
        HookDrag(choose, id);
        var remove = ListAction("×");
        remove.FontSize = 18;
        remove.ToolTip = "從清單移除，保留原檔";
        AutomationProperties.SetName(remove, "移除 " + first);
        Grid.SetColumn(remove, 2);
        remove.Click += (_, _) =>
        {
            if (jobs.Contains(id)) JobAction?.Invoke(id, "取消");
            else RemoveTransfer?.Invoke(id);
        };
        rowRemove[id] = remove;
        group.Children.Add(remove);
        TransferButtons.Add(id, choose);
        transferRows.Children.Insert(0, group);
        MarkTransfer(marked);
        transfers.Visibility = Visibility.Visible;
        transferScroll.ScrollToTop();
    }

    private void All(bool toLocal)
    {
        // The signed IDs share one increasing sequence of copy gestures.
        // File metadata can finish loading in a different order.
        int[] order = TransferButtons.Keys.Where(key => (key < 0) == toLocal)
            .OrderBy(key => Math.Abs((long)key)).ToArray();
        if (order.Length == 0) return;
        ordering = false;
        ChooseTransfer?.Invoke(order);
    }

    private void SelectRow(int id)
    {
        if (jobs.Length > 0) return;
        if (!ordering) { ChooseTransfer?.Invoke([id]); return; }
        if (marked.Length != 0 && (id < 0) != (marked[0] < 0))
        {
            PasteStatus("一次只能傳送同一方向。請先取消已選項目，或切回單筆模式。");
            return;
        }
        ChooseTransfer?.Invoke(marked.Contains(id) ? marked.Where(key => key != id).ToArray() : [.. marked, id]);
    }

    internal void MarkTransfer(int[] order)
    {
        marked = order;
        int count = TransferButtons.Count;
        if (count == 0) ordering = false;
        foreach (var (key, button) in TransferButtons)
            ((Action<int>)button.Tag)(Array.IndexOf(marked, key) + 1);
        listTitle.Text = $"{(center ? "傳檔中心" : "傳送清單")}  ·  {count}";
        ListButton.Background = count == 0 ? Blue : Brushes.Teal;
        ListButton.ToolTip = $"{(center ? "傳檔中心" : "傳送清單")}（{count} 筆）";
        ClearTransfers.IsEnabled = count > 0;
        bool local = TransferButtons.Keys.Any(id => id < 0);
        bool remote = TransferButtons.Keys.Any(id => id > 0);
        AllToLocal.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        AllToRemote.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
        AllToLocal.Content = remote ? "全部到本機" : "全部傳送";
        AllToRemote.Content = local ? "全部到遠端" : "全部傳送";
        CustomOrder.Visibility = Visibility.Visible;
        CustomOrder.IsEnabled = count > 0;
        CustomOrder.Content = ordering ? "返回單筆" : "自訂順序";
        CustomOrder.Background = ordering ? Blue : Brushes.AliceBlue;
        CustomOrder.Foreground = ordering ? Brushes.White : Blue;
        listHelp.Text = (marked.Length == 0 ? count == 0 ? "在本機或遠端選取檔案，按 Ctrl+C 加入清單。" :
            ordering ? "依序點選同方向項目，再點一次可取消。" : "點選要傳送的項目，再到目的地按 Ctrl+V。" :
            $"到{(marked[0] < 0 ? "本機" : "遠端")}目的地按一次 Ctrl+V，依序傳送 {marked.Length} 筆。") +
            (ordering && marked.Length > 0 ? "\n點選其他項目加入順序，再點一次可取消。" :
                center ? "\n可拖曳排序，未貼上項目保留 10 分鐘。" : "\n每筆保留 10 分鐘，斷線後清空。");
        if (center && jobs.Length == 0 && marked.Length > 1) BringRowsInOrder(marked);
        ApplyJobs();
    }

    internal void RemoveTransferRow(int id)
    {
        if (!TransferButtons.Remove(id, out var button)) return;
        transferRows.Children.Remove((Grid)button.Parent);
        rowTools.Remove(id);
        rowRemove.Remove(id);
        statuses.Remove(id);
        percentages.Remove(id);
        MarkTransfer(marked.Contains(id) ? [] : marked);
        if (TransferButtons.Count == 0) transfers.Visibility = Visibility.Collapsed;
    }

    internal void ClearTransferRows()
    {
        transferRows.Children.Clear();
        TransferButtons.Clear();
        rowTools.Clear();
        rowRemove.Clear();
        statuses.Clear();
        percentages.Clear();
        jobs = [];
        MarkTransfer([]);
        transfers.Visibility = Visibility.Collapsed;
    }
}
