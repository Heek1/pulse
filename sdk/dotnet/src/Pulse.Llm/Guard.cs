using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Pulse.Llm;

/// <summary>A downgrade pair: calls to <see cref="From"/> go to <see cref="To"/>.</summary>
internal sealed record Downgrade(string Provider, string From, string To);

/// <summary>An answer of <c>GET /v1/guard</c> (decision 0026).</summary>
internal sealed record GuardState(
    bool Active,
    string State,
    string? Period,
    string? Policy,
    decimal? SpentUsd,
    decimal? LimitUsd,
    IReadOnlyList<Downgrade> Downgrades,
    double RefreshSeconds)
{
    public const double DefaultRefreshSeconds = 30;
    private const double MinRefreshSeconds = 5;
    private const double MaxRefreshSeconds = 300;

    /// <summary>The state in a response body, or <see langword="null"/> if it is not one. Unknown fields are ignored.</summary>
    public static GuardState? Parse(ReadOnlySpan<byte> body)
    {
        if (Fields.Parse(body) is not JsonObject fields || fields["active"] is not JsonValue active || !Boolean(active, out var isActive))
        {
            return null;
        }

        var downgrades = new List<Downgrade>();
        foreach (var item in Fields.Items(fields["downgrades"]))
        {
            if (Text(Fields.Get(item, "provider")) is { } provider && Text(Fields.Get(item, "from")) is { } from && Text(Fields.Get(item, "to")) is { } to)
            {
                downgrades.Add(new Downgrade(provider, from, to));
            }
        }

        var refresh = Number(fields["refreshSeconds"]);
        return new GuardState(
            isActive,
            Fields.Str(fields["state"]) ?? "ok",
            Fields.Str(fields["period"]),
            Fields.Str(fields["policy"]),
            Money(fields["spentUsd"]),
            Money(fields["limitUsd"]),
            downgrades,
            refresh is { } seconds ? Math.Clamp(seconds, MinRefreshSeconds, MaxRefreshSeconds) : DefaultRefreshSeconds);
    }

    private static bool Boolean(JsonValue value, out bool result)
    {
        var kind = value.GetValueKind();
        result = kind == JsonValueKind.True;
        return kind is JsonValueKind.True or JsonValueKind.False;
    }

    /// <summary>Any text, empty included; <see langword="null"/> for anything else.</summary>
    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static double? Number(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<double>(out var number) && double.IsFinite(number) ? number : null;

    private static decimal? Money(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<decimal>(out var amount) ? amount : null;
}

/// <summary>What the guard does to one call.</summary>
/// <param name="Action"><c>warn</c>, <c>downgrade</c> or <c>block</c>.</param>
/// <param name="Reason"><c>exceeded</c>, or <c>unreachable</c> when an unreachable Pulse counts as exceeded.</param>
/// <param name="Period">The period whose budget is used up, when Pulse said so.</param>
internal sealed record GuardDecision(string Action, string Reason, string? Period)
{
    /// <summary>downgrade: the model to call instead.</summary>
    public string? Model { get; init; }

    /// <summary>downgrade: the model the application asked for.</summary>
    public string? RequestedModel { get; init; }

    /// <summary>block: what the call throws.</summary>
    public BudgetExceededException? Error { get; init; }

    /// <summary>Marks the call's span with what the guard did.</summary>
    public void Annotate(PulseSpan span)
    {
        span.SetAttribute("pulse.guard.action", Action);
        span.SetAttribute("pulse.guard.reason", Reason);
        if (Period is not null)
        {
            span.SetAttribute("pulse.guard.period", Period);
        }

        if (RequestedModel is not null)
        {
            span.SetAttribute("pulse.guard.requested_model", RequestedModel);
        }
    }
}

/// <summary>Where the guard reads the state, and how long one request may take.</summary>
internal sealed record GuardOptions(Uri Url, string ApiKey, GuardFailureMode OnError, TimeSpan Timeout);

/// <summary>
/// Budget Guard: the project's budget state, fetched in the background and applied to
/// model calls (decision 0026).
/// </summary>
/// <remarks>
/// A call never waits for Pulse. The state is fetched at start-up and every
/// <c>refreshSeconds</c> (30 by default), and a call reads the last answer. A policy
/// applies only while a budget is used up: <c>warn</c> lets the call run and logs a
/// warning, <c>downgrade</c> sends it to the configured cheaper model of the same
/// provider (a model without a pair is only warned about), and <c>block</c> throws
/// <see cref="BudgetExceededException"/> instead of calling the provider. Until the
/// first answer, and whenever Pulse cannot be reached, nothing is applied, unless
/// <see cref="GuardFailureMode.Closed"/> makes an unreachable Pulse count as a used-up
/// budget: then the last policy seen is applied, or <c>block</c> if none was.
/// </remarks>
internal sealed partial class Guard : IDisposable
{
    private const int MaxBodyBytes = 64 * 1024;

    // An answer older than this many refresh intervals is no longer trusted.
    private const int StaleAfter = 3;

    // The same warning is logged at most once per minute.
    private static readonly TimeSpan WarnEvery = TimeSpan.FromMinutes(1);

    private readonly GuardOptions _options;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly Func<double> _random;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, long> _warnedAt = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopping;
    private Snapshot _snapshot = new(null, null, 0);
    private ITimer? _timer;
    private bool _refusedLogged;
    private bool _started;
    private bool _stopped;

    public Guard(GuardOptions options, HttpMessageHandler? handler = null, TimeProvider? time = null, Func<double>? random = null)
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

    /// <summary>The last answer, if any.</summary>
    public GuardState? State => Volatile.Read(ref _snapshot).State;

    /// <summary>Whether <see cref="Decide"/> acts on a call now, whatever its model.</summary>
    public bool Acting => Verdict() is not null;

    /// <summary>
    /// Starts the background refresh; the first request goes out at once. Its timer never
    /// keeps the process alive.
    /// </summary>
    public void Start()
    {
        lock (_sync)
        {
            if (_started || _stopped)
            {
                return;
            }

            _started = true;
            // The refresh must not hold on to the application's context (its current span).
            using (BatchExporter.Detach())
            {
                _timer = _time.CreateTimer(static state => _ = Task.Run(((Guard)state!).TickAsync), this, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary>Stops refreshing and cancels a request in flight.</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            _timer?.Dispose();
            _timer = null;
        }

        _stop.Cancel();
        _http.Dispose();
        _stop.Dispose();
    }

    /// <summary>Fetches the state once. Returns whether Pulse answered; never throws.</summary>
    public async Task<bool> RefreshAsync(CancellationToken cancellationToken = default)
    {
        var status = 0;
        GuardState? state = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping, cancellationToken);
            timeout.CancelAfter(_options.Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, _options.Url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("pulse-llm-dotnet", PulseSdk.Version));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            status = (int)response.StatusCode;
            if (status == 200 && await ReadAsync(response.Content, timeout.Token).ConfigureAwait(false) is { } body)
            {
                state = GuardState.Parse(body);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log.Debug($"could not fetch the budget guard state ({Log.Describe(error)})");
        }

        bool refused;
        lock (_sync)
        {
            if (state is not null)
            {
                Volatile.Write(ref _snapshot, new Snapshot(state, _time.GetTimestamp(), 0));
                return true;
            }

            Volatile.Write(ref _snapshot, _snapshot with { Failures = _snapshot.Failures + 1 });
            refused = status is 401 or 403 && !_refusedLogged;
            _refusedLogged |= refused;
        }

        if (refused)
        {
            Log.Warn($"Pulse refused the API key when reading the budget guard state (HTTP {status})");
        }
        else if (status is not (0 or 401 or 403))
        {
            Log.Debug($"the budget guard state request answered HTTP {status}");
        }

        return false;
    }

    /// <summary>What to do with a call to <paramref name="provider"/>/<paramref name="model"/>: <see langword="null"/> to let it run as asked.</summary>
    public GuardDecision? Decide(string provider, string? model) =>
        Verdict() is { } verdict ? Act(verdict.Policy, verdict.Reason, provider, model, verdict.State) : null;

    /// <summary>The cheaper model paired with <paramref name="model"/>, matching dated ids and Gemini's <c>models/</c> prefix too.</summary>
    internal static string? Replacement(string provider, string model, IReadOnlyList<Downgrade> pairs)
    {
        var prefix = model.StartsWith("models/", StringComparison.Ordinal) ? "models/" : "";
        var bare = model[prefix.Length..];
        var undated = Dated().Replace(bare, "");
        var name = provider.ToLowerInvariant();
        foreach (var pair in pairs)
        {
            if (pair.Provider == name && (pair.From == bare || pair.From == undated))
            {
                return prefix + pair.To;
            }
        }

        return null;
    }

    private static string Describe(GuardState? state)
    {
        if (state is null)
        {
            return "Pulse cannot be reached and GuardOnError is Closed";
        }

        var limit = state.LimitUsd is { } cap ? $" of {BudgetExceededException.Usd(cap)}" : "";
        return $"the {BudgetExceededException.Budget(state.Period)}{limit} is used up";
    }

    /// <summary>The body, or <see langword="null"/> when it is larger than 64 KiB.</summary>
    private static async Task<byte[]?> ReadAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > MaxBodyBytes)
        {
            return null;
        }

        var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = new byte[MaxBodyBytes + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return total > MaxBodyBytes ? null : buffer[..total];
        }
    }

    // A model id with a date at the end: gpt-4.1-2025-04-14, claude-sonnet-4-5-20250929.
    [GeneratedRegex("-([0-9]{4}-[0-9]{2}-[0-9]{2}|[0-9]{8})$", RegexOptions.CultureInvariant)]
    private static partial Regex Dated();

    /// <summary>The policy to apply and why, or <see langword="null"/> when calls run as asked.</summary>
    private (string Policy, string Reason, GuardState? State)? Verdict()
    {
        var snapshot = Volatile.Read(ref _snapshot);
        var state = snapshot.State;
        var interval = TimeSpan.FromSeconds(state?.RefreshSeconds ?? GuardState.DefaultRefreshSeconds);
        var stale = snapshot.FetchedAt is not { } fetched || _time.GetElapsedTime(fetched) > interval * StaleAfter;
        if (stale)
        {
            if (snapshot.Failures == 0 || _options.OnError == GuardFailureMode.Open)
            {
                return null; // not answered yet, or fail open
            }

            return (state is { Active: true, Policy: { } policy } ? policy : "block", "unreachable", state);
        }

        if (state is not { Active: true, State: "exceeded" })
        {
            return null;
        }

        return (state.Policy ?? "warn", "exceeded", state);
    }

    /// <summary>Applies <paramref name="policy"/>; <paramref name="state"/> is the last answer, out of date when Pulse is unreachable.</summary>
    private GuardDecision Act(string policy, string reason, string provider, string? model, GuardState? state)
    {
        var current = reason == "exceeded" ? state : null;
        var period = current?.Period;
        if (policy == "block")
        {
            var error = new BudgetExceededException(provider, model, period, current?.SpentUsd, current?.LimitUsd, unreachable: current is null);
            return new GuardDecision("block", reason, period) { Error = error };
        }

        var why = Describe(current);
        if (policy == "downgrade" && model is not null && state is not null && Replacement(provider, model, state.Downgrades) is { } cheaper)
        {
            Warn($"downgrade:{provider}/{model}", $"{why}; calling {provider}/{cheaper} instead of {model}");
            return new GuardDecision("downgrade", reason, period) { Model = cheaper, RequestedModel = model };
        }

        Warn($"warn:{reason}", $"{why}; calls continue");
        return new GuardDecision("warn", reason, period);
    }

    private void Warn(string key, string message)
    {
        var now = _time.GetTimestamp();
        lock (_sync)
        {
            if (_warnedAt.TryGetValue(key, out var last) && _time.GetElapsedTime(last, now) < WarnEvery)
            {
                return;
            }

            _warnedAt[key] = now;
        }

        Log.Warn(message);
    }

    private async Task TickAsync()
    {
        try
        {
            var answered = await RefreshAsync().ConfigureAwait(false);
            lock (_sync)
            {
                if (_stopped || _timer is null)
                {
                    return;
                }

                var snapshot = _snapshot;
                var seconds = snapshot.State?.RefreshSeconds ?? GuardState.DefaultRefreshSeconds;
                if (!answered)
                {
                    seconds = Math.Min(seconds, Math.Pow(2, Math.Min(snapshot.Failures, 5)));
                }

                // A little jitter keeps many processes from asking at the same instant.
                _timer.Change(TimeSpan.FromSeconds(seconds * (0.9 + (_random() * 0.2))), Timeout.InfiniteTimeSpan);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log.Debug($"the budget guard refresh stopped ({Log.Describe(error)})");
        }
    }

    /// <summary>The last answer, when it came, and how many requests have failed since.</summary>
    private sealed record Snapshot(GuardState? State, long? FetchedAt, int Failures);
}
