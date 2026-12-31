using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using MyLink;
using Recent = MyLink.RecentConnections.Entry;

internal static partial class Program
{
    private static void Choose(ContextMenu menu, string parent, string? child = null)
    {
        MenuItem Option(ItemCollection items, string label) =>
            items.OfType<MenuItem>().Single(i => Equals(i.Header, label));
        var choice = Option(menu.Items, parent);
        if (child != null) choice = Option(choice.Items, child);
        Expect(choice.IsEnabled, "Disabled group action");
        choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    private static async Task TestGroups()
    {
        var root = Directory.CreateTempSubdirectory("MyLink-Groups-");
        string path = Path.Combine(root.FullName, "profile");
        var store = new ProfileStore(path);
        string history = path + ".assist.recent";
        const string address = "192.168.10.25:21120", number = "321654987";
        var pin = new string('A', 64);
        MainWindow Open()
        {
            var view = new MainWindow(store, _ => throw new Exception("Unexpected service"))
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -21000, Top = -21000, Opacity = 0, LocalNetworks = () => []
            };
            view.Show();
            view.StartHome(null);
            view.UpdateLayout();
            return view;
        }

        MainWindow? v = null;
        try
        {
            var id = Guid.NewGuid();
            var p = new Profile("https://home.example.workers.dev", Guid.NewGuid(), new string('a', 43), new string('b', 43));
            store.Save(p with { DeviceTags = new() { [id] = new(true, null) } });
            Expect(store.Read() is { } current && current.DeviceTags?[id].Favorite == true && current.Connection == p.Connection,
                "Local favorite affected management authorization");
            store.Companion.Features.Save(new FeatureState(false, true, null));
            var old = JsonSerializer.SerializeToUtf8Bytes(new[] { new {
                Number = address, Seen = DateTimeOffset.UtcNow, Password = true, Nickname = "講桌", Pin = pin
            } });
            File.WriteAllBytes(history, ProtectedData.Protect(old, null, DataProtectionScope.CurrentUser));
            v = Open();
            Recent First() => (Recent)v.RecentRows.Items[0];
            Expect(First() is { Title:"講桌", Favorite:false } && v.Organizer.IsVisible, "Old history failed");
            var star = FindVisual<Button>(v.RecentRows, b => b.Name == "Star")!;
            await Click(v, star);
            Expect(First().Favorite && v.RemoteWindow == null, "Star click started a connection");
            Choose(v.CardMenu(First()), "移至分組", "新增分組");
            v.GroupName.Text = "  六年級  ";
            await Click(v, v.SaveGroupButton);
            Expect(First().GroupTitle == "六年級" && First().Favorite, "Move to new group failed");
            Choose(v.GroupMenu(), "新增分組");
            v.GroupName.Text = "六年級";
            await Click(v, v.SaveGroupButton);
            Expect(v.GroupEditor.IsVisible && v.Message.Text.Contains("已使用"), "Duplicate group accepted");
            v.GroupName.Text = "  ";
            await Click(v, v.SaveGroupButton);
            Expect(v.GroupEditor.IsVisible, "Blank group accepted");
            v.GroupName.Text = "辦公室";
            await Click(v, v.SaveGroupButton);
            Choose(v.CardMenu(First()), "移至分組", "辦公室");
            Choose(v.GroupMenu(), "重新命名分組", "辦公室");
            v.GroupName.Text = "行政處室";
            await Click(v, v.SaveGroupButton);
            Expect(First().GroupTitle == "行政處室", "Rename lost card");
            Expect(ReferenceEquals(First(), v.QuickIdentity.Recents.Items.Single()), "Display replaced the saved host");
            v.UpdateLayout();
            Expect(FindVisual<TextBlock>(v.RecentRows, t => t.Text == "行政處室") != null, "Stale group name after rename");
            var group = First().Tag!.Group;
            v.Close();
            v = Open();
            Expect(First().Favorite && First().GroupTitle == "行政處室" && First().Pin == pin, "Lost state after restart");
            await Click(v, v.Favorites);
            Expect(v.RecentRows.Items.Count == 1, "Favorites empty");
            v.GroupFilter.SelectedIndex = 1;
            Expect(v.FilterHint.IsVisible && v.RecentRows.Items.Count == 0, "Ungrouped leaked assigned entry");
            v.GroupFilter.SelectedValue = group;
            Expect(v.RecentRows.Items.Count == 1, "Intersection lost favorite");
            Choose(v.GroupMenu(), "刪除分組", "行政處室");
            await Click(v, v.CancelGroupButton);
            Expect(First().GroupTitle == "行政處室", "Cancel deleted group");
            Choose(v.GroupMenu(), "刪除分組", "行政處室");
            await Click(v, v.SaveGroupButton);
            Expect(First().GroupTitle == null && First().Favorite && First().Nickname == "講桌", "Delete removed a device");
            Choose(v.GroupMenu(), "新增分組");
            v.GroupName.Text = "行政處室";
            await Click(v, v.SaveGroupButton);
            Expect(First().GroupTitle == null, "Recreated group revived membership");
            CardAction(v, First(), "從我的最愛移除");
            Expect(v.RecentRows.Items.Count == 0 && v.FilterHint.IsVisible, "Unstar left stale card");
            await Click(v, v.AllCards);
            Expect(!First().Favorite && First().Number == address, "Unstar removed history");
            Choose(v.CardMenu(First()), "移至分組", "六年級");
            Choose(v.CardMenu(First()), "移至分組", "未分組");
            Expect(First().GroupTitle == null, "Clear group failed");
            v.Close();
            v = null;
            var companion = store.Companion;
            var recents = companion.Recents;
            var groups = companion.Groups;
            recents.Organize(address, new(false, groups.Names.Single(g => g.Value == "六年級").Key), groups);
            recents.Connected(number, false, null);
            recents.Organize(number, new(true), groups);
            recents.Connected(address, true, null, pin, groups);
            for (int i = 0; i < 38; i++) recents.Connected((123456789 + i).ToString(), false, null, groups:groups);
            var result = store.Companion.Recents.Items;
            Expect(result.Count == 32 && result.Single(r => r.Number == number).Favorite &&
                result.Single(r => r.Number == address) is { Tag.Group:not null, Nickname:"講桌" }, "Saved history rotated out");
            recents.Remove(address);
            recents.Connected(address, true, null, pin, groups);
            Expect(recents.Items.First() is { Tag:null, Nickname:null }, "Removed address recovered local settings");
            Console.WriteLine("PASS favorites, group move/rename/delete, restart, old profile, filtering, 30+ saved history and removal");

            var grade = groups.Names.Single(g => g.Value == "六年級").Key;
            var full = Enumerable.Range(0, 230).Select(i => new Recent(
                (200000000 + i).ToString(), DateTimeOffset.UtcNow.AddMinutes(-i), false, null,
                Tag: i < 200 ? new CardTag(i % 2 == 0, grade) : null)).ToArray();
            File.WriteAllBytes(history, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(full),
                null, DataProtectionScope.CurrentUser));
            var limit = new RecentConnections(history);
            limit.Connected(number, false, null, groups: groups);
            Expect(limit.Items.Count == 230 && limit.Items.All(e => e.Number != full[^1].Number),
                "At capacity the oldest ordinary entry should rotate out");
            limit.Organize(full[1].Number, new(true, grade), groups);
            try
            {
                limit.Organize(number, new(true), groups);
                throw new Exception("Accepted a 201st saved card");
            }
            catch (ClientError ex) when (ex.Message.Contains("200")) { }
            Expect(new RecentConnections(history).Items.First() is { Tag: null }, "Rejected change reached disk");
            limit.Organize(full[0].Number, new(), groups);
            limit.Organize(number, new(true), groups);
            Expect(new RecentConnections(history).Items.First().Favorite, "Freeing a slot did not allow a new star");
            Console.WriteLine("PASS 200 saved cards plus 30 ordinary, shared quota, refusal and slot reuse");
        }
        finally { v?.Close(); root.Delete(true); }
    }
}
