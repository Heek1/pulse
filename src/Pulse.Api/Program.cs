using Pulse.Api.Ingest;
using Pulse.Data;
using Pulse.Hosting;

// Container health check: `dotnet Pulse.Api.dll --probe http://127.0.0.1:8080/readyz`.
if (HealthProbe.IsRequested(args))
{
    return await HealthProbe.RunAsync(args, Console.Error);
}

var builder = WebApplication.CreateBuilder(args);

builder.AddPulseServiceDefaults();
builder.Services.AddPulseData(clientName: "pulse-api");
builder.Services.AddPulseIngest();

var app = builder.Build();

app.UseExceptionHandler();
app.UseAuthentication();
app.UseAuthorization();

app.MapPulseHealthEndpoints();
app.MapPulseIngest();

await app.RunAsync();
return 0;
