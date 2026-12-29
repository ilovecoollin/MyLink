using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;

namespace MyLink;

internal sealed partial class PersonalService
{
    private static readonly HttpMessageInvoker WebSocketTransport = new(NewHandler());

    // Keep the application-level ping distinct from WebSocket protocol keepalives.
    // A busy directory may keep sending updates while the server still needs a ping.
    private static async Task Heartbeat(ClientWebSocket socket, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(25));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                await socket.SendAsync("ping"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, ct);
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
        deadline.CancelAfter(TimeSpan.FromSeconds(80));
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
                await Me(profile, ct); // Re-check both instance and revocation before each reconnect.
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
                var heartbeat = Heartbeat(socket, stream.Token);
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        var data = await Receive(socket, ct);
                        if (data.AsSpan().SequenceEqual("pong"u8)) continue;
                        var devices = JsonSerializer.Deserialize<Device[]>(data, JsonSerializerOptions.Web) ?? throw new JsonException();
                        foreach (var device in devices) Label(device.Name);
                        if (!ct.IsCancellationRequested) update(devices);
                        seconds = 1;
                    }
                }
                finally
                {
                    stream.Cancel();
                    await heartbeat;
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
