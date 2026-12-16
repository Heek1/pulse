using System.Text.Json.Nodes;

namespace Pulse.Llm;

/// <summary>Fields that describe the whole trace; sent with its root span.</summary>
internal sealed class TraceInfo
{
    public string? Name { get; set; }
    public string? UserRef { get; set; }
    public string? SessionRef { get; set; }
    public List<string> Tags { get; set; } = [];

    /// <summary>A copy taken when the trace starts, so later changes to the caller's values are not recorded.</summary>
    public JsonObject? Metadata { get; set; }

    public static TraceInfo From(PulseTraceOptions options, string name)
    {
        JsonObject? metadata = null;
        if (options.Metadata is { Count: > 0 })
        {
            metadata = [];
            foreach (var (key, value) in options.Metadata)
            {
                metadata[Wire.WellFormed(key)] = Wire.ToJson(value, 4);
            }
        }

        return new TraceInfo
        {
            Name = name,
            UserRef = options.UserRef,
            SessionRef = options.SessionRef,
            Tags = options.Tags is null ? [] : [.. options.Tags],
            Metadata = metadata,
        };
    }
}
