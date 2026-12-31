using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Recent = MyLink.RecentConnections.Entry;

namespace MyLink;

public partial class MainWindow
{
    private object? editingCard;

    private void TileSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var panel = (WrapPanel)sender;
        double width = e.NewSize.Width;
        if (width > 0)
            panel.ItemWidth = Math.Min(250, Math.Floor(width / Math.Max(1, Math.Floor(width / 190))));
    }

    private void ShowCardMenu(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var menu = CardMenu(button.DataContext);
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
        e.Handled = true;
    }

    internal ContextMenu CardMenu(object item)
    {
        var menu = new ContextMenu { FontFamily = FontFamily, FontSize = 14, MinWidth = 162 };
        void Add(string label, Action action, bool enabled = true)
        {
            var option = new MenuItem { Header = label, IsEnabled = enabled };
            option.Click += (_, _) => action();
            menu.Items.Add(option);
        }
        AddOrganization(menu, item);
        var alias = item is DeviceCard d ? d.Nickname : ((Recent)item).Nickname;
        Add(alias == null ? "設定別名" : "編輯別名", () => BeginAlias(item));
        if (alias != null) Add("清除別名", () => SaveAlias(item, null));

        if (item is DeviceCard card)
        {
            if (card.CanManage)
            {
                menu.Items.Add(new Separator());
                Add(card.Local ? "重新命名" : "移除裝置", () => DeviceAction(card));
            }
            if (card.Local && service.SupportsDesktop && card.Device.DesktopEnrolled)
            {
                Add("閒置斷線設定", () =>
                {
                    if (!Rows.Items.Contains(card) || call is { Viewer: false }) return;
                    ShowIdleSetting();
                    IdleOptions.Visibility = Visibility.Visible;
                    IdleOptions.BringIntoView();
                }, call is not { Viewer: false });
                if (display == null || display.Failed)
                    Add("準備顯示器驅動", PrepareDisplay, CanPrepareDisplay);
            }
        }
        else if (item is Recent entry)
        {
            menu.Items.Add(new Separator());
            if (entry.Remembered) Add("忘記密碼", () => EditRecent(entry, false));
            Add("移除紀錄", () => EditRecent(entry, true));
        }
        return menu;
    }

    private void BeginAlias(object item)
    {
        if (GroupEditor.IsVisible) return;
        if (item is DeviceCard card && !StandaloneHome && Rows.Items.Contains(card))
        {
            NicknameTarget.Text = $"{card.Original}  ·  {card.Number}";
            NicknameBox.Text = card.Nickname ?? "";
        }
        else if (item is Recent recent && RecentRows.Items.Contains(recent))
        {
            NicknameTarget.Text = recent.Label;
            NicknameBox.Text = recent.Nickname ?? "";
        }
        else return;
        editingCard = item;
        NicknameForm.Visibility = Visibility.Visible;
        NicknameBox.Focus();
        NicknameBox.SelectAll();
    }

    private void CloseAlias()
    {
        CloseGroupEditor();
        editingCard = null;
        NicknameBox.Clear();
        NicknameForm.Visibility = Visibility.Collapsed;
    }

    private void CancelAlias(object sender, RoutedEventArgs e) => CloseAlias();
    private void SubmitAlias(object sender, RoutedEventArgs e)
    {
        if (editingCard != null) SaveAlias(editingCard, NicknameBox.Text);
    }

    private void AliasKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) CloseAlias();
        else if (e.Key == Key.Enter && !e.IsRepeat) SubmitAlias(sender, e);
        else return;
        e.Handled = true;
    }

    private void SaveAlias(object item, string? value)
    {
        try
        {
            var alias = value == null ? null : PersonalService.Label(value);
            // Capture identity, never a row index. Presence updates can reorder the grid while typing.
            if (item is DeviceCard card && !StandaloneHome && target != null && directory != null &&
                directory.Devices.Any(d => d.Id == card.Device.Id))
            {
                var aliases = new Dictionary<Guid, string>(target.DeviceAliases ?? []);
                foreach (var id in aliases.Keys.Where(id => directory.Devices.All(d => d.Id != id)).ToArray())
                    aliases.Remove(id);
                if (alias == null) aliases.Remove(card.Device.Id);
                else aliases[card.Device.Id] = alias;
                var profile = target with { DeviceAliases = aliases.Count == 0 ? null : aliases };
                store.Save(profile);
                saved = target = profile;
                RenderRows(directory.Devices);
            }
            else if (item is Recent recent && QuickIdentity.Recents.Items.Any(e => e.Number == recent.Number))
            {
                QuickIdentity.Recents.SetAlias(recent.Number, alias);
                RefreshRecent();
            }
            else
            {
                CloseAlias();
                Notice("這台電腦已從清單移除。", true);
                return;
            }
            CloseAlias();
            Notice();
        }
        catch (ClientError error) { Notice(error.Message, true); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Notice("無法儲存別名，請確認本機檔案寫入權限。", true);
        }
    }
}
