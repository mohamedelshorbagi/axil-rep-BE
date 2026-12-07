using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AxilRep.Infrastructure.Notifications.WebPush;

/// <summary>
/// The two cryptographic parts of Web Push, written with the platform's own cryptography (no package):
/// message encryption "aes128gcm" (RFC 8291 on top of RFC 8188) and VAPID authentication (RFC 8292, an ES256 token).
/// </summary>
public static class WebPushCrypto
{
    public const int RecordSize = 4096, HeaderLength = 86, TagLength = 16;
    /// <summary>The largest message that still fits one record and the 4096-byte body limit of push services.</summary>
    public const int MaxPlaintext = RecordSize - HeaderLength - TagLength - 1;

    private static readonly byte[] KeyInfoPrefix = Encoding.ASCII.GetBytes("WebPush: info\0");
    private static readonly byte[] CekInfo = Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0");
    private static readonly byte[] NonceInfo = Encoding.ASCII.GetBytes("Content-Encoding: nonce\0");

    public static byte[] FromBase64Url(string s) => Base64Url.DecodeFromChars(s.Trim().TrimEnd('='));
    public static string ToBase64Url(ReadOnlySpan<byte> b) => Base64Url.EncodeToString(b);

    /// <summary>Encrypts one message for a subscription. The application-server key and the salt are given only by tests (the RFC example); normally both are fresh and random.</summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, byte[] userAgentPublicKey, byte[] authSecret, ECDiffieHellman? applicationServerKey = null, byte[]? salt = null)
    {
        if (userAgentPublicKey.Length != 65 || userAgentPublicKey[0] != 4) throw new ArgumentException("The subscription key must be an uncompressed P-256 point (65 bytes).", nameof(userAgentPublicKey));
        if (authSecret.Length != 16) throw new ArgumentException("The authentication secret must be 16 bytes.", nameof(authSecret));
        if (plaintext.Length > MaxPlaintext) throw new ArgumentException($"A push message is limited to {MaxPlaintext} bytes.", nameof(plaintext));
        if (salt is { Length: not 16 }) throw new ArgumentException("The salt must be 16 bytes.", nameof(salt));

        using var generated = applicationServerKey is null ? ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256) : null;
        var asKey = applicationServerKey ?? generated!;
        var asPublic = PublicPoint(asKey.ExportParameters(false));

        using var ua = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = userAgentPublicKey[1..33], Y = userAgentPublicKey[33..65] }
        });
        var ecdhSecret = asKey.DeriveRawSecretAgreement(ua.PublicKey);

        var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, ecdhSecret, authSecret);
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, [.. KeyInfoPrefix, .. userAgentPublicKey, .. asPublic]);
        salt ??= RandomNumberGenerator.GetBytes(16);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, CekInfo);
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, NonceInfo);

        var padded = new byte[plaintext.Length + 1];
        plaintext.CopyTo(padded);
        padded[^1] = 0x02;                                  // last record

        var body = new byte[HeaderLength + padded.Length + TagLength];
        salt.CopyTo(body, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16, 4), RecordSize);
        body[20] = 65;
        asPublic.CopyTo(body, 21);
        using var aes = new AesGcm(cek, TagLength);
        aes.Encrypt(nonce, padded, body.AsSpan(HeaderLength, padded.Length), body.AsSpan(HeaderLength + padded.Length, TagLength));
        return body;
    }

    public static byte[] PublicPoint(ECParameters p) => [4, .. p.Q.X!, .. p.Q.Y!];

    /// <summary>A new VAPID key pair: the public key (65 bytes) and private key (32 bytes), both base64url, the form browsers and the settings use.</summary>
    public static (string PublicKey, string PrivateKey) GenerateVapidKeys()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = key.ExportParameters(true);
        return (ToBase64Url(PublicPoint(p)), ToBase64Url(p.D!));
    }

    public static ECDsa LoadVapidKey(string publicKey, string privateKey)
    {
        byte[] q, d;
        try { q = FromBase64Url(publicKey); d = FromBase64Url(privateKey); }
        catch (FormatException) { throw new InvalidOperationException("Push:WebPush keys must be base64url text (made with --generate-vapid-keys)."); }
        if (q.Length != 65 || q[0] != 4) throw new InvalidOperationException("Push:WebPush:PublicKey must be an uncompressed P-256 key (65 bytes, base64url).");
        if (d.Length != 32) throw new InvalidOperationException("Push:WebPush:PrivateKey must be 32 bytes, base64url.");
        var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = d, Q = new ECPoint { X = q[1..33], Y = q[33..65] } });
        return key;
    }

    /// <summary>The Authorization header value for one push service: a signed token naming the service (audience), the sender's contact and an expiry, plus the public key.</summary>
    public static string VapidAuthorization(ECDsa key, string publicKey, string audience, string subject, DateTimeOffset expires)
    {
        var header = ToBase64Url(Encoding.UTF8.GetBytes("""{"typ":"JWT","alg":"ES256"}"""));
        var claims = ToBase64Url(JsonSerializer.SerializeToUtf8Bytes(new { aud = audience, exp = expires.ToUnixTimeSeconds(), sub = subject }));
        var signature = key.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256);   // r || s, 64 bytes
        return $"vapid t={header}.{claims}.{ToBase64Url(signature)}, k={publicKey}";
    }
}
