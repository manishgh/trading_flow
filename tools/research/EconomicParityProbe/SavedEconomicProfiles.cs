using System.Security.Cryptography;
using System.Text.Json;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;

internal sealed record SavedEconomicProfile(int ArchivePlanId, string ConfigurationKey, PortfolioConfig Portfolio,
    string ArchiveSha256, string ProfileSha256, JsonElement ArchivedRun, JsonElement ArchivedResolvedSettings,
    IReadOnlyList<decimal> CohortStartingCapitals)
{
    internal void RequireArtifact(StrategyArtifact artifact)
    {
        var requested = ArchivedRun.GetProperty("strategies").EnumerateArray().Any(identity =>
            identity.GetProperty("strategyId").GetString() == artifact.Identity.StrategyId &&
            identity.GetProperty("semanticVersion").GetString() == artifact.Identity.SemanticVersion &&
            identity.GetProperty("contentSha256").GetString() == artifact.Identity.ContentSha256);
        var selected = ArchivedResolvedSettings.GetProperty("strategies").EnumerateArray().SingleOrDefault(item =>
        {
            var identity = item.GetProperty("identity");
            return identity.GetProperty("strategyId").GetString() == artifact.Identity.StrategyId &&
                identity.GetProperty("semanticVersion").GetString() == artifact.Identity.SemanticVersion &&
                identity.GetProperty("contentSha256").GetString() == artifact.Identity.ContentSha256;
        });
        if (!requested || selected.ValueKind == JsonValueKind.Undefined || selected.GetProperty("slippageBps").GetDecimal() != artifact.ResolvedStrategy.Execution.SlippageBps)
            throw new InvalidDataException($"Saved-plan archive {ArchivePlanId} does not bind this exact strategy identity and slippage.");
        var expectedPolicy = ArchivePlanId == 36306 ? ExecutionReplayPolicy.DailyRthFiveMinuteV1
            : ArchivePlanId == 63064 ? ExecutionReplayPolicy.IntradayRthFiveMinuteNextBarMarketV1 : ExecutionReplayPolicy.IntradayRthFiveMinuteStopMarketV1;
        if (ArchivedResolvedSettings.GetProperty("executionReplayPolicyId").GetString() != expectedPolicy)
            throw new InvalidDataException("Archived execution policy does not match its reviewed strategy family.");
    }

    // The old public resolved-settings envelope omitted commission/gross limits; recover them only from its byte-matched profile.
    internal object Evidence => new
    {
        ArchivePlanId, ArchiveSha256, ConfigurationKey, ProfileSha256, Portfolio, CohortStartingCapitals,
        CostSettingsSha256 = EvidenceCanonicalJson.ComputeSha256(new { ArchivePlanId, ArchiveSha256, ProfileSha256, Portfolio, CohortStartingCapitals }),
        ArchivedRun, ArchivedResolvedSettings,
        CommissionPerShareSource = "configuration_yaml_matching_archived_sha256",
        MaxGrossExposurePctSource = "configuration_yaml_matching_archived_sha256"
    };

    internal void RequireMoneySettings(PortfolioConfig actual)
    {
        if (!Money(actual).SequenceEqual(Money(Portfolio)))
            throw new InvalidDataException($"Synthetic book money settings differ from saved-plan archive {ArchivePlanId}.");
    }

    private static IReadOnlyList<decimal?> Money(PortfolioConfig portfolio) =>
    [
        portfolio.StartingCapital, portfolio.AccountRiskBudgetPct, portfolio.MaxPositionNotionalPct, portfolio.MaxConcurrentPositions,
        portfolio.FixedBuyFee, portfolio.FixedSellFee, portfolio.SecFeeRate, portfolio.FinraTafPerShare, portfolio.FinraTafCap,
        portfolio.MaxBarParticipationPct, portfolio.ImpactBpsAtMaxParticipation, portfolio.CommissionPerShare, portfolio.MaxGrossExposurePct
    ];

    internal void RequireFeeBearingFills(BacktestPortfolioState state)
    {
        if (state.Fills.Count == 0 || state.Fills.Any(fill => fill.Fees <= 0 || fill.Fees < fill.Quantity * Portfolio.CommissionPerShare))
            throw new InvalidDataException($"Saved-plan archive {ArchivePlanId} needs fee-bearing fills including its per-share commission.");
        if (Portfolio.FixedBuyFee > 0 && !state.Fills.Any(fill => fill.IsBuy && fill.Fees >= Portfolio.FixedBuyFee) ||
            Portfolio.FixedSellFee > 0 && !state.Fills.Any(fill => !fill.IsBuy && fill.Fees >= Portfolio.FixedSellFee))
            throw new InvalidDataException($"Saved-plan archive {ArchivePlanId} did not charge its fixed buy/sell fees.");
    }
}

internal sealed class SavedEconomicProfiles
{
    private readonly IReadOnlyDictionary<int, SavedEconomicProfile> profiles;
    private SavedEconomicProfiles(IReadOnlyDictionary<int, SavedEconomicProfile> profiles) => this.profiles = profiles;
    internal SavedEconomicProfile Swing => profiles[36306];
    internal SavedEconomicProfile Intraday(string version) => profiles[version switch
    { "v3" => 63064, "v4" => 63065, "v5" => 63066, _ => throw new InvalidDataException("Unknown archived ORB version.") }];
    internal IReadOnlyList<object> Evidence => profiles.OrderBy(item => item.Key).Select(item => item.Value.Evidence).ToArray();

    internal SavedEconomicProfile For(StrategyArtifact artifact)
    {
        var result = artifact.Identity.StrategyId == "technical.opening-range-breakout"
            ? Intraday(artifact.Identity.SemanticVersion switch
            { "1.2.0" => "v3", "2.0.0" => "v4", "2.1.0" => "v5", _ => throw new InvalidDataException("Unbound ORB identity.") })
            : Swing;
        result.RequireArtifact(artifact);
        return result;
    }

    internal static SavedEconomicProfiles Load(string configurationRoot, string archiveDirectory)
    {
        var reader = new SimpleYamlReader();
        var profiles = new Dictionary<int, SavedEconomicProfile>();
        foreach (var id in new[] { 36306, 63064, 63065, 63066 })
        {
            var archivePath = Path.Combine(archiveDirectory, $"source-saved-plan-{id}.json");
            using var archive = JsonDocument.Parse(File.ReadAllBytes(archivePath));
            var run = archive.RootElement.GetProperty("run");
            var settings = archive.RootElement.GetProperty("resolvedSettings");
            var key = run.GetProperty("configurationKey").GetString()!;
            if (Path.GetFileName(key) != key) throw new InvalidDataException("Saved economic profile must be a repository profile filename.");
            var profilePath = Path.Combine(configurationRoot, "configs", "backtest", key);
            var profileHash = HashFile(profilePath);
            if (profileHash != run.GetProperty("configurationSha256").GetString() ||
                profileHash != settings.GetProperty("configurationSha256").GetString() ||
                settings.GetProperty("configurationKey").GetString() != key)
                throw new InvalidDataException($"Archived plan {id} no longer matches the exact current profile bytes.");
            var declared = reader.ReadBacktestRun(profilePath).Portfolio;
            var capitals = archive.RootElement.GetProperty("cohorts").EnumerateArray().Select(item => item.GetProperty("startingCapital").GetDecimal()).Distinct().ToArray();
            if (capitals.Length != 1 || capitals[0] != run.GetProperty("startingCapital").GetDecimal())
                throw new InvalidDataException($"Archived plan {id} requires explicit separate evidence for different cohort capital values.");
            var portfolio = declared with { StartingCapital = capitals[0], AccountRiskBudgetPct = run.GetProperty("accountRiskBudgetPct").GetDecimal(),
                MaxPositionNotionalPct = run.GetProperty("maxPositionNotionalPct").GetDecimal(), MaxConcurrentPositions = run.GetProperty("maxConcurrentPositions").GetInt32() };
            Check(settings, "fixedBuyFee", portfolio.FixedBuyFee); Check(settings, "fixedSellFee", portfolio.FixedSellFee);
            Check(settings, "secFeeRate", portfolio.SecFeeRate); Check(settings, "finraTafPerShare", portfolio.FinraTafPerShare);
            Check(settings, "finraTafCap", portfolio.FinraTafCap); Check(settings, "maxBarParticipationPct", portfolio.MaxBarParticipationPct);
            Check(settings, "impactBpsAtMaxParticipation", portfolio.ImpactBpsAtMaxParticipation);
            if (settings.TryGetProperty("commissionPerShare", out var commission) && commission.GetDecimal() != portfolio.CommissionPerShare ||
                settings.TryGetProperty("maxGrossExposurePct", out var gross) && gross.ValueKind != JsonValueKind.Null && gross.GetDecimal() != portfolio.MaxGrossExposurePct)
                throw new InvalidDataException("Archived commission/gross settings differ from the matching profile.");
            RequireExpectedNumbers(id, portfolio);
            profiles.Add(id, new(id, key, portfolio, HashFile(archivePath), profileHash, run.Clone(), settings.Clone(), capitals));
        }
        return new(profiles);
    }

    // Numeric assertions are independent of the report hashes: a uniformly wrong capital/commission profile cannot pass old/current parity.
    private static void RequireExpectedNumbers(int id, PortfolioConfig portfolio)
    {
        var published = id is 63065 or 63066;
        if (portfolio.StartingCapital != (id == 36306 ? 100000m : 10000m) ||
            portfolio.AccountRiskBudgetPct != (id == 36306 ? .5m : 1m) ||
            portfolio.MaxPositionNotionalPct != (id == 36306 ? 20m : published ? 100m : 25m) ||
            portfolio.MaxConcurrentPositions != (id == 36306 ? 10 : published ? 20 : 4) ||
            portfolio.FixedBuyFee != (published ? 0m : 1m) || portfolio.FixedSellFee != (published ? 0m : 1m) ||
            portfolio.CommissionPerShare != (published ? .0035m : 0m) || portfolio.MaxGrossExposurePct != (published ? (decimal?)400m : null) ||
            portfolio.SecFeeRate != .0000278m || portfolio.FinraTafPerShare != .000166m || portfolio.FinraTafCap != 8.30m ||
            portfolio.MaxBarParticipationPct != 5m || portfolio.ImpactBpsAtMaxParticipation != 0m)
            throw new InvalidDataException($"Archived plan {id} does not retain its reviewed numerical capital/cost/risk assumptions.");
    }

    private static void Check(JsonElement settings, string field, decimal expected)
    { if (settings.GetProperty(field).GetDecimal() != expected) throw new InvalidDataException("Archived economic setting differs: " + field); }
    private static string HashFile(string path) { using var file = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(file)); }
}
