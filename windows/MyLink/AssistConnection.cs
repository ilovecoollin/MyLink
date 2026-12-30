using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace MyLink;

// This identity is independent of the personal profile. Create it before the
// first network request so an interrupted registration is always idempotent.
internal sealed class AssistIdentity(string path)
{
    internal RecentConnections Recents { get; } = new(path + ".recent");
    internal ConnectionFeatures Features { get; } = new(path + ".features");
    internal static AssistIdentity Default => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyLink", "Client", "assist.dat"));
    private sealed record State(string Secret, string? Number, bool Paused, string[] Blocked,
        AccessVerifier? Credential = null, int Failures = 0, long LockedUntil = 0, bool PreferQuick = false);
    private State? state;
    internal string? Number => state?.Number;
    internal bool Paused => state?.Paused == true;
    internal AccessVerifier? Credential => state?.Credential;
    internal bool PreferQuick => Credential != null && state!.PreferQuick;
    internal bool Locked => state != null && state.LockedUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal void SetAccess(AccessVerifier? verifier) => Write(state! with
        { Credential = verifier, Failures = 0, LockedUntil = 0, PreferQuick = verifier != null });
    internal void Prefer(bool quick)
    {
        if (Credential != null && state!.PreferQuick != quick) Write(state with { PreferQuick = quick });
    }
    internal void FailedAccess()
    {
        int failures = state!.Failures + 1;
        var next = failures < 5 ? state with { Failures = failures } :
            state with { Failures = 0, LockedUntil = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300 };
        // A storage error must not leave this process accepting unlimited retries.
        state = next;
        Write(next);
    }
    internal void SuccessfulAccess()
    {
        if (state!.Failures != 0 || state.LockedUntil != 0) Write(state with { Failures = 0, LockedUntil = 0 });
    }
    internal bool ResumeAccess()
    {
        if (!File.Exists(path)) return false;
        try { Load(); return PreferQuick && !Paused; }
        catch { return false; }
    }
    internal bool Blocked(string number) => state!.Blocked.Contains(number);
    internal static bool Valid(string? n) => n is { Length: 9 } && n[0] != '0' && n.All(char.IsAsciiDigit);
    internal static string Format(string n) => $"{n[..3]} {n[3..6]} {n[6..]}";
    internal string Load()
    {
        if (state == null)
        {
            if (!File.Exists(path))
                Write(new(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), null, false, []));
            else
            {
                if (new FileInfo(path).Length > 16384) throw new InvalidDataException();
                var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
                try
                {
                    var value = JsonSerializer.Deserialize<State>(bytes);
                    if (value?.Secret is not { Length: 64 } || !value.Secret.All(char.IsAsciiHexDigitUpper) ||
                        (value.Number != null && !Valid(value.Number)) || value.Blocked == null ||
                        value.Failures is < 0 or > 4 || value.LockedUntil < 0 ||
                        (value.Credential != null && (value.Number == null ||
                            value.Credential is not { Salt.Length: 32, Verifier.Length: 384 })))
                        throw new InvalidDataException();
                    state = value;
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
        }
        return state!.Secret;
    }
    internal void Bind(string? number)
    {
        if (!Valid(number) || (Number != null && Number != number)) throw new InvalidDataException();
        if (Number == null) Write(state! with { Number = number });
    }
    internal void Pause(bool pause) => Write(state! with { Paused = pause });
    internal void Block(string number) =>
        Write(state! with { Blocked = state!.Blocked.Append(number).Distinct().TakeLast(256).ToArray() });
    internal int BlockCount => state?.Blocked.Length ?? 0;
    internal void Unblock() => Write(state! with { Blocked = [] });
    private void Write(State value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            File.Move(temp, path, overwrite: state != null);
            state = value;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            File.Delete(temp);
        }
    }
}

internal sealed record AssistEvent(string Type, Guid Id = default, string? Number = null, string? Peer = null,
    string? Key = null, Guid? Ticket = null, bool? Control = null, bool Access = false,
    string? Salt = null, string? Exchange = null, string? Proof = null);

internal sealed class AssistConnection : IDisposable
{
    internal static readonly Uri Center = new("wss://mylink-assist.ilovecoollin.workers.dev/v1/live");
    internal static readonly Guid Protocol = new("818f86d1-76c9-4097-b950-081f89a71cf0");
    private static readonly HttpMessageInvoker Transport = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10)
    });
    private readonly ClientWebSocket socket = new();
    private readonly SemaphoreSlim writes = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private bool disposed;
    public bool Connected => !disposed && socket.State == WebSocketState.Open;
    public bool SupportsAccess { get; private set; }

    // Personal mode only needs the ID. Closing immediately after hello never
    // handles invitations, enables password access or changes the chosen mode.
    internal async Task Register(Uri uri, AssistIdentity identity, CancellationToken ct)
    {
        if (uri != Center && !(uri.Scheme == "ws" && uri.IsLoopback)) throw new InvalidDataException();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + identity.Load());
        socket.Options.SetRequestHeader("X-MyLink-Access", "srp1");
        socket.Options.KeepAliveInterval = Timeout.InfiniteTimeSpan;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await socket.ConnectAsync(uri, Transport, deadline.Token);
        var hello = await Receive(deadline.Token);
        if (disposed) return;
        if (hello.Binary || Parse(hello.Bytes) is not { Type: "hello" } welcome) throw new InvalidDataException();
        identity.Bind(welcome.Number);
        SupportsAccess = welcome.Access;
    }

    public async Task Run(Uri uri, AssistIdentity identity, Action online, Action<AssistEvent> signal,
        Action<byte[]> receive)
    {
        await Register(uri, identity, CancellationToken.None);
        if (disposed) return;
        online();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
        var pulse = Pulse(timer,lifetime.Token);
        try
        {
            while (Connected)
            {
                var (bytes,binary) = await Receive(lifetime.Token);
                if (disposed) return;
                if (binary) receive(bytes);
                else if (!bytes.AsSpan().SequenceEqual("pong"u8)) signal(Parse(bytes));
            }
        }
        finally
        {
            timer.Dispose();
            await pulse;
        }
    }
    private static AssistEvent Parse(byte[] raw) =>
        JsonSerializer.Deserialize<AssistEvent>(raw, JsonSerializerOptions.Web) ?? throw new InvalidDataException();

    private async Task Pulse(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct)) await Send("ping"u8.ToArray(),false);
        }
        catch { if (!disposed) socket.Abort(); }
    }
    private async Task<(byte[] Bytes, bool Binary)> Receive(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(78));
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), limit.Token);
            bool binary = part.MessageType == WebSocketMessageType.Binary;
            if (part.MessageType == WebSocketMessageType.Close ||
                message.Length + part.Count > (binary ? 262144 : 1024)) throw new WebSocketException();
            message.Write(buffer,0,part.Count);
            if (part.EndOfMessage) return (message.ToArray(), binary);
        }
    }
    internal Task Signal(object value) => Send(JsonSerializer.SerializeToUtf8Bytes(value), false);
    internal async Task Send(byte[] bytes, bool binary)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        await writes.WaitAsync(timeout.Token);
        try
        {
            await socket.SendAsync(bytes.AsMemory(),binary ? WebSocketMessageType.Binary : WebSocketMessageType.Text,
                true,timeout.Token);
        }
        finally { writes.Release(); }
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        socket.Abort();
        socket.Dispose();
        lifetime.Dispose();
    }
}
