using System.Globalization;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Storage;
using TradingFlow.Web.Models;
using TradingFlow.Web.Services;

namespace TradingFlow.Tests;

public sealed class EffectiveRunSettingsTests
{
    // Settings of an old run that name the news files of removed strategies stay readable, but no start accepts them.
    [Fact]
    public async Task SettingsWithRemovedNewsFilesAreReadButNotStarted()
    {
        using var fixture = await Fixture.CreateAsync(ExecutionReplayPolicy.DailyRthFiveMinuteV1);
        var run = fixture.Reader.ReadBacktestRun(fixture.ProfilePath);
        Assert.NotEmpty(TradingFlow.Backtesting.BacktestRunInputFiles.ResolveForResearchRegistration(fixture.ProfilePath, run));
        var profile = await File.ReadAllTextAsync(fixture.ProfilePath);
        await File.WriteAllTextAsync(fixture.ProfilePath, profile.Replace("engine:\n", "engine:\n  evidence_manifest_path: old/manifest.json\n", StringComparison.Ordinal));

        Assert.Equal(run.RunName, fixture.Reader.ReadBacktestRun(fixture.ProfilePath).RunName);
        Assert.Contains("engine.evidence_manifest_path", Assert.Throws<InvalidOperationException>(() =>
            TradingFlow.Backtesting.BacktestRunInputFiles.ResolveForResearchRegistration(fixture.ProfilePath, run)).Message, StringComparison.Ordinal);
        Assert.Contains("engine.evidence_manifest_path", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new TradingFlow.Backtesting.BacktestRunner(fixture.Reader, TestStrategies.Catalog(fixture.Reader)).RunAsync(fixture.ProfilePath, default))).Message, StringComparison.Ordinal);
        var workflow = new WorkflowRunConfiguration(fixture.Catalog, fixture.Writer, fixture.Reader,
            Moq.Mock.Of<TradingFlow.Domain.Execution.IOperationalTradingLimitStore>());
        Assert.Contains("engine.evidence_manifest_path", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            workflow.GetBacktestConfigurationHashAsync(Path.GetFileName(fixture.ProfilePath), default))).Message, StringComparison.Ordinal);
    }

    // A generated run binds its profile's exact thresholds and permits no cadence override.
    [Fact]
    public async Task AccountLossReplaySettingsRoundTripAndUnsupportedSelectionsRefuse()
    {
        using var fixture = await Fixture.CreateAsync(ExecutionReplayPolicy.DailyRthFiveMinuteV1);
        var profile = await File.ReadAllTextAsync(fixture.ProfilePath);
        var yaml = profile.Replace("engine:\n", $"""
            engine:
              account_loss_replay:
                enabled: true
                policy_id: {BacktestAccountLossReplayConfig.FiveMinutePolicyId}
                daily_pct: 2
                weekly_pct: 4
                peak_to_trough_pct: 10

            """, StringComparison.Ordinal);
        await File.WriteAllTextAsync(fixture.ProfilePath, yaml);
        var frozen = fixture.Reader.ReadBacktestRun(fixture.ProfilePath);
        var accountLoss = Assert.IsType<BacktestAccountLossReplayConfig>(frozen.Engine.AccountLossReplay);
        Assert.True(accountLoss.Enabled);
        var generated = fixture.Writer.WriteBacktestConfig(fixture.Request);
        Assert.Equal(accountLoss, fixture.Reader.ReadBacktestRun(generated).Engine.AccountLossReplay);
        var report = BacktestAccountLossReplayReport.From(accountLoss);
        Assert.True(report.Applied);
        Assert.Equal(300, report.MaximumSnapshotAgeSeconds);
        Assert.Equal(BacktestAccountLossReplayConfig.InitialAnchorBasis, report.InitialAnchorBasis);
        Assert.False(BacktestAccountLossReplayReport.From(null).Applied);
        Assert.Contains("require", Assert.Throws<InvalidOperationException>(() => fixture.Writer.WriteBacktestConfig(
            fixture.Request with { ExecutionReplayPolicyId = ExecutionReplayPolicy.DailyRthSipPortfolioV1 })).Message);
        await File.WriteAllTextAsync(fixture.ProfilePath, yaml.Replace("    daily_pct: 2", "    daily_pct: 2\n    sample_seconds: 60", StringComparison.Ordinal));
        Assert.Contains("sample_seconds", Assert.Throws<InvalidOperationException>(() => fixture.Reader.ReadBacktestRun(fixture.ProfilePath)).Message);
    }

    /// <summary>Rejected attempt cleanup removes its generated copies without deleting another run or shared input evidence.</summary>
    [Fact]
    public async Task RejectedAttemptCleanup_DeletesOnlyItsOwnGeneratedFiles()
    {
        using var fixture = await Fixture.CreateAsync(ExecutionReplayPolicy.DailyRthFiveMinuteV1);
        var rejected = fixture.Writer.WriteBacktestConfig(fixture.Request);
        var retained = fixture.Writer.WriteBacktestConfig(fixture.Request);
        var rejectedFiles = TradingFlow.Backtesting.BacktestRunInputFiles.Resolve(rejected, fixture.Reader.ReadBacktestRun(rejected));
        var retainedFiles = TradingFlow.Backtesting.BacktestRunInputFiles.Resolve(retained, fixture.Reader.ReadBacktestRun(retained));
        var foreign = Path.Combine(fixture.Root, "someone-elses.json");
        await File.WriteAllTextAsync(foreign, "{}");
        fixture.Writer.DiscardUnacceptedBacktest(rejected, [.. rejectedFiles, .. retainedFiles, fixture.ProfilePath, foreign]);
        Assert.All(rejectedFiles.Where(path => path.StartsWith(fixture.Paths.GeneratedBacktestConfigsRoot + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase)), path => Assert.False(File.Exists(path)));
        Assert.True(File.Exists(foreign));
        Assert.All(retainedFiles, path => Assert.True(File.Exists(path)));
        Assert.True(File.Exists(fixture.ProfilePath));
    }

    /// <summary>Source evidence rejection after generation must remove its private inputs even though no durable job exists yet.</summary>
    [Fact]
    public async Task InvalidSourceBinding_AfterGeneration_LeavesNoGeneratedInputs()
    {
        using var fixture = await Fixture.CreateAsync(ExecutionReplayPolicy.DailyRthSipPortfolioV1);
        var yaml = await File.ReadAllTextAsync(fixture.ProfilePath);
        var absent = Path.Combine(fixture.Root, "missing-source.json").Replace('\\', '/');
        await File.WriteAllTextAsync(fixture.ProfilePath, yaml.Replace("engine:",
            $"engine:\n  execution_source_manifest_path: {absent}\n  execution_source_manifest_sha256: {new string('a', 64)}", StringComparison.Ordinal));
        var now = DateTimeOffset.UtcNow;
        var identity = fixture.Strategy.Identity;
        var source = new UniversePreviewResponse("1.0", Guid.NewGuid(), "swing", now, now.AddMinutes(5), new string('b', 64),
            [new("MSFT", "watching", [new("wishlist", "fixture", now, now.AddMinutes(5), new string('c', 64), false)])], [], now);
        var request = new StartBacktestRequest("1.0", "invalid-source", source.UniverseSnapshotId,
            [new(identity.StrategyId, identity.SemanticVersion, identity.ContentSha256)], now.AddMonths(-1), now.AddDays(-1),
            10000, 1, 25, 5, "use_cache", "full", "invalid-source", Path.GetFileName(fixture.ProfilePath));
        var adapter = new WorkflowRunConfiguration(fixture.Catalog, fixture.Writer, fixture.Reader,
            Moq.Mock.Of<TradingFlow.Domain.Execution.IOperationalTradingLimitStore>());
        await Assert.ThrowsAsync<FileNotFoundException>(() => adapter.WriteAsync(request, source, "invalid-source", default));
        Assert.Empty(Directory.GetFiles(fixture.Paths.GeneratedBacktestConfigsRoot, "*", SearchOption.AllDirectories));
        Assert.True(File.Exists(fixture.ProfilePath));
        Assert.False(File.Exists(absent));
    }

    // A generated API/Web/Android run must keep every engine and portfolio assumption from its selected profile.
    [Theory]
    [InlineData(ExecutionReplayPolicy.DailyRthFiveMinuteV1)]
    [InlineData(ExecutionReplayPolicy.DailyRthSipPortfolioV1)]
    public async Task GeneratedRun_PreservesProfileAndExplicitPortfolioChoices(string policy)
    {
        using var fixture = await Fixture.CreateAsync(policy);
        var profile = fixture.Reader.ReadBacktestRun(fixture.ProfilePath);
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var parsed = fixture.Reader.ReadBacktestRun(fixture.Writer.WriteBacktestConfig(fixture.Request));

            Assert.Equal(profile.Engine, parsed.Engine);
            Assert.Equal(profile.Portfolio with
            {
                StartingCapital = fixture.Request.StartingCapital,
                AccountRiskBudgetPct = fixture.Request.AccountRiskBudgetPct,
                MaxPositionNotionalPct = fixture.Request.MaxPositionNotionalPct,
                MaxConcurrentPositions = fixture.Request.MaxConcurrentPositions
            }, parsed.Portfolio);
            Assert.Equal(profile.Execution, parsed.Execution);
            Assert.Equal(profile.Validation, parsed.Validation);
            Assert.Equal(fixture.Request.TestWindowStartUtc, parsed.TimeWindow.Start);
            Assert.Equal(fixture.Request.TestWindowEndUtc, parsed.TimeWindow.End);
            Assert.Equal(fixture.Request.CachePolicy, parsed.CachePolicy);
            Assert.Equal("wishlist+finviz", parsed.Universe!.ResolvedSource);
            Assert.Equal(37, parsed.Engine.TickerTimeoutSeconds);
            Assert.All(parsed.Strategies, path => Assert.True(File.Exists(path)));
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    // A saved plan's daily eligibility rules are written under the resolved stock list and read back exactly; a run without
    // rules has none, and a partial block written by hand fails instead of silently trading every stock every day.
    [Fact]
    public async Task GeneratedRun_RoundTripsDailyEligibility()
    {
        using var fixture = await Fixture.CreateAsync();
        var rules = new TradingFlow.Domain.Market.DailyScreenRules(5m, TradingFlow.Domain.Market.DailyScreenPriceBasis.SessionOpen, 14,
            MinAverageShareVolume: 1_000_000m, AtrPeriod: 14, MinAtr: 0.5m, MinHistorySessions: 14);

        var withRules = fixture.Reader.ReadBacktestRun(fixture.Writer.WriteBacktestConfig(fixture.Request with { DailyEligibility = rules }));
        var withoutRules = fixture.Reader.ReadBacktestRun(fixture.Writer.WriteBacktestConfig(fixture.Request));

        Assert.Equal(rules, withRules.Universe!.DailyEligibility);
        Assert.Equal(UniverseConfig.ResolvedSnapshotMode, withRules.Universe.Mode);
        Assert.Null(withoutRules.Universe!.DailyEligibility);
        var path = fixture.Writer.WriteBacktestConfig(fixture.Request with { DailyEligibility = rules });
        File.WriteAllText(path, File.ReadAllText(path).Replace("    min_history_sessions: 14", String.Empty, StringComparison.Ordinal));
        Assert.ThrowsAny<Exception>(() => fixture.Reader.ReadBacktestRun(path));
    }

    // A research-screen run's frozen ranked list (universe.ranked_membership) and evidence-catalog datasets
    // (providers.evidence_catalog) are written and read back exactly; other runs write neither block.
    [Fact]
    public async Task GeneratedRun_RoundTripsRankedMembershipAndEvidenceCatalogDatasets()
    {
        using var fixture = await Fixture.CreateAsync();
        var ranked = new RankedMembershipReference(Path.Combine(Path.GetTempPath(), "screens", "screen-a", "screen-manifest.json"), new string('a', 64));
        var catalog = new EvidenceCatalogProviderConfig(Path.Combine(Path.GetTempPath(), "evidence", "catalog.db"), Path.Combine(Path.GetTempPath(), "evidence", "objects"),
            new string('b', 64), new string('1', 64), new string('2', 64), [new string('3', 64), new string('4', 64)], [new string('5', 64)]);
        var profile = fixture.Reader.ReadBacktestRun(fixture.ProfilePath);
        var profileWithCatalog = profile with { Provider = "evidence_catalog", Providers = profile.Providers with { EvidenceCatalog = catalog } };

        var read = fixture.Reader.ReadBacktestRun(fixture.Writer.WriteBacktestConfig(fixture.Request with { RankedMembership = ranked, ResolvedProfile = profileWithCatalog }));
        var plain = fixture.Reader.ReadBacktestRun(fixture.Writer.WriteBacktestConfig(fixture.Request));

        Assert.Equal(ranked, read.Universe!.RankedMembership);
        Assert.Equal("evidence_catalog", read.Provider);
        Assert.Equivalent(catalog with { CatalogPath = Path.GetFullPath(catalog.CatalogPath), ArtifactRoot = Path.GetFullPath(catalog.ArtifactRoot) },
            read.Providers.EvidenceCatalog, strict: true);
        Assert.Null(plain.Universe!.RankedMembership);
        Assert.Null(plain.Providers.EvidenceCatalog);
    }

    // The published method's per-share commission and gross exposure limit are carried from the profile into the generated
    // run and read back exactly; a profile without them writes neither key, so other runs keep their settings unchanged.
    [Fact]
    public async Task GeneratedRun_RoundTripsCommissionAndGrossExposureLimit()
    {
        using var fixture = await Fixture.CreateAsync();
        var plainPath = fixture.Writer.WriteBacktestConfig(fixture.Request);
        var plain = fixture.Reader.ReadBacktestRun(plainPath);
        var plainText = File.ReadAllText(plainPath);
        var profile = await File.ReadAllTextAsync(fixture.ProfilePath);
        await File.WriteAllTextAsync(fixture.ProfilePath, profile.Replace("  max_execution_order_history: 9876",
            "  max_execution_order_history: 9876\n  commission_per_share: 0.0035\n  max_gross_exposure_pct: 400", StringComparison.Ordinal));

        var path = fixture.Writer.WriteBacktestConfig(fixture.Request);
        var read = fixture.Reader.ReadBacktestRun(path);

        Assert.Equal((0m, (decimal?)null), (plain.Portfolio.CommissionPerShare, plain.Portfolio.MaxGrossExposurePct));
        Assert.DoesNotContain("commission_per_share", plainText, StringComparison.Ordinal);
        Assert.DoesNotContain("max_gross_exposure_pct", plainText, StringComparison.Ordinal);
        Assert.Equal((0.0035m, (decimal?)400m), (read.Portfolio.CommissionPerShare, read.Portfolio.MaxGrossExposurePct));
        Assert.Contains("  commission_per_share: 0.0035", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Equal(plain.Portfolio with { CommissionPerShare = 0.0035m, MaxGrossExposurePct = 400m }, read.Portfolio);
    }

    // The rotation's same-open swap and marked-equity settings are carried from the profile into the generated run and read
    // back exactly; a profile without them writes neither key.
    [Fact]
    public async Task GeneratedRun_RoundTripsRotationAdmissionSettings()
    {
        using var fixture = await Fixture.CreateAsync();
        var plainPath = fixture.Writer.WriteBacktestConfig(fixture.Request);
        var plain = fixture.Reader.ReadBacktestRun(plainPath);
        Assert.DoesNotContain("same_open_exits_release_capacity", File.ReadAllText(plainPath), StringComparison.Ordinal);
        var profile = await File.ReadAllTextAsync(fixture.ProfilePath);
        await File.WriteAllTextAsync(fixture.ProfilePath, profile.Replace("  max_execution_order_history: 9876",
            "  max_execution_order_history: 9876\n  same_open_exits_release_capacity: true\n  size_from_marked_equity: true", StringComparison.Ordinal));

        var read = fixture.Reader.ReadBacktestRun(fixture.Writer.WriteBacktestConfig(fixture.Request));

        Assert.Equal(plain.Portfolio with { SameOpenExitsReleaseCapacity = true, SizeFromMarkedEquity = true }, read.Portfolio);
    }

    // Reject a typo before writing snapshots, instead of accidentally falling back to native daily execution.
    [Fact]
    public async Task UnknownReplayPolicy_DoesNotCreateRunFiles()
    {
        using var fixture = await Fixture.CreateAsync("unsupported-replay-policy");
        var exception = Assert.Throws<InvalidOperationException>(() => fixture.Writer.WriteBacktestConfig(fixture.Request));
        Assert.Contains("Unsupported execution replay policy", exception.Message);
        Assert.False(Directory.Exists(fixture.Paths.GeneratedBacktestConfigsRoot));
    }

    // Invalid operator choices must be reported rather than silently corrected by server defaults.
    [Theory]
    [InlineData("capital")]
    [InlineData("risk")]
    [InlineData("position-size")]
    [InlineData("open-positions")]
    [InlineData("cache")]
    [InlineData("dates")]
    public async Task InvalidRequest_DoesNotCreateRunFiles(string field)
    {
        using var fixture = await Fixture.CreateAsync();
        var request = field switch
        {
            "capital" => fixture.Request with { StartingCapital = 0 },
            "risk" => fixture.Request with { AccountRiskBudgetPct = 101 },
            "position-size" => fixture.Request with { MaxPositionNotionalPct = 0 },
            "open-positions" => fixture.Request with { MaxConcurrentPositions = 0 },
            "cache" => fixture.Request with { CachePolicy = "guess" },
            "dates" => fixture.Request with { TestWindowEndUtc = fixture.Request.TestWindowStartUtc },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        Assert.Throws<InvalidOperationException>(() => fixture.Writer.WriteBacktestConfig(request));
        Assert.False(Directory.Exists(fixture.Paths.GeneratedBacktestConfigsRoot));
    }

    // The current lightweight reader cannot preserve these values, so reject them instead of injecting or truncating YAML.
    [Theory]
    [InlineData("wishlist\nportfolio:\n  starting_capital: 1")]
    [InlineData("wishlist#truncated")]
    public async Task UnsupportedScalar_DoesNotCreateRunFiles(string source)
    {
        using var fixture = await Fixture.CreateAsync();
        Assert.Throws<InvalidDataException>(() => fixture.Writer.WriteBacktestConfig(fixture.Request with { UniverseSource = source }));
        Assert.False(Directory.Exists(fixture.Paths.GeneratedBacktestConfigsRoot));
    }

    // An omitted or unknown server profile is an error for both modes, even when catalog entries exist.
    [Theory]
    [InlineData(null)]
    [InlineData("missing-profile.yaml")]
    public async Task WorkflowRequiresExplicitProfile(string? key)
    {
        using var fixture = await Fixture.CreateAsync();
        var adapter = new WorkflowRunConfiguration(fixture.Catalog, fixture.Writer, fixture.Reader,
            Moq.Mock.Of<TradingFlow.Domain.Execution.IOperationalTradingLimitStore>());
        var identity = new StrategyReference(fixture.Strategy.Identity.StrategyId,
            fixture.Strategy.Identity.SemanticVersion, fixture.Strategy.Identity.ContentSha256);
        var now = DateTimeOffset.UtcNow;
        var universe = new UniversePreviewResponse(ContractVersions.VersionOne, Guid.NewGuid(), "swing", now,
            now.AddMinutes(1), new string('a', 64), [], [], now);
        var backtest = new StartBacktestRequest(ContractVersions.VersionOne, "test", universe.UniverseSnapshotId,
            [identity], now.AddMonths(-1), now.AddDays(-1), 10000, 1, 25, 4, "use_cache", "full", "test", key);
        var paper = new StartPaperRunRequest(ContractVersions.VersionOne, "test", universe.UniverseSnapshotId,
            identity, false, false, "limit", "day", "strategy_validated", "test", "paper_shadow", key);

        Assert.Contains("configuration explicitly", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.WriteAsync(backtest, universe, "test", default))).Message);
        Assert.Contains("configuration explicitly", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.WriteAsync(paper, universe, "test", default))).Message);
        Assert.False(Directory.Exists(fixture.Paths.GeneratedBacktestConfigsRoot));
        Assert.False(Directory.Exists(fixture.Paths.GeneratedPaperConfigsRoot));
    }

    // A saved plan cannot silently start with edited base settings; reviewing and saving their new hash permits them.
    [Fact]
    public async Task ChangedProfile_IsRejectedByRealAdapterUntilNewHashIsAccepted()
    {
        using var fixture = await Fixture.CreateAsync();
        var adapter = new WorkflowRunConfiguration(fixture.Catalog, fixture.Writer, fixture.Reader,
            Moq.Mock.Of<TradingFlow.Domain.Execution.IOperationalTradingLimitStore>());
        var key = Path.GetFileName(fixture.ProfilePath);
        var savedHash = await adapter.GetBacktestConfigurationHashAsync(key, default);
        var now = DateTimeOffset.UtcNow;
        var preview = new UniversePreviewResponse(ContractVersions.VersionOne, Guid.NewGuid(), "swing", now,
            now.AddMinutes(5), new string('a', 64),
            [new("MSFT", "watching", [new("wishlist", "watch", now, now.AddMinutes(5), new string('b', 64), false)])], [], now);
        var request = new StartBacktestRequest(ContractVersions.VersionOne, "profile-change", preview.UniverseSnapshotId,
            [new(fixture.Strategy.Identity.StrategyId, fixture.Strategy.Identity.SemanticVersion, fixture.Strategy.Identity.ContentSha256)],
            now.AddMonths(-1), now.AddDays(-1), 10000, 1, 25, 4, "use_cache", "full", "profile-change", key, savedHash);
        var yaml = await File.ReadAllTextAsync(fixture.ProfilePath);
        await File.WriteAllTextAsync(fixture.ProfilePath,
            yaml.Replace("ticker_timeout_seconds: 37", "ticker_timeout_seconds: 43", StringComparison.Ordinal));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.WriteAsync(request, preview, "changed", default));
        Assert.Contains("profile changed", error.Message);
        Assert.False(Directory.Exists(fixture.Paths.GeneratedBacktestConfigsRoot));

        var reviewedHash = await adapter.GetBacktestConfigurationHashAsync(key, default);
        Assert.NotEqual(savedHash, reviewedHash);
        var files = await adapter.WriteAsync(request with { ConfigurationSha256 = reviewedHash }, preview, "reviewed", default);
        Assert.Equal(43, fixture.Reader.ReadBacktestRun(files[0]).Engine.TickerTimeoutSeconds);
    }

    private sealed class Fixture : IDisposable
    {
        public required string Root { get; init; }
        public required string ProfilePath { get; init; }
        public required ProjectPaths Paths { get; init; }
        public required SimpleYamlReader Reader { get; init; }
        public required RunConfigWriter Writer { get; init; }
        public required ConfigCatalogService Catalog { get; init; }
        public required StrategyOption Strategy { get; init; }
        public required BacktestRunRequest Request { get; init; }

        // Read only source-controlled catalogs; write every generated artifact under one disposable test root.
        public static async Task<Fixture> CreateAsync(string policy = ExecutionReplayPolicy.DailyRthSipPortfolioV1)
        {
            var repo = TestRepository.FindRoot();
            var root = Path.Combine(Path.GetTempPath(), "tradingflow-effective-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var paths = new ProjectPaths(root);
                var reader = new SimpleYamlReader();
                var artifacts = TestStrategies.Catalog(reader); // a daily strategy (retired versions, test-owned copies)
                var store = new StrategyExperimentArtifactStore(Path.Combine(root, "experiments"), artifacts, reader, AtomicFileArtifactWriter.Instance);
                var authorization = new StrategyAuthorizationTestRegistry();
                var catalog = new ConfigCatalogService(paths, reader, artifacts, store, authorization);
                var strategy = (await catalog.GetStrategiesAsync(StrategySelectionMode.Backtest)).First(item => item.Definition.Timeframe == "1d");
                var normalizedRoot = root.Replace('\\', '/');
                var yaml = (await File.ReadAllTextAsync(Path.Combine(repo, "configs", "backtest", "swing-backtest-profile.yaml")))
                    .Replace("\r\n", "\n", StringComparison.Ordinal)
                    .Replace("  raw_root: data/backtest/raw", $"  raw_root: {normalizedRoot}/raw", StringComparison.Ordinal)
                    .Replace("  normalized_root: data/backtest/normalized", $"  normalized_root: {normalizedRoot}/normalized", StringComparison.Ordinal)
                    .Replace("  results_root: data/backtest/results", $"  results_root: {normalizedRoot}/results", StringComparison.Ordinal)
                    .Replace("  ticker_timeout_seconds: 1800", "  ticker_timeout_seconds: 37", StringComparison.Ordinal)
                    .Replace("  max_retained_replay_bars: 1000000", "  max_retained_replay_bars: 12345", StringComparison.Ordinal)
                    .Replace("  max_strategy_work_items: 10000", "  max_strategy_work_items: 321", StringComparison.Ordinal)
                    .Replace("  max_retained_candidates: 1000000", "  max_retained_candidates: 45678", StringComparison.Ordinal)
                    .Replace("  fail_fast: false", $"  fail_fast: true\n  precommitted_liquidation_source_utc: 2026-05-21T04:00:00+00:00\n  execution_replay_policy_id: {policy}", StringComparison.Ordinal)
                    .Replace("  max_execution_order_history: 1000000", "  max_execution_order_history: 9876\n  max_open_trades_per_ticker: 3\n  impact_bps_at_max_participation: 7.5", StringComparison.Ordinal)
                    .Replace("    universe_as_of_date:", "    universe_as_of_date: 2026-01-02", StringComparison.Ordinal)
                    .Replace("  allow_extended_hours_trading: false", "  allow_extended_hours_trading: true\n  order_expiration: day\n  entry_order_type: limit", StringComparison.Ordinal);
                var profilePath = Path.Combine(paths.BacktestConfigsRoot, "profile.yaml");
                Directory.CreateDirectory(Path.GetDirectoryName(profilePath)!);
                await File.WriteAllTextAsync(profilePath, yaml);
                // Reject any profile-template drift before a synthetic adapter can reach a shared data root.
                var isolatedProfile = reader.ReadBacktestRun(profilePath);
                Assert.Equal(Path.GetFullPath(Path.Combine(root, "raw")), isolatedProfile.RawRoot);
                Assert.Equal(Path.GetFullPath(Path.Combine(root, "normalized")), isolatedProfile.NormalizedRoot);
                Assert.Equal(Path.GetFullPath(Path.Combine(root, "results")), isolatedProfile.ResultsRoot);
                var request = new BacktestRunRequest(profilePath, "test-profile", 180, null, "My stocks",
                    ["MSFT", "AAPL"], [strategy.Path], 17250.50m, 1.25m, 30.5m, 7, "refresh", [],
                    new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero),
                    new DateTimeOffset(2026, 5, 22, 0, 0, 0, TimeSpan.Zero), UniverseSource: "wishlist+finviz");
                return new Fixture
                {
                    Root = root, Paths = paths, ProfilePath = profilePath, Reader = reader, Catalog = catalog,
                    Strategy = strategy, Request = request,
                    Writer = new RunConfigWriter(paths, reader, AtomicFileArtifactWriter.Instance, artifacts, store, authorization)
                };
            }
            catch
            {
                Assert.Equal(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetDirectoryName(root), ignoreCase: true);
                Directory.Delete(root, recursive: true);
                throw;
            }
        }

        // Remove fixtures and snapshots after every test without touching the operator's database or stock lists.
        public void Dispose()
        {
            Assert.Equal(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetDirectoryName(Root), ignoreCase: true);
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
