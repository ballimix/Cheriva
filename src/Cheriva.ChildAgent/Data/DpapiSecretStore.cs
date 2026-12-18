using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cheriva.ChildAgent.Data;

public sealed record StoredDeviceCredentials(
    string DeviceId,
    string ParentAccountId,
    string AccessToken,
    string RefreshToken,
    string PublicKeyPem,
    string PrivateKeyPem,
    string? RelayHttpBaseUrl = null);

/// <summary>
/// Persists device credentials encrypted at rest using Windows DPAPI (CurrentUser scope).
/// </summary>
public sealed class DpapiSecretStore
{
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
            return JsonSerializer.Deserialize<StoredDeviceCredentials>(plainBytes);
        }
        catch
        {
            return null;
        }
    }

    public void Save(StoredDeviceCredentials credentials)
    {
        byte[] plainBytes = JsonSerializer.SerializeToUtf8Bytes(credentials);
        byte[] protectedBytes = ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_filePath, protectedBytes);
    }
}
