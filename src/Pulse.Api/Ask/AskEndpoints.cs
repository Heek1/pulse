using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Pulse.Api.Auth;
using Pulse.Api.Management;
using Pulse.Core.Ask;
using Pulse.Data;
using Pulse.Data.Ingest;
using Pulse.Data.Redis;

namespace Pulse.Api.Ask;

/// <summary>
/// Ask Pulse with a model (docs/decisions/0029). A question becomes an
/// <see cref="AskQuery"/>, which the dashboard then runs through the traces API
/// like a query it built itself. Only the question and the names of the models
/// Pulse has prices for reach the model, never trace content, and its answer
/// passes the same allow-list as any query from outside Pulse's code. Without a
/// key the dashboard reads questions with its own rules.
/// </summary>
internal static partial class AskEndpoints
{
    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/ask", Status);
        v1.MapPost("/projects/{projectId:guid}/ask", AskAsync);
    }

    /// <summary>Whether questions are read by a model, and which.</summary>
    private static Ok<AskStatusResponse> Status(IAskReader reader) => TypedResults.Ok(new AskStatusResponse(reader.Model));

    private static async Task<IResult> AskAsync(
        Guid projectId,
        AskRequest? body,
        HttpContext http,
        ClaimsPrincipal principal,
        PulseDbContext db,
        IAskReader reader,
        RedisRateLimiter limiter,
        PriceCatalog prices,
        IOptions<AskOptions> options,
        TimeProvider time,
        ILogger<AskRequest> logger,
        CancellationToken cancellationToken)
    {
        if (reader.Model is not { } model)
        {
            return DashboardProblems.Result(ModelOff());
        }

        if (TenantAccess.Deny(await TenantAccess.ProjectRoleAsync(db, principal, projectId, cancellationToken), ownerOnly: false) is { } denied)
        {
            return denied;
        }

        if (AskRules.Question(body?.Question) is not { } question)
        {
            return DashboardProblems.Result(DashboardProblems.ValidationFailed(
                "question",
                string.Create(CultureInfo.InvariantCulture, $"Ask a question of 1 to {AskRules.MaxQuestionLength} characters, without control characters.")));
        }

        // Per user, and for the whole instance: anyone with a GitHub account may
        // sign in when no allow-list is set, and every question costs the key's owner.
        var settings = options.Value;
        var userId = DashboardClaims.SignedInUserId(principal);
        var wait = await limiter.TryAcquireAsync([
            new RateLimitBucket($"ask:user:{userId:N}", settings.QuestionsPerMinute, settings.QuestionsPerMinute / 60.0),
            new RateLimitBucket("ask:all", settings.InstanceQuestionsPerMinute, settings.InstanceQuestionsPerMinute / 60.0),
        ]);
        if (wait is { } delay)
        {
            http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(delay.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return DashboardProblems.Result(RateLimited());
        }

        var book = await prices.GetAsync(cancellationToken);
        var models = book.Current(time.GetUtcNow()).Select(p => (p.Provider, p.Model)).ToList();
        var reading = await reader.ReadAsync(question, models, cancellationToken);
        switch (reading.Outcome)
        {
            case AskOutcome.Declined:
                return DashboardProblems.Result(Declined());
            case AskOutcome.Failed:
                return DashboardProblems.Result(Failed());
        }

        var (fields, unsupported) = AskPrompt.Split(reading.Answer);
        var validation = AskRules.Validate(fields);
        if (validation.Query is not { } query)
        {
            LogInvalid(logger, validation.Errors.Count, string.Join(" ", validation.Errors));
            return DashboardProblems.Result(Invalid());
        }

        return TypedResults.Ok(new AskResponse(query, unsupported, model));
    }

    private static ProblemDetails ModelOff() => DashboardProblems.Create(
        StatusCodes.Status404NotFound,
        "ask_model_off",
        "No model reads questions.",
        "This Pulse instance has no Pulse:Ask:AnthropicApiKey, so the dashboard reads questions with its own rules.");

    private static ProblemDetails RateLimited() => DashboardProblems.Create(
        StatusCodes.Status429TooManyRequests,
        "rate_limited",
        "Too many questions.",
        "Wait a moment before asking again, or ask with the dashboard's own rules meanwhile.");

    private static ProblemDetails Declined() => DashboardProblems.Create(
        StatusCodes.Status422UnprocessableEntity,
        "ask_model_declined",
        "The model declined the question.",
        "Ask about traces: their time, status, model, user, session, tags, name, duration or cost.");

    private static ProblemDetails Failed() => DashboardProblems.Create(
        StatusCodes.Status502BadGateway,
        "ask_model_failed",
        "The model did not answer.",
        "The call to the model failed or took too long. The dashboard reads the question with its own rules instead.");

    private static ProblemDetails Invalid() => DashboardProblems.Create(
        StatusCodes.Status502BadGateway,
        "ask_model_invalid",
        "The model's answer was not a valid query.",
        "Its answer did not pass Ask Pulse's allow-list of fields and limits, so it was not used.");

    // The errors name fields and limits, never the question's text.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Ask Pulse's model answered with an invalid query ({Count} errors): {Errors}")]
    private static partial void LogInvalid(ILogger logger, int count, string errors);
}

/// <summary>A question for the model.</summary>
public sealed record AskRequest(string? Question);

/// <summary>The model that reads questions, or <see langword="null"/> when the dashboard's own rules do.</summary>
public sealed record AskStatusResponse(string? Model);

/// <summary>The query a question became, and the part of it no field could express.</summary>
public sealed record AskResponse(AskQuery Query, string? Unsupported, string Model);
