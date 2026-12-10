using Pulse.Data.Seed;

namespace Pulse.UnitTests.Data;

public sealed class ModelPriceSeedTests
{
    [Fact]
    public void BundledPrices_LoadAndValidate()
    {
        var prices = ModelPriceSeeder.Load();

        prices.Count.ShouldBeGreaterThan(20);
        prices.Select(p => p.Provider).Distinct().ShouldBe(["anthropic", "openai", "google"], ignoreOrder: true);
    }

    [Fact]
    public void BundledPrices_AreUniquePerModelAndDate() =>
        ModelPriceSeeder.Load()
            .GroupBy(p => (p.Provider, p.Model, p.ValidFrom))
            .ShouldAllBe(g => g.Count() == 1);

    [Fact]
    public void BundledPrices_ArePositiveAndOutputIsNeverCheaperThanInput() =>
        ModelPriceSeeder.Load().ShouldAllBe(p => p.InputPerMTok > 0 && p.OutputPerMTok >= p.InputPerMTok);

    [Fact]
    public void BundledCachePrices_ReadForLessThanInput_AndWriteForAtLeastIt()
    {
        var prices = ModelPriceSeeder.Load();

        prices.Where(p => p.CacheReadPerMTok is not null).ShouldAllBe(p => p.CacheReadPerMTok > 0 && p.CacheReadPerMTok < p.InputPerMTok);
        prices.Where(p => p.CacheWritePerMTok is not null).ShouldAllBe(p => p.CacheWritePerMTok >= p.InputPerMTok);
        prices.Where(p => p.CacheWriteLongPerMTok is not null)
            .ShouldAllBe(p => p.CacheWritePerMTok != null && p.CacheWriteLongPerMTok >= p.CacheWritePerMTok);
    }

    [Fact]
    public void BundledPrices_PriceTheClaudeCacheFromDecision0042() =>
        ModelPriceSeeder.Load().ShouldContain(p =>
            p.Model == "claude-opus-5-5" && p.ValidFrom == new DateOnly(2026, 12, 11)
            && p.CacheReadPerMTok == 0.20m && p.CacheWritePerMTok == 5.00m && p.CacheWriteLongPerMTok == 8.00m);

    [Fact]
    public void BundledPrices_IncludeTheCurrentDefaultClaudeModel() =>
        ModelPriceSeeder.Load().ShouldContain(p => p.Provider == "anthropic" && p.Model == "claude-opus-5-5");
}
