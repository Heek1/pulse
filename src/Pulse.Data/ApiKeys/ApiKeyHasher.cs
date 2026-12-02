using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace Pulse.Data.ApiKeys;

/// <summary>
/// Hashes API key secrets with Argon2id and stores them as PHC strings:
/// <c>$argon2id$v=19$m=19456,t=2,p=1$&lt;salt&gt;$&lt;hash&gt;</c>. The parameters
/// travel with each hash, so they can be raised later without breaking
/// existing keys. Defaults follow the OWASP baseline (19 MiB, 2 passes, 1 lane).
/// </summary>
public sealed class ApiKeyHasher
{
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    // Upper bounds when *verifying*: a tampered row must not be able to make
    // one verification allocate gigabytes or run for minutes.
    private const int MaxMemoryKiB = 262_144;
    private const int MaxIterations = 10;
    private const int MaxParallelism = 8;

    private readonly Argon2Parameters _parameters;

    /// <summary>Uses <see cref="Argon2Parameters.Default"/>.</summary>
    public ApiKeyHasher()
        : this(Argon2Parameters.Default)
    {
    }

    /// <summary>Uses the given cost parameters for new hashes.</summary>
    public ApiKeyHasher(Argon2Parameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (!WithinBounds(parameters.MemoryKiB, parameters.Iterations, parameters.Parallelism))
        {
            throw new ArgumentOutOfRangeException(nameof(parameters), parameters, "Argon2 parameters are out of bounds.");
        }

        _parameters = parameters;
    }

    /// <summary>Hashes a secret with a fresh random salt.</summary>
    public async Task<string> HashAsync(string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        var (memory, iterations, parallelism) = _parameters;
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = await DeriveAsync(secret, salt, memory, iterations, parallelism, HashBytes);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"$argon2id$v=19$m={memory},t={iterations},p={parallelism}${Base64(salt)}${Base64(hash)}");
    }

    /// <summary>
    /// Whether <paramref name="secret"/> matches <paramref name="phc"/>, using the
    /// parameters recorded in the hash. Malformed or out-of-bounds hashes never
    /// match. The comparison is constant-time.
    /// </summary>
    public static async Task<bool> VerifyAsync(string secret, string phc)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (secret.Length == 0
            || !TryParse(phc, out var memory, out var iterations, out var parallelism, out var salt, out var expected))
        {
            return false;
        }

        var actual = await DeriveAsync(secret, salt, memory, iterations, parallelism, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static bool WithinBounds(int memory, int iterations, int parallelism) =>
        memory is >= 8 and <= MaxMemoryKiB
        && iterations is >= 1 and <= MaxIterations
        && parallelism is >= 1 and <= MaxParallelism
        && memory >= 8 * parallelism;

    private static async Task<byte[]> DeriveAsync(string secret, byte[] salt, int memory, int iterations, int parallelism, int length)
    {
        var password = Encoding.UTF8.GetBytes(secret);
        try
        {
            using var argon2 = new Argon2id(password)
            {
                Salt = salt,
                MemorySize = memory,
                Iterations = iterations,
                DegreeOfParallelism = parallelism,
            };
            return await argon2.GetBytesAsync(length);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
        }
    }

    private static bool TryParse(string? phc, out int memory, out int iterations, out int parallelism, out byte[] salt, out byte[] hash)
    {
        memory = iterations = parallelism = 0;
        salt = hash = [];

        var parts = phc?.Split('$');
        if (parts is not ["", "argon2id", "v=19", var parameters, var saltText, var hashText])
        {
            return false;
        }

        foreach (var parameter in parameters.Split(','))
        {
            var pair = parameter.Split('=');
            if (pair.Length != 2 || !int.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                return false;
            }

            switch (pair[0])
            {
                case "m": memory = value; break;
                case "t": iterations = value; break;
                case "p": parallelism = value; break;
                default: return false;
            }
        }

        if (!WithinBounds(memory, iterations, parallelism))
        {
            return false;
        }

        return TryFromBase64(saltText, out salt) && salt.Length >= 8
            && TryFromBase64(hashText, out hash) && hash.Length >= 16;
    }

    private static string Base64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=');

    private static bool TryFromBase64(string text, out byte[] bytes)
    {
        var padded = text.PadRight(text.Length + ((4 - (text.Length % 4)) % 4), '=');
        bytes = new byte[padded.Length];
        if (!Convert.TryFromBase64String(padded, bytes, out var written))
        {
            bytes = [];
            return false;
        }

        bytes = bytes[..written];
        return true;
    }
}

/// <summary>Argon2id cost parameters for new hashes.</summary>
/// <param name="MemoryKiB">Memory cost in KiB.</param>
/// <param name="Iterations">Number of passes.</param>
/// <param name="Parallelism">Degree of parallelism (lanes).</param>
public sealed record Argon2Parameters(int MemoryKiB, int Iterations, int Parallelism)
{
    /// <summary>OWASP baseline for Argon2id: 19 MiB, 2 passes, 1 lane.</summary>
    public static Argon2Parameters Default { get; } = new(19_456, 2, 1);
}
