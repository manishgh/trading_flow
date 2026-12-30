using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Application.Preparation;
using TradingFlow.Contracts.Preparation;
using TradingFlow.Data.ScreenCaptures;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Universe;
using TradingFlow.Finviz;
using TradingFlow.Web.Services;
using TradingFlow.Web.Services.ScreenCaptures;

namespace TradingFlow.Tests;

/// <summary>Exercises the approved screen rules and the complete archived after-close capture path with isolated fixtures.</summary>
public sealed class AfterCloseStrategyScreenTests
{
    [Fact]
    public void ParseBroadSnapshotCsv_ParsesVerifiedV152Columns_NormalizesAvgVolumeThousands_AndRejectsHtml()
    {
        const string csv = """
            "Ticker","Company","Sector","Market Cap","Performance (Quarter)","Performance (Half Year)","Performance (Year)","Average True Range","Volatility (Week)","Volatility (Month)","20-Day Simple Moving Average","50-Day Simple Moving Average","200-Day Simple Moving Average","52-Week High","52-Week Low","Average Volume","Relative Volume","Price","Volume","Industry","EPS Growth This Year","EPS Growth Quarter Over Quarter","Sales Growth Quarter Over Quarter","Institutional Ownership","Return on Equity"
            "AAPL","Apple Inc","Technology",4921323.22,1.67%,16.32%,21.80%,7.35,1.99%,1.93%,-3.34%,-2.12%,9.61%,-6.15%,39.12%,42565.00,0.97,338.65,41329068,"Consumer Electronics",10.50%,12.00%,8.00%,63.10%,150.20%
            "TINY","Tiny Corp","Health Care",-, -5.00%, -, -,0.20,8.50%,7.10%,-1.00%,-4.00%,-12.00%,-40.00%,10.00%,500.00,1.20,10.00,400000,"Biotechnology",-,-,-140.00%,5.00%,-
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
        Assert.Equal("Consumer Electronics", aapl.Industry);
        Assert.Equal(10.50m, aapl.EpsThisYearPct);
        Assert.Equal(12.00m, aapl.EpsQoQPct);
        Assert.Equal(8.00m, aapl.SalesQoQPct);
        Assert.Equal(63.10m, aapl.InstitutionalOwnershipPct);
        Assert.Equal(150.20m, aapl.RoePct);

        var tiny = rows[1];
        Assert.Null(tiny.MarketCapMillions);
        Assert.Equal(500_000m, tiny.AverageVolumeShares);
        Assert.Null(tiny.RsProxyScore);
        Assert.Null(tiny.EpsThisYearPct); // A Finviz dash stays blank and is never read as zero growth.
        Assert.Null(tiny.EpsQoQPct);
        Assert.Equal(-140.00m, tiny.SalesQoQPct);
        Assert.Null(tiny.RoePct);

        Assert.Throws<InvalidDataException>(() => FinvizClient.ParseBroadSnapshotCsv("<!DOCTYPE html><html></html>"));
    }

    [Fact]
    public void AfterCloseScreenEvaluator_ComputesBreadth_AppliesLooserPreFilter_AndVerifiesOnAlpacaBars()
    {
        var repoRoot = TestRepository.FindRoot();
        var catalog = StrategyScreeningCatalog.Load(Path.Combine(repoRoot, "configs", "paper", "strategy-screening-profiles.json"));
        Assert.Equal(8, catalog.Profiles.Count);
        Assert.Equal(4, catalog.Profiles.Count(p => p.IsWatchlist));
        Assert.All(catalog.Profiles.Where(p => !p.IsWatchlist), p => Assert.True(p.FinvizPreFilter.MinMarketCapMillions >= 10_000m,
            $"Strategy profile '{p.ProfileId}' must enforce $10B+ minimum market cap."));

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
    // A reduced, malformed, truncated or duplicated Finviz export must never be treated as a smaller valid selection.
    public void ParseBroadSnapshotCsv_RejectsStructuralCoverageFailures()
    {
        const string header = "Ticker,Company,Sector,Market Cap,Performance (Quarter),Performance (Half Year),Performance (Year),Average True Range,Volatility (Week),Volatility (Month),20-Day Simple Moving Average,50-Day Simple Moving Average,200-Day Simple Moving Average,52-Week High,52-Week Low,Average Volume,Relative Volume,Price,Volume,Industry,EPS Growth This Year,EPS Growth Quarter Over Quarter,Sales Growth Quarter Over Quarter,Institutional Ownership,Return on Equity";
        const string row = "AAPL,Apple,Tech,50000,20%,30%,40%,1,2%,2%,1%,2%,3%,-1%,4%,3000,0.9,150,3000000,Consumer Electronics,10%,12%,8%,60%,150%";
        Assert.NotEmpty(FinvizClient.ParseBroadSnapshotCsv(header + "\n" + row));
        // A query that drops a fundamental column must fail the export instead of reading every value as blank.
        Assert.Throws<InvalidDataException>(() => FinvizClient.ParseBroadSnapshotCsv(
            header.Replace(",Return on Equity", "") + "\n" + row[..row.LastIndexOf(',')]));
        Assert.Throws<InvalidDataException>(() => FinvizClient.ParseBroadSnapshotCsv(header + "\n" + row.Replace(",12%,", ",twelve,")));
        Assert.Throws<InvalidDataException>(() => FinvizClient.ParseBroadSnapshotCsv("Ticker,Price\nAAPL,10"));
        Assert.Throws<InvalidDataException>(() => FinvizClient.ParseBroadSnapshotCsv(header + "\nAAPL,Apple"));
        Assert.Throws<InvalidDataException>(() => FinvizClient.ParseBroadSnapshotCsv(header + "\nAAPL,\"Apple"));
        Assert.Throws<InvalidDataException>(() => FinvizClient.ParseBroadSnapshotCsv(header + "\n" + row + "\n" + row));
        Assert.Throws<InvalidDataException>(() => FinvizClient.ParseBroadSnapshotCsv(header.Replace("Price", "Ticker") + "\n" + row));
        Assert.Throws<InvalidDataException>(() => FinvizClient.ParseBroadSnapshotCsv(header + "\n" + row.Replace(",150,", ",malformed,")));
        Assert.Throws<InvalidDataException>(() => FinvizClient.NormalizeBroadLiquidQuery(FinvizClient.DefaultBroadLiquidQuery + "&r=21"));
    }

    [Fact]
    // Matching an old unversioned profile or an unreviewed version would let a different strategy reuse yesterday's rule.
    public void StrategyScreeningCatalog_RequiresExactVersion()
    {
        var profile = new StrategyScreeningProfile("nightly", ["technical.a@1.2.0"], new FinvizPreFilterRules(),
            new AlpacaAuthoritativeScreenRules(10m, 20m));
        var catalog = new StrategyScreeningCatalog("v=152", new BreadthBaseConfig(), [profile]);
        Assert.Same(profile, catalog.FindProfileForStrategy("technical.a", "1.2.0"));
        Assert.Null(catalog.FindProfileForStrategy("technical.a"));
        Assert.Null(catalog.FindProfileForStrategy("technical.a", "2.0.0"));
        Assert.Throws<InvalidOperationException>(() =>
            (catalog with { Profiles = [profile with { Strategies = ["technical.a"] }] }).Validate());
    }

    [Fact]
    // New nullable columns leave legacy records visible but unable to authorize any ticker; tampering also fails closed.
    public async Task SqliteAfterCloseScreenStore_UpgradesLegacyRows_AndRejectsChangedMembers()
    {
        var tempDb = Path.Combine(Path.GetTempPath(), $"tf-afterclose-{Guid.NewGuid():N}.db");
        try
        {
            await using var connection = new SqliteConnection($"Data Source={tempDb}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE AfterCloseScreenRuns (
                    RunId TEXT PRIMARY KEY, TargetSessionDate TEXT NOT NULL, CapturedAtUtc TEXT NOT NULL,
                    Status TEXT NOT NULL, FailureReason TEXT NULL, FinvizArchiveRef TEXT NULL,
                    FinvizPayloadSha256 TEXT NULL, FinvizTotalRows INTEGER NOT NULL,
                    BreadthJson TEXT NULL, ProfilesMetaJson TEXT NOT NULL
                );
                INSERT INTO AfterCloseScreenRuns VALUES (
                    '12222222-2222-2222-2222-222222222222', '2026-12-15', '2026-12-14T20:00:00.0000000+00:00',
                    'succeeded', NULL, NULL, NULL, 1, NULL, '[]');
                """;
            await command.ExecuteNonQueryAsync();

            using var store = new SqliteAfterCloseScreenStore(tempDb);
            var target = new DateOnly(2026, 12, 15);
            var legacy = Assert.IsType<SealedAfterCloseScreen>(await store.LoadForSessionAsync(target));
            Assert.False(legacy.IsUsable);
            Assert.Contains("predates", legacy.RejectedEvidenceReason);
            var clock = new FakeTimeProvider(CaptureStart);
            using var service = CreateScreenService(store, clock);
            var created = await service.RunAfterCloseAsync();
            Assert.Equal("succeeded", created.Status);
            var retained = Assert.IsType<SealedAfterCloseScreen>(await store.LoadForSessionAsync(target));
            Assert.Equal(created.RunId, retained.RunId);
            Assert.Equal(created.EvidenceHash, retained.EvidenceHash);
            Assert.Null(retained.GetEvidenceRejection());
            Assert.Contains("AAPL", retained.AllVerifiedTickers());

            command.CommandText = "UPDATE StrategyScreenMembers SET Score = '999999' WHERE Ticker = 'AAPL';";
            Assert.True(await command.ExecuteNonQueryAsync() > 0);
            var rejected = Assert.IsType<SealedAfterCloseScreen>(await store.LoadForSessionAsync(target));
            Assert.False(rejected.IsUsable);
            Assert.Contains("member fingerprint", rejected.RejectedEvidenceReason);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempDb)) File.Delete(tempDb);
        }
    }

    [Theory]
    [InlineData("CapturedAtUtc = 'invalid capture time'", "malformed run ID, session date or timestamp")]
    [InlineData("SourceSessionDate = 'invalid source date'", "malformed run ID, session date or timestamp")]
    [InlineData("CompletedAtUtc = 'invalid completion time'", "malformed run ID, session date or timestamp")]
    [InlineData("ProfilesMetaJson = '[{\"profileId\":null,\"strategies\":[]}]'", "omitted its profile ID")]
    // An unreadable field leaves the original attempt inspectable and permits a later, intact capture for the same session.
    public async Task SqliteAfterCloseScreenStore_ReportsMalformedFieldsAndAllowsRecapture(string update, string reason)
    {
        var tempDb = Path.Combine(Path.GetTempPath(), $"tf-afterclose-{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqliteAfterCloseScreenStore(tempDb);
            var clock = new FakeTimeProvider(CaptureStart);
            using var service = CreateScreenService(store, clock);
            var original = await service.RunAfterCloseAsync();
            Assert.True(original.IsUsable);
            await using var connection = new SqliteConnection($"Data Source={tempDb}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"UPDATE AfterCloseScreenRuns SET {update} WHERE RunId = @original;";
            command.Parameters.AddWithValue("@original", original.RunId.ToString("D"));
            Assert.Equal(1, await command.ExecuteNonQueryAsync());

            var review = await service.LoadAsync(CaptureStart, true);
            Assert.Equal(original.RunId, review.Screen?.RunId);
            Assert.Contains(reason, review.RefusalReason);
            Assert.False(review.Screen!.IsUsable);

            clock.SetUtcNow(CaptureStart.AddMinutes(1));
            var recaptured = await service.RunAfterCloseAsync();
            Assert.NotEqual(original.RunId, recaptured.RunId);
            Assert.Equal(recaptured.RunId, (await store.LoadForSessionAsync(original.TargetSessionDate))?.RunId);
            command.CommandText = "SELECT COUNT(*) FROM AfterCloseScreenRuns WHERE RunId = @original;";
            Assert.Equal(1L, await command.ExecuteScalarAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempDb)) File.Delete(tempDb);
        }
    }

    [Fact]
    // Friday and early-close windows use the next calendar opening, close plus thirty minutes, and exact explicit targets.
    public async Task Clock_HandlesEarlyCloseWeekendAndHoliday_AndRefusesIncompleteCalendar()
    {
        using var service = CreateScreenService(new InMemoryAfterCloseStore(), new FakeTimeProvider(CaptureStart));
        var beforeMondayOpen = new DateTimeOffset(2026, 12, 14, 14, 29, 0, TimeSpan.Zero);
        Assert.Equal((new DateOnly(2026, 12, 11), new DateOnly(2026, 12, 14)),
            await service.ResolveSessionBoundsAsync(beforeMondayOpen, null, default));
        Assert.Equal((new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 15)),
            await service.ResolveSessionBoundsAsync(CaptureStart, null, default));
        var early = new DateTimeOffset(2026, 12, 15, 18, 30, 0, TimeSpan.Zero);
        Assert.Equal((new DateOnly(2026, 12, 15), new DateOnly(2026, 12, 16)),
            await service.ResolveSessionBoundsAsync(early, null, default));
        Assert.Equal((new DateOnly(2026, 12, 24), new DateOnly(2026, 12, 28)),
            await service.ResolveSessionBoundsAsync(new DateTimeOffset(2026, 12, 26, 19, 0, 0, TimeSpan.Zero), null, default));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveSessionBoundsAsync(early.AddSeconds(-1), null, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveSessionBoundsAsync(beforeMondayOpen.AddMinutes(1), null, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveSessionBoundsAsync(CaptureStart, new DateOnly(2026, 12, 16), default));
        using var incomplete = CreateScreenService(new InMemoryAfterCloseStore(), new FakeTimeProvider(CaptureStart), calendar: new StubCalendar(true));
        Assert.Contains("calendar", (await incomplete.RunAfterCloseAsync()).FailureReason);
    }

    [Theory]
    [InlineData(true, false, true, false, true, "market feeds")]
    [InlineData(true, true, false, false, true, "Finviz export credential")]
    [InlineData(true, true, true, true, true, "UI fixtures")]
    [InlineData(true, true, true, false, false, "Alpaca SIP credentials")]
    // Manual and scheduled refusal precedes the provider network path for hosts without permission or credentials.
    public async Task Capture_PermissionsDeclineManualAndScheduled(bool requested, bool feeds, bool finvizCredential,
        bool fixtures, bool alpacaCredential, string reason)
    {
        var calls = 0;
        var clock = new FakeTimeProvider(CaptureStart);
        var options = new FinvizScreenCaptureOptions(requested, feeds, finvizCredential, fixtures);
        using var service = CreateScreenService(new InMemoryAfterCloseStore(), clock, finviz: (_, _) =>
        {
            calls++;
            throw new InvalidOperationException("Should never fetch.");
        }, options: options, alpacaCredential: alpacaCredential);
        var hosted = new AfterCloseStrategyScreenHostedService(service, options, clock, NullLogger<AfterCloseStrategyScreenHostedService>.Instance);
        Assert.Contains(reason, (await service.RunAfterCloseAsync()).FailureReason);
        Assert.False(await hosted.TryRunIfDueAsync(default));
        Assert.Equal(0, calls);
    }

    [Fact]
    // Missing symbols and an unproved start of a short series both prevent publication of the affected profile.
    public async Task Capture_WithholdsProfilesWithMissingSymbolsOrUnprovedShortHistory()
    {
        var clock = new FakeTimeProvider(CaptureStart);
        using var incomplete = CreateScreenService(new InMemoryAfterCloseStore(), clock,
            finviz: (query, _) => Task.FromResult(Finviz(query, clock, "AAPL", "MSFT")));
        var partial = await incomplete.RunAfterCloseAsync();
        AssertEveryShortlistedProfileWithheld(partial);
        Assert.Contains(partial.Profiles, profile => profile.FailureReason?.Contains("no raw daily bars for MSFT", StringComparison.Ordinal) == true);

        using var shortHistory = CreateScreenService(new InMemoryAfterCloseStore(), clock,
            alpaca: (_, source, _, _) => Task.FromResult(Sip(clock, SessionBars("AAPL", source, 35))));
        var shortResult = await shortHistory.RunAfterCloseAsync();
        var withheld = shortResult.Profiles.Single(profile => profile.ProfileId == "largecap-squeeze-long");
        Assert.False(withheld.IsUsable);
        Assert.True(withheld.RetryableFailure);
        Assert.Contains("AAPL cover 35 consecutive New York sessions", withheld.FailureReason);
        Assert.Contains("this profile requires 253", withheld.FailureReason);
        Assert.Contains("no listing-date evidence", withheld.FailureReason);
    }

    [Fact]
    // Individual recent IPOs/relistings with clean contiguous raw SIP bars through sourceSession are excluded without failing established large-cap candidates.
    public async Task Capture_ExcludesRecentShortHistorySymbols_WhenEstablishedCandidatesMeetDepth()
    {
        var clock = new FakeTimeProvider(CaptureStart);
        using var mixed = CreateScreenService(new InMemoryAfterCloseStore(), clock,
            finviz: (query, _) => Task.FromResult(Finviz(query, clock, "AAPL", "NEWIPO")),
            alpaca: (_, source, _, _) => Task.FromResult(new AfterCloseStrategyScreenService.AlpacaScreenInput(
                new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.Ordinal)
                {
                    ["AAPL"] = SessionBars("AAPL", source, 260),
                    ["NEWIPO"] = SessionBars("NEWIPO", source, 17)
                },
                [new AfterCloseProviderPage("raw-archive:sip-fixture", Hash('b'), clock.GetUtcNow(), clock.GetUtcNow(), 200)],
                new Dictionary<string, string>(StringComparer.Ordinal))));

        var result = await mixed.RunAfterCloseAsync();
        Assert.Equal("succeeded", result.Status);
        var longProfile = result.Profiles.Single(profile => profile.ProfileId == "largecap-squeeze-long");
        Assert.True(longProfile.IsUsable);
        Assert.Equal(2, longProfile.FinvizPreFilterCount);
        Assert.Equal(1, longProfile.AlpacaVerifiedCount);
        Assert.Equal(["AAPL"], longProfile.VerifiedMembers.Select(member => member.Ticker).ToArray());

        // A SIP defect (gap) on the short-history symbol must still fail the profile closed even when AAPL is complete.
        using var gappedMixed = CreateScreenService(new InMemoryAfterCloseStore(), clock,
            finviz: (query, _) => Task.FromResult(Finviz(query, clock, "AAPL", "NEWIPO")),
            alpaca: (_, source, _, _) =>
            {
                var shortBars = SessionBars("NEWIPO", source, 17).ToList();
                shortBars.RemoveAt(5);
                return Task.FromResult(new AfterCloseStrategyScreenService.AlpacaScreenInput(
                    new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.Ordinal)
                    {
                        ["AAPL"] = SessionBars("AAPL", source, 260),
                        ["NEWIPO"] = shortBars
                    },
                    [new AfterCloseProviderPage("raw-archive:sip-fixture", Hash('b'), clock.GetUtcNow(), clock.GetUtcNow(), 200)],
                    new Dictionary<string, string>(StringComparer.Ordinal)));
            });
        var gappedResult = await gappedMixed.RunAfterCloseAsync();
        Assert.False(gappedResult.Profiles.Single(profile => profile.ProfileId == "largecap-squeeze-long").IsUsable);
    }

    [Fact]
    // A fully observed candidate can fail an actual liquidity rule and yield a verified empty profile.
    public async Task Capture_CompleteLowLiquidityHistoryProducesVerifiedEmpty()
    {
        var clock = new FakeTimeProvider(CaptureStart);
        using var complete = CreateScreenService(new InMemoryAfterCloseStore(), clock,
            alpaca: (_, source, _, _) => Task.FromResult(Sip(clock,
                SessionBars("AAPL", source, 260).Select(bar => bar with { Volume = 1m }).ToArray())));
        var valid = await complete.RunAfterCloseAsync();
        Assert.Equal("succeeded", valid.Status);
        Assert.True(valid.Profiles.Single(profile => profile.ProfileId == "largecap-squeeze-long").IsVerifiedEmpty);

        var review = await complete.LoadAsync(CaptureStart, true);
        var longOutcome = valid.Profiles.Single(profile => profile.ProfileId == "largecap-squeeze-long");
        var identity = Assert.Single(longOutcome.StrategyIdentities!);
        Assert.True(review.TryGetProfile(identity, out _, out _));
        Assert.False(review.TryGetProfile(new StrategyArtifactIdentity(identity.StrategyId, identity.SemanticVersion, Hash('d')), out _, out _));
        Assert.False(review.TryGetProfile(new StrategyArtifactIdentity(identity.StrategyId, "9.0.0", identity.ContentSha256), out _, out _));
        Assert.NotNull((await complete.LoadAsync(CaptureStart, false)).RefusalReason);
    }

    [Fact]
    // Watchlist profiles are screened, sealed and re-verified like strategy profiles, yet no strategy lookup reaches their members.
    public async Task Capture_SealsWatchlistProfiles_WithoutExposingMembersToStrategies()
    {
        var clock = new FakeTimeProvider(CaptureStart);
        using var service = CreateScreenService(new InMemoryAfterCloseStore(), clock, finviz: (query, _) =>
        {
            var snapshot = Finviz(query, clock, "AAPL");
            return Task.FromResult(snapshot with
            {
                Rows = snapshot.Rows.Select(row => row with
                {
                    Industry = "Consumer Electronics", EpsQoQPct = 30m, EpsThisYearPct = 30m, SalesQoQPct = 30m
                }).ToArray()
            });
        });

        var result = await service.RunAfterCloseAsync();
        Assert.Null(result.GetEvidenceRejection());
        var pure = result.Profiles.Single(profile => profile.ProfileId == "minervini-stage2-pure");
        var growth = result.Profiles.Single(profile => profile.ProfileId == "minervini-stage2-growth");
        var builder = result.Profiles.Single(profile => profile.ProfileId == "oneil-watchlist-builder");
        var ready = result.Profiles.Single(profile => profile.ProfileId == "oneil-ready-breakout");
        Assert.All(new[] { pure, growth, builder, ready }, profile =>
        {
            Assert.True(profile.IsUsable);
            Assert.Empty(profile.Strategies);
            Assert.Empty(profile.StrategyIdentities!);
        });
        Assert.Equal(["AAPL"], pure.VerifiedMembers.Select(member => member.Ticker).ToArray());
        Assert.Equal(["AAPL"], growth.VerifiedMembers.Select(member => member.Ticker).ToArray());
        Assert.True(builder.IsVerifiedEmpty);   // Blank ROE and institutional ownership drop AAPL only, not the profile.
        Assert.True(ready.IsVerifiedEmpty);     // One stock alone cannot show a three-stock industry group.

        var review = await service.LoadAsync(CaptureStart, true);
        Assert.Null(review.RefusalReason);
        Assert.Null(review.GetProfileRefusal(pure));
        Assert.Equal("succeeded", result.Status);
        Assert.DoesNotContain(result.AllVerifiedTickers(), ticker => ticker != "AAPL");
        // Every configured strategy binding resolves to its own strategy profile, never to a watchlist.
        foreach (var owner in result.Profiles.Where(profile => !profile.IsWatchlist))
            foreach (var binding in owner.Strategies)
            {
                Assert.True(StrategyScreeningCatalog.TryParseBinding(binding, out var id, out var version));
                Assert.True(result.TryGetProfileForStrategy(id, version, out var found));
                Assert.Same(owner, found);
            }
    }

    // One stock without a closing price is left out of a watchlist and named; more than 5% of the stocks fail the list,
    // and a strategy's list still needs every stock.
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task Capture_WatchlistLeavesOutAStockWithoutAClosingPrice(int withoutClose, bool usable)
    {
        var clock = new FakeTimeProvider(CaptureStart);
        string[] tickers = ["AAPL", "MSFT", "NVDA", "VRNS"];
        var store = new InMemoryAfterCloseStore();
        using var service = CreateScreenService(store, clock, finviz: (query, _) => Task.FromResult(Finviz(query, clock, tickers)),
            alpaca: (_, source, _, _) => Task.FromResult(new AfterCloseStrategyScreenService.AlpacaScreenInput(
                tickers.Select((ticker, index) => (ticker, HasClose: index < tickers.Length - withoutClose)).ToDictionary(item => item.ticker,
                    item => (IReadOnlyList<OhlcvBar>)SessionBars(item.ticker, source, 260).SkipLast(item.HasClose ? 0 : 1).ToArray(), StringComparer.Ordinal),
                [new AfterCloseProviderPage("raw-archive:sip-fixture", Hash('b'), clock.GetUtcNow(), clock.GetUtcNow(), 200)],
                new Dictionary<string, string>(StringComparer.Ordinal))));

        var result = await service.RunAfterCloseAsync();

        var pure = result.Profiles.Single(profile => profile.ProfileId == "minervini-stage2-pure");
        Assert.Equal(usable, pure.IsUsable);
        if (usable)
            Assert.StartsWith("Alpaca SIP raw daily bars for VRNS do not include the 2026-12-14 New York close", pure.LeftOut);
        if (usable)
            Assert.Equal(["AAPL", "MSFT", "NVDA"], pure.VerifiedMembers.Select(member => member.Ticker).Order());
        else
            Assert.Contains("More than 1 of 4 stocks", pure.FailureReason);
        Assert.False(result.Profiles.Single(profile => profile.ProfileId == "largecap-squeeze-long").IsUsable);
        Assert.Null(result.GetEvidenceRejection());
        if (usable)
            Assert.NotNull((result with { Profiles = result.Profiles.Select(profile => profile with { LeftOut = null }).ToArray() }).GetEvidenceRejection());
    }

    // On 29 December 2026 one new stock without a 50-day average emptied all four watchlists. It is left out and named; a strategy's list still needs every stock.
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task Capture_WatchlistLeavesOutAStockFinvizHasNoValueFor(int incomplete, bool usable)
    {
        var clock = new FakeTimeProvider(CaptureStart);
        string[] tickers = ["AAPL", "MSFT", "MICC", "ANT"];
        using var service = CreateScreenService(new InMemoryAfterCloseStore(), clock, finviz: (query, _) =>
        {
            var snapshot = Finviz(query, clock, tickers);
            return Task.FromResult(snapshot with { Rows = snapshot.Rows.Select(row => Array.IndexOf(tickers, row.Ticker) is var index && index is >= 2 && index < 2 + incomplete ? row with { Sma50Pct = null } : row).ToArray() });
        }, alpaca: (_, source, _, _) => Task.FromResult(new AfterCloseStrategyScreenService.AlpacaScreenInput(
            tickers.ToDictionary(ticker => ticker, ticker => (IReadOnlyList<OhlcvBar>)SessionBars(ticker, source, 260).ToArray(), StringComparer.Ordinal),
            [new AfterCloseProviderPage("raw-archive:sip-fixture", Hash('b'), clock.GetUtcNow(), clock.GetUtcNow(), 200)], new Dictionary<string, string>(StringComparer.Ordinal))));

        var result = await service.RunAfterCloseAsync();

        var pure = result.Profiles.Single(profile => profile.ProfileId == "minervini-stage2-pure");
        Assert.Equal(usable, pure.IsUsable);
        if (usable)
        {
            Assert.Equal("Finviz has no complete values for MICC.", pure.LeftOut);
            Assert.DoesNotContain(pure.VerifiedMembers, member => member.Ticker == "MICC");
            Assert.NotEmpty(pure.VerifiedMembers);
        }
        else Assert.Contains("MICC", pure.FailureReason);
        Assert.Null(result.GetEvidenceRejection());
    }

    [Fact]
    // A failing watchlist must neither block saving a recovered strategy universe nor schedule all-night recaptures.
    public async Task Capture_WatchlistFailureNeitherBlocksStrategyRecoveryNorRetries()
    {
        var clock = new FakeTimeProvider(CaptureStart);
        var store = new InMemoryAfterCloseStore();
        var finvizRequests = 0;
        var attempt = 0;
        using var service = CreateScreenService(store, clock,
            finviz: (query, _) =>
            {
                finvizRequests++;
                // BIG and VOLA sit below their 50-day average, so only strategy profiles take them; VOLA's 8% weekly
                // volatility also keeps it out of stable-largecap-reversion. SMALL is a $500M stage-2 stock: Link D only.
                var big = new FinvizBroadSnapshotRow("BIG", MarketCapMillions: 50_000m, Price: 160m, AverageVolumeShares: 3_000_000m,
                    VolatilityWeekPct: 2m, Sma50Pct: -2m, Sma200Pct: 10m, High52WPct: -8m, Low52WPct: 35m);
                var vola = big with { Ticker = "VOLA", VolatilityWeekPct = 8m };
                var small = new FinvizBroadSnapshotRow("SMALL", MarketCapMillions: 500m, Price: 60m, AverageVolumeShares: 1_000_000m,
                    VolatilityWeekPct: 3m, Sma50Pct: 5m, Sma200Pct: 20m, High52WPct: -4m, Low52WPct: 60m);
                return Task.FromResult(Finviz(query, clock, "AAPL") with { Rows = [big, vola, small] });
            },
            alpaca: (_, source, _, _) =>
            {
                // First attempt: VOLA has no bars, so the squeeze profiles fail (retryable) while stable-largecap-reversion
                // and Link D verify. Second attempt: VOLA recovers but SMALL has no bars, so only Link D fails.
                string[] present = ++attempt == 1 ? ["BIG", "SMALL"] : ["BIG", "VOLA"];
                return Task.FromResult(new AfterCloseStrategyScreenService.AlpacaScreenInput(
                    present.ToDictionary(ticker => ticker, ticker => (IReadOnlyList<OhlcvBar>)SessionBars(ticker, source, 260), StringComparer.Ordinal),
                    [new AfterCloseProviderPage("raw-archive:sip-fixture", Hash('b'), clock.GetUtcNow(), clock.GetUtcNow(), 200)],
                    new Dictionary<string, string>(StringComparer.Ordinal)));
            });

        var first = await service.RunAfterCloseAsync();
        Assert.True(first.IsUsable);
        Assert.True(first.Profiles.Single(profile => profile.ProfileId == "stable-largecap-reversion").IsUsable);
        Assert.True(first.Profiles.Single(profile => profile.ProfileId == "minervini-stage2-pure").IsUsable);
        Assert.False(first.Profiles.Single(profile => profile.ProfileId == "largecap-squeeze-long").IsUsable);

        clock.SetUtcNow(CaptureStart.AddMinutes(10));
        var recovered = await service.RunAfterCloseAsync();
        var pure = recovered.Profiles.Single(profile => profile.ProfileId == "minervini-stage2-pure");
        Assert.False(pure.IsUsable);
        Assert.False(pure.RetryableFailure);
        Assert.True(recovered.Profiles.Single(profile => profile.ProfileId == "largecap-squeeze-long").IsUsable);
        Assert.Equal(recovered.RunId, (await store.LoadLatestAsync())!.RunId);

        clock.SetUtcNow(CaptureStart.AddMinutes(21));
        Assert.Equal(recovered.RunId, (await service.RunAfterCloseAsync()).RunId);
        Assert.Equal(2, finvizRequests);
    }

    [Theory]
    [InlineData("adjusted")]
    [InlineData("stale")]
    [InlineData("gap")]
    // Strict source provenance and contiguous exchange dates must hold for each individual shortlist member.
    public async Task Capture_WithholdsAdjustedOrIncompleteSeries(string defect)
    {
        var clock = new FakeTimeProvider(CaptureStart);
        using var service = CreateScreenService(new InMemoryAfterCloseStore(), clock,
            alpaca: (_, source, _, _) =>
            {
                var bars = SessionBars("AAPL", source, 260).ToList();
                switch (defect)
                {
                    case "adjusted":
                        bars[^1] = bars[^1] with { AdjustmentPolicy = "all" };
                        break;
                    case "stale":
                        bars.RemoveAt(bars.Count - 1);
                        break;
                    case "gap":
                        bars.RemoveAt(50);
                        break;
                }
                return Task.FromResult(Sip(clock, bars));
            });
        var result = await service.RunAfterCloseAsync();
        AssertEveryShortlistedProfileWithheld(result);
        Assert.False(result.Profiles.Single(profile => profile.ProfileId == "largecap-squeeze-long").IsUsable);
    }

    [Fact]
    // Failed attempts cannot poison later capture. Concurrent clicks share the settled evidence and permanent RS withholding does not cause reruns.
    public async Task Capture_RechecksUnderLockAndLeavesOutThePausedScreen()
    {
        var clock = new FakeTimeProvider(CaptureStart.AddSeconds(-1));
        var store = new InMemoryAfterCloseStore();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        using var service = CreateScreenService(store, clock, finviz: async (query, ct) =>
        {
            if (++requests == 1) throw new InvalidOperationException("Finviz did not give an HTTP response.");
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Finviz(query, clock, "AAPL");
        });
        var hosted = new AfterCloseStrategyScreenHostedService(service, Enabled, clock, NullLogger<AfterCloseStrategyScreenHostedService>.Instance);

        Assert.Equal("refused", (await service.RunAfterCloseAsync()).Status);
        Assert.Null(await store.LoadLatestAsync());
        clock.SetUtcNow(CaptureStart);
        Assert.True(await hosted.TryRunIfDueAsync(default));
        clock.SetUtcNow(CaptureStart.AddMinutes(1));
        Assert.False(await hosted.TryRunIfDueAsync(default));
        var manualCooldown = await service.RunAfterCloseAsync();
        Assert.Equal("refused", manualCooldown.Status);
        Assert.Contains("Retry after", manualCooldown.FailureReason);
        Assert.Equal(1, requests);
        clock.SetUtcNow(CaptureStart.AddMinutes(10));
        var first = service.RunAfterCloseAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = service.RunAfterCloseAsync();
        release.TrySetResult();
        var verified = await first;
        Assert.Equal(verified.RunId, (await second).RunId);
        Assert.Equal("succeeded", verified.Status);
        Assert.DoesNotContain(verified.Profiles, profile => profile.ProfileId == "highbeta-stage2-leaders"); // Paused: its strength rule cannot be calculated yet.
        Assert.True(verified.Profiles.Single(profile => profile.ProfileId == "largecap-squeeze-long").IsUsable);
        var review = await service.LoadAsync(clock.GetUtcNow(), nextSessionForReview: true);
        Assert.False(review.TryGetProfile(new StrategyArtifactIdentity("technical.minervini-vcp", "1.0.0", Hash('a')), out _, out var pausedReason));
        Assert.Contains("highbeta-stage2-leaders is paused. Relative strength", pausedReason);

        clock.SetUtcNow(CaptureStart.AddHours(1));
        Assert.False(await hosted.TryRunIfDueAsync(default));
        Assert.Equal(2, requests);
    }

    [Fact]
    // A provider failure from a manual request also cools scheduled work after the capture service is recreated.
    public async Task Capture_ManualFailureCoolsBothEntryPointsAcrossRestart()
    {
        var clock = new FakeTimeProvider(CaptureStart);
        var store = new InMemoryAfterCloseStore();
        using (var initial = CreateScreenService(store, clock, finviz: (_, _) =>
            throw new InvalidOperationException("Finviz did not give an HTTP response.")))
            Assert.Equal("failed", (await initial.RunAfterCloseAsync()).Status);

        var requests = 0;
        using var restarted = CreateScreenService(store, clock, finviz: (query, _) =>
        {
            requests++;
            return Task.FromResult(Finviz(query, clock, "AAPL"));
        });
        var hosted = new AfterCloseStrategyScreenHostedService(restarted, Enabled, clock, NullLogger<AfterCloseStrategyScreenHostedService>.Instance);
        clock.SetUtcNow(CaptureStart.AddMinutes(9));
        Assert.False(await hosted.TryRunIfDueAsync(default));
        Assert.Equal("refused", (await restarted.RunAfterCloseAsync()).Status);
        Assert.Equal(0, requests);
        clock.SetUtcNow(CaptureStart.AddMinutes(10));
        Assert.True(await hosted.TryRunIfDueAsync(default));
        Assert.Equal(1, requests);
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

    private static readonly DateTimeOffset CaptureStart = new(2026, 12, 14, 21, 30, 0, TimeSpan.Zero);
    private static readonly FinvizScreenCaptureOptions Enabled = new(true, true, true, false);

    // Opens an isolated service with explicit host opt-ins, checked-in strategy bindings and stubbed provider receipts.
    private static AfterCloseStrategyScreenService CreateScreenService(IAfterCloseScreenStore store, FakeTimeProvider clock,
        Func<string, CancellationToken, Task<FinvizBroadSnapshot>>? finviz = null,
        Func<IReadOnlyList<string>, DateOnly, DateTimeOffset, CancellationToken, Task<AfterCloseStrategyScreenService.AlpacaScreenInput>>? alpaca = null,
        FinvizScreenCaptureOptions? options = null, bool alpacaCredential = true, IPreparationCalendar? calendar = null)
    {
        var root = TestRepository.FindRoot();
        var temp = Path.GetTempPath();
        var paths = new ProjectPaths(root, temp, temp);
        var archive = new FileSystemRawArchiveWriter(new RawArchiveOptions(temp));
        var client = new FinvizClient(new HttpClient(), FinvizOptions.CreateDefault() with { AuthToken = "fixture" }, archive);
        var credentials = new AlpacaCredentialProvider(new ConfigurationBuilder().Build(), _ => alpacaCredential ? "fixture" : "");
        var catalog = new StrategyArtifactCatalog(root, Path.Combine(root, "configs", "strategy-catalog.json"), new SimpleYamlReader());
        return new AfterCloseStrategyScreenService(paths, client, new PaperRuntimeFactory(credentials, paths),
            store, calendar ?? new StubCalendar(), clock, NullLogger<AfterCloseStrategyScreenService>.Instance,
            options ?? Enabled, credentials, catalog)
        {
            FinvizFetcherOverride = finviz ?? ((query, _) => Task.FromResult(Finviz(query, clock, "AAPL"))),
            AlpacaFetcherOverride = alpaca ?? ((_, source, _, _) => Task.FromResult(Sip(clock, SessionBars("AAPL", source, 260))))
        };
    }

    // Produces a realistic broad-screen row with the fields required by the three non-percentile profiles.
    private static FinvizBroadSnapshot Finviz(string query, TimeProvider clock, params string[] symbols) => new(
        symbols.Select(symbol => new FinvizBroadSnapshotRow(symbol, MarketCapMillions: 50_000m, Price: 160m,
            AverageVolumeShares: 3_000_000m, VolatilityWeekPct: 2m, Sma50Pct: 2m, Sma200Pct: 10m,
            High52WPct: -3m, Low52WPct: 35m)).ToArray(), clock.GetUtcNow(), query, "raw-archive:finviz-fixture",
        Hash('a'), clock.GetUtcNow());

    // Pairs raw synthetic bars and an explicit archived final SIP page for the same attempt.
    private static AfterCloseStrategyScreenService.AlpacaScreenInput Sip(TimeProvider clock, IReadOnlyList<OhlcvBar> bars) => new(
        new Dictionary<string, IReadOnlyList<OhlcvBar>> { ["AAPL"] = bars },
        [new AfterCloseProviderPage("raw-archive:sip-fixture", Hash('b'), clock.GetUtcNow(), clock.GetUtcNow(), 200)],
        new Dictionary<string, string>());

    // Uses the same fixture exchange dates as the service, including closed days, with exactly one bar per trading day.
    private static OhlcvBar[] SessionBars(string ticker, DateOnly source, int count) =>
        Enumerable.Range(0, 401).Select(offset => source.AddDays(offset - 400))
            .Where(IsTradingDate).TakeLast(count)
            .Select((date, index) =>
            {
                var close = 80m + index * 0.3m;
                return new OhlcvBar(ticker, Utc(date, 18), "1d", close, close * 1.015m, close * 0.985m,
                    close, 3_000_000m, "sip", "raw");
            }).ToArray();

    // Profiles that shortlisted a defective symbol must be withheld and the screen fails, because strategy profiles alone
    // decide its status. Only watchlists whose Finviz pre-filter selected nobody (the fixture row has no fundamentals)
    // may stay usable, and then empty, or a watchlist that names the stock it left out.
    private static void AssertEveryShortlistedProfileWithheld(SealedAfterCloseScreen result)
    {
        Assert.Equal("failed", result.Status);
        Assert.False(result.IsUsable);
        Assert.Contains(result.Profiles, profile => profile.FinvizPreFilterCount > 0);
        Assert.All(result.Profiles.Where(profile => profile.FinvizPreFilterCount > 0 && profile.LeftOut is null), profile => Assert.False(profile.IsUsable));
        Assert.All(result.Profiles.Where(profile => profile.IsUsable && profile.LeftOut is null), profile => Assert.True(profile.IsVerifiedEmpty));
    }

    // A stable fake digest is sufficient for in-memory provider fixtures and exact-identity mismatch tests.
    private static string Hash(char digit) => new(digit, 64);

    // The test calendar explicitly closes weekdays chosen to simulate Christmas and ordinary weekend dates.
    private static bool IsTradingDate(DateOnly date) =>
        date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && date != new DateOnly(2026, 12, 25);

    // December fixture clock times are UTC because New York is on standard time for all explicit close-window cases.
    private static DateTimeOffset Utc(DateOnly date, int hour, int minute = 0) =>
        new(date.ToDateTime(new TimeOnly(hour, minute)), TimeSpan.Zero);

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
        // Controls the capture window without waiting on the exchange clock.
        public void SetUtcNow(DateTimeOffset utc) => currentUtc = utc;
        public override DateTimeOffset GetUtcNow() => currentUtc;
    }

    private sealed class StubCalendar(bool omitLastDate = false) : IPreparationCalendar
    {
        // Declares explicit open and closed dates, with an intentionally missing date for the negative case.
        public Task<PreparationCalendar> LoadAsync(DateOnly start, DateOnly end, CancellationToken token) =>
            Task.FromResult(new PreparationCalendar(CaptureStart, "fixture",
                Enumerable.Range(0, end.DayNumber - start.DayNumber + (omitLastDate ? 0 : 1))
                    .Select(start.AddDays)
                    .Select(date => new PreparationSession(date, IsTradingDate(date), Utc(date, 14, 30),
                        Utc(date, date is { Month: 12, Day: 15 or 24 } ? 18 : 21))).ToArray()));
    }

    private sealed class InMemoryAfterCloseStore : IAfterCloseScreenStore
    {
        private readonly List<SealedAfterCloseScreen> runs = [];
        // Stores one immutable fixture attempt so retry tests can verify which snapshot remains visible.
        public Task SaveAsync(SealedAfterCloseScreen snapshot, CancellationToken cancellationToken = default)
        {
            runs.Add(snapshot);
            return Task.CompletedTask;
        }

        // Mirrors the production read for a target date.
        public Task<SealedAfterCloseScreen?> LoadForSessionAsync(DateOnly targetSessionDate, CancellationToken cancellationToken = default) =>
            Task.FromResult(runs.Where(run => run.TargetSessionDate == targetSessionDate).OrderByDescending(run => run.CapturedAtUtc).FirstOrDefault());

        // Supports the same operator inspection as the real store.
        public Task<SealedAfterCloseScreen?> LoadLatestAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(runs.OrderByDescending(run => run.CapturedAtUtc).FirstOrDefault());
    }
}
