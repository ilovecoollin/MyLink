using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace MyLink;

// A tag lives with its card. A group name is shared by this Windows user,
// never used as an address or credential lookup key.
internal sealed record CardTag(bool Favorite = false, Guid? Group = null)
{
    public bool Saved => Favorite || Group != null;
}

internal sealed class DeviceGroups(string path)
{
    private Dictionary<Guid, string>? names;
    internal bool Unavailable { get; private set; }
    internal IReadOnlyDictionary<Guid, string> Names => names ??= Read();

    private Dictionary<Guid, string> Read()
    {
        try
        {
            if (!File.Exists(path)) return [];
            if (new FileInfo(path).Length > 131072) throw new InvalidDataException();
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            var list = JsonSerializer.Deserialize<Dictionary<Guid, string>>(bytes) ?? throw new InvalidDataException();
            if (list.ContainsKey(Guid.Empty) || list.Any(g => string.IsNullOrWhiteSpace(g.Value) || g.Value.Length > 32))
                throw new InvalidDataException();
            return list;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Keep the original file and allow connections even if metadata cannot be read.
            Unavailable = true;
            return [];
        }
    }

    internal string? Name(Guid? id) => id is Guid key ? Names.GetValueOrDefault(key) : null;

    internal Guid Save(string input, Guid? existing = null)
    {
        string name = PersonalService.Label(input);
        var next = new Dictionary<Guid,string>(Names);
        if (existing.HasValue && !next.ContainsKey(existing.Value)) throw new ClientError("此分組已不存在。");
        if (name is "全部分組" or "未分組" or "新增分組" || next.Any(g => g.Key != existing &&
            string.Equals(g.Value, name, StringComparison.OrdinalIgnoreCase)))
            throw new ClientError("分組名稱已使用，請換一個名稱。");
        var id = existing ?? Guid.NewGuid();
        next[id] = name;
        Write(next);
        return id;
    }

    internal void Remove(Guid id)
    {
        // IDs are never reused. This also unassigns cards in disconnected
        // profiles without rewriting their stored session or password data.
        var next = new Dictionary<Guid,string>(Names);
        if (next.Remove(id)) Write(next);
    }

    private void Write(Dictionary<Guid,string> next)
    {
        if (Unavailable) throw new ClientError("無法讀取本機分組，請確認 Windows 帳戶和檔案權限。");
        var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(next), null, DataProtectionScope.CurrentUser);
        if (bytes.Length > 131072) throw new ClientError("分組已滿，請先刪除不需要的分組。");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, true);
            names = next;
        }
        finally { File.Delete(temp); }
    }
}
