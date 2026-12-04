namespace Pulse.Core.Ingest;

/// <summary>What a span represents. Stored as <c>smallint</c>; values never change.</summary>
public enum SpanKind
{
    /// <summary>A call to a language model.</summary>
    Llm = 0,

    /// <summary>A tool or function call.</summary>
    Tool = 1,

    /// <summary>A search over documents or vectors.</summary>
    Retrieval = 2,

    /// <summary>A grouping step in a pipeline.</summary>
    Chain = 3,

    /// <summary>An agent step that decides what to do next.</summary>
    Agent = 4,
}

/// <summary>How a span ended. Stored as <c>smallint</c>; values never change.</summary>
public enum SpanStatus
{
    /// <summary>Completed normally.</summary>
    Ok = 0,

    /// <summary>Failed; <c>errorMessage</c> may say why.</summary>
    Error = 1,
}

/// <summary>Wire names of the enums (lowercase, as in the JSON contract).</summary>
public static class SpanWireNames
{
    public static string Format(SpanKind kind) => kind switch
    {
        SpanKind.Llm => "llm",
        SpanKind.Tool => "tool",
        SpanKind.Retrieval => "retrieval",
        SpanKind.Chain => "chain",
        SpanKind.Agent => "agent",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static string Format(SpanStatus status) => status switch
    {
        SpanStatus.Ok => "ok",
        SpanStatus.Error => "error",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    public static bool TryParseKind(string? value, out SpanKind kind)
    {
        (var ok, kind) = value switch
        {
            "llm" => (true, SpanKind.Llm),
            "tool" => (true, SpanKind.Tool),
            "retrieval" => (true, SpanKind.Retrieval),
            "chain" => (true, SpanKind.Chain),
            "agent" => (true, SpanKind.Agent),
            _ => (false, default),
        };
        return ok;
    }

    public static bool TryParseStatus(string? value, out SpanStatus status)
    {
        (var ok, status) = value switch
        {
            "ok" => (true, SpanStatus.Ok),
            "error" => (true, SpanStatus.Error),
            _ => (false, default),
        };
        return ok;
    }
}
