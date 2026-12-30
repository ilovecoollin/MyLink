using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace MyLink;

internal sealed class IpStorageError : Exception;

// Keep offline settings independent of registration, the personal workspace,
// and the ID password. Disabling the receiver revokes the verifier immediately.
internal sealed record IpReceiver(byte[] Certificate, AccessVerifier Credential, int Port)
{
    internal static IpReceiver Create(string password, int port, byte[]? previous)
    {
        byte[] pfx;
        if (previous != null) pfx = previous;
        else
        {
            using var rsa = RSA.Create(3072);
            var request = new CertificateRequest("CN=MyLink IP", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
            pfx = generated.Export(X509ContentType.Pfx);
        }
        using var cert = Open(pfx);
        return new(pfx, AssistPassword.Create(IpChannel.Pin(cert), password), port);
    }

    internal static X509Certificate2 Open(byte[] data) =>
        X509CertificateLoader.LoadPkcs12(data, null, X509KeyStorageFlags.UserKeySet);
}

internal sealed record FeatureState(bool Id = true, bool Ip = false, IpReceiver? Receiver = null,
    int Failures = 0, long Until = 0, byte[]? InactiveCertificate = null)
{
    internal bool Locked => Until > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}

internal sealed class ConnectionFeatures(string path)
{
    private FeatureState? state;
    internal FeatureState Value => state ??= Load();

    private FeatureState Load()
    {
        if (!File.Exists(path)) return new();
        if (new FileInfo(path).Length > 32768) throw new InvalidDataException();
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try
        {
            var settings = JsonSerializer.Deserialize<FeatureState>(bytes) ?? throw new InvalidDataException();
            Validate(settings);
            return settings;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void Validate(FeatureState s)
    {
        if (s.InactiveCertificate is { Length: 0 or > 16384 } || s.Failures is < 0 or >= 5 || s.Until < 0 || s.Receiver is { } r &&
            (!s.Ip || r.Port is < 1024 or > 65535 || r.Certificate is not { Length: > 0 and < 16384 } ||
             r.Credential is not { Salt.Length: 32, Verifier.Length: 384 })) throw new InvalidDataException();
    }

    internal void Save(FeatureState next)
    {
        // Keep the locally generated device key across a disable/enable cycle.
        // Never retain the password verifier when reception is disabled.
        next = next with { InactiveCertificate = next.Receiver == null ?
            state?.Receiver?.Certificate ?? next.InactiveCertificate : null };
        Validate(next);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(temp, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            File.Move(temp, path, true);
            state = next;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            File.Delete(temp);
        }
    }

    internal void RecordProof(bool valid)
    {
        var s = Value;
        if (valid && s.Failures == 0 && s.Until == 0) return;
        var failures = valid ? 0 : s.Failures + 1;
        var next = failures < 5 ? s with { Failures = failures, Until = 0 } :
            s with { Failures = 0, Until = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300 };
        state = next;
        try { Save(next); }
        catch { throw new IpStorageError(); }
    }
}
