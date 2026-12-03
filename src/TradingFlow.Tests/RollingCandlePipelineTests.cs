using System.Runtime.CompilerServices;
using System.Text.Json;
using TradingFlow.Data.Candles;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Pipeline;

namespace TradingFlow.Tests;

public sealed class RollingCandlePipelineTests
{
    // A late receipt delays every dependent observation identically for native stored series and the reference batch.
    [Fact]
    public async Task NativeSource_DelayedReceiptCarriesThroughSubsequentSnapshots()
    {
        using var fixture = new RollingCandleSeriesStoreTests.OwnedStore();
        var request = Request() with { IndicatorTimeframes = ["5m"], StoreContext = null };
        var reference = await new CandlePipelineEngine().RunAsync(request, new RowsProvider(false, delayed: true), default);
        var actual = await new CandlePipelineEngine().RunAsync(request with { RollingSourceStore = fixture.Store },
            new RowsProvider(false, delayed: true), default);
        var expected = reference.TickerStates["AMD"].SnapshotsByTimeframe["5m"];
        var received = actual.TickerStates["AMD"].SnapshotsByTimeframe["5m"];
        Assert.Equal(expected, received);
        var delayed = RollingCandleSeriesStoreTests.Bar("AMD", 992).Timestamp.AddHours(2);
        Assert.Equal(delayed, received[992].AvailableAtUtc);
        Assert.Equal(delayed, received[993].AvailableAtUtc);
        Assert.Null(received[991].AvailableAtUtc);
    }

    // Native signal sources and derived frames use the identical resampler while retaining fixed-size source windows.
    [Theory]
    [InlineData("15m", false)]
    [InlineData("1h", false)]
    [InlineData("1d", false)]
    [InlineData("15m", true)]
    [InlineData("1h", true)]
    [InlineData("1d", true)]
    public async Task NativeSignalAndResamplingSeries_MatchReferenceWithoutHistoryArrays(string target, bool sparse)
    {
        using var fixture = new RollingCandleSeriesStoreTests.OwnedStore();
        var request = Request() with { DownloadTimeframes = ["5m"], RequiredTimeframes = [target],
            DeriveFromTimeframe = "5m", IndicatorTimeframes = [], StoreContext = null };
        var reference = await new CandlePipelineEngine().RunAsync(request, new RowsProvider(true, sparse: sparse, tradingDatesOnly: true), default);
        var actual = await new CandlePipelineEngine().RunAsync(request with { RollingSourceStore = fixture.Store },
            new RowsProvider(true, sparse: sparse, tradingDatesOnly: true), default);
        Assert.Empty(reference.Failures);
        Assert.Empty(actual.Failures);
        Assert.NotEmpty(reference.TickerStates["AMD"].BarsByTimeframe[target]);
        foreach (var frame in reference.TickerStates["AMD"].BarsByTimeframe)
        {
            var received = actual.TickerStates["AMD"].BarsByTimeframe[frame.Key];
            Assert.IsAssignableFrom<IWindowedCandleSeries>(received);
            Assert.Equal(frame.Value, received);
        }
        Assert.Equal(reference.Metrics, actual.Metrics with {
            MaxReadBufferDepth = reference.Metrics.MaxReadBufferDepth,
            MaxNormalizeInputDepth = reference.Metrics.MaxNormalizeInputDepth,
            MaxIndicatorInputDepth = reference.Metrics.MaxIndicatorInputDepth });
        Assert.True(fixture.Store.PeakCachedBars <= RollingCandleSeriesStore.WindowSize * RollingCandleSeriesStore.MaximumCachedWindows);
    }

    // Compare the ordinary pipeline with disk-backed execution frames through normalization, warmup, dedup, indicators and persisted bytes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecutionOnlySeries_MatchesReferenceStateAndCandleFiles(bool retryPrefix)
    {
        using var fixture = new RollingCandleSeriesStoreTests.OwnedStore();
        var request = Request();
        var genericRoot = Path.Combine(fixture.Root, "generic");
        var rollingRoot = Path.Combine(fixture.Root, "rolling");
        var reference = await new CandlePipelineEngine(new LocalFileCandleStore(genericRoot))
            .RunAsync(request, new RowsProvider(retryPrefix), default);
        var actual = await new CandlePipelineEngine(new LocalFileCandleStore(rollingRoot))
            .RunAsync(request with { ExecutionOnlyTimeframes = ["5m"], RollingExecutionStore = fixture.Store }, new RowsProvider(retryPrefix), default);
        Assert.Empty(reference.Failures);
        Assert.Empty(actual.Failures);
        var expected = reference.TickerStates["AMD"];
        var received = actual.TickerStates["AMD"];
        Assert.IsAssignableFrom<IWindowedCandleSeries>(received.BarsByTimeframe["5m"]);
        Assert.Equal(expected.BarsByTimeframe["5m"], received.BarsByTimeframe["5m"]);
        Assert.Equal(expected.BarsByTimeframe["1d"], received.BarsByTimeframe["1d"]);
        Assert.Equal(expected.BasisByTimeframe.OrderBy(pair => pair.Key), received.BasisByTimeframe.OrderBy(pair => pair.Key));
        Assert.Equal(MarketSourceBasis.FromSeries(received.BarsByTimeframe["5m"]), received.BasisByTimeframe["5m"]);
        Assert.Equal(JsonSerializer.Serialize(expected.SnapshotsByTimeframe), JsonSerializer.Serialize(received.SnapshotsByTimeframe));
        Assert.Equal(reference.Metrics.ReadCount, actual.Metrics.ReadCount);
        Assert.Equal(reference.Metrics.GroupedCount, actual.Metrics.GroupedCount);
        var expectedFiles = Directory.GetFiles(genericRoot, "*.jsonl", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(genericRoot, path), File.ReadAllBytes);
        var actualFiles = Directory.GetFiles(rollingRoot, "*.jsonl", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(rollingRoot, path), File.ReadAllBytes);
        Assert.Equal(expectedFiles.Keys.Order(), actualFiles.Keys.Order());
        Assert.All(expectedFiles, pair => Assert.Equal(pair.Value, actualFiles[pair.Key]));
        Assert.True(fixture.Store.PeakCachedBars <= RollingCandleSeriesStore.WindowSize * RollingCandleSeriesStore.MaximumCachedWindows);
    }

    // Conflicting execution revisions fail the same ticker before either path exposes a usable market state.
    [Fact]
    public async Task ConflictingExecutionRow_PreservesTickerFailure()
    {
        using var fixture = new RollingCandleSeriesStoreTests.OwnedStore();
        var request = Request() with { StoreContext = null };
        var reference = await new CandlePipelineEngine().RunAsync(request, new RowsProvider(false, true), default);
        var actual = await new CandlePipelineEngine().RunAsync(request with { ExecutionOnlyTimeframes = ["5m"], RollingExecutionStore = fixture.Store },
            new RowsProvider(false, true), default);
        Assert.Empty(actual.TickerStates);
        Assert.Equal(reference.Failures["AMD"], actual.Failures["AMD"]);
    }

    // The source-row admission budget remains enforced even when execution rows are held on disk rather than in a global dictionary.
    [Fact]
    public async Task RollingSource_PreservesOriginalUniqueBarBudget()
    {
        using var fixture = new RollingCandleSeriesStoreTests.OwnedStore();
        var request = Request() with { MaxRetainedBars = 50, StoreContext = null,
            ExecutionOnlyTimeframes = ["5m"], RollingExecutionStore = fixture.Store };
        var failure = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => new CandlePipelineEngine().RunAsync(request, new RowsProvider(false), default));
        Assert.Contains("retained-bar budget", failure.Message, StringComparison.Ordinal);
    }

    // Signal/indicator or derivation consumers cannot accidentally enter this execution-only optimization.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RollingRequest_RejectsIndicatorAndDerivationOverlap(bool indicator)
    {
        using var fixture = new RollingCandleSeriesStoreTests.OwnedStore();
        var request = Request() with { ExecutionOnlyTimeframes = ["5m"], RollingExecutionStore = fixture.Store };
        request = indicator ? request with { IndicatorTimeframes = ["1d", "5m"] } : request with { DeriveFromTimeframe = "5m" };
        await Assert.ThrowsAsync<ArgumentException>(() => new CandlePipelineEngine().RunAsync(request, new RowsProvider(false), default));
    }

    // A failed run-owned writer cancels upstream backpressure and propagates its original I/O failure instead of hanging or retrying provider data.
    [Fact]
    public async Task RollingWriterFailure_StopsPipelineWithoutProviderRetryOrHang()
    {
        var request = Request() with { StoreContext = null, ExecutionOnlyTimeframes = ["5m"], RollingExecutionStore = new FailingStore() };
        var failure = await Assert.ThrowsAsync<IOException>(() => new CandlePipelineEngine().RunAsync(request, new RowsProvider(false), default)
            .WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Synthetic rolling source write failure.", failure.Message);
    }

    // Preserve the same admitted dates and warmup source frame on both pipeline paths.
    private static CandlePipelineRequest Request() => new(["AMD"], ["1d", "5m"], ["1d", "5m"], "1d",
        DateTimeOffset.Parse("2026-01-01T00:00:00Z"), DateTimeOffset.Parse("2026-01-10T00:00:00Z"), 16, 2,
        StoreContext: new("backtest", "rolling-parity", "fixture"), MaxRetainedBars: 5000, IndicatorTimeframes: ["1d"]);

    private sealed class RowsProvider(bool retryPrefix, bool conflict = false, bool delayed = false, bool sparse = false,
        bool tradingDatesOnly = false)
        : IMarketDataProvider, IMarketDataCompletenessProvider
    {
        private int calls;
        public bool OmittedSubDailyIntervalsMeanNoQualifyingTrades => sparse;
        // Deliberately interleave/duplicate execution rows and optionally fail a partial batch, exercising ordinary retry semantics without a provider network.
        public async IAsyncEnumerable<OhlcvBar> GetBarsAsync(IReadOnlyCollection<string> tickers, IReadOnlyCollection<string> timeframes,
            DateTimeOffset start, DateTimeOffset end, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            var call = Interlocked.Increment(ref calls);
            // Jan 2 and Jan 5–9 are full US equity sessions, with 78 five-minute bars each.
            var sessionDays = new[] { 2, 5, 6, 7, 8, 9 };
            var count = tradingDatesOnly ? sessionDays.Length * 78 : 1025;
            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (sparse && index == 34) continue;
                var ordinal = count - 1 - index;
                var bar = RollingCandleSeriesStoreTests.Bar("AMD", ordinal);
                if (tradingDatesOnly)
                    bar = bar with { Timestamp = new DateTimeOffset(2026, 1, sessionDays[ordinal / 78],
                        14, 30, 0, TimeSpan.Zero).AddMinutes(5 * (ordinal % 78)) };
                if (delayed && index == 32) bar = bar with { KnownAtUtc = bar.Timestamp.AddHours(2) };
                yield return bar;
                if (index % 128 == 0) yield return bar;
                if (retryPrefix && call == 1 && index == 32) throw new IOException("Synthetic partial batch read failure.");
            }
            if (conflict) yield return RollingCandleSeriesStoreTests.Bar("AMD", 0) with { Volume = 101m };
            if (timeframes.Contains("1d"))
                for (var day = 0; day < 8; day++) yield return RollingCandleSeriesStoreTests.Bar("AMD", day * 288) with { Timeframe = "1d" };
        }
    }

    private sealed class FailingStore : IRollingCandleSeriesStore
    {
        // Simulate a disk admission failure before any source record is published for execution.
        public RollingCandleAddResult Add(OhlcvBar bar, CancellationToken cancellationToken) => throw new IOException("Synthetic rolling source write failure.");
        // No series may be exposed after failed admission.
        public IReadOnlyList<OhlcvBar> OpenSeries(string ticker, string timeframe, CancellationToken cancellationToken) => throw new InvalidOperationException("Failed source cannot be opened.");
    }
}
