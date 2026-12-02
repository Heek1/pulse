using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Pulse.Hosting;

/// <summary>
/// Writes a health report as compact JSON:
/// <c>{"status":"Healthy","durationMs":1.2,"checks":{"postgres":{"status":"Healthy","durationMs":0.8}}}</c>.
/// </summary>
/// <remarks>
/// Check descriptions and exceptions are deliberately left out. They can contain
/// host names or driver messages, and the health endpoints are unauthenticated.
/// Failures are logged server-side by the health-check service instead.
/// </remarks>
internal static class HealthResponseWriter
{
    public static async Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        await using var writer = new Utf8JsonWriter(context.Response.BodyWriter);
        Write(writer, report);
        await writer.FlushAsync(context.RequestAborted);
    }

    internal static void Write(Utf8JsonWriter writer, HealthReport report)
    {
        writer.WriteStartObject();
        writer.WriteString("status", report.Status.ToString());
        writer.WriteNumber("durationMs", Milliseconds(report.TotalDuration));

        writer.WriteStartObject("checks");
        foreach (var (name, entry) in report.Entries)
        {
            writer.WriteStartObject(name);
            writer.WriteString("status", entry.Status.ToString());
            writer.WriteNumber("durationMs", Milliseconds(entry.Duration));
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static double Milliseconds(TimeSpan duration) => Math.Round(duration.TotalMilliseconds, 2);
}
