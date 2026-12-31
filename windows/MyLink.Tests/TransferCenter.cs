using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MyLink;

internal static partial class Program
{
    private static async Task CheckTransferSwitch(MainWindow viewer, MainWindow host, DesktopWindow remote, string dir)
    {
        var board = (TestClipboard)host.PasteBoard;
        string source = Path.Combine(dir, "切換路徑.bin");
        byte[] bytes = new byte[24 * 1024 * 1024 + 357];
        new Random(43).NextBytes(bytes);
        File.WriteAllBytes(source, bytes);
        ((TestClipboard)viewer.PasteBoard).CopyFiles(source);
        await Until(() => remote.TransferOrder.Count == 1, "Missing switch test source");
        ClipboardChord(remote, Key.V, true);
        await Until(() => remote.Jobs.Count == 1 && remote.PasteMessage.Contains('%') &&
            // The destination folder is created before the first data packet.
            // Interrupt only once the receiver has opened the actual partial file.
            Directory.Exists(board.Folder) && Directory.EnumerateDirectories(board.Folder!, ".MyLink-*.partial")
                .Any(folder => Directory.EnumerateFiles(folder, "*.part").Any()),
            "Transfer not active during route test");
        viewer.DropLocalRoute();
        try
        {
            await Until(() => !remote.Direct && remote.PasteMessage.StartsWith("續傳") && remote.PasteMessage.Contains('%'),
                "Relay did not preserve direct progress", 100);
            Console.WriteLine("Transfer after switch: " + remote.PasteMessage);
        }
        catch
        {
            Console.WriteLine($"Direct={remote.Direct}, open={viewer.RemoteWindow != null}, jobs={remote.Jobs.Count}, {remote.PasteMessage}");
            throw;
        }
    }

    private static async Task CheckCenter(DesktopWindow viewer, TestClipboard local, TestClipboard remote,
        Func<bool,string,Task<int>> copy, Func<string,string,string> make)
    {
        Expect(viewer.CenterEnabled, "Center handshake failed");
        static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        foreach (bool reverse in new[] { true, false })
        {
            var target = reverse ? local : remote;
            var dest = target.Folder!;
            string path = make("待重試", "需重試.txt");
            int locked = await copy(reverse, path);
            int first = await copy(reverse, make("甲", "先完成.txt"));
            int second = await copy(reverse, make("乙", "待暫停.txt"));
            int cancel = await copy(reverse, make("丙", "應取消.txt"));
            int other = await copy(!reverse, make("反向", "別的方向.txt"));
            Press(reverse ? viewer.AllToLocal : viewer.AllToRemote);
            viewer.MoveRow(second, first);
            viewer.MoveRow(first, other);
            Expect(viewer.TransferOrder.SequenceEqual([locked, second, first, cancel]), "Invalid initial drag");
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                if (reverse) local.PasteLocal();
                else ClipboardChord(viewer, Key.V, true);
                Expect(viewer.Jobs.Count == 4, "Missing pending jobs");
                viewer.MoveRow(first, second);
                Expect(viewer.Jobs.SequenceEqual([locked, first, second, cancel]), "Cannot reorder pending jobs");
                Press(viewer.JobButton(second));
                Press(viewer.RemoveButton(cancel));
                await Until(() => viewer.Jobs.Count == 2 && !viewer.CancelPaste.IsVisible, "Other job blocked by failed row");
                Expect(File.Exists(Path.Combine(dest, "先完成.txt")) &&
                    (string)viewer.JobButton(locked).Content == "重試" &&
                    (string)viewer.JobButton(second).Content == "繼續" &&
                    !File.Exists(Path.Combine(dest, "應取消.txt")) &&
                    !File.Exists(Path.Combine(dest, "待暫停.txt")), "Incorrect independent state");
            }
            target.Target = 0; // Reuse the original directory after the foreground changes.
            Press(viewer.JobButton(locked));
            await Until(() => viewer.Jobs.Count == 1 && !viewer.CancelPaste.IsVisible, "Retry failed");
            Press(viewer.JobButton(second));
            await Until(() => viewer.Jobs.Count == 0 && !viewer.CancelPaste.IsVisible, "Resume failed");
            target.Target = 123;
            Expect(viewer.TransferButtons.Keys.SequenceEqual([other]) &&
                File.ReadAllText(Path.Combine(dest, "需重試.txt")) == File.ReadAllText(path) &&
                Directory.GetFiles(dest, "先完成*.txt").Length == 1 &&
                File.Exists(Path.Combine(dest, "待暫停.txt")), "Retry duplicated a completed row or lost destination");
            Press(viewer.ClearTransfers);
        }
        Console.WriteLine($"PASS two-way drag, failed row isolation, pause, cancel, retry and pinned destination, direct={viewer.Direct}");
    }
}
