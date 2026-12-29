using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MyLink;

// The adapter only exists while we own this handle. Windows also removes
// software devices when the process exits unexpectedly.
internal sealed class VirtualMonitor : SafeHandleZeroOrMinusOneIsInvalid
{
    private VirtualMonitor() : base(true) { }

    internal static VirtualMonitor Connect()
    {
        var result = new VirtualMonitor();
        Marshal.ThrowExceptionForHR(ConnectDisplay(out var handle));
        result.SetHandle(handle);
        return result;
    }

    protected override bool ReleaseHandle()
    {
        SwDeviceClose(handle);
        return true;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.System32)]
    [DllImport("MyLinkDisplay.dll", ExactSpelling = true)]
    private static extern int ConnectDisplay(out nint device);
    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.System32)]
    [DllImport("MyLinkDisplay.dll", ExactSpelling = true)]
    internal static extern int DisplayBridgeVersion();
    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.System32)]
    [DllImport("MyLinkDisplay.dll", ExactSpelling = true)]
    internal static extern void PreferFullHD();
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern void SwDeviceClose(nint device);
}

// A phantom desktop can have a resolution and a primary Screen while there
// are no connected monitors. Count the monitor children, not the adapters.
internal readonly record struct MonitorState(bool Physical, bool Virtual, bool PrimaryVirtual)
{
    internal static MonitorState Read()
    {
        bool real = false, synthetic = false, primary = false;
        var gpu = new Display { Size = Marshal.SizeOf<Display>() };
        var monitor = new Display { Size = gpu.Size };
        for (uint i = 0; EnumDisplayDevices(null, i, ref gpu, 0); i++)
        {
            if ((gpu.Flags & 1) == 0) continue;
            for (uint j = 0; EnumDisplayDevices(gpu.Name, j, ref monitor, 0); j++)
            {
                if ((monitor.Flags & 1) == 0) continue;
                if (gpu.Description == "Virtual Display Driver")
                {
                    synthetic = true;
                    primary |= (gpu.Flags & 4) != 0;
                }
                else real = true;
            }
        }
        return new(real, synthetic, primary);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Display
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? name, uint index, ref Display device, uint flags);
}
