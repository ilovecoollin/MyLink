using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyLink;

internal sealed record ServiceInfo(string Product, int Protocol, Guid Instance, bool? Registration, int Collaboration = 0);
internal sealed record Device(Guid Id, string Name, string Kind, long LastSeen, bool Online, bool Owner);
internal sealed record DirectoryState(string Workspace, Guid Current, bool Owner, Device[] Devices, string? LoginKey);
internal sealed record Pairing(string Code, long Expires);
internal enum Entry { Join, Login, Create }

// Each client uses one immutable origin. Never let a server supply the next URI or a cookie domain.
internal sealed partial class PersonalService(Uri origin)
{
    private static readonly HttpClient Http = new(NewHandler())
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 256 * 1024
    };

    private static SocketsHttpHandler NewHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(3)
    };

    public string Address { get; } = origin.GetLeftPart(UriPartial.Authority);
    private string Prefix => origin.Scheme == "https" ? "__Host-ml_" : "ml_";

    private async Task<HttpResponseMessage> Request(string action, object? data = null,
        string? cookie = null, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(data == null ? HttpMethod.Get : HttpMethod.Post,
            new Uri(origin, "/api/" + action));
        request.Headers.Add("Origin", Address);
        request.Headers.CacheControl = new() { NoStore = true, NoCache = true };
        if (cookie != null) request.Headers.Add("Cookie", cookie);
        if (data != null) request.Content = JsonContent.Create(data);
        var response = await Http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.OK &&
            response.Content.Headers.ContentType?.MediaType == "application/json") return response;
        int status = (int)response.StatusCode;
        response.Dispose();
        throw new ClientError(status switch
        {
            >= 300 and < 400 => "網址要求重新導向，已停止連線。請直接使用原始服務網址。",
            401 when action is "login" or "join" => "登入金鑰或配對碼無效，請確認是否過期或已使用。",
            401 => "登入已到期或裝置已移除，請重新登入或配對。",
            403 when action == "create" => "啟用碼有誤，請核對部署精靈。",
            403 => "沒有權限執行此操作。",
            409 when action.StartsWith("collab/") => "邀請不符，或此裝置已有邀請。請先結束原邀請，或等 30 秒再試。",
            409 => "服務已啟用，請重新檢查網址後改用登入或配對。",
            410 => "邀請已被使用、結束、過期或對方已離線。",
            429 => "嘗試次數過多，請稍後再試。",
            _ => "未收到 MyLink 預期的回應，請檢查網址和服務狀態。"
        }, status);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<T>() ?? throw new JsonException();

    public async Task<ServiceInfo> Inspect(Profile? expected = null, CancellationToken ct = default)
    {
        if (expected != null && expected.Address != Address) throw new ClientError("服務網址不符。");
        using var response = await Request("config", ct: ct);
        var info = await Read<ServiceInfo>(response);
        if (info.Product != "mylink-personal" || info.Protocol != 1 ||
            info.Instance == Guid.Empty || info.Registration == null)
            throw new ClientError("不相容的服務。請使用 MyLink Personal 的部署網址。");
        if (expected != null && expected.Instance != info.Instance)
            throw new ClientError("服務識別碼已變更，未傳送登入資料。請向部署者確認後重新設定。");
        return info;
    }

    private string Extract(HttpResponseMessage response, string name)
    {
        string start = Prefix + name + "=";
        var value = response.Headers.TryGetValues("Set-Cookie", out var cookies)
            ? cookies.FirstOrDefault(v => v.StartsWith(start, StringComparison.Ordinal))?.Split(';')[0][start.Length..]
            : null;
        return Profile.Token(value) ? value! : throw new ClientError("服務未提供有效的登入資料。");
    }

    public static string Label(string name)
    {
        if (name.Trim().Length is < 1 or > 32 || Regex.IsMatch(name, @"[\p{Cc}\p{Cf}]"))
            throw new ClientError("請輸入 1 到 32 個字的名稱。");
        return name.Trim();
    }

    public async Task<(Profile Profile, DirectoryState State)> SignIn(Profile target, Entry mode,
        string name, string kind, string secret, string workspace = "")
    {
        name = Label(name);
        secret = secret.Trim();
        var config = await Inspect(target);
        if (mode == Entry.Create && config.Registration != true)
            throw new ClientError("此服務已完成啟用，請改用管理者登入或配對。");
        var code = Regex.Replace(secret.ToUpperInvariant(), @"[\s-]", "");
        object body = mode switch
        {
            Entry.Create when Regex.IsMatch(secret, @"\Amlp_[A-Za-z0-9_-]{43}\z") =>
                new { name, kind, invite = secret, workspace = Label(workspace) },
            Entry.Login when Regex.IsMatch(secret, @"\Aml1_[A-Za-z0-9_-]{43}\z") =>
                new { name, kind, key = secret },
            Entry.Join when Regex.IsMatch(code, @"\A[A-HJ-NP-Z2-9]{16}\z") => new { name, kind, code },
            _ => throw new ClientError("格式不符，請核對選取的登入方式與貼上的內容。")
        };
        using var response = await Request(mode.ToString().ToLowerInvariant(), body,
            target.Browser == null ? null : Prefix + "browser=" + target.Browser);
        var state = await Read<DirectoryState>(response);
        Validate(state);
        if (mode == Entry.Create && !Regex.IsMatch(state.LoginKey ?? "", @"\Aml1_[A-Za-z0-9_-]{43}\z"))
            throw new ClientError("啟用後未收到有效的管理者金鑰，請檢查服務。");
        return (target with { Browser = Extract(response, "browser"), Session = Extract(response, "session") },
            state with { LoginKey = mode == Entry.Create ? state.LoginKey : null });
    }

    private static void Validate(DirectoryState state)
    {
        if (state.Current == Guid.Empty || state.Devices == null ||
            !state.Devices.Any(d => d.Id == state.Current && d.Owner == state.Owner)) throw new JsonException();
        Label(state.Workspace);
        foreach (var device in state.Devices) Label(device.Name);
    }

    private string SessionCookie(Profile profile) => Profile.Token(profile.Session) ?
        Prefix + "session=" + profile.Session : throw new ClientError("請重新登入。", 401);

    private async Task<T> Authorized<T>(Profile profile, string action, object? body = null, CancellationToken ct = default)
    {
        await Inspect(profile, ct);
        using var response = await Request(action, body, SessionCookie(profile), ct);
        var result = await Read<T>(response);
        if (result is DirectoryState state) Validate(state);
        return result;
    }

    public Task<DirectoryState> Me(Profile p, CancellationToken ct = default) =>
        Authorized<DirectoryState>(p, "me", ct: ct);
    public Task<DirectoryState> Rename(Profile p, string name) =>
        Authorized<DirectoryState>(p, "rename", new { name = Label(name) });
    public Task<DirectoryState> Remove(Profile p, Guid id) => Authorized<DirectoryState>(p, "remove", new { id });
    public Task<Pairing> Pair(Profile p) => Authorized<Pairing>(p, "pair", new { });
    public Task CancelPair(Profile p) => Authorized<JsonElement>(p, "cancel-pair", new { });
    public Task Logout(Profile p) => Authorized<JsonElement>(p, "logout", new { });
}
