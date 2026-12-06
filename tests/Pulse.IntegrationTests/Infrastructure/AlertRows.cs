using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pulse.Core.Metrics;
using Pulse.Data;
using Pulse.Data.Entities;

namespace Pulse.IntegrationTests.Infrastructure;

/// <summary>Writes alert rules and the rollups they read, straight to the database.</summary>
public static class AlertRows
{
    public const string Name = "Checkout errors";

    public static async Task<Guid> CreateRuleAsync(
        DataTestHost host,
        Guid projectId,
        string protectedSecret,
        string webhookUrl = "https://hooks.example.com/pulse",
        string metric = "error_rate",
        string comparison = "above",
        double threshold = 3,
        int windowMinutes = 10,
        bool enabled = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        var now = host.Time.GetUtcNow();
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var rule = new AlertRule
        {
            Id = Guid.CreateVersion7(),
            ProjectId = projectId,
            Name = Name,
            Metric = metric,
            Comparison = comparison,
            Threshold = threshold,
            WindowMinutes = windowMinutes,
            WebhookUrl = webhookUrl,
            SecretProtected = protectedSecret,
            Enabled = enabled,
            State = "ok",
            StateSince = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.AlertRules.Add(rule);
        await db.SaveChangesAsync(cancellationToken);
        return rule.Id;
    }

    /// <summary>One minute of calls to one model; durations fill the latency histogram.</summary>
    public static async Task AddRollupAsync(
        NpgsqlDataSource dataSource,
        Guid projectId,
        DateTimeOffset minute,
        int calls,
        int errors,
        decimal costUsd = 0m,
        double durationMs = 500,
        string model = "gpt-4.1",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        await using var command = dataSource.CreateCommand(
            """
            INSERT INTO rollups_minute (project_id, bucket, provider, model, calls, errors, input_tokens, output_tokens,
                                        cost_usd, duration_ms_sum, latency_histogram)
            VALUES (@project, @bucket, 'openai', @model, @calls, @errors, 0, 0, @cost, @sum, @histogram)
            """);
        command.Parameters.AddWithValue("project", projectId);
        command.Parameters.AddWithValue("bucket", minute);
        command.Parameters.AddWithValue("model", model);
        command.Parameters.AddWithValue("calls", calls);
        command.Parameters.AddWithValue("errors", errors);
        command.Parameters.AddWithValue("cost", costUsd);
        command.Parameters.AddWithValue("sum", durationMs * calls);
        command.Parameters.AddWithValue("histogram", LatencyHistogram.Create(Enumerable.Repeat(durationMs, calls)));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The start of the minute <paramref name="now"/> falls in.</summary>
    public static DateTimeOffset MinuteOf(DateTimeOffset now) =>
        new(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerMinute), TimeSpan.Zero);
}
