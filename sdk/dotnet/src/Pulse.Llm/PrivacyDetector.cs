namespace Pulse.Llm;

/// <summary>A built-in detector of Privacy Shield. They run in this order: secrets first, because they contain digits and <c>@</c>.</summary>
public enum PrivacyDetector
{
    /// <summary>API keys (OpenAI, Anthropic, Stripe, AWS, GitHub, GitLab, Slack, Google, Pulse) and PEM private keys.</summary>
    Secret,

    /// <summary>JSON Web Tokens.</summary>
    Jwt,

    /// <summary>E-mail addresses.</summary>
    Email,

    /// <summary>IBANs with a valid ISO 13616 checksum.</summary>
    Iban,

    /// <summary>Card numbers that pass the Luhn check.</summary>
    Card,

    /// <summary>International numbers (<c>+…</c> or <c>00…</c>) and North American formats.</summary>
    Phone,
}
