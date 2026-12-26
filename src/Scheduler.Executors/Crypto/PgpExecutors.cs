using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Scheduler.Executors.Core;

namespace Scheduler.Executors.Crypto;

public static class PgpCryptoService
{
    public static (string PublicKeyArmored, string PrivateKeyArmored) GenerateKeyPair(string identity, string passphrase)
    {
        var generator = new RsaKeyPairGenerator();
        generator.Init(new RsaKeyGenerationParameters(BigInteger.ValueOf(0x10001), new SecureRandom(), 2048, 25));
        var kp = generator.GenerateKeyPair();

        var secretKey = new PgpSecretKey(
            PgpSignature.DefaultCertification,
            PublicKeyAlgorithmTag.RsaGeneral,
            kp.Public,
            kp.Private,
            DateTime.UtcNow,
            identity,
            SymmetricKeyAlgorithmTag.Aes256,
            passphrase.ToCharArray(),
            null,
            null,
            new SecureRandom());

        using var pubMs = new MemoryStream();
        using (var armoredPub = new ArmoredOutputStream(pubMs))
        {
            secretKey.PublicKey.Encode(armoredPub);
        }

        using var privMs = new MemoryStream();
        using (var armoredPriv = new ArmoredOutputStream(privMs))
        {
            secretKey.Encode(armoredPriv);
        }

        return (Encoding.ASCII.GetString(pubMs.ToArray()), Encoding.ASCII.GetString(privMs.ToArray()));
    }

    public static byte[] Encrypt(byte[] plainBytes, string publicKeyArmored)
    {
        var pubKey = ReadPublicKey(publicKeyArmored);

        using var compressed = new MemoryStream();
        var comData = new PgpCompressedDataGenerator(CompressionAlgorithmTag.Zip);
        using (var cos = comData.Open(compressed))
        {
            var literal = new PgpLiteralDataGenerator();
            using var los = literal.Open(cos, PgpLiteralData.Binary, "data", plainBytes.Length, DateTime.UtcNow);
            los.Write(plainBytes, 0, plainBytes.Length);
        }

        var encGen = new PgpEncryptedDataGenerator(SymmetricKeyAlgorithmTag.Aes256, withIntegrityPacket: true, new SecureRandom());
        encGen.AddMethod(pubKey);

        using var output = new MemoryStream();
        var compressedBytes = compressed.ToArray();
        using (var encOut = encGen.Open(output, compressedBytes.Length))
        {
            encOut.Write(compressedBytes, 0, compressedBytes.Length);
        }

        return output.ToArray();
    }

    public static byte[] Decrypt(byte[] encryptedBytes, string privateKeyArmored, string passphrase)
    {
        using var input = PgpUtilities.GetDecoderStream(new MemoryStream(encryptedBytes));
        var pgpFactory = new PgpObjectFactory(input);
        var obj = pgpFactory.NextPgpObject();

        var encList = obj as PgpEncryptedDataList ?? (PgpEncryptedDataList)pgpFactory.NextPgpObject();
        var secretKeys = new PgpSecretKeyRingBundle(PgpUtilities.GetDecoderStream(new MemoryStream(Encoding.ASCII.GetBytes(privateKeyArmored))));

        PgpPrivateKey? privateKey = null;
        PgpPublicKeyEncryptedData? pbe = null;
        foreach (PgpPublicKeyEncryptedData item in encList.GetEncryptedDataObjects())
        {
            var sk = secretKeys.GetSecretKey(item.KeyId);
            if (sk is not null)
            {
                privateKey = sk.ExtractPrivateKey(passphrase.ToCharArray());
                pbe = item;
                break;
            }
        }

        if (privateKey is null || pbe is null)
        {
            throw new CryptographicPgpException("Matching PGP private key not found for encrypted payload.");
        }

        using var clearStream = pbe.GetDataStream(privateKey);
        var plainFactory = new PgpObjectFactory(clearStream);
        var message = plainFactory.NextPgpObject();

        if (message is PgpCompressedData cd)
        {
            var compFactory = new PgpObjectFactory(cd.GetDataStream());
            message = compFactory.NextPgpObject();
        }

        if (message is PgpLiteralData ld)
        {
            using var ms = new MemoryStream();
            ld.GetInputStream().CopyTo(ms);
            return ms.ToArray();
        }

        throw new CryptographicPgpException("Unexpected PGP message structure.");
    }

    private static PgpPublicKey ReadPublicKey(string publicKeyArmored)
    {
        using var keyIn = PgpUtilities.GetDecoderStream(new MemoryStream(Encoding.ASCII.GetBytes(publicKeyArmored)));
        var bundle = new PgpPublicKeyRingBundle(keyIn);
        foreach (PgpPublicKeyRing ring in bundle.GetKeyRings())
        {
            foreach (PgpPublicKey key in ring.GetPublicKeys())
            {
                if (key.IsEncryptionKey)
                {
                    return key;
                }
            }
        }

        throw new CryptographicPgpException("No encryption-capable PGP public key found.");
    }
}

public sealed class CryptographicPgpException(string message) : Exception(message);

public sealed class PgpStepExecutor : IStepExecutor
{
    public IReadOnlyCollection<string> SupportedStepTypes => ["pgp_encrypt", "pgp_decrypt"];

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(context.InputsJson) ? "{}" : context.InputsJson);
        var root = doc.RootElement;
        var inputPath = root.GetProperty("inputPath").GetString() ?? string.Empty;
        var outputPath = root.GetProperty("outputPath").GetString() ?? string.Empty;
        var data = await File.ReadAllBytesAsync(inputPath, ct);

        if (string.Equals(context.StepType, "pgp_encrypt", StringComparison.OrdinalIgnoreCase))
        {
            var publicKey = root.GetProperty("publicKeyArmored").GetString() ?? string.Empty;
            var encrypted = PgpCryptoService.Encrypt(data, publicKey);
            await File.WriteAllBytesAsync(outputPath, encrypted, ct);
            return StepExecutionResult.Ok($"PGP encrypted '{inputPath}' -> '{outputPath}' ({encrypted.Length} bytes).");
        }

        var privateKey = root.GetProperty("privateKeyArmored").GetString() ?? string.Empty;
        var passphrase = root.TryGetProperty("passphrase", out var pp) ? pp.GetString() ?? string.Empty : string.Empty;
        var decrypted = PgpCryptoService.Decrypt(data, privateKey, passphrase);
        await File.WriteAllBytesAsync(outputPath, decrypted, ct);
        return StepExecutionResult.Ok($"PGP decrypted '{inputPath}' -> '{outputPath}' ({decrypted.Length} bytes).");
    }
}
