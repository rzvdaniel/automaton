using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace Automaton.Api.Services;

/// <summary>The API writes the secret and the Worker reads it; their Data Protection keys differ, so the key comes from the shared settings file.</summary>
public sealed class LogSinkSecret(string sharedKey)
{
    private const int NonceSize = 12, TagSize = 16;
    private readonly byte[] key = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(sharedKey), 32,
        info: "Automaton.LogSink.GatewaySecret"u8.ToArray());

    public static LogSinkSecret? FromConfiguration(IConfiguration configuration)
        => configuration["AppConfig:AiApiEncryptionKey"] is { Length: >= 32 } shared ? new LogSinkSecret(shared) : null;

    public string Protect(string secret)
    {
        var plain = Encoding.UTF8.GetBytes(secret);
        var result = new byte[NonceSize + TagSize + plain.Length];
        RandomNumberGenerator.Fill(result.AsSpan(0, NonceSize));
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(result.AsSpan(0, NonceSize), plain, result.AsSpan(NonceSize + TagSize), result.AsSpan(NonceSize, TagSize));
        return Convert.ToBase64String(result);
    }

    public string Unprotect(string value)
    {
        var data = Convert.FromBase64String(value);
        if (data.Length < NonceSize + TagSize) throw new CryptographicException("The stored value is too short.");
        var plain = new byte[data.Length - NonceSize - TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize + TagSize), data.AsSpan(NonceSize, TagSize), plain);
        return Encoding.UTF8.GetString(plain);
    }
}
