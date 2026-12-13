using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingFlow.Alpaca;
using TradingFlow.Backtesting;
using TradingFlow.Cli;
using TradingFlow.Data.Evidence;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Universe;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed class PreparedReplayOfflineInputsTests
{
    private static readonly DateTimeOffset OrbOpen = new(2026, 10, 1, 13, 30, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    /// <summary>A continuous-session diagnostic can read its CSV under cache-only policy without an exchange calendar.</summary>
    [Fact]
    public async Task UnpreparedCacheOnlyCsv_RunsWithoutAuthoritativeCalendar()
    {
        using var fixture = new OwnedAlpacaTestArchive();
        var reader = new SimpleYamlReader();
        var baseline = StrategyDecisionKernelTests.CreateRequest().Strategy;
        var strategy = baseline with
        {
            Regime = null,
            Session = baseline.Session with { ExchangeTimezone = "UTC", IsContinuousMarket = true }
        };
        var start = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var run = Profile(reader, fixture.Root);
        run = run with
        {
            RunName = "synthetic-cache-only-csv", Provider = "csv", CachePolicy = "cache_only", Tickers = ["FPS"],
            Intervals = ["1d"], DerivedTimeframes = new("1d"),
            TimeWindow = new("fixed", 5, start, start.AddDays(5), 420),
            Validation = run.Validation with { Benchmark = run.Validation.Benchmark with { Enabled = false } },
            News = run.News with { Enabled = false }
        };
        var symbolRoot = Path.Combine(run.NormalizedRoot, "FPS");
        Directory.CreateDirectory(symbolRoot);
        var candles = Path.Combine(symbolRoot, "bars_1d.csv");
        var rows = Enumerable.Range(-420, 425)
            .Select(day => $"FPS,{start.AddDays(day):O},100,102,99,101,1000000");
        await File.WriteAllLinesAsync(candles, ["ticker,timestamp,open,high,low,close,volume", .. rows]);
        var originalCandles = await File.ReadAllBytesAsync(candles);
        var output = Path.Combine(run.ResultsRoot, "book.json");
        using var transport = new ThrowingReplayTransport();
        var runner = new BacktestRunner(reader, ReplayCatalog(reader), dataProviders: Providers(transport.CreateClient));
        var result = await runner.RunAsync(run, [strategy], start, output, default);

        Assert.Null(result.PreparedMarketData);
        Assert.True(result.ProcessedBarCount > 0);
        Assert.True(File.Exists(output));
        Assert.Equal(originalCandles, await File.ReadAllBytesAsync(candles));
        AssertOffline(transport, run, []);
    }

    /// <summary>An FPS-like candle hole stays unresolved when the exact SIP trade archive was never captured.</summary>
    [Theory]
    [InlineData("use_cache")]
    [InlineData("cache_only")]
    public async Task PreparedAlpacaOrb_MissingSipTradeWindowNeverConstructsClient(string policy)
    {
        using var fixture = new OwnedAlpacaTestArchive();
        Directory.CreateDirectory(fixture.Root);
        var reader = new SimpleYamlReader();
        var catalog = RetiredStrategyFixtures.SetAsideEnabledCatalog(fixture.Root, reader);
        var strategyPath = RetiredStrategyFixtures.Strategy("opening-range-breakout.bt-v3.yaml");
        var strategy = new StrategyRunArtifactValidator(reader, catalog)
            .ReadAndValidateRuntimeArtifact(strategyPath, StrategySelectionMode.Backtest).Definition;
        var gap = OrbOpen.AddMinutes(90);
        var run = BacktestExecutionProfileResolver.Resolve(Profile(reader, fixture.Root), [strategy]) with
        {
            RunName = "synthetic-offline-orb", Tickers = ["FPS"], Strategies = [strategyPath],
            TimeWindow = new("fixed", 1, OrbOpen, OrbOpen.AddHours(6.5), 1)
        };
        var source = new IntradayBacktestIntegrationTests.SyntheticIntradayProvider(run.RawRoot, outwardRounding: false)
        { OmitBarAt = gap };
        var calendar = await source.LoadMarketSessionSchedulesAsync(new(2026, 8, 1), new(2026, 10, 1), default);
        run = BacktestSessionContextResolver.IncludeCompletedSessions(run, OrbOpen, calendar, NewYork, 20);

        // Only fixture capture can serve these synthetic bars and calendar. Replay has a different throwing transport.
        using var capture = new SyntheticAlpacaCapture(source);
        using var client = new HttpClient(capture, disposeHandler: false);
        var reference = await WriteRequestAsync(fixture.Root, "capture", run, strategy);
        using (await new PreparedMarketDataService(Providers(() => client)).PrepareAsync(reference, null, default)) { }
        Assert.True(capture.Calls >= 2);
        if (policy == "cache_only")
        {
            run = run with { CachePolicy = policy };
            reference = await WriteRequestAsync(fixture.Root, "replay", run, strategy);
        }

        var originalArchives = ArchiveHashes(run.RawRoot);
        using var transport = new ThrowingReplayTransport();
        var runner = new BacktestRunner(reader, catalog, dataProviders: Providers(transport.CreateClient));
        var result = await runner.RunAsync(run, [strategy], OrbOpen, Path.Combine(run.ResultsRoot, "book.json"),
            default, preparedDataReference: reference);

        Assert.NotNull(result.PreparedMarketData);
        Assert.False(result.EconomicResultsComplete);
        Assert.Empty(result.CompletedTrades);
        var artifact = Path.Combine(run.ResultsRoot, "evidence", $"{run.RunName}-quiet-intervals.json");
        using var evidence = JsonDocument.Parse(await File.ReadAllTextAsync(artifact));
        var missing = Assert.Single(evidence.RootElement.GetProperty("stocks").GetProperty("FPS")
            .GetProperty("unresolvedGapsUtc").EnumerateArray());
        Assert.Equal(gap, missing.GetProperty("startUtc").GetDateTimeOffset());
        Assert.Equal("local_trade_archive_missing", missing.GetProperty("reason").GetString());
        Assert.False(Directory.Exists(Path.Combine(run.RawRoot, "sip-interval-trades")));
        AssertOffline(transport, run, originalArchives);
    }

    /// <summary>Reads prepared catalog candles but refuses uncached assessments without calling news or FinBERT.</summary>
    [Theory]
    [InlineData("use_cache", "alpaca")]
    [InlineData("use_cache", "finviz")]
    [InlineData("cache_only", "alpaca")]
    [InlineData("cache_only", "finviz")]
    public async Task PreparedEvidenceCatalogSwing_MissingNewsReportsOriginalCachePath(string policy, string newsProvider)
    {
        using var fixture = new SyntheticEvidenceCatalog();
        var (source, config) = await fixture.ProviderAsync(new string('a', 64));
        var reader = new SimpleYamlReader();
        var catalog = ReplayCatalog(reader);
        var runtime = CreateDerivedSwingRuntime(catalog, stripAllRegime: true);
        var strategy = runtime.Definition;
        var root = Path.GetDirectoryName(fixture.RawRoot)!;
        var run = EvidenceSwingRun(reader, root, config);
        run = run with { Engine = run.Engine with { FailFast = true }, News = run.News with { ProviderName = newsProvider } };
        using var transport = new ThrowingReplayTransport();
        var providers = Providers(transport.CreateClient);
        var reference = await WriteRequestAsync(root, "capture", run, strategy);
        using (await new PreparedMarketDataService(providers, _ => source).PrepareAsync(reference, null, default)) { }
        if (policy == "cache_only")
        {
            run = run with { CachePolicy = policy };
            reference = await WriteRequestAsync(root, "replay", run, strategy);
        }

        var originalArchives = ArchiveHashes(run.RawRoot);
        var runner = new BacktestRunner(reader, catalog, dataProviders: providers, marketDataProviderFactory: _ => source);
        var error = await Assert.ThrowsAsync<FileNotFoundException>(() => runner.RunValidatedAsync(run, [runtime], OrbOpen,
            Path.Combine(run.ResultsRoot, "book.json"), default, preparedDataReference: reference));

        Assert.Contains($"No cached {newsProvider} catalysts cover ABC", error.Message, StringComparison.Ordinal);
        Assert.Contains(run.TimeWindow.Start!.Value.AddDays(-run.TimeWindow.WarmupLookbackDays).ToString("O"), error.Message, StringComparison.Ordinal);
        Assert.Contains(run.TimeWindow.End!.Value.ToString("O"), error.Message, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(run.NormalizedRoot, "20260929-20261002", "ABC"), error.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(error.FileName!, error.Message, StringComparison.Ordinal);
        AssertOffline(transport, run, originalArchives);
    }

    /// <summary>Reopening the committed selection rejects VIX bytes that changed after its original capture.</summary>
    [Fact]
    public async Task CommittedCatalogReplay_RejectsChangedFrozenVixFile()
    {
        using var fixture = new SyntheticEvidenceCatalog();
        var (source, config) = await fixture.ProviderAsync(new string('a', 64));
        var reader = new SimpleYamlReader();
        var strategy = ReadSwingStrategy(reader) with { Regime = new("SPY", RegimeRules.PriceAboveSma, 3,
            VixSeries: RegimeRules.FredVixSeries, VixFullRiskBelow: 20m, VixNoLongsAbove: 30m, VixReducedRiskScale: 0.5m) };
        var root = Path.GetDirectoryName(fixture.RawRoot)!;
        var run = EvidenceSwingRun(reader, root, config);
        var screen = Path.Combine(root, "screen-with-vix");
        Directory.CreateDirectory(screen);
        await File.WriteAllTextAsync(Path.Combine(screen, "eligible.csv"), "session_date,ticker\n2026-09-30,ABC\n");
        using (var http = new HttpClient(new SyntheticFredCapture()))
            await DailyScreenCommand.WriteFrozenVixAsync(RegimeRules.FredVixSeries, screen, new(2026, 10, 1), http,
                OrbOpen, TextWriter.Null, default);
        var sha = await ResearchScreenManifest.PublishAsync(screen, new("daily", "actions", null, "sessions"),
            new DailyScreenRules(5m, DailyScreenPriceBasis.PriorClose, 20),
            null, new(2026, 9, 29), new(2026, 10, 1), "synthetic", null, default);
        run = run with { Universe = run.Universe! with { RankedMembership = new(Path.Combine(screen, ResearchScreenManifest.FileName), sha) } };
        using var transport = new ThrowingReplayTransport();
        var providers = Providers(transport.CreateClient);
        var reference = await WriteRequestAsync(root, "committed-vix", run, strategy);
        using (await new PreparedMarketDataService(providers, _ => source).PrepareAsync(reference, null, default)) { }

        var originalArchives = ArchiveHashes(run.RawRoot);
        await File.AppendAllTextAsync(Path.Combine(screen, ResearchScreenManifest.FredVixFileName), "\n");
        var output = Path.Combine(run.ResultsRoot, "book.json");
        var runner = new BacktestRunner(reader, ReplayCatalog(reader), dataProviders: providers, marketDataProviderFactory: _ => source);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            runner.RunAsync(run, [strategy], OrbOpen, output, default, preparedDataReference: reference));

        Assert.Contains(ResearchScreenManifest.FredVixFileName, error.Message, StringComparison.Ordinal);
        Assert.Contains("screen-with-vix", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(output));
        AssertOffline(transport, run, originalArchives);
    }

    /// <summary>After the market selection is committed, the Nasdaq gate still requires the exact frozen listing dataset.</summary>
    [Fact]
    public async Task CommittedCatalogReplay_ReportsMissingSecurityMasterAtListingLookup()
    {
        using var fixture = new SyntheticEvidenceCatalog();
        var (_, config) = await fixture.ProviderAsync(new string('a', 64));
        var daily = await fixture.BarsAsync("1d", null, Enumerable.Range(0, 109)
            .Select(day => new DateTimeOffset(2026, 6, 15, 4, 0, 0, TimeSpan.Zero).AddDays(day))
            .Where(day => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .SelectMany(day => new[] { "ABC", "SPY", "QQQ" }.Select(ticker =>
                SyntheticEvidenceCatalog.Row(ticker, "1d", day, 100m + day.DayOfYear))).ToArray());
        const string missingDataset = "missing-security-master";
        config = config with { DailyDatasetId = daily.DatasetId, SecurityMasterDatasetId = missingDataset };
        var source = fixture.Provider(config);
        // Create the real read-only lookup's catalog before replay. The bars and calendars are captured below from fixture objects.
        var store = new FileSystemImmutableArtifactStore(new ImmutableArtifactStoreOptions(fixture.ObjectRoot));
        var disk = new SqliteEvidenceCatalog(new(fixture.CatalogPath, EvidenceCatalogOpenMode.BootstrapNew), store);
        try
        {
            Assert.Null(await disk.GetDatasetAsync(missingDataset));
            var reader = new SimpleYamlReader();
            var catalog = ReplayCatalog(reader);
            var runtime = CreateDerivedSwingRuntime(catalog, stripAllRegime: false);
            var run = EvidenceSwingRun(reader, Path.GetDirectoryName(fixture.RawRoot)!, config);
            run = run with { Engine = run.Engine with { FailFast = true } };
            var newsRoot = Path.Combine(run.NormalizedRoot, "20260929-20261002", "ABC");
            Directory.CreateDirectory(newsRoot);
            await File.WriteAllTextAsync(Path.Combine(newsRoot, "catalysts_alpaca_202609280400_202610020400.json"), "[]");
            using var transport = new ThrowingReplayTransport();
            var providers = Providers(transport.CreateClient);
            var reference = await WriteRequestAsync(Path.GetDirectoryName(fixture.RawRoot)!, "committed-listings", run, runtime.Definition);
            using (await new PreparedMarketDataService(providers, _ => source).PrepareAsync(reference, null, default)) { }

            var originalArchives = ArchiveHashes(run.RawRoot);
            var runner = new BacktestRunner(reader, catalog, dataProviders: providers, marketDataProviderFactory: _ => source);
            var output = Path.Combine(run.ResultsRoot, "book.json");
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                runner.RunValidatedAsync(run, [runtime], OrbOpen, output, default, preparedDataReference: reference));

            Assert.Contains($"Frozen dataset {missingDataset}", error.Message, StringComparison.Ordinal);
            Assert.Contains("is not in the evidence catalog", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(output));
            AssertOffline(transport, run, originalArchives);
        }
        finally
        {
            ClearCatalogPool(fixture.CatalogPath, SqliteOpenMode.ReadOnly, SqliteCacheMode.Private);
            ClearCatalogPool(fixture.CatalogPath, SqliteOpenMode.ReadWrite, SqliteCacheMode.Shared);
        }
    }

    /// <summary>Drains only the fixture's production catalog connection pool before Windows removes its database.</summary>
    private static void ClearCatalogPool(string path, SqliteOpenMode mode, SqliteCacheMode cache)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Cache = cache, Pooling = true
        }.ToString());
        SqliteConnection.ClearPool(connection);
    }

    /// <summary>Reports the frozen VIX or listing input missing from the saved plan before collecting evidence.</summary>
    [Theory]
    [InlineData("use_cache", true)]
    [InlineData("cache_only", true)]
    [InlineData("use_cache", false)]
    [InlineData("cache_only", false)]
    public async Task PreparedEvidenceCatalogSwing_MissingRegimeEvidenceNamesRequiredInput(string policy, bool vix)
    {
        using var fixture = new SyntheticEvidenceCatalog();
        var (source, config) = await fixture.ProviderAsync(new string('a', 64));
        var reader = new SimpleYamlReader();
        var strategy = ReadSwingStrategy(reader);
        var root = Path.GetDirectoryName(fixture.RawRoot)!;
        var run = EvidenceSwingRun(reader, root, config) with { CachePolicy = policy };
        var regime = new RegimeRules("SPY", RegimeRules.PriceAboveSma, 3, NasdaqListingBenchmark: vix ? null : "QQQ");
        if (vix)
        {
            regime = regime with { VixSeries = RegimeRules.FredVixSeries, VixFullRiskBelow = 20m, VixNoLongsAbove = 30m,
                VixReducedRiskScale = 0.5m };
            var screen = Path.Combine(root, "screen-without-vix");
            Directory.CreateDirectory(screen);
            await File.WriteAllTextAsync(Path.Combine(screen, "eligible.csv"), "session_date,ticker\n2026-09-30,ABC\n");
            var sha = await ResearchScreenManifest.PublishAsync(screen,
                new("daily", "actions", null, "sessions"), new DailyScreenRules(5m, DailyScreenPriceBasis.PriorClose, 20),
                null, new(2026, 9, 29), new(2026, 10, 1), "synthetic", null, default);
            run = run with { Universe = run.Universe! with { RankedMembership = new(Path.Combine(screen, ResearchScreenManifest.FileName), sha) } };
        }

        var reference = await WriteRequestAsync(root, "missing-regime", run, strategy with { Regime = regime });
        using var transport = new ThrowingReplayTransport();
        var service = new PreparedMarketDataService(Providers(transport.CreateClient), _ => source);
        var originalArchives = ArchiveHashes(run.RawRoot);
        if (vix)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(reference, null, default));
            Assert.Contains("screen-without-vix", error.Message, StringComparison.Ordinal);
            Assert.Contains("--fred-vix", error.Message, StringComparison.Ordinal);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepareAsync(reference, null, default));
            Assert.Contains("providers.evidence_catalog.security_master_dataset", error.Message, StringComparison.Ordinal);
            Assert.Contains("--security-master", error.Message, StringComparison.Ordinal);
        }
        AssertOffline(transport, run, originalArchives);
    }

    /// <summary>Cache-only warmup gives the missing New York date range and cache path without a calendar client.</summary>
    [Fact]
    public async Task CacheOnlyWarmup_MissingCalendarReportsDateRangeAndExpectedPath()
    {
        using var fixture = new OwnedAlpacaTestArchive();
        var reader = new SimpleYamlReader();
        var strategy = reader.ReadStrategy(RetiredStrategyFixtures.Strategy("opening-range-breakout.bt-v3.yaml"));
        var run = BacktestExecutionProfileResolver.Resolve(Profile(reader, fixture.Root), [strategy]) with
        {
            CachePolicy = "cache_only", TimeWindow = new("fixed", 2, OrbOpen, OrbOpen.AddDays(2), 0, 20)
        };
        using var transport = new ThrowingReplayTransport();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => BacktestWarmupResolver.ResolveAsync(run, [strategy],
            OrbOpen, OrbOpen.AddDays(2), Providers(transport.CreateClient), default));

        Assert.Contains("2025-10-01 through 2026-10-01", error.Message, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(run.NormalizedRoot, "_market_sessions", "manifest.json"), error.Message, StringComparison.Ordinal);
        AssertOffline(transport, run, []);
        Assert.False(Directory.Exists(fixture.Root));
    }

    /// <summary>A supplied prepared reference requires captured Finviz membership before warmup or provider access.</summary>
    [Fact]
    public async Task PreparedReference_RejectsUnresolvedFinvizMembershipBeforeWarmup()
    {
        using var fixture = new OwnedAlpacaTestArchive();
        var reader = new SimpleYamlReader();
        var strategy = reader.ReadStrategy(RetiredStrategyFixtures.Strategy("opening-range-breakout.bt-v3.yaml")) with
        { StrategyId = "synthetic.orb.offline-universe" };
        var run = Profile(reader, fixture.Root) with
        {
            TimeWindow = new("fixed", 2, OrbOpen, OrbOpen.AddDays(2), 0, 20),
            Universe = UniverseConfig.StaticUniverse with { Mode = UniverseConfig.HistoricalScreenerMode,
                CandidateSource = UniverseConfig.FinvizCandidateSource }
        };
        using var transport = new ThrowingReplayTransport();
        var runner = new BacktestRunner(reader, RetiredStrategyFixtures.Catalog(reader), dataProviders: Providers(transport.CreateClient));
        var reference = new PreparedMarketDataRequestReference(Path.Combine(fixture.Root, "unused-request.json"), new string('a', 64));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => runner.RunAsync(run, [strategy], OrbOpen,
            Path.Combine(run.ResultsRoot, "book.json"), default, preparedDataReference: reference));

        Assert.Contains("requires a captured universe", error.Message, StringComparison.Ordinal);
        Assert.Contains("Finviz", error.Message, StringComparison.Ordinal);
        AssertOffline(transport, run, []);
        Assert.False(Directory.Exists(fixture.Root));
    }

    /// <summary>Builds a normal configuration without using any repository data roots.</summary>
    private static BacktestRunConfig Profile(SimpleYamlReader reader, string root) => reader.ReadBacktestRun(
        Path.Combine(TestRepository.FindRoot(), "configs", "backtest", "swing-backtest-profile.yaml")) with
    {
        RawRoot = Path.Combine(root, "raw"), NormalizedRoot = Path.Combine(root, "normalized"), ResultsRoot = Path.Combine(root, "results"),
        Universe = UniverseConfig.StaticUniverse with { Mode = UniverseConfig.ResolvedSnapshotMode, ResolvedSource = "synthetic_fixture",
            SelectedSourceTickers = ["FPS"], ResolvedAtUtc = OrbOpen }
    };

    /// <summary>Uses the synthetic evidence catalog's exact data dates with the ordinary swing runner.</summary>
    private static BacktestRunConfig EvidenceSwingRun(SimpleYamlReader reader, string root, EvidenceCatalogProviderConfig source)
    {
        var run = Profile(reader, root);
        return run with
        {
            RunName = "synthetic-offline-swing", Provider = "evidence_catalog", Intervals = ["1d", "5m"],
            DerivedTimeframes = new("5m"), Tickers = ["ABC"], Strategies = [],
            TimeWindow = new("fixed", 3, new DateTimeOffset(2026, 9, 29, 4, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 10, 2, 4, 0, 0, TimeSpan.Zero), 1),
            Universe = run.Universe! with { SelectedSourceTickers = ["ABC"] },
            Providers = run.Providers with { EvidenceCatalog = source },
            Validation = run.Validation with { Benchmark = run.Validation.Benchmark with { Enabled = false } }
        };
    }

    /// <summary>Uses an ungated in-memory derivation of post-earnings-drift@1.0.0 so missing assessments are the first input failure.</summary>
    private static StrategyDefinition ReadSwingStrategy(SimpleYamlReader reader) =>
        CreateDerivedSwingRuntime(ReplayCatalog(reader), stripAllRegime: true).Definition;

    /// <summary>Derives an authorized test strategy from post-earnings-drift@1.0.0 with either the full regime gate or VIX sizing stripped.</summary>
    private static AuthorizedRuntimeStrategy CreateDerivedSwingRuntime(StrategyArtifactCatalog catalog, bool stripAllRegime)
    {
        var source = catalog.GetSnapshot().ExecutableArtifacts.Single(item =>
            item.Identity.StrategyId == "technical.post-earnings-drift" &&
            item.Identity.SemanticVersion == "1.0.0");
        var modified = stripAllRegime
            ? source.ResolvedStrategy with { Regime = null }
            : source.ResolvedStrategy with
            {
                Regime = source.ResolvedStrategy.Regime is { } regime
                    ? regime with { VixSeries = null, VixFullRiskBelow = null, VixNoLongsAbove = null, VixReducedRiskScale = null }
                    : null
            };
        var derived = catalog.CreateDerivedArtifact(source, modified, stripAllRegime ? "1.0.0-test-gate-off.1" : "1.0.0-test-spy-qqq.1");
        return new AuthorizedRuntimeStrategy(derived.Identity, StrategySelectionMode.Backtest, derived.ResolvedStrategy, derived.AdmissionProfile);
    }

    /// <summary>Uses the normal artifact catalog without enabling or changing any strategies.</summary>
    private static StrategyArtifactCatalog ReplayCatalog(SimpleYamlReader reader) =>
        new(TestRepository.FindRoot(), Path.Combine(TestRepository.FindRoot(), "configs", "strategy-catalog.json"), reader);

    /// <summary>Publishes the exact request without reading provider data.</summary>
    private static Task<PreparedMarketDataRequestReference> WriteRequestAsync(string root, string id, BacktestRunConfig run,
        StrategyDefinition strategy) => PreparedMarketDataService.WriteRequestAsync(
            new(1, id, run.TimeWindow.End!.Value, [new(run.RunName, run with { Strategies = [] }, [strategy])]),
            Path.Combine(root, id, "request.json"), default);

    /// <summary>Runs normal environment configuration against fixture values without mutating the process environment.</summary>
    private static ConfiguredDataProviders Providers(Func<HttpClient> client) => ConfiguredDataProviders.FromEnvironment(name => name switch
    {
        "ALPACA_KEY_ID" => "fixture-alpaca-key",
        "ALPACA_SECRET_KEY" => "fixture-alpaca-secret",
        "FINVIZ_API_KEY" => "fixture-finviz-token",
        "FINBERT_SENTIMENT_URL" => "https://finbert.invalid/score",
        _ => null
    }, client);

    /// <summary>Captures the relative names and contents of raw files to detect any replay write or replacement.</summary>
    private static string[] ArchiveHashes(string root) => Directory.Exists(root)
        ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => $"{Path.GetRelativePath(root, path)}:{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}").ToArray()
        : [];

    /// <summary>Checks outbound transport and the durable raw directory independently.</summary>
    private static void AssertOffline(ThrowingReplayTransport transport, BacktestRunConfig run, string[] originalArchives)
    {
        Assert.Equal(0, transport.Calls);
        Assert.Equal(0, transport.ClientsCreated);
        Assert.Equal(originalArchives, ArchiveHashes(run.RawRoot));
    }

    /// <summary>Seals one synthetic trade print with the production collector before offline replay begins.</summary>
    internal static async Task SeedTradeArchiveAsync(string rawRoot, string ticker, DateTimeOffset start, IReadOnlyList<string> conditions)
    {
        var end = start.AddMinutes(5);
        var session = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, NewYork).DateTime);
        var directory = Path.Combine(rawRoot, "sip-interval-trades", ticker, $"{start:yyyyMMdd'T'HHmm}-{end:yyyyMMdd'T'HHmm}");
        using var http = new HttpClient(new SyntheticTradeCapture(ticker, start.AddSeconds(20), conditions));
        await new SipExecutionArchiveCollector(http).CollectAsync(new(ticker, "trades",
            start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            session.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), directory, minimumFreeBytes: 0);
    }

    private sealed class SyntheticTradeCapture(string ticker, DateTimeOffset time, IReadOnlyList<string> conditions) : HttpMessageHandler
    {
        /// <summary>Returns a single synthetic page and has no access to another transport.</summary>
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(JsonResponse(request, new
            {
                trades = new Dictionary<string, object[]>
                {
                    [ticker] = [new { t = time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), x = "N", p = 100m, s = 5, c = conditions, i = 1, z = "A" }]
                },
                next_page_token = (string?)null
            }));
    }

    private sealed class SyntheticFredCapture : HttpMessageHandler
    {
        /// <summary>Supplies only fixture FRED bytes before the screen is frozen.</summary>
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request, Content = new StringContent("observation_date,VIXCLS\n2026-09-30,18.4\n")
            });
    }

    private sealed class SyntheticAlpacaCapture(IntradayBacktestIntegrationTests.SyntheticIntradayProvider source) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        /// <summary>Serves only fixture Alpaca bars and dates prior to replay measurement.</summary>
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            var uri = request.RequestUri!;
            var query = uri.Query.TrimStart('?').Split('&').Select(term => term.Split('=', 2))
                .ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]), StringComparer.Ordinal);
            if (uri.AbsolutePath == "/v2/calendar")
            {
                var calendar = await source.LoadMarketSessionSchedulesAsync(DateOnly.Parse(query["start"], CultureInfo.InvariantCulture),
                    DateOnly.Parse(query["end"], CultureInfo.InvariantCulture), token);
                return JsonResponse(request, calendar.Values.Where(day => day.IsTradingDay).Select(day => new
                {
                    date = day.TradeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    open = day.RegularOpen.ToString("HH:mm", CultureInfo.InvariantCulture),
                    close = day.RegularClose.ToString("HH:mm", CultureInfo.InvariantCulture)
                }).ToArray());
            }
            Assert.Equal("/v2/stocks/bars", uri.AbsolutePath);
            Assert.Equal("5Min", query["timeframe"]);
            Assert.Equal("sip", query["feed"]);
            var start = DateTimeOffset.Parse(query["start"], CultureInfo.InvariantCulture);
            var end = DateTimeOffset.Parse(query["end"], CultureInfo.InvariantCulture);
            var ticker = query["symbols"];
            var bars = new List<object>();
            await foreach (var bar in source.GetBarsAsync([ticker], ["5m"], start, end, token))
                bars.Add(new { t = bar.Timestamp.ToString("O"), o = bar.Open, h = bar.High, l = bar.Low, c = bar.Close, v = bar.Volume });
            return JsonResponse(request, new { bars = new Dictionary<string, object[]> { [ticker] = bars.ToArray() }, next_page_token = (string?)null });
        }
    }

    private sealed class ThrowingReplayTransport : HttpMessageHandler
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        private readonly List<HttpClient> clients = [];
        public int ClientsCreated => clients.Count;

        /// <summary>Counts even unsent network clients and traps every call from a configured provider.</summary>
        public HttpClient CreateClient()
        {
            var client = new HttpClient(this, disposeHandler: false);
            clients.Add(client);
            return client;
        }

        /// <summary>Fails any attempt before it can leave the test process.</summary>
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException($"Offline replay attempted HTTP to {request.RequestUri}.");
        }

        /// <summary>Releases only this fixture's clients if a regression constructed any.</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing) foreach (var client in clients) client.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>Returns a fully buffered synthetic response with no network stream attached.</summary>
    private static HttpResponseMessage JsonResponse(HttpRequestMessage request, object value) => new(HttpStatusCode.OK)
    {
        RequestMessage = request, Content = new StringContent(JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json")
    };
}
