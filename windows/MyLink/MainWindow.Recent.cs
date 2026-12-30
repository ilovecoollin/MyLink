using System.Windows;
using System.Windows.Input;
using Recent = MyLink.RecentConnections.Entry;

namespace MyLink;

public partial class MainWindow
{
    private Recent? pendingRecent;

    private bool CanOpenRecent => !busy && !configuringDisplay && !InTray && call == null &&
        invitation == null && !EditingAccess && pendingRecent == null &&
        (QuickMode ? CanAssist : DevicesPage.Visibility == Visibility.Visible);

    private void RefreshRecent()
    {
        RecentSection.Visibility = Visibility.Collapsed;
        if (!QuickMode && DevicesPage.Visibility != Visibility.Visible || invitation != null ||
            call != null || EditingAccess || pendingRecent != null) return;
        try
        {
            var items = QuickIdentity.Recents.Items;
            RecentRows.ItemsSource = items;
            RecentHint.Text = QuickMode ? "雙擊電腦圖示重新連線。紀錄只保存在本機。" :
                "雙擊會切換至快速協助，使用九位數 ID 連線。";
            RecentSection.Visibility = VisibleIf(items.Count != 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecentRows.ItemsSource = null;
            RecentHint.Text = "無法讀取本機紀錄，仍可手動輸入 ID 連線。";
            RecentSection.Visibility = Visibility.Visible;
        }
    }

    private void RecentMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || e.ChangedButton != MouseButton.Left) return;
        e.Handled = true;
        OpenRecent(sender);
    }

    private void RecentKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.IsRepeat) return;
        e.Handled = true;
        OpenRecent(sender);
    }

    private void OpenRecent(object sender)
    {
        if (!CanOpenRecent || sender is not FrameworkElement { DataContext: Recent item } ||
            !RecentRows.Items.Contains(item)) return;
        if (!QuickMode)
        {
            pendingRecent = item;
            EnterAssist();
            if (!QuickMode) pendingRecent = null;
            return;
        }
        ConnectRecent(item);
    }

    private void ConnectRecent(Recent item)
    {
        if (!CanOpenRecent || !CanAssist || !RecentRows.Items.Contains(item)) return;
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

    private void ForgetRecent(object sender, RoutedEventArgs e) => EditRecent(sender, false);
    private void RemoveRecent(object sender, RoutedEventArgs e) => EditRecent(sender, true);

    private void EditRecent(object sender, bool remove)
    {
        if (sender is not FrameworkElement { DataContext: Recent item } ||
            !RecentRows.Items.Contains(item) || pendingRecent != null || call != null || invitation != null) return;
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

    private void RememberConnection(string number, bool password, byte[]? secret)
    {
        try
        {
            QuickIdentity.Recents.Connected(number, password, secret);
            if (secret != null) AssistInfo.Text = $"{AssistIdentity.Format(number)}  ·  已在這台電腦記住密碼。";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Notice("連線已建立，但無法儲存本機連線紀錄。", true);
        }
    }
}
