using System.IO;
using System.Runtime.InteropServices;

namespace MyLink;

// Never sweep or recursively delete the user's destination. A small private
// receipt identifies a random workspace we exclusively created there. All
// payload bytes stay on the destination volume, including during verification.
internal sealed class PastePlace
{
    private const string Prefix = ".MyLink-";
    private const string Suffix = ".partial";
    private readonly string root, receipt;
    private string? work;
    private static readonly object gate = new();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, nint security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileExW(string from, string to, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetDiskFreeSpaceExW(string path, out ulong available, out ulong total, out ulong free);

    internal PastePlace(string cache, string destination, string key)
    {
        root = destination;
        receipt = Path.Combine(cache, key + ".resume");
    }

    private static void CheckFolder(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException();
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
    }

    internal void CheckSpace(long remaining)
    {
        if (!GetDiskFreeSpaceExW(root, out var free, out _, out _) || free < (ulong)remaining + 64UL * 1024 * 1024)
            throw new PasteSpace();
    }

    private static string? ReadReceipt(string path)
    {
        var f = new FileInfo(path);
        if (!f.Exists || f.Length is 0 or > 131072 || (f.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        var dir = File.ReadAllText(path);
        var name = Path.GetFileName(dir);
        if (name.Length != Prefix.Length + 32 + Suffix.Length || !name.StartsWith(Prefix, StringComparison.Ordinal) ||
            !name.EndsWith(Suffix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[Prefix.Length..^Suffix.Length], "N", out _)) return null;
        CheckFolder(Path.GetDirectoryName(dir)!);
        return dir;
    }

    internal string Open()
    {
        lock (gate)
        {
            CheckFolder(root);
            var saved = ReadReceipt(receipt);
            // If the user removed a partial folder, start a clean paste.
            if (saved != null && !Directory.Exists(saved)) File.Delete(receipt);
            if (saved != null && string.Equals(Path.GetDirectoryName(saved), root, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(saved) && File.GetLastWriteTimeUtc(receipt) >= DateTime.UtcNow.AddDays(-1))
            {
                CheckFolder(saved);
                File.SetLastWriteTimeUtc(receipt, DateTime.UtcNow);
                work = saved;
                return work;
            }

            string path = Path.Combine(root, Prefix + Guid.NewGuid().ToString("N") + Suffix);
            if (!CreateDirectoryW(path, 0)) throw new IOException();
            try
            {
                File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
                using var stream = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(stream);
                writer.Write(path);
                work = path;
                return path;
            }
            catch { Directory.Delete(path); throw; }
        }
    }

    // The committed tree is a sibling of the .part files. Renames never
    // overwrite, merge into existing folders or copy across volumes.
    internal static string Numbered(string name, bool folder, int number)
    {
        string ext = folder ? "" : Path.GetExtension(name);
        if (ext.Length == name.Length) ext = "";
        string stem = name[..(name.Length - ext.Length)];
        string suffix = $" ({number}){ext}";
        int n = Math.Min(stem.Length, 255 - suffix.Length);
        if (n < 1) throw new IOException();
        if (char.IsHighSurrogate(stem[n - 1])) n--;
        return stem[..n] + suffix;
    }

    internal bool Publish(string[] paths)
    {
        CheckFolder(work!);
        bool renamed = false;
        foreach (string source in paths)
        {
            CheckFolder(Path.GetDirectoryName(source)!);
            var name = Path.GetFileName(source);
            bool folder = Directory.Exists(source);
            for (int i = 1; ; i++)
            {
                var candidate = i == 1 ? name : Numbered(name, folder, i);
                var dest = Path.Combine(root, candidate);
                if (MoveFileExW(source, dest, 0)) break;
                if (i >= 100000 || !Path.Exists(dest)) throw new IOException();
                renamed = true;
            }
        }
        return renamed;
    }

    internal void DiscardPaused()
    {
        lock (gate)
        {
            try
            {
                if (work != null && ReadReceipt(receipt) == work && !PasteTree.Active(work)) Remove(receipt, work);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal void Close(bool keep)
    {
        if (work == null) return;
        lock (gate)
        {
            try
            {
                if (keep) File.SetLastWriteTimeUtc(receipt, DateTime.UtcNow);
                else Remove(receipt, work);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void Remove(string file, string path)
    {
        if (Directory.Exists(path))
        {
            CheckFolder(path);
            foreach (string part in Directory.EnumerateFiles(path, "*.part"))
                if (int.TryParse(Path.GetFileNameWithoutExtension(part), out _) &&
                    !File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint)) File.Delete(part);
            Directory.Delete(path);
        }
        File.Delete(file);
    }

    internal static void Sweep(string cache)
    {
        foreach (var path in Directory.EnumerateFiles(cache, "*.resume"))
        {
            lock (gate)
            {
                try
                {
                    string key = Path.GetFileNameWithoutExtension(path);
                    if (key.Length != 64 || !key.All(char.IsAsciiHexDigit) ||
                        File.GetLastWriteTimeUtc(path) >= DateTime.UtcNow.AddDays(-1)) continue;
                    if (ReadReceipt(path) is { } work && !PasteTree.Active(work)) Remove(path, work);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
        }
    }
}
