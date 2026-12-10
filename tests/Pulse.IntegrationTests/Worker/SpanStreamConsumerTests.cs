extern alias worker;

using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Pulse.Core.Ingest;
using Pulse.Core.Live;
using Pulse.Data.Ingest;
using Pulse.Data.Live;
using Pulse.Data.Redis;
using Pulse.IntegrationTests.Infrastructure;
using StackExchange.Redis;
using SpanStreamConsumer = worker::Pulse.Worker.SpanStreamConsumer;
using WorkerMetrics = worker::Pulse.Worker.WorkerMetrics;
using WorkerOptions = worker::Pulse.Worker.WorkerOptions;

namespace Pulse.IntegrationTests.Worker;

public sealed class SpanStreamConsumerTests(InfrastructureFixture infrastructure) : IAsyncLifetime
{
    private const string Group = "pulse-workers";
    private static readonly TimeSpan ClaimIdle = TimeSpan.FromMilliseconds(200);
    private static readonly Guid TraceA = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid TraceB = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");

    private DataTestHost _host = null!;
    private Guid _project;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDatabase Redis => _host.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();

    private RedisKeys Keys => _host.Services.GetRequiredService<RedisKeys>();

    private ISpanBatchWriter RealWriter => _host.Services.GetRequiredService<ISpanBatchWriter>();

    public async ValueTask InitializeAsync()
    {
        _host = await DataTestHost.CreateAsync(infrastructure, Ct);
        _project = await _host.CreateProjectAsync(cancellationToken: Ct);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task NewEntries_AreStored_ThenAcknowledgedAndRemoved()
    {
        var consumer = await ConsumerAsync(RealWriter);
        await AppendAsync(Envelope(TraceA));
        await AppendAsync(Envelope(TraceB));

        (await consumer.ProcessNextAsync(Ct)).ShouldBe(2);

        (await SpanCountAsync()).ShouldBe(2);
        (await Redis.StreamLengthAsync(Keys.SpanStream)).ShouldBe(0);
        (await Redis.StreamPendingAsync(Keys.SpanStream, Group)).PendingMessageCount.ShouldBe(0);
    }

    [Fact]
    public async Task StoredSpans_AreCountedByOutcome_OnThePulseMeter()
    {
        var meters = _host.Services.GetRequiredService<IMeterFactory>();
        var counted = new List<(long Spans, object? Outcome)>();
        var batches = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Scope == meters && instrument.Meter.Name == "Pulse")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (instrument.Name == "pulse.worker.spans")
            {
                lock (counted)
                {
                    counted.Add((value, tags.ToArray().Single(tag => tag.Key == "pulse.outcome").Value));
                }
            }
        });
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) =>
        {
            if (instrument.Name == "pulse.worker.batch.duration")
            {
                Interlocked.Increment(ref batches);
            }
        });
        listener.Start();
        var consumer = await ConsumerAsync(RealWriter);
        var envelope = Envelope(TraceA);

        await AppendAsync(envelope);
        (await consumer.ProcessNextAsync(Ct)).ShouldBe(1);
        await AppendAsync(envelope);
        (await consumer.ProcessNextAsync(Ct)).ShouldBe(1);

        lock (counted)
        {
            counted.ShouldBe([(1L, "stored"), (1L, "duplicate")]);
        }

        batches.ShouldBe(2);
    }

    [Fact]
    public async Task StoredTraces_AreAnnouncedLive_ButARedeliveredEntryAnnouncesNothing()
    {
        var heard = Channel.CreateUnbounded<LiveUpdate>();
        var queue = await _host.Services.GetRequiredService<IConnectionMultiplexer>().GetSubscriber().SubscribeAsync(Keys.LiveChannel);
        queue.OnMessage(message =>
        {
            if (LiveUpdates.TryParse((byte[])message.Message!, out var update))
            {
                heard.Writer.TryWrite(update);
            }
        });
        try
        {
            var consumer = await ConsumerAsync(RealWriter);
            var envelope = Envelope(TraceA);
            await AppendAsync(envelope);
            (await consumer.ProcessNextAsync(Ct)).ShouldBe(1);

            var first = await heard.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
            first.ProjectId.ShouldBe(_project);
            first.Traces.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
                t => t.TraceId.ShouldBe(TraceIds.FormatTraceId(TraceA)),
                t => t.Spans.ShouldBe(1));

            await AppendAsync(envelope); // the same spans again: stored once, so not announced again
            (await consumer.ProcessNextAsync(Ct)).ShouldBe(1);
            await AppendAsync(Envelope(TraceB));
            (await consumer.ProcessNextAsync(Ct)).ShouldBe(1);

            var next = await heard.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
            next.Traces.ShouldHaveSingleItem().TraceId.ShouldBe(TraceIds.FormatTraceId(TraceB));
            heard.Reader.TryRead(out _).ShouldBeFalse();
        }
        finally
        {
            await queue.UnsubscribeAsync();
        }
    }

    [Fact]
    public async Task EntriesOfACrashedWorker_AreTakenOverOnceIdle()
    {
        var consumer = await ConsumerAsync(RealWriter);
        await AppendAsync(Envelope(TraceA));
        var stolen = await Redis.StreamReadGroupAsync(Keys.SpanStream, Group, "crashed-worker", StreamPosition.NewMessages, 10);
        stolen.Length.ShouldBe(1); // read, then the worker "dies" without acknowledging

        (await consumer.ProcessNextAsync(Ct)).ShouldBe(0); // not idle long enough yet
        await Task.Delay(ClaimIdle * 1.5, Ct);
        (await consumer.ProcessNextAsync(Ct)).ShouldBe(1);

        (await SpanCountAsync()).ShouldBe(1);
        (await Redis.StreamLengthAsync(Keys.SpanStream)).ShouldBe(0);
    }

    [Fact]
    public async Task ABadEntry_IsIsolated_RetriedAndDeadLettered_WhileOthersAreStored()
    {
        var writer = new FlakyWriter(RealWriter, envelopes =>
            envelopes.Any(e => e.Spans.Any(s => s.TraceId == TraceB)) ? new InvalidOperationException("bad data in trace B") : null);
        var consumer = await ConsumerAsync(writer);
        await AppendAsync(Envelope(TraceA));
        await AppendAsync(Envelope(TraceB));

        (await consumer.ProcessNextAsync(Ct)).ShouldBe(2); // the batch fails; A is stored alone; B fails once
        (await SpanCountAsync()).ShouldBe(1);
        (await DeadLettersAsync()).ShouldBeEmpty();

        for (var attempt = 2; attempt <= 3; attempt++)
        {
            await Task.Delay(ClaimIdle * 1.5, Ct);
            (await consumer.ProcessNextAsync(Ct)).ShouldBe(1);
        }

        var dead = (await DeadLettersAsync()).ShouldHaveSingleItem();
        dead.Project.ShouldBe(_project);
        dead.Error.ShouldContain("bad data in trace B");
        (dead.Failures, dead.Spans, dead.Traces).ShouldBe((3, 1, 1));
        dead.Names.ShouldBe(["chat"]);
        dead.ReceivedAt.ShouldBe(_host.Time.GetUtcNow());
        dead.ExpiresAt.ShouldBe(_host.Time.GetUtcNow().AddDays(7)); // retention 30 days, kept at most 7
        (await Redis.StreamLengthAsync(Keys.DeadLetterStream)).ShouldBe(0); // nothing goes to Redis any more
        (await Redis.StreamLengthAsync(Keys.SpanStream)).ShouldBe(0);
        (await Redis.HashLengthAsync(Keys.FailureCounts)).ShouldBe(0);
        (await SpanCountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task TransientFailures_AreRetriedButNeverDeadLettered()
    {
        var outages = 5;
        var writer = new FlakyWriter(RealWriter, _ => outages-- > 0 ? new TimeoutException("database unreachable") : null);
        var consumer = await ConsumerAsync(writer);
        await AppendAsync(Envelope(TraceA));

        await Should.ThrowAsync<TimeoutException>(() => consumer.ProcessNextAsync(Ct));
        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(ClaimIdle * 1.5, Ct);
            await Should.ThrowAsync<TimeoutException>(() => consumer.ProcessNextAsync(Ct));
        }

        await Task.Delay(ClaimIdle * 1.5, Ct);
        (await consumer.ProcessNextAsync(Ct)).ShouldBe(1);

        (await SpanCountAsync()).ShouldBe(1);
        (await DeadLettersAsync()).ShouldBeEmpty();
        (await Redis.HashLengthAsync(Keys.FailureCounts)).ShouldBe(0);
    }

    [Fact]
    public async Task UnreadableEntries_AreDeadLetteredImmediately_UnderTheProjectTheApiRecorded()
    {
        var consumer = await ConsumerAsync(RealWriter);
        await Redis.StreamAddAsync(Keys.SpanStream, [new("v", "1"), new("project", _project.ToString("N")), new("body", "not json")]);
        await Redis.StreamAddAsync(Keys.SpanStream, [new("v", "99"), new("body", "{}")]); // no project: nobody to show it to

        (await consumer.ProcessNextAsync(Ct)).ShouldBe(2);

        var dead = (await DeadLettersAsync()).ShouldHaveSingleItem();
        dead.Project.ShouldBe(_project);
        dead.Error.ShouldStartWith("Unreadable envelope");
        (dead.Failures, dead.Spans, dead.Traces).ShouldBe((0, 0, 0));
        dead.ReceivedAt.ShouldBeNull();
        (await Redis.StreamLengthAsync(Keys.SpanStream)).ShouldBe(0);
    }

    [Fact]
    public async Task DeadLettersAnOlderVersionLeftInRedis_AreMovedToTheirProject()
    {
        var consumer = await ConsumerAsync(RealWriter);
        var body = JsonSerializer.SerializeToUtf8Bytes(Envelope(TraceA), IngestJson.Envelope);
        await Redis.StreamAddAsync(Keys.DeadLetterStream,
            [new("id", "1765000000000-0"), new("error", "PostgresException: 22P02"), new("failures", 3), new("body", body)]);
        await Redis.StreamAddAsync(Keys.DeadLetterStream,
            [new("id", "1765000000001-0"), new("error", "Unreadable envelope"), new("failures", 0), new("body", "not json")]);

        (await consumer.MoveOldDeadLettersAsync(Ct)).ShouldBe(2);

        var dead = (await DeadLettersAsync()).ShouldHaveSingleItem(); // the unreadable one names no project
        (dead.EntryId, dead.Project, dead.Error, dead.Failures, dead.Spans).ShouldBe(("1765000000000-0", _project, "PostgresException: 22P02", 3, 1));
        (await Redis.StreamLengthAsync(Keys.DeadLetterStream)).ShouldBe(0);
        (await consumer.MoveOldDeadLettersAsync(Ct)).ShouldBe(0);
    }

    private async Task<SpanStreamConsumer> ConsumerAsync(ISpanBatchWriter writer)
    {
        var consumer = new SpanStreamConsumer(
            _host.Services.GetRequiredService<IConnectionMultiplexer>(),
            Keys,
            writer,
            _host.Services.GetRequiredService<DeadLetterStore>(),
            _host.Services.GetRequiredService<LivePublisher>(),
            new WorkerMetrics(_host.Services.GetRequiredService<IMeterFactory>()),
            TimeProvider.System,
            Options.Create(new WorkerOptions { ClaimIdleMilliseconds = (int)ClaimIdle.TotalMilliseconds, MaxFailures = 3 }),
            NullLogger<SpanStreamConsumer>.Instance);
        await consumer.EnsureGroupAsync();
        return consumer;
    }

    private async Task AppendAsync(IngestEnvelope envelope)
    {
        var producer = _host.Services.GetRequiredService<SpanStreamProducer>();
        (await producer.TryAppendAsync(_project, JsonSerializer.SerializeToUtf8Bytes(envelope, IngestJson.Envelope), 1_000)).ShouldNotBeNull();
    }

    private IngestEnvelope Envelope(Guid traceId)
    {
        var now = _host.Time.GetUtcNow();
        var span = new IngestSpan(
            traceId, 1, null, SpanKind.Llm, "chat", now.AddSeconds(-2), now.AddSeconds(-1), SpanStatus.Ok, null,
            "openai", "gpt-4.1", 10, 5, null, null, null, null);
        return new IngestEnvelope(IngestEnvelope.CurrentVersion, _project, 30, Guid.CreateVersion7(), now, [span]);
    }

    private async Task<long> SpanCountAsync()
    {
        await using var command = _host.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand("SELECT count(*) FROM spans");
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task<List<DeadRow>> DeadLettersAsync()
    {
        await using var command = _host.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
            "SELECT entry_id, project_id, error, failures, spans, traces, span_names, received_at, expires_at FROM dead_letters ORDER BY id");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<DeadRow>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(new DeadRow(
                reader.GetString(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetFieldValue<string[]>(6),
                reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
                reader.GetFieldValue<DateTimeOffset>(8)));
        }

        return rows;
    }

    private sealed record DeadRow(
        string EntryId, Guid Project, string Error, int Failures, int Spans, int Traces, string[] Names, DateTimeOffset? ReceivedAt, DateTimeOffset ExpiresAt);

    /// <summary>Delegates to the real writer unless the predicate returns an exception to throw.</summary>
    private sealed class FlakyWriter(ISpanBatchWriter inner, Func<IReadOnlyList<IngestEnvelope>, Exception?> failure) : ISpanBatchWriter
    {
        public Task<SpanWriteResult> WriteAsync(IReadOnlyList<IngestEnvelope> envelopes, CancellationToken cancellationToken) =>
            failure(envelopes) is { } exception ? throw exception : inner.WriteAsync(envelopes, cancellationToken);
    }
}
