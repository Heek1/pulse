using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Pulse.Core.Alerts;

/// <summary>
/// How Pulse signs a webhook and how a receiver checks it (docs/decisions/0028):
/// <c>Pulse-Signature: t=&lt;unix seconds&gt;,v1=&lt;hex HMAC-SHA256(secret, "&lt;t&gt;." + body)&gt;</c>,
/// where the key is the secret's UTF-8 bytes, exactly as shown when it was made.
/// </summary>
public static class WebhookSignature
{
    public const string SignatureHeader = "Pulse-Signature";
    public const string DeliveryHeader = "Pulse-Delivery";
    public const string EventHeader = "Pulse-Event";

    /// <summary>What every secret starts with, so one is easy to recognise in a config file or a leak scan.</summary>
    public const string SecretPrefix = "pulse_whsec_";

    /// <summary>Random bytes in a secret.</summary>
    public const int SecretBytes = 32;

    /// <summary>How old a signature a receiver should accept.</summary>
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    /// <summary>A new secret: the prefix and 32 random bytes in URL-safe base64.</summary>
    public static string NewSecret() =>
        SecretPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(SecretBytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The header value for a body sent at <paramref name="timestamp"/> (Unix seconds).</summary>
    public static string Sign(string secret, long timestamp, ReadOnlySpan<byte> body)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        return string.Create(CultureInfo.InvariantCulture, $"t={timestamp},v1={Convert.ToHexStringLower(Mac(secret, timestamp, body))}");
    }

    /// <summary>
    /// Checks a header as a receiver should: a timestamp within
    /// <paramref name="tolerance"/> of <paramref name="now"/>, and a <c>v1</c>
    /// signature equal to the one computed over the raw body, compared in
    /// constant time.
    /// </summary>
    public static bool Verify(string? header, string secret, ReadOnlySpan<byte> body, DateTimeOffset now, TimeSpan? tolerance = null)
    {
        if (string.IsNullOrEmpty(header) || string.IsNullOrEmpty(secret))
        {
            return false;
        }

        long? timestamp = null;
        var signatures = new List<byte[]>();
        foreach (var part in header.Split(','))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0)
            {
                continue;
            }

            var (key, value) = (part[..separator].Trim(), part[(separator + 1)..].Trim());
            if (key == "t" && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var t))
            {
                timestamp = t;
            }
            else if (key == "v1" && value.Length == 64)
            {
                try
                {
                    signatures.Add(Convert.FromHexString(value));
                }
                catch (FormatException)
                {
                    // Not a signature; ignored.
                }
            }
        }

        if (timestamp is not { } sent || signatures.Count == 0)
        {
            return false;
        }

        var age = now - DateTimeOffset.FromUnixTimeSeconds(sent);
        if (age.Duration() > (tolerance ?? Tolerance))
        {
            return false;
        }

        var expected = Mac(secret, sent, body);
        var match = false;
        foreach (var signature in signatures)
        {
            match |= CryptographicOperations.FixedTimeEquals(signature, expected);
        }

        return match;
    }

    private static byte[] Mac(string secret, long timestamp, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{timestamp}."));
        var message = new byte[prefix.Length + body.Length];
        prefix.CopyTo(message, 0);
        body.CopyTo(message.AsSpan(prefix.Length));
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), message);
    }
}
