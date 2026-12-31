using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MyLink;

internal static partial class Program
{
    private static async Task LargePaste(MainWindow viewer, MainWindow host, FakeSurface surface,
        Action reconnect, string dir)
    {
        var a = (TestClipboard)viewer.PasteBoard;
        var b = (TestClipboard)host.PasteBoard;
        const long length = 2L * 1024 * 1024 * 1024 + 393_173;
        var source = Directory.CreateDirectory(Path.Combine(dir, "跨網段 測試"));
        string data = Path.Combine(source.FullName, "大型檔案.bin");
        var expected = await Task.Run(() =>
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var file = File.Create(data);
            byte[] buffer = new byte[2 * 1024 * 1024];
            var random = new Random(38);
            while (file.Position < length)
            {
                int n = (int)Math.Min(length - file.Position, buffer.Length);
                random.NextBytes(buffer.AsSpan(0,n));
                hash.AppendData(buffer, 0, n);
                file.Write(buffer, 0, n);
            }
            return hash.GetHashAndReset();
        });
        var nested = Directory.CreateDirectory(Path.Combine(source.FullName, "作業"));
        for (int i = 0; i < 140; i++) File.WriteAllText(Path.Combine(nested.FullName, $"{i}.txt"), i.ToString());
        string note = Path.Combine(dir, "第一筆.txt");
        File.WriteAllText(note, "start");
        async Task SelectBatch(DesktopWindow window, string tree, bool reverse)
        {
            void Copy(string path)
            {
                if (reverse)
                {
                    surface.CopySelection = () => b.Select(new(null, [path]));
                    ClipboardChord(window, Key.C);
                }
                else a.CopyFiles(path);
            }
            Copy(reverse ? Path.Combine(b.Folder!, Path.GetFileName(note)) : note);
            await Until(() => window.TransferButtons.Count == 1, "First item not queued");
            Copy(tree);
            await Until(() => window.TransferButtons.Count == 2, "Tree not queued");
            var all = reverse ? window.AllToLocal : window.AllToRemote;
            all.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Expect(window.TransferOrder.Count == 2, "Missing batch");
        }
        try
        {
            await Until(() => viewer.RemoteWindow?.CenterEnabled == true, "No center capability");
            await SelectBatch(viewer.RemoteWindow!, source.FullName, false);
            int writes = b.Writes;
            var window = viewer.RemoteWindow!;
            var timer = Stopwatch.StartNew();
            ClipboardChord(window, Key.V);
            await Until(() => window.PasteMessage.Contains("MiB/s") && window.PasteMessage.Contains("剩餘"),
                "No speed or ETA", 600);
            int before = surface.Inputs.Count(i => i.Action == DesktopAction.Wheel);
            var image = FindVisual<Image>(window, i => i.Source != null)!;
            long inputAt = timer.ElapsedMilliseconds;
            image.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.MouseWheelEvent });
            await Until(() => surface.Inputs.Count(i => i.Action == DesktopAction.Wheel) > before, "Input stalled");
            Console.WriteLine($"PASS wheel during transfer observed within {timer.ElapsedMilliseconds-inputAt} ms (50 ms polling)");
            await Task.Delay(500);
            int active = window.Jobs.Single();
            void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Press(window.JobButton(active));
            await Until(() => !window.CancelPaste.IsVisible && (string)window.JobButton(active).Content == "繼續" &&
                Directory.GetDirectories(b.Folder!, ".MyLink-*.partial").Any(p => !PasteTree.Active(p)), "Pause failed");
            Expect(File.ReadAllText(Path.Combine(b.Folder!, Path.GetFileName(note))) == "start", "First row hidden until whole batch ends");
            Press(window.JobButton(active));
            await Until(() => window.PasteMessage.StartsWith("續傳") && window.PasteMessage.Contains('%'),
                "No resumed progress after pause", 600);
            Console.WriteLine("PASS first row available, second paused and resumed independently");
            await Task.Delay(500);
            Console.WriteLine("Before disconnect: " + window.PasteMessage);
            viewer.DropLocalRoute();
            await Until(() => viewer.RemoteWindow == null && !host.HostControlsAvailable, "Drop failed");
            await Until(() => Directory.Exists(b.Folder) && Directory.GetDirectories(b.Folder, ".MyLink-*.partial")
                .Any(p => !PasteTree.Active(p)), "Missing interrupted batch");
            string pending = Directory.GetDirectories(b.Folder!, ".MyLink-*.partial").Single();
            long offset = Directory.GetFiles(pending).Sum(f => new FileInfo(f).Length);
            Expect(offset > 0 && offset < length && b.Writes == writes, "Partial published");
            Expect(Directory.GetFiles(b.Cache).Single().EndsWith(".resume") &&
                Directory.GetDirectories(b.Cache).Length == 0 && !Directory.Exists(Path.Combine(b.Folder!,source.Name)),
                "Unexpected cache or partial folder");
            Console.WriteLine($"Retained {offset} bytes");
            reconnect();
            await Until(() => viewer.RemoteWindow?.ContinueQueue.IsVisible == true, "Reconnect failed", 300);
            window = viewer.RemoteWindow!;
            await Task.Delay(500);
            Expect(window.Jobs.SequenceEqual([active]) && !PasteTree.Active(pending), "Resume lacked user action");
            timer.Restart();
            Press(window.ContinueQueue);
            await Until(() => window.PasteMessage.StartsWith("續傳") && window.PasteMessage.Contains('%'),
                "No resumed transfer", 600);
            Expect(window.PasteMessage.Contains("第 2/2 筆"), "Missing resumed progress within batch");
            Console.WriteLine("Resumed: " + window.PasteMessage);
            await Until(() => b.Writes > writes || viewer.RemoteWindow == null ||
                (!window.CancelPaste.IsVisible && !window.PasteMessage.Contains("等待")), "Large transfer timeout", 6000);
            timer.Stop();
            Expect(b.Writes == writes && window.PasteMessage.Contains("已存到遠端") && File.ReadAllText(Path.Combine(b.Folder!, Path.GetFileName(note))) == "start", "Large paste failed: " + window.PasteMessage);
            var dest = Path.Combine(b.Folder!, source.Name);
            var file = Path.Combine(dest, Path.GetFileName(data));
            var actual = await Task.Run(() =>
            {
                using var stream = File.OpenRead(file);
                return SHA256.HashData(stream);
            });
            Expect(actual.SequenceEqual(expected) && new FileInfo(file).Length == length &&
                !Directory.Exists(pending) && Directory.GetFiles(Path.Combine(dest, "作業")).Length == 140,
                "Corrupt, incomplete or retained staging files");
            Console.WriteLine($"PASS {length} bytes SHA256, 140 siblings, disconnect and resume, " +
                $"{(length-offset)/timer.Elapsed.TotalSeconds/1048576:F2} MiB/s including prefix verification");

            int localWrites = a.Writes;
            await SelectBatch(window, dest, true);
            await Task.Delay(500);
            Expect(!Directory.Exists(a.Folder) && !Directory.Exists(a.Cache), "Read before paste");
            a.PasteLocal();
            await Until(() => window.PasteMessage.Contains("MiB/s"), "Missing reverse progress", 600);
            viewer.DropLocalRoute();
            await Until(() => viewer.RemoteWindow == null && !host.HostControlsAvailable, "Reverse drop failed");
            await Until(() => Directory.Exists(a.Folder) && Directory.GetDirectories(a.Folder, ".MyLink-*.partial")
                .Any(p => !PasteTree.Active(p)), "Missing reverse checkpoint");
            Expect(a.Writes == localWrites, "Published partial reverse tree");
            long reverseOffset = Directory.GetFiles(Directory.GetDirectories(a.Folder!, ".MyLink-*.partial").Single())
                .Sum(f => new FileInfo(f).Length);
            Console.WriteLine($"Reverse retained {reverseOffset} bytes");
            reconnect();
            await Until(() => viewer.RemoteWindow?.ContinueQueue.IsVisible == true, "Reverse reconnect failed", 300);
            window = viewer.RemoteWindow!;
            Expect(window.Jobs.Count == 1 && !window.CancelPaste.IsVisible, "Reverse restored completed file");
            timer.Restart();
            Press(window.ContinueQueue);
            await Until(() => window.PasteMessage.StartsWith("續傳") && window.PasteMessage.Contains('%'),
                "Reverse transfer restarted", 600);
            await Until(() => a.Writes > localWrites || viewer.RemoteWindow == null ||
                !window.CancelPaste.IsVisible, "Reverse transfer timeout", 6000);
            timer.Stop();
            Console.WriteLine($"Reverse {(length-reverseOffset)/timer.Elapsed.TotalSeconds/1048576:F2} MiB/s including prefix verification");
            Expect(a.Writes == localWrites && window.PasteMessage.Contains("已存到本機") && File.ReadAllText(Path.Combine(a.Folder!, Path.GetFileName(note))) == "start" &&
                !Directory.EnumerateFileSystemEntries(a.Cache).Any() && !Directory.EnumerateFileSystemEntries(b.Cache).Any(), "Reverse paste failed: " + window.PasteMessage);
            var back = Path.Combine(a.Folder!, source.Name, Path.GetFileName(data));
            var backHash = await Task.Run(() =>
            {
                using var stream = File.OpenRead(back);
                return SHA256.HashData(stream);
            });
            Expect(backHash.SequenceEqual(expected) && Directory.GetFiles(a.Folder!, "第一筆*.txt").Length == 1 &&
                Directory.GetFiles(b.Folder!, "第一筆*.txt").Length == 1, "Damaged tree or repeated completed row");
            Console.WriteLine("PASS reverse large folder after reconnect and one click resume, no duplicate payload");
            foreach (bool reverse in new[] { false, true })
            {
                var board = reverse ? a : b;
                if (reverse)
                {
                    surface.CopySelection = () => b.Select(new(null, [file]));
                    ClipboardChord(window, Key.C);
                }
                else a.CopyFiles(data);
                await Until(() => window.TransferOrder.Count == 1, "No item to test paused cancellation");
                if (reverse) a.PasteLocal();
                else ClipboardChord(window, Key.V);
                await Until(() => window.PasteMessage.Contains("MiB/s") && window.Jobs.Count == 1, "Transfer did not start");
                int row = window.Jobs.Single();
                Press(window.JobButton(row));
                await Until(() => !window.CancelPaste.IsVisible &&
                    Directory.GetDirectories(board.Folder!, ".MyLink-*.partial").Any(p => !PasteTree.Active(p)),
                    "Inactive partial missing");
                Press(window.RemoveButton(row));
                await Until(() => window.Jobs.Count == 0 && !Directory.EnumerateFileSystemEntries(board.Cache).Any() &&
                    Directory.GetDirectories(board.Folder!, ".MyLink-*.partial").Length == 0,
                    "Cancelling a paused transfer left a partial on disk");
                Expect(File.Exists(data) && File.Exists(file) && File.Exists(back) &&
                    !File.Exists(Path.Combine(board.Folder!, Path.GetFileName(data))), "Cancellation published or removed a file");
            }
            Console.WriteLine("PASS both directions cancel paused large files, clear receipts and keep originals");
        }
        finally
        {
            surface.CopySelection = null;
            a.Cleanup();
            b.Cleanup();
        }
    }
}
