namespace Pulse.Llm;

/// <summary>What describes a whole trace; sent with its first span.</summary>
public sealed class PulseTraceOptions
{
    /// <summary>Shown in the list of requests; "trace" by default.</summary>
    public string? Name { get; set; }

    /// <summary>What the trace's own span does; <see cref="PulseSpanKind.Chain"/> by default.</summary>
    public PulseSpanKind Kind { get; set; } = PulseSpanKind.Chain;

    /// <summary>Your reference for the end user, such as an id; never an email (Privacy Shield would mask it anyway).</summary>
    public string? UserRef { get; set; }

    /// <summary>Groups the traces of one conversation or session.</summary>
    public string? SessionRef { get; set; }

    /// <summary>Up to 20 labels to filter by.</summary>
    public IEnumerable<string>? Tags { get; set; }

    /// <summary>Small JSON-friendly values to filter and group by.</summary>
    public IReadOnlyDictionary<string, object?>? Metadata { get; set; }
}
