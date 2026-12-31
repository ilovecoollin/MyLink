using System.Buffers.Binary;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace MyLink;

internal sealed record PasteContent(string? Text, string[] Files);

internal interface IDesktopClipboard
{
    uint Sequence { get; }
    nint Target { get; }
    bool OwnedBy(nint target);
    string Cache { get; }
    string? Destination(nint target);
    IDisposable Arm(Action<nint> paste);
    IDisposable WatchCopies(Action<uint, string[]> add);
    PasteContent Read();
    void Write(PasteContent content);
}

// Access the STA clipboard only in response to an explicit copy or paste. Never ask
// OLE to deserialize an unknown object, or request virtual file streams.
internal sealed class WindowsClipboard : IDesktopClipboard
{
    public uint Sequence => GetClipboardSequenceNumber();
    public nint Target => GetForegroundWindow();
    public string Cache => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MyLink", "Clipboard");
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    [DllImport("user32.dll")] private static extern nint GetOpenClipboardWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    // Applications often use a hidden OLE helper window to own the copy.
    // Accept that window only when it belongs to the foreground application.
    public bool OwnedBy(nint target)
    {
        var owner = GetClipboardOwner();
        return target != 0 && owner != 0 && GetOpenClipboardWindow() == 0 &&
            GetWindowThreadProcessId(target, out uint app) != 0 &&
            GetWindowThreadProcessId(owner, out uint source) != 0 && source == app;
    }

    public string? Destination(nint target) => PasteFolder.Resolve(target);
    public IDisposable Arm(Action<nint> paste) => new PendingShellPaste(paste);
    public IDisposable WatchCopies(Action<uint, string[]> add) => new PendingShellPaste(this, add);

    internal string[]? CopiedFiles(nint target, uint version)
    {
        if (version == 0 || Sequence != version || !OwnedBy(target) || !Clipboard.ContainsFileDropList()) return null;
        var files = Clipboard.GetFileDropList().Cast<string>().ToArray();
        return files.Length > 0 && Sequence == version && OwnedBy(target) ? files : null;
    }

    public PasteContent Read()
    {
        if (Clipboard.ContainsFileDropList()) return new(null, Clipboard.GetFileDropList().Cast<string>().ToArray());
        if (Clipboard.ContainsText()) return new(Clipboard.GetText(), []);
        throw new PasteError("請先在本機複製文字或檔案。");
    }

    public void Write(PasteContent content) => Clipboard.SetDataObject(Formats(content), true);

    internal static DataObject Formats(PasteContent content)
    {
        var data = new DataObject();
        if (content.Text is { } text) data.SetText(text, TextDataFormat.UnicodeText);
        else
        {
            var paths = new StringCollection();
            paths.AddRange(content.Files);
            data.SetFileDropList(paths);
            data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(1))); // DROPEFFECT_COPY
        }
        LocalOnly(data);
        return data;
    }

    internal static void LocalOnly(DataObject data)
    {
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(new byte[4]));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(new byte[4]));
    }
}

internal sealed class PasteError(string message) : Exception(message);

internal enum PasteKind : byte
{
    Ready, Begin, File, Data, Finish, Cancel, Ack, Pasted, Copied, Failed,
    CopyReady, CopyKey, NoSelection,
    TreeReady, Tree, Entry, Resume, Verifying, NoSpace, Changed, Preparing, Interrupted,
    PlaceReady, Offer, Pull, Locate, Located, NotFolder, Saved, Renamed,
    ListReady, ListOffer, ListPull, BatchReady, BatchPull,
    CenterHello, CenterReady, CenterLocate, CenterPull, CenterHold, CenterDrop
}

// The existing ordered, authenticated channel provides integrity and ordering.
// Old clients use Begin/File. Tree transfers use parent indices, never absolute paths.
internal static class PasteWire
{
    internal const byte Marker = 0xD8;
    internal const int Header = 6, Direct = 64 * 1024, Relay = 4000, Batch = 32;
    internal const int LegacyFiles = 128, MaxText = 4 * 1024 * 1024, MaxBatches = 8;
    internal const long LegacyBytes = 2L * 1024 * 1024 * 1024;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal static readonly DesktopInput Probe = new(DesktopAction.Frame, 0x4D4C, 13);
    internal static readonly DesktopInput CopyProbe = new(DesktopAction.Frame, 0x4D4C, 14);

    internal static readonly DesktopInput TreeProbe = new(DesktopAction.Frame, 0x4D4C, 15);
    internal static readonly DesktopInput PlaceProbe = new(DesktopAction.Frame, 0x4D4C, 16);
    internal static readonly DesktopInput ListProbe = new(DesktopAction.Frame, 0x4D4C, 17);
    internal static readonly DesktopInput BatchProbe = new(DesktopAction.Frame, 0x4D4C, 18);

    internal static byte[] BatchRequest(int[] ids)
    {
        var packet = Message(PasteKind.BatchPull, ids[0], (ids.Length - 1) * 4);
        for (int i = 1; i < ids.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(Header + (i - 1) * 4), ids[i]);
        return packet;
    }

    internal static int[]? BatchIds(ReadOnlySpan<byte> packet, int limit)
    {
        int extra = packet.Length - Header;
        if (extra < 4 || extra % 4 != 0 || extra / 4 >= limit) return null;
        var ids = new int[1 + extra / 4];
        for (int i = 0; i < ids.Length; i++)
        {
            int id = BinaryPrimitives.ReadInt32LittleEndian(packet[(2 + i * 4)..]);
            if (id >= 0 || ids.AsSpan(0, i).Contains(id)) return null;
            ids[i] = id;
        }
        return ids;
    }

    internal static byte[] Message(PasteKind kind, int id, int extra = 0)
    {
        var packet = new byte[Header + extra];
        packet[0] = Marker;
        packet[1] = (byte)kind;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(2), id);
        return packet;
    }

    internal static byte[] Begin(int id, int count, long length)
    {
        var packet = Message(PasteKind.Begin, id, 12);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(Header), count);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(Header + 4), length);
        return packet;
    }

    internal static byte[] FileInfo(int id, string name, long length)
    {
        var packet = Message(PasteKind.File, id, 8 + Utf8.GetByteCount(name));
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(Header), length);
        Utf8.GetBytes(name, packet.AsSpan(Header + 8));
        return packet;
    }

    internal static bool SafeName(string name)
    {
        if (name.Length is 0 or > 255 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
              "0123456789¹²³".Contains(stem[3]));
    }
}

// One private holding directory per paste. The shell can still be copying
// CF_HDROP after Ctrl+V returns, so retain successful drops for a grace period.
internal sealed class PasteStaging : IDisposable
{
    private readonly string? folder;
    private readonly List<string> paths = [];
    private readonly HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
    private readonly int count;
    private readonly MemoryStream? text;
    private FileStream? file;
    private long remaining, fileLeft;
    private bool published;

    internal PasteStaging(string root, ReadOnlySpan<byte> begin)
    {
        if (begin.Length != 12) throw new InvalidDataException();
        count = BinaryPrimitives.ReadInt32LittleEndian(begin);
        remaining = BinaryPrimitives.ReadInt64LittleEndian(begin[4..]);
        if (count is < 0 or > PasteWire.LegacyFiles || remaining is < 0 or > PasteWire.LegacyBytes)
            throw new InvalidDataException();
        if (count == 0)
        {
            if (remaining is 0 or > PasteWire.MaxText) throw new InvalidDataException();
            text = new MemoryStream((int)remaining);
            return;
        }
        Directory.CreateDirectory(root);
        if (Linked(root)) throw new IOException();
        Sweep(root);
        var drive = new DriveInfo(Path.GetPathRoot(root)!);
        if (drive.AvailableFreeSpace < remaining + 64 * 1024 * 1024) throw new IOException();
        folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
    }

    private static bool Linked(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    internal static void Remove(string dir)
    {
        try
        {
            if (!Linked(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static void Sweep(string root)
    {
        if (!Directory.Exists(root) || Linked(root)) return;
        PastePlace.Sweep(root);
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(dir);
            bool partial = name.Length == 72 && name.StartsWith("partial-", StringComparison.Ordinal) &&
                name[8..].All(char.IsAsciiHexDigit);
            if ((!partial && !Guid.TryParseExact(name, "N", out _)) || PasteTree.Active(dir)) continue;
            if (Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow.AddDays(-1)) Remove(dir);
        }
    }

    internal void Append(PasteKind kind, ReadOnlySpan<byte> body)
    {
        if (kind == PasteKind.File)
        {
            if (folder == null || fileLeft != 0 || paths.Count >= count || body.Length is <= 8 or > 1028)
                throw new InvalidDataException();
            fileLeft = BinaryPrimitives.ReadInt64LittleEndian(body);
            var name = PasteWire.Utf8.GetString(body[8..]);
            if (fileLeft < 0 || fileLeft > remaining || !PasteWire.SafeName(name) || !names.Add(name) ||
                Linked(folder)) throw new InvalidDataException();
            var path = Path.Combine(folder, name);
            file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
            paths.Add(path);
        }
        else
        {
            if (kind != PasteKind.Data || body.IsEmpty || body.Length > remaining) throw new InvalidDataException();
            if (text != null) text.Write(body);
            else
            {
                if (file == null || body.Length > fileLeft) throw new InvalidDataException();
                file.Write(body);
                fileLeft -= body.Length;
            }
            remaining -= body.Length;
        }
        if (file != null && fileLeft == 0)
        {
            file.Dispose();
            file = null;
            // Preserve Windows attachment checks even when the original
            // file's alternate data streams aren't part of the transfer.
            File.WriteAllText(paths[^1] + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", Encoding.ASCII);
        }
    }

    internal PasteContent Complete()
    {
        if (remaining != 0 || fileLeft != 0 || paths.Count != count) throw new InvalidDataException();
        var value = text == null ? null : PasteWire.Utf8.GetString(text.GetBuffer(), 0, (int)text.Length);
        if (value?.Contains('\0') == true) throw new InvalidDataException();
        return new(value, paths.ToArray());
    }

    internal void Published() => published = true;
    public void Dispose()
    {
        text?.Dispose();
        try { file?.Dispose(); }
        finally
        {
            if (!published && folder != null)
            {
                try
                {
                    if (!Linked(folder))
                    {
                        foreach (string path in paths) File.Delete(path);
                        Directory.Delete(folder);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
