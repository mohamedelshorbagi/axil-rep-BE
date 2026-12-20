using System.Security.Cryptography;
using System.Text;
using AxilRep.Application.Providers;

namespace AxilRep.Infrastructure.Secrets;

/// <summary>
/// AES-256-GCM with the master key from <c>Secrets:Key</c> (32 random bytes, base64; from the secret store or environment, never from the repository).
/// A protected value is <c>v1:</c> + base64(nonce 12 | tag 16 | ciphertext); the setting name is the associated data, so a value only opens under the
/// name it was saved for. Without a master key nothing can be protected or read.
/// </summary>
public sealed class AesGcmSecretProtector : ISecretProtector
{
    public const string ConfigKey = "Secrets:Key";
    private const string Prefix = "v1:";
    private const int NonceSize = 12, TagSize = 16;
    private readonly byte[]? _key;

    private AesGcmSecretProtector(byte[]? key) => _key = key;

    /// <summary>Null or blank: no master key. Anything else must be base64 of exactly 32 bytes, or startup fails.</summary>
    public static AesGcmSecretProtector FromConfig(string? base64Key)
    {
        if (string.IsNullOrWhiteSpace(base64Key)) return new(null);
        byte[] key;
        try { key = Convert.FromBase64String(base64Key.Trim()); }
        catch (FormatException) { throw new InvalidOperationException($"{ConfigKey} must be base64 of 32 random bytes."); }
        if (key.Length != 32) throw new InvalidOperationException($"{ConfigKey} must be base64 of 32 random bytes (it is {key.Length}).");
        return new(key);
    }

    public bool Available => _key is not null;

    public string Protect(string plain, string purpose)
    {
        if (_key is null) throw new InvalidOperationException($"{ConfigKey} is not set.");
        var data = Encoding.UTF8.GetBytes(plain);
        var output = new byte[NonceSize + TagSize + data.Length];
        var nonce = output.AsSpan(0, NonceSize); RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, data, output.AsSpan(NonceSize + TagSize), output.AsSpan(NonceSize, TagSize), Encoding.UTF8.GetBytes(purpose));
        return Prefix + Convert.ToBase64String(output);
    }

    public string? Unprotect(string protectedValue, string purpose)
    {
        if (_key is null || !protectedValue.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try
        {
            var input = Convert.FromBase64String(protectedValue[Prefix.Length..]);
            if (input.Length < NonceSize + TagSize) return null;
            var plain = new byte[input.Length - NonceSize - TagSize];
            using var aes = new AesGcm(_key, TagSize);
            aes.Decrypt(input.AsSpan(0, NonceSize), input.AsSpan(NonceSize + TagSize), input.AsSpan(NonceSize, TagSize), plain, Encoding.UTF8.GetBytes(purpose));
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { return null; }
    }
}
