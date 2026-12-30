using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement.Srp;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Utilities;

namespace MyLink;

// Only this salted verifier is kept, inside the user's DPAPI-protected identity.
// The two roles verify the library's SRP-6a evidence before using its session key.
internal sealed record AccessVerifier(byte[] Salt, byte[] Verifier);

internal static class AssistPassword
{
    private static readonly Org.BouncyCastle.Crypto.Parameters.Srp6GroupParameters Group =
        Srp6StandardGroups.rfc5054_3072;

    internal static bool Valid(string password)
    {
        int length = 0;
        bool upper = false, symbol = false;
        foreach (var c in password.EnumerateRunes())
        {
            if (Rune.IsControl(c)) return false;
            length++;
            upper |= c.Value is >= 'A' and <= 'Z';
            symbol |= Rune.IsSymbol(c) || Rune.IsPunctuation(c);
        }
        return length >= 8 && upper && symbol;
    }

    private static byte[] Identity(string host) => Encoding.ASCII.GetBytes(
        AssistIdentity.Valid(host) ? "MyLink Quick Access v1/" + host :
        IpChannel.ValidPin(host) ? "MyLink IP Access v1/" + host : throw new ArgumentException());
    private static byte[] Stretch(ReadOnlySpan<char> password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA256, 32);

    internal static AccessVerifier Create(string host, string password)
    {
        if (!Valid(password)) throw new ArgumentException();
        var generator = new Srp6VerifierGenerator();
        generator.Init(Group, new Sha256Digest());
        var salt = RandomNumberGenerator.GetBytes(32);
        var key = Stretch(password, salt);
        try
        {
            var verifier = generator.GenerateVerifier(salt, Identity(host), key);
            return new(salt, BigIntegers.AsUnsignedByteArray(384, verifier));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static string Encode(BigInteger n, int size) =>
        Convert.ToBase64String(BigIntegers.AsUnsignedByteArray(size, n));

    private static BigInteger Decode(string? text, int size)
    {
        var bytes = Convert.FromBase64String(text ?? "");
        if (bytes.Length != size) throw new CryptographicException();
        var n = new BigInteger(1, bytes);
        if (n.SignValue <= 0 || n.CompareTo(Group.N) >= 0) throw new CryptographicException();
        return n;
    }

    internal sealed class Host
    {
        private readonly Srp6Server server = new();
        internal string Exchange { get; }
        internal Host(AccessVerifier credential)
        {
            server.Init(Group, new BigInteger(1, credential.Verifier), new Sha256Digest(), new SecureRandom());
            Exchange = Encode(server.GenerateServerCredentials(), 384);
        }
        internal (string Proof, byte[] Key) Verify(string? exchange, string? proof)
        {
            server.CalculateSecret(Decode(exchange, 384));
            if (!server.VerifyClientEvidenceMessage(Decode(proof, 32))) throw new CryptographicException();
            var result = Encode(server.CalculateServerEvidenceMessage(), 32);
            return (result, BigIntegers.AsUnsignedByteArray(32, server.CalculateSessionKey()));
        }
    }

    internal sealed class Viewer
    {
        private readonly Srp6Client client = new();
        internal string Exchange { get; }
        internal string Proof { get; }

        internal Viewer(string host, ReadOnlySpan<char> password, string? saltText, string? exchange)
        {
            var salt = Convert.FromBase64String(saltText ?? "");
            if (salt.Length != 32) throw new CryptographicException();
            var remote = Decode(exchange, 384);
            client.Init(Group, new Sha256Digest(), new SecureRandom());
            var key = Stretch(password, salt);
            try { Exchange = Encode(client.GenerateClientCredentials(salt, Identity(host), key), 384); }
            finally { CryptographicOperations.ZeroMemory(key); }
            client.CalculateSecret(remote);
            Proof = Encode(client.CalculateClientEvidenceMessage(), 32);
        }
        internal byte[] Verify(string? proof)
        {
            if (!client.VerifyServerEvidenceMessage(Decode(proof, 32))) throw new CryptographicException();
            return BigIntegers.AsUnsignedByteArray(32, client.CalculateSessionKey());
        }
    }
}
