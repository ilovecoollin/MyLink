using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MyLink;

internal sealed partial class DesktopWindow
{
    private bool center, waiting;
    private int[] jobs = [];
    private int finished;
    private readonly Dictionary<int, (TextBlock Text, Button Action)> rowTools = [];
    private readonly Dictionary<int, Button> rowRemove = [];
    private readonly Dictionary<int, (int Index, string State, string Command)> statuses = [];
    internal Action<int, string>? JobAction;
    internal Action<int, int>? ReorderJobs;
    internal readonly Button ContinueQueue = ListAction("繼續傳送");
    internal bool CenterEnabled => center;
    internal IReadOnlyList<int> Jobs => jobs;
    internal Button JobButton(int id) => rowTools[id].Action;
    internal Button RemoveButton(int id) => rowRemove[id];

    internal void EnableCenter()
    {
        center = true;
        transfers.Width = 338;
        MarkTransfer(marked);
    }

    internal void ShowQueue(bool pending, int[] order, int completed = 0)
    {
        finished = completed;
        jobs = order;
        waiting = pending;
        statuses.Clear();
        MarkTransfer([]);
        if (pending) transfers.Visibility = Visibility.Visible;
    }

    internal void DisplayJob(int id, int index, string state, string command)
    {
        statuses[id] = (index, state, command);
        ShowJob(id);
    }

    private readonly Dictionary<int, int> percentages = [];

    internal void JobProgress(int id, int percent)
    {
        if (id == 0 || !jobs.Contains(id)) return;
        percentages[id] = percent;
        ShowJob(id);
    }

    private void ShowJob(int id)
    {
        if (!rowTools.TryGetValue(id, out var tools) || !statuses.TryGetValue(id, out var status)) return;
        tools.Text.Text = $"{status.Index}  ·  {(id < 0 ? "到本機" : "到遠端")}  ·  {status.State}";
        if (percentages.TryGetValue(id, out int progress) && status.State is "傳送中" or "已暫停")
            tools.Text.Text += $"  {progress}%";
        tools.Text.Foreground = status.State switch
        {
            "傳送失敗" or "空間不足" => Brushes.Firebrick,
            "已暫停" => Brushes.SaddleBrown,
            _ => Blue
        };
        TransferButtons[id].Background = status.State == "傳送中" ? Brushes.AliceBlue : Brushes.WhiteSmoke;
        tools.Action.Content = status.Command;
        tools.Action.Visibility = waiting ? Visibility.Collapsed : Visibility.Visible;
        tools.Action.Background = Brushes.AliceBlue;
        rowRemove[id].ToolTip = "取消這一筆";
    }

    private void ApplyJobs()
    {
        ContinueQueue.Background = Brushes.AliceBlue;
        ContinueQueue.Visibility = waiting && jobs.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!center) return;
        foreach (var (id, tools) in rowTools)
        {
            tools.Action.Visibility = Visibility.Collapsed;
            rowRemove[id].ToolTip = "從清單移除，保留原檔";
            if (!jobs.Contains(id)) tools.Text.Foreground = id < 0 ? Blue : Brushes.Teal;
        }
        if (jobs.Length == 0) return;
        listTitle.Text = $"傳檔中心  ·  已完成 {finished} 筆";
        AllToLocal.Visibility = AllToRemote.Visibility = CustomOrder.Visibility = Visibility.Collapsed;
        listHelp.Text = waiting ? "已重新連線。按「繼續傳送」會存到原目的地。" :
            "拖曳待傳項目調整順序。按 × 取消該筆。\n暫停會保留進度，其他項目可繼續傳送。";
        BringRowsInOrder(jobs);
        foreach (int id in jobs) ShowJob(id);
    }

    private void BringRowsInOrder(int[] order)
    {
        int index = 0;
        foreach (int key in order)
        {
            if (!TransferButtons.TryGetValue(key, out var button)) continue;
            var row = (Grid)button.Parent;
            if (transferRows.Children.IndexOf(row) != index)
            {
                transferRows.Children.Remove(row);
                transferRows.Children.Insert(index, row);
            }
            index++;
        }
    }

    internal void MoveRow(int id, int target)
    {
        if (!center || target == id || (id < 0) != (target < 0) ||
            !TransferButtons.ContainsKey(id) || !TransferButtons.ContainsKey(target)) return;
        if (jobs.Length != 0) { ReorderJobs?.Invoke(id, target); return; }
        var order = marked.Length > 1 ? marked.ToList() :
            transferRows.Children.Cast<Grid>().Select(row => (int)row.Tag)
                .Where(k => (k < 0) == (id < 0)).ToList();
        int to = order.IndexOf(target);
        if (to < 0 || !order.Remove(id)) { PasteStatus("請先選取要排序的項目。"); return; }
        order.Insert(to, id);
        ordering = true;
        ChooseTransfer?.Invoke(order.ToArray());
        BringRowsInOrder(marked);
    }

    private void HookDrag(Button row, int id)
    {
        Point? start = null;
        row.PreviewMouseLeftButtonDown += (_, e) => start = e.GetPosition(row);
        row.PreviewMouseLeftButtonUp += (_, _) => start = null;
        row.PreviewMouseMove += (_, e) =>
        {
            if (!center || start == null || e.LeftButton != MouseButtonState.Pressed || !row.IsMouseCaptured) return;
            var delta = start.Value - e.GetPosition(row);
            if (Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance &&
                Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance) return;
            start = null;
            row.ReleaseMouseCapture();
            // Resolve only our own rows. Never put paths on the system clipboard.
            dragId = id;
            try { DragDrop.DoDragDrop(row, new DataObject("MyLink.QueueRow", id.ToString()), DragDropEffects.Move); }
            finally { dragId = 0; }
        };
        row.AllowDrop = true;
        row.DragOver += (_, e) =>
        {
            e.Effects = dragId != 0 && (dragId < 0) == (id < 0) ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
            var y = e.GetPosition(transferScroll).Y;
            if (y < 18) transferScroll.LineUp();
            if (y > transferScroll.ActualHeight - 18) transferScroll.LineDown();
        };
        row.Drop += (_, e) =>
        {
            e.Handled = true;
            if (dragId != 0) MoveRow(dragId, id);
        };
    }
    private int dragId;
}
