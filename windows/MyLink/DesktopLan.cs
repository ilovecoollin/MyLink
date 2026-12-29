using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace MyLink;

internal enum RouteStatus : byte
{
    Checking, NoLocal, NoRemote, DifferentNetwork, InvalidPort, TimedOut, Denied, Unreachable, Failed, Lost, Connected
}

internal enum InputStatus : byte { Ready, Mouse, Keyboard, Reset, Failed }

// Never discover peers by scanning or broadcasting. Exchange candidates only
// inside the authenticated, encrypted call. Bind to the selected interface.
internal readonly record struct LanAddress(IPAddress Address, int Prefix)
{
    internal static bool Private(IPAddress address) => address.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _];

    internal bool Contains(IPAddress other)
    {
        if (Prefix == 32 && Address.Equals(IPAddress.Loopback)) return other.Equals(Address); // test transport
        if (Prefix is < 8 or > 31 || !Private(Address) || !Private(other) || other.Equals(Address)) return false;
        var local = BinaryPrimitives.ReadUInt32BigEndian(Address.GetAddressBytes());
        var remote = BinaryPrimitives.ReadUInt32BigEndian(other.GetAddressBytes());
        var mask = uint.MaxValue << (32 - Prefix);
        return (local & mask) == (remote & mask) &&
            (Prefix == 31 || ((remote & ~mask) != 0 && (remote & ~mask) != ~mask));
    }

    internal static LanAddress[] Local() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up &&
            n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
        .Select(n => (Properties: n.GetIPProperties(), n.Speed))
        .OrderByDescending(n => n.Properties.GatewayAddresses.Any(g => Private(g.Address)))
        .ThenByDescending(n => n.Speed)
        .SelectMany(n => n.Properties.UnicastAddresses)
        .Where(ip => Private(ip.Address) && ip.PrefixLength is >= 8 and <= 31)
        .Select(ip => new LanAddress(ip.Address, ip.PrefixLength)).Distinct().Take(6).ToArray();
}

internal sealed class DesktopLan(Guid instance, Guid id, bool viewer, LanAddress[] addresses, int attempt = 1) : IDisposable
{
    // All control messages including both ephemeral keys travel on the existing relay.
    internal const byte Hello = 0xE0, Invite = 0xE1, Offer = 0xE2, Switch = 0xE3, Back = 0xE4, Lease = 0xE5,
        Protection = 0xE6, CaptureChoice = 0xE7, CaptureStatus = 0xE8,
        VideoReport = 0xE9, ShowPlayer = 0xEA, ReversePort = 0xEB, Pipeline = 0xEC,
        RouteReport = 0xED, InputReport = 0xEE;
    internal RouteStatus Status { get; private set; } = RouteStatus.Failed;
    // The original fields stay compatible with v0.2.2–6. An old peer omits
    // Attempt and always dials from the viewer to the host.
    private sealed record Introduction(string[] Addresses, string Key, int Port, int Attempt = 0, string? Target = null);
    private readonly TaskCompletionSource<int> reverse = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool SupportsRetry { get; private set; }
    private int waitingForPort;
    private readonly DesktopCipher cipher = new(instance, id, viewer);
    private readonly SemaphoreSlim writing = new(1);
    private readonly TcpClient socket = new(AddressFamily.InterNetwork) { NoDelay = true };
    private readonly CancellationTokenSource stopped = new();
    private NetworkStream? stream;
    private bool disposed;

    internal byte[] Invitation() => [Invite, .. JsonSerializer.SerializeToUtf8Bytes(
        new Introduction(addresses.Select(a => a.Address.ToString()).ToArray(), cipher.PublicKey, 0, attempt))];

    internal static IEnumerable<(IPAddress Local, IPAddress Peer)> Routes(LanAddress[] local, string[] advertised)
    {
        // Both lists are ranked. Avoid selecting a virtual subnet ahead of
        // an Ethernet or Wi-Fi interface with a default gateway.
        return (from own in local.Select((net, rank) => (net, rank))
                from peer in advertised.Select((ip, rank) => (ip, rank))
                let ip = IPAddress.TryParse(peer.ip, out var parsed) ? parsed : null
                where ip != null && own.net.Contains(ip)
                orderby own.rank + peer.rank
                select (own.net.Address, ip)).Distinct();
    }

    internal void ReceivePort(byte[] packet)
    {
        if (viewer || packet.Length != 7 || packet[0] != ReversePort || waitingForPort == 0 ||
            BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(1)) != waitingForPort) return;
        var port = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(5));
        if (port >= 49152) reverse.TrySetResult(port);
    }

    internal async Task<bool> Connect(byte[] message, Func<byte[], Task> relay)
    {
        try
        {
            if (!await TryConnect(message, relay)) return false;
            Status = RouteStatus.Connected;
            return true;
        }
        catch (OperationCanceledException) { Status = RouteStatus.TimedOut; return false; }
        catch (SocketException e)
        {
            Status = e.SocketErrorCode switch
            {
                SocketError.AccessDenied => RouteStatus.Denied,
                SocketError.TimedOut => RouteStatus.TimedOut,
                SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.ConnectionRefused
                    => RouteStatus.Unreachable,
                _ => RouteStatus.Failed
            };
            return false;
        }
    }

    private async Task<bool> TryConnect(byte[] message, Func<byte[], Task> relay)
    {
        if (message.Length is < 2 or > 1024 || message[0] != (viewer ? Offer : Invite)) return false;
        var intro = JsonSerializer.Deserialize<Introduction>(message.AsSpan(1));
        if (intro?.Addresses is not { Length: >= 1 and <= 6 } || intro.Key is not { Length: 124 } ||
            intro.Attempt < 0 || (viewer && (intro.Addresses.Length != 1 ||
            (intro.Attempt != 0 && intro.Attempt != attempt)))) return false;
        SupportsRetry = intro.Attempt > 0;
        bool backwards = SupportsRetry && intro.Attempt % 2 == 0;
        if (viewer && (backwards ? intro.Port != 0 : intro.Port is < 49152 or > 65535)) return false;
        var routes = Routes(addresses, intro.Addresses)
            .Where(pair => !viewer || !SupportsRetry || pair.Local.ToString() == intro.Target).ToArray();
        if (routes.Length == 0)
        {
            Status = addresses.Length == 0 ? RouteStatus.NoRemote : RouteStatus.DifferentNetwork;
            return false;
        }
        // Give each matching pair a chance in both directions. Never open
        // a wildcard listener or accept an address outside the selected pair.
        var (local, remote) = routes[viewer || !SupportsRetry ? 0 : ((intro.Attempt - 1) / 2) % routes.Length];
        cipher.Connect(intro.Key);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);
        timeout.CancelAfter(SupportsRetry ? 2200 : 4000);
        var ct = timeout.Token;
        byte[] Answer(int port) => [Offer, .. JsonSerializer.SerializeToUtf8Bytes(
            new Introduction([local.ToString()], cipher.PublicKey, port, intro.Attempt, remote.ToString()))];
        if (viewer != backwards)
        {
            int port = intro.Port;
            if (backwards)
            {
                waitingForPort = intro.Attempt;
                await relay(Answer(0));
                port = await reverse.Task.WaitAsync(ct);
            }
            socket.Client.Bind(new IPEndPoint(local, 0));
            await socket.ConnectAsync(remote, port, ct);
        }
        else
        {
            using var listener = new TcpListener(local, 0) { ExclusiveAddressUse = true };
            listener.Start(1);
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            if (port < 49152) { Status = RouteStatus.InvalidPort; return false; }
            if (backwards)
            {
                byte[] response = new byte[7];
                response[0] = ReversePort;
                BinaryPrimitives.WriteInt32BigEndian(response.AsSpan(1), intro.Attempt);
                BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(5), (ushort)port);
                await relay(response);
            }
            else await relay(Answer(port));
            var accepted = await listener.AcceptSocketAsync(ct);
            if (accepted.RemoteEndPoint is not IPEndPoint peer || !peer.Address.Equals(remote))
            {
                accepted.Dispose();
                return false;
            }
            socket.Client.Dispose();
            socket.Client = accepted;
            socket.NoDelay = true;
        }
        stream = socket.GetStream();
        // Prove possession of fresh call-bound keys in both directions
        // before processing any input or sending even a single pixel.
        if (viewer) await Write([1], ct);
        var proof = await Read(1, ct);
        if (proof.Length != 1 || proof[0] != (viewer ? 2 : 1)) return false;
        if (!viewer) await Write([2], ct);
        return true;
    }

    internal async Task Write(byte[] payload, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token, ct);
        limit.CancelAfter(3000);
        await writing.WaitAsync(limit.Token);
        try
        {
            var packet = cipher.Seal(payload);
            var length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, packet.Length);
            await stream!.WriteAsync(length, limit.Token);
            await stream.WriteAsync(packet, limit.Token);
        }
        finally { writing.Release(); }
    }

    internal async Task<byte[]> Read(int maximum, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token, ct);
        limit.CancelAfter(4000);
        var length = new byte[4];
        await stream!.ReadExactlyAsync(length, limit.Token);
        int size = BinaryPrimitives.ReadInt32BigEndian(length);
        if (size <= 60 || size > maximum + 60) throw new InvalidDataException();
        var packet = new byte[size];
        await stream.ReadExactlyAsync(packet, limit.Token);
        return cipher.Open(packet);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stopped.Cancel();
        socket.Dispose();
        cipher.Dispose();
        stopped.Dispose();
    }
}
