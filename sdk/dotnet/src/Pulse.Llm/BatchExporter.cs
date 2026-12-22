using System.Buffers;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Pulse.Llm;

/// <summary>Where and how the exporter sends.</summary>
internal sealed record ExporterOptions(
    Uri Url,
    Uri FeedbackUrl,
    string ApiKey,
    TimeSpan FlushInterval,
    int MaxBatchSpans,
    int MaxQueueSpans,
    int MaxRetries,
    TimeSpan RequestTimeout,
    TimeSpan ShutdownTimeout);

/// <summary>
/// Queues finished spans and sends them every <see cref="ExporterOptions.FlushInterval"/> or
/// <see cref="ExporterOptions.MaxBatchSpans"/> spans, whichever comes first. It never
/// blocks the application and never throws into it.
/// </summary>
/// <remarks>
/// Bodies are gzip-compressed JSON in the ingest contract's shape. 408, 425, 429 and
/// 5xx answers and network errors are retried with jittered exponential backoff,
/// honouring <c>Retry-After</c>; other client errors (a bad key, an invalid batch) are
/// logged and dropped, because retrying cannot fix them. When the queue is full the
/// oldest spans are dropped and counted, so memory stays bounded even when Pulse is
/// unreachable for a long time. User feedback has a queue of its own and goes out
/// between batches, one request each, with the same retries.
/// </remarks>
internal sealed class BatchExporter : ISpanSink, IDisposable
{
    private const int MaxQueuedFeedback = 1_000;
    private static readonly int[] Retryable = [408, 425, 429, 500, 502, 503, 504];
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(60);
    internal static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly ExporterOptions _options;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly Func<double> _random;
    private readonly Lock _sync = new();
    private readonly Queue<WireSpan> _queue = new();
    private readonly Queue<WireFeedback> _feedback = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopping;
    private ITimer? _timer;
    private Task _draining = Task.CompletedTask;
    private bool _shutdown;
    private bool _stopped;
    private long _dropped;
    private long _sent;
    private long _droppedFeedback;

    public BatchExporter(ExporterOptions options, HttpMessageHandler? handler = null, TimeProvider? time = null, Func<double>? random = null)
    {
        _options = options;
        _http = handler is null
            ? new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = Timeout.InfiniteTimeSpan; // each request has its own timeout
        _time = time ?? TimeProvider.System;
        _random = random ?? Random.Shared.NextDouble;
        _stopping = _stop.Token;
    }

    /// <summary>Spans dropped: queue overflow, rejected batches, retries exhausted.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Spans Pulse accepted.</summary>
    public long Sent => Interlocked.Read(ref _sent);

    /// <summary>Users' feedback dropped, for the same reasons as spans.</summary>
    public long DroppedFeedback => Interlocked.Read(ref _droppedFeedback);

    /// <summary>Spans and feedback waiting to be sent.</summary>
    public int Queued
    {
        get
        {
            lock (_sync)
            {
                return _queue.Count + _feedback.Count;
            }
        }
    }

    /// <summary>Adds a finished span; returns at once.</summary>
    public void Enqueue(WireSpan span)
    {
        bool full;
        lock (_sync)
        {
            if (_stopped)
            {
                return;
            }

            if (_queue.Count >= _options.MaxQueueSpans)
            {
                _queue.Dequeue();
                Interlocked.Increment(ref _dropped);
            }

            _queue.Enqueue(span);
            StartTimer();
            full = _queue.Count >= _options.MaxBatchSpans;
        }

        if (full)
        {
            DrainAsync();
        }
    }

    /// <summary>Adds one trace's feedback; returns at once.</summary>
    public void EnqueueFeedback(WireFeedback feedback)
    {
        lock (_sync)
        {
            if (_stopped)
            {
                return;
            }

            if (_feedback.Count >= MaxQueuedFeedback)
            {
                _feedback.Dequeue();
                Interlocked.Increment(ref _droppedFeedback);
            }

            _feedback.Enqueue(feedback);
            StartTimer();
        }
    }

    /// <summary>Sends everything queued so far. Returns <see langword="false"/> if <paramref name="timeout"/> expired first.</summary>
    public async Task<bool> FlushAsync(TimeSpan? timeout = null)
    {
        lock (_sync)
        {
            if (_queue.Count == 0 && _feedback.Count == 0 && _draining.IsCompleted)
            {
                return true;
            }
        }

        var done = DrainAllAsync();
        using var cancel = new CancellationTokenSource();
        var expired = Task.Delay(timeout ?? _options.ShutdownTimeout, _time, cancel.Token);
        var first = await Task.WhenAny(done, expired).ConfigureAwait(false);
        await cancel.CancelAsync().ConfigureAwait(false);
        return first == done;
    }

    /// <summary>Flushes, then stops sending. Spans still queued after <paramref name="timeout"/> are dropped. Safe to call more than once.</summary>
    public async Task ShutdownAsync(TimeSpan? timeout = null)
    {
        lock (_sync)
        {
            if (_shutdown)
            {
                return;
            }

            _shutdown = true;
        }

        await FlushAsync(timeout).ConfigureAwait(false);
        Dispose();
    }

    /// <summary>Stops at once: cancels the request in flight and drops what is queued.</summary>
    public void Dispose()
    {
        int left;
        int feedbackLeft;
        lock (_sync)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            _timer?.Dispose();
            _timer = null;
            left = _queue.Count;
            _queue.Clear();
            feedbackLeft = _feedback.Count;
            _feedback.Clear();
        }

        _stop.Cancel();
        if (left > 0)
        {
            Interlocked.Add(ref _dropped, left);
            Log.Warn($"dropped {left} spans that could not be sent before shutdown");
        }

        if (feedbackLeft > 0)
        {
            Interlocked.Add(ref _droppedFeedback, feedbackLeft);
            Log.Warn($"dropped feedback on {feedbackLeft} answers that could not be sent before shutdown");
        }

        _http.Dispose();
        _stop.Dispose();
    }

    /// <summary>The request body: <c>{"spans": [...]}</c> as UTF-8 JSON.</summary>
    internal static byte[] Body(IEnumerable<WireSpan> batch)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("spans");
            foreach (var span in batch)
            {
                span.WriteTo(writer);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary><c>Retry-After</c> as a delay; <see langword="null"/> when absent.</summary>
    internal static TimeSpan? RetryAfter(RetryConditionHeaderValue? value, DateTimeOffset now)
    {
        if (value?.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (value?.Date is { } date)
        {
            var wait = date - now;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

    /// <summary>Starts the timer with the first thing queued. The caller holds the lock.</summary>
    private void StartTimer()
    {
        if (_timer is null)
        {
            // The timer must not hold on to the application's context (its current span).
            using (Detach())
            {
                _timer = _time.CreateTimer(static state => ((BatchExporter)state!).DrainAsync(), this, _options.FlushInterval, _options.FlushInterval);
            }
        }
    }

    /// <summary>Sends what is queued, one request after another; concurrent calls share one run.</summary>
    private Task DrainAsync()
    {
        lock (_sync)
        {
            if (!_draining.IsCompleted)
            {
                return _draining;
            }

            // The sender runs outside the application's context, so it never carries the
            // current span or the application's own activities.
            using (Detach())
            {
                _draining = Task.Run(RunDrainAsync);
            }

            return _draining;
        }
    }

    private async Task DrainAllAsync()
    {
        do
        {
            await DrainAsync().ConfigureAwait(false);
        }
        while (Queued > 0 && !_stopping.IsCancellationRequested);
    }

    private async Task RunDrainAsync()
    {
        while (true)
        {
            List<WireSpan> batch;
            WireFeedback? feedback;
            lock (_sync)
            {
                if ((_queue.Count == 0 && _feedback.Count == 0) || _stopped)
                {
                    return;
                }

                // Batches and feedback take turns, so neither waits for the other's queue to empty.
                _feedback.TryDequeue(out feedback);

                batch = new List<WireSpan>(Math.Min(_queue.Count, _options.MaxBatchSpans));
                while (batch.Count < _options.MaxBatchSpans && _queue.TryDequeue(out var span))
                {
                    batch.Add(span);
                }
            }

            if (batch.Count > 0)
            {
                await SendSafelyAsync(batch).ConfigureAwait(false);
            }

            if (feedback is not null)
            {
                await SendSafelyAsync(feedback).ConfigureAwait(false);
            }
        }
    }

    private async Task SendSafelyAsync(List<WireSpan> batch)
    {
        try
        {
            await SendAsync(batch).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Interlocked.Add(ref _dropped, batch.Count);
            Log.Warn($"dropped {batch.Count} spans after an unexpected error", error);
        }
    }

    private async Task SendSafelyAsync(WireFeedback feedback)
    {
        try
        {
            if (!await PostAsync(_options.FeedbackUrl, feedback.Body(), "a user's feedback").ConfigureAwait(false))
            {
                Interlocked.Increment(ref _droppedFeedback);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Interlocked.Increment(ref _droppedFeedback);
            Log.Warn("dropped a user's feedback after an unexpected error", error);
        }
    }

    private async Task SendAsync(List<WireSpan> batch)
    {
        var raw = Body(batch);
        if (raw.Length > Wire.MaxBodyBytes && batch.Count > 1)
        {
            // The API refuses bodies over 1 MiB without retry; halves are sent separately.
            var middle = batch.Count / 2;
            await SendAsync(batch.GetRange(0, middle)).ConfigureAwait(false);
            await SendAsync(batch.GetRange(middle, batch.Count - middle)).ConfigureAwait(false);
            return;
        }

        var delivered = await PostAsync(_options.Url, raw, $"{batch.Count} spans").ConfigureAwait(false);
        Interlocked.Add(ref delivered ? ref _sent : ref _dropped, batch.Count);
    }

    /// <summary>Sends one body, with retries. <see langword="false"/> when it gave up: <paramref name="what"/> was not delivered.</summary>
    private async Task<bool> PostAsync(Uri url, byte[] raw, string what)
    {
        var body = Gzip(raw);
        var attempts = _options.MaxRetries + 1;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            TimeSpan? delay = null;
            try
            {
                using var request = NewRequest(url, body);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
                timeout.CancelAfter(_options.RequestTimeout);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (response.IsSuccessStatusCode)
                {
                    return true;
                }

                if (!Retryable.Contains(status))
                {
                    var hint = status is 401 or 403 ? " (check the API key)" : "";
                    Log.Warn($"Pulse rejected {what} with HTTP {status}{hint}; not retrying");
                    return false;
                }

                delay = RetryAfter(response.Headers.RetryAfter, _time.GetUtcNow());
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Log.Debug($"send failed ({Log.Describe(error)}), attempt {attempt + 1}");
            }

            if (attempt == attempts - 1 || _stopping.IsCancellationRequested)
            {
                break;
            }

            var wait = delay ?? Backoff(attempt);
            try
            {
                await Task.Delay(wait < MaxDelay ? wait : MaxDelay, _time, _stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break; // shutdown cut the wait short
            }
        }

        Log.Warn($"dropped {what} after {attempts} attempts");
        return false;
    }

    private HttpRequestMessage NewRequest(Uri url, byte[] body)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.ContentEncoding.Add("gzip");
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("pulse-llm-dotnet", PulseSdk.Version));
        return request;
    }

    /// <summary>Stops the application's context from flowing into background work; nothing to do if it already does not.</summary>
    internal static AsyncFlowControl? Detach() => ExecutionContext.IsFlowSuppressed() ? null : ExecutionContext.SuppressFlow();

    private TimeSpan Backoff(int attempt) =>
        TimeSpan.FromMilliseconds(Math.Min(30_000, 500 * Math.Pow(2, attempt)) * (0.5 + (_random() / 2)));

    private static byte[] Gzip(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(raw);
        }

        return output.ToArray();
    }
}
