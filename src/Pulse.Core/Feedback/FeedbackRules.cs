using Pulse.Core.Ingest;

namespace Pulse.Core.Feedback;

/// <summary>Body of <c>POST /v1/feedback</c>. Every field is optional here so the
/// check can report all problems at once.</summary>
public sealed record FeedbackRequest
{
    public string? TraceId { get; init; }

    public string? Rating { get; init; }

    public string? Comment { get; init; }
}

/// <summary>Checked feedback on one trace.</summary>
/// <param name="TraceId">The trace it is about.</param>
/// <param name="Rating">The rating, or <see langword="null"/> to take the trace's feedback back.</param>
/// <param name="Comment">What the person wrote, if anything.</param>
public sealed record NewFeedback(Guid TraceId, FeedbackRating? Rating, string? Comment);

/// <summary>Feedback that passed every check, or the problems of each field.</summary>
public sealed record FeedbackValidation(NewFeedback? Feedback, IReadOnlyDictionary<string, string[]> Errors);

/// <summary>The rules of feedback from an app (docs/decisions/0051).</summary>
public static class FeedbackRules
{
    /// <summary>Characters of a comment that are kept; the rest is cut, not refused.</summary>
    public const int MaxCommentLength = 2_000;

    /// <summary>The request body: a comment of any script, escaped, fits several times over.</summary>
    public const int MaxBodyBytes = 64 * 1024;

    /// <summary>Checks a request and cleans its comment.</summary>
    public static FeedbackValidation Validate(FeedbackRequest? request)
    {
        if (request is null)
        {
            return new FeedbackValidation(null, Problem("$", "Send an object with traceId and rating."));
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!TraceIds.TryParseTraceId(request.TraceId, out var traceId))
        {
            errors["traceId"] = ["Must be 32 hex characters, not all zeros."];
        }

        FeedbackRating? rating = null;
        if (FeedbackWireNames.TryParse(request.Rating, out var parsed))
        {
            rating = parsed;
        }
        else if (request.Rating is not FeedbackWireNames.None)
        {
            errors["rating"] = ["Must be up, down or none."];
        }

        var comment = Comment(request.Comment);
        if (comment is not null && request.Rating is FeedbackWireNames.None)
        {
            errors["comment"] = ["A comment comes with a rating of up or down; none takes the feedback back."];
        }

        return errors.Count > 0
            ? new FeedbackValidation(null, errors)
            : new FeedbackValidation(new NewFeedback(traceId, rating, comment), errors);
    }

    /// <summary>
    /// A comment as stored: trimmed, line breaks kept, other control characters
    /// replaced by spaces, and cut to <see cref="MaxCommentLength"/>, ending in an
    /// ellipsis, without splitting a character. <see langword="null"/> when nothing is left.
    /// </summary>
    public static string? Comment(string? comment)
    {
        if (string.IsNullOrWhiteSpace(comment))
        {
            return null;
        }

        var clean = string.Create(comment.Length, comment, static (span, text) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = char.IsControl(text[i]) && text[i] is not ('\n' or '\r' or '\t') ? ' ' : text[i];
            }
        }).Trim();
        if (clean.Length > MaxCommentLength)
        {
            var cut = MaxCommentLength - 1;
            clean = string.Concat(clean.AsSpan(0, char.IsHighSurrogate(clean[cut - 1]) ? cut - 1 : cut), "…");
        }

        return clean.Length == 0 ? null : clean;
    }

    private static Dictionary<string, string[]> Problem(string field, string message) =>
        new(StringComparer.Ordinal) { [field] = [message] };
}
