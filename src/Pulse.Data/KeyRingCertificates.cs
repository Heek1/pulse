using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;

namespace Pulse.Data;

/// <summary>
/// The operator's certificates that encrypt the data-protection key ring before it is stored
/// (decision 0039). One PKCS#12 file holds them all: the newest encrypts new keys, and every
/// one of them decrypts the keys it once encrypted, so rotating means adding a certificate.
/// </summary>
public sealed class KeyRingCertificates
{
    /// <summary>Path of the PKCS#12 (.pfx) file. Unset, the key ring is stored as it is.</summary>
    public const string CertificateSetting = "Pulse:DataProtection:Certificate";

    /// <summary>The file's password, if it has one.</summary>
    public const string PasswordSetting = "Pulse:DataProtection:CertificatePassword";

    private const string RsaAlgorithm = "1.2.840.113549.1.1.1";

    private KeyRingCertificates(X509Certificate2 current, IReadOnlyList<X509Certificate2> all)
    {
        Current = current;
        All = all;
    }

    /// <summary>Encrypts every new key: the certificate in the file that became valid last.</summary>
    public X509Certificate2 Current { get; }

    /// <summary>Every certificate in the file, the current one included; any of them decrypts.</summary>
    public IReadOnlyList<X509Certificate2> All { get; }

    /// <summary>Reads the configured file, or returns <c>null</c> when none is configured.</summary>
    /// <exception cref="InvalidOperationException">
    /// The file cannot be read, or holds no RSA certificate with its private key. The message
    /// names the setting and the path, never the password.
    /// </exception>
    public static KeyRingCertificates? Load(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var path = configuration[CertificateSetting];
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        X509Certificate2Collection bundle;
        try
        {
            bundle = X509CertificateLoader.LoadPkcs12CollectionFromFile(path, configuration[PasswordSetting], StorageFlags);
        }
        catch (Exception error) when (error is CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"{CertificateSetting}: \"{path}\" could not be read: {error.Message} Check the path and {PasswordSetting}.",
                error);
        }

        var usable = bundle.Where(c => c.HasPrivateKey && c.PublicKey.Oid.Value == RsaAlgorithm).ToList();
        foreach (var other in bundle.Except(usable))
        {
            other.Dispose();
        }

        if (usable.Count == 0)
        {
            throw new InvalidOperationException(
                $"{CertificateSetting}: \"{path}\" holds no RSA certificate with its private key. "
                + "The key ring is encrypted with RSA, and decrypting needs the private key.");
        }

        var current = usable.OrderByDescending(c => c.NotBefore).ThenByDescending(c => c.NotAfter).First();
        return new KeyRingCertificates(current, usable);
    }

    // Keys stay in memory instead of a per-user key store; macOS has no ephemeral key sets.
    private static X509KeyStorageFlags StorageFlags =>
        OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
}
