namespace Pulse.Core.Feedback;

/// <summary>What a person thought of an answer (docs/decisions/0051), as stored.</summary>
public enum FeedbackRating
{
    /// <summary>A thumbs down: it did not help.</summary>
    Down = 0,

    /// <summary>A thumbs up: it helped.</summary>
    Up = 1,
}

/// <summary>Which traces a list keeps, by their feedback.</summary>
public enum FeedbackFilter
{
    /// <summary>Rated, up or down.</summary>
    Any = 0,

    /// <summary>Rated up.</summary>
    Up = 1,

    /// <summary>Rated down.</summary>
    Down = 2,

    /// <summary>Rated either way, with a comment.</summary>
    Commented = 3,
}

/// <summary>Ratings as the APIs and the SDKs write them.</summary>
public static class FeedbackWireNames
{
    /// <summary>Takes a trace's feedback back.</summary>
    public const string None = "none";

    /// <summary><c>up</c> or <c>down</c>.</summary>
    public static string Format(FeedbackRating rating) => rating == FeedbackRating.Up ? "up" : "down";

    /// <summary>Parses <c>up</c> or <c>down</c>.</summary>
    public static bool TryParse(string? text, out FeedbackRating rating)
    {
        rating = string.Equals(text, "up", StringComparison.Ordinal) ? FeedbackRating.Up : FeedbackRating.Down;
        return text is "up" or "down";
    }

    /// <summary>Parses the <c>feedback</c> parameter of trace lists: <c>up</c>, <c>down</c>, <c>any</c> or <c>comment</c>.</summary>
    public static bool TryParseFilter(string? text, out FeedbackFilter filter)
    {
        (var known, filter) = text switch
        {
            "any" => (true, FeedbackFilter.Any),
            "up" => (true, FeedbackFilter.Up),
            "down" => (true, FeedbackFilter.Down),
            "comment" => (true, FeedbackFilter.Commented),
            _ => (false, FeedbackFilter.Any),
        };
        return known;
    }

    /// <summary>The filter as the <c>feedback</c> parameter writes it.</summary>
    public static string FormatFilter(FeedbackFilter filter) => filter switch
    {
        FeedbackFilter.Up => "up",
        FeedbackFilter.Down => "down",
        FeedbackFilter.Commented => "comment",
        _ => "any",
    };
}
