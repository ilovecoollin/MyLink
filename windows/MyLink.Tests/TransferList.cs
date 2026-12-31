using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MyLink;

internal static partial class Program
{
    private static void TransferLayout()
    {
        var viewer = new DesktopWindow("教室電腦");
        viewer.EnableTransferList();
        viewer.AddTransfer(-1, "本週聯絡簿.docx", 1);
        viewer.AddTransfer(-2, "教學影片範例.mp4", 1);
        viewer.AddTransfer(3, "七年級自然科期末評量_參考答案及補充資料.pdf", 3);
        viewer.AddTransfer(4, "分組報告", 1);
        viewer.MarkTransfer(-1);
        Preview(viewer, "transfer-list-small", 420, 280);
        Preview(viewer, "transfer-list", 616, 480);
        Expect(viewer.TransferButtons.Count == 4 && viewer.ListVisible, "List layout failed");
        viewer.Close();
        Console.WriteLine("PASS transfer list layout");
    }

    private static async Task CheckTransferList(DesktopWindow viewer, TestClipboard local, TestClipboard remote,
        FakeSurface fake)
    {
        await Until(() => local.FilesCopied != null && viewer.ListButton.Visibility == Visibility.Visible, "Transfer list not negotiated");
        static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var temp = Directory.CreateTempSubdirectory("MyLink-Picks-");
        string Make(string dir, string name)
        {
            var path = Path.Combine(temp.CreateSubdirectory(dir).FullName, name);
            File.WriteAllText(path, dir + name);
            return path;
        }
        string one = Make("桌面", "講義一.docx"), two = Make("另一個磁碟", "講義二.pdf");
        string first = Make("本機桌面", "教學簡報.pptx"), last = Make("教材", "上課練習.txt");
        string a = local.Folder!, b = remote.Folder!;
        static bool Same(string folder, string path) =>
            File.ReadAllText(Path.Combine(folder, Path.GetFileName(path))) == File.ReadAllText(path);
        var rows = viewer.TransferButtons;
        async Task<int> Copy(bool fromRemote, string path)
        {
            var before = rows.Keys.ToArray();
            if (fromRemote)
            {
                fake.CopySelection = () => remote.Select(new(null, [path]));
                ClipboardChord(viewer, Key.C);
            }
            else local.CopyFiles(path);
            await Until(() => rows.Count == before.Length + 1, "Copy did not append to the list");
            int id = rows.Keys.Except(before).Single();
            var label = rows[id].ToolTip?.ToString() ?? "";
            Expect((id < 0) == fromRemote && label.Contains(Path.GetFileName(path)) &&
                !label.Contains(temp.FullName) && viewer.ListVisible, "Wrong list row or source path exposed");
            return id;
        }
        try
        {
            Press(viewer.ClearTransfers);
            int r1 = await Copy(true, one), r2 = await Copy(true, two);
            int l1 = await Copy(false, first), l2 = await Copy(false, last);
            Expect(!Directory.Exists(a) && !Directory.Exists(b) && local.PasteHere == null,
                "Received files before a paste");
            Press(viewer.ListButton);
            Expect(!viewer.ListVisible, "Cannot collapse list");
            Press(viewer.ListButton);
            Expect(viewer.ListVisible && rows.Count == 4, "Lost list while collapsed");
            Press(rows[r1]);
            local.PasteLocal();
            await Until(() => viewer.PasteMessage.StartsWith("已存到本機"), "Failed to choose older remote item");
            Expect(rows.Count == 3 && !rows.ContainsKey(r1) && Same(a, one) &&
                Directory.GetFileSystemEntries(a).Length == 1, "Unselected remote file sent");
            Press(rows[l1]);
            ClipboardChord(viewer, Key.V);
            await Until(() => viewer.PasteMessage.StartsWith("已存到遠端"), "Failed to choose older local item");
            Expect(rows.Count == 2 && !rows.ContainsKey(l1) && Same(b, first) &&
                Directory.GetFileSystemEntries(b).Length == 1, "Unselected local file sent");
            Press(rows[l2]);
            ClipboardChord(viewer, Key.V);
            await Until(() => rows.Count == 1, "Lost second local selection");
            Press(rows[r2]);
            local.PasteLocal();
            await Until(() => viewer.PasteMessage.StartsWith("已存到本機"), "Lost second remote selection");
            Expect(!viewer.ListVisible && rows.Count == 0 && Same(a, two) && Same(b, last), "Wrong file order");

            int stale = await Copy(true, one);
            File.AppendAllText(one, " changed");
            Press(rows[stale]);
            local.PasteLocal();
            await Until(() => viewer.PasteMessage.Contains("來源已變更"), "Changed source sent");
            Expect(Directory.GetFileSystemEntries(a).Length == 2, "Sent a changed item");
            await Copy(true, two);
            await Copy(false, first);
            viewer.LocalPaste.IsChecked = false;
            Expect(local.FilesCopied == null && rows.Count == 1 && rows.Keys.Single() < 0, "Local opt-out failed");
            viewer.LocalPaste.IsChecked = true;
            Press(rows.Values.Single());
            Press(viewer.ClearTransfers);
            Expect(!viewer.ListVisible && rows.Count == 0 && local.PasteHere == null, "List clear did not disarm");
            Console.WriteLine($"PASS bidirectional transfer list, independent order, folder choice, source change, opt-out, clear, direct={viewer.Direct}");
        }
        finally
        {
            fake.CopySelection = null;
            local.Cleanup();
            remote.Cleanup();
            temp.Delete(true);
        }
    }
}
