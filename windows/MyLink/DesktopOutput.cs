using System.Drawing;
using System.Runtime.InteropServices;

namespace MyLink;

// Read the live primary output. A hot-plug can replace the monitor without
// changing its display name or resolution. Do not cache a Screen across it.
internal sealed record DesktopOutput(nint Monitor, Rectangle Area, Rectangle Desktop, string Device = "")
{
    internal bool Disconnected => Device.Equals("WinDisc", StringComparison.OrdinalIgnoreCase);

    public static DesktopOutput? Read()
    {
        nint monitor = MonitorFromPoint(Point.Empty, 1);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfoW(monitor, ref info) || (info.Flags & 1) == 0) return null;
        var area = Rectangle.FromLTRB(info.Left, info.Top, info.Right, info.Bottom);
        var desktop = new Rectangle(GetSystemMetrics(76), GetSystemMetrics(77),
            GetSystemMetrics(78), GetSystemMetrics(79));
        if (area.Width <= 0 || area.Height <= 0 || !desktop.Contains(area)) return null;
        return new DesktopOutput(monitor, area, desktop, info.Device);
    }

    // From the shared primary image to the middle of the corresponding pixel
    // in Windows' full desktop. Secondary monitors can have negative origins.
    internal Point Map(ushort x, ushort y)
    {
        static int Axis(int value, int length, int offset, int extent)
        {
            long pixel = (value * (length - 1L) + 32767) / 65535 + offset;
            return (int)((2 * pixel + 1) * 32768 / extent);
        }
        return new Point(Axis(x, Area.Width, Area.Left - Desktop.Left, Desktop.Width),
                         Axis(y, Area.Height, Area.Top - Desktop.Top, Desktop.Height));
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size, Left, Top, Right, Bottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}
