namespace Pulse.Llm;

/// <summary>
/// Records the model calls an <see cref="HttpClient"/> makes: put it in the client a
/// provider SDK is given. Requests to <c>…/chat/completions</c>, <c>…/responses</c>,
/// <c>…/embeddings</c>, <c>…/v1/messages</c>, <c>…:generateContent</c> and
/// <c>…:streamGenerateContent</c> become <see cref="PulseSpanKind.Llm"/> spans; every
/// other request passes through untouched. Responses reach the caller unchanged, and
/// streamed responses are recorded as they are read.
/// </summary>
/// <remarks>
/// <para>
/// Budget Guard applies the project's budget policy to the same calls: <c>downgrade</c>
/// sends the request to the paired cheaper model (the body's <c>model</c>, or the model in
/// Gemini's path), and <c>block</c> throws <see cref="BudgetExceededException"/> before
/// anything is sent. <see cref="PulseOptions.Guard"/> turns it off.
/// </para>
/// <para>
/// With <c>IHttpClientFactory</c>, add it with <c>AddHttpMessageHandler(() =&gt; new PulseHandler())</c>.
/// On its own, <c>new HttpClient(new PulseHandler())</c> sends through a new
/// <see cref="HttpClientHandler"/>, or give the handler to send through.
/// </para>
/// </remarks>
public sealed class PulseHandler : DelegatingHandler
{
    private readonly Lock _setup = new();

    /// <summary>A handler whose inner handler is assigned by its pipeline, or created on first use.</summary>
    public PulseHandler()
    {
    }

    /// <summary>A handler that sends through <paramref name="innerHandler"/>.</summary>
    /// <param name="innerHandler">The handler that sends the requests, such as a <see cref="SocketsHttpHandler"/>.</param>
    public PulseHandler(HttpMessageHandler innerHandler)
        : base(innerHandler)
    {
    }

    /// <summary>
    /// The provider recorded on every span, such as <c>mistral</c>; by default it comes from
    /// the host: <c>openai</c>, <c>anthropic</c> or <c>google</c>, or the host's domain
    /// (<c>api.groq.com</c> is <c>groq</c>).
    /// </summary>
    public string? Provider { get; init; }

    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureInnerHandler();
        var call = await ModelCall.StartAsync(request, Provider, cancellationToken).ConfigureAwait(false);
        if (call is null)
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            call.End(error);
            throw;
        }

        return await call.RespondAsync(response, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureInnerHandler();
        var call = ModelCall.Start(request, Provider, cancellationToken);
        if (call is null)
        {
            return base.Send(request, cancellationToken);
        }

        HttpResponseMessage response;
        try
        {
            response = base.Send(request, cancellationToken);
        }
        catch (Exception error)
        {
            call.End(error);
            throw;
        }

        return call.Respond(response, cancellationToken);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability", "CA2000:Dispose objects before losing scope", Justification = "The handler disposes its inner handler.")]
    private void EnsureInnerHandler()
    {
        if (InnerHandler is not null)
        {
            return;
        }

        lock (_setup)
        {
            InnerHandler ??= new HttpClientHandler();
        }
    }
}
