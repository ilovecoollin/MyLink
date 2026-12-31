using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Recent = MyLink.RecentConnections.Entry;

namespace MyLink;

public partial class MainWindow
{
    private sealed record GroupOption(Guid? Id, string Name);
    private enum GroupAction { Create, Rename, Remove }
    private bool favoritesOnly, updatingGroups;
    private Guid? filterGroup;
    private GroupAction groupAction;
    private Guid? editingGroup;
    private object? groupTarget;
    private DeviceGroups Groups => QuickIdentity.Groups;
    private IEnumerable<DeviceCard> ManagedCards => Rows.ItemsSource as IEnumerable<DeviceCard> ?? [];
    private IEnumerable<Recent> RecentCards => RecentRows.ItemsSource as IEnumerable<Recent> ?? [];

    private static CardTag TagFor(object item) =>
        (item is DeviceCard d ? d.Tag : ((Recent)item).Tag) ?? new CardTag();

    private bool InGroup(object item)
    {
        if (filterGroup == null) return true;
        var id = TagFor(item).Group;
        return filterGroup == Guid.Empty ? Groups.Name(id) == null : filterGroup == id;
    }

    private void RefreshSummary()
    {
        if (directory == null) return;
        var devices = directory.Devices;
        Summary.Text = !synced ? "正在取得最新狀態…" :
            favoritesOnly || filterGroup != null ? $"顯示 {Rows.Items.Count} 台  /  共 {devices.Length} 台" :
            $"{devices.Count(d => d.Online)} 台在線  /  共 {devices.Length} 台";
    }

    private void RefreshOrganizer(bool reload = false)
    {
        bool show = OnHome && invitation == null && ipDial == null && call == null && !EditingAccess;
        Organizer.Visibility = VisibleIf(show);
        if (!show) { RefreshSummary(); return; }
        if (reload || GroupFilter.ItemsSource == null)
        {
            updatingGroups = true;
            try
            {
                if (filterGroup is Guid id && id != Guid.Empty && Groups.Name(id) == null) filterGroup = null;
                var options = new List<GroupOption> { new(null, "全部分組"), new(Guid.Empty, "未分組") };
                options.AddRange(Groups.Names.OrderBy(g => g.Value).Select(g => new GroupOption(g.Key, g.Value)));
                GroupFilter.ItemsSource = options;
                GroupFilter.SelectedItem = options.Single(g => g.Id == filterGroup);
                GroupFilter.IsEnabled = ManageGroups.IsEnabled = !Groups.Unavailable;
            }
            finally { updatingGroups = false; }
        }

        // Only filter the view. Name lookup must still detect duplicate aliases
        // outside the selected group and must never silently pick a saved login.
        Predicate<object>? match = favoritesOnly || filterGroup != null
            ? card => InGroup(card) && (!favoritesOnly || TagFor(card).Favorite) : null;
        if (Rows.ItemsSource != null) Rows.Items.Filter = match;
        if (RecentRows.ItemsSource != null)
        {
            RecentRows.Items.Filter = match;
            RecentSection.Visibility = VisibleIf(RecentRows.Items.Count > 0);
        }
        RefreshSummary();
        var cards = ManagedCards.Cast<object>().Concat(RecentCards).ToArray();
        int stars = cards.Count(c => InGroup(c) && TagFor(c).Favorite);
        AllCards.Content = $"全部  {cards.Length}";
        Favorites.Content = $"★  我的最愛  {stars}";
        void Highlight(Button button, bool active)
        {
            if (active)
            {
                button.Background = (Brush)Resources["Blue"];
                button.Foreground = Brushes.White;
            }
            else
            {
                button.ClearValue(BackgroundProperty);
                button.ClearValue(ForegroundProperty);
            }
        }
        Highlight(AllCards, !favoritesOnly && filterGroup == null);
        Highlight(Favorites, favoritesOnly);
        FilterHint.Text = Groups.Unavailable ? "無法讀取分組，請確認本機檔案權限。仍可使用原有連線。" :
            favoritesOnly && stars == 0 ? "這裡還沒有我的最愛。按「全部」，再點卡片右上角的星號即可收藏。" :
            filterGroup != null && !cards.Any(InGroup) ? "此分組沒有裝置。按「全部」，從卡片的「⋮」選擇「移至分組」。" : "";
        FilterHint.Visibility = VisibleIf(FilterHint.Text.Length != 0);
    }

    private void SelectCards(object sender, RoutedEventArgs e)
    {
        favoritesOnly = sender == Favorites && !favoritesOnly;
        if (sender == AllCards) filterGroup = null;
        RefreshOrganizer(sender == AllCards);
    }

    private void SelectGroup(object sender, SelectionChangedEventArgs e)
    {
        if (updatingGroups || GroupFilter.SelectedItem is not GroupOption option) return;
        filterGroup = option.Id;
        RefreshOrganizer();
    }

    private void ShowGroups(object sender, RoutedEventArgs e)
    {
        var menu = GroupMenu();
        menu.PlacementTarget = ManageGroups;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    internal ContextMenu GroupMenu()
    {
        var menu = new ContextMenu { FontFamily = FontFamily, FontSize = 14, MinWidth = 160 };
        var create = new MenuItem { Header = "新增分組" };
        create.Click += (_, _) => BeginGroup(GroupAction.Create);
        menu.Items.Add(create);
        if (Groups.Names.Count == 0) return menu;
        foreach (var action in new[] { GroupAction.Rename, GroupAction.Remove })
        {
            var parent = new MenuItem { Header = action == GroupAction.Rename ? "重新命名分組" : "刪除分組" };
            foreach (var (id, name) in Groups.Names.OrderBy(g => g.Value))
            {
                var choice = new MenuItem { Header = name };
                choice.Click += (_, _) => BeginGroup(action, id);
                parent.Items.Add(choice);
            }
            menu.Items.Add(parent);
        }
        return menu;
    }

    private void AddOrganization(ContextMenu menu, object item)
    {
        var tag = TagFor(item);
        var star = new MenuItem { Header = tag.Favorite ? "從我的最愛移除" : "加入我的最愛" };
        star.Click += (_, _) => Organize(item, toggle: true);
        menu.Items.Add(star);
        var parent = new MenuItem { Header = "移至分組", IsEnabled = !Groups.Unavailable };
        void Choice(Guid? id, string name)
        {
            var option = new MenuItem { Header = name, IsChecked = id == tag.Group || id == null && Groups.Name(tag.Group) == null };
            option.Click += (_, _) => Organize(item, group: id);
            parent.Items.Add(option);
        }
        Choice(null, "未分組");
        foreach (var (id, name) in Groups.Names.OrderBy(g => g.Value)) Choice(id, name);
        parent.Items.Add(new Separator());
        var create = new MenuItem { Header = "新增分組" };
        create.Click += (_, _) => BeginGroup(GroupAction.Create, item: item);
        parent.Items.Add(create);
        menu.Items.Add(parent);
        menu.Items.Add(new Separator());
    }

    private void StarClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        Organize(((Button)sender).DataContext, toggle: true);
    }

    private void Organize(object item, bool toggle = false, Guid? group = null)
    {
        try
        {
            if (group != null && Groups.Name(group) == null) throw new ClientError("分組已不存在。");
            CardTag Change(CardTag? old)
            {
                var tag = old ?? new CardTag();
                if (tag.Group != null && Groups.Name(tag.Group) == null && !Groups.Unavailable) tag = tag with { Group = null };
                return toggle ? tag with { Favorite = !tag.Favorite } : tag with { Group = group };
            }
            if (item is DeviceCard card && !StandaloneHome && target != null && directory != null &&
                directory.Devices.Any(d => d.Id == card.Device.Id))
            {
                var tags = new Dictionary<Guid, CardTag>(target.DeviceTags ?? []);
                foreach (var id in tags.Keys.Where(id => directory.Devices.All(d => d.Id != id)).ToArray()) tags.Remove(id);
                var tag = Change(tags.GetValueOrDefault(card.Device.Id));
                if (tag.Saved) tags[card.Device.Id] = tag;
                else tags.Remove(card.Device.Id);
                var profile = target with { DeviceTags = tags.Count > 0 ? tags : null };
                store.Save(profile);
                saved = target = profile;
                RenderRows(directory.Devices);
            }
            else if (item is Recent recent && QuickIdentity.Recents.Items.FirstOrDefault(i =>
                i.Number == recent.Number && i.Pin == recent.Pin) is { } current)
            {
                QuickIdentity.Recents.Organize(current.Number, Change(current.Tag), Groups);
                RefreshRecent();
            }
            else throw new ClientError("這台電腦已從清單移除。");
            Notice();
        }
        catch (ClientError ex) { Notice(ex.Message, true); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Notice("無法儲存收藏或分組，請確認本機檔案寫入權限。", true);
        }
    }

    private void BeginGroup(GroupAction action, Guid? id = null, object? item = null)
    {
        if (busy || EditingDevice || !OnHome || call != null || invitation != null || ipDial != null) return;
        groupAction = action;
        editingGroup = id;
        groupTarget = item;
        var name = Groups.Name(id);
        GroupHeading.Text = action switch {
            GroupAction.Remove => $"確定刪除「{name}」？裝置會回到未分組，保留收藏和登入設定。",
            GroupAction.Rename => "重新命名分組",
            _ => item == null ? "新增分組" : "新增分組並移入此裝置"
        };
        GroupName.Visibility = VisibleIf(action != GroupAction.Remove);
        GroupName.Text = name ?? "";
        SaveGroupButton.Content = action == GroupAction.Remove ? "刪除分組" : "儲存";
        GroupEditor.Visibility = Visibility.Visible;
        if (action == GroupAction.Remove) CancelGroupButton.Focus();
        else { GroupName.Focus(); GroupName.SelectAll(); }
        Notice();
    }

    private void CloseGroupEditor()
    {
        editingGroup = null;
        groupTarget = null;
        GroupEditor.Visibility = Visibility.Collapsed;
        GroupName.Clear();
    }

    private void CancelGroup(object sender, RoutedEventArgs e) { CloseGroupEditor(); Notice(); }

    private void GroupEditorKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) CancelGroup(sender, e);
        else if (e.Key == Key.Enter && !e.IsRepeat && GroupName.IsKeyboardFocusWithin) SubmitGroup(sender, e);
        else return;
        e.Handled = true;
    }

    private void SubmitGroup(object sender, RoutedEventArgs e)
    {
        if (!GroupEditor.IsVisible) return;
        try
        {
            var item = groupTarget;
            Guid? assigned = null;
            if (groupAction == GroupAction.Remove) Groups.Remove(editingGroup!.Value);
            else assigned = Groups.Save(GroupName.Text, editingGroup);
            CloseGroupEditor();
            Notice();
            if (directory != null) RenderRows(directory.Devices);
            RefreshRecent();
            RefreshOrganizer(true);
            if (item != null) Organize(item, group: assigned);
        }
        catch (ClientError ex) { Notice(ex.Message, true); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Notice("無法更新分組，請確認本機檔案寫入權限。", true);
        }
    }
}
