using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyLink;

internal sealed record HostPolicy(bool Screen, bool Input, bool Audio, bool Text, bool Import, bool Export,
    bool TrustedOnly, string[] Trusted)
{
    internal static HostPolicy Default => new(true, true, true, true, true, true, false, []);
    internal static HostPolicy Closed => new(false, false, false, false, false, false, true, []);
    internal bool AcceptId(string peer) => Screen && (!TrustedOnly || Trusted.Contains(peer));
    internal bool Clipboard => Input && (Text || Import || Export);
    internal byte Flags => (byte)((Input ? 1 : 0) | (Audio ? 2 : 0) | (Text ? 4 : 0) |
        (Import ? 8 : 0) | (Export ? 16 : 0));
    internal bool AllowsStart(PasteKind kind, int files) =>
        kind == PasteKind.Tree ? Import : kind == PasteKind.Begin && (files == 0 ? Text : Import);
}

internal sealed record Visit(Guid Key, DateTimeOffset Started, string Peer, bool Outgoing, string Mode,
    long Seconds, string Result)
{
    [JsonIgnore] public string Time => Started.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss");
    [JsonIgnore] public string Direction => Outgoing ? "連出" : "連入";
    [JsonIgnore] public string Duration => Seconds < 0 ? "—" :
        $"{Seconds / 3600:00}:{Seconds / 60 % 60:00}:{Seconds % 60:00}";
}

// Local data only. A damaged log must never reset the host's sharing restrictions.
internal sealed class LocalSecurity(string path)
{
    internal const int Limit = 300;
    private HostPolicy? policy;
    private Visit[]? history;
    internal bool PolicyError { get; private set; }
    internal bool HistoryError { get; private set; }
    internal HostPolicy Policy
    {
        get
        {
            if (policy != null) return policy;
            try
            {
                var value = Read(path, HostPolicy.Default);
                Validate(value);
                return policy = value;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                PolicyError = true;
                return policy = HostPolicy.Closed;
            }
        }
    }

    internal IReadOnlyList<Visit> History
    {
        get
        {
            if (history != null) return history;
            try
            {
                var rows = Read<Visit[]>(path + ".log", []);
                if (rows.Length > Limit || rows.Any(r => r == null || r.Peer == null)) throw new InvalidDataException();
                return history = rows;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                HistoryError = true;
                return history = [];
            }
        }
    }

    private static T Read<T>(string file, T initial) where T : class
    {
        byte[] data;
        try
        {
            using var input = File.OpenRead(file);
            if (input.Length is <= 0 or > 1048576) throw new InvalidDataException();
            data = new byte[input.Length];
            input.ReadExactly(data);
        }
        catch (FileNotFoundException) { return initial; }
        catch (DirectoryNotFoundException) { return initial; }
        var json = ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
        try
        {
            return JsonSerializer.Deserialize<T>(json, new JsonSerializerOptions { RespectRequiredConstructorParameters = true })
                ?? throw new InvalidDataException();
        }
        finally { CryptographicOperations.ZeroMemory(json); }
    }

    private static void Write<T>(string file, T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        var tmp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(tmp, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            File.Move(tmp, file, true);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); if (File.Exists(tmp)) File.Delete(tmp); }
    }

    private static void Validate(HostPolicy value)
    {
        if (value.Trusted == null || value.Trusted.Length > 200 || !value.Trusted.All(AssistIdentity.Valid) ||
            value.Trusted.Distinct().Count() != value.Trusted.Length) throw new InvalidDataException();
    }

    internal void Save(HostPolicy value)
    {
        Validate(value);
        Write(path, value);
        policy = value;
        PolicyError = false;
    }

    internal void Record(Visit row)
    {
        try
        {
            var rows = History;
            if (HistoryError) return;
            var next = rows.Where(x => x.Key != row.Key).Prepend(row).Take(Limit).ToArray();
            Write(path + ".log", next);
            history = next;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { HistoryError = true; }
    }

    internal void Clear()
    {
        Write<Visit[]>(path + ".log", []);
        history = [];
        HistoryError = false;
    }
}
