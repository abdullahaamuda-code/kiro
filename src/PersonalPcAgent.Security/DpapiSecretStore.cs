using System.Security.Cryptography;
using System.Text;
using PersonalPcAgent.Core.Interfaces;

namespace PersonalPcAgent.Security;

/// <summary>
/// Encrypts per-user secrets on disk using Windows DPAPI (ProtectedData, CurrentUser scope).
/// </summary>
public sealed class DpapiSecretStore : ISecretStore
{
    private readonly string _secretsDirectory;

    public DpapiSecretStore(string secretsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secretsDirectory);
        _secretsDirectory = secretsDirectory;
    }

    public async Task SaveSecretAsync(string key, string plaintext, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(plaintext);

        Directory.CreateDirectory(_secretsDirectory);
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var encrypted = ProtectedData.Protect(plainBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
        var path = GetSecretFilePath(key);
        await File.WriteAllBytesAsync(path, encrypted, cancellationToken);
    }

    public async Task<string?> ReadSecretAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var path = GetSecretFilePath(key);
        if (!File.Exists(path))
        {
            return null;
        }

        var encrypted = await File.ReadAllBytesAsync(path, cancellationToken);
        var plainBytes = ProtectedData.Unprotect(encrypted, optionalEntropy: null, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(plainBytes);
    }

    public Task DeleteSecretAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var path = GetSecretFilePath(key);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    private string GetSecretFilePath(string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return Path.Combine(_secretsDirectory, $"{hash}.dpapi");
    }
}
