using Pulse.Data;
using Pulse.Data.Alerts;
using Pulse.Data.Evals;
using Pulse.Data.Replay;
using Pulse.Hosting;
using Pulse.Hosting.Telemetry;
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

// Local development and demos: `dotnet Pulse.Worker.dll create-key --project demo`.
if (CreateKeyCommand.IsRequested(args))
{
    return await CreateKeyCommand.RunAsync(args);
}

var builder = WebApplication.CreateBuilder(args);

builder.AddPulseServiceDefaults();
builder.AddPulseTelemetry("pulse-worker");
builder.Services.AddPulseData(clientName: "pulse-worker");
builder.Services.AddPulseKeyRingCertificate(builder.Configuration);
builder.Services.AddHostedService<PartitionMaintenanceService>();
builder.Services.AddHostedService<ProjectPurgeService>();
builder.Services.AddHostedService<BudgetGuardService>();
builder.Services.AddPulseAlerts();
builder.Services.AddHostedService<AlertEvaluationService>();
builder.Services.AddHostedService<WebhookDeliveryService>();

// Judges call the provider an owner picked, with the project's own key (docs/decisions/0044).
builder.Services.AddPulseReplay();
builder.Services.AddSingleton<JudgeGrader>();
builder.Services.AddHostedService<JudgeGradingService>();
builder.Services.AddOptions<WorkerOptions>()
    .BindConfiguration(WorkerOptions.Section)
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddSingleton<WorkerMetrics>();
builder.Services.AddSingleton<SpanStreamConsumer>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<SpanStreamConsumer>());

var app = builder.Build();

app.MapPulseHealthEndpoints();

await app.RunAsync();
return 0;
