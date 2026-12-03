using TradingFlow.Domain.Market;
using TradingFlow.Engine.Indicators;

namespace TradingFlow.Tests;

public sealed class MarketSourceBasisTests
{
    // Normalization and literal source names retain exactly the batch indicator engine's reliability priority.
    [Theory]
    [InlineData(" SIP ", "sip", " RAW ", "raw", "verified_same_feed")]
    [InlineData("", "unspecified", "raw", "raw", "feed_unspecified")]
    [InlineData(" ", "sip", "raw", "raw", "mixed_feed")]
    [InlineData("sip", "iex", "raw", "split", "mixed_feed")]
    [InlineData("sip", "sip", "raw", "split", "mixed_adjustment_policy")]
    [InlineData("iex", "iex", "raw", "split", "unexpected_feed")]
    [InlineData("sip", "sip", "", "unspecified", "adjustment_policy_unspecified")]
    [InlineData("mixed", "mixed", "raw", "raw", "unexpected_feed")]
    public void AdmissionFacts_PreserveWholeSeriesBatchReliabilityFromFirstClose(
        string firstFeed, string lastFeed, string firstAdjustment, string lastAdjustment, string reliability)
    {
        var profile = new MarketEvidenceProfile("basis-fixture", 2, 2, "America/New_York",
            operationalRules: MarketEvidenceOperationalRules.Production with { RequiredAdjustmentPolicy = "raw" });
        var bars = Enumerable.Range(0, 220).Select(index => Bar(index) with
        {
            DataFeed = index == 219 ? lastFeed : firstFeed,
            AdjustmentPolicy = index == 219 ? lastAdjustment : firstAdjustment
        }).ToArray();
        var basis = MarketSourceBasis.FromSeries(bars);
        var expected = new IndicatorEngine(profile).Compute(bars);
        var incremental = new CandleCloseIndicators(profile, basis);
        for (var index = 0; index < bars.Length; index++)
        {
            var actual = incremental.Append(bars[index]);
            Assert.Equal(reliability, actual.MarketEvidenceReliability);
            Assert.Equal(expected[index].MarketEvidenceReliability, actual.MarketEvidenceReliability);
            Assert.Equal(expected[index].DataFeed, actual.DataFeed);
            Assert.Equal(expected[index].AdjustmentPolicy, actual.AdjustmentPolicy);
            Assert.Equal(expected[index].RelativeVolume, actual.RelativeVolume);
            Assert.Equal(expected[index].SlotRelativeVolume, actual.SlotRelativeVolume);
            Assert.Equal(expected[index].RelativeVolumeSampleCount, actual.RelativeVolumeSampleCount);
            Assert.Equal(expected[index].SlotRelativeVolumeSampleCount, actual.SlotRelativeVolumeSampleCount);
            Assert.Equal(expected[index].RelativeVolumeCohort, actual.RelativeVolumeCohort);
            Assert.Equal(expected[index].CumulativeSameTimeMedianVolume, actual.CumulativeSameTimeMedianVolume);
            Assert.Equal(expected[index].SlotMedianVolume, actual.SlotMedianVolume);
        }
    }

    // Identical admitted dimensions reuse one small object even across long canonical histories.
    [Fact]
    public void CanonicalBasis_ReusesUnchangedFactsAndDistinguishesLiteralMixed()
    {
        var basis = MarketSourceBasis.FromBar(Bar(0));
        Assert.Same(basis, basis.Observe(Bar(1)));
        Assert.Same(basis, basis.Observe(Bar(1) with { DataFeed = " SIP ", AdjustmentPolicy = " RAW " }));
        var mixed = basis.Observe(Bar(2) with { DataFeed = "iex" });
        Assert.True(mixed.HasMixedFeeds);
        Assert.False(mixed.HasMixedAdjustments);
        Assert.Equal("mixed", mixed.DataFeed);
        Assert.False(MarketSourceBasis.FromBar(Bar(0) with { DataFeed = "mixed" }).HasMixedFeeds);
        Assert.Null(MarketSourceBasis.FromSeries([]));
    }

    // Fixed daily bars avoid provider requests while giving standard indicators enough history to warm up.
    private static OhlcvBar Bar(int index) => new("AMD", new DateTimeOffset(2025, 1, 2, 14, 30, 0, TimeSpan.Zero).AddDays(index),
        "1d", 10m, 15m, 9m, 11m + index / 100m, 100m + index, "sip", "raw");
}
