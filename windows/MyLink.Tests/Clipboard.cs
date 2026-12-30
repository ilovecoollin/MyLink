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
            var before = clipboard.Sequence;
            var path = Path.Combine(dir.FullName, "空白 測試.txt");
            File.WriteAllText(path, text);
            clipboard.Write(new(null, [path]));
            Expect(clipboard.OwnedBy(editor.Handle), "Windows file clipboard owner");
            Expect(before != clipboard.Sequence && clipboard.Read().Files.SequenceEqual([path]), "Shell drop list");
            Expect(Clipboard.GetData("Preferred DropEffect") is MemoryStream stream &&
                BitConverter.ToInt32(stream.ToArray()) == 1, "File transfer would not copy");
            Console.WriteLine("PASS isolated Windows UnicodeText, CF_HDROP, copy effect and clipboard sequence");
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

        int previousStrokes = PasteStrokes();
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
            await Until(() => b.Writes == writes + 2 && viewer.PasteMessage == "已送出貼上指令", "Missing file clipboard");
            var paths = b.Value.Files;
            Expect(paths.Length == 2 && paths[0].StartsWith(b.Cache) && Path.GetFileName(paths[0]) == "期末 作業.bin" &&
                File.ReadAllBytes(paths[0]).SequenceEqual(bytes) && File.ReadAllBytes(first).SequenceEqual(bytes) &&
                new FileInfo(paths[1]).Length == 0 && File.ReadAllText(paths[0]+":Zone.Identifier").Contains("ZoneId=3") &&
                WindowsClipboard.Formats(b.Value).GetFileDropList().Cast<string>().SequenceEqual(paths) &&
                PasteStrokes() == previousStrokes + 1, "Invalid file paths, bytes, shell format, zone marker or Ctrl+V");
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
            await Until(() => Directory.GetDirectories(b.Cache).Length == 1, "Partial file not removed");
            a.Write(new(null, [root]));
            ClipboardChord(viewer, Key.V);
            await Until(() => viewer.PasteMessage.Contains("資料夾"), "Unsupported directory accepted");
            Expect(b.Writes == writes + 2 && PasteStrokes() == previousStrokes + 1, "Cancelled transfer wrote clipboard");
            a.Write(new("retry", []));
            b.Target = 0;
            ClipboardChord(viewer, Key.V);
            await Until(() => viewer.PasteMessage.Contains("已放入遠端"), "No clipboard-only fallback");
            b.Target = 123;
            Expect(b.Value.Text == "retry" && PasteStrokes() == previousStrokes + 1, "Pasted into a changed target");
            ClipboardChord(viewer, Key.V);
            await Until(() => PasteStrokes() == previousStrokes + 2, "Could not manually paste after target change");
            Expect(b.Writes == writes + 3, "Transferred twice");
            CheckStaging(root);
            Console.WriteLine("PASS clipboard concurrent input, cancel, retry, focus guard, unsafe names, discard partial files, expiry");
        }
        finally
        {
            Directory.Delete(root, true);
            if (Directory.Exists(b.Cache)) Directory.Delete(b.Cache, true);
        }
    }

    private static async Task CheckCopy(DesktopWindow viewer, TestClipboard a, TestClipboard b,
        FakeSurface fake, bool files)
    {
        await Until(() => viewer.RemoteCopy.IsEnabled, "Remote copy not negotiated");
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
            await Until(() => viewer.PasteMessage.Contains("已複製到本機"), "Missing B to A files");
            var paths = a.Value.Files;
            Expect(paths.Length == 2 && Path.GetFileName(paths[0]) == Path.GetFileName(first) &&
                paths.All(f => f.StartsWith(a.Cache)) && File.ReadAllBytes(paths[0]).SequenceEqual(bytes) &&
                File.ReadAllBytes(first).SequenceEqual(bytes) && new FileInfo(paths[1]).Length == 0 &&
                File.ReadAllText(paths[0] + ":Zone.Identifier").Contains("ZoneId=3") && a.Writes == writes + 2,
                "Incomplete B to A file paste");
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
                await Until(() => viewer.PasteMessage.Contains("已取消"), "Could not cancel B to A");
            }
            finally { change.RemoveValueChanged(label, Cancel); }
            fake.CopySelection = () => b.Select(new("retry copy", []));
            ClipboardChord(viewer, Key.C);
            await Until(() => a.Value.Text == "retry copy", "Failed to retry B to A");
            await Until(() => Directory.GetDirectories(a.Cache).Length == 1, "Retained partial reverse paste");
            Expect(a.Writes == writes + 3, "Cancelled data published");
            Console.WriteLine($"PASS {(viewer.Direct ? "direct" : "relay")} B to A {bytes.Length} bytes, empty file, no echo, cancel, retry and local override");
        }
        finally
        {
            fake.CopySelection = null;
            temp.Delete(true);
            if (Directory.Exists(a.Cache)) Directory.Delete(a.Cache, true);
        }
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
        Reject(() => new PasteStaging(root, PasteWire.Begin(1, 1, PasteWire.MaxBytes + 1).AsSpan(PasteWire.Header)));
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
