using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Optimization;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Universe;

namespace TradingFlow.Tests;

public sealed class HistoricalScreenAdmissionTests
{
    private static readonly DateOnly Session = new(2026, 9, 15);
    private static readonly DateTimeOffset Start = new(2026, 9, 15, 4, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = Start.AddDays(1);

    [Fact]
    // Every enabled catalog family remains screened when read as raw YAML or passed through an optimizer suffix.
    public void EnabledCatalogAliasesAndPermutationsStillRequireADatedScreen()
    {
        var (reader, run, _) = ReadSwingFixture();
        var root = TestRepository.FindRoot();
        var catalog = new StrategyArtifactCatalog(root, Path.Combine(root, "configs", "strategy-catalog.json"), reader);
        var active = catalog.GetSelectable(StrategySelectionMode.Backtest);
        Assert.NotEmpty(active);
        foreach (var artifact in active.Where(artifact => StrategyArtifactIdentity.UsesTechnicalNamespace(artifact.Identity.StrategyId)))
        {
            var raw = reader.ReadStrategy(catalog.ResolveSourcePath(artifact));
            Assert.True(raw.RequiresHistoricalScreen(), raw.StrategyId);
            Assert.True((raw with { StrategyId = $"{raw.StrategyId}-opt-0" }).RequiresHistoricalScreen());
        }
        Assert.False(StrategyArtifactIdentity.IsTechnicalStrategyId("etf.buy-and-hold-control"));
        Assert.False(StrategyArtifactIdentity.IsTechnicalStrategyId("research.test"));

        var bollinger = Assert.Single(active, artifact => artifact.Identity.StrategyId == "technical.bollinger-squeeze-breakout" &&
            artifact.Identity.SemanticVersion == "1.2.0");
        var actualPath = catalog.ResolveSourcePath(bollinger);
        var runner = new BacktestRunner(reader, catalog);
        var runtime = runner.ReadResearchRuntimeStrategy(actualPath);
        Assert.Equal(bollinger.Identity, runtime.Identity);
        Assert.Equal("research.bollinger-squeeze-breakout.bt-v1.2-3r", runtime.Definition.StrategyId);
        var renamed = runtime with { Definition = runtime.Definition with { StrategyId = "arbitrary-copy" } };
        var hash = new string('a', 64);
        Assert.Equal(HistoricalStrategyScreen.MissingScreenMessage, Assert.Throws<InvalidDataException>(() =>
            ResearchFileStart.Portfolio("test", "static", "book", hash, hash, run, [renamed])).Message);
        var optimization = new OptimizationConfig("test", actualPath, "unused", "netProfit", 1,
            new Dictionary<string, IReadOnlyList<object>>());
        Assert.Equal(HistoricalStrategyScreen.MissingScreenMessage, Assert.Throws<InvalidDataException>(() =>
            ResearchFileStart.Optimization("test", "static", "optimizer", hash, hash, run, optimization, renamed)).Message);

        var prepared = new PreparedMarketDataRequest(1, "research", End, [new("book", run, [runtime.Definition])]);
        var service = new PreparedMarketDataService(ConfiguredDataProviders.FromEnvironment());
        Assert.Equal(HistoricalStrategyScreen.MissingScreenMessage, Assert.Throws<InvalidDataException>(() => service.ValidateRequest(prepared)).Message);
    }

    // Neither pre-registration nor a direct prepared-market call can accept a ticker list alone.
    [Fact]
    public async Task StaticTechnicalUniverseIsRefusedEvenWithCallerSuppliedMembership()
    {
        var (reader, run, strategy) = ReadSwingFixture();
        var catalog = RetiredStrategyFixtures.Catalog(reader);
        var runtime = StrategyDecisionRequestAssembler.CreateBacktestRuntimeStrategy(strategy, catalog);
        var early = Assert.Throws<InvalidDataException>(() =>
            ResearchFileStart.Portfolio("test", "static", "book", new string('a', 64), new string('b', 64), run, [runtime]));
        var runner = new BacktestRunner(reader, catalog);
        var callerMembership = new UniverseMembership(new Dictionary<string, HashSet<DateOnly>> { ["ABC"] = [Session] });

        var replay = await Assert.ThrowsAsync<InvalidDataException>(() =>
            runner.RunPreparedAsync(run, [strategy], Start, "unused", null!, default, universeMembership: callerMembership));

        Assert.Equal(HistoricalStrategyScreen.MissingScreenMessage, early.Message);
        Assert.Equal(early.Message, replay.Message);
    }

    // A prior-close rule can screen a frozen research cohort, while a nontechnical fixture can still use its static list.
    [Fact]
    public void DatedDailyRulesAndNonTechnicalFixturesRemainAvailable()
    {
        var (_, run, strategy) = ReadSwingFixture();
        BacktestRunner.RequireTechnicalScreen(run, [strategy with { StrategyId = "diagnostic.screen-fixture" }]);
        var screened = run with { Universe = run.Universe! with { DailyEligibility = new DailyScreenRules(5m) } };
        BacktestRunner.RequireTechnicalScreen(screened, [strategy]);
        var openingPrice = screened with
        {
            Universe = screened.Universe! with { DailyEligibility = new DailyScreenRules(5m, DailyScreenPriceBasis.SessionOpen) }
        };
        Assert.Throws<InvalidDataException>(() => BacktestRunner.RequireTechnicalScreen(openingPrice, [strategy]));
    }

    // Checks that replay refuses a changed membership file even when the resolved cohort and pinned manifest are valid.
    [Fact]
    public async Task RewrittenDatedMembershipCannotEnterPreparedReplay()
    {
        using var root = new TemporaryFolder();
        var (reader, run, strategy) = ReadSwingFixture();
        var membershipFile = Path.Combine(root.Path, ResearchScreenManifest.EligibleListFileName);
        await File.WriteAllTextAsync(membershipFile, "session_date,ticker\n2026-09-15,ABC\n");
        await File.WriteAllTextAsync(Path.Combine(root.Path, ResearchScreenManifest.EligibleCountsFileName), "session_date,eligible\n2026-09-15,1\n");
        var manifestSha = await ResearchScreenManifest.PublishAsync(root.Path, new("daily", "actions", null, "sessions"),
            new DailyScreenRules(5m), null, Session, Session, "symbol", null, default);
        run = run with
        {
            RawRoot = Path.Combine(root.Path, "raw"),
            NormalizedRoot = Path.Combine(root.Path, "normalized"),
            ResultsRoot = Path.Combine(root.Path, "results"),
            Universe = run.Universe! with
            {
                Mode = UniverseConfig.ResolvedSnapshotMode,
                ResolvedSource = "research_screen",
                SelectedSourceTickers = run.Tickers,
                ResolvedAtUtc = Start,
                RankedMembership = new RankedMembershipReference(Path.Combine(root.Path, ResearchScreenManifest.FileName), manifestSha)
            }
        };
        BacktestRunner.RequireTechnicalScreen(run, [strategy]);
        var membership = PublishedResearchScreen.Read(root.Path, manifestSha, verifyHistoricalMembership: true).ToMembership(Session, Session)
            .RestrictTo(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ABC" });
        Assert.True(membership.IsMember("ABC", Session));
        Assert.False(membership.IsMember("XYZ", Session));
        await File.WriteAllTextAsync(membershipFile, "session_date,ticker\n2026-09-15,XYZ\n");
        var catalog = RetiredStrategyFixtures.Catalog(reader);
        var runner = new BacktestRunner(reader, catalog);
        var market = new PreparedBacktestMarket(null!, [], Start, Start, Start, End);
        var resultPath = Path.Combine(run.ResultsRoot, "result.json");
        var entered = await Assert.ThrowsAsync<InvalidDataException>(() => runner.RunPreparedAsync(
            run, [strategy], Start, resultPath, market, default, universeMembership: membership));
        Assert.Contains("changed since the plan was saved", entered.Message, StringComparison.Ordinal);
        Assert.Contains(ResearchScreenManifest.EligibleListFileName, entered.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(resultPath));
    }

    // New York still has the previous calendar date after midnight UTC, and ranked lists are available only from 09:35.
    [Fact]
    public void MembershipUsesActualNewYorkDateAndOpeningClock()
    {
        var membership = new UniverseMembership(new Dictionary<string, HashSet<DateOnly>> { ["ABC"] = [Session] });
        Assert.True(membership.IsMemberAt("ABC", new DateTimeOffset(2026, 9, 16, 0, 30, 0, TimeSpan.Zero)));
        Assert.False(membership.IsMemberAt("ABC", Start.AddMinutes(-1)));
        var ranked = new UniverseMembership(new Dictionary<string, HashSet<DateOnly>> { ["ABC"] = [Session] })
        { KnownFromNewYorkTime = new TimeSpan(9, 35, 0) };
        Assert.False(ranked.IsMemberAt("ABC", Start.AddHours(9).AddMinutes(34)));
        Assert.True(ranked.IsMemberAt("ABC", Start.AddHours(9).AddMinutes(35)));
    }

    // Reads a checked-in daily fixture with a test-only identity and a one-session New York window.
    private static (SimpleYamlReader Reader, BacktestRunConfig Run, StrategyDefinition Strategy) ReadSwingFixture()
    {
        var reader = new SimpleYamlReader();
        var profile = reader.ReadBacktestRun(RetiredStrategyFixtures.Profile("connors-whole-market-daily-profile.yaml"));
        var strategy = reader.ReadStrategy(RetiredStrategyFixtures.Strategy("swing-connors-rsi2-published-as-traded.bt-v9-1.yaml"));
        return (reader, profile with { Provider = "csv", Tickers = ["ABC"], Universe = UniverseConfig.StaticUniverse,
            TimeWindow = new TimeWindowConfig("fixed", 0, Start, End) }, strategy with { StrategyId = "technical.screen-fixture" });
    }
}
