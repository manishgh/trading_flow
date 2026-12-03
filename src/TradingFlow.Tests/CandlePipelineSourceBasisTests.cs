using System.Runtime.CompilerServices;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Pipeline;

namespace TradingFlow.Tests;

public sealed class CandlePipelineSourceBasisTests
{
    // Identical received candles do not prove identical seed periods; preserve the actual request prefix even when it was empty.
    [Fact]
    public async Task CanonicalSource_SeparatesDifferentRequestedPrefixesWithIdenticalRows()
    {
        var start = new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);
        var bars = Enumerable.Range(0, 3).Select(index => new OhlcvBar("AMD", start.AddMinutes(index * 5),
            "5m", 10m, 12m, 9m, 11m, 100m, "sip", "raw")).ToArray();
        var request = new CandlePipelineRequest(["AMD"], ["5m"], ["5m"], "5m", start,
            start.AddMinutes(15), 4, 2, MaxRetainedBars: 4, IndicatorTimeframes: []);
        var first = await new CandlePipelineEngine().RunAsync(request, new Provider(bars), default);
        var earlier = await new CandlePipelineEngine().RunAsync(request with { Start = start.AddMinutes(-5) }, new Provider(bars), default);
        Assert.Empty(first.Failures);
        Assert.Empty(earlier.Failures);
        Assert.Equal(first.TickerStates["AMD"].BarsByTimeframe["5m"], earlier.TickerStates["AMD"].BarsByTimeframe["5m"]);
        Assert.NotEqual(first.TickerStates["AMD"].SourceByTimeframe["5m"], earlier.TickerStates["AMD"].SourceByTimeframe["5m"]);
    }

    // Unique provider admission and derived output carry their actual whole-series dimensions through ordinary normalization and resampling.
    [Fact]
    public async Task CanonicalAdmission_PreservesMixedFactsForProviderAndDerivedSeries()
    {
        var start = new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);
        var bars = Enumerable.Range(0, 6).Select(index => new OhlcvBar("AMD", start.AddMinutes(index * 5),
            "5m", 10m, 12m, 9m, 11m, 100m, index < 3 ? " SIP " : "iex", " RAW ")).ToArray();
        var request = new CandlePipelineRequest(["AMD"], ["5m"], ["5m", "15m"], "5m", start,
            start.AddMinutes(30), 4, 2, MaxRetainedBars: 8, IndicatorTimeframes: []);
        var result = await new CandlePipelineEngine().RunAsync(request, new Provider([.. bars.Reverse(), bars[0]]), default);
        Assert.Empty(result.Failures);
        var state = result.TickerStates["AMD"];
        Assert.Equal(6, state.BarsByTimeframe["5m"].Count);
        Assert.Equal(2, state.BarsByTimeframe["15m"].Count);
        Assert.Equal(new CanonicalCandleSeriesSource("5m", request.Start, request.End, false), state.SourceByTimeframe["5m"]);
        Assert.Equal(new CanonicalCandleSeriesSource("5m", request.Start, request.End, true), state.SourceByTimeframe["15m"]);
        foreach (var frame in new[] { "5m", "15m" })
        {
            Assert.Equal(MarketSourceBasis.FromSeries(state.BarsByTimeframe[frame]), state.BasisByTimeframe[frame]);
            Assert.True(state.BasisByTimeframe[frame].HasMixedFeeds);
            Assert.False(state.BasisByTimeframe[frame].HasMixedAdjustments);
            Assert.Equal("raw", state.BasisByTimeframe[frame].AdjustmentPolicy);
        }
        Assert.Equal(6, result.Metrics.GroupedCount);
    }

    private sealed class Provider(IReadOnlyList<OhlcvBar> rows) : IMarketDataProvider
    {
        // Emit deterministic source rows without provider I/O, including duplicate and out-of-order deliveries.
        public async IAsyncEnumerable<OhlcvBar> GetBarsAsync(IReadOnlyCollection<string> tickers,
            IReadOnlyCollection<string> timeframes, DateTimeOffset start, DateTimeOffset end,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            foreach (var row in rows) { cancellationToken.ThrowIfCancellationRequested(); yield return row; }
        }
    }
}
