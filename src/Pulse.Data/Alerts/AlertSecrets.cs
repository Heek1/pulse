using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Pulse.Data.Alerts;

/// <summary>
/// Keeps webhook signing secrets encrypted at rest with Data Protection, under
/// the key ring the API and the workers share in PostgreSQL (docs/decisions/0028).
/// </summary>
public sealed class AlertSecrets(IDataProtectionProvider provider)
{
    /// <summary>Changing it makes every stored secret unreadable.</summary>
    private const string Purpose = "Pulse.Alerts.WebhookSecret.v1";

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public string Protect(string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        return _protector.Protect(secret);
    }

    /// <summary>The secret, or false when its key is gone or the value was altered.</summary>
    public bool TryUnprotect(string protectedSecret, out string secret)
    {
        try
        {
            secret = _protector.Unprotect(protectedSecret);
            return true;
        }
        catch (CryptographicException)
        {
            secret = string.Empty;
            return false;
        }
    }
}
