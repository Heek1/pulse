using Pulse.Core.Feedback;

namespace Pulse.UnitTests.Core;

/// <summary>What an app may send as feedback (docs/decisions/0051).</summary>
public sealed class FeedbackRulesTests
{
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    [Theory]
    [InlineData("up", FeedbackRating.Up)]
    [InlineData("down", FeedbackRating.Down)]
    public void ARating_IsUpOrDown(string text, FeedbackRating rating)
    {
        var validation = FeedbackRules.Validate(new FeedbackRequest { TraceId = TraceId, Rating = text, Comment = "  Thanks!  " });

        validation.Errors.ShouldBeEmpty();
        validation.Feedback.ShouldBe(new NewFeedback(Guid.ParseExact(TraceId, "N"), rating, "Thanks!"));
        FeedbackWireNames.Format(rating).ShouldBe(text);
    }

    [Fact]
    public void None_TakesFeedbackBack_AndHasNoComment()
    {
        FeedbackRules.Validate(new FeedbackRequest { TraceId = TraceId, Rating = "none", Comment = "  " })
            .Feedback.ShouldBe(new NewFeedback(Guid.ParseExact(TraceId, "N"), null, null));

        var withComment = FeedbackRules.Validate(new FeedbackRequest { TraceId = TraceId, Rating = "none", Comment = "Never mind" });
        withComment.Feedback.ShouldBeNull();
        withComment.Errors.Keys.ShouldBe(["comment"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Up")]
    [InlineData("0")]
    [InlineData("thumbs_up")]
    public void AnyOtherRating_IsRefused_TogetherWithTheOtherProblems(string? rating)
    {
        var validation = FeedbackRules.Validate(new FeedbackRequest { TraceId = new string('0', 32), Rating = rating });

        validation.Feedback.ShouldBeNull();
        validation.Errors.Keys.ShouldBe(["traceId", "rating"], ignoreOrder: true);
    }

    [Fact]
    public void AnEmptyBody_IsRefused() => FeedbackRules.Validate(null).Errors.Keys.ShouldBe(["$"]);

    [Fact]
    public void AComment_KeepsItsLines_AndLosesOtherControlCharacters() =>
        FeedbackRules.Comment("It said:\r\n\t\"no\"\0\u001b[31m ").ShouldBe("It said:\r\n\t\"no\"  [31m");

    [Fact]
    public void ALongComment_IsCut_WithoutSplittingACharacter()
    {
        var letters = FeedbackRules.Comment(new string('a', 5_000))!;
        letters.Length.ShouldBe(FeedbackRules.MaxCommentLength);
        letters.ShouldEndWith("a…");

        // The cut would fall inside the emoji, so the whole emoji goes.
        var emoji = FeedbackRules.Comment(new string('a', FeedbackRules.MaxCommentLength - 2) + "👍👍")!;
        emoji.ShouldBe(new string('a', FeedbackRules.MaxCommentLength - 2) + "…");

        var exact = new string('b', FeedbackRules.MaxCommentLength);
        FeedbackRules.Comment(exact).ShouldBe(exact);
    }

    [Theory]
    [InlineData("up", FeedbackFilter.Up)]
    [InlineData("down", FeedbackFilter.Down)]
    [InlineData("any", FeedbackFilter.Any)]
    [InlineData("comment", FeedbackFilter.Commented)]
    public void AListFilter_IsOneOfFour(string text, FeedbackFilter filter)
    {
        FeedbackWireNames.TryParseFilter(text, out var parsed).ShouldBeTrue();
        parsed.ShouldBe(filter);
        FeedbackWireNames.FormatFilter(filter).ShouldBe(text);
        FeedbackWireNames.TryParseFilter("none", out _).ShouldBeFalse();
    }
}
