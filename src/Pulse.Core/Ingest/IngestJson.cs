using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pulse.Core.Ingest;

/// <summary>JSON settings of the ingest contract and the stream format.</summary>
public static class IngestJson
{
    /// <summary>
    /// Request parsing: camelCase, unknown fields rejected (a client can never
    /// smuggle a <c>projectId</c> or anything else past the schema), bounded depth.
    /// </summary>
    public static JsonSerializerOptions Request { get; } = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = IngestLimits.MaxJsonDepth,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
    };

    /// <summary>Stream envelopes, written by the API and read by workers.</summary>
    public static JsonSerializerOptions Envelope { get; } = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = IngestLimits.MaxJsonDepth + 4,
    };
}
