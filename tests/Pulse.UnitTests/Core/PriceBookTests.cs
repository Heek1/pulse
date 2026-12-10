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

    // Claude Sonnet 4.6: $3 input, $15 output, reads $0.30, 5-minute writes $3.75, 1-hour writes $6.
    private static readonly ModelPricePoint Cached = new("anthropic", "claude-sonnet-4-6", Jan2025, 3.00m, 15.00m, 0.30m, 3.75m, 6.00m);

    [Fact]
    public void CostOf_PricesCacheReadsAndWritesAtTheirOwnRates()
    {
        // 10,000 input tokens: 8,000 read, 1,500 written (500 of them for an hour), 500 plain; 1,000 output.
        var cost = Cached.CostOf(10_000, 1_000, new CacheUsage(8_000, 1_500, 500));

        // 500×3 + 8,000×0.30 + 1,000×3.75 + 500×6 = 10,650 per million input, plus 15,000 output.
        cost.Cost.ShouldBe(0.02565m);
        // Every input token at $3 would have been 30,000 per million.
        cost.CacheSaved.ShouldBe(0.01935m);
    }

    [Fact]
    public void CostOf_SavesNothingWithoutTheCache_AndLosesWhenItOnlyWrites()
    {
        Cached.CostOf(10_000, 1_000, default).ShouldBe(new CallCost(Cached.CostOf(10_000, 1_000), 0m));

        var firstCall = Cached.CostOf(10_000, 0, new CacheUsage(0, 10_000, 0));
        firstCall.Cost.ShouldBe(0.0375m);
        firstCall.CacheSaved.ShouldBe(-0.0075m);
    }

    [Fact]
    public void CostOf_UsesTheInputPriceForCachePricesAModelDoesNotHave()
    {
        var plain = new ModelPricePoint("openai", "gpt-4.1-nano", Jan2025, 0.10m, 0.40m);
        plain.CostOf(10_000, 1_000, new CacheUsage(5_000, 2_000, 1_000)).ShouldBe(new CallCost(plain.CostOf(10_000, 1_000), 0m));

        // A long write without a long price costs the write price.
        var shortOnly = new ModelPricePoint("openai", "gpt-x", Jan2025, 1.00m, 4.00m, 0.10m, 1.25m);
        shortOnly.CostOf(1_000_000, 0, new CacheUsage(0, 1_000_000, 1_000_000)).Cost.ShouldBe(1.25m);
    }

    [Fact]
    public void CostOf_NeverPricesMoreCachedTokensThanTheInput()
    {
        var capped = Cached.CostOf(1_000, 0, new CacheUsage(5_000, 5_000, 5_000));

        capped.ShouldBe(Cached.CostOf(1_000, 0, new CacheUsage(1_000, 0, 0)));
        capped.Cost.ShouldBe(0.0003m);
    }

    [Fact]
    public void Price_IsTheCacheAwareCostOfTheModelInForce()
    {
        var book = new PriceBook([Cached]);

        book.Price("anthropic", "claude-sonnet-4-6-20260101", 10_000, 1_000, new CacheUsage(8_000, 0, 0), Jun2026)!.Value.Cost
            .ShouldBe(0.0234m);
        book.Price("anthropic", "mystery", 10_000, 1_000, default, Jun2026).ShouldBeNull();
        book.Price("anthropic", "claude-sonnet-4-6", null, null, default, Jun2026).ShouldBeNull();
    }
}
