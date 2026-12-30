using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using SystemCommands = System.Windows.SystemCommands;
using Window = System.Windows.Window;
using WindowState = System.Windows.WindowState;

namespace MyLink;

// DefWindowProc tracks a caption press in a modal mouse loop. On our own
// dispatcher that can block the network continuation delivering button-up.
// Let Windows identify the button, but post the command only on a matching up.
internal readonly record struct CaptionButton(Window Window, int Hit)
{
    private const int Minimize = 8, Maximize = 9, Close = 20, WmNcHitTest = 0x84;
    private const int WmGetTitleBarInfoEx = 0x033F, MinimizeIndex = 2;

    internal static CaptionButton? At(Point pixel)
    {
        var hwnd = WindowFromPoint(pixel);
        // Never send window messages to another application or UI thread.
        if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out _) != GetCurrentThreadId() ||
            GetCapture() != 0 || !IsWindowEnabled(hwnd) ||
            HwndSource.FromHwnd(hwnd)?.RootVisual is not Window { IsVisible: true } window)
            return null;
        int position = (pixel.Y << 16) | (ushort)pixel.X;
        int hit = (int)SendMessageW(hwnd, WmNcHitTest, 0, position);
        // A generic title-bar hit on one half of a click should not discard
        // a press on MyLink's minimize button. Query the live screen rectangle
        // on this very HWND, without assuming a DPI, button width or monitor.
        if (window is MainWindow && hit is 0 or 1 or 2 && OnMinimizeButton(hwnd, pixel))
            hit = Minimize;
        return hit is Minimize or Maximize or Close ? new(window, hit) : null;
    }

    // TITLEBARINFOEX contains six DWORDs followed by six RECTs.
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [InlineArray(6)] private struct States { private uint first; }
    [InlineArray(6)] private struct Bounds { private Rect first; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TitleBar { public int Size; public Rect Title; public States State; public Bounds Buttons; }

    private static bool OnMinimizeButton(nint hwnd, Point pixel)
    {
        var bar = new TitleBar { Size = Marshal.SizeOf<TitleBar>() };
        SendMessageW(hwnd, WmGetTitleBarInfoEx, 0, ref bar);
        const uint unavailable = 0x1 | 0x8000 | 0x10000; // disabled, invisible, offscreen
        var rect = bar.Buttons[MinimizeIndex];
        return (bar.State[MinimizeIndex] & unavailable) == 0 &&
            pixel.X >= rect.Left && pixel.X < rect.Right && pixel.Y >= rect.Top && pixel.Y < rect.Bottom;
    }

    internal void Invoke()
    {
        switch (Hit)
        {
            case Minimize: Window.WindowState = WindowState.Minimized; break;
            case Maximize when Window.WindowState == WindowState.Maximized: SystemCommands.RestoreWindow(Window); break;
            case Maximize: SystemCommands.MaximizeWindow(Window); break;
            case Close: SystemCommands.CloseWindow(Window); break;
        }
    }

    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern nint GetCapture();
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, int message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, int message, nint wParam, ref TitleBar lParam);
}
