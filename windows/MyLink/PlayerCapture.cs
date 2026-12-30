using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace MyLink;

internal enum VideoStatus : byte { Normal, Restored, Black }

// A window and a display can be presented on different graphics surfaces.
// Limit the second WGC source to the foreground MPC-HC video on the shared display.
// Never read the player's file, change its settings or write to a mapped texture.
internal sealed class PlayerCapture : IDisposable
{
    private PlayerWindow? candidate;
    private GraphicsCapture? capture;
    private int darkFrames;
    private bool failed, hasFrame, patched;

    internal bool Pending => darkFrames > 0 && !failed;
    internal VideoStatus Status => patched ? VideoStatus.Restored :
        failed || darkFrames >= 6 ? VideoStatus.Black : VideoStatus.Normal;

    private void Reset(PlayerWindow? next)
    {
        capture?.Dispose();
        capture = null;
        candidate = next;
        darkFrames = 0;
        failed = hasFrame = patched = false;
    }

    internal byte[] Encode(Bitmap desktop, Rectangle display, bool direct, bool updated, bool highBandwidth = false,
        VideoQuality preference = VideoQuality.Auto, VideoMotion? motion = null)
    {
        bool previous = patched;
        patched = false;
        try
        {
            var current = PlayerWindow.Find(display);
            if (current != candidate) Reset(current);
            if (current is { } window && !failed)
            {
                var dest = window.RelativeTo(display);
                if (!Black(desktop, dest)) Reset(null);
                else if (++darkFrames >= 3)
                {
                    capture ??= GraphicsCapture.Open(window.Bounds, window.Handle);
                    bool fresh = capture.Update(window.Bounds, false);
                    hasFrame |= fresh;
                    if (hasFrame && (fresh || updated))
                    {
                        return capture.WithPixels(window.Bounds, pixels =>
                        {
                            var source = window.RelativeTo(window.Bounds);
                            // Check z-order, sharing bounds and display affinity again after readback.
                            if (Black(pixels, source) || PlayerWindow.Find(display) != window)
                                return WindowsSurface.Encode(desktop, direct, highBandwidth: highBandwidth, preference: preference);
                            motion?.Observe(pixels, Environment.TickCount64);
                            patched = true;
                            return WindowsSurface.Encode(desktop, direct, patch: new(pixels, source, dest), highBandwidth: highBandwidth, preference: preference);
                        });
                    }
                    if (!updated && !fresh) { patched = previous; return []; }
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Window resized, closed, denied or unavailable. Never switch capture
            // APIs in response to a player failure. Keep the monitor session intact.
            Reset(candidate);
            failed = true;
        }
        if (updated) motion?.Observe(desktop, Environment.TickCount64);
        return updated || previous ? WindowsSurface.Encode(desktop, direct, highBandwidth: highBandwidth, preference: preference) : [];
    }

    internal static bool Black(Bitmap bitmap, Rectangle rect)
    {
        // Avoid letterboxing and tolerate a pointer over an otherwise solid black plane.
        int colored = 0;
        for (int row = 1; row <= 7; row++)
            for (int col = 1; col <= 9; col++)
            {
                var p = bitmap.GetPixel(rect.Left + rect.Width * col / 10, rect.Top + rect.Height * row / 8);
                if ((p.R > 8 || p.G > 8 || p.B > 8) && ++colored > 1) return false;
            }
        return true;
    }

    public void Dispose() => Reset(null);
}

internal readonly record struct PlayerPatch(Bitmap Pixels, Rectangle Source, Rectangle Destination)
{
    internal void Draw(Graphics g, Size full, Size scaled)
    {
        // Round inward so neither window borders nor neighboring controls get painted over.
        double x = (double)scaled.Width / full.Width, y = (double)scaled.Height / full.Height;
        var target = Rectangle.FromLTRB((int)Math.Ceiling(Destination.Left * x),
            (int)Math.Ceiling(Destination.Top * y), (int)(Destination.Right * x), (int)(Destination.Bottom * y));
        g.DrawImage(Pixels, target, Source, GraphicsUnit.Pixel);
    }
}

internal readonly record struct PlayerWindow(nint Handle, Rectangle Bounds, Rectangle Visible)
{
    internal Rectangle RelativeTo(Rectangle area) =>
        new(Visible.X - area.X, Visible.Y - area.Y, Visible.Width, Visible.Height);

    internal static PlayerWindow? Find(Rectangle display)
    {
        var h = GetForegroundWindow();
        if (h == 0 || !IsWindowVisible(h) || IsIconic(h) || Class(h) != "MediaPlayerClassicW" ||
            !GetWindowDisplayAffinity(h, out var flags) || flags != 0 ||
            DwmGetWindowAttribute(h, 9, out Rect frame, 16) != 0 ||
            !display.Contains(frame.Area)) return null;

        // K-Lite's MPC Video Renderer uses a VRWindow inside the playback view.
        nint video = 0;
        EnumChildWindows(h, (child, _) =>
        {
            if (IsWindowVisible(child) && Class(child) == "VRWindow") video = child;
            return video == 0;
        }, 0);
        if (video == 0 || !GetWindowRect(video, out var view) || !frame.Area.Contains(view.Area)) return null;
        var visible = view.Area;
        // Only crop out our own sharing strip at the edge. If any other window
        // overlaps the video, use the monitor only, even if the overlap is black.
        var above = GetWindow(h, 3); // GW_HWNDPREV
        for (int i = 0; above != 0; above = GetWindow(above, 3))
        {
            if (++i > 256) return null;
            if (!IsWindowVisible(above) || IsIconic(above)) continue;
            if (!GetWindowRect(above, out var other)) return null;
            if (!other.Area.IntersectsWith(visible)) continue;
            if (DwmGetWindowAttribute(above, 14, out int cloaked, 4) == 0 && cloaked != 0) continue;
            GetWindowThreadProcessId(above, out uint pid);
            if (pid != Environment.ProcessId || other.Area.Height > visible.Height / 4) return null;
            if (other.Area.Top <= visible.Top)
                visible = Rectangle.FromLTRB(visible.Left, other.Area.Bottom, visible.Right, visible.Bottom);
            else if (other.Area.Bottom >= visible.Bottom)
                visible.Height = other.Area.Top - visible.Top;
            else return null;
        }
        if (visible.Width < 120 || visible.Height < 80 || GetForegroundWindow() != h) return null;
        return new(h, frame.Area, visible);
    }

    private static string Class(nint h)
    {
        var name = new StringBuilder(96);
        GetClassName(h, name, name.Capacity);
        return name.ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle Area => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }
    private delegate bool EnumChild(nint child, nint param);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetWindow(nint h, uint command);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint h, out Rect rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint h);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint h);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint h, out uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint h, StringBuilder name, int count);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint h, EnumChild callback, nint param);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint h, uint id, out Rect rect, int bytes);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint h, uint id, out int value, int bytes);
}
