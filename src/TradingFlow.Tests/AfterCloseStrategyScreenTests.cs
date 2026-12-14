using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Application.Preparation;
using TradingFlow.Backtesting;
using TradingFlow.Contracts.Preparation;
using TradingFlow.Data.ScreenCaptures;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Universe;
using TradingFlow.Finviz;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.ScreenCaptures;

namespace TradingFlow.Tests;

/// <summary>
/// Focused Phase 2 & Phase A verification tests: Finviz Elite v=152 broad snapshot CSV parsing (Average Volume
/// thousands normalization and HTML rejection), broad-market breadth & strictly-looser pre-filter parity against
/// raw Alpaca-bar verification, 3-window RS baseline parity, exchange-clock intraday/premature-capture guards,
/// non-shadowing refusal/failure persistence, Alpaca bar freshness, scheduler backoff & IsPostCloseFor gating,
/// SQLite persistence + additive schema upgrade, and LiveRunner Wishlist-intersection + per-strategy isolation.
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
        Assert.Equal(64, stage2Profile.ComputeProfileHash().Length);

        var stage2Pre = AfterCloseScreenEvaluator.ApplyFinvizPreFilter(broadRows, catalog.BreadthBase, stage2Profile.FinvizPreFilter);
        Assert.Contains(stage2Pre, c => c.Ticker == "LEAD");
        Assert.DoesNotContain(stage2Pre, c => c.Ticker == "BEAR");

        var stablePre = AfterCloseScreenEvaluator.ApplyFinvizPreFilter(broadRows, catalog.BreadthBase, stableProfile.FinvizPreFilter);
        Assert.Contains(stablePre, c => c.Ticker == "STBL");
        Assert.DoesNotContain(stablePre, c => c.Ticker == "BETA"); // Rejected by maxWeeklyVolatilityPct = 5.0%

        var alpacaBars = new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.OrdinalIgnoreCase)
        {
            ["LEAD"] = BuildLinearBars("LEAD", 50m, 0.40m, 0.040m, 260, 2_000_000m),
            ["STBL"] = BuildLinearBars("STBL", 80m, 0.10m, 0.020m, 260, 2_500_000m),
            ["SHORT_HIST"] = BuildLinearBars("SHORT_HIST", 50m, 0.40m, 0.040m, 100, 2_000_000m)
        };

        // 3-window Alpaca RS baseline matches Finviz 3-window proxy apples-to-apples.
        var leadThreeWindow = AfterCloseScreenEvaluator.ComputeThreeWindowRsFromPriorBars(alpacaBars["LEAD"]);
        Assert.NotNull(leadThreeWindow);
        var verifiedStage2 = AfterCloseScreenEvaluator.VerifyOnAlpacaBars(
            stage2Profile.AlpacaScreen,
            ["LEAD", "STBL", "SHORT_HIST"],
            alpacaBars,
            broadMarketRsFloor: leadThreeWindow.Value - 0.01m,
            useThreeWindowRsBaseline: true);
        Assert.Single(verifiedStage2);
        Assert.Equal("LEAD", verifiedStage2[0].Ticker);
        Assert.Equal(Math.Round(leadThreeWindow.Value, 4), verifiedStage2[0].Score);

        var verifiedHighFloor = AfterCloseScreenEvaluator.VerifyOnAlpacaBars(
            stage2Profile.AlpacaScreen,
            ["LEAD"],
            alpacaBars,
            broadMarketRsFloor: leadThreeWindow.Value + 0.01m,
            useThreeWindowRsBaseline: true);
        Assert.Empty(verifiedHighFloor);

        var verifiedStable = AfterCloseScreenEvaluator.VerifyOnAlpacaBars(
            stableProfile.AlpacaScreen,
            ["LEAD", "STBL", "SHORT_HIST"],
            alpacaBars);
        Assert.Single(verifiedStable);
        Assert.Equal("STBL", verifiedStable[0].Ticker);
    }

    [Fact]
    public void StrategyScreeningCatalog_Validate_RejectsDuplicateStrategyBindings()
    {
        var baseProfile = new StrategyScreeningProfile(
            "p1",
            ["technical.bollinger-squeeze-breakout@1.2.0"],
            new FinvizPreFilterRules(MinPrice: 10m, MinMarketCapMillions: 10_000m),
            new AlpacaAuthoritativeScreenRules(10m, 150_000_000m));
        var dupProfile = baseProfile with { ProfileId = "p2" };
        var catalog = new StrategyScreeningCatalog("v=152", new BreadthBaseConfig(), [baseProfile, dupProfile]);

        Assert.Throws<InvalidOperationException>(() => catalog.Validate());
    }

    [Fact]
    public async Task SqliteAfterCloseScreenStore_UpgradesLegacySchema_RoundTripsMetadata_AndLiveRunnerEnforcesIntersection()
    {
        var tempDb = Path.Combine(Path.GetTempPath(), $"tf-afterclose-{Guid.NewGuid():N}.db");
        try
        {
            await using (var seedConn = new SqliteConnection($"Data Source={tempDb}"))
            {
                await seedConn.OpenAsync();
                await using var cmd = seedConn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE AfterCloseScreenRuns (
                        RunId TEXT PRIMARY KEY,
                        TargetSessionDate TEXT NOT NULL,
                        CapturedAtUtc TEXT NOT NULL,
                        Status TEXT NOT NULL,
                        FailureReason TEXT NULL,
                        FinvizArchiveRef TEXT NULL,
                        FinvizPayloadSha256 TEXT NULL,
                        FinvizTotalRows INTEGER NOT NULL,
                        BreadthJson TEXT NULL,
                        ProfilesMetaJson TEXT NOT NULL
                    );
                    CREATE TABLE StrategyScreenMembers (
                        RunId TEXT NOT NULL,
                        ProfileId TEXT NOT NULL,
                        Ticker TEXT NOT NULL,
                        Rank INTEGER NOT NULL,
                        Score TEXT NOT NULL,
                        PRIMARY KEY (RunId, ProfileId, Ticker)
                    );
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            using var store = new SqliteAfterCloseScreenStore(tempDb);
            var sourceSession = new DateOnly(2026, 12, 14);
            var targetSession = new DateOnly(2026, 12, 15);
            var capturedAt = new DateTimeOffset(2026, 12, 14, 21, 15, 0, TimeSpan.Zero);
            var completedAt = new DateTimeOffset(2026, 12, 14, 21, 16, 12, TimeSpan.Zero);
            var snapshot = new SealedAfterCloseScreen(
                RunId: Guid.NewGuid(),
                TargetSessionDate: targetSession,
                CapturedAtUtc: capturedAt,
                Status: "partial",
                FailureReason: "Withheld failed profile(s): largecap-squeeze-long.",
                FinvizArchiveRef: "raw-archive:test123",
                FinvizPayloadSha256: "abc123",
                FinvizTotalRows: 2050,
                Breadth: new MarketBreadthObservation(targetSession, 1900, 1140, 60.0m, 420, 22.11m),
                Profiles:
                [
                    new ProfileScreenOutcome(
                        "highbeta-stage2-leaders",
                        ["technical.minervini-vcp", "technical.ema21-trend-pullback"],
                        200,
                        1,
                        [new RankedScreenCandidate("NVDA", 1, 1.42m)],
                        Status: "succeeded",
                        FailureReason: null,
                        ProfileHash: "hash-stage2"),
                    new ProfileScreenOutcome(
                        "stable-largecap-reversion",
                        ["technical.rubber-band-reclaim"],
                        150,
                        0,
                        Array.Empty<RankedScreenCandidate>(),
                        Status: "succeeded",
                        FailureReason: null,
                        ProfileHash: "hash-stable"),
                    new ProfileScreenOutcome(
                        "largecap-squeeze-long",
                        ["technical.bollinger-squeeze-breakout"],
                        0,
                        0,
                        Array.Empty<RankedScreenCandidate>(),
                        Status: "failed",
                        FailureReason: "Simulated profile-level verification failure.",
                        ProfileHash: "hash-boll")
                ],
                SourceSessionDate: sourceSession,
                CompletedAtUtc: completedAt);

            await store.SaveAsync(snapshot);
            var reloaded = await store.LoadForSessionAsync(targetSession);
            Assert.NotNull(reloaded);
            Assert.True(reloaded!.IsUsable); // Partial snapshots still serve healthy profiles while withholding failed ones.
            Assert.False(reloaded.IsPostCloseFor(sourceSession, targetSession)); // Partial snapshots are NOT considered complete by scheduler!
            Assert.Equal(sourceSession, reloaded.SourceSessionDate);
            Assert.Equal(completedAt, reloaded.CompletedAtUtc);
            Assert.True(reloaded.Profiles[1].IsVerifiedEmpty);
            Assert.False(reloaded.Profiles[2].IsUsable);
            Assert.Equal("hash-stage2", reloaded.Profiles[0].ProfileHash);
            Assert.Equal(["NVDA"], reloaded.AllVerifiedTickers()); // Failed profile excluded

            var screenedRunner = new LiveRunner(
                new NullProvider(), null, null, null, null, null, null, null,
                NullLogger<LiveRunner>.Instance,
                afterCloseScreens: store);
            var legacyRunner = new LiveRunner(
                new NullProvider(), null, null, null, null, null, null, null,
                NullLogger<LiveRunner>.Instance,
                afterCloseScreens: null);

            var repoRoot = TestRepository.FindRoot();
            var reader = new SimpleYamlReader();
            var vcpStrategy = reader.ReadStrategy(Path.Combine(repoRoot, "configs", "backtest", "strategies", "minervini-vcp.bt-v1.yaml"))
                with { StrategyId = "technical.minervini-vcp" };
            var rbStrategy = reader.ReadStrategy(Path.Combine(repoRoot, "configs", "backtest", "strategies", "rubber-band-reclaim.bt-v2.yaml"))
                with { StrategyId = "technical.rubber-band-reclaim" };
            var bollStrategy = reader.ReadStrategy(Path.Combine(repoRoot, "configs", "backtest", "strategies", "bollinger-squeeze-breakout.bt-v1.2-3r.yaml"))
                with { StrategyId = "technical.bollinger-squeeze-breakout" };

            var baseRun = reader.ReadBacktestRun(Path.Combine(repoRoot, "configs", "paper", "swing-core-paper-v1.yaml"));
            var optedInRun = baseRun with { Universe = new UniverseConfig("resolved_snapshot", [], 0m, 0m, 0, null, null, ResolvedSource: LiveRunner.AfterCloseStrategyScreenSource) };
            var wishlistRun = baseRun with { Universe = new UniverseConfig("resolved_snapshot", [], 0m, 0m, 0, null, null, ResolvedSource: "wishlist") };

            // Broad-policy mode: VCP allows NVDA, rejects MSFT; Verified-empty Rubber-Band rejects cleanly; Failed Bollinger profile fails closed.
            Assert.Null(screenedRunner.GetAfterCloseStrategyScreenRejection(optedInRun, vcpStrategy, "NVDA", reloaded));
            Assert.Equal(LiveRunner.StrategyScreenNotEligibleReason, screenedRunner.GetAfterCloseStrategyScreenRejection(optedInRun, vcpStrategy, "MSFT", reloaded));
            Assert.Equal(LiveRunner.StrategyScreenNotEligibleReason, screenedRunner.GetAfterCloseStrategyScreenRejection(optedInRun, rbStrategy, "MSFT", reloaded));
            Assert.Equal(LiveRunner.StrategyScreenUnavailableReason, screenedRunner.GetAfterCloseStrategyScreenRejection(optedInRun, bollStrategy, "NVDA", reloaded));

            // Wishlist-constrained mode WITH screen store active enforces Wishlist ∩ Strategy Screen and fails closed when snapshot is missing.
            Assert.Null(screenedRunner.GetAfterCloseStrategyScreenRejection(wishlistRun, vcpStrategy, "NVDA", reloaded));
            Assert.Equal(LiveRunner.StrategyScreenNotEligibleReason, screenedRunner.GetAfterCloseStrategyScreenRejection(wishlistRun, vcpStrategy, "MSFT", reloaded));
            Assert.Equal(LiveRunner.StrategyScreenUnavailableReason, screenedRunner.GetAfterCloseStrategyScreenRejection(wishlistRun, vcpStrategy, "NVDA", null));

            // Legacy runner without an after-close screen store leaves wishlist runs unaffected.
            Assert.Null(legacyRunner.GetAfterCloseStrategyScreenRejection(wishlistRun, vcpStrategy, "MSFT", null));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempDb)) File.Delete(tempDb);
        }
    }

    [Fact]
    public async Task AfterCloseStrategyScreenService_ResolveSessionBounds_BlocksIntraday_HandlesEarlyClose_AndValidatesTargets()
    {
        var sessions = BuildWeekSessions();
        using var service = CreateScreenService(new StubCalendar(sessions), new InMemoryAfterCloseStore(), new FakeTimeProvider(DateTimeOffset.UtcNow));

        // 1. Pre-open Monday Dec 14 at 08:00 NY (13:00 UTC): clean prior-close capture targeting Monday Dec 14 from Friday Dec 11.
        var preOpenMonday = new DateTimeOffset(2026, 12, 14, 13, 0, 0, TimeSpan.Zero);
        var (srcPre, tgtPre) = await service.ResolveSessionBoundsAsync(preOpenMonday, null, CancellationToken.None);
        Assert.Equal(new DateOnly(2026, 12, 11), srcPre);
        Assert.Equal(new DateOnly(2026, 12, 14), tgtPre);

        // 2. Open-session Monday Dec 14 at 10:00 NY (15:00 UTC): REFUSED so intraday Finviz data never contaminates prior-close bars!
        var midMonday = new DateTimeOffset(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ResolveSessionBoundsAsync(midMonday, null, CancellationToken.None));

        // 3. Premature future target (Tue Dec 15 before Mon closes), weekend (Sat Dec 12), and historical target (Fri Dec 11) all refused!
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ResolveSessionBoundsAsync(preOpenMonday, new DateOnly(2026, 12, 15), CancellationToken.None));
        var afterMondayClose = new DateTimeOffset(2026, 12, 14, 21, 15, 0, TimeSpan.Zero);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ResolveSessionBoundsAsync(afterMondayClose, new DateOnly(2026, 12, 12), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ResolveSessionBoundsAsync(afterMondayClose, new DateOnly(2026, 12, 11), CancellationToken.None));

        // 4. Post-close Monday Dec 14 at 16:15 NY (21:15 UTC): targets Tuesday Dec 15 using Monday Dec 14 close.
        var (srcPost, tgtPost) = await service.ResolveSessionBoundsAsync(afterMondayClose, null, CancellationToken.None);
        Assert.Equal(new DateOnly(2026, 12, 14), srcPost);
        Assert.Equal(new DateOnly(2026, 12, 15), tgtPost);

        // 5. Early close Tuesday Dec 15 (13:00 NY = 18:00 UTC): at 13:15 NY (18:15 UTC), targets Wednesday Dec 16 using Tuesday Dec 15 close.
        var afterEarlyClose = new DateTimeOffset(2026, 12, 15, 18, 15, 0, TimeSpan.Zero);
        var (srcEarly, tgtEarly) = await service.ResolveSessionBoundsAsync(afterEarlyClose, null, CancellationToken.None);
        Assert.Equal(new DateOnly(2026, 12, 15), srcEarly);
        Assert.Equal(new DateOnly(2026, 12, 16), tgtEarly);

        // 6. Calendar outage fails closed (no silent weekday guessing).
        using var brokenService = CreateScreenService(new ThrowingCalendar(), new InMemoryAfterCloseStore(), new FakeTimeProvider(afterMondayClose));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            brokenService.ResolveSessionBoundsAsync(afterMondayClose, null, CancellationToken.None));
    }

    [Fact]
    public async Task RunAfterCloseAsync_PreservesUsableSnapshotOnRefusalOrFailure_RejectsStaleBars_AndMarksPartialOnMissingProfileBars()
    {
        var sessions = BuildWeekSessions();
        var store = new InMemoryAfterCloseStore();
        var afterMondayClose = new DateTimeOffset(2026, 12, 14, 21, 15, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(afterMondayClose);

        // Seed an existing usable post-close snapshot for Tue Dec 15.
        var existingValid = new SealedAfterCloseScreen(
            Guid.NewGuid(), new DateOnly(2026, 12, 15), afterMondayClose, "succeeded", null,
            "raw:orig", "sha-orig", 2000, new MarketBreadthObservation(new DateOnly(2026, 12, 15), 1800, 900, 50m, 200, 11m),
            [new ProfileScreenOutcome("largecap-squeeze-long", ["technical.bollinger-squeeze-breakout@1.2.0"], 10, 1, [new RankedScreenCandidate("AAPL", 1, 500_000_000m)])],
            SourceSessionDate: new DateOnly(2026, 12, 14), CompletedAtUtc: afterMondayClose.AddSeconds(20));
        await store.SaveAsync(existingValid);

        // 1. Intraday open-session refusal on Tue Dec 15 10:00 NY returns Status="refused" and does NOT shadow existingValid in store!
        clock.SetUtcNow(new DateTimeOffset(2026, 12, 15, 15, 0, 0, TimeSpan.Zero));
        using var intradaySvc = CreateScreenService(new StubCalendar(sessions), store, clock);
        var refused = await intradaySvc.RunAfterCloseAsync();
        Assert.Equal("refused", refused.Status);
        Assert.Equal(existingValid.RunId, (await store.LoadForSessionAsync(new DateOnly(2026, 12, 15)))!.RunId);

        // 2. Malformed Finviz (LiquidCount == 0) after Monday close fails closed and STILL preserves existingValid in store!
        clock.SetUtcNow(afterMondayClose.AddMinutes(5));
        using var badFinvizSvc = CreateScreenService(new StubCalendar(sessions), store, clock,
            finvizOverride: (_, _) => Task.FromResult(new FinvizBroadSnapshot(
                [new FinvizBroadSnapshotRow("PENNY", MarketCapMillions: 100m, Price: 1m, AverageVolumeShares: 10_000m)],
                clock.GetUtcNow(), "v=152", "raw:bad", "sha-bad")));
        var badFinviz = await badFinvizSvc.RunAfterCloseAsync();
        Assert.Equal("failed", badFinviz.Status);
        Assert.Contains("zero liquid stocks", badFinviz.FailureReason!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(existingValid.RunId, (await store.LoadForSessionAsync(new DateOnly(2026, 12, 15)))!.RunId);

        // 3. Stale Alpaca bars (latest bar Dec 14 when sourceSession is early-close Tue Dec 15) fail closed on fresh target Wed Dec 16!
        var afterEarlyClose = new DateTimeOffset(2026, 12, 15, 18, 15, 0, TimeSpan.Zero);
        clock.SetUtcNow(afterEarlyClose);
        var sampleFinviz = new FinvizBroadSnapshot(
            [
                new FinvizBroadSnapshotRow("LEAD", MarketCapMillions: 50_000m, Price: 150m, AverageVolumeShares: 2_000_000m, VolatilityWeekPct: 4.0m, Sma50Pct: 8m, Sma200Pct: 25m, High52WPct: -3m, Low52WPct: 80m, PerfQuarterPct: 25m, PerfHalfYearPct: 45m, PerfYearPct: 90m),
                new FinvizBroadSnapshotRow("STBL", MarketCapMillions: 90_000m, Price: 100m, AverageVolumeShares: 3_000_000m, VolatilityWeekPct: 2.0m, Sma50Pct: -2m, Sma200Pct: 10m, High52WPct: -6m, Low52WPct: 20m, PerfQuarterPct: 5m, PerfHalfYearPct: 10m, PerfYearPct: 15m)
            ],
            afterEarlyClose, "v=152", "raw:ok", "sha-ok");

        using var staleBarSvc = CreateScreenService(new StubCalendar(sessions), store, clock,
            finvizOverride: (_, _) => Task.FromResult(sampleFinviz),
            alpacaOverride: (_, _, _, _) => Task.FromResult(new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.OrdinalIgnoreCase)
            {
                ["LEAD"] = BuildLinearBarsEndingOn("LEAD", new DateOnly(2026, 12, 14), 50m, 0.40m, 0.040m, 260, 2_000_000m)
            }));
        var staleRes = await staleBarSvc.RunAfterCloseAsync();
        Assert.Equal("failed", staleRes.Status);
        Assert.Contains("have not settled", staleRes.FailureReason!, StringComparison.OrdinalIgnoreCase);

        // 4. Partial Alpaca bars: STBL has settled Dec 15 bar, LEAD is missing -> top-level Status="partial", highbeta-stage2-leaders="failed" (NOT verified empty!), stable-largecap-reversion="succeeded"!
        using var partialSvc = CreateScreenService(new StubCalendar(sessions), store, clock,
            finvizOverride: (_, _) => Task.FromResult(sampleFinviz),
            alpacaOverride: (_, _, _, _) => Task.FromResult(new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.OrdinalIgnoreCase)
            {
                ["STBL"] = BuildLinearBarsEndingOn("STBL", new DateOnly(2026, 12, 15), 80m, 0.10m, 0.020m, 260, 3_000_000m)
            }));
        var partialRes = await partialSvc.RunAfterCloseAsync();
        Assert.Equal("partial", partialRes.Status);
        Assert.True(partialRes.IsUsable);
        Assert.False(partialRes.IsPostCloseFor(new DateOnly(2026, 12, 15), new DateOnly(2026, 12, 16)));
        var stage2Outcome = partialRes.Profiles.Single(p => p.ProfileId == "highbeta-stage2-leaders");
        var stableOutcome = partialRes.Profiles.Single(p => p.ProfileId == "stable-largecap-reversion");
        Assert.False(stage2Outcome.IsUsable);
        Assert.False(stage2Outcome.IsVerifiedEmpty);
        Assert.True(stableOutcome.IsUsable);
        Assert.Equal(1, stableOutcome.AlpacaVerifiedCount);

        // 5. Partial rerun on Tue Dec 15 (which already has existingValid "succeeded") must NOT downgrade existingValid!
        clock.SetUtcNow(afterMondayClose.AddMinutes(10));
        using var partialDowngradeSvc = CreateScreenService(new StubCalendar(sessions), store, clock,
            finvizOverride: (_, _) => Task.FromResult(sampleFinviz),
            alpacaOverride: (_, _, _, _) => Task.FromResult(new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.OrdinalIgnoreCase)
            {
                ["STBL"] = BuildLinearBarsEndingOn("STBL", new DateOnly(2026, 12, 14), 80m, 0.10m, 0.020m, 260, 3_000_000m)
            }));
        var partialDowngrade = await partialDowngradeSvc.RunAfterCloseAsync();
        Assert.Equal("partial", partialDowngrade.Status);
        Assert.Equal(existingValid.RunId, (await store.LoadForSessionAsync(new DateOnly(2026, 12, 15)))!.RunId);
    }

    [Fact]
    public async Task AfterCloseStrategyScreenHostedService_TryRunIfDueAsync_SkipsOnlyCompletePostClose_AndAppliesFailureCooldown()
    {
        var sessions = BuildWeekSessions();
        var store = new InMemoryAfterCloseStore();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 21, 10, 0, TimeSpan.Zero)); // 16:10 NY (< 16:15)
        var fetchAttempts = 0;
        var shouldFail = true;

        using var service = CreateScreenService(new StubCalendar(sessions), store, clock,
            finvizOverride: (_, _) =>
            {
                fetchAttempts++;
                if (shouldFail) throw new InvalidOperationException("Simulated Finviz timeout.");
                return Task.FromResult(new FinvizBroadSnapshot(
                    [
                        new FinvizBroadSnapshotRow("LEAD", MarketCapMillions: 50_000m, Price: 150m, AverageVolumeShares: 2_000_000m, VolatilityWeekPct: 4.0m, Sma50Pct: 8m, Sma200Pct: 25m, High52WPct: -3m, Low52WPct: 80m, PerfQuarterPct: 25m, PerfHalfYearPct: 45m, PerfYearPct: 90m),
                        new FinvizBroadSnapshotRow("STBL", MarketCapMillions: 90_000m, Price: 100m, AverageVolumeShares: 3_000_000m, VolatilityWeekPct: 2.0m, Sma50Pct: -2m, Sma200Pct: 10m, High52WPct: -6m, Low52WPct: 20m, PerfQuarterPct: 5m, PerfHalfYearPct: 10m, PerfYearPct: 15m)
                    ],
                    clock.GetUtcNow(), "v=152", "raw:ok", "sha-ok"));
            },
            alpacaOverride: (_, srcDate, _, _) => Task.FromResult(new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.OrdinalIgnoreCase)
            {
                ["LEAD"] = BuildLinearBarsEndingOn("LEAD", srcDate, 50m, 0.40m, 0.040m, 260, 2_000_000m),
                ["STBL"] = BuildLinearBarsEndingOn("STBL", srcDate, 80m, 0.10m, 0.020m, 260, 3_000_000m)
            }));

        var hosted = new AfterCloseStrategyScreenHostedService(
            service, store, new StubCalendar(sessions),
            new FinvizScreenCaptureOptions(true, true, true, false),
            clock, NullLogger<AfterCloseStrategyScreenHostedService>.Instance);

        // Before 16:15 NY -> does not run.
        Assert.False(await hosted.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(0, fetchAttempts);

        // At 16:15 NY -> runs and fails; 16:16 NY tick is suppressed by 10-minute cooldown.
        clock.SetUtcNow(new DateTimeOffset(2026, 12, 14, 21, 15, 0, TimeSpan.Zero));
        Assert.True(await hosted.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(1, fetchAttempts);

        clock.SetUtcNow(new DateTimeOffset(2026, 12, 14, 21, 16, 0, TimeSpan.Zero));
        Assert.False(await hosted.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(1, fetchAttempts);

        // After cooldown (16:26 NY) -> retries and succeeds; subsequent tick at 16:27 NY skips because IsPostCloseFor is true!
        shouldFail = false;
        clock.SetUtcNow(new DateTimeOffset(2026, 12, 14, 21, 26, 0, TimeSpan.Zero));
        Assert.True(await hosted.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(2, fetchAttempts);

        clock.SetUtcNow(new DateTimeOffset(2026, 12, 14, 21, 27, 0, TimeSpan.Zero));
        Assert.False(await hosted.TryRunIfDueAsync(CancellationToken.None));
        Assert.Equal(2, fetchAttempts);
    }

    [Fact]
    public void PaperRuntimeFactory_EnforcesRawAsTradedPricePolicy_AndThreeWindowRsParityWithFinviz()
    {
        Assert.Equal("raw", PaperRuntimeFactory.ScreenBarAdjustmentPolicy);

        // Calling CreateAlpacaSipProvider() repeatedly must reuse the pooled handler without sharing/mutating HttpClient headers.
        var repoRoot = TestRepository.FindRoot();
        var tempRoot = Path.GetTempPath();
        var factory = new PaperRuntimeFactory(
            new AlpacaCredentialProvider(new ConfigurationBuilder().Build()),
            new ProjectPaths(repoRoot, tempRoot, tempRoot));
        var first = factory.CreateAlpacaSipProvider();
        var second = factory.CreateAlpacaSipProvider();
        Assert.NotSame(first, second);

        var bars = new OhlcvBar[253];
        var start = new DateOnly(2025, 1, 2);
        for (var i = 0; i < 253; i++)
        {
            var close = 100m;
            if (i == 0) close = 100m;                 // [^253] -> +80% to 180
            else if (i == 126) close = 128.57142857m; // [^127] -> +40% to 180
            else if (i == 189) close = 150m;          // [^64] -> +20% to 180
            else if (i == 252) close = 180m;          // [^1]
            bars[i] = new OhlcvBar("TEST", new DateTimeOffset(start.AddDays(i).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), "1d", close, close + 1m, close - 1m, close, 1_000_000m);
        }

        var alpacaThreeWindow = AfterCloseScreenEvaluator.ComputeThreeWindowRsFromPriorBars(bars);
        var finvizRow = new FinvizBroadSnapshotRow("TEST", PerfQuarterPct: 20m, PerfHalfYearPct: 40m, PerfYearPct: 80m);
        Assert.NotNull(alpacaThreeWindow);
        Assert.NotNull(finvizRow.RsProxyScore);
        Assert.Equal(Math.Round(finvizRow.RsProxyScore!.Value, 4), Math.Round(alpacaThreeWindow!.Value, 4));
    }

    private static PreparationSession[] BuildWeekSessions() =>
    [
        new PreparationSession(new DateOnly(2026, 12, 11), true,  new DateTimeOffset(2026, 12, 11, 14, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 11, 21, 0, 0, TimeSpan.Zero)),
        new PreparationSession(new DateOnly(2026, 12, 12), false, default, default),
        new PreparationSession(new DateOnly(2026, 12, 13), false, default, default),
        new PreparationSession(new DateOnly(2026, 12, 14), true,  new DateTimeOffset(2026, 12, 14, 14, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 14, 21, 0, 0, TimeSpan.Zero)),
        new PreparationSession(new DateOnly(2026, 12, 15), true,  new DateTimeOffset(2026, 12, 15, 14, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero)),
        new PreparationSession(new DateOnly(2026, 12, 16), true,  new DateTimeOffset(2026, 12, 16, 14, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 16, 21, 0, 0, TimeSpan.Zero))
    ];

    // Builds an isolated AfterCloseStrategyScreenService for offline unit tests without network access.
    private static AfterCloseStrategyScreenService CreateScreenService(
        IPreparationCalendar calendar,
        IAfterCloseScreenStore store,
        TimeProvider clock,
        Func<string, CancellationToken, Task<FinvizBroadSnapshot>>? finvizOverride = null,
        Func<IReadOnlyList<string>, DateOnly, DateTimeOffset, CancellationToken, Task<Dictionary<string, IReadOnlyList<OhlcvBar>>>>? alpacaOverride = null)
    {
        var repoRoot = TestRepository.FindRoot();
        var tempRoot = Path.GetTempPath();
        var paths = new ProjectPaths(repoRoot, tempRoot, tempRoot);
        var archive = new FileSystemRawArchiveWriter(new RawArchiveOptions(tempRoot));
        var finviz = new FinvizClient(new HttpClient(), FinvizOptions.CreateDefault(), archive);
        var creds = new AlpacaCredentialProvider(new ConfigurationBuilder().Build());
        var runtimeFactory = new PaperRuntimeFactory(creds, paths);
        return new AfterCloseStrategyScreenService(
            paths, finviz, runtimeFactory, store, calendar, clock,
            NullLogger<AfterCloseStrategyScreenService>.Instance)
        {
            FinvizFetcherOverride = finvizOverride,
            AlpacaFetcherOverride = alpacaOverride
        };
    }

    // Builds synthetic daily bars for deterministic Alpaca-side verification tests.
    private static OhlcvBar[] BuildLinearBars(string ticker, decimal startPrice, decimal dailyStep, decimal rangePct, int count, decimal volume) =>
        BuildLinearBarsEndingOn(ticker, new DateOnly(2025, 1, 2).AddDays(count - 1), startPrice, dailyStep, rangePct, count, volume);

    // Builds synthetic daily bars whose final bar lands exactly on endDate (18:00 UTC = 13:00 NY, safely inside endDate in NY time).
    private static OhlcvBar[] BuildLinearBarsEndingOn(string ticker, DateOnly endDate, decimal startPrice, decimal dailyStep, decimal rangePct, int count, decimal volume)
    {
        var bars = new OhlcvBar[count];
        var startDay = endDate.AddDays(-(count - 1));
        for (var i = 0; i < count; i++)
        {
            var close = Math.Max(1m, startPrice + i * dailyStep);
            var half = close * (rangePct / 2m);
            var ts = new DateTimeOffset(startDay.AddDays(i).ToDateTime(new TimeOnly(18, 0)), TimeSpan.Zero);
            bars[i] = new OhlcvBar(ticker, ts, "1d", close, close + half, Math.Max(0.5m, close - half), close, volume);
        }
        return bars;
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset currentUtc = initialUtc;
        public void SetUtcNow(DateTimeOffset utc) => currentUtc = utc;
        public override DateTimeOffset GetUtcNow() => currentUtc;
    }

    private sealed class StubCalendar(PreparationSession[] sessions) : IPreparationCalendar
    {
        public Task<PreparationCalendar> LoadAsync(DateOnly start, DateOnly end, CancellationToken token) =>
            Task.FromResult(new PreparationCalendar(DateTimeOffset.UtcNow, "stub", sessions));
    }

    private sealed class ThrowingCalendar : IPreparationCalendar
    {
        public Task<PreparationCalendar> LoadAsync(DateOnly start, DateOnly end, CancellationToken token) =>
            throw new InvalidOperationException("Simulated calendar outage.");
    }

    private sealed class InMemoryAfterCloseStore : IAfterCloseScreenStore
    {
        private readonly List<SealedAfterCloseScreen> runs = [];
        public Task SaveAsync(SealedAfterCloseScreen snapshot, CancellationToken cancellationToken = default) { runs.Add(snapshot); return Task.CompletedTask; }
        public Task<SealedAfterCloseScreen?> LoadForSessionAsync(DateOnly targetSessionDate, CancellationToken cancellationToken = default) =>
            Task.FromResult(runs.Where(r => r.TargetSessionDate == targetSessionDate).OrderByDescending(r => r.CapturedAtUtc).FirstOrDefault());
        public Task<SealedAfterCloseScreen?> LoadLatestAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(runs.OrderByDescending(r => r.CapturedAtUtc).FirstOrDefault());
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
