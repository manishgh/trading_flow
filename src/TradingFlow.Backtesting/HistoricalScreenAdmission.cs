using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Strategies;
using TradingFlow.Engine.Universe;

namespace TradingFlow.Backtesting;

/// <summary>Checks the rule and exact dated screen recorded with a technical research start.</summary>
public static class HistoricalScreenAdmission
{
    /// <summary>Refuses local technical screening when its selected source cannot prove raw, as-traded SIP bars.</summary>
    internal static void RequireRawSip(IMarketDataProvider provider)
    {
        var source = (provider as IMarketDataProvenanceProvider)?.MarketDataProvenance;
        if (source is { DataFeed: "sip", AdjustmentPolicy: "raw" }) return;
        var actual = source is null ? "no source feed and adjustment metadata" : $"feed '{source.DataFeed}', adjustment '{source.AdjustmentPolicy}'";
        throw new InvalidDataException($"The daily eligibility source has {actual}. Technical eligibility requires as-traded raw SIP bars. Select a dated research screen with frozen raw SIP evidence to keep the current execution source.");
    }

    /// <summary>Reads manifest metadata only, so trial registration never opens protected membership observations.</summary>
    public static void RequireFrozenScreen(BacktestRunConfig run, IReadOnlyCollection<StrategyDefinition> technical,
        DateTimeOffset start, DateTimeOffset end)
    {
        if (technical.Count == 0) return;
        var intraday = technical.Any(strategy => StrategyHorizonResolver.Resolve(strategy) == "day");
        if (run.Universe is { IsHistoricalScreener: false, UsesFinvizScreen: false, RankedMembership: null, DailyEligibility: { } daily } onDemand)
        {
            HistoricalStrategyScreen.RequireDailyRules(daily, onDemand.DailyRanking, intraday, run.Engine.ExecutionReplayPolicyId);
            return;
        }
        if (run.Universe is not { IsHistoricalScreener: false, RankedMembership: { } reference, DailyEligibility: null, DailyRanking: null })
            throw new InvalidDataException(HistoricalStrategyScreen.MissingScreenMessage);
        if (!Path.GetFileName(reference.ManifestPath).Equals(ResearchScreenManifest.FileName, StringComparison.OrdinalIgnoreCase) ||
            !IsSha256(reference.ManifestSha256))
            throw new InvalidDataException("A technical backtest needs screen-manifest.json and its frozen SHA-256.");
        var folder = Path.GetDirectoryName(Path.GetFullPath(reference.ManifestPath))!;
        var (manifest, _, membershipSha) = PublishedResearchScreen.ReadDefinition(folder, reference.ManifestSha256);
        RequireDefinition(Path.GetFileName(folder), manifest, membershipSha, start, end,
            intraday, run.Engine.ExecutionReplayPolicyId);
        if (run.Provider.Equals("evidence_catalog", StringComparison.OrdinalIgnoreCase))
            RequireCatalogInputs(run.Providers.EvidenceCatalog, manifest.Inputs, membershipSha);
    }

    /// <summary>Checks that the window and rule can be used without knowing the entry session's future prices or volume.</summary>
    public static void RequireDefinition(string name, ResearchScreenManifest manifest, string membershipSha,
        DateTimeOffset start, DateTimeOffset end, bool intradayStrategy, string? replayPolicy)
    {
        if (end <= start || ExchangeSessionCalendar.SessionDate(start) < manifest.From ||
            ExchangeSessionCalendar.SessionDate(end.AddTicks(-1)) > manifest.To)
            throw new InvalidDataException($"Research screen '{name}' covers New York dates {manifest.From:yyyy-MM-dd} to {manifest.To:yyyy-MM-dd}. Select a screen covering the complete backtest window.");
        if (manifest.CodeVersion != ResearchScreenManifest.CodeVersionName || !IsSha256(membershipSha) ||
            manifest.Inputs is not { } inputs || String.IsNullOrWhiteSpace(inputs.DailyBarsDatasetId) ||
            String.IsNullOrWhiteSpace(inputs.ExchangeSessionsDatasetId) || String.IsNullOrWhiteSpace(inputs.CorporateActionsDatasetId) ||
            manifest.ScreenRules is not { } rules)
            throw new InvalidDataException($"Research screen '{name}' needs a supported manifest, a membership fingerprint, and named daily bars, exchange sessions and corporate actions.");

        var daily = new DailyScreenRules(rules.MinPrice, DailyScreenRules.ParsePriceBasis(rules.PriceBasis), rules.AverageSessions,
            rules.MinAverageVolume, rules.MinAverageDollarVolume, rules.AtrPeriod, rules.MinAtr, rules.MinHistorySessions,
            rules.MinAverageRangePercent, rules.MaxAverageRangePercent, rules.RequirePriceAboveSma200, rules.RequireStage2Template);
        var ranking = manifest.RankingRules is { } opening
            ? new DailyRankingRules(opening.Measure, opening.BaselineSessions, DailyRankingRules.ParseAverage(opening.BaselineAverage),
                opening.MinRelativeVolume, opening.MaxPerSession)
            : null;
        if (intradayStrategy &&
            (String.IsNullOrWhiteSpace(inputs.OpeningBarsDatasetId) ||
                !manifest.Outputs.ContainsKey(ResearchScreenManifest.EligibleListFileName) ||
                !manifest.Outputs.ContainsKey(ResearchScreenManifest.RankedCountsFileName)))
            throw new InvalidDataException($"Intraday technical research requires a published daily filter and completed-opening ranking, with opening bars and dated counts. '{name}' cannot supply that evidence.");
        HistoricalStrategyScreen.RequireDailyRules(daily, ranking, intradayStrategy, replayPolicy);
    }

    /// <summary>Keeps the replay's catalog bars, session calendar and corporate actions tied to the same frozen screen.</summary>
    private static void RequireCatalogInputs(EvidenceCatalogProviderConfig? catalog, ResearchScreenInputs inputs, string membershipSha)
    {
        if (catalog is null || !String.Equals(catalog.RankedListSha256, membershipSha, StringComparison.OrdinalIgnoreCase) ||
            catalog.DailyDatasetId != inputs.DailyBarsDatasetId || catalog.ExchangeSessionsDatasetId != inputs.ExchangeSessionsDatasetId ||
            catalog.CorporateActionsDatasetId != inputs.CorporateActionsDatasetId || catalog.SecurityMasterDatasetId != inputs.SecurityMasterDatasetId)
            throw new InvalidDataException("The selected evidence-catalog datasets differ from the frozen research screen. Review the run with the datasets recorded by the screen.");
    }

    /// <summary>Accepts the wire representation of an exact SHA-256 file fingerprint.</summary>
    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
