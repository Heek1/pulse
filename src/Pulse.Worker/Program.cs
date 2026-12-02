using Pulse.Data;
using Pulse.Hosting;

// Container health check: `dotnet Pulse.Worker.dll --probe http://127.0.0.1:8080/readyz`.
if (HealthProbe.IsRequested(args))
{
    return await HealthProbe.RunAsync(args, Console.Error);
}

var builder = WebApplication.CreateBuilder(args);

builder.AddPulseServiceDefaults();
builder.Services.AddPulseData(clientName: "pulse-worker");

var app = builder.Build();

app.MapPulseHealthEndpoints();

await app.RunAsync();
return 0;
