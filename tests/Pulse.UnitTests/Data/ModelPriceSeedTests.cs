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
    public void BundledPrices_IncludeTheCurrentDefaultClaudeModel() =>
        ModelPriceSeeder.Load().ShouldContain(p => p.Provider == "anthropic" && p.Model == "claude-opus-5-5");
}
