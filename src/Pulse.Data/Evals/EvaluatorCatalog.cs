using Microsoft.Extensions.Logging;
using Npgsql;
using Pulse.Core.Evals;

namespace Pulse.Data.Evals;

/// <summary>
/// Every project's enabled evaluators, ready to run, reloaded every
/// <see cref="RefreshInterval"/> (docs/decisions/0044). An evaluator whose row has
/// not changed keeps its compiled check, so a reload compiles only what changed.
/// A judge comes with how many more calls it may queue today: its daily limit,
/// less the calls it graded today and the calls already waiting for it.
/// </summary>
public sealed partial class EvaluatorCatalog(NpgsqlDataSource dataSource, TimeProvider time, ILogger<EvaluatorCatalog> logger)
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    private volatile Snapshot _snapshot = new(EvaluatorSet.Empty, new Dictionary<Guid, Compiled>(), DateTimeOffset.MinValue);

    public async ValueTask<EvaluatorSet> GetAsync(CancellationToken cancellationToken)
    {
        var snapshot = _snapshot;
        var now = time.GetUtcNow();
        if (now - snapshot.LoadedAt < RefreshInterval)
        {
            return snapshot.Set;
        }

        var compiled = new Dictionary<Guid, Compiled>();
        var rules = new Dictionary<Guid, List<RuleEvaluator>>();
        var judges = new Dictionary<Guid, List<JudgeEvaluator>>();
        var allowances = new Dictionary<Guid, JudgeAllowance>();
        await using (var command = dataSource.CreateCommand(
            """
            SELECT e.id, e.project_id, e.kind, e.rule, e.value, e.span_name, e.model, e.updated_at,
                   e.sample_percent, e.daily_limit, coalesce(u.calls, 0), coalesce(q.queued, 0)
            FROM evaluators e
            LEFT JOIN evaluator_usage u ON u.evaluator_id = e.id AND u.day = @today
            LEFT JOIN (SELECT evaluator_id, count(*)::int AS queued FROM eval_queue GROUP BY evaluator_id) q ON q.evaluator_id = e.id
            WHERE e.enabled
            ORDER BY e.project_id, e.created_at, e.id
            """))
        {
            command.Parameters.Add(new NpgsqlParameter<DateOnly>("today", DateOnly.FromDateTime(now.UtcDateTime)));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                var projectId = reader.GetGuid(1);
                var spanName = reader.IsDBNull(5) ? null : reader.GetString(5);
                var model = reader.IsDBNull(6) ? null : reader.GetString(6);
                switch (reader.GetString(2))
                {
                    case "rule":
                        var updatedAt = reader.GetFieldValue<DateTimeOffset>(7);
                        if (!snapshot.Compiled.TryGetValue(id, out var known) || known.UpdatedAt != updatedAt)
                        {
                            var rule = reader.IsDBNull(3) ? null : reader.GetString(3);
                            var value = reader.IsDBNull(4) ? null : reader.GetString(4);
                            if (!EvalRules.TryParse(rule, out var parsed) || EvalRules.Problem(parsed, value) is not null)
                            {
                                // Saved rules are validated; one that no longer is (a newer limit) is left out, not fatal.
                                LogUnusable(logger, id);
                                continue;
                            }

                            known = new Compiled(new RuleEvaluator(id, spanName, model, EvalCheck.Create(parsed, value)), updatedAt);
                        }

                        compiled[id] = known;
                        Add(rules, projectId, known.Evaluator);
                        break;
                    case JudgeRules.Kind when !reader.IsDBNull(8) && !reader.IsDBNull(9):
                        Add(judges, projectId, new JudgeEvaluator(id, spanName, model, reader.GetInt32(8)));
                        allowances[id] = new JudgeAllowance(reader.GetInt32(9) - reader.GetInt32(10) - reader.GetInt32(11));
                        break;
                }
            }
        }

        var set = new EvaluatorSet(
            rules.ToDictionary(p => p.Key, p => (IReadOnlyList<RuleEvaluator>)p.Value),
            judges.ToDictionary(p => p.Key, p => (IReadOnlyList<JudgeEvaluator>)p.Value),
            allowances);
        _snapshot = new Snapshot(set, compiled, now);
        return set;
    }

    private static void Add<T>(Dictionary<Guid, List<T>> byProject, Guid projectId, T evaluator)
    {
        if (!byProject.TryGetValue(projectId, out var list))
        {
            byProject[projectId] = list = [];
        }

        list.Add(evaluator);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Evaluator {EvaluatorId} has a rule Pulse cannot run; skipping it")]
    private static partial void LogUnusable(ILogger logger, Guid evaluatorId);

    private sealed record Compiled(RuleEvaluator Evaluator, DateTimeOffset UpdatedAt);

    private sealed record Snapshot(EvaluatorSet Set, IReadOnlyDictionary<Guid, Compiled> Compiled, DateTimeOffset LoadedAt);
}

/// <summary>The enabled evaluators of every project, at one moment.</summary>
public sealed class EvaluatorSet(
    IReadOnlyDictionary<Guid, IReadOnlyList<RuleEvaluator>> rules,
    IReadOnlyDictionary<Guid, IReadOnlyList<JudgeEvaluator>> judges,
    IReadOnlyDictionary<Guid, JudgeAllowance> allowances)
{
    public static EvaluatorSet Empty { get; } = new(
        new Dictionary<Guid, IReadOnlyList<RuleEvaluator>>(),
        new Dictionary<Guid, IReadOnlyList<JudgeEvaluator>>(),
        new Dictionary<Guid, JudgeAllowance>());

    public bool IsEmpty => rules.Count == 0 && judges.Count == 0;

    /// <summary>A project's rule evaluators, in the order they were added; empty when it has none.</summary>
    public IReadOnlyList<RuleEvaluator> For(Guid projectId) =>
        rules.TryGetValue(projectId, out var evaluators) ? evaluators : [];

    /// <summary>A project's judges, in the order they were added; empty when it has none.</summary>
    public IReadOnlyList<JudgeEvaluator> JudgesFor(Guid projectId) =>
        judges.TryGetValue(projectId, out var evaluators) ? evaluators : [];

    /// <summary>
    /// Takes one of the calls a judge may still queue today. Once none are left, more
    /// calls would only be dropped by the worker, so they are not queued.
    /// </summary>
    public bool TryQueue(Guid judgeId) => allowances.TryGetValue(judgeId, out var allowance) && allowance.TryTake();
}

/// <summary>How many more calls a judge may queue until the catalog is next reloaded.</summary>
public sealed class JudgeAllowance(int left)
{
    private int _left = left;

    public int Left => Volatile.Read(ref _left);

    public bool TryTake()
    {
        while (true)
        {
            var left = Volatile.Read(ref _left);
            if (left <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _left, left - 1, left) == left)
            {
                return true;
            }
        }
    }
}
