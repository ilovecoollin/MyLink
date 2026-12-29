using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace MyLink;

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
        .Select(n => n.GetIPProperties())
        .OrderByDescending(n => n.GatewayAddresses.Any(g => Private(g.Address)))
        .SelectMany(n => n.UnicastAddresses)
        .Where(ip => Private(ip.Address) && ip.PrefixLength is >= 8 and <= 31)
        .Select(ip => new LanAddress(ip.Address, ip.PrefixLength)).Distinct().Take(6).ToArray();
}

internal sealed class DesktopLan(Guid instance, Guid id, bool viewer, LanAddress[] addresses) : IDisposable
{
    // All control messages including both ephemeral keys travel on the existing relay.
    internal const byte Hello = 0xE0, Invite = 0xE1, Offer = 0xE2, Switch = 0xE3, Back = 0xE4, Lease = 0xE5,
        Protection = 0xE6, CaptureChoice = 0xE7, CaptureStatus = 0xE8,
        VideoReport = 0xE9, ShowPlayer = 0xEA;
    private sealed record Introduction(string[] Addresses, string Key, int Port);
    private readonly DesktopCipher cipher = new(instance, id, viewer);
    private readonly SemaphoreSlim writing = new(1);
    private readonly TcpClient socket = new(AddressFamily.InterNetwork) { NoDelay = true };
    private readonly CancellationTokenSource stopped = new();
    private NetworkStream? stream;
    private bool disposed;

    internal byte[] Invitation() => [Invite, .. JsonSerializer.SerializeToUtf8Bytes(
        new Introduction(addresses.Select(a => a.Address.ToString()).ToArray(), cipher.PublicKey, 0))];

    internal async Task<bool> Connect(byte[] message, Func<byte[], Task> relay)
    {
        if (message.Length is < 2 or > 1024 || message[0] != (viewer ? Offer : Invite)) return false;
        var intro = JsonSerializer.Deserialize<Introduction>(message.AsSpan(1));
        if (intro?.Addresses is not { Length: >= 1 and <= 6 } || intro.Key is not { Length: 124 } ||
            (viewer && (intro.Port is < 49152 or > 65535 || intro.Addresses.Length != 1))) return false;
        foreach (var value in intro.Addresses)
        {
            if (!IPAddress.TryParse(value, out var remote)) continue;
            foreach (var local in addresses)
            {
                if (!local.Contains(remote)) continue;
                cipher.Connect(intro.Key);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);
                timeout.CancelAfter(4000);
                var ct = timeout.Token;
                if (viewer)
                {
                    socket.Client.Bind(new IPEndPoint(local.Address, 0));
                    await socket.ConnectAsync(remote, intro.Port, ct);
                }
                else
                {
                    using var listener = new TcpListener(local.Address, 0) { ExclusiveAddressUse = true };
                    listener.Start(1);
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    if (port < 49152) return false;
                    await relay([Offer, .. JsonSerializer.SerializeToUtf8Bytes(
                        new Introduction([local.Address.ToString()], cipher.PublicKey, port))]);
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
        }
        return false;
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
