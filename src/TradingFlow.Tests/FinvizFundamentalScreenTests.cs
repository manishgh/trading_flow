using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingFlow.Engine.Universe;
using TradingFlow.Finviz;

namespace TradingFlow.Tests;

/// <summary>
/// Covers the Finviz Links A–D nightly screening rules: fundamental minimums, industry group leadership,
/// display-only watchlist profiles, and unchanged rule fingerprints for the existing strategy profiles.
/// </summary>
public sealed class FinvizFundamentalScreenTests
{
    private static readonly BreadthBaseConfig Liquid = new(MinPrice: 5m, MinAverageDollarVolume: 20_000_000m);

    [Fact]
    // A blank or low fundamental drops that one stock; unset minimums never require a value.
    public void FundamentalMinimums_DropOnlyStocksThatAreBlankOrBelowTheFloor()
    {
        var rows = new[]
        {
            Row("GROW", epsQoQ: 40m, epsYear: 30m, salesQoQ: 26m, roe: 20m, instOwn: 55m),
            Row("LOWROE", epsQoQ: 40m, epsYear: 30m, salesQoQ: 26m, roe: 14.99m, instOwn: 55m),
            Row("NOEPS", epsQoQ: null, epsYear: 30m, salesQoQ: 26m, roe: 20m, instOwn: 55m),
            Row("EDGE", epsQoQ: 25m, epsYear: 25m, salesQoQ: 25m, roe: 15m, instOwn: 10m),
            Row("BLANK")
        };
        var canSlim = new FinvizPreFilterRules(MinPrice: 12m, MinEpsQoQPct: 25m, MinEpsThisYearPct: 25m,
            MinSalesQoQPct: 25m, MinRoePct: 15m, MinInstitutionalOwnershipPct: 10m);

        var matched = AfterCloseScreenEvaluator.ApplyFinvizPreFilter(rows, Liquid, canSlim);

        Assert.Equal(["EDGE", "GROW"], matched.Select(item => item.Ticker).Order(StringComparer.Ordinal).ToArray());
        var technicalOnly = AfterCloseScreenEvaluator.ApplyFinvizPreFilter(rows, Liquid, new FinvizPreFilterRules(MinPrice: 12m));
        Assert.Equal(5, technicalOnly.Count);
    }

    [Fact]
    // Leadership counts liquid stocks above SMA50 and near their high per industry, the stock itself included.
    public void IndustryLeadership_RequiresEnoughLiquidPeersNearHighs()
    {
        var rows = new[]
        {
            Row("SEMA", industry: "Semiconductors", fromHigh: -2m),
            Row("SEMB", industry: "Semiconductors", fromHigh: -10m),
            Row("SEMC", industry: "Semiconductors", fromHigh: -6m),
            Row("BNKA", industry: "Banks", fromHigh: -1m),
            Row("BNKB", industry: "Banks", fromHigh: -3m),
            Row("BNKFAR", industry: "Banks", fromHigh: -18m),           // too far below its high to count
            Row("BNKWEAK", industry: "Banks", fromHigh: -2m, sma50: -1m), // below its 50-day average
            Row("BNKTHIN", industry: "Banks", fromHigh: -2m, price: 3m),  // under the breadth price floor
            Row("NOIND", industry: null, fromHigh: -1m)
        };

        var counts = AfterCloseScreenEvaluator.CountIndustryLeaders(rows, Liquid, 10m);
        Assert.Equal(3, counts["Semiconductors"]);
        Assert.Equal(2, counts["Banks"]);
        Assert.Equal(2, counts.Count);

        var rules = new FinvizPreFilterRules(MinPrice: 5m, IndustryLeadership: new IndustryLeadershipRule(3, 10m));
        var matched = AfterCloseScreenEvaluator.ApplyFinvizPreFilter(rows, Liquid, rules);
        Assert.Equal(["SEMA", "SEMB", "SEMC"], matched.Select(item => item.Ticker).Order(StringComparer.Ordinal).ToArray());

        // A $17M-a-day stock is below the $20M peer floor, so it is not a counted peer, but it still counts itself:
        // with two liquid bank leaders it makes three. A thin stock far from its high does not count itself.
        var thinBank = Row("BNKTHIN17", industry: "Banks", fromHigh: -2m) with { AverageDollarVolume = 17_000_000m };
        var thinFar = Row("BNKFAR17", industry: "Banks", fromHigh: -15m) with { AverageDollarVolume = 17_000_000m };
        var withThin = AfterCloseScreenEvaluator.ApplyFinvizPreFilter([.. rows, thinBank, thinFar], Liquid, rules);
        Assert.Contains(withThin, item => item.Ticker == "BNKTHIN17");
        Assert.DoesNotContain(withThin, item => item.Ticker is "BNKFAR17" or "BNKA");
    }

    [Fact]
    // A watchlist binds no strategy, a strategy profile binds at least one, and nothing else is a valid purpose.
    public void ProfileValidation_SeparatesWatchlistsFromStrategyUniverses()
    {
        var rules = new FinvizPreFilterRules();
        var alpaca = new AlpacaAuthoritativeScreenRules(10m, 20_000_000m);
        var watchlist = new StrategyScreeningProfile("links", [], rules, alpaca, ScreeningProfilePurpose.Watchlist);
        watchlist.Validate();
        Assert.True(watchlist.IsWatchlist);

        Assert.Throws<InvalidOperationException>(() => (watchlist with { Strategies = ["technical.a@1.0.0"] }).Validate());
        Assert.Throws<InvalidOperationException>(() => (watchlist with { Purpose = null }).Validate());
        Assert.Throws<InvalidOperationException>(() => (watchlist with { Purpose = "strategy" }).Validate());
        Assert.Throws<InvalidOperationException>(() => (watchlist with { Strategies = null! }).Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new FinvizPreFilterRules(MinInstitutionalOwnershipPct: 101m).Validate("bad"));
        Assert.Throws<InvalidOperationException>(() =>
            new FinvizPreFilterRules(IndustryLeadership: new IndustryLeadershipRule(0, 10m)).Validate("bad"));
        Assert.Throws<InvalidOperationException>(() =>
            new FinvizPreFilterRules(IndustryLeadership: new IndustryLeadershipRule(3, 0m)).Validate("bad"));

        // A stored watchlist outcome can never satisfy review against a strategy profile of the same rules.
        Assert.NotEqual(watchlist.ComputeProfileHash(),
            (watchlist with { Purpose = null, Strategies = ["technical.a@1.0.0"] }).ComputeProfileHash());
        Assert.NotEqual(watchlist.ComputeProfileHash(), (watchlist with { Purpose = null }).ComputeProfileHash());

        var catalog = new StrategyScreeningCatalog("v=152", Liquid, [watchlist, watchlist with { ProfileId = "links-2" }]);
        catalog.Validate();
        Assert.Null(catalog.FindProfileForStrategy("technical.a", "1.0.0"));
    }

    [Fact]
    // The checked-in catalog requests the verified column IDs and declares the four approved display-only Links.
    public void RepositoryCatalog_DeclaresLinksAToDAsWatchlistsOnTheVerifiedQuery()
    {
        var catalog = LoadRepositoryCatalog();
        Assert.Equal(FinvizClient.DefaultBroadLiquidQuery, catalog.BroadFinvizQuery);
        Assert.Equal(catalog.BroadFinvizQuery, FinvizClient.NormalizeBroadLiquidQuery(catalog.BroadFinvizQuery));
        var columns = System.Web.HttpUtility.ParseQueryString(catalog.BroadFinvizQuery)["c"]!.Split(',');
        Assert.Subset(columns.ToHashSet(), new HashSet<string> { "4", "17", "22", "23", "28", "33" });

        var links = catalog.Profiles.Where(profile => profile.IsWatchlist).ToDictionary(profile => profile.ProfileId);
        Assert.Equal(
            ["minervini-stage2-growth", "minervini-stage2-pure", "oneil-ready-breakout", "oneil-watchlist-builder"],
            links.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.All(links.Values, profile => Assert.Empty(profile.Strategies));
        Assert.Equal(new IndustryLeadershipRule(3, 10m), links["oneil-ready-breakout"].FinvizPreFilter.IndustryLeadership);
        Assert.All(links.Values.Where(profile => profile.ProfileId != "oneil-ready-breakout"),
            profile => Assert.Null(profile.FinvizPreFilter.IndustryLeadership));
        Assert.Equal(15m, links["oneil-watchlist-builder"].FinvizPreFilter.MinRoePct);
        Assert.Null(links["minervini-stage2-growth"].FinvizPreFilter.MinRoePct);
        Assert.Null(links["minervini-stage2-pure"].FinvizPreFilter.MinEpsQoQPct);
        Assert.All(links.Values, profile =>
        {
            // RS percentile floors are refused every night, so the Links rank by Alpaca RS instead.
            Assert.Null(profile.FinvizPreFilter.MinRsProxyPercentile);
            Assert.Null(profile.AlpacaScreen.MinBroadPercentile);
            Assert.Equal(ResearchScreenLiquidityTier.MinerviniRs, profile.AlpacaScreen.RankBy);
        });
    }

    [Fact]
    // Paper orders and stored screens are bound to profile hashes, so profiles without the new fields must hash as before.
    public void ProfileHash_IsUnchangedForProfilesThatDoNotUseTheNewFields()
    {
        foreach (var profile in LoadRepositoryCatalog().Profiles.Where(profile => !profile.IsWatchlist))
        {
            var rules = profile.FinvizPreFilter;
            var legacy = new LegacyProfile(profile.ProfileId, profile.Strategies,
                new LegacyPreFilter(rules.MinPrice, rules.MinMarketCapMillions, rules.MinAverageDollarVolume,
                    rules.RequireAboveSma200, rules.RequireAboveSma50, rules.RequireBelowSma50,
                    rules.MaxDistanceBelow52WHighPct, rules.MaxWeeklyVolatilityPct, rules.MinRsProxyPercentile,
                    rules.MaxCandidates),
                profile.AlpacaScreen);
            var legacyJson = JsonSerializer.Serialize(legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var legacyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(legacyJson))).ToLowerInvariant();
            Assert.Equal(legacyHash, profile.ComputeProfileHash());
        }

        // Hashes recorded by the operator's own nightly screen for the 21 December 2026 session (unchanged profiles).
        var recorded = new Dictionary<string, string>
        {
            ["stable-largecap-reversion"] = "bf8d1adb9a6021619be5a2d8fa3d802c60a4dcf5a8663ef7db03bb26ed1d9e7e",
            ["largecap-squeeze-long"] = "b1e2d104f42e20e716c7d2537b537c2a6ceb8aeb128a39397fd3b60f29b8ae2a",
            ["largecap-squeeze-short"] = "603a2cd8d84d3595cee02d1b6b7c1d5ade7db9d4b57846f3ada4c182f97f00a5"
        };
        var current = LoadRepositoryCatalog().Profiles.ToDictionary(profile => profile.ProfileId);
        Assert.All(recorded, pair => Assert.Equal(pair.Value, current[pair.Key].ComputeProfileHash()));
    }

    // Loads the checked-in nightly screening catalog through the production loader and validator.
    private static StrategyScreeningCatalog LoadRepositoryCatalog() => StrategyScreeningCatalog.Load(
        Path.Combine(TestRepository.FindRoot(), "configs", "paper", "strategy-screening-profiles.json"));

    // Builds a liquid uptrending broad-snapshot row whose fundamentals and industry default to blank.
    private static BroadSnapshotCandidate Row(string ticker, decimal? epsQoQ = null, decimal? epsYear = null,
        decimal? salesQoQ = null, decimal? roe = null, decimal? instOwn = null, string? industry = null,
        decimal fromHigh = -5m, decimal sma50 = 4m, decimal price = 50m) =>
        new(ticker, 5_000m, price, 100_000_000m, 3m, sma50, 12m, fromHigh, 60m, 0.4m,
            industry, epsYear, epsQoQ, salesQoQ, instOwn, roe);

    // Mirrors the pre-filter shape recorded before the Links A–D fields existed, property for property.
    private sealed record LegacyPreFilter(
        decimal MinPrice, decimal? MinMarketCapMillions, decimal? MinAverageDollarVolume,
        bool RequireAboveSma200, bool RequireAboveSma50, bool RequireBelowSma50,
        decimal? MaxDistanceBelow52WHighPct, decimal? MaxWeeklyVolatilityPct, decimal? MinRsProxyPercentile,
        int MaxCandidates);

    // Mirrors the profile shape recorded before the watchlist purpose existed.
    private sealed record LegacyProfile(
        string ProfileId, IReadOnlyList<string> Strategies, LegacyPreFilter FinvizPreFilter,
        AlpacaAuthoritativeScreenRules AlpacaScreen);
}
