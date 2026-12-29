using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace MyLink;

// Windows can consume a chord before WPF sees it. Only take its *modifier*
// (Ctrl, Alt or Win) while the remote image is the active input target.
// Letters, Tab, Shift, etc. still use normal focused WPF events.
internal sealed class DesktopModifiers : IDisposable
{
    private delegate nint Filter(int code, nint message, nint data);
    private readonly Filter filter;
    private readonly Window window;
    private readonly Func<bool> eligible;
    private readonly Action<short, bool> forward;
    private readonly HashSet<short> down = [];
    private readonly HashSet<short> local = [];
    private nint hook, handle;
    private int generation;

    internal DesktopModifiers(Window window, Func<bool> eligible, Action<short, bool> forward)
    {
        this.window = window;
        this.eligible = eligible;
        this.forward = forward;
        filter = Dispatch;
    }

    internal bool Active => hook != 0;
    internal bool Start()
    {
        if (Active) return true;
        handle = new WindowInteropHelper(window).Handle;
        if (handle == 0 || !eligible() || GetForegroundWindow() != handle) return false;
        // A modifier already down on entry belongs to the local desktop.
        local.Clear();
        foreach (short key in new short[] { 91, 92, 162, 163, 164, 165 })
            if (GetAsyncKeyState(key) < 0) local.Add(key);
        hook = SetWindowsHookExW(13, filter, GetModuleHandleW(null), 0);
        return Active;
    }

    internal static bool SystemModifier(int key) => key is 91 or 92 or >= 162 and <= 165;

    private nint Dispatch(int code, nint message, nint data)
    {
        if (code == 0 && hook != 0 && GetForegroundWindow() == handle && GetFocus() == handle)
        {
            try
            {
                int vk = Marshal.ReadInt32(data);
                if (SystemModifier(vk) && eligible() && GetCursorPos(out var p) && WindowFromPoint(p) == handle)
                {
                    bool up = message == 0x101 || message == 0x105;
                    var key = (short)vk;
                    if (local.Contains(key))
                    {
                        if (up) local.Remove(key);
                    }
                    else if (up ? down.Remove(key) : down.Add(key))
                    {
                        // Do no transport work inside the Windows callback.
                        int epoch = generation;
                        window.Dispatcher.InvokeAsync(() =>
                        {
                            if (Active && generation == epoch && eligible() && GetForegroundWindow() == handle)
                                forward(key, up);
                        }, DispatcherPriority.Send);
                        return 1;
                    }
                    else if (!up) return 1; // Auto-repeat.
                }
            }
            catch { /* Fail open to local Windows during shutdown. */ }
        }
        return CallNextHookEx(0, code, message, data);
    }

    public void Dispose()
    {
        generation++;
        if (hook != 0) UnhookWindowsHookEx(hook);
        hook = 0;
        down.Clear();
        local.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out ScreenPoint point);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(ScreenPoint point);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetFocus();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll")] private static extern nint SetWindowsHookExW(int id, Filter callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
}
