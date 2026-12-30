using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MyLink;

// The authenticated service introduces the two ephemeral public keys.
// Payloads are authenticated in order and use separate keys per direction.
internal sealed class DesktopCipher(Guid instance, Guid id, bool viewer) : IDisposable
{
    private readonly ECDiffieHellman local = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] tag = Encoding.ASCII.GetBytes(id.ToString("D"));
    private AesGcm? write, read;
    private ulong sent, received;
    public string PublicKey => Convert.ToBase64String(local.ExportSubjectPublicKeyInfo());

    public void Connect(string key) => Connect(key, tag);

    // Require both the authenticated password session and the ephemeral
    // desktop key. Bind the two IDs in the same order on both endpoints.
    internal void ConnectPassword(string key, byte[] sessionKey, string host, string controller)
    {
        try
        {
            if (sessionKey.Length != 32 || !AssistIdentity.Valid(host) || !AssistIdentity.Valid(controller))
                throw new CryptographicException();
            var salt = HKDF.DeriveKey(HashAlgorithmName.SHA256, sessionKey, 32, tag,
                Encoding.ASCII.GetBytes($"MyLink Quick Access v1/{host}/{controller}"));
            try { Connect(key, salt); }
            finally { CryptographicOperations.ZeroMemory(salt); }
        }
        finally { CryptographicOperations.ZeroMemory(sessionKey); }
    }

    private void Connect(string key, byte[] salt)
    {
        if (write != null || key.Length != 124) throw new CryptographicException();
        using var remote = ECDiffieHellman.Create();
        var bytes = Convert.FromBase64String(key);
        remote.ImportSubjectPublicKeyInfo(bytes, out var used);
        if (used != bytes.Length || remote.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
            throw new CryptographicException();
        var material = local.DeriveKeyFromHash(remote.PublicKey, HashAlgorithmName.SHA256, instance.ToByteArray(), tag);
        var keys = HKDF.DeriveKey(HashAlgorithmName.SHA256, material, 64, salt, "MyLink Desktop 1"u8.ToArray());
        try
        {
            write = new AesGcm(keys.AsSpan(viewer ? 0 : 32, 32), 16);
            read = new AesGcm(keys.AsSpan(viewer ? 32 : 0, 32), 16);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
            CryptographicOperations.ZeroMemory(keys);
        }
    }

    public byte[] Seal(byte[] data)
    {
        var packet = new byte[data.Length + 60];
        tag.CopyTo(packet, 0);
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(36), checked(++sent));
        write!.Encrypt(packet.AsSpan(32, 12), data, packet.AsSpan(44, data.Length),
            packet.AsSpan(packet.Length - 16), packet.AsSpan(0, 44));
        return packet;
    }

    public byte[] Open(byte[] packet)
    {
        if (packet.Length <= 60 || !packet.AsSpan(0, 36).SequenceEqual(tag) ||
            BinaryPrimitives.ReadUInt64BigEndian(packet.AsSpan(36)) != checked(received + 1))
            throw new CryptographicException();
        var data = new byte[packet.Length - 60];
        read!.Decrypt(packet.AsSpan(32, 12), packet.AsSpan(44, data.Length),
            packet.AsSpan(packet.Length - 16), data, packet.AsSpan(0, 44));
        received++;
        return data;
    }

    public void Dispose()
    {
        local.Dispose();
        write?.Dispose();
        read?.Dispose();
    }
}
