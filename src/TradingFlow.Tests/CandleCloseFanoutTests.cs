using TradingFlow.Domain.Market;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Pipeline;

namespace TradingFlow.Tests;

public sealed class CandleCloseFanoutTests
{
    // Metadata streams retain exact source instants and same-instant barriers, including repeated propagated receipt times.
    [Fact]
    public async Task MetadataClock_MergesSelectedStreamsOnceAndDisposesReaders()
    {
        var origin = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var reads = new HashSet<string>();
        var disposed = 0;
        var observed = new List<int>();
        await CandleCloseFanout.RunAvailabilityClocksAsync([new("B", "5m", Instants("B", [5, 15])),
            new("A", "5m", Instants("A", [10, 10, 20]))],
            (at, _) => { observed.Add((int)(at - origin).TotalMinutes); return ValueTask.CompletedTask; }, null, default);
        Assert.Equal([5, 10, 15, 20], observed);
        Assert.Equal(2, disposed);

        // Stand in for an owned timestamp cursor that must be opened only once and disposed by the availability merge.
        IEnumerable<DateTimeOffset> Instants(string identity, int[] offsets)
        {
            Assert.True(reads.Add(identity));
            try { foreach (var offset in offsets) yield return origin.AddMinutes(offset); }
            finally { disposed++; }
        }
    }

    // Golden values use the existing pinned library across seeds, session resets, identical prices and batch boundaries.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryCompletedSnapshotEqualsBatchReference(bool flatStart)
    {
        var profile = new MarketEvidenceProfile("fixture", 4, 2, "America/New_York");
        var bars = Enumerable.Range(0, 640).Select(i =>
        {
            var price = flatStart && i < 40 ? 100m : 100m + ((i * 7919) % 97) * 0.01731m;
            var spread = flatStart && i < 40 ? 0m : 0.19m + (i % 7) * 0.02m;
            return new OhlcvBar("AAA", DateTimeOffset.Parse("2026-01-05T14:30:00Z").AddDays(i / 78)
                .AddMinutes(5 * (i % 78)), "5m", price, price + spread, price - spread, price, 100 + i, "sip", "raw");
        }).ToArray();
        var expected = new IndicatorEngine(profile).Compute(bars);
        var incremental = new CandleCloseIndicators(profile);
        int index = 0;
        foreach (var batch in bars.Chunk(31))
            foreach (var bar in batch)
                Assert.Equal(expected[index++], incremental.Append(bar));
    }

    // Multiple subscribers share the same projection object and see all symbols before a portfolio clock advances.
    [Fact]
    public async Task MergesSingleUseSourcesAndAwaitsAllConsumers()
    {
        var time = DateTimeOffset.UnixEpoch;
        var reads = new HashSet<string>();
        var first = new List<CandleFanoutFrame>();
        var second = new List<CandleFanoutFrame>();
        var clocks = new List<int>();
        var calculations = 0;
        IEnumerable<OhlcvBar> Source(string ticker)
        {
            Assert.True(reads.Add(ticker));
            for (var i = 0; i < 3; i++)
                yield return new(ticker, time.AddMinutes(5 * i), "5m", 1, 1, 1, 1, 10);
        }
        await CandleCloseFanout.RunAsync([new("B", "5m", Source("B")), new("A", "5m", Source("A"))],
            [new("5m", "same", (frame, _) => { first.Add(frame); return ValueTask.CompletedTask; }),
             new("5m", "same", async (frame, _) => { await Task.Yield(); second.Add(frame); })],
            (_, _) => { calculations++; return null; }, bar => bar.Timestamp.AddMinutes(5),
            (_, _) => { clocks.Add(second.Count); return ValueTask.CompletedTask; }, default);
        Assert.Equal(6, calculations);
        Assert.Equal(new[] { 2, 4, 6 }, clocks);
        Assert.Equal(new[] { "A", "B", "A", "B", "A", "B" }, first.Select(f => f.Candle.Ticker));
        Assert.All(first.Zip(second), pair => Assert.Same(pair.First, pair.Second));
    }
}
