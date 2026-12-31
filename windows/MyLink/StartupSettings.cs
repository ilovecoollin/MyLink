using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace MyLink;

// Only the user's explicit toggle can add a shortcut. Never repair a removed
// registration on startup, on update, or while reading a connection profile.
internal sealed class StartupSettings(string folder, string executable, string clientDirectory)
{
    internal const string Arguments = "--startup";
    internal const string Name = "MyLink Personal.lnk";
    internal static StartupSettings Current => new(
        Environment.GetFolderPath(Environment.SpecialFolder.Startup),
        Environment.ProcessPath ?? "",
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyLink", "Client"));

    internal string Link => Path.Combine(folder, Name);
    private string Preference => Path.Combine(clientDirectory, "start-in-tray");
    internal bool Minimize => File.Exists(Preference);
    internal void SetMinimize(bool enabled)
    {
        if (enabled)
        {
            Directory.CreateDirectory(clientDirectory);
            if (!Minimize) File.Open(Preference, FileMode.CreateNew, FileAccess.Write).Dispose();
        }
        else if (Minimize) File.Delete(Preference);
        if (Minimize != enabled) throw new IOException();
    }

    internal enum Registration { None, Enabled, Conflict, Unavailable }
    internal Registration Status()
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder) ||
            !Path.IsPathFullyQualified(executable) || !File.Exists(executable)) return Registration.Unavailable;
        try
        {
            if (!File.Exists(Link)) return Registration.None;
            if (File.GetAttributes(Link).HasFlag(FileAttributes.ReparsePoint)) return Registration.Conflict;
            var shell = (IShellLink)new ShellLink();
            try
            {
                ((IPersistFile)shell).Load(Link, 0);
                var path = new StringBuilder(32768);
                var args = new StringBuilder(32768);
                shell.GetPath(path, path.Capacity, 0, 4); // SLGP_RAWPATH, do not try to resolve a missing target.
                shell.GetArguments(args, args.Capacity);
                return string.Equals(path.ToString(), executable, StringComparison.OrdinalIgnoreCase) &&
                    args.ToString() == Arguments ? Registration.Enabled : Registration.Conflict;
            }
            finally { Marshal.FinalReleaseComObject(shell); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return Registration.Unavailable; }
    }

    internal void SetEnabled(bool enabled)
    {
        var existing = Status();
        if (existing is Registration.Conflict or Registration.Unavailable) throw new IOException();
        if (enabled == (existing == Registration.Enabled)) return;
        if (!enabled) File.Delete(Link);
        else
        {
            // Save under a non-launchable name before a no-overwrite rename.
            string temp = Path.Combine(folder, $"MyLink-{Guid.NewGuid():N}.tmp");
            var shell = (IShellLink)new ShellLink();
            try
            {
                shell.SetPath(executable);
                shell.SetArguments(Arguments);
                shell.SetWorkingDirectory(Path.GetDirectoryName(executable)!);
                shell.SetDescription("登入 Windows 時開啟 MyLink Personal");
                ((IPersistFile)shell).Save(temp, true);
                File.Move(temp, Link);
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
                if (File.Exists(temp)) File.Delete(temp);
            }
        }
        if (Status() != (enabled ? Registration.Enabled : Registration.None)) throw new IOException();
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int capacity, nint findData, uint flags);
        void GetIDList();
        void SetIDList();
        void GetDescription();
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory();
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int capacity);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey();
        void SetHotkey();
        void GetShowCmd();
        void SetShowCmd();
        void GetIconLocation();
        void SetIconLocation();
        void SetRelativePath();
        void Resolve();
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
