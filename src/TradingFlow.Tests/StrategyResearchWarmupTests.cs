using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Domain.Market;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed class StrategyResearchWarmupTests
{
    // Every active base and diagnostic variant receives explicit labels bound to its unchanged canonical identity.
    [Fact]
    public void ActiveMetadata_PreservesAllExactStrategyHashes()
    {
        var root = TestRepository.FindRoot();
        var reader = new SimpleYamlReader();
        var catalog = new StrategyArtifactCatalog(root, Path.Combine(root, "configs", "strategy-catalog.json"), reader);
        foreach (var artifact in catalog.GetSnapshot().ExecutableArtifacts)
        {
            var settings = Assert.IsType<StrategyResearchSettings>(artifact.ResolvedStrategy.CatalogResearch);
            if (artifact.ResolvedStrategy.Research is { } declared)
            {
                // Newer strategies declare research settings in YAML as part of their canonical hash.
                Assert.Equal(settings.Horizon, declared.Horizon);
                Assert.Equal(settings.WarmupSessions, declared.WarmupSessions);
                Assert.True(String.IsNullOrEmpty(settings.LegacyContentSha256));
            }
            else
            {
                // Legacy strategies omit YAML research settings and pin their canonical hash via LegacyContentSha256.
                Assert.Equal(artifact.Identity.ContentSha256, settings.LegacyContentSha256);
            }
            var historical = reader.ReadStrategy(catalog.ResolveSourcePath(artifact));
            Assert.Equal(artifact.Identity.ContentSha256, EvidenceCanonicalJson.ComputeSha256(new CanonicalStrategyDocument(
                artifact.Identity.StrategyId, artifact.Identity.SemanticVersion, historical, artifact.AdmissionProfile)));
            Assert.Equal(JsonSerializer.Serialize(historical), JsonSerializer.Serialize(artifact.ResolvedStrategy));
            Assert.Equal(artifact.Identity.StrategyId == "technical.opening-range-breakout" ? "intraday" : "swing", settings.Horizon);
        }
    }

    // Explicit declarations survive generated YAML and become part of a new identity; old YAML has no extra serialized fields.
    [Fact]
    public void NewDeclaration_RoundTripsAndRejectsInvalidHorizonOrIncompleteDeclaration()
    {
        var strategy = NewSimpleStrategy();
        var path = Path.Combine(Path.GetTempPath(), "tf-warmup-" + Guid.NewGuid().ToString("N") + ".yaml");
        try
        {
            File.WriteAllText(path, RunConfigWriter.SerializeStrategyYaml(strategy));
            Assert.Equal(strategy, new SimpleYamlReader().ReadStrategy(path));
            File.WriteAllText(path, RunConfigWriter.SerializeStrategyYaml(strategy).Replace("  warmup_sessions: 30", String.Empty, StringComparison.Ordinal));
            Assert.ThrowsAny<Exception>(() => new SimpleYamlReader().ReadStrategy(path));
            File.WriteAllText(path, RunConfigWriter.SerializeStrategyYaml(strategy));
            File.AppendAllText(path, "\nresearch:\n  horizon: unknown\n  warmup_sessions: 30\n");
            Assert.ThrowsAny<Exception>(() => new SimpleYamlReader().ReadStrategy(path));
        }
        finally { File.Delete(path); }
    }

    // A new simple Bollinger seed can use thirty sessions; width ranking and SPY/QQQ rising-SMA context raise the requirement.
    [Fact]
    public void MinimumSessions_ComposesActualDependenciesAndPreservesLegacySeeds()
    {
        var basic = NewSimpleStrategy();
        Assert.Equal(20, StrategyWarmupRequirements.MinimumSessions(basic));
        Assert.Equal(30, BacktestWarmupResolver.Requirements(Profile(), [basic]).Effective);
        var squeeze = basic with { EntryRules = basic.EntryRules with { BollingerSqueezeLookbackBars = 60 }, Research = new("swing", 80) };
        Assert.Equal(80, StrategyWarmupRequirements.MinimumSessions(squeeze));
        var regime = basic with { Regime = new("SPY", RegimeRules.PriceAboveSma, 50, SmaRisingLookbackBars: 20, NasdaqListingBenchmark: "QQQ"),
            Research = new("swing", 71) };
        Assert.Equal(71, StrategyWarmupRequirements.MinimumSessions(regime));
        Assert.Throws<InvalidOperationException>(() => BacktestWarmupResolver.Requirements(
            Profile() with { TimeWindow = Profile().TimeWindow with { WarmupSessions = 30 } }, [regime]));
        Assert.Equal(260, StrategyWarmupRequirements.MinimumSessions(basic with { Research = null }));
    }

    // Under-minimum input fails before calendar/provider access; a higher override wins without rewriting the strategy.
    [Fact]
    public void Override_ValidatesMinimumAndIsolatesLegacyConfig()
    {
        var legacy = NewSimpleStrategy() with { Research = null };
        var profile = Profile();
        Assert.False(BacktestWarmupResolver.NeedsResolution(profile, [legacy]));
        Assert.True(BacktestWarmupResolver.NeedsResolution(profile, [legacy with { CatalogResearch = new("swing", 350, "exact-legacy") }]));
        Assert.Throws<InvalidOperationException>(() => BacktestWarmupResolver.Requirements(profile with {
            TimeWindow = profile.TimeWindow with { WarmupSessions = 30 } }, [legacy]));
        var higher = profile with { TimeWindow = profile.TimeWindow with { WarmupSessions = 350 } };
        Assert.Equal(350, BacktestWarmupResolver.Requirements(higher, [legacy]).Effective);
        Assert.Null(profile.TimeWindow.WarmupSessions);
        Assert.Null(profile.Engine.Warmup);
        Assert.DoesNotContain("warmupSessions", JsonSerializer.Serialize(profile.TimeWindow), StringComparison.OrdinalIgnoreCase);
        var claimed = profile with { TimeWindow = profile.TimeWindow with { WarmupSessions = 1 },
            Engine = profile.Engine with { IndicatorWarmupBars = 1, Warmup = new(1, 1, 1, 1,
                new DateTimeOffset(2026, 11, 2, 14, 30, 0, TimeSpan.Zero)) } };
        Assert.Throws<InvalidDataException>(() => BacktestWarmupResolver.ValidateFrozen(claimed, [legacy]));
    }

    // Count actual completed regular sessions, preserve early closes/DST, and never use observations after the test boundary as warmup.
    [Fact]
    public void CalendarResolution_ExposesFirstSessionAndRejectsMissingDates()
    {
        var strategy = NewSimpleStrategy();
        var start = new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);
        var schedules = Calendar(new DateOnly(2026, 8, 1), new DateOnly(2026, 11, 10));
        var run = Profile() with { TimeWindow = new("fixed", 10, start, start.AddDays(8), 400, 30) };
        var resolved = BacktestWarmupResolver.ResolveCalendar(run, [strategy], start, start.AddDays(8), schedules);
        Assert.Equal(30, resolved.Engine.Warmup!.EffectiveSessions);
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 14, 30, 0, TimeSpan.Zero), resolved.Engine.Warmup.FirstEligibleSessionUtc);
        Assert.True(resolved.TimeWindow.WarmupLookbackDays < 60);
        Assert.Equal(30, resolved.Engine.IndicatorWarmupBars);
        Assert.Equal(400, run.TimeWindow.WarmupLookbackDays);
        schedules.Remove(new DateOnly(2026, 10, 15));
        Assert.Throws<InvalidOperationException>(() => BacktestWarmupResolver.ResolveCalendar(run, [strategy], start, start.AddDays(8), schedules));
    }

    // Current exact swing seeds retain their full calendar window even when a session count would permit less data.
    [Fact]
    public void LegacyCalendar_KeepsOriginalFourHundredDaysAndHigherWarmupExpands()
    {
        var strategy = NewSimpleStrategy() with { Research = null };
        var start = new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);
        var profile = Profile() with { TimeWindow = new("fixed", 10, start, start.AddDays(8), 400, 260) };
        var schedules = Calendar(new DateOnly(2024, 1, 1), new DateOnly(2026, 11, 10));
        var resolved = BacktestWarmupResolver.ResolveCalendar(profile, [strategy], start, start.AddDays(8), schedules);
        Assert.Equal(400, resolved.TimeWindow.WarmupLookbackDays);
        Assert.Equal(260, resolved.Engine.IndicatorWarmupBars);
    }

    // Intraday indicator bars and completed exchange sessions are different units; twenty ORB context sessions do not invalidate 260 five-minute bars.
    [Fact]
    public void IntradayResolution_DoesNotCompareBarCountToSessionCount()
    {
        var strategy = new SimpleYamlReader().ReadStrategy(RetiredStrategyFixtures.Strategy("opening-range-breakout.bt-v3.yaml"));
        var start = new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);
        var profile = Profile() with { TimeWindow = new("fixed", 10, start, start.AddDays(8), 0, 20) };
        var resolved = BacktestWarmupResolver.ResolveCalendar(profile, [strategy], start, start.AddDays(8),
            Calendar(new DateOnly(2026, 8, 1), new DateOnly(2026, 11, 10)));
        Assert.Equal(20, resolved.Engine.Warmup!.EffectiveSessions);
        Assert.Equal(260, resolved.Engine.IndicatorWarmupBars);
        BacktestWarmupResolver.ValidateFrozen(resolved, [strategy]);
    }

    // Daily ATR over 14 true ranges needs 15 completed daily closes even when RVOL lookback is reduced to 14 sessions.
    [Fact]
    public void OrbMinimumSessions_EnforcesAtrSessionsPlusOne()
    {
        var baseOrb = new SimpleYamlReader().ReadStrategy(Path.Combine(TestRepository.FindRoot(),
            "configs", "backtest", "strategies", "opening-range-breakout.bt-v4.yaml"));
        var reducedRvol = baseOrb with
        {
            Dependencies = new StrategyDependencySettings(null, 14, 10),
            EntryRules = baseOrb.EntryRules with
            {
                OpeningRangeBreakout = baseOrb.EntryRules.OpeningRangeBreakout! with
                {
                    VolumeLookbackSessions = 14,
                    AtrSessions = 14
                }
            }
        };

        Assert.Equal(15, StrategyWarmupRequirements.MinimumSessions(reducedRvol));
    }

    // A 09:30 opening start must retain the first warmup daily bar's local-midnight timestamp on both sides of DST.
    [Theory]
    [InlineData("2026-11-02T14:30:00Z")]
    [InlineData("2026-03-09T13:30:00Z")]
    public void CalendarResolution_OpeningStartIncludesFirstWarmupMidnightAcrossDst(string opening)
    {
        var start = DateTimeOffset.Parse(opening, System.Globalization.CultureInfo.InvariantCulture);
        var strategy = NewSimpleStrategy();
        var date = DateOnly.FromDateTime(start.UtcDateTime);
        var schedules = Calendar(date.AddDays(-100), date.AddDays(10));
        var run = Profile() with { TimeWindow = new("fixed", 10, start, start.AddDays(8), 0, 30) };
        var resolved = BacktestWarmupResolver.ResolveCalendar(run, [strategy], start, start.AddDays(8), schedules);
        var firstWarmupDate = schedules.Values.Where(value => value.IsTradingDay && value.TradeDate < date)
            .OrderByDescending(value => value.TradeDate).Take(30).Last().TradeDate;
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var firstDailyTimestamp = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(
            firstWarmupDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), zone), TimeSpan.Zero);
        Assert.True(start.AddDays(-resolved.TimeWindow.WarmupLookbackDays) <= firstDailyTimestamp);
        Assert.Equal(start, resolved.Engine.Warmup!.FirstEligibleSessionUtc);
    }

    // The common plan/direct resolver reads calendar metadata only; a missing seed never triggers candle downloads during preview.
    [Fact]
    public async Task SharedResolution_UsesOnlyAuthoritativeCalendarAndRejectsUnresolvedPreparation()
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-warmup-calendar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var start = new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);
            var strategy = NewSimpleStrategy();
            var profile = Profile() with { RawRoot = Path.Combine(root, "raw"), NormalizedRoot = Path.Combine(root, "normalized"),
                TimeWindow = new("fixed", 10, start, start.AddDays(8), 400, 30) };
            var source = new CalendarOnlyProvider(new DateOnly(2026, 11, 9));
            var resolved = await BacktestWarmupResolver.ResolveAsync(profile, [strategy], start, start.AddDays(8),
                ConfiguredDataProviders.FromEnvironment(), default, _ => source);
            Assert.Equal(2, source.CalendarCalls);
            Assert.Equal(30, resolved.Engine.Warmup!.RequestedSessions);
            Assert.Equal(30, resolved.Engine.Warmup.EffectiveSessions);
            Assert.Throws<InvalidDataException>(() => new PreparedMarketDataService(ConfiguredDataProviders.FromEnvironment())
                .ValidateRequest(new(1, "unresolved-sessions", start.AddDays(8), [new("book", profile, [strategy])])));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // Standalone cache-only warmup reports missing session dates without asking the calendar provider to fill them.
    [Fact]
    public async Task SharedResolution_CacheOnlyMissLeavesCalendarProviderUnused()
    {
        using var fixture = new OwnedAlpacaTestArchive();
        var start = new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);
        var profile = Profile() with
        {
            CachePolicy = "cache_only",
            RawRoot = Path.Combine(fixture.Root, "raw"),
            NormalizedRoot = Path.Combine(fixture.Root, "normalized"),
            TimeWindow = new("fixed", 10, start, start.AddDays(8), 400, 30)
        };
        var source = new CalendarOnlyProvider(new DateOnly(2026, 11, 9));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => BacktestWarmupResolver.ResolveAsync(
            profile, [NewSimpleStrategy()], start, start.AddDays(8), ConfiguredDataProviders.FromEnvironment(), default, _ => source));

        Assert.Contains("No complete authoritative exchange calendar is cached", error.Message);
        Assert.Equal(0, source.CalendarCalls);
        Assert.False(Directory.Exists(fixture.Root));
    }

    // Session counts and the frozen first session survive the same strict YAML parser used by durable workers.
    [Fact]
    public void FrozenRunResolution_ParsesRequestedAndEffectiveSessions()
    {
        var source = Path.Combine(TestRepository.FindRoot(), "configs", "backtest", "swing-backtest-profile.yaml");
        var path = Path.Combine(Path.GetTempPath(), "tf-warmup-config-" + Guid.NewGuid().ToString("N") + ".yaml");
        try
        {
            var yaml = File.ReadAllText(source).Replace("engine:", "engine:\n  warmup:\n    minimum_sessions: 260\n    strategy_sessions: 260\n    requested_sessions: 300\n    effective_sessions: 300\n    first_eligible_session_utc: 2026-11-02T14:30:00Z", StringComparison.Ordinal)
                .Replace("warmup_lookback_days: 400", "warmup_lookback_days: 500\n  warmup_sessions: 300", StringComparison.Ordinal);
            File.WriteAllText(path, yaml);
            var run = new SimpleYamlReader().ReadBacktestRun(path);
            Assert.Equal(300, run.TimeWindow.WarmupSessions);
            Assert.Equal(300, run.Engine.Warmup!.EffectiveSessions);
            Assert.Equal(300, run.Engine.Warmup.RequestedSessions);
            Assert.Equal(new DateTimeOffset(2026, 11, 2, 14, 30, 0, TimeSpan.Zero), run.Engine.Warmup.FirstEligibleSessionUtc);
        }
        finally { File.Delete(path); }
    }

    // User-facing controls and payload/preview wiring belong to the ordinary saved-plan form.
    [Fact]
    public void WebPlan_ExposesEditableOverrideAndEffectiveCalendarDisclosure()
    {
        var root = TestRepository.FindRoot();
        var html = File.ReadAllText(Path.Combine(root, "src", "TradingFlow.Web", "Pages", "Backtests.cshtml"));
        var js = File.ReadAllText(Path.Combine(root, "src", "TradingFlow.Web", "wwwroot", "js", "run-workflow.js"));
        Assert.Contains("name=\"WarmupSessions\"", html);
        Assert.Contains("warmupSessions: Number(get(\"WarmupSessions\"))", js);
        Assert.Contains("warmup.effectiveSessions", js);
        Assert.Contains("warmup.firstEligibleSessionUtc", js);
    }

    // Reuse a historical parser fixture while selecting only ordinary finite-window Bollinger/price inputs for a new declaration.
    private static StrategyDefinition NewSimpleStrategy()
    {
        var source = new SimpleYamlReader().ReadStrategy(Path.Combine(TestRepository.FindRoot(), "configs", "backtest", "strategies", "bollinger-squeeze-breakout.bt-v1.yaml"));
        return source with { Research = new("swing", 30), Regime = null, Confluence = source.Confluence with { Enabled = false },
            EntryRules = source.EntryRules with { SetupType = "momentum", BollingerSqueezeLookbackBars = 0, MaxBollingerWidthPercentile = null, Sma50RisingLookbackBars = 0,
                RequirePriceAboveSma50 = false, RequireSma20AboveSma50 = false, RequirePriceAboveSma200 = false,
                RequirePriceAboveSma200Daily = false, RequirePriceAboveEma50 = false, RequireEma20AboveEma50 = false,
                MacdFilter = "none", TrendFilter = "none", RequireMacdHistogramPositive = false } };
    }

    // Tests use only an immutable profile file, never operator configuration or providers.
    private static BacktestRunConfig Profile() => new SimpleYamlReader().ReadBacktestRun(
        Path.Combine(TestRepository.FindRoot(), "configs", "backtest", "swing-backtest-profile.yaml"));

    // An explicit closed-date calendar tests session counting without pretending weekends are missing provider records.
    private static Dictionary<DateOnly, MarketSessionSchedule> Calendar(DateOnly from, DateOnly through)
    {
        var result = new Dictionary<DateOnly, MarketSessionSchedule>();
        for (var date = from; date <= through; date = date.AddDays(1))
        {
            var open = date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
            result.Add(date, new(date, open, open ? new TimeOnly(9, 30) : TimeOnly.MinValue,
                open ? new TimeOnly(16, 0) : TimeOnly.MinValue));
        }
        return result;
    }

    private sealed class CalendarOnlyProvider(DateOnly lastAvailableDate) : IMarketDataProvider, IMarketSessionScheduleProvider
    {
        public int CalendarCalls { get; private set; }

        // Any candle read makes this preview fail, so the test cannot accidentally rely on economic observations.
        public IAsyncEnumerable<OhlcvBar> GetBarsAsync(IReadOnlyCollection<string> tickers, IReadOnlyCollection<string> timeframes,
            DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken) => throw new InvalidOperationException("Preview attempted to read candles.");

        // Return every explicit date requested, including closed weekend dates.
        public Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> LoadMarketSessionSchedulesAsync(DateOnly from, DateOnly through,
            CancellationToken cancellationToken)
        {
            CalendarCalls++;
            if (through > lastAvailableDate)
                throw new InvalidDataException($"The frozen calendar ends on {lastAvailableDate}.");
            return Task.FromResult<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>>(Calendar(from, through));
        }
    }
}
