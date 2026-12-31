using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MyLink;

internal static partial class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowStationW(string name, uint flags, uint access, nint security);
    [DllImport("user32.dll")] private static extern bool SetProcessWindowStation(nint station);
    [DllImport("user32.dll")] private static extern nint GetProcessWindowStation();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, System.Text.StringBuilder value,
        int length, out int needed);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktopW(string name, nint device, nint mode, int flags, uint access, nint security);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(nint desktop);

    // Fresh process only, before any WPF, OLE or UI initialization. A private
    // window station owns a distinct clipboard. Never fall back to WinSta0.
    private static int IsolatedClipboard()
    {
        var original = GetProcessWindowStation();
        var name = "MyLinkTest" + Guid.NewGuid().ToString("N");
        var station = CreateWindowStationW(name, 0, 0x02000000, 0);
        if (station == 0 || station == original || !SetProcessWindowStation(station) ||
            GetProcessWindowStation() != station) return 2;
        var desktop = CreateDesktopW("Test", 0, 0, 0, 0x1ff, 0);
        int result = 1;
        var thread = new Thread(() =>
        {
            try { result = ClipboardRoundTrip(desktop, name); }
            catch (Exception e) { Console.Error.WriteLine(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static int ClipboardRoundTrip(nint desktop, string name)
    {
        if (desktop == 0 || !SetThreadDesktop(desktop))
        {
            Console.Error.WriteLine($"Private desktop unavailable {Marshal.GetLastWin32Error()}, created={desktop!=0}");
            return 3;
        }
        var actual = new System.Text.StringBuilder(128);
        if (!GetUserObjectInformationW(GetProcessWindowStation(), 2, actual, 256, out _) ||
            !actual.ToString().Equals(name, StringComparison.OrdinalIgnoreCase)) return 4;
        var clipboard = new WindowsClipboard();
        var dir = Directory.CreateTempSubdirectory("MyLinkTest");
        try
        {
            const string text = "中文\t作業\r\nABC 𠀀 👋";
            clipboard.Write(new(text, []));
            using var editor = new System.Windows.Forms.TextBox { Multiline = true };
            Expect(clipboard.OwnedBy(editor.Handle), "Windows text clipboard owner");
            editor.Paste();
            Expect(editor.Text == text, "Windows EDIT paste");
            uint sequence = clipboard.Sequence;
            editor.SelectAll();
            editor.Copy();
            Expect(clipboard.Sequence != sequence && clipboard.OwnedBy(editor.Handle) &&
                clipboard.Read().Text == text, "Copy from Windows EDIT");
            Expect(clipboard.Read().Text == text, "Unicode system paste");
            Expect(clipboard.CopiedFiles(editor.Handle, clipboard.Sequence) == null, "Queued text as files");
            var before = clipboard.Sequence;
            var path = Path.Combine(dir.FullName, "空白 測試.txt");
            File.WriteAllText(path, text);
            var folder = Directory.CreateDirectory(Path.Combine(dir.FullName, "資料夾")).FullName;
            clipboard.Write(new(null, [path, folder]));
            Expect(clipboard.OwnedBy(editor.Handle), "Windows file clipboard owner");
            Expect(before != clipboard.Sequence && clipboard.Read().Files.SequenceEqual([path, folder]), "Shell file and folder drop list");
            Expect(Clipboard.GetData("Preferred DropEffect") is MemoryStream stream &&
                BitConverter.ToInt32(stream.ToArray()) == 1, "File transfer would not copy");
            var start = clipboard.Sequence;
            using (clipboard.WatchCopies((_, _) => throw new Exception("Unexpected file copy")))
            {
                Expect(clipboard.Sequence == start && clipboard.CopiedFiles(editor.Handle, start)?.SequenceEqual([path, folder]) == true &&
                    clipboard.CopiedFiles(editor.Handle, before) == null && clipboard.CopiedFiles(0, start) == null,
                    "File list, owner or clipboard sequence check failed");
            }
            Console.WriteLine("PASS isolated file list, ignores text and rejects stale or unrelated copies");
            using (clipboard.Arm(_ => throw new Exception("Unexpected local paste")))
                Expect(clipboard.Sequence != start && !Clipboard.ContainsFileDropList() && !Clipboard.ContainsText() &&
                    Clipboard.ContainsData("MyLink.PendingFiles"), "Pending marker published files or text");
            Console.WriteLine("PASS inert Windows offer marker, no files until paste");
            Console.WriteLine("PASS isolated Windows UnicodeText, file and folder CF_HDROP, copy effect and clipboard sequence");
            return 0;
        }
        finally { dir.Delete(true); }
    }

    private sealed class TestClipboard : IDesktopClipboard
    {
        public string Cache { get; } = Path.GetFullPath($"artifacts/clipboard-{Guid.NewGuid():N}");
        public uint Sequence { get; private set; } = 1;
        public nint Target { get; set; } = 123;
        public bool MatchingOwner = true;
        public bool OwnedBy(nint target) => MatchingOwner && target == Target;
        internal PasteContent Value = new(null, []);
        internal int Reads, Writes;
        public string? Folder { get; set; } = Path.GetFullPath($"artifacts/drop-{Guid.NewGuid():N}");
        public string? Destination(nint target) =>
            target == Target && target != 0 && Folder != null ? Directory.CreateDirectory(Folder).FullName : null;
        internal Action<nint>? PasteHere;
        internal void PasteLocal()
        {
            Expect(PasteHere != null, "No pending file offer");
            PasteHere!(Target);
        }
        internal void Cleanup()
        {
            if (Folder != null && Directory.Exists(Folder)) Directory.Delete(Folder, true);
            if (Directory.Exists(Cache)) Directory.Delete(Cache, true);
        }
        internal sealed class Watch(Action stop) : IDisposable { public void Dispose() => stop(); }
        public IDisposable Arm(Action<nint> paste)
        {
            PasteHere = paste;
            Select(new(null, []));
            return new Watch(() => PasteHere = null);
        }
        internal Action<uint, string[]>? FilesCopied;
        public IDisposable WatchCopies(Action<uint, string[]> add)
        {
            FilesCopied = add;
            return new Watch(() => FilesCopied = null);
        }
        internal void CopyFiles(params string[] paths)
        {
            Select(new(null, paths));
            FilesCopied?.Invoke(Sequence, paths);
        }
        public PasteContent Read() { Reads++; return Value; }
        internal void Select(PasteContent content) { Value = content; Sequence++; }
        public void Write(PasteContent content) { Select(content); Writes++; }
    }

    private static void ClipboardChord(DesktopWindow viewer, Key key, bool repeat = false)
    {
        var screen = FindVisual<Image>(viewer, i => i.Source != null)!;
        screen.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
        void Stroke(Key k, RoutedEvent action) => screen.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(screen)!, 0, k) { RoutedEvent = action });
        Stroke(Key.LeftCtrl, UIElement.PreviewKeyDownEvent);
        Stroke(key, UIElement.PreviewKeyDownEvent);
        if (repeat) Stroke(key, UIElement.PreviewKeyDownEvent);
        Stroke(key, UIElement.PreviewKeyUpEvent);
        Stroke(Key.LeftCtrl, UIElement.PreviewKeyUpEvent);
    }

    private static async Task CheckPaste(MainWindow from, MainWindow to, FakeSurface fake, bool files)
    {
        var viewer = from.RemoteWindow!;
        var a = (TestClipboard)from.PasteBoard;
        var b = (TestClipboard)to.PasteBoard;
        await Until(() => viewer.LocalPaste.IsEnabled, "Clipboard not negotiated");
        Expect(viewer.LocalPaste.IsChecked == true, "Clipboard not enabled by default");
        var text = "行一\t中文𠀀 👩‍🏫\r\n行二\n" + new string('教', 3300);
        int reads = a.Reads, writes = b.Writes;
        a.Write(new(text, []));
        fake.Inputs.Clear();
        int PasteStrokes() => fake.Inputs.Count(i => i.Action == DesktopAction.KeyDown && i.Value == 86);
        ClipboardChord(viewer, Key.V, true);
        await Until(() => viewer.PasteMessage == "已送出貼上指令", "No clipboard text");
        Expect(b.Value.Text == text && b.Writes == writes + 1 && a.Reads == reads + 1 && PasteStrokes() == 1 &&
            WindowsClipboard.Formats(b.Value).GetText() == text, "Text altered, repeated, or not pasted");
        ClipboardChord(viewer, Key.C);
        ClipboardChord(viewer, Key.V);
        await Until(() => PasteStrokes() == 2, "No native Ctrl+V after remote copy");
        viewer.LocalPaste.IsChecked = false;
        a.Write(new("not shared", []));
        ClipboardChord(viewer, Key.V);
        await Until(() => PasteStrokes() == 3, "Disabled clipboard suppressed remote paste");
        Expect(b.Writes == writes + 1 && a.Reads == reads + 1, "Unexpected clipboard synchronization");
        viewer.LocalPaste.IsChecked = true;
        Console.WriteLine($"PASS {(viewer.Direct ? "direct" : "relay")} Unicode clipboard, Ctrl+V, repeat suppression, remote copy and opt-out");
        await CheckCopy(viewer, a, b, fake, files);
        if (!files) return;
        await CheckTransferList(viewer, a, b, fake);

        int previousStrokes = PasteStrokes();
        writes = b.Writes;
        var dest = b.Folder!;
        string root = a.Cache;
        Directory.CreateDirectory(root);
        try
        {
            var bytes = new byte[viewer.Direct ? 4_300_123 : 320_123];
            new Random(48).NextBytes(bytes);
            string first = Path.Combine(root, "期末 作業.bin"), empty = Path.Combine(root, "空檔.txt");
            File.WriteAllBytes(first, bytes);
            File.WriteAllBytes(empty, []);
            a.Write(new(null, [first, empty]));
            ClipboardChord(viewer, Key.V);
            await Until(() => viewer.PasteMessage.StartsWith("已存到遠端"), "Failed to write to remote destination");
            string saved = Path.Combine(dest, Path.GetFileName(first));
            Expect(File.ReadAllBytes(saved).SequenceEqual(bytes) && File.ReadAllBytes(first).SequenceEqual(bytes) &&
                new FileInfo(Path.Combine(dest, Path.GetFileName(empty))).Length == 0 &&
                File.ReadAllText(saved + ":Zone.Identifier").Contains("ZoneId=3") &&
                PasteStrokes() == previousStrokes && b.Writes == writes && !Directory.EnumerateFileSystemEntries(b.Cache).Any(),
                "File paste must not stage or synthesize another Ctrl+V");
            File.WriteAllText(saved, "keep");
            ClipboardChord(viewer, Key.V);
            await Until(() => viewer.PasteMessage.Contains("自動編號"), "No conflict policy");
            Expect(File.ReadAllText(saved) == "keep" && File.ReadAllBytes(Path.Combine(dest,"期末 作業 (2).bin")).SequenceEqual(bytes),
                "Overwrote a user's file");
            b.Target = 0;
            ClipboardChord(viewer, Key.V);
            await Until(() => viewer.PasteMessage.Contains("空白處"), "Unknown folder not rejected");
            b.Target = 123;
            Console.WriteLine($"PASS {(viewer.Direct ? "direct" : "relay")} batched transfer {bytes.Length} bytes, multiple files and zero length");
            // Cancel in the middle of an actual transfer, well after metadata.
            var progress = FindVisual<TextBlock>(viewer, t => t.Text == viewer.PasteMessage)!;
            var textChanged = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(
                TextBlock.TextProperty, typeof(TextBlock))!;
            var image = FindVisual<Image>(viewer, i => i.Source != null)!;
            int wheels = fake.Inputs.Count(i => i.Action == DesktopAction.Wheel);
            bool cancelled = false;
            void Progress(object? sender, EventArgs args)
            {
                if (cancelled || !viewer.PasteMessage.Contains('%')) return;
                cancelled = true;
                image.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120)
                    { RoutedEvent = UIElement.MouseWheelEvent });
                viewer.CancelPaste.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            textChanged.AddValueChanged(progress, Progress);
            try
            {
                ClipboardChord(viewer, Key.V);
                await Until(() => cancelled && fake.Inputs.Count(i => i.Action == DesktopAction.Wheel) == wheels + 1,
                    "Mouse input stalled during file transfer");
            }
            finally { textChanged.RemoveValueChanged(progress, Progress); }
            await Until(() => viewer.PasteMessage.Contains("中止"), "Cannot cancel transfer");
            await Until(() => Directory.GetDirectories(dest).Length == 0 &&
                !Directory.EnumerateFileSystemEntries(b.Cache).Any(), "Partial file not removed");
            Expect(b.Writes == writes && PasteStrokes() == previousStrokes, "Cancelled transfer wrote clipboard");
            a.Write(new("retry", []));
            b.Target = 0;
            ClipboardChord(viewer, Key.V);
            await Until(() => viewer.PasteMessage.Contains("已放入遠端"), "No clipboard-only fallback");
            b.Target = 123;
            Expect(b.Value.Text == "retry" && PasteStrokes() == previousStrokes, "Pasted into a changed target");
            ClipboardChord(viewer, Key.V);
            await Until(() => PasteStrokes() == previousStrokes + 1, "Could not manually paste after target change");
            Expect(b.Writes == writes + 1, "Transferred twice");
            CheckStaging(root);
            CheckTree(root);
            CheckPlace(root);
            Directory.CreateDirectory(Path.Combine(root, "資料夾", "空白"));
            File.WriteAllBytes(Path.Combine(root, "資料夾", "期末 作業.bin"), bytes);
            a.Write(new(null, [root]));
            ClipboardChord(viewer, Key.V);
            await Until(() => viewer.PasteMessage.StartsWith("已存到遠端"), "Missing folder");
            string folder = Path.Combine(dest, Path.GetFileName(root));
            Expect(Path.GetFileName(folder) == Path.GetFileName(root) &&
                Directory.Exists(Path.Combine(folder, "資料夾", "空白")) &&
                File.ReadAllBytes(Path.Combine(folder, "資料夾", "期末 作業.bin")).SequenceEqual(bytes) &&
                new FileInfo(Path.Combine(folder, "空檔.txt")).Length == 0, "Incorrect folder structure");
            fake.CopySelection = () => b.Select(new(null, [folder]));
            ClipboardChord(viewer, Key.C);
            await Until(() => a.PasteHere != null, "Missing reverse folder offer");
            Expect(!Directory.Exists(a.Folder), "Folder transferred before Ctrl+V");
            a.PasteLocal();
            await Until(() => viewer.PasteMessage.StartsWith("已存到本機"), "Missing reverse folder");
            string reverse = Path.Combine(a.Folder!, Path.GetFileName(root));
            Expect(Directory.Exists(Path.Combine(reverse, "資料夾", "空白")) &&
                File.ReadAllBytes(Path.Combine(reverse, "期末 作業.bin")).SequenceEqual(bytes),
                "Invalid reverse folder");
            fake.CopySelection = null;
            Console.WriteLine("PASS bidirectional folders, duplicate basenames, empty directories and zero-byte files");
            Console.WriteLine("PASS clipboard concurrent input, cancel, retry, focus guard, unsafe names, discard partial files, expiry");
        }
        finally
        {
            a.Cleanup();
            b.Cleanup();
        }
    }

    private static async Task CheckCopy(DesktopWindow viewer, TestClipboard a, TestClipboard b,
        FakeSurface fake, bool files)
    {
        await Until(() => viewer.RemoteCopy.IsEnabled && viewer.PlaceEnabled, "Remote copy or folder support not negotiated");
        Expect(viewer.RemoteCopy.IsChecked == true, "Remote copy not enabled");
        int reads = b.Reads, writes = a.Writes;
        int CopyStrokes() => fake.Inputs.Count(i => i.Action == DesktopAction.KeyDown && i.Value == 67);
        int strokes = CopyStrokes();
        var text = "從遠端複製\t👩‍🏫 𠀀\r\n" + new string('繁', 4000);
        fake.CopySelection = () => b.Select(new(text, []));
        ClipboardChord(viewer, Key.C, true);
        await Until(() => a.Writes > writes || viewer.PasteMessage.Contains("無法複製"), "No B to A text");
        Expect(a.Value.Text == text && b.Reads == reads + 1 && a.Writes == writes + 1 &&
            viewer.PasteMessage.Contains("已複製到本機") && CopyStrokes() == strokes + 1,
            "Changed content, repeated remote Ctrl+C or no status");
        viewer.RemoteCopy.IsChecked = false;
        fake.CopySelection = () => b.Select(new("remote only", []));
        ClipboardChord(viewer, Key.C);
        await Until(() => b.Value.Text == "remote only", "Disabled copy blocked native Ctrl+C");
        Expect(b.Reads == reads + 1 && a.Writes == writes + 1, "Opt-out leaked content");
        viewer.RemoteCopy.IsChecked = true;
        fake.CopySelection = null;
        Console.WriteLine($"PASS {(viewer.Direct ? "direct" : "relay")} B to A Unicode, one copy, native-only opt-out");
        if (!files) return;

        if (viewer.Direct)
        {
            ClipboardChord(viewer, Key.C);
            await Until(() => viewer.PasteMessage.Contains("沒有複製到新內容"), "Stale copy not rejected");
            Expect(b.Reads == reads + 1 && a.Writes == writes + 1, "Old clipboard leaked");
            b.MatchingOwner = false;
            fake.CopySelection = () => b.Select(new("different app", []));
            ClipboardChord(viewer, Key.C);
            await Until(() => viewer.PasteMessage.Contains("沒有複製到新內容"), "Wrong owner not rejected");
            b.MatchingOwner = true;
            Expect(b.Reads == reads + 1 && a.Writes == writes + 1, "Another app's data leaked");
            Console.WriteLine("PASS no selection and unrelated owner neither read nor transferred");
        }
        fake.CopySelection = () => b.Select(new("slow copy", []));
        ClipboardChord(viewer, Key.C);
        a.Select(new("new local", []));
        await Until(() => viewer.PasteMessage.Contains("本機新複製"), "New local data not preserved");
        Expect(a.Value.Text == "new local" && a.Writes == writes + 1, "Local clipboard overwritten");

        var temp = Directory.CreateTempSubdirectory("MyLink-remote-copy");
        try
        {
            var bytes = new byte[viewer.Direct ? 4_300_123 : 320_123];
            new Random(65).NextBytes(bytes);
            var first = Path.Combine(temp.FullName, "遠端 作業.bin");
            var second = Path.Combine(temp.FullName, "空白.txt");
            File.WriteAllBytes(first, bytes);
            File.WriteAllBytes(second, []);
            fake.CopySelection = () => b.Select(new(null, [first, second]));
            ClipboardChord(viewer, Key.C);
            await Until(() => a.PasteHere != null, "Missing B to A offer");
            await Task.Delay(100);
            Expect(!Directory.Exists(a.Cache) && !Directory.Exists(a.Folder) && a.Writes == writes + 1,
                "Unrequested file transfer");
            a.Target = 0;
            a.PasteLocal();
            Expect(a.PasteHere != null && !Directory.Exists(a.Cache), "Invalid destination consumed offer");
            a.Target = 123;
            b.Select(new("unrelated replacement", []));
            a.PasteLocal();
            await Until(() => viewer.PasteMessage.Contains("來源已變更"), "Changed source accepted");
            ClipboardChord(viewer, Key.C);
            await Until(() => a.PasteHere != null, "Cannot retry offer");
            a.Select(new("local replacement", []));
            a.PasteLocal();
            Expect(a.PasteHere == null && a.Value.Text == "local replacement", "Stale offer accepted");
            ClipboardChord(viewer, Key.C);
            await Until(() => a.PasteHere != null, "Replacement offer missing");
            viewer.RemoteCopy.IsChecked = false;
            Expect(a.PasteHere == null, "Watch survived opt-out");
            viewer.RemoteCopy.IsChecked = true;
            ClipboardChord(viewer, Key.C);
            await Until(() => a.PasteHere != null, "Offer after opt-in missing");
            using (File.Open(first, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                await Task.Delay(150);
                Expect(a.PasteHere != null && !Directory.Exists(a.Cache), "Read contents on Ctrl+C");
            }
            a.PasteLocal();
            await Until(() => viewer.PasteMessage.StartsWith("已存到本機"), "Missing B to A files");
            var dest = a.Folder!;
            var path = Path.Combine(dest, Path.GetFileName(first));
            Expect(File.ReadAllBytes(path).SequenceEqual(bytes) &&
                File.ReadAllBytes(first).SequenceEqual(bytes) && new FileInfo(Path.Combine(dest, Path.GetFileName(second))).Length == 0 &&
                File.ReadAllText(path + ":Zone.Identifier").Contains("ZoneId=3") && a.Writes == writes + 1 &&
                !Directory.EnumerateFileSystemEntries(a.Cache).Any() && a.PasteHere == null,
                "Incomplete B to A file paste");
            Console.WriteLine("PASS no bytes on Ctrl+C, local and remote selection changes, opt-out, paste to folder without staging");
            int native = fake.Inputs.Count(i => i.Action == DesktopAction.KeyDown && i.Value == 86);
            int localReads = a.Reads;
            ClipboardChord(viewer, Key.V);
            await Until(() => fake.Inputs.Count(i => i.Action == DesktopAction.KeyDown && i.Value == 86) > native,
                "B to B paste blocked");
            Expect(a.Reads == localReads && b.Value.Files.SequenceEqual([first, second]), "Echoed file back to B");
            var label = FindVisual<TextBlock>(viewer, t => t.Text == viewer.PasteMessage)!;
            var change = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(
                TextBlock.TextProperty, typeof(TextBlock))!;
            void Cancel(object? source, EventArgs e)
            {
                if (viewer.PasteMessage.Contains('%'))
                    viewer.CancelPaste.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            change.AddValueChanged(label, Cancel);
            try
            {
                ClipboardChord(viewer, Key.C);
                await Until(() => a.PasteHere != null, "Missing B to A cancellation offer");
                a.PasteLocal();
                await Until(() => viewer.PasteMessage.Contains("已取消"), "Could not cancel B to A");
            }
            finally { change.RemoveValueChanged(label, Cancel); }
            fake.CopySelection = () => b.Select(new("retry copy", []));
            ClipboardChord(viewer, Key.C);
            await Until(() => a.Value.Text == "retry copy", "Failed to retry B to A");
            await Until(() => Directory.GetDirectories(dest).Length == 0 &&
                !Directory.EnumerateFileSystemEntries(a.Cache).Any(), "Retained partial reverse paste");
            Expect(a.Writes == writes + 2, "Cancelled data published");
            Console.WriteLine($"PASS {(viewer.Direct ? "direct" : "relay")} B to A {bytes.Length} bytes, empty file, no echo, cancel, retry and local override");
        }
        finally
        {
            fake.CopySelection = null;
            temp.Delete(true);
            a.Cleanup();
        }
    }

    private static void CheckTree(string root)
    {
        PasteTree Start(string scope = "peer1", long stamp = 10)
        {
            var batch = new PasteTree(root, scope, PasteWire.Begin(10, 3, 6).AsSpan(PasteWire.Header));
            batch.Add(new PasteEntry(-1, "folder", -1, stamp).Encode(10).AsSpan(PasteWire.Header));
            batch.Add(new PasteEntry(0, "a", 2, stamp).Encode(10).AsSpan(PasteWire.Header));
            Expect(batch.Add(new PasteEntry(0, "b", 4, stamp).Encode(10).AsSpan(PasteWire.Header)), "Missing manifest");
            return batch;
        }
        foreach (var e in new PasteEntry[] { new(-1, @"..\b", 0, 0), new(0, "child", 0, 0),
            new(-1, "a:ads", 0, 0), new(-1, "AUX", 0, 0), new(-1, "test", -2, 0) })
        {
            using var invalid = new PasteTree(root, "test", PasteWire.Begin(10,1,0).AsSpan(PasteWire.Header));
            try { invalid.Add(e.Encode(10).AsSpan(PasteWire.Header)); throw new Exception("Invalid name or parent"); }
            catch (InvalidDataException) { }
        }
        using (var invalid = new PasteTree(root, "test", PasteWire.Begin(10,2,0).AsSpan(PasteWire.Header)))
        {
            invalid.Add(new PasteEntry(-1,"root", -1, 1).Encode(10).AsSpan(PasteWire.Header));
            try
            {
                invalid.Add(new PasteEntry(-1,"ROOT",0,1).Encode(10).AsSpan(PasteWire.Header));
                throw new Exception("Duplicate accepted");
            }
            catch (InvalidDataException) { }
        }
        void Interrupt()
        {
            using var first = Start();
            Expect(first.Open(default) == 0, "Stale checkpoint");
            first.Write([1,2]);
            first.Write([3,4]);
            first.Interrupt();
        }
        Interrupt();
        using (var other = Start("peer2")) Expect(other.Open(default) == 0, "Cross-peer reuse");
        using (var changed = Start(stamp:20)) Expect(changed.Open(default) == 0, "Changed file reused");
        var part = Directory.GetFiles(Directory.GetDirectories(root, "partial-*").Single(), "2.part").Single();
        File.WriteAllBytes(part, [3,9]);
        using (var corrupt = Start())
        {
            Expect(corrupt.Open(default) == 4, "Missing checkpoint");
            corrupt.Restore(4, default);
            corrupt.Write([5,6]);
            try
            {
                corrupt.Complete(System.Security.Cryptography.SHA256.HashData(new byte[]{1,2,3,4,5,6}), default);
                throw new Exception("Published a corrupt prefix");
            }
            catch (PasteChanged) { }
        }
        Interrupt();
        Directory.SetLastWriteTimeUtc(Directory.GetDirectories(root, "partial-*").Single(), DateTime.UtcNow.AddHours(-25));
        PasteStaging.Sweep(root);
        Expect(Directory.GetDirectories(root).Length == 0, "Checkpoint not expired");
        Console.WriteLine("PASS tree validation, peer and source separation, corrupt prefix refused, 24-hour cleanup");
    }

    private static void CheckPlace(string cache)
    {
        using var digest = System.Security.Cryptography.SHA256.Create();
        var temp = Directory.CreateTempSubdirectory("MyLink-places");
        string first = temp.CreateSubdirectory("第一個位置").FullName;
        string second = temp.CreateSubdirectory("第二個位置").FullName;
        var occupied = Directory.CreateDirectory(Path.Combine(first, "資料夾")).FullName;
        File.WriteAllText(Path.Combine(occupied, "原本的檔案"), "keep");
        PasteTree Start(string destination)
        {
            var tree = new PasteTree(cache, "place-test", PasteWire.Begin(1,2,4).AsSpan(PasteWire.Header), destination);
            tree.Add(new PasteEntry(-1, "資料夾", -1, 1).Encode(1).AsSpan(PasteWire.Header));
            tree.Add(new PasteEntry(0, "file", 4, 2).Encode(1).AsSpan(PasteWire.Header));
            return tree;
        }

        try
        {
            using (var tree = Start(first))
            {
                Expect(tree.Open(default) == 0, "False start");
                tree.Write([1,2]);
                tree.Interrupt();
            }
            using (var other = Start(second))
                Expect(other.Open(default) == 0, "Resumed in the wrong folder");
            using (var tree = Start(first))
            {
                long offset = tree.Open(default);
                Expect(offset == 2, "No direct resume");
                tree.Restore(offset,default);
                tree.Write([3,4]);
                var data = tree.Complete(digest.ComputeHash(new byte[] {1,2,3,4}), default);
                Expect(tree.Save(data), "No folder conflict detected");
            }
            Expect(File.ReadAllText(Path.Combine(occupied, "原本的檔案")) == "keep" &&
                File.ReadAllBytes(Path.Combine(first,"資料夾 (2)","file")).SequenceEqual(new byte[] {1,2,3,4}),
                "Folder overwritten or incomplete");
            using (var tree = Start(second))
            {
                tree.Open(default);
                tree.Write([1]);
                tree.Interrupt();
            }
            string receipt = Directory.GetFiles(cache,"*.resume").Single();
            var unrelated = Directory.CreateDirectory(Path.Combine(second, ".MyLink-" + Guid.NewGuid().ToString("N") + ".partial"));
            var original = Directory.GetDirectories(second).Single(d => d != unrelated.FullName);
            File.SetLastWriteTimeUtc(receipt, DateTime.UtcNow.AddHours(-25));
            unrelated.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-2);
            PasteStaging.Sweep(cache);
            Expect(!File.Exists(receipt) && !Directory.Exists(original) && Directory.Exists(unrelated.FullName) &&
                Directory.Exists(occupied), "Expired unrelated files or stale checkpoints");
            Console.WriteLine("PASS separate destinations, folder collision, one-copy resume and scoped expiration");
        }
        finally { temp.Delete(true); }
    }

    private static void CheckStaging(string root)
    {
        void Reject(Action call)
        {
            try { call(); } catch (InvalidDataException) { return; }
            throw new Exception("Accepted invalid clipboard transfer");
        }
        foreach (var name in new[] { @"..\outside.txt", @"C:\file", "bad/path", "AUX.txt", ".", "a. ", "a:stream", "COM1.txt" })
        {
            using var stage = new PasteStaging(root, PasteWire.Begin(1, 1, 0).AsSpan(PasteWire.Header));
            Reject(() => stage.Append(PasteKind.File, PasteWire.FileInfo(1, name, 0).AsSpan(PasteWire.Header)));
        }
        Reject(() => new PasteStaging(root, PasteWire.Begin(1, 0, PasteWire.MaxText + 1).AsSpan(PasteWire.Header)));
        Reject(() => new PasteStaging(root, PasteWire.Begin(1, 1, PasteWire.LegacyBytes + 1).AsSpan(PasteWire.Header)));
        using (var stage = new PasteStaging(root, PasteWire.Begin(1, 2, 4).AsSpan(PasteWire.Header)))
        {
            stage.Append(PasteKind.File, PasteWire.FileInfo(1, "test", 3).AsSpan(PasteWire.Header));
            Reject(() => stage.Append(PasteKind.Data, [1,2,3,4]));
            stage.Append(PasteKind.Data, [1,2,3]);
            Reject(() => stage.Complete());
            Reject(() => stage.Append(PasteKind.File, PasteWire.FileInfo(1, "TEST", 1).AsSpan(PasteWire.Header)));
        }
        Expect(Directory.GetDirectories(root).Length == 0, "Incomplete clipboard persisted");
        var old = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N")));
        File.WriteAllText(Path.Combine(old.FullName,"expired"),"unused");
        old.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-2);
        PasteStaging.Sweep(root);
        Expect(!Directory.Exists(old.FullName) && Directory.GetFiles(root).Length == 2, "Unsafe expiry");
    }
}
