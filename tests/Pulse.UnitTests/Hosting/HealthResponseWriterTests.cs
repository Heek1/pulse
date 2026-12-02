using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Pulse.Hosting;

namespace Pulse.UnitTests.Hosting;

public sealed class HealthResponseWriterTests
{
    [Fact]
    public void Write_ReportsOverallAndPerCheckStatusWithDurations()
    {
        var report = new HealthReport(
            new Dictionary<string, HealthReportEntry>
            {
                ["postgres"] = Entry(HealthStatus.Healthy, TimeSpan.FromMilliseconds(1.2345)),
                ["redis"] = Entry(HealthStatus.Unhealthy, TimeSpan.FromMilliseconds(3)),
            },
            HealthStatus.Unhealthy,
            TimeSpan.FromMilliseconds(4.5));

        using var json = Render(report);
        var root = json.RootElement;

        root.GetProperty("status").GetString().ShouldBe("Unhealthy");
        root.GetProperty("durationMs").GetDouble().ShouldBe(4.5);
        var checks = root.GetProperty("checks");
        checks.GetProperty("postgres").GetProperty("status").GetString().ShouldBe("Healthy");
        checks.GetProperty("postgres").GetProperty("durationMs").GetDouble().ShouldBe(1.23);
        checks.GetProperty("redis").GetProperty("status").GetString().ShouldBe("Unhealthy");
    }

    [Fact]
    public void Write_NeverExposesDescriptionsExceptionsOrData()
    {
        const string Secret = "Host=db.internal;Password=hunter2";
        var entry = new HealthReportEntry(
            HealthStatus.Unhealthy,
            description: Secret,
            duration: TimeSpan.FromMilliseconds(2),
            exception: new InvalidOperationException(Secret),
            data: new Dictionary<string, object> { ["connection"] = Secret });
        var report = new HealthReport(
            new Dictionary<string, HealthReportEntry> { ["postgres"] = entry },
            TimeSpan.FromMilliseconds(2));

        var text = RenderText(report);

        text.ShouldNotContain("hunter2");
        text.ShouldNotContain("db.internal");
        using var json = JsonDocument.Parse(text);
        json.RootElement.GetProperty("checks").GetProperty("postgres")
            .EnumerateObject().Select(p => p.Name)
            .ShouldBe(["status", "durationMs"]);
    }

    [Fact]
    public void Write_WithoutChecks_ReportsEmptyChecksObject()
    {
        var report = new HealthReport(new Dictionary<string, HealthReportEntry>(), TimeSpan.Zero);

        using var json = Render(report);

        json.RootElement.GetProperty("status").GetString().ShouldBe("Healthy");
        json.RootElement.GetProperty("checks").EnumerateObject().ShouldBeEmpty();
    }

    private static HealthReportEntry Entry(HealthStatus status, TimeSpan duration) =>
        new(status, description: null, duration, exception: null, data: null);

    private static JsonDocument Render(HealthReport report) => JsonDocument.Parse(RenderText(report));

    private static string RenderText(HealthReport report)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            HealthResponseWriter.Write(writer, report);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
