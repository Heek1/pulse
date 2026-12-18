using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Pulse.Core.Evals;
using Pulse.Core.Ingest;
using Pulse.Core.Replay;
using Pulse.Data.Evals;
using Pulse.Data.Ingest;
using Pulse.Data.Replay;
using Pulse.IntegrationTests.Infrastructure;

namespace Pulse.IntegrationTests.Data;

/// <summary>
/// The worker grades the calls queued for judges (docs/decisions/0044): one call
/// per queued span, with the project's own key, within the judge's daily limit.
/// </summary>
public sealed class JudgeGraderTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private const string Criterion = "Answers politely.";
    private const string JudgeModel = "claude-haiku-5-5";
    private const string ApiKey = "sk-ant-test-key";
    private const string Input = """[{"role":"system","content":"You are a support agent."},{"role":"user","content":"Where is my parcel?"}]""";

    private DataTestHost _host = null!;
    private FakeJudge _judge = null!;
    private Guid _project;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NpgsqlDataSource DataSource => _host.Services.GetRequiredService<NpgsqlDataSource>();

    private SpanBatchWriter Writer => _host.Services.GetRequiredService<SpanBatchWriter>();

    private DateTimeOffset Now => _host.Time.GetUtcNow();

    private DateOnly Today => DateOnly.FromDateTime(Now.UtcDateTime);

    public async ValueTask InitializeAsync()
    {
        _host = await DataTestHost.CreateAsync(infrastructure, Ct, static services => services.AddPulseReplay());
        _judge = new FakeJudge();
        _project = await _host.CreateProjectAsync(cancellationToken: Ct);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task AQueuedCall_IsGradedOnce_WithTheProjectsKey_AndItsVerdictStored()
    {
        await SaveKeyAsync();
        var judge = await AddJudgeAsync();
        var trace = await WriteCallAsync("\"Find it yourself.\"");
        _judge.Answers.Enqueue(Answer("""{"verdict": "fail", "reason": "It is rude."}""", 1_000, 100));

        (await Grader().RunAsync(Ct)).ShouldBe(1);
        (await Grader().RunAsync(Ct)).ShouldBe(0);

        var sent = _judge.Calls.ShouldHaveSingleItem();
        sent.ApiKey.ShouldBe(ApiKey);
        sent.Model.ShouldBe(JudgeModel);
        sent.MaxTokens.ShouldBe(JudgeRules.MaxAnswerTokens);
        var conversation = ReplayPrompts.Read(JsonDocument.Parse(Input).RootElement).Prompt;
        sent.Prompt.ShouldBe(JudgePrompts.Build(Criterion, conversation, "Find it yourself."), new PromptComparer());

        var result = (await ResultsAsync()).ShouldHaveSingleItem();
        result.ShouldBe(new Result(judge, trace, 1, "answer", "gpt-5", false, "It is rude.", "answer_ticket", "3"));
        (await QueuedAsync()).ShouldBe(0);
        (await UsageAsync(judge)).ShouldBe(new Usage(1, 1_000, 100, 0.00015m, 0));
    }

    [Fact]
    public async Task ARateLimit_GivesTheSlotBack_AndIsTriedAgainOnTheSchedule_ThenGivenUp()
    {
        await SaveKeyAsync();
        var judge = await AddJudgeAsync();
        await WriteCallAsync("\"Hi.\"");
        for (var i = 0; i < JudgeGrader.MaxAttempts; i++)
        {
            _judge.Answers.Enqueue(Failed(ReplayFailure.RateLimited));
        }

        var grader = Grader();
        (await grader.RunAsync(Ct)).ShouldBe(1);
        (await QueueAsync()).ShouldBe(new Queued(1, Now + TimeSpan.FromSeconds(30)));
        (await UsageAsync(judge)).Calls.ShouldBe(0);

        // Not due yet: nothing is called.
        _host.Time.Advance(TimeSpan.FromSeconds(29));
        (await grader.RunAsync(Ct)).ShouldBe(0);

        foreach (var delay in JudgeGrader.RetryDelays)
        {
            _host.Time.Advance(delay);
            (await grader.RunAsync(Ct)).ShouldBe(1);
        }

        _judge.Calls.Count.ShouldBe(JudgeGrader.MaxAttempts);
        (await QueuedAsync()).ShouldBe(0);
        (await ResultsAsync()).ShouldBeEmpty();
        (await UsageAsync(judge)).Calls.ShouldBe(0);
        (await LastErrorAsync(judge)).ShouldBe(("rate_limited", Now));
    }

    [Fact]
    public async Task ARejectedKey_IsShownOnTheEvaluator_UntilAVerdictClearsIt()
    {
        await SaveKeyAsync();
        var judge = await AddJudgeAsync();
        await WriteCallAsync("\"Hi.\"");
        _judge.Answers.Enqueue(Failed(ReplayFailure.KeyRejected));

        await Grader().RunAsync(Ct);

        _judge.Calls.Count.ShouldBe(1); // not retried
        (await QueuedAsync()).ShouldBe(0);
        (await LastErrorAsync(judge)).ShouldBe(("key_rejected", Now));
        (await UsageAsync(judge)).Calls.ShouldBe(0);

        _host.Time.Advance(EvaluatorCatalog.RefreshInterval);
        await WriteCallAsync("\"Hello, it ships tomorrow.\"");
        _judge.Answers.Enqueue(Answer("""{"verdict": "pass", "reason": "Polite."}""", 10, 5));
        await Grader().RunAsync(Ct);

        (await LastErrorAsync(judge)).ShouldBe(((string?)null, (DateTimeOffset?)null));
        (await ResultsAsync()).ShouldHaveSingleItem().Passed.ShouldBeTrue();
    }

    [Fact]
    public async Task WithoutAKey_NothingIsCalled_AndTheEvaluatorSaysSo()
    {
        var judge = await AddJudgeAsync();
        await WriteCallAsync("\"Hi.\"");

        await Grader().RunAsync(Ct);

        _judge.Calls.ShouldBeEmpty();
        (await QueuedAsync()).ShouldBe(0);
        (await LastErrorAsync(judge)).ShouldBe((JudgeGrader.KeyMissing, Now));
    }

    [Fact]
    public async Task AnAnswerThatIsNotAVerdict_StoresNoResult_ButCountsWhatItCost()
    {
        await SaveKeyAsync();
        var judge = await AddJudgeAsync();
        await WriteCallAsync("\"Hi.\"");
        _judge.Answers.Enqueue(Answer("It seems polite enough to me.", 1_000, 100));

        await Grader().RunAsync(Ct);

        (await ResultsAsync()).ShouldBeEmpty();
        (await QueuedAsync()).ShouldBe(0);
        (await LastErrorAsync(judge)).ShouldBe((JudgeGrader.NoVerdict, Now));
        (await UsageAsync(judge)).ShouldBe(new Usage(1, 1_000, 100, 0.00015m, 0));
    }

    [Fact]
    public async Task AnUnpricedJudgeModel_IsCountedAsUnpriced()
    {
        await SaveKeyAsync();
        var judge = await AddJudgeAsync();
        await WriteCallAsync("\"Hi.\"");
        _judge.Answers.Enqueue(Answer("""{"verdict": "pass", "reason": "Polite."}""", 10, 5) with { Model = "claude-unknown" });

        await Grader().RunAsync(Ct);

        (await UsageAsync(judge)).ShouldBe(new Usage(1, 10, 5, 0m, 1));
    }

    [Fact]
    public async Task ASpentDailyLimit_StopsGrading()
    {
        await SaveKeyAsync();
        var judge = await AddJudgeAsync(dailyLimit: 2);
        await WriteCallAsync("\"Hi.\"");
        await ExecuteAsync(
            $"""
            INSERT INTO evaluator_usage (evaluator_id, day, calls, input_tokens, output_tokens, cost_usd, unpriced)
            VALUES ('{judge}', '{Today:yyyy-MM-dd}', 2, 0, 0, 0, 0)
            """);

        await Grader().RunAsync(Ct);

        _judge.Calls.ShouldBeEmpty();
        (await QueuedAsync()).ShouldBe(0);
        (await UsageAsync(judge)).Calls.ShouldBe(2);
    }

    [Fact]
    public async Task ATurnedOffJudge_DropsWhatItQueued()
    {
        await SaveKeyAsync();
        var judge = await AddJudgeAsync();
        await WriteCallAsync("\"Hi.\"");
        await ExecuteAsync($"UPDATE evaluators SET enabled = false WHERE id = '{judge}'");

        (await Grader().RunAsync(Ct)).ShouldBe(1);

        _judge.Calls.ShouldBeEmpty();
        (await QueuedAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task ACallClaimedTooOften_IsDroppedWithoutACall()
    {
        await SaveKeyAsync();
        await AddJudgeAsync();
        await WriteCallAsync("\"Hi.\"");
        await ExecuteAsync($"UPDATE eval_queue SET attempts = {JudgeGrader.MaxAttempts}");

        await Grader().RunAsync(Ct);

        _judge.Calls.ShouldBeEmpty();
        (await QueuedAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task AFailedGrading_WaitsOutItsLease_ThenAnotherWorkerTakesIt()
    {
        await SaveKeyAsync();
        await AddJudgeAsync();
        await WriteCallAsync("\"Hi.\"");
        _judge.Throw = true;

        var grader = Grader();
        (await grader.RunAsync(Ct)).ShouldBe(1);
        (await QueueAsync()).ShouldBe(new Queued(1, Now + grader.Lease));

        _judge.Throw = false;
        _judge.Answers.Enqueue(Answer("""{"verdict": "pass", "reason": "Polite."}""", 10, 5));
        _host.Time.Advance(grader.Lease);
        (await Grader().RunAsync(Ct)).ShouldBe(1);
        (await ResultsAsync()).ShouldHaveSingleItem();
    }

    private JudgeGrader Grader() => new(
        DataSource,
        [_judge],
        _host.Services.GetRequiredService<ProviderKeyVault>(),
        _host.Services.GetRequiredService<PriceCatalog>(),
        Options.Create(new ReplayOptions()),
        _host.Time,
        NullLogger<JudgeGrader>.Instance);

    private static ReplayCall Answer(string output, long inputTokens, long outputTokens) =>
        new(ReplayFailure.None, output, inputTokens, outputTokens, JudgeModel, "end_turn", 120);

    private static ReplayCall Failed(ReplayFailure failure) => new(failure, null, null, null, null, null, 50);

    private async Task SaveKeyAsync()
    {
        var vault = _host.Services.GetRequiredService<ProviderKeyVault>();
        await using var command = DataSource.CreateCommand(
            """
            INSERT INTO provider_keys (project_id, provider, key_protected, hint, created_at, updated_at)
            VALUES (@project, 'anthropic', @key, '-key', @now, @now)
            """);
        command.Parameters.AddWithValue("project", _project);
        command.Parameters.AddWithValue("key", vault.Protect(_project, "anthropic", ApiKey));
        command.Parameters.AddWithValue("now", Now);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<Guid> AddJudgeAsync(int dailyLimit = 200)
    {
        var id = Guid.CreateVersion7();
        await using var command = DataSource.CreateCommand(
            """
            INSERT INTO evaluators (id, project_id, name, kind, criterion, judge_provider, judge_model, sample_percent, daily_limit,
                                    enabled, created_at, updated_at)
            VALUES (@id, @project, 'Polite', 'judge', @criterion, 'anthropic', @model, 100, @limit, true, @now, @now)
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("project", _project);
        command.Parameters.AddWithValue("criterion", Criterion);
        command.Parameters.AddWithValue("model", JudgeModel);
        command.Parameters.AddWithValue("limit", dailyLimit);
        command.Parameters.AddWithValue("now", Now);
        await command.ExecuteNonQueryAsync(Ct);
        return id;
    }

    /// <summary>Stores one model call made with a prompt; the writer queues it for the judge.</summary>
    private async Task<Guid> WriteCallAsync(string output)
    {
        var trace = Guid.CreateVersion7();
        var start = Now.AddSeconds(-5);
        var span = new IngestSpan(
            trace, 1, null, SpanKind.Llm, "answer", start, start.AddSeconds(1), SpanStatus.Ok, null, "openai", "gpt-5", 10, 5,
            JsonDocument.Parse(Input).RootElement.Clone(), JsonDocument.Parse(output).RootElement.Clone(),
            JsonDocument.Parse("""{"gen_ai.prompt.name": "answer_ticket", "gen_ai.prompt.version": "3"}""").RootElement.Clone(), null);
        await Writer.WriteAsync([new IngestEnvelope(IngestEnvelope.CurrentVersion, _project, 30, Guid.CreateVersion7(), Now, [span])], Ct);
        return trace;
    }

    private async Task<List<Result>> ResultsAsync()
    {
        await using var command = DataSource.CreateCommand(
            """
            SELECT evaluator_id, trace_id, span_id, span_name, model, passed, reason, prompt_name, prompt_version
            FROM eval_results WHERE project_id = @p ORDER BY evaluated_at
            """);
        command.Parameters.AddWithValue("p", _project);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var results = new List<Result>();
        while (await reader.ReadAsync(Ct))
        {
            results.Add(new Result(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4), reader.GetBoolean(5), reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8)));
        }

        return results;
    }

    private async Task<long> QueuedAsync() =>
        await ScalarAsync<long>($"SELECT count(*) FROM eval_queue WHERE project_id = '{_project}'");

    private async Task<Queued> QueueAsync()
    {
        await using var command = DataSource.CreateCommand("SELECT attempts, next_attempt_at FROM eval_queue WHERE project_id = @p");
        command.Parameters.AddWithValue("p", _project);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).ShouldBeTrue();
        return new Queued(reader.GetInt32(0), reader.GetFieldValue<DateTimeOffset>(1));
    }

    private async Task<Usage> UsageAsync(Guid judge)
    {
        await using var command = DataSource.CreateCommand(
            "SELECT calls, input_tokens, output_tokens, cost_usd, unpriced FROM evaluator_usage WHERE evaluator_id = @e AND day = @d");
        command.Parameters.AddWithValue("e", judge);
        command.Parameters.AddWithValue("d", Today);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        return await reader.ReadAsync(Ct)
            ? new Usage(reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetDecimal(3), reader.GetInt32(4))
            : new Usage(0, 0, 0, 0m, 0);
    }

    private async Task<(string? Error, DateTimeOffset? At)> LastErrorAsync(Guid judge)
    {
        await using var command = DataSource.CreateCommand("SELECT last_error, last_error_at FROM evaluators WHERE id = @e");
        command.Parameters.AddWithValue("e", judge);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).ShouldBeTrue();
        return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1));
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = DataSource.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    private sealed record Result(
        Guid EvaluatorId, Guid TraceId, long SpanId, string SpanName, string Model, bool Passed, string Reason, string? PromptName, string? PromptVersion);

    private sealed record Queued(int Attempts, DateTimeOffset NextAttemptAt);

    private sealed record Usage(int Calls, long InputTokens, long OutputTokens, decimal CostUsd, int Unpriced);

    private sealed record SentCall(string ApiKey, string Model, ReplayPrompt Prompt, int MaxTokens);

    /// <summary>Answers from a queue, and keeps what it was sent; never calls a provider.</summary>
    private sealed class FakeJudge : IReplayClient
    {
        public string Provider => ReplayProviders.Anthropic;

        public Queue<ReplayCall> Answers { get; } = new();

        public List<SentCall> Calls { get; } = [];

        public bool Throw { get; set; }

        public Task<ReplayCall> CallAsync(string apiKey, string model, ReplayPrompt prompt, int maxTokens, CancellationToken cancellationToken)
        {
            lock (Calls)
            {
                Calls.Add(new SentCall(apiKey, model, prompt, maxTokens));
            }

            return Throw ? throw new InvalidOperationException("The judge broke.") : Task.FromResult(Answers.Dequeue());
        }
    }

    /// <summary>Compares prompts by their text: records compare their message lists by reference.</summary>
    private sealed class PromptComparer : IEqualityComparer<ReplayPrompt>
    {
        public bool Equals(ReplayPrompt? x, ReplayPrompt? y) =>
            x?.System == y?.System && (x?.Messages ?? []).SequenceEqual(y?.Messages ?? []);

        public int GetHashCode(ReplayPrompt obj) => obj.System?.GetHashCode(StringComparison.Ordinal) ?? 0;
    }
}
