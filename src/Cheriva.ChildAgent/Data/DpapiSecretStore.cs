using System.Security.Cryptography;
using System.Text.Json;

namespace Cheriva.ChildAgent.Data;

public sealed record StoredDeviceCredentials(
    string DeviceId,
    string ParentAccountId,
    string AccessToken,
    string RefreshToken,
    string PublicKeyPem,
    string PrivateKeyPem,
    string? RelayHttpBaseUrl = null,
    string? AppVersion = null);

/// <summary>
/// Persists device credentials encrypted at rest using Windows DPAPI (CurrentUser scope).
/// Automatically clears stale credentials from older ChildAgent versions so updates never get stuck.
/// </summary>
public sealed class DpapiSecretStore
{
    public const string CurrentCredentialVersion = "0.1.4";

    private readonly string _filePath;

    public DpapiSecretStore(string? customPath = null)
    {
        string baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Cheriva",
            "ChildAgent");
        Directory.CreateDirectory(baseDir);
        _filePath = customPath ?? Path.Combine(baseDir, "credentials.dpapi");
    }

    public StoredDeviceCredentials? Load()
    {
        if (!File.Exists(_filePath))
            return null;

        try
        {
            byte[] protectedBytes = File.ReadAllBytes(_filePath);
            byte[] plainBytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            var creds = JsonSerializer.Deserialize<StoredDeviceCredentials>(plainBytes);

            // Auto-clear credentials from older agent versions so updates start cleanly without manual file deletion
            if (creds is null || !string.Equals(creds.AppVersion, CurrentCredentialVersion, StringComparison.Ordinal))
            {
                Clear();
                return null;
            }

            return creds;
        }
        catch
        {
            Clear();
            return null;
        }
    }

    public void Save(StoredDeviceCredentials credentials)
    {
        var versioned = credentials with { AppVersion = CurrentCredentialVersion };
        byte[] plainBytes = JsonSerializer.SerializeToUtf8Bytes(versioned);
        byte[] protectedBytes = ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_filePath, protectedBytes);
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(_filePath))
                File.Delete(_filePath);
        }
        catch { }
    }
}
