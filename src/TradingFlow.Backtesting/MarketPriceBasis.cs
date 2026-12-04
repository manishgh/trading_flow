using TradingFlow.Data.Csv;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Pipeline;

namespace TradingFlow.Backtesting;

internal sealed record MarketPriceBasis(string Policy, bool HasRawDaily, bool HasRawSubDaily,
    bool HasUnknown, bool HasDividendAdjustment)
{
    // Capture provenance before completion/coverage wrappers, including from the provider serving pinned prepared bars.
    internal static MarketDataProvenance? ReadProvenance(IMarketDataProvider source)
    {
        if (source is not IMarketDataProvenanceProvider provenance) return null;
        try { return provenance.MarketDataProvenance; }
        catch (InvalidOperationException) when (source is CachedMarketDataProvider)
        {
            // The cache also wraps providers whose underlying source has no provenance descriptor.
            return null;
        }
    }

    // Roll up adjustment policies in O(tickers * timeframes) from canonical admission metadata; fall back to scanning only an individually mixed frame.
    internal static MarketPriceBasis FromBases(IEnumerable<TickerMarketState> states, MarketDataProvenance? provenance)
    {
        var policies = new HashSet<string>(StringComparer.Ordinal);
        var rawDaily = false;
        var rawSubDaily = false;
        var providerPolicy = Normalize(provenance?.AdjustmentPolicy);
        foreach (var state in states)
        {
            foreach (var (timeframe, bars) in state.BarsByTimeframe)
            {
                if (bars.Count == 0) continue;
                if (state.BasisByTimeframe.TryGetValue(timeframe, out var basis) && !basis.HasMixedAdjustments)
                {
                    ObservePolicy(basis.AdjustmentPolicy, timeframe, providerPolicy, policies, ref rawDaily, ref rawSubDaily);
                    continue;
                }

                foreach (var bar in bars)
                {
                    ObservePolicy(bar.AdjustmentPolicy, bar.Timeframe, providerPolicy, policies, ref rawDaily, ref rawSubDaily);
                }
            }
        }
        return Build(policies, rawDaily, rawSubDaily);
    }

    // Explicit bar labels describe observed inputs; a source descriptor fills otherwise unspecified labels.
    internal static MarketPriceBasis FromBars(IEnumerable<OhlcvBar> bars, MarketDataProvenance? provenance)
    {
        var policies = new HashSet<string>(StringComparer.Ordinal);
        var rawDaily = false;
        var rawSubDaily = false;
        var providerPolicy = Normalize(provenance?.AdjustmentPolicy);
        foreach (var bar in bars)
        {
            ObservePolicy(bar.AdjustmentPolicy, bar.Timeframe, providerPolicy, policies, ref rawDaily, ref rawSubDaily);
        }
        return Build(policies, rawDaily, rawSubDaily);
    }

    // Record one normalized adjustment policy label and update daily/sub-daily raw flags.
    private static void ObservePolicy(string? adjustmentPolicy, string timeframe, string providerPolicy,
        HashSet<string> policies, ref bool rawDaily, ref bool rawSubDaily)
    {
        var policy = Normalize(adjustmentPolicy);
        if (policy == "unknown") policy = providerPolicy;
        policies.Add(policy);
        if (policy != "raw") return;
        if (TimeframeParser.IsDailyOrHigher(timeframe)) rawDaily = true;
        else rawSubDaily = true;
    }

    // Format the aggregated policy set using the canonical unknown and mixed-policy conventions.
    private static MarketPriceBasis Build(HashSet<string> policies, bool rawDaily, bool rawSubDaily)
    {
        if (policies.Count == 0) policies.Add("unknown");
        var value = policies.Count == 1 ? policies.Single() : $"mixed ({String.Join(", ", policies.Order(StringComparer.Ordinal))})";
        return new(value, rawDaily, rawSubDaily, policies.Contains("unknown"),
            policies.Any(policy => policy is "all" or "total_return" || policy.Contains("dividend", StringComparison.Ordinal)));
    }

    // Keep adapter adjustment labels while normalizing placeholders into one explicit unknown value.
    private static string Normalize(string? policy) => policy?.Trim().ToLowerInvariant() switch
    {
        null or "" or "unspecified" or "unknown" => "unknown",
        "none" or "unadjusted" => "raw",
        var value => value
    };
}
