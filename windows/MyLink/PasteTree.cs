using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace MyLink;

// A tree is ordered parent-first. A length of -1 is a directory, including an
// empty directory. Only one name component is ever taken from a wire packet.
internal sealed record PasteEntry(int Parent, string Name, long Length, long Stamp)
{
    internal const int MaxEntries = 100_000, MaxDepth = 256;
    internal bool Directory => Length == -1;

    internal byte[] Encode(int id)
    {
        var packet = PasteWire.Message(PasteKind.Entry, id, 20 + PasteWire.Utf8.GetByteCount(Name));
        var body = packet.AsSpan(PasteWire.Header);
        BinaryPrimitives.WriteInt32LittleEndian(body, Parent);
        BinaryPrimitives.WriteInt64LittleEndian(body[4..], Length);
        BinaryPrimitives.WriteInt64LittleEndian(body[12..], Stamp);
        PasteWire.Utf8.GetBytes(Name, body[20..]);
        return packet;
    }

    internal static PasteEntry Decode(ReadOnlySpan<byte> body)
    {
        if (body.Length is <= 20 or > 1040) throw new InvalidDataException();
        var entry = new PasteEntry(BinaryPrimitives.ReadInt32LittleEndian(body), PasteWire.Utf8.GetString(body[20..]),
            BinaryPrimitives.ReadInt64LittleEndian(body[4..]), BinaryPrimitives.ReadInt64LittleEndian(body[12..]));
        if (!PasteWire.SafeName(entry.Name) || entry.Length < -1 || entry.Parent < -1) throw new InvalidDataException();
        return entry;
    }
}

internal sealed class PasteSelection
{
    internal readonly List<(PasteEntry Entry, string Path)> Items = [];
    internal long Total { get; private set; }

    internal bool Renamed { get; private set; }

    internal static PasteSelection Read(string[] paths, CancellationToken token, bool numberRoots = false)
    {
        if (paths.Length == 0) throw new PasteError("請先複製檔案或資料夾。");
        var selection = new PasteSelection();
        var nextNumber = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Visit(IEnumerable<string> siblings, int parent, int depth)
        {
            // Bound the sort even for a very wide directory. Stable traversal
            // lets a fresh clipboard gesture reproduce the same manifest.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (parent >= 0) siblings = siblings.Take(PasteEntry.MaxEntries + 1).Order(StringComparer.OrdinalIgnoreCase);
            foreach (var path in siblings)
            {
                token.ThrowIfCancellationRequested();
                if (depth > PasteEntry.MaxDepth || selection.Items.Count >= PasteEntry.MaxEntries)
                    throw new PasteError("每批最多 100,000 個項目，資料夾最多 256 層。請分批複製。");
                var file = new FileInfo(Path.TrimEndingDirectorySeparator(path));
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new PasteError("請先下載雲端檔案，並移除符號連結或資料夾接合點。");
                bool directory = file.Attributes.HasFlag(FileAttributes.Directory);
                string name = file.Name;
                if (!PasteWire.SafeName(name)) throw new PasteError("檔名無效，請重新複製。");
                if (!names.Add(name))
                {
                    if (parent != -1 || !numberRoots) throw new PasteError("同層有重名，請分批複製。");
                    int number = nextNumber.GetValueOrDefault(file.Name, 2);
                    do
                    {
                        token.ThrowIfCancellationRequested();
                        name = PastePlace.Numbered(file.Name, directory, number++);
                    } while (!names.Add(name));
                    nextNumber[file.Name] = number;
                    selection.Renamed = true;
                }
                var entry = new PasteEntry(parent, name, directory ? -1 : file.Length, file.LastWriteTimeUtc.Ticks);
                int index = selection.Items.Count;
                selection.Items.Add((entry, file.FullName));
                if (directory) Visit(Directory.EnumerateFileSystemEntries(file.FullName), index, depth + 1);
                else selection.Total = checked(selection.Total + entry.Length);
            }
        }
        Visit(paths, -1, 1);
        return selection;
    }

    // One background reader, a bounded queue and incremental hashing. On a
    // retry the prefix is checked from disk but never sent across the network.
    internal byte[] Produce(long offset, int id, int limit, ChannelWriter<byte[]> output, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var scratch = new byte[128 * 1024];
        try
        {
            foreach (var (entry, path) in Items)
            {
                token.ThrowIfCancellationRequested();
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                    File.GetLastWriteTimeUtc(path).Ticks != entry.Stamp) throw new PasteChanged();
                if (entry.Directory) continue;
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    65536, FileOptions.SequentialScan);
                if (file.Length != entry.Length) throw new PasteChanged();
                for (long end = Math.Min(file.Length, offset); file.Position < end;)
                {
                    token.ThrowIfCancellationRequested();
                    int n = (int)Math.Min(scratch.Length, end - file.Position);
                    file.ReadExactly(scratch, 0, n);
                    hash.AppendData(scratch, 0, n);
                    offset -= n;
                }
                while (file.Position < entry.Length)
                {
                    token.ThrowIfCancellationRequested();
                    int n = (int)Math.Min(limit, entry.Length - file.Position);
                    var packet = PasteWire.Message(PasteKind.Data, id, n);
                    file.ReadExactly(packet, PasteWire.Header, n);
                    hash.AppendData(packet, PasteWire.Header, n);
                    if (!output.TryWrite(packet)) output.WriteAsync(packet, token).AsTask().GetAwaiter().GetResult();
                }
            }
            return hash.GetHashAndReset();
        }
        finally { output.TryComplete(); }
    }
}

internal sealed class PasteChanged() : Exception;
internal sealed class PasteSpace() : IOException;

// Incomplete files have numeric names outside the published CF_HDROP tree.
// Resume state contains neither sender paths nor any desktop credentials.
internal sealed class PasteTree : IDisposable
{
    private readonly string root;
    private readonly string? destination;
    private PastePlace? place;
    private readonly int count;
    private readonly long total;
    private readonly List<(PasteEntry Entry, int Depth)> entries = [];
    private readonly Dictionary<int, HashSet<string>> siblings = [];
    private readonly IncrementalHash identity = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly IncrementalHash content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private FileStream? file;
    private int cursor;
    private long declared, received, retained;
    private string? partial, published;
    private bool keep;
    private static readonly HashSet<string> active = new(StringComparer.OrdinalIgnoreCase);

    internal PasteTree(string cache, string scope, ReadOnlySpan<byte> begin, string? destination = null)
    {
        if (begin.Length != 12) throw new InvalidDataException();
        root = cache;
        count = BinaryPrimitives.ReadInt32LittleEndian(begin);
        total = BinaryPrimitives.ReadInt64LittleEndian(begin[4..]);
        if (count is < 1 or > PasteEntry.MaxEntries || total < 0) throw new InvalidDataException();
        this.destination = destination;
        if (destination != null) identity.AppendData(Encoding.UTF8.GetBytes("drop\0" + destination.ToUpperInvariant() + "\0"));
        identity.AppendData(Encoding.UTF8.GetBytes(scope));
        identity.AppendData(begin);
    }

    internal bool Add(ReadOnlySpan<byte> body)
    {
        if (entries.Count >= count) throw new InvalidDataException();
        var e = PasteEntry.Decode(body);
        if (e.Parent >= entries.Count || e.Parent >= 0 && !entries[e.Parent].Entry.Directory)
            throw new InvalidDataException();
        int depth = e.Parent < 0 ? 1 : entries[e.Parent].Depth + 1;
        if (!siblings.TryGetValue(e.Parent, out var names))
            siblings[e.Parent] = names = new(StringComparer.OrdinalIgnoreCase);
        if (!names.Add(e.Name) || depth > PasteEntry.MaxDepth || e.Length > total - declared)
            throw new InvalidDataException();
        if (!e.Directory) declared += e.Length;
        entries.Add((e, depth));
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, body.Length);
        identity.AppendData(length);
        identity.AppendData(body);
        return entries.Count == count;
    }

    private string Part(int index) => Path.Combine(partial!, $"{index}.part");
    private static void CheckPath(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
    }

    internal PastePlace? Checkpoint => place;

    internal long Open(CancellationToken token)
    {
        if (entries.Count != count || total != declared || partial != null) throw new InvalidDataException();
        Directory.CreateDirectory(root);
        CheckPath(root);
        PasteStaging.Sweep(root);
        var key = Convert.ToHexString(identity.GetHashAndReset());
        if (destination != null) place = new PastePlace(root, destination, key);
        string path = place?.Open() ?? Path.Combine(root, "partial-" + key);
        lock (active)
        {
            if (!active.Add(path)) throw new IOException();
            partial = path;
        }
        if (place == null) Directory.CreateDirectory(path);
        CheckPath(path);
        Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        long offset = 0;
        for (int i = 0; i < entries.Count; ++i)
        {
            token.ThrowIfCancellationRequested();
            long length = entries[i].Entry.Length;
            if (length <= 0) continue;
            var existing = new FileInfo(Part(i));
            if (!existing.Exists) break;
            CheckPath(existing.FullName);
            if (existing.Length > length) throw new InvalidDataException();
            offset += existing.Length;
            if (existing.Length < length) break;
        }
        try
        {
            if (place != null) place.CheckSpace(total - offset);
            else if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace - 64L * 1024 * 1024 < total - offset)
                throw new PasteSpace();
        }
        catch (PasteSpace) { keep = offset > 0; throw; }
        retained = offset;
        return offset;
    }

    // Re-read the prefix before accepting more data. A changed source with
    // preserved timestamps or a damaged .part must never become a shell drop.
    internal void Restore(long offset, CancellationToken token)
    {
        var scratch = new byte[128 * 1024];
        while (received < offset)
        {
            token.ThrowIfCancellationRequested();
            OpenFile();
            int n = (int)Math.Min(scratch.Length, Math.Min(offset - received, file!.Length - file.Position));
            if (n <= 0) throw new InvalidDataException();
            file.ReadExactly(scratch, 0, n);
            content.AppendData(scratch, 0, n);
            received += n;
            CloseFull();
        }
    }

    private void OpenFile()
    {
        if (file != null) return;
        while (cursor < entries.Count && entries[cursor].Entry.Length <= 0) cursor++;
        if (cursor >= entries.Count || partial == null) throw new InvalidDataException();
        string path = Part(cursor);
        CheckPath(partial);
        if (File.Exists(path)) CheckPath(path);
        file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 65536,
            FileOptions.SequentialScan);
    }

    private void CloseFull()
    {
        if (file!.Position != entries[cursor].Entry.Length) return;
        file.Dispose();
        file = null;
        cursor++;
    }

    internal void Write(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty || data.Length > total - received) throw new InvalidDataException();
        OpenFile();
        if (data.Length > entries[cursor].Entry.Length - file!.Position || file.Position != file.Length)
            throw new InvalidDataException();
        file.Write(data);
        content.AppendData(data);
        received += data.Length;
        CloseFull();
    }

    internal PasteContent Complete(byte[]? digest, CancellationToken token)
    {
        if (partial == null || received != total || file != null || digest?.Length != 32)
            throw new InvalidDataException();
        if (!content.GetHashAndReset().AsSpan().SequenceEqual(digest)) throw new PasteChanged();
        CheckPath(partial);
        published = Path.Combine(place == null ? root : partial, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(published);
        var roots = new List<string>();
        var directories = new Dictionary<int, string>();
        for (int i = 0; i < entries.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var e = entries[i].Entry;
            string parent = e.Parent == -1 ? published : directories[e.Parent];
            CheckPath(parent);
            var dest = Path.Combine(parent, e.Name);
            if (Path.Exists(dest)) throw new InvalidDataException();
            if (e.Directory)
            {
                Directory.CreateDirectory(dest);
                directories.Add(i, dest);
            }
            else
            {
                if (e.Length == 0) File.Create(dest).Dispose();
                else
                {
                    string source = Part(i);
                    CheckPath(source);
                    if (new FileInfo(source).Length != e.Length) throw new InvalidDataException();
                    File.Move(source, dest);
                }
                File.WriteAllText(dest + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", Encoding.ASCII);
            }
            if (e.Parent == -1) roots.Add(dest);
        }
        return new(null, roots.ToArray());
    }

    internal bool Save(PasteContent content) => place!.Publish(content.Files);

    internal void Published() => published = null;

    internal void Interrupt()
    {
        if (partial != null && (received > 0 || retained > 0) && published == null) keep = true;
    }

    internal static bool Active(string dir)
    {
        lock (active) return active.Contains(dir);
    }

    public void Dispose()
    {
        identity.Dispose();
        content.Dispose();
        try { file?.Dispose(); }
        finally
        {
            if (published != null) PasteStaging.Remove(published);
            if (partial != null)
            {
                try
                {
                    if (place != null) place.Close(keep);
                    else if (keep) Directory.SetLastWriteTimeUtc(partial, DateTime.UtcNow);
                    else PasteStaging.Remove(partial);
                }
                finally { lock (active) active.Remove(partial); }
            }
        }
    }
}
