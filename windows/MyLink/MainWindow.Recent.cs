using System.Windows;
using Recent = MyLink.RecentConnections.Entry;

namespace MyLink;

public partial class MainWindow
{
    private bool CanOpenRecent => !busy && !configuringDisplay && !InTray && call == null &&
        invitation == null && !EditingAccess && !EditingDevice && !MenuOpen && ipDial == null && OnHome;

    private void JumpToRecent(object sender, RoutedEventArgs e) =>
        Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset + RecentTitle.TranslatePoint(new Point(), Scroll).Y);

    private void RefreshRecent()
    {
        RecentSection.Visibility = Visibility.Collapsed;
        if (!OnHome || invitation != null || call != null || ipDial != null || EditingAccess)
        {
            Organizer.Visibility = Visibility.Collapsed;
            return;
        }
        try
        {
            var items = QuickIdentity.Recents.Items.Where(i => i.IsIp ? ipEnabled : idEnabled)
                .OrderByDescending(i => i.Favorite).ToList();
            // Preserve the actual history entry. IP redial checks it against
            // the current record before using any saved credential.
            foreach (var item in items) item.GroupTitle = Groups.Name(item.Tag?.Group);
            RecentRows.ItemsSource = items;
            RecentHint.Text = StandaloneHome ? "雙擊電腦圖示重新連線。紀錄只保存在本機。" :
                "雙擊卡片會使用上次的連線方式。紀錄只保存在本機。";
            RecentSection.Visibility = VisibleIf(items.Count != 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecentRows.ItemsSource = null;
            RecentHint.Text = "無法讀取本機紀錄，仍可手動輸入 ID 連線。";
            RecentSection.Visibility = Visibility.Visible;
        }
        RefreshOrganizer();
    }

    private void OpenRecent(object sender)
    {
        if (!CanOpenRecent || sender is not FrameworkElement { DataContext: Recent item } ||
            !RecentRows.Items.Contains(item)) return;
        ConnectRecent(item);
    }

    private void ConnectRecent(Recent item)
    {
        if (!CanOpenRecent || !RecentCards.Contains(item)) return;
        if (item.IsIp)
        {
            if (!ipEnabled) return;
            Notice();
            AssistInput.Text = item.Number;
            RefreshAccessChoice();
            RefreshButtons();
            Scroll.ScrollToTop();
            if (item.Remembered) DialIp(item);
            else { IpMessage("請輸入這台電腦的 IP 直連密碼。"); AccessPassword.Focus(); }
            return;
        }
        if (!idEnabled) return;
        if (!CanAssist) { AssistInfo.Text = "ID 中心尚未連線，請稍後再試。"; return; }
        Notice();
        AssistInput.Text = AssistIdentity.Format(item.Number);
        UseAccess.IsChecked = item.Password;
        RefreshAccessChoice();
        Scroll.ScrollToTop();
        if (item.Password && !item.Remembered)
        {
            AssistInfo.Text = "請輸入這台電腦的無人值守密碼。";
            AccessPassword.Focus();
            return;
        }
        DialNumber(item);
    }

    private void EditRecent(Recent item, bool remove)
    {
        if (!RecentRows.Items.Contains(item) || call != null || invitation != null) return;
        CloseAlias();
        try
        {
            if (remove) QuickIdentity.Recents.Remove(item.Number);
            else QuickIdentity.Recents.Forget(item.Number);
            RefreshRecent();
            Notice(remove ? "已移除本機連線紀錄及記住的密碼。" : "已忘記這台電腦的密碼。");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Notice("無法清除紀錄，請確認本機檔案寫入權限。", true);
        }
    }

    private void RememberConnection(string number, bool password, byte[]? secret, string? pin = null)
    {
        try
        {
            QuickIdentity.Recents.Connected(number, password, secret, pin, QuickIdentity.Groups);
            if (secret != null) AssistInfo.Text = $"{(pin == null ? AssistIdentity.Format(number) : number)}  ·  已在這台電腦記住密碼。";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Notice("連線已建立，但無法儲存本機連線紀錄。", true);
        }
    }
}
