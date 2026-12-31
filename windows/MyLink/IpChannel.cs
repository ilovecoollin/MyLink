using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace MyLink;

internal readonly record struct IpTarget(IPAddress Address, int Port)
{
    internal const int DefaultPort = 21118;
    public override string ToString() => Port == DefaultPort ? Address.ToString() : $"{Address}:{Port}";
    internal static bool LooksLikeIp(string text) => text.Contains('.') || text.Contains(':');

    internal static bool TryParse(string text, out IpTarget target)
    {
        target = default;
        string[] parts = text.Trim().Split(':');
        int port = DefaultPort;
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork || address.ToString() != parts[0] ||
            (!LanAddress.Private(address) && !IPAddress.IsLoopback(address)) ||
            (parts.Length == 2 && (!parts[1].All(char.IsAsciiDigit) || !int.TryParse(parts[1], out port) ||
                port is < 1024 or > 65535))) return false;
        target = new(address, port);
        return true;
    }

    internal static bool Allowed(LanAddress local, IPAddress peer) =>
        // Only isolated test windows provide a loopback interface. LanAddress.Local never does.
        IPAddress.IsLoopback(local.Address) ? IPAddress.IsLoopback(peer) :
        local.Host && LanAddress.Private(peer) && !peer.Equals(local.Address) &&
        (!local.OnLink(peer) || local.Contains(peer));

    internal LanAddress Source(LanAddress[] candidates, Func<IPAddress,int>? lookup = null)
    {
        var address = Address;
        if (candidates.Any(a => a.Address.Equals(address))) throw new ClientError("請輸入另一台電腦的 IP 位址。");
        int index = (lookup ?? LanAddress.BestInterface)(address);
        foreach (var a in candidates.OrderByDescending(a => a.OnLink(address)))
            if (a.Interface == index && (index > 0 || IPAddress.IsLoopback(a.Address)) && Allowed(a, address)) return a;
        throw new ClientError("找不到可到達此 IP 的私有網路。請檢查網卡、VPN 或跨網段路由。");
    }
}

// One TLS connection carries all traffic. The receiver uses its own persistent
// certificate, not a public CA. Bind the SRP identity to that exact certificate
// on BOTH ends. A first-use certificate alone never authorizes a desktop.
internal sealed class IpChannel : IDisposable
{
    private const SslProtocols Versions = SslProtocols.Tls12 | SslProtocols.Tls13;
    private const string Protocol = "MyLink-IP/1";
    private sealed record Auth(string Type, string? Exchange = null, string? Proof = null, string? Salt = null, int Speed = 0);
    private readonly TcpClient client;
    private readonly SslStream stream;
    private readonly SemaphoreSlim writing = new(1);
    private readonly CancellationTokenSource stop = new();
    internal DesktopLan.Route Selected { get; private set; }
    internal string Fingerprint { get; private set; } = "";
    internal static bool ValidPin(string? s) => s is { Length: 64 } && s.All(char.IsAsciiHexDigitUpper);
    internal static string Pin(X509Certificate cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);

    internal IpChannel(TcpClient socket, LanAddress local)
    {
        client = socket;
        client.NoDelay = true;
        stream = new SslStream(socket.GetStream());
        var peer = ((IPEndPoint)socket.Client.RemoteEndPoint!).Address;
        Selected = new(local.Address, peer, !local.OnLink(peer), local.Mbps);
    }

    private void Speed(int remote)
    {
        if (remote is < 0 or > 1_000_000) throw new InvalidDataException();
        Selected = Selected with { Mbps = Math.Min(Selected.Mbps, remote) };
    }

    private async Task<Auth> Receive(CancellationToken ct)
    {
        var length = new byte[2];
        await stream.ReadExactlyAsync(length, ct);
        int size = BinaryPrimitives.ReadUInt16BigEndian(length);
        if (size is < 1 or > 2048) throw new InvalidDataException();
        var data = new byte[size];
        await stream.ReadExactlyAsync(data, ct);
        return JsonSerializer.Deserialize<Auth>(data) ?? throw new InvalidDataException();
    }

    private async Task Send(Auth msg, CancellationToken ct)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(msg);
        var length = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)payload.Length));
        await stream.WriteAsync(length, ct);
        await stream.WriteAsync(payload, ct);
    }

    private static unsafe AssistPassword.Viewer Respond(string pin, SecureString password, Auth msg)
    {
        var ptr = Marshal.SecureStringToGlobalAllocUnicode(password);
        try { return new(pin, new ReadOnlySpan<char>(ptr.ToPointer(), password.Length), msg.Salt, msg.Exchange); }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(ptr); }
    }

    internal async Task Authenticate(SecureString password, string? expected, CancellationToken ct)
    {
        bool changed = false;
        try
        {
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = Selected.Peer.ToString(), EnabledSslProtocols = Versions, AllowTlsResume = false,
                AllowRenegotiation = false, CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert == null) return false;
                    Fingerprint = Pin(cert);
                    changed = expected != null && expected != Fingerprint;
                    return !changed;
                }
            }, ct);
        }
        catch (AuthenticationException) when (changed)
        {
            throw new ClientError("這個 IP 的裝置身分已變更，已停止連線。請核對電腦，移除舊紀錄後再手動連線。");
        }
        if (!ValidPin(Fingerprint) || changed) throw new AuthenticationException();
        await Send(new(Protocol, Speed: Selected.Mbps), ct);
        var challenge = await Receive(ct);
        if (challenge.Type == "locked") throw new ClientError("對方已暫停密碼驗證，請稍後再試。");
        if (challenge.Type == "busy") throw new ClientError("對方正在使用中或已暫停接收。");
        if (challenge.Type != "challenge") throw new InvalidDataException();
        Speed(challenge.Speed);
        var viewer = await Task.Run(() => Respond(Fingerprint, password, challenge), ct);
        await Send(new("proof", viewer.Exchange, viewer.Proof), ct);
        var answer = await Receive(ct);
        if (answer.Type == "denied") throw new IpPasswordRejected();
        if (answer.Type != "accepted") throw new InvalidDataException();
        CryptographicOperations.ZeroMemory(viewer.Verify(answer.Proof));
        await Send(new("ready"), ct);
    }

    // Called on the UI dispatcher. Serialize verifications and commit the
    // attempt even if the peer closes its socket while verification runs.
    internal string? Refusal { get; private set; }
    internal async Task<bool> Accept(X509Certificate2 certificate, IpReceiver receiver,
        ConnectionFeatures settings, Func<bool> available, CancellationToken ct)
    {
        await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate, EnabledSslProtocols = Versions,
            AllowTlsResume = false, AllowRenegotiation = false
        }, ct);
        var hello = await Receive(ct);
        if (hello.Type != Protocol) return false;
        if (!available() || settings.Value.Locked)
        {
            Refusal = settings.Value.Locked ? "暫時鎖定" : "未接受連線";
            await Send(new(settings.Value.Locked ? "locked" : "busy"), ct);
            return false;
        }
        var host = await Task.Run(() => new AssistPassword.Host(receiver.Credential), ct);
        await Send(new("challenge", host.Exchange, Salt: Convert.ToBase64String(receiver.Credential.Salt),
            Speed: Selected.Mbps), ct);
        Speed(hello.Speed);
        var response = await Receive(ct);
        if (response.Type != "proof" || !available()) return false;
        string proof;
        try
        {
            var result = await Task.Run(() => host.Verify(response.Exchange, response.Proof));
            CryptographicOperations.ZeroMemory(result.Key);
            proof = result.Proof;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ReferenceEquals(receiver, settings.Value.Receiver)) settings.RecordProof(false);
            Refusal = "驗證失敗";
            await Send(new("denied"), ct);
            return false;
        }
        if (!available()) return false;
        settings.RecordProof(true);
        await Send(new("accepted", Proof: proof), ct);
        return (await Receive(ct)).Type == "ready" && available();
    }

    internal async Task Write(byte[] data, bool control)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        timeout.CancelAfter(3000);
        var ct = timeout.Token;
        await writing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A single TLS record for small input messages keeps latency low.
            var header = new byte[data.Length <= 1024 ? data.Length + 5 : 5];
            header[0] = control ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), data.Length);
            if (header.Length > 5) data.CopyTo(header, 5);
            await stream.WriteAsync(header, ct).ConfigureAwait(false);
            if (header.Length == 5) await stream.WriteAsync(data, ct).ConfigureAwait(false);
        }
        finally { writing.Release(); }
    }

    internal async Task<(byte[] Data, bool Control)> Read(int max)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        timeout.CancelAfter(5000);
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
        if (header[0] > 1 || size < 1 || size > (header[0] == 1 ? 1024 : max)) throw new InvalidDataException();
        var data = new byte[size];
        await stream.ReadExactlyAsync(data, timeout.Token).ConfigureAwait(false);
        return (data, header[0] == 1);
    }

    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
        client.Dispose();
        stream.Dispose();
        stop.Dispose();
    }
}

internal sealed class IpPasswordRejected : Exception;
