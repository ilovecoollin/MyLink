using System.Drawing;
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
        return hit is Minimize or Maximize or Close ? new(window, hit) : null;
    }

    internal void Invoke()
    {
        switch (Hit)
        {
            case Minimize: SystemCommands.MinimizeWindow(Window); break;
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
}
