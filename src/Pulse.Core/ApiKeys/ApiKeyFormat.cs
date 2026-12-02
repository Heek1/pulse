using System.Security.Cryptography;

namespace Pulse.Core.ApiKeys;

/// <summary>
/// Ingest API keys look like <c>pk_&lt;prefix&gt;_&lt;secret&gt;</c>:
/// <list type="bullet">
/// <item><c>prefix</c> — 10 base32 characters (50 random bits), stored in clear and
/// used to find the key; it is an identifier, not a secret.</item>
/// <item><c>secret</c> — 52 base32 characters (256 random bits), stored only as an
/// Argon2id hash.</item>
/// </list>
/// Lowercase RFC 4648 base32 (<c>a–z</c>, <c>2–7</c>) contains no underscore, so the
/// three parts split unambiguously, and keys survive copy-paste, URLs and shells.
/// </summary>
public static class ApiKeyFormat
{
    /// <summary>Literal start of every key.</summary>
    public const string Scheme = "pk";

    /// <summary>Length of the public prefix, in base32 characters.</summary>
    public const int PrefixLength = 10;

    /// <summary>Random bytes in the secret part.</summary>
    public const int SecretBytes = 32;

    /// <summary>Length of the secret part, in base32 characters.</summary>
    public const int SecretLength = 52;

    /// <summary>Total length of a key.</summary>
    public const int KeyLength = 3 + PrefixLength + 1 + SecretLength;

    private const int PrefixBytes = 7; // 56 bits, encoded as 12 characters and cut to 10 (50 bits)

    /// <summary>Generates a new random key.</summary>
    public static ApiKeyParts Generate()
    {
        var prefix = Base32.Encode(RandomNumberGenerator.GetBytes(PrefixBytes))[..PrefixLength];
        var secret = Base32.Encode(RandomNumberGenerator.GetBytes(SecretBytes));
        return new ApiKeyParts(prefix, secret);
    }

    /// <summary>Splits a presented key into its parts; <c>false</c> if it is not a well-formed key.</summary>
    public static bool TryParse(string? key, out ApiKeyParts parts)
    {
        parts = default;
        if (key is null
            || key.Length != KeyLength
            || !key.StartsWith(Scheme + "_", StringComparison.Ordinal)
            || key[3 + PrefixLength] != '_')
        {
            return false;
        }

        var prefix = key.AsSpan(3, PrefixLength);
        var secret = key.AsSpan(3 + PrefixLength + 1);
        if (!Base32.IsValid(prefix) || !Base32.IsValid(secret))
        {
            return false;
        }

        parts = new ApiKeyParts(prefix.ToString(), secret.ToString());
        return true;
    }
}

/// <summary>The two parts of an API key.</summary>
/// <param name="Prefix">Public lookup identifier.</param>
/// <param name="Secret">Secret part; never stored or logged.</param>
public readonly record struct ApiKeyParts(string Prefix, string Secret)
{
    /// <summary>The full key, as shown to the user once.</summary>
    public string ToKey() => $"{ApiKeyFormat.Scheme}_{Prefix}_{Secret}";

    /// <summary>Never print the secret by accident.</summary>
    public override string ToString() => $"{ApiKeyFormat.Scheme}_{Prefix}_…";
}
