using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;

namespace MyLink;

internal sealed partial class PersonalService
{
    private static readonly HttpMessageInvoker WebSocketTransport = new(NewHandler());

    private bool supportsSpeed, supportsLiveRename;
    private readonly ConcurrentDictionary<Profile, LiveConnection> connections = new();

    private sealed class LiveConnection(ClientWebSocket socket, Guid instance, Guid current)
    {
        // ClientWebSocket permits only one send at a time. Never hold this lock
        // during a speed download or while waiting for a directory broadcast.
        private readonly SemaphoreSlim writes = new(1);
        private TaskCompletionSource<bool>? confirmation;
        private string? requested;

        public async Task Send(string text, CancellationToken ct)
        {
            await writes.WaitAsync(ct);
            try { await socket.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(), WebSocketMessageType.Text, true, ct); }
            finally { writes.Release(); }
        }

        public async Task<bool> TryRename(string name)
        {
            if (socket.State != WebSocketState.Open || confirmation != null) return false;
            requested = name;
            confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(1400));
            try
            {
                await Send($"rename:{instance:D}:{name}", timeout.Token);
                return await confirmation.Task.WaitAsync(timeout.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or InvalidOperationException or IOException)
            {
                return false;
            }
            finally { confirmation = null; requested = null; }
        }

        public void Received(Device[] devices)
        {
            if (confirmation != null && devices.Any(d => d.Id == current && d.Name == requested))
                confirmation.TrySetResult(true);
        }

        public void Disconnected() => confirmation?.TrySetResult(false);
    }

    private async Task SampleSpeed(LiveConnection connection, Profile profile, CancellationToken ct)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,new Uri(Address+"/api/speed"));
            request.Headers.Add("Cookie",SessionCookie(profile));
            request.Headers.CacheControl=new CacheControlHeaderValue {NoStore=true};
            var watch=Stopwatch.StartNew();
            using var response=await Http.SendAsync(request,limit.Token);
            if (!response.IsSuccessStatusCode) return;
            var data=await response.Content.ReadAsByteArrayAsync(limit.Token);
            if (data.Length!=65536) return;
            int kbps=(int)Math.Min(999999,data.Length*8/Math.Max(1,watch.Elapsed.TotalMilliseconds));
            await connection.Send($"speed:{kbps}", ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or IOException)
        {
            await connection.Send("speed:0", ct);
        }
    }

    // Workers auto-respond to ping without running a query. Keep probes
    // independent so a slow download cannot delay either pings or renames.
    private async Task KeepAlive(ClientWebSocket socket, LiveConnection connection, Profile profile,
        bool speed, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(speed ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(2));
        try
        {
            if (speed) await SampleSpeed(connection, profile, ct);
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (speed) await SampleSpeed(connection, profile, ct);
                else await connection.Send("ping", ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is WebSocketException or IOException or InvalidOperationException)
        {
            socket.Abort();
        }
    }

    private static async Task<byte[]> Receive(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var data = new MemoryStream();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        while (true)
        {
            var frame = await socket.ReceiveAsync(buffer.AsMemory(), deadline.Token);
            if (frame.MessageType == WebSocketMessageType.Close && (int?)socket.CloseStatus == 4001)
                throw new ClientError("已登出或裝置已移除，請重新登入或配對。", 401);
            if (frame.MessageType != WebSocketMessageType.Text || data.Length + frame.Count > 256 * 1024)
                throw new WebSocketException();
            data.Write(buffer, 0, frame.Count);
            if (frame.EndOfMessage) return data.ToArray();
        }
    }

    public async Task Watch(Profile profile, Action<Device[]> update, Action interrupted, CancellationToken ct)
    {
        int seconds = 1;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var state = await Me(profile, ct); // Re-check both instance and revocation before each reconnect.
                using var socket = new ClientWebSocket();
                socket.Options.SetRequestHeader("Origin", Address);
                socket.Options.SetRequestHeader("Cookie", SessionCookie(profile));
                var uri = new UriBuilder(origin) { Scheme = origin.Scheme == "https" ? "wss" : "ws", Path = "/api/live" };
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(12));
                    await socket.ConnectAsync(uri.Uri, WebSocketTransport, timeout.Token);
                }
                using var stream = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var connection = new LiveConnection(socket, profile.Instance, state.Current);
                if (supportsLiveRename) connections[profile] = connection;
                var heartbeat = KeepAlive(socket, connection, profile, false, stream.Token);
                var speed = supportsSpeed ? KeepAlive(socket, connection, profile, true, stream.Token) : Task.CompletedTask;
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        var data = await Receive(socket, ct);
                        if (data.AsSpan().SequenceEqual("pong"u8)) continue;
                        var devices = JsonSerializer.Deserialize<Device[]>(data, JsonSerializerOptions.Web) ?? throw new JsonException();
                        foreach (var device in devices) Label(device.Name);
                        connection.Received(devices);
                        if (!ct.IsCancellationRequested) update(devices);
                        seconds = 1;
                    }
                }
                finally
                {
                    connections.TryRemove(new KeyValuePair<Profile, LiveConnection>(profile, connection));
                    connection.Disconnected();
                    stream.Cancel();
                    await Task.WhenAll(heartbeat, speed);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or WebSocketException or IOException
                or OperationCanceledException or ClientError { Status: 429 or >= 500 })
            {
                if (ct.IsCancellationRequested) return;
                interrupted();
                await Task.Delay(TimeSpan.FromSeconds(seconds + Random.Shared.NextDouble()), ct);
                seconds = Math.Min(30, 2 * seconds);
            }
        }
    }
}
