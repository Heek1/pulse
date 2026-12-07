using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Pulse.Hosting.Telemetry;

namespace Pulse.UnitTests.Hosting;

public sealed class TelemetryTests
{
    private const string Endpoint = "http://collector:4318";

    [Fact]
    public void WithoutAnEndpoint_NothingIsExported()
    {
        var settings = TelemetrySettings.From(Configuration(), "pulse-api");

        settings.ShouldBe(new TelemetrySettings(Traces: false, Metrics: false, "pulse-api"));
        settings.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void AnEndpoint_ExportsTracesAndMetrics()
    {
        var settings = TelemetrySettings.From(Configuration(("OTEL_EXPORTER_OTLP_ENDPOINT", Endpoint)), "pulse-worker");

        settings.ShouldBe(new TelemetrySettings(Traces: true, Metrics: true, "pulse-worker"));
    }

    [Theory]
    [InlineData("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", true, false)]
    [InlineData("OTEL_EXPORTER_OTLP_METRICS_ENDPOINT", false, true)]
    public void ASignalEndpoint_ExportsThatSignal(string variable, bool traces, bool metrics)
    {
        var settings = TelemetrySettings.From(Configuration((variable, Endpoint)), "pulse-api");

        (settings.Traces, settings.Metrics).ShouldBe((traces, metrics));
    }

    [Theory]
    [InlineData("OTEL_TRACES_EXPORTER", "none", false, true)]
    [InlineData("OTEL_METRICS_EXPORTER", " None ", true, false)]
    [InlineData("OTEL_TRACES_EXPORTER", "otlp", true, true)]
    public void ExporterNone_TurnsASignalOff(string variable, string value, bool traces, bool metrics)
    {
        var settings = TelemetrySettings.From(Configuration(("OTEL_EXPORTER_OTLP_ENDPOINT", Endpoint), (variable, value)), "pulse-api");

        (settings.Traces, settings.Metrics).ShouldBe((traces, metrics));
    }

    [Theory]
    [InlineData("true", false)]
    [InlineData("TRUE", false)]
    [InlineData("false", true)]
    [InlineData("yes", true)]
    public void SdkDisabled_TurnsEverythingOff(string value, bool enabled)
    {
        var settings = TelemetrySettings.From(Configuration(("OTEL_EXPORTER_OTLP_ENDPOINT", Endpoint), ("OTEL_SDK_DISABLED", value)), "pulse-api");

        settings.Enabled.ShouldBe(enabled);
    }

    [Theory]
    [InlineData(null, "pulse-api")]
    [InlineData("  ", "pulse-api")]
    [InlineData(" pulse-api-eu ", "pulse-api-eu")]
    public void ServiceName_ComesFromOtelServiceName_WhenSet(string? value, string expected)
    {
        var settings = TelemetrySettings.From(Configuration(("OTEL_SERVICE_NAME", value)), "pulse-api");

        settings.ServiceName.ShouldBe(expected);
    }

    [Fact]
    public void TheComposeDefaults_BuildBothProviders()
    {
        // Docker Compose passes every variable through, empty when unset in .env.
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = Endpoint,
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
            ["OTEL_EXPORTER_OTLP_HEADERS"] = "",
            ["OTEL_METRICS_EXPORTER"] = "",
        });

        builder.AddPulseTelemetry("pulse-api");
        using var host = builder.Build();

        host.Services.GetService<TracerProvider>().ShouldNotBeNull();
        host.Services.GetService<MeterProvider>().ShouldNotBeNull();
    }

    [Fact]
    public void WithoutAnEndpoint_NoProviderIsRegistered()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });

        builder.AddPulseTelemetry("pulse-api");
        using var host = builder.Build();

        host.Services.GetService<TracerProvider>().ShouldBeNull();
        host.Services.GetService<MeterProvider>().ShouldBeNull();
    }

    [Theory]
    [InlineData("/v1/spans", null, true)]
    [InlineData("/v1/traces", "OTel-OTLP-Exporter-Dotnet/1.21.0", true)]
    [InlineData("/v1/traces", "Pulse-Self-Telemetry OTel-OTLP-Exporter-Dotnet/1.21.0", false)]
    [InlineData("/v1/traces", "pulse-self-telemetry", false)]
    [InlineData("/healthz", null, false)]
    [InlineData("/readyz", null, false)]
    [InlineData("/READYZ", null, false)]
    [InlineData("/readyzz", null, true)]
    public void ShouldTrace_SkipsHealthProbesAndPulsesOwnExports(string path, string? userAgent, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        if (userAgent is not null)
        {
            context.Request.Headers.UserAgent = userAgent;
        }

        TelemetryExtensions.ShouldTrace(context).ShouldBe(expected);
    }

    [Theory]
    [InlineData(ActivityKind.Client, false, SamplingDecision.Drop)]
    [InlineData(ActivityKind.Client, true, SamplingDecision.RecordAndSample)]
    [InlineData(ActivityKind.Server, false, SamplingDecision.RecordAndSample)]
    [InlineData(ActivityKind.Internal, false, SamplingDecision.RecordAndSample)]
    public void TheSampler_DropsOnlyClientSpansThatStartATrace(ActivityKind kind, bool hasParent, SamplingDecision expected)
    {
        var sampler = new DetachedClientSpanSampler(new AlwaysOnSampler());
        var parent = hasParent
            ? new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded)
            : default;
        var parameters = new SamplingParameters(parent, ActivityTraceId.CreateRandom(), "SELECT", kind);

        sampler.ShouldSample(parameters).Decision.ShouldBe(expected);
    }

    [Fact]
    public void TheSampler_LeavesOtherDecisionsToTheSdksSampler()
    {
        var sampler = new DetachedClientSpanSampler(new AlwaysOffSampler());
        var parameters = new SamplingParameters(default, ActivityTraceId.CreateRandom(), "GET /v1/traces", ActivityKind.Server);

        sampler.ShouldSample(parameters).Decision.ShouldBe(SamplingDecision.Drop);
    }

    private static IConfiguration Configuration(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)))
            .Build();
}
