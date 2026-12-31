using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace MyLink;

// A paste chooses a folder on THIS Windows desktop. The wire format has no
// destination field. Never infer a path from window titles or typed addresses.
internal static class PasteFolder
{
    [StructLayout(LayoutKind.Sequential)]
    private struct GuiInfo
    {
        internal int Size, Flags;
        internal nint Active, Focus, Capture, Menu, Move, Caret;
        internal int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint window, StringBuilder name, int length);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();

    private static string Class(nint window)
    {
        var name = new StringBuilder(80);
        GetClassNameW(window, name, name.Capacity);
        return name.ToString();
    }

    internal static nint FocusedView(nint target)
    {
        var info = new GuiInfo { Size = Marshal.SizeOf<GuiInfo>() };
        if (target == 0 || !GetGUIThreadInfo(0, ref info) || info.Active != target || info.Focus == 0 ||
            info.Menu != 0 || info.Move != 0 || !IsWindowVisible(info.Focus) ||
            Class(target) is not ("CabinetWClass" or "ExploreWClass" or "Progman" or "WorkerW")) return 0;
        // Reject the search/address boxes and in-place rename edits.
        if (Class(info.Focus) is not ("DirectUIHWND" or "SysListView32" or "SHELLDLL_DefView")) return 0;
        for (nint w = info.Focus; w != 0 && w != target; w = GetAncestor(w, 1))
            if (Class(w) == "SHELLDLL_DefView" && GetAncestor(w, 2) == target) return w;
        return 0;
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServices
    {
        void QueryService(in Guid service, in Guid iid, out IBrowser browser);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IBrowser
    {
        void GetWindow(out nint window);
        void ContextSensitiveHelp();
        void InsertMenusSB();
        void SetMenuSB();
        void RemoveMenusSB();
        void SetStatusTextSB();
        void EnableModelessSB();
        void TranslateAcceleratorSB();
        void BrowseObject();
        void GetViewStateStream();
        void GetControlWindow();
        void SendControlMsg();
        void QueryActiveShellView(out IShellView view);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        void GetWindow(out nint window);
    }

    // Browser.HWND alone can identify multiple tabs in the same Win11 window.
    private static string? Explorer(nint target, nint focused)
    {
        var service = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837"); // SID_STopLevelBrowser
        var iid = typeof(IBrowser).GUID;
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
        foreach (dynamic tab in shell.Windows())
        {
            try
            {
                if ((nint)(int)tab.HWND != target) continue;
                ((IServices)tab).QueryService(in service, in iid, out var browser);
                browser.QueryActiveShellView(out var view);
                view.GetWindow(out var hwnd);
                if (hwnd != focused) continue;
                return (string)tab.Document.Folder.Self.Path;
            }
            catch (COMException) { /* The user may have closed a tab. */ }
        }
        return null;
    }

    internal static string? Resolve(nint target)
    {
        try
        {
            var view = FocusedView(target);
            if (view == 0) return null;
            string? path;
            if (Class(target) is "Progman" or "WorkerW")
            {
                if (GetWindowThreadProcessId(target, out var app) == 0 ||
                    GetWindowThreadProcessId(GetShellWindow(), out var shell) == 0 || app != shell) return null;
                path = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            }
            else path = Explorer(target, view);
            // Only filesystem folders. Do not resolve a remote peer's UNC or shell URL.
            if (path is not [_, ':', '\\', ..] || !char.IsAsciiLetter(path[0]) ||
                FocusedView(target) != view) return null;
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch { return null; }
    }
}

// Separate, session-scoped watches for local file copies and pending remote
// pastes. Only physical Ctrl+C / Ctrl+V in a focused shell file view qualify.
// Never reserve a global Windows hotkey, suppress
// keystrokes, or do COM, disk or network work inside the Windows callback.
internal sealed class PendingShellPaste : IDisposable
{
    private delegate nint Filter(int code, nint message, nint data);
    private readonly Filter filter;
    private readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    private readonly Action<nint>? paste;
    private readonly WindowsClipboard? board;
    private readonly Action<uint, string[]>? add;
    private nint hook;
    private uint sequence;
    private bool pressed;
    private int gesture;

    private PendingShellPaste()
    {
        filter = Dispatch;
        hook = SetWindowsHookExW(13, filter, GetModuleHandleW(null), 0);
        if (hook == 0) throw new IOException();
    }

    internal PendingShellPaste(Action<nint> paste) : this()
    {
        this.paste = paste;
        try
        {
            var marker = new System.Windows.DataObject();
            marker.SetData("MyLink.PendingFiles", new MemoryStream([1]));
            WindowsClipboard.LocalOnly(marker);
            System.Windows.Clipboard.SetDataObject(marker, true);
            sequence = GetClipboardSequenceNumber();
        }
        catch { Dispose(); throw; }
    }

    internal PendingShellPaste(WindowsClipboard board, Action<uint, string[]> add) : this()
    {
        this.board = board;
        this.add = add;
    }

    // The shell publishes CF_HDROP after processing the physical key. Never
    // look up text, file streams, previous clipboard data or another app's copy.
    private async void ReadCopy(nint target, nint view, uint before, int current)
    {
        for (int i = 0; i < 60 && hook != 0; ++i)
        {
            await Task.Delay(20);
            if (hook == 0 || current != gesture || PasteFolder.FocusedView(target) != view) return;
            uint now = board!.Sequence;
            if (now == 0 || now == before || !board.OwnedBy(target)) continue;
            try
            {
                var paths = board.CopiedFiles(target, now);
                if (board.Sequence != now) continue;
                if (hook != 0 && current == gesture && paths != null && PasteFolder.FocusedView(target) == view)
                    add!(now, paths);
                return;
            }
            catch (COMException) { /* Explorer may still be publishing this selection. */ }
            catch { return; }
        }
    }

    private nint Dispatch(int code, nint message, nint data)
    {
        try
        {
            if (code == 0 && hook != 0 && Marshal.ReadInt32(data) == (add != null ? 67 : 86) && (Marshal.ReadInt32(data, 8) & 0x10) == 0)
            {
                if (message is 0x101 or 0x105) pressed = false;
                else if (!pressed && message == 0x100 && GetAsyncKeyState(17) < 0 &&
                    GetAsyncKeyState(16) >= 0 && GetAsyncKeyState(18) >= 0 &&
                    GetAsyncKeyState(91) >= 0 && GetAsyncKeyState(92) >= 0 &&
                    (add != null || sequence != 0 && GetClipboardSequenceNumber() == sequence))
                {
                    pressed = true;
                    nint target = GetForegroundWindow();
                    nint view = PasteFolder.FocusedView(target);
                    uint before = GetClipboardSequenceNumber();
                    if (view != 0) ui.InvokeAsync(() =>
                    {
                        if (hook == 0 || PasteFolder.FocusedView(target) != view) return;
                        if (add != null) ReadCopy(target, view, before, ++gesture);
                        else if (GetClipboardSequenceNumber() == sequence) paste!(target);
                    }, DispatcherPriority.Send);
                }
            }
        }
        catch { /* Never disturb the local keyboard. */ }
        return CallNextHookEx(0, code, message, data);
    }

    public void Dispose()
    {
        if (hook != 0) UnhookWindowsHookEx(hook);
        hook = 0;
    }

    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll")] private static extern nint SetWindowsHookExW(int id, Filter callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
}
