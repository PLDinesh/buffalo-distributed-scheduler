using System.Security.Cryptography;
using System.Text;

namespace Scheduler.Manager.Security;

public sealed class EncryptionService
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly byte[] _key;

    public EncryptionService(ILogger<EncryptionService> logger, IConfiguration configuration)
    {
        var rawKey = Environment.GetEnvironmentVariable("SCHEDULER_ENCRYPTION_KEY")
                     ?? configuration["Scheduler:EncryptionKey"];

        if (!string.IsNullOrWhiteSpace(rawKey))
        {
            try
            {
                var decoded = Convert.FromBase64String(rawKey);
                if (decoded.Length == 32)
                {
                    _key = decoded;
                    return;
                }
            }
            catch (FormatException)
            {
                // Fall through to SHA-256 derivation
            }

            _key = SHA256.HashData(Encoding.UTF8.GetBytes(rawKey));
        }
        else
        {
            logger.LogWarning("SCHEDULER_ENCRYPTION_KEY not set; using ephemeral development key derived from machine name. Configure a 32-byte base64 key in production.");
            _key = SHA256.HashData(Encoding.UTF8.GetBytes($"dev-only-key-{Environment.MachineName}"));
        }
    }

    public string Encrypt(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return plaintext;
        }

        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var ciphertext = new byte[plaintextBytes.Length];
        var tag = new byte[TagSize];

        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plaintextBytes, ciphertext, tag);

        var combined = new byte[NonceSize + TagSize + ciphertext.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, combined, NonceSize, TagSize);
        Buffer.BlockCopy(ciphertext, 0, combined, NonceSize + TagSize, ciphertext.Length);

        return $"v1:{Convert.ToBase64String(combined)}";
    }

    public string Decrypt(string encrypted)
    {
        if (string.IsNullOrEmpty(encrypted))
        {
            return encrypted;
        }

        if (!encrypted.StartsWith("v1:", StringComparison.Ordinal))
        {
            throw new CryptographicException("Unsupported encrypted payload format.");
        }

        var combined = Convert.FromBase64String(encrypted[3..]);
        if (combined.Length < NonceSize + TagSize)
        {
            throw new CryptographicException("Encrypted payload is truncated.");
        }

        var nonce = combined.AsSpan(0, NonceSize);
        var tag = combined.AsSpan(NonceSize, TagSize);
        var ciphertext = combined.AsSpan(NonceSize + TagSize);
        var plaintext = new byte[ciphertext.Length];

        using var aes = new AesGcm(_key, TagSize);
        aes.Decrypt(nonce, ciphertext, tag, plaintext);

        return Encoding.UTF8.GetString(plaintext);
    }
}
