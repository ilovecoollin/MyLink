using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyLink;

internal sealed class ClientError(string message, int status = 0) : Exception(message)
{
    public int Status { get; } = status;
}

// A live socket belongs to a specific deployment, device registration and
// login. Changing local display or sharing preferences must not orphan it.
internal readonly record struct ConnectionKey(string Address, Guid Instance, string? Browser, string? Session)
{
    public override string ToString() => Address;
}

internal sealed record Profile(string Address, Guid Instance, string? Browser = null, string? Session = null,
    bool PauseDesktop = false, int? DesktopIdleMinutes = null, Dictionary<Guid, string>? DeviceAliases = null,
    Dictionary<Guid, CardTag>? DeviceTags = null)
{
    internal int IdleMinutes => DesktopIdleMinutes is >= 0 and <= 1440 ? DesktopIdleMinutes.Value : 30;
    internal ConnectionKey Connection => new(Address, Instance, Browser, Session);

    private const string Label = "[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?";

    public static Uri Parse(string input)
    {
        string address = input.Trim();
        // Validate the original string, before Uri can normalize userinfo, dot paths or backslashes.
        if (address.Length > 160 || !address.All(char.IsAscii) ||
            !Regex.IsMatch(address.ToLowerInvariant(), $@"\Ahttps://{Label}\.{Label}\.workers\.dev/?\z"))
            throw new ClientError("請貼上部署精靈提供的完整 HTTPS 網址，不含帳密、連接埠或路徑。");
        return new Uri(address);
    }

    public static bool Token(string? value) => value != null && Regex.IsMatch(value, @"\A[A-Za-z0-9_-]{43}\z");
    public override string ToString() => Address;
}

// The only persisted secrets are two random opaque cookies, never the administrator or activation key.
internal sealed class ProfileStore(string path)
{
    internal AssistIdentity Companion => new(path + ".assist");
    public static ProfileStore Default => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyLink", "Client", "personal.dat"));

    public Profile? Read()
    {
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > 16384) throw new InvalidDataException();
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try
        {
            var profile = JsonSerializer.Deserialize<Profile>(bytes) ?? throw new InvalidDataException();
            if (profile.Instance == Guid.Empty || profile.Address is null ||
                Profile.Parse(profile.Address).GetLeftPart(UriPartial.Authority) != profile.Address ||
                !Profile.Token(profile.Browser) || (profile.Session != null && !Profile.Token(profile.Session)))
                throw new InvalidDataException();
            return profile;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public void Save(Profile profile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var plain = JsonSerializer.SerializeToUtf8Bytes(profile);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var protectedBytes = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            if (protectedBytes.Length > 16384) throw new InvalidDataException();
            File.WriteAllBytes(temp, protectedBytes);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            File.Delete(temp);
        }
    }

    public void Forget() => File.Delete(path);
}
