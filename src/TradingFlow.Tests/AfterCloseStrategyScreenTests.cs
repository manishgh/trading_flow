using TradingFlow.Backtesting;
using TradingFlow.Data.ScreenCaptures;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Universe;
using TradingFlow.Finviz;

namespace TradingFlow.Tests;

/// <summary>
/// Focused Phase 2 verification tests: Finviz Elite v=152 broad snapshot CSV parsing (including Average Volume
/// thousands normalization and HTML rejection), broad-market breadth & strictly-looser pre-filter parity against
/// Alpaca-bar DailyScreen verification, SQLite persistence, and LiveRunner per-strategy candidate isolation.
/// </summary>
public sealed class AfterCloseStrategyScreenTests
{
    [Fact]
    public void ParseBroadSnapshotCsv_ParsesVerifiedV152Columns_NormalizesAvgVolumeThousands_AndRejectsHtml()
    {
        const string csv = """
            "Ticker","Company","Sector","Market Cap","Performance (Quarter)","Performance (Half Year)","Performance (Year)","Average True Range","Volatility (Week)","Volatility (Month)","20-Day Simple Moving Average","50-Day Simple Moving Average","200-Day Simple Moving Average","52-Week High","52-Week Low","Average Volume","Relative Volume","Price","Volume"
            "AAPL","Apple Inc","Technology",4921323.22,1.67%,16.32%,21.80%,7.35,1.99%,1.93%,-3.34%,-2.12%,9.61%,-6.15%,39.12%,42565.00,0.97,338.65,41329068
            "TINY","Tiny Corp","Health Care",-, -5.00%, -, -,0.20,8.50%,7.10%,-1.00%,-4.00%,-12.00%,-40.00%,10.00%,500.00,1.20,10.00,400000
            """;

        var rows = FinvizClient.ParseBroadSnapshotCsv(csv);
        Assert.Equal(2, rows.Count);

        var aapl = rows[0];
        Assert.Equal("AAPL", aapl.Ticker);
        Assert.Equal(4921323.22m, aapl.MarketCapMillions);
        Assert.Equal(338.65m, aapl.Price);
        Assert.Equal(42_565_000m, aapl.AverageVolumeShares); // 42565.00 thousands -> 42,565,000 raw shares
        Assert.Equal(338.65m * 42_565_000m, aapl.AverageDollarVolume);
        Assert.Equal(-2.12m, aapl.Sma50Pct);
        Assert.Equal(9.61m, aapl.Sma200Pct);
        Assert.Equal(-6.15m, aapl.High52WPct);
        Assert.Equal(39.12m, aapl.Low52WPct);
        Assert.NotNull(aapl.RsProxyScore);

        var tiny = rows[1];
        Assert.Null(tiny.MarketCapMillions);
        Assert.Equal(500_000m, tiny.AverageVolumeShares);
        Assert.Null(tiny.RsProxyScore);

        Assert.Throws<InvalidDataException>(() => FinvizClient.ParseBroadSnapshotCsv("<!DOCTYPE html><html></html>"));
    }

    [Fact]
    public void AfterCloseScreenEvaluator_ComputesBreadth_AppliesLooserPreFilter_AndVerifiesOnAlpacaBars()
    {
        var repoRoot = TestRepository.FindRoot();
        var catalog = StrategyScreeningCatalog.Load(Path.Combine(repoRoot, "configs", "paper", "strategy-screening-profiles.json"));
        Assert.Equal(4, catalog.Profiles.Count);
        Assert.All(catalog.Profiles, p => Assert.True(p.FinvizPreFilter.MinMarketCapMillions >= 10_000m,
            $"Profile '{p.ProfileId}' must enforce $10B+ minimum market cap."));

        var targetSession = new DateOnly(2026, 12, 14);
        // 4 broad liquid stocks: 2 above SMA50 (50% breadth), 1 top RS high-beta Stage-2 leader ("LEAD"), 1 stable blue-chip ("STBL"),
        // 1 high-beta non-stage2 name ("BETA"), 1 downtrending name ("BEAR").
        var broadRows = new[]
        {
            new BroadSnapshotCandidate("LEAD", 50_000m, 120m, 220_000_000m, 4.0m, +8m, +25m, -3m, +80m, 0.75m),
            new BroadSnapshotCandidate("STBL", 80_000m, 90m,  250_000_000m, 2.0m, +2m, +10m, -6m, +20m, 0.15m),
            new BroadSnapshotCandidate("BETA", 10_000m, 45m,   60_000_000m, 9.5m, -3m, +5m,  -15m, +40m, 0.30m),
            new BroadSnapshotCandidate("BEAR", 60_000m, 70m,  120_000_000m, 3.0m, -10m, -18m, -35m, +5m, -0.25m)
        };

        var breadth = AfterCloseScreenEvaluator.ComputeBroadMarketBreadth(broadRows, targetSession, catalog.BreadthBase);
        Assert.Equal(4, breadth.LiquidCount);
        Assert.Equal(2, breadth.AboveSma50Count);
        Assert.Equal(50.00m, breadth.PctAboveSma50);

        var stage2Profile = catalog.FindProfileForStrategy("technical.minervini-vcp", "1.0.0")!;
        var stableProfile = catalog.FindProfileForStrategy("technical.rubber-band-reclaim", "2.0.0")!;

        var stage2Pre = AfterCloseScreenEvaluator.ApplyFinvizPreFilter(broadRows, catalog.BreadthBase, stage2Profile.FinvizPreFilter);
        Assert.Contains(stage2Pre, c => c.Ticker == "LEAD");
        Assert.DoesNotContain(stage2Pre, c => c.Ticker == "BEAR");

        var stablePre = AfterCloseScreenEvaluator.ApplyFinvizPreFilter(broadRows, catalog.BreadthBase, stableProfile.FinvizPreFilter);
        Assert.Contains(stablePre, c => c.Ticker == "STBL");
        Assert.DoesNotContain(stablePre, c => c.Ticker == "BETA"); // Rejected by maxWeeklyVolatilityPct = 5.0%

        // Authoritative Alpaca bar verification enforces strategy-specific beta/ADR separation:
        // LEAD (4.0% ADR) passes high-beta Stage-2 RS-80 and is rejected by Stable Blue-Chip (<=3.5% ADR);
        // STBL (2.0% ADR) passes Stable Blue-Chip and is rejected by high-beta Stage-2 (>=3.0% ADR);
        // SHORT_HIST has only 100 bars and fails closed.
        var alpacaBars = new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.OrdinalIgnoreCase)
        {
            ["LEAD"] = BuildLinearBars("LEAD", 50m, 0.40m, 0.040m, 260, 2_000_000m),
            ["STBL"] = BuildLinearBars("STBL", 80m, 0.10m, 0.020m, 260, 2_500_000m),
            ["SHORT_HIST"] = BuildLinearBars("SHORT_HIST", 50m, 0.40m, 0.040m, 100, 2_000_000m)
        };

        var verifiedStage2 = AfterCloseScreenEvaluator.VerifyOnAlpacaBars(
            stage2Profile.AlpacaScreen,
            ["LEAD", "STBL", "SHORT_HIST"],
            alpacaBars,
            broadMarketRsFloor: 0.10m);
        Assert.Single(verifiedStage2);
        Assert.Equal("LEAD", verifiedStage2[0].Ticker);

        // High broad-market RS floor filters out LEAD cleanly (proves RS percentile floor works).
        var verifiedHighFloor = AfterCloseScreenEvaluator.VerifyOnAlpacaBars(
            stage2Profile.AlpacaScreen,
            ["LEAD"],
            alpacaBars,
            broadMarketRsFloor: 9.99m);
        Assert.Empty(verifiedHighFloor);

        var verifiedStable = AfterCloseScreenEvaluator.VerifyOnAlpacaBars(
            stableProfile.AlpacaScreen,
            ["LEAD", "STBL", "SHORT_HIST"],
            alpacaBars);
        Assert.Single(verifiedStable);
        Assert.Equal("STBL", verifiedStable[0].Ticker);
    }

    [Fact]
    public async Task SqliteAfterCloseScreenStore_RoundTripsSnapshot_AndLiveRunnerIsolatesPerStrategy()
    {
        var tempDb = Path.Combine(Path.GetTempPath(), $"tf-afterclose-{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteAfterCloseScreenStore(tempDb);
            var targetSession = new DateOnly(2026, 12, 14);
            var snapshot = new SealedAfterCloseScreen(
                RunId: Guid.NewGuid(),
                TargetSessionDate: targetSession,
                CapturedAtUtc: new DateTimeOffset(2026, 12, 13, 21, 20, 0, TimeSpan.Zero),
                Status: "succeeded",
                FailureReason: null,
                FinvizArchiveRef: "raw-archive:test123",
                FinvizPayloadSha256: "abc123",
                FinvizTotalRows: 2050,
                Breadth: new MarketBreadthObservation(targetSession, 1900, 1140, 60.0m, 420, 22.11m),
                Profiles:
                [
                    new ProfileScreenOutcome(
                        "stage2-rs80-leaders",
                        ["technical.minervini-vcp", "technical.ema21-trend-pullback"],
                        250,
                        1,
                        [new RankedScreenCandidate("NVDA", 1, 1.42m)]),
                    new ProfileScreenOutcome(
                        "stable-largecap-adr45",
                        ["technical.rubber-band-reclaim"],
                        300,
                        1,
                        [new RankedScreenCandidate("MSFT", 1, 9_500_000_000m)])
                ]);

            await store.SaveAsync(snapshot);
            var reloaded = await store.LoadForSessionAsync(targetSession);
            Assert.NotNull(reloaded);
            Assert.Equal(snapshot.RunId, reloaded!.RunId);
            Assert.Equal(60.0m, reloaded.Breadth!.PctAboveSma50);
            Assert.Equal(["MSFT", "NVDA"], reloaded.AllVerifiedTickers());

            // Verify per-strategy isolation in LiveRunner.GetAfterCloseStrategyScreenRejection.
            var runner = new LiveRunner(
                new NullProvider(), null, null, null, null, null, null, null,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<LiveRunner>.Instance,
                afterCloseScreens: store);
            var repoRoot = TestRepository.FindRoot();
            var reader = new SimpleYamlReader();
            var vcpStrategy = reader.ReadStrategy(Path.Combine(repoRoot, "configs", "backtest", "strategies", "minervini-vcp.bt-v1.yaml"))
                with { StrategyId = "technical.minervini-vcp" };
            var rbStrategy = reader.ReadStrategy(Path.Combine(repoRoot, "configs", "backtest", "strategies", "rubber-band-reclaim.bt-v2.yaml"))
                with { StrategyId = "technical.rubber-band-reclaim" };

            var baseRun = reader.ReadBacktestRun(Path.Combine(repoRoot, "configs", "paper", "swing-core-paper-v1.yaml"));
            var optedInRun = baseRun with { Universe = new UniverseConfig("resolved_snapshot", [], 0m, 0m, 0, null, null, ResolvedSource: LiveRunner.AfterCloseStrategyScreenSource) };
            var wishlistRun = baseRun with { Universe = new UniverseConfig("resolved_snapshot", [], 0m, 0m, 0, null, null, ResolvedSource: "wishlist") };

            // VCP accepts NVDA and rejects MSFT (belongs only to Rubber-Band's screen!).
            Assert.Null(runner.GetAfterCloseStrategyScreenRejection(optedInRun, vcpStrategy, "NVDA", reloaded));
            Assert.Equal(LiveRunner.StrategyScreenNotEligibleReason, runner.GetAfterCloseStrategyScreenRejection(optedInRun, vcpStrategy, "MSFT", reloaded));

            // Rubber-Band accepts MSFT and rejects NVDA!
            Assert.Null(runner.GetAfterCloseStrategyScreenRejection(optedInRun, rbStrategy, "MSFT", reloaded));
            Assert.Equal(LiveRunner.StrategyScreenNotEligibleReason, runner.GetAfterCloseStrategyScreenRejection(optedInRun, rbStrategy, "NVDA", reloaded));

            // Missing snapshot fails closed for opted-in runs, but never blocks wishlist runs.
            Assert.Equal(LiveRunner.StrategyScreenUnavailableReason, runner.GetAfterCloseStrategyScreenRejection(optedInRun, vcpStrategy, "NVDA", null));
            Assert.Null(runner.GetAfterCloseStrategyScreenRejection(wishlistRun, vcpStrategy, "MSFT", null));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(tempDb)) File.Delete(tempDb);
        }
    }

    // Builds synthetic daily bars for deterministic Alpaca-side verification tests.
    private static OhlcvBar[] BuildLinearBars(string ticker, decimal startPrice, decimal dailyStep, decimal rangePct, int count, decimal volume)
    {
        var bars = new OhlcvBar[count];
        var day = new DateOnly(2025, 1, 2);
        for (var i = 0; i < count; i++)
        {
            var close = Math.Max(1m, startPrice + i * dailyStep);
            var half = close * (rangePct / 2m);
            bars[i] = new OhlcvBar(ticker, new DateTimeOffset(day.AddDays(i).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), "1d", close, close + half, Math.Max(0.5m, close - half), close, volume);
        }
        return bars;
    }

    private sealed class NullProvider : TradingFlow.Engine.Abstractions.IMarketDataProvider
    {
        public async IAsyncEnumerable<OhlcvBar> GetBarsAsync(
            IReadOnlyCollection<string> tickers,
            IReadOnlyCollection<string> timeframes,
            DateTimeOffset start,
            DateTimeOffset end,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
