using System.Text.RegularExpressions;

namespace MyLink;

internal sealed record InvitationLink(string Address, Guid Instance, string Secret)
{
    public override string ToString() => Address;

    public static InvitationLink Parse(string input)
    {
        var parts = input.Trim().Split("/#mli1=", StringSplitOptions.None);
        if (parts.Length != 2) throw new ClientError("請貼上完整的 MyLink 同事邀請，不能使用私人配對碼。");
        var address = Profile.Parse(parts[0]).GetLeftPart(UriPartial.Authority);
        var payload = parts[1].Split('.');
        if (parts[0].EndsWith('/') || payload.Length != 2 || !Guid.TryParseExact(payload[0], "D", out var id)
            || id == Guid.Empty || !Profile.Token(payload[1]))
            throw new ClientError("邀請格式不符，請向同事索取完整連結。");
        return new(address, id, payload[1]);
    }
}

internal sealed record Collaboration(Guid Id, string Purpose, string Sender, string? Guest, string Phase,
    string? Code, long Expires, bool HostConfirmed, bool GuestConfirmed, string? Invite, string? Ticket)
{
    public override string ToString() => Phase;
}

// A guest uses a new service client with no profile. Never forward cookies, the private
// device name or the address of the guest's own service to the inviter.
internal sealed partial class PersonalService
{
    public async Task<Collaboration?> Collaborate(Profile? host, Guid instance, string action, object? fields = null)
    {
        if (host != null || action == "preview")
        {
            var config = await Inspect(host);
            if (config.Instance != instance) throw new ClientError("邀請的服務識別碼不符，已停止。");
            if (config.Collaboration != 1) throw new ClientError("邀請方的個人服務需要更新至 M1.3。");
        }
        var body = System.Text.Json.JsonSerializer.SerializeToNode(fields ?? new { })!.AsObject();
        body["instance"] = instance;
        using var response = await Request("collab/" + (host == null ? "guest/" : "") + action,
            body, host == null ? null : SessionCookie(host));
        if (action is "stop" or "decline") return null;
        var result = await Read<Collaboration>(response);
        if (result.Id == Guid.Empty || result.Purpose is not ("file" or "assist") ||
            result.Phase is not ("open" or "checking" or "ready") ||
            (result.Phase != "open" && (!Regex.IsMatch(result.Code ?? "", @"\A[0-9]{6}\z") || result.Guest == null)) ||
            (action == "create" && !Profile.Token(result.Invite)) ||
            (action == "accept" && !Profile.Token(result.Ticket)))
            throw new ClientError("協作回應格式不符，已停止。");
        Label(result.Sender);
        if (result.Guest != null) Label(result.Guest);
        return result;
    }
}
