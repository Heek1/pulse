using System.Text.Json.Nodes;
using static Pulse.Llm.Fields;

namespace Pulse.Llm;

/// <summary>
/// One recorded model call: its span, and reading the request and the response. Nothing
/// here throws because of Pulse: if recording fails, the call still runs and its response
/// reaches the caller as the provider sent it.
/// </summary>
internal sealed class ModelCall
{
    /// <summary>Larger bodies are sent and returned untouched, but not read.</summary>
    private const long MaxBodyBytes = MaxJsonBytes;

    private readonly Tracer _tracer;
    private readonly Operation _operation;
    private readonly long _started;
    private int _ended;

    private ModelCall(Tracer tracer, PulseSpan span, Operation operation)
    {
        _tracer = tracer;
        Span = span;
        _operation = operation;
        _started = tracer.Time.GetTimestamp();
    }

    public PulseSpan Span { get; }

    /// <summary>Starts recording <paramref name="request"/>; <see langword="null"/> when it is not a model call or nothing is recorded.</summary>
    public static async ValueTask<ModelCall?> StartAsync(HttpRequestMessage request, string? provider, CancellationToken cancellationToken)
    {
        if (Prepare(request) is not { } operation)
        {
            return null;
        }

        byte[]? body = null;
        if (Readable(request.Content!.Headers.ContentLength))
        {
            try
            {
                // Buffered, the content is sent from the same bytes that are read here.
                await request.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
                body = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Log.Warn($"could not read a {operation.Name} request", error);
            }
        }

        return Begin(request, operation, provider, body);
    }

    /// <summary>The synchronous <see cref="StartAsync"/>.</summary>
    public static ModelCall? Start(HttpRequestMessage request, string? provider, CancellationToken cancellationToken)
    {
        if (Prepare(request) is not { } operation)
        {
            return null;
        }

        byte[]? body = null;
        if (Readable(request.Content!.Headers.ContentLength))
        {
            try
            {
                // There is no synchronous buffering, so the bytes read here are sent as new content.
                body = ReadAll(request.Content, cancellationToken);
                request.Content = Replacement(request.Content, body);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Log.Warn($"could not read a {operation.Name} request", error);
            }
        }

        return Begin(request, operation, provider, body);
    }

    /// <summary>Records the response; a streamed one is recorded as the caller reads it.</summary>
    public async Task<HttpResponseMessage> RespondAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (StreamOf(response) is { } stream)
        {
            Stream body;
            try
            {
                body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                End(error);
                response.Dispose();
                throw;
            }

            return Observe(response, body, stream.Accumulator, stream.Decoder);
        }

        byte[]? bytes = null;
        if (Readable(response.Content.Headers.ContentLength))
        {
            try
            {
                await response.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
                bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                End(error);
                response.Dispose();
                throw;
            }
        }

        Complete(response, bytes);
        return response;
    }

    /// <summary>The synchronous <see cref="RespondAsync"/>.</summary>
    public HttpResponseMessage Respond(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (StreamOf(response) is { } stream)
        {
            Stream body;
            try
            {
                body = response.Content.ReadAsStream(cancellationToken);
            }
            catch (Exception error)
            {
                End(error);
                response.Dispose();
                throw;
            }

            return Observe(response, body, stream.Accumulator, stream.Decoder);
        }

        byte[]? bytes = null;
        if (Readable(response.Content.Headers.ContentLength))
        {
            try
            {
                bytes = ReadAll(response.Content, cancellationToken);
                using var read = response.Content;
                response.Content = Replacement(read, bytes);
            }
            catch (Exception error)
            {
                End(error);
                response.Dispose();
                throw;
            }
        }

        Complete(response, bytes);
        return response;
    }

    /// <summary>Records the time to the first streamed bytes.</summary>
    public void FirstChunk()
    {
        try
        {
            var elapsed = _tracer.Time.GetElapsedTime(_started);
            Span.SetAttribute("pulse.time_to_first_token_ms", Math.Round(elapsed.TotalMilliseconds, 1));
        }
        catch (Exception error)
        {
            Log.Warn("could not record the time to the first token", error);
        }
    }

    /// <summary>Ends the span, failed if <paramref name="error"/> is given; only the first call counts.</summary>
    public void End(Exception? error)
    {
        if (Interlocked.Exchange(ref _ended, 1) == 1)
        {
            return;
        }

        try
        {
            if (error is not null)
            {
                Span.RecordError(error);
            }

            _tracer.Finish(Span);
        }
        catch (Exception failure)
        {
            Log.Warn($"could not finish a {_operation.Name} span", failure);
        }
    }

    private static bool Readable(long? length) => length is null or <= MaxBodyBytes;

    private static byte[] ReadAll(HttpContent content, CancellationToken cancellationToken)
    {
        using var stream = content.ReadAsStream(cancellationToken);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>The same bytes and headers, as content that can be read again.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability", "CA2000:Dispose objects before losing scope", Justification = "The message owns its new content.")]
    private static ByteArrayContent Replacement(HttpContent original, byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        foreach (var (name, values) in original.Headers)
        {
            content.Headers.TryAddWithoutValidation(name, values);
        }

        return content;
    }

    private static Operation? Prepare(HttpRequestMessage request)
    {
        try
        {
            return Routes.Match(request) is { } operation && PulseSdk.Active.Tracer.Recording ? operation : null;
        }
        catch (Exception error)
        {
            Log.Warn("could not check whether a request is a model call", error);
            return null;
        }
    }

    private static ModelCall? Begin(HttpRequestMessage request, Operation operation, string? provider, byte[]? body)
    {
        try
        {
            var tracer = PulseSdk.Active.Tracer;
            var span = tracer.Start(operation.Name, PulseSpanKind.Llm, trace: null);
            if (!span.Sampled)
            {
                return null;
            }

            var uri = request.RequestUri!;
            span.Provider = Routes.Provider(uri, operation, provider);
            operation.Request(span, Parse(body) as JsonObject ?? [], uri);
            if (span.Model is { } model)
            {
                span.Name = $"{operation.Name} {model}";
            }

            return new ModelCall(tracer, span, operation);
        }
        catch (Exception error)
        {
            Log.Warn($"could not record a {operation.Name} call", error);
            return null;
        }
    }

    /// <summary>What the API said went wrong, such as <c>HTTP 429: Rate limit reached</c>.</summary>
    private static string ErrorText(HttpResponseMessage response, JsonNode? body)
    {
        // Gemini's streaming endpoint wraps its error in an array.
        var error = body is JsonArray array ? array.FirstOrDefault() : body;
        var message = Str(Get(error, "error", "message")) ?? Str(Get(error, "message"));
        var status = (int)response.StatusCode;
        return message is null ? $"HTTP {status}" : $"HTTP {status}: {message}";
    }

    private (IStreamAccumulator Accumulator, IChunkDecoder Decoder)? StreamOf(HttpResponseMessage response)
    {
        try
        {
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var events = string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
            if ((!events && !_operation.AlwaysStreams) || _operation.Stream() is not { } accumulator)
            {
                return null;
            }

            return (accumulator, events ? new SseDecoder() : new JsonArrayDecoder());
        }
        catch (Exception error)
        {
            Log.Warn("could not prepare to record a stream", error);
            return null;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability", "CA2000:Dispose objects before losing scope", Justification = "The response owns its new content.")]
    private HttpResponseMessage Observe(HttpResponseMessage response, Stream body, IStreamAccumulator accumulator, IChunkDecoder decoder)
    {
        Span.SetAttribute("pulse.stream", true);
        var content = new StreamContent(new ObservedStream(body, this, accumulator, decoder));
        foreach (var (name, values) in response.Content.Headers)
        {
            content.Headers.TryAddWithoutValidation(name, values);
        }

        response.Content = content;
        return response;
    }

    private void Complete(HttpResponseMessage response, byte[]? bytes)
    {
        try
        {
            var body = bytes is null ? null : Parse(bytes);
            if (!response.IsSuccessStatusCode)
            {
                Span.RecordError(ErrorText(response, body));
            }
            else if (body is not null)
            {
                _operation.Response(Span, body);
            }
        }
        catch (Exception error)
        {
            Log.Warn($"could not read a {_operation.Name} response", error);
        }

        End(null);
    }
}
