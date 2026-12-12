using Microsoft.Extensions.Logging;
using Npgsql;
using Pulse.Core.Evals;

namespace Pulse.Data.Evals;

/// <summary>
/// Every project's enabled rule evaluators, ready to run, reloaded every
/// <see cref="RefreshInterval"/> (docs/decisions/0044). An evaluator whose row has
/// not changed keeps its compiled check, so a reload compiles only what changed.
/// </summary>
public sealed partial class EvaluatorCatalog(NpgsqlDataSource dataSource, TimeProvider time, ILogger<EvaluatorCatalog> logger)
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    private volatile Snapshot _snapshot = new(EvaluatorSet.Empty, new Dictionary<Guid, Compiled>(), DateTimeOffset.MinValue);

    public async ValueTask<EvaluatorSet> GetAsync(CancellationToken cancellationToken)
    {
        var snapshot = _snapshot;
        if (time.GetUtcNow() - snapshot.LoadedAt < RefreshInterval)
        {
            return snapshot.Set;
        }

        var compiled = new Dictionary<Guid, Compiled>();
        var byProject = new Dictionary<Guid, List<RuleEvaluator>>();
        await using (var command = dataSource.CreateCommand(
            """
            SELECT id, project_id, rule, value, span_name, model, updated_at
            FROM evaluators
            WHERE enabled AND kind = 'rule'
            ORDER BY project_id, created_at, id
            """))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                var updatedAt = reader.GetFieldValue<DateTimeOffset>(6);
                if (!snapshot.Compiled.TryGetValue(id, out var known) || known.UpdatedAt != updatedAt)
                {
                    var rule = reader.IsDBNull(2) ? null : reader.GetString(2);
                    var value = reader.IsDBNull(3) ? null : reader.GetString(3);
                    if (!EvalRules.TryParse(rule, out var parsed) || EvalRules.Problem(parsed, value) is not null)
                    {
                        // Saved rules are validated; one that no longer is (a newer limit) is left out, not fatal.
                        LogUnusable(logger, id);
                        continue;
                    }

                    known = new Compiled(
                        new RuleEvaluator(
                            id,
                            reader.IsDBNull(4) ? null : reader.GetString(4),
                            reader.IsDBNull(5) ? null : reader.GetString(5),
                            EvalCheck.Create(parsed, value)),
                        updatedAt);
                }

                compiled[id] = known;
                var projectId = reader.GetGuid(1);
                if (!byProject.TryGetValue(projectId, out var list))
                {
                    byProject[projectId] = list = [];
                }

                list.Add(known.Evaluator);
            }
        }

        var set = new EvaluatorSet(byProject.ToDictionary(p => p.Key, p => (IReadOnlyList<RuleEvaluator>)p.Value));
        _snapshot = new Snapshot(set, compiled, time.GetUtcNow());
        return set;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Evaluator {EvaluatorId} has a rule Pulse cannot run; skipping it")]
    private static partial void LogUnusable(ILogger logger, Guid evaluatorId);

    private sealed record Compiled(RuleEvaluator Evaluator, DateTimeOffset UpdatedAt);

    private sealed record Snapshot(EvaluatorSet Set, IReadOnlyDictionary<Guid, Compiled> Compiled, DateTimeOffset LoadedAt);
}

/// <summary>The enabled rule evaluators of every project, at one moment.</summary>
public sealed class EvaluatorSet(IReadOnlyDictionary<Guid, IReadOnlyList<RuleEvaluator>> byProject)
{
    public static EvaluatorSet Empty { get; } = new(new Dictionary<Guid, IReadOnlyList<RuleEvaluator>>());

    public bool IsEmpty => byProject.Count == 0;

    /// <summary>A project's evaluators, in the order they were added; empty when it has none.</summary>
    public IReadOnlyList<RuleEvaluator> For(Guid projectId) =>
        byProject.TryGetValue(projectId, out var evaluators) ? evaluators : [];
}
