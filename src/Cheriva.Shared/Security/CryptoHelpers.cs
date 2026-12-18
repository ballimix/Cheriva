using System.Security.Cryptography;
using System.Text;

namespace Cheriva.Shared.Security;

/// <summary>
/// Cryptographic utilities for pairing codes, password hashing, token digests, and ECDSA P-256 identity keys.
/// </summary>
public static class CryptoHelpers
{
    // Unambiguous uppercase alphanumeric alphabet (omits 0/O, 1/I/L)
    private const string PairingAlphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";

    /// <summary>
    /// Generates a cryptographically random 5-character pairing code (e.g., "A7K9M").
    /// </summary>
    public static string GeneratePairingCode()
    {
        Span<char> chars = stackalloc char[5];
        for (int i = 0; i < 5; i++)
        {
            int idx = RandomNumberGenerator.GetInt32(PairingAlphabet.Length);
            chars[i] = PairingAlphabet[idx];
        }
        return new string(chars);
    }

    /// <summary>
    /// Generates a URL-safe cryptographically random token.
    /// </summary>
    public static string GenerateSecureToken(int byteLength = 32)
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(byteLength);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    /// <summary>
    /// Computes an uppercase hex SHA-256 digest of UTF-8 text.
    /// </summary>
    public static string Sha256Hex(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash);
    }

    /// <summary>
    /// Hashes a password using PBKDF2-SHA256 with a 16-byte random salt and 120,000 iterations.
    /// </summary>
    public static (string HashBase64, string SaltBase64) HashPassword(string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations: 120_000,
            HashAlgorithmName.SHA256,
            outputLength: 32);

        return (Convert.ToBase64String(hash), Convert.ToBase64String(salt));
    }

    /// <summary>
    /// Constant-time verification of a password against a stored PBKDF2 hash and salt.
    /// </summary>
    public static bool VerifyPassword(string password, string storedHashBase64, string storedSaltBase64)
    {
        if (string.IsNullOrWhiteSpace(password))
            return false;

        byte[] salt = Convert.FromBase64String(storedSaltBase64);
        byte[] expectedHash = Convert.FromBase64String(storedHashBase64);
        byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations: 120_000,
            HashAlgorithmName.SHA256,
            outputLength: expectedHash.Length);

        return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }

    /// <summary>
    /// Generates a new ECDSA P-256 key pair in PEM format for device identity.
    /// </summary>
    public static (string PublicKeyPem, string PrivateKeyPem) GenerateDeviceKeyPair()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (ecdsa.ExportSubjectPublicKeyInfoPem(), ecdsa.ExportPkcs8PrivateKeyPem());
    }

    /// <summary>
    /// Signs a challenge payload using an ECDSA P-256 PKCS#8 private key PEM.
    /// </summary>
    public static string SignChallenge(string privateKeyPem, string challenge)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(privateKeyPem);
        byte[] sig = ecdsa.SignData(Encoding.UTF8.GetBytes(challenge), HashAlgorithmName.SHA256);
        return Convert.ToBase64String(sig);
    }

    /// <summary>
    /// Verifies an ECDSA P-256 signature against a SubjectPublicKeyInfo PEM.
    /// </summary>
    public static bool VerifyChallengeSignature(string publicKeyPem, string challenge, string signatureBase64)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(publicKeyPem);
            byte[] sig = Convert.FromBase64String(signatureBase64);
            return ecdsa.VerifyData(Encoding.UTF8.GetBytes(challenge), sig, HashAlgorithmName.SHA256);
        }
        catch
        {
            return false;
        }
    }
}
