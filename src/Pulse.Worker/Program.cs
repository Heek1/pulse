using Pulse.Data;
using Pulse.Hosting;
using Pulse.Worker;

// Container health check: `dotnet Pulse.Worker.dll --probe http://127.0.0.1:8080/readyz`.
if (HealthProbe.IsRequested(args))
{
    return await HealthProbe.RunAsync(args, Console.Error);
}

// One-shot schema migration: `dotnet Pulse.Worker.dll migrate`.
if (MigrateCommand.IsRequested(args))
{
    return await MigrateCommand.RunAsync(args);
}

var builder = WebApplication.CreateBuilder(args);

builder.AddPulseServiceDefaults();
builder.Services.AddPulseData(clientName: "pulse-worker");
builder.Services.AddHostedService<PartitionMaintenanceService>();

var app = builder.Build();

app.MapPulseHealthEndpoints();

await app.RunAsync();
return 0;
