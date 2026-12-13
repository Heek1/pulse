using Pulse.Api.Ask;
using Pulse.Api.Auth;
using Pulse.Api.Ingest;
using Pulse.Api.Live;
using Pulse.Data;
using Pulse.Data.Alerts;
using Pulse.Data.Replay;
using Pulse.Hosting;
using Pulse.Hosting.Telemetry;

// Container health check: `dotnet Pulse.Api.dll --probe http://127.0.0.1:8080/readyz`.
if (HealthProbe.IsRequested(args))
{
    return await HealthProbe.RunAsync(args, Console.Error);
}

var builder = WebApplication.CreateBuilder(args);

builder.AddPulseServiceDefaults();
builder.AddPulseTelemetry("pulse-api");
builder.Services.AddPulseData(clientName: "pulse-api");
builder.Services.AddPulseKeyRingCertificate(builder.Configuration);
builder.Services.AddPulseIngest();
builder.Services.AddPulseDashboardAuth(builder.Configuration);
builder.Services.AddPulseLive();
builder.Services.AddPulseAlerts();
builder.Services.AddPulseAsk();
builder.Services.AddPulseReplay();

var app = builder.Build();

app.UsePulseTrustedProxies();
app.UsePulseSecurityHeaders();
app.UseExceptionHandler();
app.UsePulsePublicOrigin();
app.UsePulseLiveOrigin();
app.UseAuthentication();
app.UseAuthorization();

app.MapPulseHealthEndpoints();
app.MapPulseIngest();
app.MapPulseDashboard();
app.MapPulseLive();

await app.RunAsync();
return 0;
