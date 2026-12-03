using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Pipeline;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Backtesting;

internal sealed record PreparedStrategySnapshots(string StrategyId, string Ticker,
    IReadOnlyDictionary<string, IReadOnlyList<IndicatorSnapshot>> Snapshots);

public sealed partial class BacktestRunner
{
    private Dictionary<(string StrategyId, string Ticker), IReadOnlyDictionary<string, IReadOnlyList<IndicatorSnapshot>>>
        preparedStrategySnapshots = new();
    private readonly List<IndicatorSnapshotSpool> ownedIndicatorProjections = new();

    // Consume each completed source candle once while independent declarations share only identical indicator settings.
    // Existing candidate and portfolio adapters retain their audited execution behavior after this preparation boundary.
    private async Task<(CandlePipelineResult Market, IReadOnlyList<PreparedStrategySnapshots> Snapshots)>
        PrepareSubscribedIndicatorsAsync(BacktestRunConfig run, IReadOnlyCollection<StrategyDefinition> strategies,
            CandlePipelineResult market, CancellationToken token)
    {
        var originalProfile = market.Indicators?.EvidenceProfile
            ?? throw new InvalidDataException("Subscribed indicators require the prepared market's authoritative calendar.");
        var plan = StrategySubscriptionPlan.Create(strategies, run.Engine.IndicatorWarmupBars, originalProfile.OperationalRules);
        var settings = new Dictionary<string, MarketEvidenceProfile>(StringComparer.Ordinal);
        foreach (var consumer in plan.Consumers)
        {
            var frames = consumer.IndicatorTimeframes.AsEnumerable();
            if (IsDecisionHour(consumer.Strategy)) frames = frames.Append(ExecutionRules.DecisionHourFillTimeframe);
            MarketEvidenceProfile? consumerProfile = null;
            foreach (var timeframe in frames.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var key = consumer.GetIndicatorKey(timeframe);
                if (!settings.ContainsKey(key))
                    settings.Add(key, consumerProfile ??=
                        consumer.CreateEvidenceProfile(originalProfile.SessionSchedules, originalProfile.OperationalRules));
            }
        }
        // Daily bar-only opening-range confirmation reads candles. A five-minute indicator consumer still sees every close.
        var outputs = await PrepareProjectionGroupsAsync(run, market, settings, token);
        var outputsByTicker = outputs.ToLookup(output => output.Key.Ticker, StringComparer.OrdinalIgnoreCase);
        var projections = new List<PreparedStrategySnapshots>();
        foreach (var consumer in plan.Consumers)
        foreach (var state in market.TickerStates.Values)
        {
            var snapshots = outputsByTicker[state.Ticker].Where(item => item.Key.Key == consumer.GetIndicatorKey(item.Key.Timeframe))
                .ToDictionary(item => item.Key.Timeframe, item => (IReadOnlyList<IndicatorSnapshot>)item.Value,
                    StringComparer.OrdinalIgnoreCase);
            projections.Add(new(consumer.Strategy.StrategyId, state.Ticker, snapshots));
        }

        var states = market.TickerStates.ToDictionary(item => item.Key, item => item.Value with
        {
            SnapshotsByTimeframe = outputsByTicker[item.Key]
                .GroupBy(output => output.Key.Timeframe, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<IndicatorSnapshot>)group.First().Value,
                    StringComparer.OrdinalIgnoreCase)
        }, StringComparer.OrdinalIgnoreCase);
        return (market with { TickerStates = states, Metrics = market.Metrics with
        {
            IndicatorWorkItemCount = outputs.Count, IndicatorSnapshotSetCount = outputs.Count
        } }, projections);
    }

    // Route a strategy to its own declared profile and attach news only when that profile differs from the default projection.
    private IReadOnlyDictionary<string, IReadOnlyList<IndicatorSnapshot>> SelectStrategySnapshots(StrategyDefinition strategy,
        string ticker, IReadOnlyDictionary<string, IReadOnlyList<IndicatorSnapshot>> fallback,
        HistoricalCatalystView? overlay, CancellationToken token)
    {
        if (!preparedStrategySnapshots.TryGetValue((strategy.StrategyId, ticker), out var selected)) return fallback;
        return overlay?.Attach(selected, token) ?? selected;
    }
}
