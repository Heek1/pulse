using Pulse.Core.Pricing;

namespace Pulse.UnitTests.Core;

public sealed class PriceBookTests
{
    private static readonly DateTimeOffset Jan2025 = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jun2026 = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PriceBook Book = new(
    [
        new ModelPricePoint("openai", "gpt-4.1", Jan2025, 2.00m, 8.00m),
        new ModelPricePoint("openai", "gpt-4.1", Jun2026, 1.00m, 4.00m),
        new ModelPricePoint("anthropic", "claude-sonnet-4-5", Jan2025, 3.00m, 15.00m),
        new ModelPricePoint("google", "gemini-2.5-pro", Jan2025, 1.25m, 10.00m),
    ]);

    [Fact]
    public void Find_UsesThePriceInForceWhenTheCallStarted()
    {
        Book.Find("openai", "gpt-4.1", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))!.InputPerMTok.ShouldBe(2.00m);
        Book.Find("openai", "gpt-4.1", Jun2026)!.InputPerMTok.ShouldBe(1.00m);
        Book.Find("openai", "gpt-4.1", Jan2025.AddTicks(-1)).ShouldBeNull();
    }

    [Theory]
    [InlineData("openai", "gpt-4.1-2025-04-14", "gpt-4.1")]
    [InlineData("anthropic", "claude-sonnet-4-5-20250929", "claude-sonnet-4-5")]
    [InlineData("anthropic", "claude-sonnet-4-5@20250929", "claude-sonnet-4-5")]
    [InlineData("google", "models/gemini-2.5-pro", "gemini-2.5-pro")]
    [InlineData("OpenAI", "GPT-4.1", "gpt-4.1")]
    public void Find_MatchesDatedPrefixedAndDifferentlyCasedModelIds(string provider, string model, string expected) =>
        Book.Find(provider, model, Jun2026)!.Model.ShouldBe(expected);

    [Theory]
    [InlineData("openai", "gpt-4.1-mini")]
    [InlineData("openai", "gpt-4")]
    [InlineData("azure", "gpt-4.1")]
    [InlineData(null, "gpt-4.1")]
    [InlineData("openai", null)]
    public void Find_NeverGuessesADifferentModel(string? provider, string? model) =>
        Book.Find(provider, model, Jun2026).ShouldBeNull();

    [Fact]
    public void Cost_IsComputedPerMillionTokensAndRoundedTo8Places()
    {
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        Book.Cost("openai", "gpt-4.1", 1_000, 500, at).ShouldBe(0.006m);
        Book.Cost("openai", "gpt-4.1", 1, null, at).ShouldBe(0.000002m);
        Book.Cost("google", "gemini-2.5-pro", 3, 0, at).ShouldBe(0.00000375m);
    }

    [Fact]
    public void Cost_IsUnknownWithoutAPriceOrTokenCounts()
    {
        Book.Cost("openai", "mystery-model", 100, 100, Jun2026).ShouldBeNull();
        Book.Cost("openai", "gpt-4.1", null, null, Jun2026).ShouldBeNull();
        PriceBook.Empty.Cost("openai", "gpt-4.1", 1, 1, Jun2026).ShouldBeNull();
    }

    [Fact]
    public void Current_ListsEachModelOnceWithThePriceInForce()
    {
        var current = Book.Current(Jun2026);

        current.Select(p => $"{p.Provider}/{p.Model}").ShouldBe(["anthropic/claude-sonnet-4-5", "google/gemini-2.5-pro", "openai/gpt-4.1"]);
        current.Single(p => p.Model == "gpt-4.1").InputPerMTok.ShouldBe(1.00m);
        Book.Current(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)).Single(p => p.Model == "gpt-4.1").InputPerMTok.ShouldBe(2.00m);
        Book.Current(Jan2025.AddTicks(-1)).ShouldBeEmpty();
    }

    [Fact]
    public void CostOf_TakesLargeTokenCounts()
    {
        var price = new ModelPricePoint("openai", "gpt-4.1", Jan2025, 2.00m, 8.00m);

        price.CostOf(3_000_000_000L, 1_000_000_000L).ShouldBe(14_000m);
        price.CostOf(0, 0).ShouldBe(0m);
    }
}
