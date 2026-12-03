using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Market;

namespace TradingFlow.Tests;

public sealed partial class IntradayPortfolioExecutionTests
{
    // The existing book can borrow its original canonical intervals, retaining receipts, fills, costs and missing-bar semantics without a copy.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BorrowedCanonicalOrbLookup_PreservesReceiptChecksAndExactReplay(bool delayed)
    {
        using var fixture = new RollingCandleSeriesStoreTests.OwnedStore();
        var bars = Bars();
        if (delayed) bars[3] = bars[3] with { KnownAtUtc = Start.AddMinutes(30) };
        foreach (var bar in bars) fixture.Store.Add(bar, default);
        var source = fixture.Store.OpenSeries("X", "5m", default);
        var borrowed = IntradayMarketSeriesView.TryBorrow(new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["X"] = source });
        Assert.NotNull(borrowed);
        var range = borrowed.CompletedRange(Start.AddMinutes(10), Start.AddMinutes(35), TimeSpan.FromMinutes(5));
        Assert.Equal(5, range.Count);
        Assert.Equal(5, range.CountForTicker("X"));
        Assert.Equal(0, fixture.Store.DeserializedBarCount);
        Assert.False(borrowed.TryGetValue(("X", Start.AddMinutes(1)), out _));
        Assert.False(range.TryGetValue(("X", Start.AddMinutes(5)), out _));
        Assert.Equal(0, fixture.Store.DeserializedBarCount);
        Assert.Equal(bars[3], borrowed[("x", bars[3].Timestamp)]);
        Assert.Equal(1, fixture.Store.DeserializedBarCount);
        Assert.Equal(bars.Where(bar => bar.Timestamp >= Start.AddMinutes(10) && bar.Timestamp.AddMinutes(5) <= Start.AddMinutes(35)), range);
        var strategy = Strategy(0.000000001m);
        var candidate = MarketCandidate(bars) with { StrategyId = strategy.StrategyId };
        var request = new IntradayPortfolioReplayRequest(Portfolio(), [strategy], [candidate], bars,
            Sessions(), Start, Start.AddMinutes(45));
        var reference = IntradayPortfolioExecution.Replay(request);
        var actual = IntradayPortfolioExecution.Replay(request with { MarketBars = borrowed });
        Assert.Equal(JsonSerializer.Serialize(reference), JsonSerializer.Serialize(actual));
    }

    // ORB historically checks each interval's receipt itself; a later interval can arrive before an earlier one.
    // Its disk lookup must preserve that behavior, every payload field and the existing single shared book.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RollingOrbLookup_PreservesReceiptChecksAndExactReplay(bool delayed)
    {
        var path = Path.Combine(Path.GetTempPath(), "tf-orb-lookup-" + Guid.NewGuid().ToString("N") + ".sqlite");
        var bars = Bars();
        if (delayed) bars[3] = bars[3] with { KnownAtUtc = Start.AddMinutes(30) };
        var strategy = Strategy(0.000000001m);
        var candidate = MarketCandidate(bars) with { StrategyId = strategy.StrategyId };
        var request = new IntradayPortfolioReplayRequest(Portfolio(), [strategy], [candidate], bars,
            Sessions(), Start, Start.AddMinutes(45));
        try
        {
            using var spool = ExecutionCandleSpool.Write(path, bars, default, requireMonotonicReceipts: false);
            foreach (var bar in bars)
            {
                Assert.True(spool.TryGetValue((bar.Ticker, bar.Timestamp), out var actual));
                Assert.Equal(bar, actual);
                Assert.Equal(bar, spool[(bar.Ticker, bar.Timestamp)]);
            }
            Assert.Null(spool.GetValueOrDefault((bars[0].Ticker, Start.AddDays(-1))));
            var reference = IntradayPortfolioExecution.Replay(request);
            var replacement = IntradayPortfolioExecution.Replay(request with { MarketBars = spool });
            Assert.Equal(JsonSerializer.Serialize(reference), JsonSerializer.Serialize(replacement));
            if (delayed) Assert.Empty(replacement.PortfolioState.Fills);
            else Assert.NotEmpty(replacement.PortfolioState.Fills);
        }
        finally { File.Delete(path); }
    }
}
