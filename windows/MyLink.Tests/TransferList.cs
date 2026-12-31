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
        viewer.EnableCenter();
        viewer.AddTransfer(-1, "本週聯絡簿.docx", 1);
        viewer.AddTransfer(-2, "教學影片範例.mp4", 1);
        viewer.AddTransfer(3, "七年級自然科期末評量_參考答案及補充資料.pdf", 3);
        viewer.AddTransfer(4, "分組報告", 1);
        viewer.ChooseTransfer = viewer.MarkTransfer;
        viewer.CustomOrder.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        viewer.MarkTransfer([-1, -2]);
        Preview(viewer, "transfer-list-small", 420, 280);
        Preview(viewer, "transfer-list", 616, 480);
        Expect(viewer.TransferButtons.Count == 4 && viewer.ListVisible, "List layout failed");
        viewer.ClearTransferRows();
        viewer.AddTransfer(-1, "講義.pdf", 1);
        viewer.AddTransfer(-2, "教學影片.mp4", 1);
        viewer.AddTransfer(-3, "作業", 1);
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void PreviewOrder(string name, params int[] order)
        {
            Expect(viewer.TransferOrder.SequenceEqual(order), "Incorrect preview order");
            var root = (FrameworkElement)viewer.Content;
            root.Measure(new Size(616, 480));
            root.Arrange(new Rect(0, 0, 616, 480));
            root.UpdateLayout();
            var panel = FindVisual<Border>(root, b => b.Child is DockPanel && viewer.CustomOrder.IsDescendantOf(b))!;
            var p = panel.TranslatePoint(new Point(), root);
            SavePreview(root, root.RenderSize, name, new Int32Rect((int)p.X - 12, (int)p.Y - 12,
                (int)panel.ActualWidth + 24, (int)panel.ActualHeight + 24));
        }
        Click(viewer.AllToLocal);
        PreviewOrder("transfer-all", -1, -2, -3);
        Click(viewer.CustomOrder);
        Click(viewer.TransferButtons[-3]);
        Click(viewer.TransferButtons[-1]);
        PreviewOrder("transfer-order", -3, -1);
        Click(viewer.CustomOrder);
        Click(viewer.TransferButtons[-2]);
        Expect(viewer.TransferOrder.SequenceEqual([-2]), "Cannot return to single transfer");
        viewer.MoveRow(-1, -3);
        Expect(viewer.TransferOrder.SequenceEqual([-1, -3, -2]), "Drag did not follow visual order");
        viewer.ShowQueue(false, [-1, -3, -2], 1);
        viewer.DisplayJob(-1, 2, "傳送中", "暫停");
        viewer.DisplayJob(-3, 3, "已暫停", "繼續");
        viewer.DisplayJob(-2, 4, "傳送失敗", "重試");
        viewer.JobProgress(-1, 64);
        viewer.JobProgress(-3, 28);
        PreviewOrder("transfer-center");
        viewer.ShowQueue(true, [-3, -2], 2);
        Expect(viewer.ContinueQueue.Visibility == Visibility.Visible, "Resume button missing");
        viewer.Close();
        var pacing = new PastePacing(true, 1000);
        for (int i = 0; i < 12; i++) pacing.Acknowledged();
        Expect(pacing.Window == 7, "Idle direct window");
        pacing.Sample(550, 520, 0, 1);
        Expect(pacing.Interactive && pacing.Window == 1 && pacing.GiveWay(128 * 1024), "Input must take priority");
        pacing.Sample(1200, 520, 0, 50);
        pacing.Acknowledged();
        Expect(pacing.Window == 1, "Slow write ignored");
        pacing.Sample(2100, 520, 0, 1);
        pacing.Acknowledged();
        Expect(pacing.Window == 2 && !pacing.Interactive, "Slow start recovery");
        pacing.Sample(2400, 520, 3000, 1);
        Expect(pacing.Window == 1, "Video pressure ignored");
        var relay = new PastePacing(false, 1000);
        relay.Acknowledged();
        Expect(relay.Window == 1, "Relay queue unbounded");
        var request = PasteWire.BatchRequest([-4, -7, -2]);
        Expect(PasteWire.BatchIds(request, 32)?.SequenceEqual([-4, -7, -2]) == true &&
            PasteWire.BatchIds(request[..^1], 32) == null && PasteWire.BatchIds(request, 2) == null &&
            PasteWire.BatchIds(PasteWire.BatchRequest([-4, -4]), 32) == null &&
            PasteWire.BatchIds(PasteWire.BatchRequest([-4, 4]), 32) == null &&
            PasteWire.BatchIds(PasteWire.BatchRequest([-4, 0]), 32) == null &&
            PasteWire.BatchIds(PasteWire.BatchRequest([-4]), 32) == null, "Invalid ordered pull accepted");
        var full = Enumerable.Range(1, 32).Select(n => -n).ToArray();
        Expect(PasteWire.BatchIds(PasteWire.BatchRequest(full), 32)?.SequenceEqual(full) == true &&
            PasteWire.BatchIds(PasteWire.BatchRequest([.. full, -33]), 32) == null, "Wrong batch limit");
        Expect(PastePlace.Numbered(".env", false, 2) == ".env (2)" &&
            PastePlace.Numbered("教案.v2", true, 3) == "教案.v2 (3)" &&
            PastePlace.Numbered("教案.docx", false, 4) == "教案 (4).docx", "Unexpected conflict suffix");
        Console.WriteLine("PASS transfer list layout, 32-item boundary, suffixes, invalid IDs, duplicates and malformed batches");
    }

    private static async Task CheckBatch(DesktopWindow viewer, TestClipboard local, TestClipboard remote,
        Func<bool,string,Task<int>> copy, Func<string,string,string> make)
    {
        static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var rows = viewer.TransferButtons;
        void Select(int key) => Press(rows[key]);
        void Order(params int[] ids) => Expect(viewer.TransferOrder.SequenceEqual(ids), "Unexpected batch order");
        void Paste(bool fromRemote)
        {
            if (fromRemote) local.PasteLocal();
            else ClipboardChord(viewer, Key.V, true);
        }
        foreach (bool fromRemote in new[] { true, false })
        {
            string dest = (fromRemote ? local : remote).Folder!;
            string[] paths = Enumerable.Range(1, 3).Select(n => make("來源" + n, "同名.txt")).ToArray();
            string folder = Path.GetDirectoryName(make("教材", "上課作業.txt"))!;
            int first = await copy(fromRemote, paths[0]);
            int second = await copy(fromRemote, paths[1]);
            int third = await copy(fromRemote, paths[2]);
            int other = await copy(!fromRemote, paths[0]);
            Press(viewer.CustomOrder);
            Order();
            Select(third);
            Select(first);
            Select(other); // Never combine directions.
            Order(third, first);
            Select(third);
            Order(first);
            Select(first);
            Select(third);
            Select(first);
            Order(third, first);
            Expect(!File.Exists(Path.Combine(dest, "同名.txt")), "File sent before paste");
            var board = fromRemote ? local : remote;
            board.Target = 0;
            Paste(fromRemote);
            await Until(() => viewer.PasteMessage.Contains("空白處"), "Accepted invalid batch destination");
            Order(third, first);
            board.Target = 123;
            Paste(fromRemote);
            await Until(() => viewer.PasteMessage.StartsWith("已依序傳送 2 筆"), "Custom order failed");
            Expect(File.ReadAllText(Path.Combine(dest, "同名.txt")) == File.ReadAllText(paths[2]) &&
                File.ReadAllText(Path.Combine(dest, "同名 (2).txt")) == File.ReadAllText(paths[0]) &&
                rows.Count == 2 && rows.ContainsKey(second) && rows.ContainsKey(other), "Wrong file order or selection");
            int folderId = await copy(fromRemote, folder);
            int another = await copy(fromRemote, make("其餘", "最後一份.txt"));
            Press(fromRemote ? viewer.AllToLocal : viewer.AllToRemote);
            Order(second, folderId, another);
            Paste(fromRemote);
            await Until(() => viewer.PasteMessage.StartsWith("已依序傳送 3 筆"), "Send all failed");
            Expect(File.ReadAllText(Path.Combine(dest, "同名 (3).txt")) == File.ReadAllText(paths[1]) &&
                SameFile(dest, "教材/上課作業.txt", "教材上課作業.txt") && SameFile(dest, "最後一份.txt", "其餘最後一份.txt") &&
                rows.Keys.SequenceEqual([other]), "Sent wrong group, lost folder or overwrote destination");
            Press(viewer.ClearTransfers);
            Expect(local.PasteHere == null && rows.Count == 0, "Batch cleanup failed");
        }
        static bool SameFile(string dir, string name, string expected) => File.ReadAllText(Path.Combine(dir, name)) == expected;
        Console.WriteLine($"PASS both batch directions, custom order, single paste, all, invalid target, mixed directions, duplicate names and folders, direct={viewer.Direct}");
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
            try { await Until(() => rows.Count == before.Length + 1, "Copy did not append to the list"); }
            catch (TimeoutException e)
            {
                throw new TimeoutException($"Copy fromRemote={fromRemote}, count={rows.Count}, prior={before.Length}, status={viewer.PasteMessage}", e);
            }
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
            await CheckBatch(viewer, local, remote, Copy, Make);
            await CheckCenter(viewer, local, remote, Copy, Make);

            // A multi-selection is one row even in a full queue. Metadata reads
            // may finish out of order, so compare the resulting files as well.
            if (viewer.Direct)
            {
                local.CopyFiles(Make("素材", "第一張.png"), Make("素材", "第二張.png"));
                await Until(() => rows.Count == 1, "Multi-selection missing");
                for (int i = 1; i <= 31; i++) local.CopyFiles(Make($"組{i}", "聯絡簿.txt"));
                await Until(() => rows.Count == 32, "Queue did not fill");
                Press(viewer.AllToRemote);
                Expect(viewer.TransferOrder.Count == 32 && viewer.TransferOrder.SequenceEqual(rows.Keys.Order()),
                    "Batch order depends on async metadata read completion");
                ClipboardChord(viewer, Key.V);
                await Until(() => viewer.PasteMessage.StartsWith("已依序傳送 32 筆"), "Full queue failed");
                Expect(rows.Count == 0 && File.Exists(Path.Combine(b, "第一張.png")) &&
                    File.Exists(Path.Combine(b, "第二張.png")), "Multi-selection split or dropped");
                for (int i = 1; i <= 31; i++)
                {
                    string name = i == 1 ? "聯絡簿.txt" : $"聯絡簿 ({i}).txt";
                    Expect(File.ReadAllText(Path.Combine(b, name)) == $"組{i}聯絡簿.txt", "Mismatched batch member");
                }
                Console.WriteLine("PASS one paste for 32 rows, 33 files and 31 matching names");
            }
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
