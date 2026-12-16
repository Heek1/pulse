using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Pulse.Llm;

/// <summary>
/// Privacy Shield: masks personal data and secrets in recorded content before it
/// leaves the application (docs/decisions/0014-privacy-shield-in-the-sdk.md).
/// </summary>
/// <remarks>
/// Each detected value is replaced by a placeholder such as <c>&lt;email:kfbnoaedlh&gt;</c>.
/// The letters are an HMAC of the value under a key known only to the application,
/// so the same value always gets the same placeholder while the original cannot be
/// recovered. Detectors, checks and key derivation match the Python and TypeScript
/// SDKs, so every SDK gives a value the same placeholder under the same key.
/// Placeholders contain no digits, so no detector matches one again.
/// </remarks>
internal sealed partial class PrivacyShield : IMasker
{
    private const string PlaceholderLetters = "abcdefghijklmnop"; // one letter per hex digit
    private const int PlaceholderLength = 10;
    private const int MinLength = 6; // nothing shorter can contain a detectable value

    private const string SecretPattern =
        "-----BEGIN [A-Z ]*PRIVATE KEY-----[\\s\\S]{1,8192}?-----END [A-Z ]*PRIVATE KEY-----" +
        "|(?<![A-Za-z0-9_-])(?:" +
        "sk-(?:ant-|proj-|svcacct-|admin-)?[A-Za-z0-9_-]{20,}" + // OpenAI, Anthropic
        "|(?:sk|rk)_(?:live|test)_[A-Za-z0-9]{16,}" + // Stripe secret and restricted keys
        "|pk_[a-z2-7]{10}_[a-z2-7]{52}" + // Pulse ingest keys
        "|(?:AKIA|ASIA)[0-9A-Z]{16}" + // AWS access key ids
        "|gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{40,}" + // GitHub
        "|glpat-[A-Za-z0-9_-]{20,}" + // GitLab
        "|xox[abposr]-[A-Za-z0-9-]{10,}" + // Slack
        "|AIza[0-9A-Za-z_-]{35}" + // Google API keys
        ")(?![A-Za-z0-9_-])";

    private const string JwtPattern = "(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{8,}\\.eyJ[A-Za-z0-9_-]{8,}\\.[A-Za-z0-9_-]{8,}";
    private const string EmailPattern = "(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]{1,64}@(?:[A-Za-z0-9-]{1,63}\\.)+[A-Za-z]{2,24}(?![A-Za-z0-9-])";
    private const string IbanPattern = "(?<![A-Za-z0-9])[A-Z]{2}[0-9]{2}(?: ?[A-Z0-9]{4}){2,7}(?: ?[A-Z0-9]{1,4})?(?![A-Za-z0-9])";
    private const string CardPattern = "(?<![0-9.-])[0-9](?:[ -]?[0-9]){12,18}(?![0-9])";

    // Digits are ASCII, as in the TypeScript SDK; Python's \w is [\p{L}\p{N}_] here.
    private const string PhonePattern =
        "(?<![\\p{L}\\p{N}_+])(?:\\+|00)[1-9][0-9]{0,2}(?:[ .-]?\\(?[0-9]{1,4}\\)?){2,5}(?![0-9])" + // international
        "|(?<![\\p{L}\\p{N}_])\\([0-9]{3}\\) ?[0-9]{3}[ .-][0-9]{4}(?![0-9])" + // (555) 123-4567
        "|(?<![\\p{L}\\p{N}_.-])[0-9]{3}[ .-][0-9]{3}[ .-][0-9]{4}(?![0-9.-])"; // 555-123-4567

    private static readonly byte[] KeyContext = "pulse-privacy-shield-v1\0"u8.ToArray();

    private static readonly Detector[] BuiltIn =
    [
        new("secret", SecretRegex(), null, IsSecret, Same, PrivacyDetector.Secret),
        new("jwt", JwtRegex(), "eyJ", Always, Same, PrivacyDetector.Jwt),
        new("email", EmailRegex(), "@", Always, value => value.ToLowerInvariant(), PrivacyDetector.Email),
        new("iban", IbanRegex(), null, IsIban, IbanNormal, PrivacyDetector.Iban),
        new("card", CardRegex(), null, IsCard, Digits, PrivacyDetector.Card),
        new("phone", PhoneRegex(), null, IsPhone, PhoneNormal, PrivacyDetector.Phone),
    ];

    private readonly byte[] _key;
    private readonly Func<string, string>? _redact;
    private readonly Detector[] _detectors;

    /// <param name="options">What to mask; every built-in detector when <see langword="null"/>.</param>
    /// <param name="key">The placeholder key; derived from <paramref name="apiKey"/> when empty.</param>
    /// <param name="apiKey">The API key, used only to derive a key.</param>
    public PrivacyShield(PrivacyShieldOptions? options, string? key, string? apiKey)
    {
        options ??= new PrivacyShieldOptions();
        Check(options);
        _key = KeyMaterial(key, apiKey);
        _redact = options.Redact;
        var selected = options.Detect is null ? null : new HashSet<PrivacyDetector>(options.Detect);
        var detectors = BuiltIn.Where(detector => selected is null || selected.Contains(detector.BuiltIn!.Value)).ToList();
        foreach (var (name, pattern) in options.Patterns ?? new Dictionary<string, Regex>())
        {
            detectors.Add(new Detector(name, pattern, null, Always, Same, null));
        }

        _detectors = [.. detectors];
    }

    /// <summary>Refuses options that cannot work, so a typo fails at start-up rather than leaking data later.</summary>
    public static void Check(PrivacyShieldOptions options)
    {
        foreach (var detector in options.Detect ?? [])
        {
            if (!Enum.IsDefined(detector))
            {
                throw new ArgumentOutOfRangeException(nameof(options), detector, "Choose detectors from PrivacyDetector.");
            }
        }

        foreach (var (name, pattern) in options.Patterns ?? new Dictionary<string, Regex>())
        {
            if (!IsKindName(name))
            {
                throw new ArgumentException($"The pattern name \"{name}\" must be lowercase letters, digits or _ (at most 32), starting with a letter.", nameof(options));
            }

            if (pattern is null)
            {
                throw new ArgumentException($"The pattern \"{name}\" is null.", nameof(options));
            }
        }
    }

    /// <inheritdoc/>
    public string Mask(string text, IDictionary<string, object?> counts)
    {
        var masked = text;
        if (masked.Length >= MinLength)
        {
            try
            {
                foreach (var detector in _detectors)
                {
                    if (detector.Hint is null || masked.Contains(detector.Hint, StringComparison.Ordinal))
                    {
                        masked = detector.Pattern.Replace(masked, match => Replace(detector, match.Value, counts));
                    }
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // A custom pattern that times out, say: never send what could not be checked.
                Log.Warn("Privacy Shield could not check a string; it is dropped", error);
                Wire.Increment(counts, "pulse.privacy.failed");
                return "<privacy failed>";
            }
        }

        if (_redact is null)
        {
            return masked;
        }

        try
        {
            return _redact(masked) ?? "";
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log.Warn("the redact hook failed; the string is dropped", error);
            Wire.Increment(counts, "pulse.privacy.redact_failed");
            return "<redact failed>";
        }
    }

    /// <inheritdoc/>
    public JsonNode? MaskTree(JsonNode? value, IDictionary<string, object?> counts) => value switch
    {
        JsonObject properties => new JsonObject(properties.Select(pair => KeyValuePair.Create(pair.Key, MaskTree(pair.Value, counts)))),
        JsonArray items => new JsonArray([.. items.Select(item => MaskTree(item, counts))]),
        JsonValue scalar when scalar.GetValueKind() == JsonValueKind.String => JsonValue.Create(Mask(scalar.GetValue<string>(), counts)),
        _ => value?.DeepClone(),
    };

    /// <summary>The placeholder for a normalised value of a kind, such as <c>&lt;email:hcnhbkijpj&gt;</c>.</summary>
    internal string Placeholder(string kind, string value)
    {
        var digest = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{kind}\0{value}"));
        Span<char> letters = stackalloc char[PlaceholderLength];
        for (var index = 0; index < PlaceholderLength; index++)
        {
            var octet = digest[index / 2];
            letters[index] = PlaceholderLetters[index % 2 == 0 ? octet >> 4 : octet & 0xF];
        }

        return string.Concat("<", kind, ":", new string(letters), ">");
    }

    /// <summary>Whether a digit string passes the Luhn checksum used by payment cards.</summary>
    internal static bool Luhn(string number)
    {
        var total = 0;
        for (var position = 0; position < number.Length; position++)
        {
            var digit = number[number.Length - 1 - position] - '0';
            if (position % 2 == 1)
            {
                digit = digit > 4 ? (digit * 2) - 9 : digit * 2;
            }

            total += digit;
        }

        return total % 10 == 0;
    }

    private string Replace(Detector detector, string value, IDictionary<string, object?> counts)
    {
        if (!detector.Valid(value))
        {
            return value;
        }

        Wire.Increment(counts, $"pulse.privacy.{detector.Kind}");
        return Placeholder(detector.Kind, detector.Normalise(value));
    }

    private static byte[] KeyMaterial(string? key, string? apiKey)
    {
        if (!string.IsNullOrEmpty(key))
        {
            return Encoding.UTF8.GetBytes(key);
        }

        if (!string.IsNullOrEmpty(apiKey))
        {
            // A subkey, never the API key itself: placeholders must not help anyone guess it.
            return HMACSHA256.HashData(Encoding.UTF8.GetBytes(apiKey), KeyContext);
        }

        return RandomNumberGenerator.GetBytes(32); // nothing is sent without an API key; stable within the process
    }

    private static bool IsKindName(string name) =>
        name is { Length: >= 1 and <= 32 } && char.IsAsciiLetterLower(name[0]) &&
        name.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '_');

    private static bool Always(string value) => true;

    private static string Same(string value) => value;

    private static string Digits(string value) => string.Concat(value.Where(char.IsAsciiDigit));

    private static bool IsCard(string value)
    {
        // Issuer ranges start with 2-6; this keeps millisecond timestamps and ids from looking like cards.
        var number = Digits(value);
        return number.Length is >= 13 and <= 19 && number[0] is >= '2' and <= '6' && number.Distinct().Skip(1).Any() && Luhn(number);
    }

    // Real keys are random and contain digits; "sk-learn-compatible-..." is prose.
    private static bool IsSecret(string value) =>
        value.Contains("PRIVATE KEY", StringComparison.Ordinal) || value.Any(char.IsAsciiDigit);

    private static string IbanNormal(string value) => value.Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();

    /// <summary>ISO 13616: move the first four characters to the end, letters to numbers, mod 97 == 1.</summary>
    private static bool IsIban(string value)
    {
        var compact = IbanNormal(value);
        if (compact.Length is < 15 or > 34)
        {
            return false;
        }

        var rest = 0;
        foreach (var character in string.Concat(compact.AsSpan(4), compact.AsSpan(0, 4)))
        {
            if (char.IsAsciiDigit(character))
            {
                rest = ((rest * 10) + (character - '0')) % 97;
            }
            else if (char.IsAsciiLetterUpper(character))
            {
                rest = ((rest * 100) + (character - 'A' + 10)) % 97; // a letter is two digits, 10 to 35
            }
            else
            {
                return false;
            }
        }

        return rest == 1;
    }

    private static bool IsPhone(string value) => Digits(value).Length is >= 7 and <= 15;

    private static string PhoneNormal(string value)
    {
        var number = Digits(value);
        return value.TrimStart().StartsWith("00", StringComparison.Ordinal) ? number[2..] : number;
    }

    [GeneratedRegex(SecretPattern, RegexOptions.CultureInvariant)]
    private static partial Regex SecretRegex();

    [GeneratedRegex(JwtPattern, RegexOptions.CultureInvariant)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(EmailPattern, RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(IbanPattern, RegexOptions.CultureInvariant)]
    private static partial Regex IbanRegex();

    [GeneratedRegex(CardPattern, RegexOptions.CultureInvariant)]
    private static partial Regex CardRegex();

    [GeneratedRegex(PhonePattern, RegexOptions.CultureInvariant)]
    private static partial Regex PhoneRegex();

    /// <param name="Kind">The placeholder's name.</param>
    /// <param name="Pattern">Finds candidates.</param>
    /// <param name="Hint">A substring every match contains: skips the regular expression for most strings.</param>
    /// <param name="Valid">Checks a candidate, such as the Luhn sum of a card number.</param>
    /// <param name="Normalise">Makes equal values equal text, so they get one placeholder.</param>
    /// <param name="BuiltIn">Which built-in detector this is; <see langword="null"/> for a custom pattern.</param>
    private sealed record Detector(string Kind, Regex Pattern, string? Hint, Func<string, bool> Valid, Func<string, string> Normalise, PrivacyDetector? BuiltIn);
}
