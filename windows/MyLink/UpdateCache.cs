using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace MyLink;

// One payload on disk, one fixed-size record per independent byte range.
// A record is only a restart hint. Check the actual bytes before reusing it,
// and always verify the complete installer against the release digest.
internal sealed class UpdateCache : IDisposable
{
    internal const int BlockSize = 2 * 1024 * 1024;
    private const int RecordSize = 4 + 32;
    private readonly SoftwareUpdate release;
    private readonly string store, payload, journal;
    private readonly FileStream data, map;
    private readonly int[] saved;
    internal int Count => saved.Length;
    internal int Saved(int index) => saved[index];
    internal int Length(int index) => (int)Math.Min(BlockSize, release.Size - Start(index));
    internal static long Start(int index) => (long)index * BlockSize;

    private static string Folder(SoftwareUpdate release, string root) =>
        Path.Combine(root, $"parts-{release.Version}-{release.Size}-{release.Sha256}");

    internal static bool HasProgress(SoftwareUpdate release, string root)
    {
        var dir = Folder(release, root);
        try
        {
            return new FileInfo(Path.Combine(dir, "blocks.dat")) is { Exists: true, Length: >= RecordSize } &&
                new FileInfo(Path.Combine(dir, "installer.partial")) is { Exists: true, Length: > 0 };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal UpdateCache(SoftwareUpdate release, string root)
    {
        this.release = release;
        saved = new int[(release.Size + BlockSize - 1) / BlockSize];
        store = Folder(release, root);
        payload = Path.Combine(store, "installer.partial");
        journal = Path.Combine(store, "blocks.dat");
        Directory.CreateDirectory(root);
        CheckPath(root);
        Directory.CreateDirectory(store);
        CheckPath(store);
        data = Open(payload);
        try { map = Open(journal); }
        catch { data.Dispose(); throw; }
    }

    private static void CheckPath(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException();
    }

    private static FileStream Open(string path)
    {
        if (new FileInfo(path).LinkTarget != null) throw new IOException();
        if (File.Exists(path)) CheckPath(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
            FileOptions.RandomAccess);
    }

    internal long Load(CancellationToken token)
    {
        if (data.Length > release.Size || map.Length > Count * RecordSize) Reset();
        Span<byte> record = stackalloc byte[RecordSize];
        var buffer = new byte[BlockSize];
        long total = 0;
        for (int i = 0; i < Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (RandomAccess.Read(map.SafeFileHandle, record, i * RecordSize) != RecordSize) continue;
            int n = BinaryPrimitives.ReadInt32LittleEndian(record);
            if (n <= 0 || n > Length(i) || Start(i) + n > data.Length) continue;
            if (RandomAccess.Read(data.SafeFileHandle, buffer.AsSpan(0, n), Start(i)) != n ||
                !SHA256.HashData(buffer.AsSpan(0, n)).AsSpan().SequenceEqual(record[4..])) continue;
            saved[i] = n;
            total += n;
        }
        return total;
    }

    internal void ReadPrefix(int i, byte[] buffer)
    {
        int n = saved[i];
        if (n > 0 && RandomAccess.Read(data.SafeFileHandle, buffer.AsSpan(0, n), Start(i)) != n)
            throw new IOException();
    }

    // Each worker owns one index until its response ends. A pause or a broken
    // connection commits even the incomplete tail of that block.
    internal void Save(int i, ReadOnlySpan<byte> bytes)
    {
        int previous = saved[i];
        if (bytes.Length <= previous) return;
        if (bytes.Length > Length(i)) throw new InvalidDataException();
        RandomAccess.Write(data.SafeFileHandle, bytes[previous..], Start(i) + previous);
        Span<byte> record = stackalloc byte[RecordSize];
        BinaryPrimitives.WriteInt32LittleEndian(record, bytes.Length);
        SHA256.HashData(bytes, record[4..]);
        RandomAccess.Write(map.SafeFileHandle, record, i * RecordSize);
        saved[i] = bytes.Length;
    }

    internal void Reset()
    {
        Array.Clear(saved);
        map.SetLength(0);
        data.SetLength(0);
    }

    internal async Task<string> Publish(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        for (int i = 0; i < Count; ++i)
            if (Saved(i) != Length(i)) throw new InvalidDataException();
        data.Position = 0;
        try { await release.Verify(data, token); }
        catch (InvalidDataException)
        {
            Reset();
            throw;
        }
        token.ThrowIfCancellationRequested();
        var folder = Path.Combine(Path.GetDirectoryName(store)!, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var installer = Path.Combine(folder, Path.GetFileName(release.Url.AbsolutePath));
        data.Dispose();
        File.Move(payload, installer);
        map.Dispose();
        try
        {
            File.Delete(journal);
            Directory.Delete(store);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return installer;
    }

    public void Dispose()
    {
        map.Dispose();
        data.Dispose();
    }
}
