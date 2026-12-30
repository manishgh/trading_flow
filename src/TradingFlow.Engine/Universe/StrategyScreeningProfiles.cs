using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;

namespace TradingFlow.Engine.Universe;

/// <summary>
/// Declarative after-close screening catalog loaded from configs/paper/strategy-screening-profiles.json.
/// Pairs one broad Finviz Elite snapshot query with per-strategy strictly-looser pre-filters and exact
/// Alpaca-bar authoritative screening rules matching Phase 1 backtests.
/// </summary>
public sealed record StrategyScreeningCatalog(
    string BroadFinvizQuery,
    BreadthBaseConfig BreadthBase,
    IReadOnlyList<StrategyScreeningProfile> Profiles)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>Loads and validates the JSON screening catalog from <paramref name="path"/>.</summary>
    public static StrategyScreeningCatalog Load(string path)
    {
        var json = File.ReadAllText(path);
        var catalog = JsonSerializer.Deserialize<StrategyScreeningCatalog>(json, JsonOptions)
            ?? throw new InvalidDataException($"Could not deserialize strategy screening catalog from '{path}'.");
        catalog.Validate();
        return catalog;
    }

    /// <summary>Finds the unique profile bound to the exact strategy ID and version.</summary>
    public StrategyScreeningProfile? FindProfileForStrategy(string strategyId, string? semanticVersion = null) =>
        MatchByStrategy(Profiles, p => p.Strategies, strategyId, semanticVersion);

    /// <summary>Rejects missing versions and ambiguous mappings during strategy-binding lookup.</summary>
    public static T? MatchByStrategy<T>(
        IReadOnlyList<T> items,
        Func<T, IReadOnlyList<string>> getStrategies,
        string strategyId,
        string? semanticVersion) where T : class
    {
        if (String.IsNullOrWhiteSpace(semanticVersion)) return null;
        var exact = $"{strategyId}@{semanticVersion}";
        var matches = items.Where(item => getStrategies(item).Contains(exact, StringComparer.Ordinal)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    // Checks the same semantic-version syntax as strategy artifacts and requires an unambiguous canonical binding.
    public static bool TryParseBinding(string? binding, out string strategyId, out string semanticVersion)
    {
        strategyId = semanticVersion = String.Empty;
        if (binding is null) return false;
        var separator = binding.IndexOf('@');
        if (separator <= 0 || separator == binding.Length - 1 || binding.IndexOf('@', separator + 1) >= 0 ||
            binding.Any(Char.IsWhiteSpace)) return false;
        try
        {
            var identity = new StrategyArtifactIdentity(binding[..separator], binding[(separator + 1)..], new string('0', 64));
            strategyId = identity.StrategyId;
            semanticVersion = identity.SemanticVersion;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Validates broad query, breadth base, unique profile IDs, unique strategy bindings, and profile bounds.</summary>
    public void Validate()
    {
        if (String.IsNullOrWhiteSpace(BroadFinvizQuery))
            throw new InvalidOperationException("Strategy screening catalog requires broadFinvizQuery.");
        if (BreadthBase is null || BreadthBase.MinPrice <= 0m || BreadthBase.MinAverageDollarVolume <= 0m)
            throw new InvalidOperationException("Strategy screening catalog requires positive breadthBase thresholds.");
        if (Profiles is null || Profiles.Count == 0)
            throw new InvalidOperationException("Strategy screening catalog must declare at least one profile.");
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenBindings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in Profiles)
        {
            profile.Validate();
            if (!seenIds.Add(profile.ProfileId))
                throw new InvalidOperationException($"Duplicate screening profileId '{profile.ProfileId}'.");
            foreach (var binding in profile.Strategies)
            {
                if (!TryParseBinding(binding, out _, out _))
                    throw new InvalidOperationException($"Strategy binding '{binding}' requires an exact strategy ID and semantic version.");
                if (!seenBindings.Add(binding))
                    throw new InvalidOperationException($"Strategy binding '{binding}' is mapped to multiple screening profiles.");
            }
        }
    }
}

public sealed record BreadthBaseConfig(decimal MinPrice = 5m, decimal MinAverageDollarVolume = 20_000_000m);

/// <summary>Values of <see cref="StrategyScreeningProfile.Purpose"/>; an omitted purpose means a strategy universe.</summary>
public static class ScreeningProfilePurpose
{
    /// <summary>Screened and verified for display only; never supplies stocks to any strategy.</summary>
    public const string Watchlist = "watchlist";
}

/// <summary>
/// One nightly screen. A strategy profile (purpose omitted) supplies the universe of its bound strategies;
/// a watchlist profile has no bindings and is shown to the operator only.
/// </summary>
public sealed record StrategyScreeningProfile(
    string ProfileId,
    IReadOnlyList<string> Strategies,
    FinvizPreFilterRules FinvizPreFilter,
    AlpacaAuthoritativeScreenRules AlpacaScreen,
    // Omitted from the rule fingerprint when absent so existing strategy profiles keep their recorded hashes.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Purpose = null,
    // Why this screen is not run for now; its rules stay on file. Never part of the rule fingerprint.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PausedReason = null)
{
    /// <summary>True for display-only profiles that must never feed strategy admission.</summary>
    [JsonIgnore]
    public bool IsWatchlist => Purpose == ScreeningProfilePurpose.Watchlist;

    /// <summary>Validates profile identity, purpose-dependent strategy bindings, pre-filter bounds, and Alpaca rules.</summary>
    public void Validate()
    {
        if (String.IsNullOrWhiteSpace(ProfileId))
            throw new InvalidOperationException("Screening profile requires profileId.");
        if (Purpose is not (null or ScreeningProfilePurpose.Watchlist))
            throw new InvalidOperationException($"Screening profile '{ProfileId}' purpose must be omitted (strategy universe) or 'watchlist'.");
        if (Strategies is null)
            throw new InvalidOperationException($"Screening profile '{ProfileId}' must declare strategies (an empty list for a watchlist).");
        if (IsWatchlist && Strategies.Count > 0)
            throw new InvalidOperationException($"Watchlist profile '{ProfileId}' cannot bind strategies; it is display-only.");
        if (!IsWatchlist && Strategies.Count == 0)
            throw new InvalidOperationException($"Screening profile '{ProfileId}' must map at least one strategy.");
        FinvizPreFilter.Validate(ProfileId);
        AlpacaScreen.Validate(ProfileId);
    }

    private static readonly JsonSerializerOptions HashJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Computes a deterministic SHA-256 fingerprint of this profile's bindings and screening thresholds.</summary>
    public string ComputeProfileHash()
    {
        var json = JsonSerializer.Serialize(this with { PausedReason = null }, HashJsonOptions);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

/// <summary>
/// Strictly-looser Finviz pre-filter bounds applied to the single broad Finviz snapshot.
/// The fundamental minimums (percent units, as Finviz exports them) and industry leadership use today's Finviz values
/// for live nightly screening only. A stock whose required fundamental or industry is blank is dropped, because it
/// cannot show the required growth; the profile itself is not withheld.
/// New fields are omitted from the rule fingerprint when unset so existing profiles keep their recorded hashes.
/// </summary>
public sealed record FinvizPreFilterRules(
    decimal MinPrice = 5m,
    decimal? MinMarketCapMillions = null,
    decimal? MinAverageDollarVolume = null,
    bool RequireAboveSma200 = false,
    bool RequireAboveSma50 = false,
    bool RequireBelowSma50 = false,
    decimal? MaxDistanceBelow52WHighPct = null,
    decimal? MaxWeeklyVolatilityPct = null,
    decimal? MinRsProxyPercentile = null,
    int MaxCandidates = 300,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? MinEpsQoQPct = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? MinEpsThisYearPct = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? MinSalesQoQPct = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? MinRoePct = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? MinInstitutionalOwnershipPct = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IndustryLeadershipRule? IndustryLeadership = null)
{
    /// <summary>Validates pre-filter thresholds, ownership and leadership bounds, and prevents conflicting SMA50 flags.</summary>
    public void Validate(string profileId)
    {
        if (MinPrice < 0m || MaxCandidates < 1 || (RequireAboveSma50 && RequireBelowSma50) ||
            MinRsProxyPercentile is < 0m or > 100m ||
            MaxDistanceBelow52WHighPct is <= 0m or > 100m ||
            MaxWeeklyVolatilityPct is <= 0m ||
            MinInstitutionalOwnershipPct is < 0m or > 100m ||
            IndustryLeadership is { MinStocksNearHigh: < 1 } ||
            IndustryLeadership is { MaxDistanceBelow52WHighPct: <= 0m or > 100m })
            throw new InvalidOperationException($"Invalid finvizPreFilter rules in profile '{profileId}'.");
    }
}

/// <summary>
/// Industry group leadership (O'Neil "L"): a stock passes only when at least <paramref name="MinStocksNearHigh"/>
/// stocks in its Finviz industry trade above their 50-day average and within <paramref name="MaxDistanceBelow52WHighPct"/>
/// percent of their 52-week high. Peers count only when they meet the breadth liquidity floor; the screened stock
/// always counts itself when it is near its high, even if it trades below that floor.
/// </summary>
public sealed record IndustryLeadershipRule(int MinStocksNearHigh, decimal MaxDistanceBelow52WHighPct);

/// <summary>Exact authoritative Alpaca-bar screening rules matching Phase 1 backtest DailyScreenRules.</summary>
public sealed record AlpacaAuthoritativeScreenRules(
    decimal MinPrice,
    decimal MinAverageDollarVolume,
    int MinHistorySessions = 200,
    int AverageSessions = 20,
    decimal? MinAverageRangePercent = null,
    decimal? MaxAverageRangePercent = null,
    bool RequirePriceAboveSma200 = false,
    bool RequireStage2Template = false,
    string RankBy = ResearchScreenLiquidityTier.AverageDollarVolume,
    decimal? MinBroadPercentile = null,
    int MaxSymbols = 150)
{
    /// <summary>Converts these authoritative rules into the shared <see cref="DailyScreenRules"/> contract.</summary>
    public DailyScreenRules ToDailyScreenRules() => new(
        MinPrice: MinPrice,
        PriceBasis: DailyScreenPriceBasis.PriorClose,
        AverageLookbackSessions: AverageSessions,
        MinAverageDollarVolume: MinAverageDollarVolume,
        MinHistorySessions: MinHistorySessions,
        MinAverageRangePercent: MinAverageRangePercent,
        MaxAverageRangePercent: MaxAverageRangePercent,
        RequirePriceAboveSma200: RequirePriceAboveSma200,
        RequireStage2Template: RequireStage2Template);

    /// <summary>Validates rank measure, percentile bounds, and underlying DailyScreenRules.</summary>
    public void Validate(string profileId)
    {
        ToDailyScreenRules().Validate();
        if (MaxSymbols < 1 || MinBroadPercentile is < 0m or > 100m ||
            RankBy is not (ResearchScreenLiquidityTier.AverageDollarVolume or ResearchScreenLiquidityTier.MinerviniRs))
            throw new InvalidOperationException($"Invalid alpacaScreen rules in profile '{profileId}'.");
    }
}

/// <summary>
/// Minimal Finviz row projection consumed by <see cref="AfterCloseScreenEvaluator"/> so TradingFlow.Engine
/// does not take a project dependency on TradingFlow.Finviz.
/// </summary>
public sealed record BroadSnapshotCandidate(
    string Ticker,
    decimal? MarketCapMillions,
    decimal? Price,
    decimal? AverageDollarVolume,
    decimal? VolatilityWeekPct,
    decimal? Sma50Pct,
    decimal? Sma200Pct,
    decimal? High52WPct,
    decimal? Low52WPct,
    decimal? RsProxyScore,
    string? Industry = null,
    decimal? EpsThisYearPct = null,
    decimal? EpsQoQPct = null,
    decimal? SalesQoQPct = null,
    decimal? InstitutionalOwnershipPct = null,
    decimal? RoePct = null);

/// <summary>One ranked candidate emitted by either Finviz pre-filter or Alpaca authoritative verification.</summary>
public sealed record RankedScreenCandidate(string Ticker, int Rank, decimal Score);

/// <summary>
/// Pure, deterministic after-close screening engine shared by the nightly runner and focused parity tests.
/// Uses the shared <see cref="DailyScreen.Evaluate"/> rules plus comparable 3-window RS (matching Finviz's broad
/// RS baseline) or 4-quarter Minervini RS math.
/// </summary>
public static class AfterCloseScreenEvaluator
{
    /// <summary>
    /// Computes the broad-market RS percentile floor over all liquid rows meeting <paramref name="breadthBase"/>.
    /// Returns null when no liquid rows have a valid RS score so callers fail closed.
    /// </summary>
    public static decimal? ComputeBroadRsFloor(
        IReadOnlyList<BroadSnapshotCandidate> allRows,
        BreadthBaseConfig breadthBase,
        decimal minPercentile)
    {
        var broadScores = allRows
            .Where(r => r.Price >= breadthBase.MinPrice &&
                        r.AverageDollarVolume >= breadthBase.MinAverageDollarVolume &&
                        r.RsProxyScore is not null)
            .Select(r => r.RsProxyScore!.Value)
            .OrderBy(v => v)
            .ToArray();
        if (broadScores.Length == 0)
        {
            return null;
        }

        var idx = Math.Clamp((int)Math.Floor((double)(minPercentile / 100m) * (broadScores.Length - 1)), 0, broadScores.Length - 1);
        return broadScores[idx];
    }
    /// <summary>
    /// Computes causal T-1 broad-market breadth (% of liquid US stocks above SMA50 and Stage-2 proxy)
    /// over the full broad Finviz snapshot for the upcoming trading session <paramref name="targetSessionDate"/>.
    /// </summary>
    public static MarketBreadthObservation ComputeBroadMarketBreadth(
        IReadOnlyList<BroadSnapshotCandidate> rows,
        DateOnly targetSessionDate,
        BreadthBaseConfig baseConfig)
    {
        var liquid = 0;
        var aboveSma50 = 0;
        var stage2Proxy = 0;
        foreach (var row in rows)
        {
            if (row.Price is not { } price || price < baseConfig.MinPrice) continue;
            if (row.AverageDollarVolume is not { } adv || adv < baseConfig.MinAverageDollarVolume) continue;
            liquid++;
            var isAbove50 = row.Sma50Pct is > 0m;
            if (isAbove50) aboveSma50++;
            if (isAbove50 &&
                row.Sma200Pct is > 0m &&
                row.High52WPct is >= -25m &&
                row.Low52WPct is >= 30m)
            {
                stage2Proxy++;
            }
        }

        var pct50 = liquid > 0 ? Math.Round(aboveSma50 * 100m / liquid, 2) : 0m;
        var pctStage2 = liquid > 0 ? Math.Round(stage2Proxy * 100m / liquid, 2) : 0m;
        return new MarketBreadthObservation(targetSessionDate, liquid, aboveSma50, pct50, stage2Proxy, pctStage2);
    }

    /// <summary>
    /// Applies a profile's strictly-looser Finviz pre-filter against the single broad Finviz snapshot:
    /// price/trend bounds, then fundamental minimums, then industry leadership.
    /// Broad-market RS percentile cutoffs and industry leader counts are computed over ALL liquid rows meeting
    /// <paramref name="breadthBase"/>.
    /// </summary>
    public static IReadOnlyList<RankedScreenCandidate> ApplyFinvizPreFilter(
        IReadOnlyList<BroadSnapshotCandidate> allRows,
        BreadthBaseConfig breadthBase,
        FinvizPreFilterRules rules)
    {
        decimal? rsFloor = null;
        if (rules.MinRsProxyPercentile is { } minPct)
        {
            rsFloor = ComputeBroadRsFloor(allRows, breadthBase, minPct);
            if (rsFloor is null)
            {
                return Array.Empty<RankedScreenCandidate>();
            }
        }

        var leadersByIndustry = rules.IndustryLeadership is { } leadership
            ? CountIndustryLeaders(allRows, breadthBase, leadership.MaxDistanceBelow52WHighPct)
            : null;
        var useRsRank = rules.MinRsProxyPercentile is not null;
        var matches = new List<(string Ticker, decimal Score)>();
        foreach (var row in allRows)
        {
            if (!PassesPriceAndTrendBounds(row, rules, rsFloor)) continue;
            if (!PassesFundamentals(row, rules)) continue;
            if (rules.IndustryLeadership is { } rule && !IsInLeadingIndustry(row, leadersByIndustry!, rule, breadthBase)) continue;

            var score = useRsRank
                ? (row.RsProxyScore ?? decimal.MinValue)
                : (row.AverageDollarVolume ?? 0m);
            matches.Add((row.Ticker.Trim().ToUpperInvariant(), score));
        }

        return matches
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Ticker, StringComparer.Ordinal)
            .Take(rules.MaxCandidates)
            .Select((item, i) => new RankedScreenCandidate(item.Ticker, i + 1, Math.Round(item.Score, 4)))
            .ToArray();
    }

    // Checks the original price, liquidity, moving-average, 52-week-high, volatility and RS bounds; missing values fail.
    private static bool PassesPriceAndTrendBounds(BroadSnapshotCandidate row, FinvizPreFilterRules rules, decimal? rsFloor)
    {
        if (row.Price is not { } price || price < rules.MinPrice) return false;
        if (rules.MinMarketCapMillions is { } minCap && (row.MarketCapMillions is null || row.MarketCapMillions < minCap)) return false;
        if (rules.MinAverageDollarVolume is { } minAdv && (row.AverageDollarVolume is null || row.AverageDollarVolume < minAdv)) return false;
        if (rules.RequireAboveSma200 && row.Sma200Pct is not > 0m) return false;
        if (rules.RequireAboveSma50 && row.Sma50Pct is not > 0m) return false;
        if (rules.RequireBelowSma50 && row.Sma50Pct is not < 0m) return false;
        if (rules.MaxDistanceBelow52WHighPct is { } maxDist && (row.High52WPct is null || row.High52WPct < -maxDist)) return false;
        if (rules.MaxWeeklyVolatilityPct is { } maxVol && (row.VolatilityWeekPct is null || row.VolatilityWeekPct > maxVol)) return false;
        return rsFloor is null || row.RsProxyScore is { } rs && rs >= rsFloor.Value;
    }

    // True when every configured fundamental minimum is met; a blank required value fails that stock only.
    private static bool PassesFundamentals(BroadSnapshotCandidate row, FinvizPreFilterRules rules) =>
        AtLeast(row.EpsQoQPct, rules.MinEpsQoQPct) &&
        AtLeast(row.EpsThisYearPct, rules.MinEpsThisYearPct) &&
        AtLeast(row.SalesQoQPct, rules.MinSalesQoQPct) &&
        AtLeast(row.RoePct, rules.MinRoePct) &&
        AtLeast(row.InstitutionalOwnershipPct, rules.MinInstitutionalOwnershipPct);

    // An unset minimum always passes; a set minimum needs a present value at or above it.
    private static bool AtLeast(decimal? value, decimal? minimum) =>
        minimum is not { } floor || value is { } observed && observed >= floor;

    // A stock with a blank industry cannot show group leadership. The stock adds itself to the peer count when it is
    // near its high but was not counted as a peer because it trades below the breadth liquidity floor.
    private static bool IsInLeadingIndustry(BroadSnapshotCandidate row, IReadOnlyDictionary<string, int> leadersByIndustry,
        IndustryLeadershipRule rule, BreadthBaseConfig breadthBase)
    {
        if (row.Industry is not { } industry) return false;
        var count = leadersByIndustry.GetValueOrDefault(industry);
        if (IsNearHighLeader(row, rule.MaxDistanceBelow52WHighPct) && !MeetsBreadthBase(row, breadthBase)) count++;
        return count >= rule.MinStocksNearHigh;
    }

    /// <summary>
    /// Counts, per Finviz industry, the liquid stocks (meeting <paramref name="breadthBase"/>) that trade above their
    /// 50-day average and within <paramref name="maxDistanceBelow52WHighPct"/> percent of their 52-week high.
    /// Rows with a blank industry, average or 52-week value are not counted.
    /// </summary>
    public static IReadOnlyDictionary<string, int> CountIndustryLeaders(
        IReadOnlyList<BroadSnapshotCandidate> allRows,
        BreadthBaseConfig breadthBase,
        decimal maxDistanceBelow52WHighPct)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in allRows)
        {
            if (row.Industry is not { } industry || !MeetsBreadthBase(row, breadthBase) ||
                !IsNearHighLeader(row, maxDistanceBelow52WHighPct))
                continue;
            counts[industry] = counts.GetValueOrDefault(industry) + 1;
        }
        return counts;
    }

    // Same liquidity floor as the breadth and RS reference population.
    private static bool MeetsBreadthBase(BroadSnapshotCandidate row, BreadthBaseConfig breadthBase) =>
        row.Price is { } price && price >= breadthBase.MinPrice &&
        row.AverageDollarVolume is { } adv && adv >= breadthBase.MinAverageDollarVolume;

    // Above the 50-day average and within the given percent of the 52-week high; blank values do not qualify.
    private static bool IsNearHighLeader(BroadSnapshotCandidate row, decimal maxDistanceBelow52WHighPct) =>
        row.Sma50Pct is > 0m && row.High52WPct is { } fromHigh && fromHigh >= -maxDistanceBelow52WHighPct;

    /// <summary>
    /// Verifies pre-filtered candidates authoritatively on completed T-1 Alpaca SIP daily bars using the exact shared
    /// <see cref="DailyScreen.Evaluate"/> and relative-strength formula. When <paramref name="useThreeWindowRsBaseline"/>
    /// is true, uses the 3-window formula (0.50*R63 + 0.25*R126 + 0.25*R252) so broad-market Finviz percentile cutoffs
    /// are compared strictly apples-to-apples; otherwise uses the 4-quarter Minervini RS formula.
    /// Fails closed per ticker whenever Alpaca history is missing or shorter than required.
    /// </summary>
    public static IReadOnlyList<RankedScreenCandidate> VerifyOnAlpacaBars(
        AlpacaAuthoritativeScreenRules rules,
        IReadOnlyCollection<string> preFilteredTickers,
        IReadOnlyDictionary<string, IReadOnlyList<OhlcvBar>> completedPriorBarsByTicker,
        decimal? broadMarketRsFloor = null,
        bool useThreeWindowRsBaseline = false)
    {
        var dailyRules = rules.ToDailyScreenRules();
        var useRs = rules.RankBy == ResearchScreenLiquidityTier.MinerviniRs;
        var verified = new List<(string Ticker, decimal Score)>();

        foreach (var rawTicker in preFilteredTickers)
        {
            var ticker = rawTicker.Trim().ToUpperInvariant();
            if (!completedPriorBarsByTicker.TryGetValue(ticker, out var priorBars) || priorBars.Count == 0)
            {
                continue;
            }

            var evaluation = DailyScreen.Evaluate(ticker, priorBars, sessionOpen: null, dailyRules);
            if (!evaluation.Eligible || evaluation.Values is not { } values)
            {
                continue;
            }

            decimal score;
            if (useRs)
            {
                var rs = useThreeWindowRsBaseline
                    ? ComputeThreeWindowRsFromPriorBars(priorBars)
                    : ComputeMinerviniRsFromPriorBars(priorBars);
                if (rs is null) continue;
                if (broadMarketRsFloor is { } floor && rs.Value < floor) continue;
                score = rs.Value;
            }
            else
            {
                score = values.AverageDollarVolume;
            }

            verified.Add((ticker, score));
        }

        return verified
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Ticker, StringComparer.Ordinal)
            .Take(rules.MaxSymbols)
            .Select((item, i) => new RankedScreenCandidate(item.Ticker, i + 1, Math.Round(item.Score, 4)))
            .ToArray();
    }

    /// <summary>
    /// Computes the 3-window weighted relative strength strictly over completed T-1 prior bars
    /// (0.50*R63 + 0.25*R126 + 0.25*R252), matching Finviz's broad-market 3-window RS baseline apples-to-apples.
    /// </summary>
    public static decimal? ComputeThreeWindowRsFromPriorBars(IReadOnlyList<OhlcvBar> priorBars)
    {
        if (priorBars.Count < 253) return null;
        var latest = priorBars[^1].Close;
        var c63 = priorBars[^64].Close;
        var c126 = priorBars[^127].Close;
        var c252 = priorBars[^253].Close;
        if (latest <= 0m || c63 <= 0m || c126 <= 0m || c252 <= 0m) return null;
        return 0.50m * (latest / c63 - 1m)
             + 0.25m * (latest / c126 - 1m)
             + 0.25m * (latest / c252 - 1m);
    }

    /// <summary>
    /// Computes IBD/Minervini 4-quarter weighted relative strength strictly over completed T-1 prior bars
    /// (requiring at least 253 completed bars: index [^1] vs [^64], [^127], [^190], [^253]).
    /// Matches <c>ResearchDailyScreenPublisher.MinerviniWeightedRs</c> identically.
    /// </summary>
    public static decimal? ComputeMinerviniRsFromPriorBars(IReadOnlyList<OhlcvBar> priorBars)
    {
        if (priorBars.Count < 253) return null;
        var latest = priorBars[^1].Close;
        var c63 = priorBars[^64].Close;
        var c126 = priorBars[^127].Close;
        var c189 = priorBars[^190].Close;
        var c252 = priorBars[^253].Close;
        if (latest <= 0m || c63 <= 0m || c126 <= 0m || c189 <= 0m || c252 <= 0m) return null;
        return 0.40m * (latest / c63 - 1m)
             + 0.20m * (latest / c126 - 1m)
             + 0.20m * (latest / c189 - 1m)
             + 0.20m * (latest / c252 - 1m);
    }
}
