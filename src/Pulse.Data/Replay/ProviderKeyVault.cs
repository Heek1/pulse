using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Pulse.Data.Replay;

/// <summary>
/// Keeps projects' provider keys encrypted at rest with Data Protection, under
/// the key ring Pulse keeps in PostgreSQL (docs/decisions/0035). Each ciphertext
/// is bound to its project and provider: copied to another row, it does not
/// decrypt.
/// </summary>
public sealed class ProviderKeyVault(IDataProtectionProvider provider)
{
    /// <summary>Changing it makes every stored key unreadable.</summary>
    private const string Purpose = "Pulse.Replay.ProviderKey.v1";

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public string Protect(Guid projectId, string providerName, string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerName);
        ArgumentException.ThrowIfNullOrEmpty(key);
        return For(projectId, providerName).Protect(key);
    }

    /// <summary>The key, or false when its Data Protection key is gone or the value was altered or moved.</summary>
    public bool TryUnprotect(Guid projectId, string providerName, string keyProtected, out string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerName);
        try
        {
            key = For(projectId, providerName).Unprotect(keyProtected);
            return true;
        }
        catch (CryptographicException)
        {
            key = string.Empty;
            return false;
        }
    }

    private IDataProtector For(Guid projectId, string providerName) =>
        _protector.CreateProtector(projectId.ToString("N"), providerName);
}
