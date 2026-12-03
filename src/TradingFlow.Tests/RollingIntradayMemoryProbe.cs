using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed partial class IntradayBacktestIntegrationTests
{
    // A sealed synthetic ordinary-runner entry point: varying sessions keeps two tradable stocks and one SPY dependency.
    public static async Task<RollingSwingMemoryProof> RunMemoryProofAsync(int symbols, bool referenceInputs, string logicalRoot,
        int sessions = 300, bool newsAndDependencies = true)
    {
        if (symbols != 2 || sessions is < 30 or > 3000 || !newsAndDependencies)
            throw new ArgumentOutOfRangeException(nameof(symbols), "Intraday proof requires two synthetic stocks, one benchmark and 30-3000 sessions.");
        var root = Path.Combine(Path.GetTempPath(), "tf-orb-memory-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var reader = new SimpleYamlReader();
            var artifacts = RetiredStrategyFixtures.SetAsideEnabledCatalog(root, reader);
            var path = RetiredStrategyFixtures.Strategy("opening-range-breakout.bt-v3.yaml");
            var runtime = new StrategyRunArtifactValidator(reader, artifacts).ReadAndValidateRuntimeArtifact(path, StrategySelectionMode.Backtest);
            var profile = reader.ReadBacktestRun(Path.Combine(TestRepository.FindRoot(), "configs", "backtest", "swing-backtest-profile.yaml"));
            var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
            var dates = SyntheticIntradayProvider.SessionDates(sessions);
            var start = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(dates[20].ToDateTime(new TimeOnly(9, 30)), zone));
            var end = DateTimeOffset.Parse("2026-10-01T20:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
            var resolved = BacktestExecutionProfileResolver.Resolve(profile, [runtime.Definition]);
            var run = resolved with
            {
                RunName = "synthetic-intraday-memory-" + sessions, Provider = "synthetic-intraday", CachePolicy = "bypass",
                TimeWindow = new("fixed", 1, start, end, 60), Tickers = ["ABC", "XYZ"], Strategies = [path],
                RawRoot = Path.Combine(root, "raw"), NormalizedRoot = Path.Combine(root, "normalized"), ResultsRoot = Path.Combine(root, "results"),
                Universe = UniverseConfig.StaticUniverse with { Mode = UniverseConfig.ResolvedSnapshotMode,
                    ResolvedSource = "synthetic_fixture", SelectedSourceTickers = ["ABC", "XYZ"], ResolvedAtUtc = start },
                Portfolio = profile.Portfolio with { MaxConcurrentPositions = 1, PreventOverlappingTickerPositions = true },
                Validation = profile.Validation with { Benchmark = new(true, "SPY") },
                Engine = resolved.Engine with { MaxRetainedReplayBars = 2_000_000, MaxRetainedCandidates = 1_000_000, TickerTimeoutSeconds = 120 },
                Artifacts = new("full")
            };
            var provider = new SyntheticIntradayProvider(run.RawRoot, outwardRounding: false, sessionCount: sessions);
            var calendar = await provider.LoadMarketSessionSchedulesAsync(dates[0].AddDays(-10), dates[^1], default);
            run = BacktestSessionContextResolver.IncludeCompletedSessions(run, start, calendar, zone, 20);
            var logical = run with { RawRoot = Path.Combine(logicalRoot, "raw"), NormalizedRoot = Path.Combine(logicalRoot, "normalized"),
                ResultsRoot = Path.Combine(logicalRoot, "results") };
            var result = await new BacktestRunner(reader, artifacts, marketDataProviderFactory: _ => provider,
                dataProviders: BacktestMatrixFixture.SyntheticOnlyProviders(), logicalReplayConfiguration: logical)
                { UseReferenceExecutionInputs = referenceInputs }
                .RunAsync(run, [runtime.Definition], start, Path.Combine(root, "proof", "result.json"), default);
            if (!result.EconomicResultsComplete || result.CompletedTrades.Count == 0 || result.PortfolioState is not { Fills.Count: > 0 })
                throw new InvalidDataException("Synthetic intraday memory proof needs complete nonzero trades and fills: " +
                    System.Text.Json.JsonSerializer.Serialize(new { result.CandidateTradeCount, result.AcceptedTradeCount, result.EconomicResultsComplete, result.Validation }));
            var rolling = Directory.GetFiles(root, "rolling-input-*.sqlite", SearchOption.AllDirectories).Length > 0;
            if (rolling == referenceInputs) throw new InvalidDataException("Intraday proof source store did not match its requested mode.");
            return new(symbols, sessions, sessions, 1, 1, false, referenceInputs, provider.FineRowsRead,
                Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Sum(item => new FileInfo(item).Length),
                result.CompletedTrades.Count, result.PortfolioState.Fills.Count,
                EvidenceCanonicalJson.ComputeSha256(result.CompletedTrades), EvidenceCanonicalJson.ComputeSha256(result.PortfolioState.Fills),
                rolling, result.CompletedTrades, result.PortfolioState.Fills) { CandidateTrades = result.CandidateTradeCount };
        }
        finally
        {
            if (!String.Equals(Path.GetDirectoryName(Path.GetFullPath(root)), Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Intraday fixture cleanup escaped its owned temporary root.");
            if (Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0) Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    public async Task NormalIntradayRunner_TimeHorizonHasNonzeroTradeAndBenchmarkParity(int sessions)
    {
        var logical = Path.Combine(Path.GetTempPath(), "tf-orb-memory-logical-" + Guid.NewGuid().ToString("N"));
        var reference = await RunMemoryProofAsync(2, true, logical, sessions);
        var rolling = await RunMemoryProofAsync(2, false, logical, sessions);
        Assert.Equal(reference.FineSourceRows, rolling.FineSourceRows);
        Assert.Equal(sessions * 78L * 3, reference.FineSourceRows);
        Assert.Equal(reference.TradesSha256, rolling.TradesSha256);
        Assert.Equal(reference.FillsSha256, rolling.FillsSha256);
    }
}
