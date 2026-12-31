using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyLink;

// Only authenticated outgoing peers. IP history uses a canonical endpoint
// plus a pinned certificate. Never associate a password by address alone.
internal sealed class RecentConnections(string path)
{
    internal sealed record Entry(string Number, DateTimeOffset Seen, bool Password, byte[]? ProtectedPassword, string? Nickname = null, string? Pin = null, CardTag? Tag = null)
    {
        [JsonIgnore] public bool Favorite => Tag?.Favorite == true;
        [JsonIgnore] public string? GroupTitle { get; internal set; }
        [JsonIgnore] public string Title => Nickname ?? Mode;
        [JsonIgnore] public string Subtitle => Nickname == null ? LastUsed : Mode;
        [JsonIgnore] public string Tile => MainWindow.CardColor(Number);
        [JsonIgnore] public string Color => "#8695AB";
        [JsonIgnore] public string Marker => "";
        [JsonIgnore] public string Detail => $"{Hint} · {Mode} · {LastUsed}";
        [JsonIgnore] public bool CanConnect => true;
        [JsonIgnore] public bool IsIp => Pin != null;
        public string Label => IsIp ? Number : "ID " + AssistIdentity.Format(Number);
        public string LastUsed => Seen.ToLocalTime().ToString("yyyy/MM/dd HH:mm");
        public bool Remembered => ProtectedPassword != null;
        public string Mode => Remembered ? "已記住密碼" : Password ? "需輸入密碼" : "需對方同意";
        public string Hint => Remembered ? "雙擊自動連線" : Password ? "雙擊輸入密碼" : "雙擊請求協助";
    }

    private static bool Valid(string number, string? pin) => pin == null ? AssistIdentity.Valid(number) :
        IpChannel.ValidPin(pin) && IpTarget.TryParse(number, out var endpoint) && endpoint.ToString() == number;

    private const int Capacity = 30;
    private const int SavedCapacity = 200;
    private const int MaxBytes = 1024 * 1024;
    private Entry[]? entries;
    internal IReadOnlyList<Entry> Items => entries ??= Read();

    private Entry[] Read()
    {
        if (!File.Exists(path)) return [];
        if (new FileInfo(path).Length > MaxBytes) throw new InvalidDataException();
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try
        {
            var items = JsonSerializer.Deserialize<Entry[]>(bytes) ?? throw new InvalidDataException();
            if (items.Length > Capacity + SavedCapacity || items.Any(e => e == null || !Valid(e.Number, e.Pin) || (e.IsIp && !e.Password) ||
                e.ProtectedPassword is { Length: 0 or > 2048 } || (e.Remembered && !e.Password)) ||
                items.DistinctBy(e => e.Number).Count() != items.Length) throw new InvalidDataException();
            return items;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void Save(Entry[] items)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(items);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var data = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            if (data.Length > MaxBytes) throw new InvalidDataException();
            File.WriteAllBytes(temp, data);
            File.Move(temp, path, true);
            entries = items;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            File.Delete(temp);
        }
    }

    internal void Connected(string number, bool password, byte[]? secret, string? pin = null, DeviceGroups? groups = null)
    {
        if (!Valid(number, pin) || pin != null && !password) throw new InvalidDataException();
        var old = Items.FirstOrDefault(i => i.Number == number);
        if (old != null && old.Pin != pin) throw new InvalidDataException();
        // An attended session must not discard a previous explicit opt-in.
        if (!password) secret = old?.ProtectedPassword;
        var next = new Entry(number, DateTimeOffset.UtcNow, password || secret != null, secret, old?.Nickname, pin, old?.Tag);
        // The normal 30-entry history rotates independently of saved cards.
        int ordinary = 0;
        Save(Items.Where(i => i.Number != number).Prepend(next)
            .Where(i => Saved(i, groups) || ++ordinary <= Capacity).ToArray());
    }

    private static bool Saved(Entry entry, DeviceGroups? groups) => entry.Favorite ||
        entry.Tag?.Group is Guid id && (groups == null || groups.Names.ContainsKey(id) || groups.Unavailable);

    internal void Organize(string number, CardTag tag, DeviceGroups groups)
    {
        var entry = Items.Single(i => i.Number == number);
        if (tag.Saved && !Saved(entry, groups) && Items.Count(i => Saved(i, groups)) >= SavedCapacity)
            throw new ClientError($"最多可保留 {SavedCapacity} 張收藏或已分組的連線卡片。");
        Save(Items.Select(i => i.Number == number ? i with { Tag = tag.Saved ? tag : null } : i).ToArray());
    }

    internal void SetAlias(string number, string? nickname) =>
        Save(Items.Select(i => i.Number == number ? i with { Nickname = nickname } : i).ToArray());

    internal void ForgetAll() =>
        Save(Items.Select(i => i with { ProtectedPassword = null }).ToArray());

    internal void Forget(string number) =>
        Save(Items.Select(i => i.Number == number ? i with { ProtectedPassword = null } : i).ToArray());

    internal void Remove(string number) => Save(Items.Where(i => i.Number != number).ToArray());

    private static byte[] Scope(string local, string remote) =>
        Encoding.ASCII.GetBytes($"MyLink.Quick.v1/{local}/{remote}");

    // Keep each saved password protected even while the list is displayed.
    internal static byte[] Protect(string local, string remote, SecureString password)
    {
        var bytes = new byte[password.Length * 2];
        var ptr = Marshal.SecureStringToGlobalAllocUnicode(password);
        try
        {
            Marshal.Copy(ptr, bytes, 0, bytes.Length);
            return ProtectedData.Protect(bytes, Scope(local, remote), DataProtectionScope.CurrentUser);
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(ptr);
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal static SecureString Open(string local, Entry entry)
    {
        var bytes = ProtectedData.Unprotect(entry.ProtectedPassword!, Scope(local, entry.Number),
            DataProtectionScope.CurrentUser);
        try
        {
            if (bytes.Length is 0 or > 512 || bytes.Length % 2 != 0) throw new InvalidDataException();
            var password = new SecureString();
            foreach (char c in MemoryMarshal.Cast<byte,char>(bytes)) password.AppendChar(c);
            password.MakeReadOnly();
            return password;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
