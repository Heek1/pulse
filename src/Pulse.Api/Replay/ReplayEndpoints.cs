using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pulse.Api.Auth;
using Pulse.Api.Management;
using Pulse.Api.Query;
using Pulse.Core.Ingest;
using Pulse.Core.Replay;
using Pulse.Data;
using Pulse.Data.Audit;
using Pulse.Data.Ingest;
using Pulse.Data.Query;
using Pulse.Data.Redis;
using Pulse.Data.Replay;

namespace Pulse.Api.Replay;

/// <summary>
/// Replay (docs/decisions/0035): re-runs a recorded model call on another model,
/// or with an edited prompt, with the project's own provider key, and answers
/// with both sides: output, tokens, cost and latency. Members see what a replay
/// would send; owners run it.
/// </summary>
internal static partial class ReplayEndpoints
{
    private const string Path = "/projects/{projectId:guid}/traces/{traceId}/spans/{spanId}/replay";

    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet(Path, PreviewAsync);
        v1.MapPost(Path, RunAsync);
    }

    /// <summary>The prompt a replay of the span would send, or why it cannot be replayed.</summary>
    private static async Task<IResult> PreviewAsync(
        Guid projectId,
        string traceId,
        string spanId,
        HttpRequest request,
        ClaimsPrincipal principal,
        PulseDbContext db,
        TraceReader traces,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: false) is { } denied)
        {
            return denied;
        }

        var (recorded, problem) = await RecordedAsync(projectId, traceId, spanId, request, traces, time, cancellationToken);
        if (problem is not null)
        {
            return problem;
        }

        var reading = ReplayPrompts.Read(recorded!.Content.Input);
        return TypedResults.Ok(new ReplayPreviewResponse(
            recorded.Span.Provider,
            recorded.Span.Model,
            ReplayRules.RecordedMaxTokens(recorded.Content.Attributes),
            reading.Prompt is { } prompt ? ReplayPromptView.From(prompt) : null,
            reading.Problem));
    }

    /// <summary>Runs the replay with the project's key and answers with both sides.</summary>
    private static async Task<IResult> RunAsync(
        Guid projectId,
        string traceId,
        string spanId,
        ReplayRequest? body,
        HttpContext http,
        ClaimsPrincipal principal,
        PulseDbContext db,
        TraceReader traces,
        ProviderKeyVault vault,
        IEnumerable<IReplayClient> clients,
        RedisRateLimiter limiter,
        PriceCatalog prices,
        AuditLog audit,
        IOptions<ReplayOptions> options,
        TimeProvider time,
        ILogger<ReplayRequest> logger,
        CancellationToken cancellationToken)
    {
        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: true) is { } denied)
        {
            return denied;
        }

        if (Validate(body) is { } invalid)
        {
            return invalid;
        }

        var provider = body!.Provider!;
        var model = body.Model!;
        var (recorded, notFound) = await RecordedAsync(projectId, traceId, spanId, http.Request, traces, time, cancellationToken);
        if (notFound is not null)
        {
            return notFound;
        }

        var edited = body.Messages is not null;
        var reading = edited ? ReplayRules.Edited(body.System, body.Messages!) : ReplayPrompts.Read(recorded!.Content.Input);
        if (reading.Prompt is not { } prompt)
        {
            return edited
                ? DashboardProblems.Result(DashboardProblems.ValidationFailed("messages", reading.Problem!))
                : DashboardProblems.Result(Unsupported(reading.Problem!));
        }

        var stored = await db.ProviderKeys.AsNoTracking()
            .Where(k => k.ProjectId == projectId && k.Provider == provider)
            .Select(k => k.KeyProtected)
            .SingleOrDefaultAsync(cancellationToken);
        if (stored is null)
        {
            return DashboardProblems.Result(KeyMissing(provider));
        }

        if (!vault.TryUnprotect(projectId, provider, stored, out var apiKey))
        {
            return DashboardProblems.Result(KeyUnreadable(provider));
        }

        // Per project and for the whole instance: every replay is spent on a project's own key.
        var settings = options.Value;
        var wait = await limiter.TryAcquireAsync([
            new RateLimitBucket($"replay:project:{projectId:N}", settings.RunsPerMinute, settings.RunsPerMinute / 60.0),
            new RateLimitBucket("replay:all", settings.InstanceRunsPerMinute, settings.InstanceRunsPerMinute / 60.0),
        ]);
        if (wait is { } delay)
        {
            http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(delay.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return DashboardProblems.Result(RateLimited());
        }

        var maxTokens = body.MaxTokens ?? ReplayRules.RecordedMaxTokens(recorded!.Content.Attributes);
        var span = recorded!.Span;

        // Recorded before the provider is called, so no call is ever made without its entry.
        var actor = AuditActor.User(DashboardClaims.SignedInUserId(principal));
        await audit.InTransactionAsync(
            () => audit.AppendForProjectAsync(
                projectId,
                actor,
                AuditEvents.ReplayRun(projectId, TraceIds.FormatTraceId(recorded.TraceId), TraceIds.FormatSpanId(span.SpanId), provider, model, maxTokens, edited),
                cancellationToken),
            cancellationToken);

        var client = clients.Single(c => c.Provider == provider);
        var call = await client.CallAsync(apiKey, model, prompt, maxTokens, cancellationToken);
        if (!call.Succeeded)
        {
            LogFailed(logger, provider, model, ReplayCall.Name(call.Failure));
            return DashboardProblems.Result(Failed(provider, call.Failure));
        }

        var book = await prices.GetAsync(cancellationToken);
        var now = time.GetUtcNow();
        var cost = book.Cost(provider, call.Model ?? model, Clamp(call.InputTokens), Clamp(call.OutputTokens), now);
        return TypedResults.Ok(new ReplayResponse(
            new ReplaySideView(
                span.Provider,
                span.Model,
                ReplayPrompts.OutputText(recorded.Content.Output),
                span.InputTokens,
                span.OutputTokens,
                span.CostUsd,
                span.DurationMs,
                FinishReason(recorded.Content.Attributes)),
            new ReplaySideView(provider, call.Model ?? model, call.Output, call.InputTokens, call.OutputTokens, cost, call.DurationMs, call.FinishReason),
            ReplayPromptView.From(prompt),
            edited,
            maxTokens));
    }

    private static IResult? Validate(ReplayRequest? body)
    {
        if (!ReplayProviders.IsKnown(body?.Provider))
        {
            return Invalid("provider", $"Replay calls {string.Join(" or ", ReplayProviders.All)}.");
        }

        if (!ReplayRules.IsModel(body!.Model))
        {
            return Invalid("model", ReplayRules.ModelProblem);
        }

        return body.MaxTokens is { } maxTokens && !ReplayRules.IsMaxTokens(maxTokens)
            ? Invalid("maxTokens", ReplayRules.MaxTokensProblem)
            : null;
    }

    private static IResult Invalid(string field, string message) =>
        DashboardProblems.Result(DashboardProblems.ValidationFailed(field, message));

    /// <summary>The span and what it carried, or a 404 (or a bad <c>at</c>).</summary>
    private static async Task<(Recorded? Recorded, IResult? Problem)> RecordedAsync(
        Guid projectId,
        string traceId,
        string spanId,
        HttpRequest request,
        TraceReader traces,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!TraceIds.TryParseTraceId(traceId, out var trace) || !TraceIds.TryParseSpanId(spanId, out var id))
        {
            return (null, DashboardProblems.Result(DashboardProblems.NotFound()));
        }

        if (QueryInput.TraceDays(request.Query, time.GetUtcNow(), out var days) is { } invalid)
        {
            return (null, invalid);
        }

        var detail = await traces.GetAsync(projectId, trace, days, cancellationToken);
        var span = detail?.Spans.Select(s => s.Span).FirstOrDefault(s => s.SpanId == id);
        var content = span is null ? null : await traces.GetSpanContentAsync(projectId, trace, id, days, cancellationToken);
        return span is null || content is null
            ? (null, DashboardProblems.Result(DashboardProblems.NotFound()))
            : (new Recorded(trace, span, content), null);
    }

    private static string? FinishReason(JsonElement? attributes) =>
        attributes is { ValueKind: JsonValueKind.Object } values
        && values.TryGetProperty("gen_ai.response.finish_reasons", out var reasons)
        && reasons.ValueKind == JsonValueKind.String
            ? reasons.GetString()
            : null;

    private static int? Clamp(long? tokens) => tokens is { } value ? (int)Math.Clamp(value, 0, int.MaxValue) : null;

    private static string Label(string provider) => provider == ReplayProviders.OpenAi ? "OpenAI" : "Anthropic";

    private static ProblemDetails Unsupported(string problem) => DashboardProblems.Create(
        StatusCodes.Status422UnprocessableEntity, "replay_unsupported", "This span cannot be replayed.", problem);

    private static ProblemDetails KeyMissing(string provider) => DashboardProblems.Create(
        StatusCodes.Status409Conflict,
        "provider_key_missing",
        $"No {Label(provider)} key.",
        $"Replay calls {Label(provider)} with the project's own key. An owner adds one in the project's settings.");

    private static ProblemDetails KeyUnreadable(string provider) => DashboardProblems.Create(
        StatusCodes.Status409Conflict,
        "provider_key_unreadable",
        $"The {Label(provider)} key can no longer be read.",
        "Pulse's encryption keys changed since it was saved. An owner sets it again in the project's settings.");

    private static ProblemDetails RateLimited() => DashboardProblems.Create(
        StatusCodes.Status429TooManyRequests,
        "rate_limited",
        "Too many replays.",
        "Replays are limited per project and for the whole instance. Wait a moment and run it again.");

    /// <summary>A failed call in Pulse's own words; the provider's error body is never passed on.</summary>
    private static ProblemDetails Failed(string provider, ReplayFailure failure)
    {
        var name = Label(provider);
        var (status, title, detail) = failure switch
        {
            ReplayFailure.KeyRejected => (StatusCodes.Status502BadGateway, $"{name} refused the project's key.", "Check the key in the project's settings: it may be revoked, mistyped or without access to this model."),
            ReplayFailure.Refused => (StatusCodes.Status502BadGateway, $"{name} refused the request.", "Most often the model id is not one it serves, or the prompt is too long for that model."),
            ReplayFailure.RateLimited => (StatusCodes.Status502BadGateway, $"{name} is rate-limiting the project's key.", "The provider's own limit or quota for this key was reached. Try again later."),
            ReplayFailure.Timeout => (StatusCodes.Status504GatewayTimeout, $"{name} did not answer in time.", "The call took longer than Replay waits. Try a smaller token limit or again later."),
            ReplayFailure.Network => (StatusCodes.Status502BadGateway, $"Pulse could not reach {name}.", "The connection failed or was refused by Pulse's outbound rules."),
            ReplayFailure.Unreadable => (StatusCodes.Status502BadGateway, $"{name}'s answer could not be read.", "It was larger than 1 MiB or not in the shape Replay reads."),
            _ => (StatusCodes.Status502BadGateway, $"{name} failed.", "The provider answered with an error. Try again later."),
        };
        var problem = DashboardProblems.Create(status, "replay_failed", title, detail);
        problem.Extensions["failure"] = ReplayCall.Name(failure);
        return problem;
    }

    // Provider, model and outcome only: never the key, the prompt or the provider's own words.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Replay on {Provider} {Model} failed: {Failure}")]
    private static partial void LogFailed(ILogger logger, string provider, string model, string failure);

    private sealed record Recorded(Guid TraceId, SpanSummary Span, SpanContent Content);
}

/// <summary>
/// A replay: the provider and model to call, an optional token limit, and an
/// optional edited prompt (with <c>messages</c>, the recorded prompt is not used).
/// </summary>
public sealed record ReplayRequest(string? Provider, string? Model, int? MaxTokens, string? System, IReadOnlyList<ReplayTurn>? Messages);

/// <summary>A prompt as Replay sends it.</summary>
public sealed record ReplayPromptView(string? System, IReadOnlyList<ReplayTurnView> Messages)
{
    public static ReplayPromptView From(ReplayPrompt prompt) =>
        new(prompt.System, [.. prompt.Messages.Select(m => new ReplayTurnView(m.Role, m.Text))]);
}

public sealed record ReplayTurnView(string Role, string Text);

/// <summary>What a replay of a span would send, or why it cannot be replayed.</summary>
public sealed record ReplayPreviewResponse(string? Provider, string? Model, int MaxTokens, ReplayPromptView? Prompt, string? Problem);

/// <summary>One side of the comparison: the recorded call or its replay.</summary>
public sealed record ReplaySideView(
    string? Provider,
    string? Model,
    string? Output,
    long? InputTokens,
    long? OutputTokens,
    decimal? CostUsd,
    double DurationMs,
    string? FinishReason);

/// <summary>The recorded call and its replay, side by side, with the prompt that was sent.</summary>
public sealed record ReplayResponse(ReplaySideView Original, ReplaySideView Replay, ReplayPromptView Prompt, bool Edited, int MaxTokens);
