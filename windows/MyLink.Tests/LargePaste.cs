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
        try
        {
            await Until(() => viewer.RemoteWindow?.TreeEnabled == true, "No tree capability");
            a.Write(new(null, [source.FullName]));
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
            await Task.Delay(1000);
            Console.WriteLine("Before disconnect: " + window.PasteMessage);
            viewer.DropLocalRoute();
            await Until(() => viewer.RemoteWindow == null && !host.HostControlsAvailable, "Drop failed");
            await Until(() => Directory.Exists(b.Cache) && Directory.GetDirectories(b.Cache, "partial-*")
                .Any(p => !PasteTree.Active(p)), "Missing interrupted batch");
            string pending = Directory.GetDirectories(b.Cache, "partial-*").Single();
            long offset = Directory.GetFiles(pending).Sum(f => new FileInfo(f).Length);
            Expect(offset > 0 && offset < length && b.Writes == writes, "Partial published");
            Console.WriteLine($"Retained {offset} bytes");
            reconnect();
            await Until(() => viewer.RemoteWindow?.TreeEnabled == true, "Reconnect failed", 300);
            window = viewer.RemoteWindow!;
            a.Write(new(null, [source.FullName]));
            timer.Restart();
            ClipboardChord(window, Key.V);
            await Until(() => window.PasteMessage.StartsWith("續傳") && window.PasteMessage.Contains('%'),
                "No resumed transfer", 600);
            Console.WriteLine("Resumed: " + window.PasteMessage);
            await Until(() => b.Writes > writes || viewer.RemoteWindow == null ||
                (!window.CancelPaste.IsVisible && !window.PasteMessage.Contains("等待")), "Large transfer timeout", 6000);
            timer.Stop();
            Expect(b.Writes == writes + 1, "Large paste failed: " + window.PasteMessage);
            var dest = b.Value.Files.Single();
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
            surface.CopySelection = () => b.Select(new(null, [dest]));
            ClipboardChord(window, Key.C);
            await Until(() => window.PasteMessage.Contains("MiB/s"), "Missing reverse progress", 600);
            viewer.DropLocalRoute();
            await Until(() => viewer.RemoteWindow == null && !host.HostControlsAvailable, "Reverse drop failed");
            await Until(() => Directory.Exists(a.Cache) && Directory.GetDirectories(a.Cache, "partial-*")
                .Any(p => !PasteTree.Active(p)), "Missing reverse checkpoint");
            Expect(a.Writes == localWrites, "Published partial reverse tree");
            long reverseOffset = Directory.GetFiles(Directory.GetDirectories(a.Cache, "partial-*").Single())
                .Sum(f => new FileInfo(f).Length);
            Console.WriteLine($"Reverse retained {reverseOffset} bytes");
            reconnect();
            await Until(() => viewer.RemoteWindow?.TreeEnabled == true, "Reverse reconnect failed", 300);
            window = viewer.RemoteWindow!;
            timer.Restart();
            ClipboardChord(window, Key.C);
            await Until(() => window.PasteMessage.StartsWith("續傳") && window.PasteMessage.Contains('%'),
                "Reverse transfer restarted", 600);
            await Until(() => a.Writes > localWrites || viewer.RemoteWindow == null ||
                !window.CancelPaste.IsVisible, "Reverse transfer timeout", 6000);
            timer.Stop();
            Console.WriteLine($"Reverse {(length-reverseOffset)/timer.Elapsed.TotalSeconds/1048576:F2} MiB/s including prefix verification");
            Expect(a.Writes == localWrites+1, "Reverse paste failed: " + window.PasteMessage);
            var back = Path.Combine(a.Value.Files.Single(), Path.GetFileName(data));
            var backHash = await Task.Run(() =>
            {
                using var stream = File.OpenRead(back);
                return SHA256.HashData(stream);
            });
            Expect(backHash.SequenceEqual(expected), "Damaged reverse tree");
            Console.WriteLine("PASS reverse large folder after reconnect and explicit remote Ctrl+C");
        }
        finally
        {
            surface.CopySelection = null;
            if (Directory.Exists(a.Cache)) Directory.Delete(a.Cache,true);
            if (Directory.Exists(b.Cache)) Directory.Delete(b.Cache,true);
        }
    }
}
