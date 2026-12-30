using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Earnings;
using TradingFlow.Engine.Execution;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Regime;
using TradingFlow.Engine.Strategies;
using TradingFlow.Web.Services.Desk;

namespace TradingFlow.Web.Services.Signals;

/// <summary>What the rules of one strategy say about one stock on one finished trading day.</summary>
/// <param name="State">"signal" when all rules are met; "near" when only rules of the breakout day are open; "open" when another rule is open; "missing" without data.</param>
/// <param name="Entry">The close the rules were met at, the price of the next day's stop order when the strategy uses one, or for a stock without a signal the price the next day must close beyond.</param>
/// <param name="Missing">Why the stock could not be checked, or which fact is still unknown although all other rules are met; null when it was checked.</param>
/// <param name="DayRange">The usual range of a day (ATR of 14 days), used to measure how far the entry is away.</param>
public sealed record StockDayCheck(string Symbol, DateOnly? Day, string State, string Direction, IReadOnlyList<StrategyRuleCheck> Rules, string? Missing = null, decimal? Close = null,
    decimal? Entry = null, decimal? Stop = null, decimal? Target = null, decimal? DayRange = null, DateTimeOffset? DecidedAtUtc = null, string? DecisionSha256 = null, decimal? SpyClose = null)
{
    /// <summary>The result in words when the check words it itself, as a same-day check does; null for a nightly check.</summary>
    public string? Detail { get; init; }

    /// <summary>How a signal would be entered and closed when that is more than one entry, stop and target; null otherwise.</summary>
    public string? Plan { get; init; }
}

/// <summary>
/// Checks a stock for one finished day with the decision code that backtests and paper trading use, <see cref="StrategyDecisionKernel"/>. The
/// desk's rules, the signal record and the marks in the chart all come from here, so they cannot disagree.
/// </summary>
public static class StrategyDayChecker
{
    private static readonly StrategyDecisionKernel Kernel = new();

    // Facts that are published or read later. While one is unknown, a stock whose other rules are met is asked again instead of being refused.
    private static readonly IReadOnlyDictionary<string, string> UnknownYet = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [VixRegime.CloseUnknownReason] = "FRED has not published the VIX close of this day yet; it usually does so shortly after the next open.",
        [VixRegime.LookupFailedReason] = "The VIX closes could not be read from FRED.",
        [RegimeCalendar.ListingExchangeLookupFailedReason] = "The stock's exchange could not be read from Alpaca."
    };
    private const string EarningsUnknown = "The earnings dates could not be read.";

    /// <summary>Checks the newest day that was finished at a moment. Data that arrived later is not used.</summary>
    /// <param name="isLive">False for a past day: earnings dates then count only when they were known at that day's close.</param>
    public static StockDayCheck Check(AuthorizedRuntimeStrategy strategy, BacktestRunConfig profile, string symbol, StockStrategyEvidenceBatch batch, DateTimeOffset asOfUtc, bool isLive)
    {
        var definition = strategy.Definition;
        var direction = definition.Direction.Equals("short", StringComparison.OrdinalIgnoreCase) ? "short" : "long";
        var stock = batch.Stocks.GetValueOrDefault(symbol);
        if (stock?.Market is not { } market) return Missing(stock?.Missing ?? "No candles were returned for this stock.");
        if (isLive && stock.Missing is { } incomplete) return Missing(incomplete);
        var adjustment = MarketEvidenceOperationalRules.ForExecutionTimingPolicy(strategy.AdmissionProfile.ExecutionTimingPolicy).RequiredAdjustmentPolicy;
        var regime = StockStrategyEvidenceLoader.ResolveRegime(definition, Benchmarks(definition, stock), batch.Calendar, asOfUtc, stock.ListingExchange, batch.Vix, out var regimeMissing, stock.Eligibility, adjustment: adjustment, checkBorrow: isLive);
        if (regime is null) return Missing(regimeMissing ?? "The data of the market rule is missing.");
        if (StockStrategyEvidenceLoader.MissingAtDecision(definition, stock, batch.Calendar, asOfUtc, adjustment) is { } late) return Missing(late);
        var days = market.BarsByTimeframe[definition.Timeframe].Where(bar => bar.Timestamp.AddDays(1) <= asOfUtc).ToArray();
        try
        {
            var request = CreateRequest(strategy, profile, symbol, stock, batch, regime, days[^1], asOfUtc, isLive);
            var decision = Kernel.Evaluate(request);
            // The decision ends at the first missing rule. When that is the market, the stock's own rules are read as if the market allowed it.
            var described = regime.IsEligible ? decision : Kernel.Evaluate(request with { Candidate = request.Candidate with { Regime = regime with { IsEligible = true } } });
            var check = Describe(definition, symbol, direction, stock, days, regime, decision, described, asOfUtc);
            return FindUnknown(request, regime, described) is { } unknown ? check with { State = "missing", Missing = unknown } : check;
        }
        catch (InvalidOperationException error)
        {
            return Missing(error.Message);
        }

        StockDayCheck Missing(string reason) => new(symbol, null, "missing", direction, [], reason);
    }

    // Names the unknown fact when it alone decides whether this is a signal; null when another rule refuses the stock anyway.
    private static string? FindUnknown(StrategyDecisionRequest request, StrategyEligibilityEvidence regime, StrategyDecisionResult described)
    {
        var marketUnknown = UnknownFact(regime);
        if (!regime.IsEligible && marketUnknown is null) return null;
        if (described.IsTriggered) return marketUnknown;
        if (request.EarningsContext is not { ScheduleUnavailable: true } earnings) return null;
        var favourable = Kernel.Evaluate(request with { Candidate = request.Candidate with { Regime = regime with { IsEligible = true } }, EarningsContext = earnings with { ScheduleUnavailable = false } });
        return !favourable.IsTriggered ? null : marketUnknown is null ? EarningsUnknown : marketUnknown + " " + EarningsUnknown;
    }

    /// <summary>
    /// The finished days a strategy needs before its first decision, resolved as a backtest resolves them. A stock listed later is not checked.
    /// </summary>
    internal static int WarmupDays(StrategyDefinition strategy, BacktestRunConfig profile) =>
        StrategySubscriptionPlan.DecisionWarmupBars(strategy, BacktestWarmupResolver.Requirements(profile, [strategy]).Effective);

    // The same request a backtest builds for this day; the list the stock comes from decides nothing.
    private static StrategyDecisionRequest CreateRequest(AuthorizedRuntimeStrategy strategy, BacktestRunConfig profile, string symbol, StockStrategyEvidence stock, StockStrategyEvidenceBatch batch,
        StrategyEligibilityEvidence regime, OhlcvBar day, DateTimeOffset asOfUtc, bool isLive)
    {
        var definition = strategy.Definition;
        var setupKey = StrategyDecisionRequestAssembler.CreateSetupKey(definition.StrategyId, definition.Timeframe, day.Timestamp);
        var expires = asOfUtc.AddDays(1);
        var universe = new StrategyEligibilityEvidence(true, "desk_list", $"desk-list:{symbol}", asOfUtc, "{\"displayOnly\":true}");
        return StrategyDecisionRequestAssembler.Create(strategy, symbol, stock.Market!.BarsByTimeframe, stock.Market.SnapshotsByTimeframe, stock.News.Select(KnownWhenPublished).ToArray(), asOfUtc,
            // The kernel wants a saved candidate, as the backtest's journal makes one. Here nothing is ordered, so the saved evening list stands for it.
            StrategyDecisionRequestAssembler.CreateBacktestDiscovery(symbol, setupKey, asOfUtc, expires) with { IsPersisted = true }, universe, regime, StrategyCandidateState.DataWarming, 0, setupKey, asOfUtc, expires,
            WarmupDays(definition, profile), StrategyDecisionRequestAssembler.CreateDeterministicId(new { setupKey, symbol, strategy.Identity }), stock.ReferenceBars, stock.ReferenceSessions,
            stock.DrawdownContext, sessionSchedules: batch.Calendar,
            earningsContext: EarningsContextResolver.Resolve(definition, symbol, day.Timestamp, asOfUtc, batch.Earnings, batch.Calendar, isLive));
    }

    // The check runs after the day it is about, so it receives the day's news later than the day's end. It places no order; news counts from its publication on, or a stock with news would pass as one without.
    // The label says that this moment is a rule of this check and was not observed.
    private static CatalystEvent KnownWhenPublished(CatalystEvent news) => news with { ReceivedAt = news.Timestamp, DecisionAvailableAt = news.Timestamp,
        AvailabilityEvidence = "day_check_counts_from_publication", DecisionAvailabilityEvidence = "day_check_counts_from_publication" };

    // Puts the decision, all rules and the price lines together.
    private static StockDayCheck Describe(StrategyDefinition strategy, string symbol, string direction, StockStrategyEvidence stock, IReadOnlyList<OhlcvBar> days, StrategyEligibilityEvidence regime,
        StrategyDecisionResult decision, StrategyDecisionResult described, DateTimeOffset asOfUtc)
    {
        var last = days[^1];
        var snapshot = stock.Market!.SnapshotsByTimeframe[strategy.Timeframe].Last(day => day.Timestamp == last.Timestamp);
        var day = EarningsProximityCalculator.ResolveExchangeDate(last.Timestamp, strategy.Session.ExchangeTimezone);
        if (described.Signal is not { } signal) return new(symbol, day, "missing", direction, [], $"The rules could not be read for this day: {decision.NoEntryReason?.Replace('_', ' ') ?? "not enough finished days"}.");
        var rules = new List<StrategyRuleCheck>();
        if (DescribeMarket(strategy, regime) is { } market) rules.Add(market);
        if (Rejection(regime) == ShortBorrowEligibility.NotEasyToBorrowReason) rules.Add(new("Shares can easily be borrowed for a short sale (Alpaca, now)", false, null, false));
        rules.AddRange(StrategyRuleReporter.Describe(strategy, signal, snapshot));
        // While a fact of the market rule is unknown, the stock's own rules alone decide whether it is near its entry.
        var unknown = UnknownFact(regime);
        var known = unknown is null ? rules : rules.Skip(1).ToList();
        // A reason that none of the rules explains is shown as it is, never left out.
        if (!decision.IsTriggered && rules.All(rule => rule.Passed)) rules.Add(new("Entry", false, decision.NoEntryReason?.Replace('_', ' '), false));
        var spy = stock.RegimeBars?.LastOrDefault(bar => bar.Timestamp.AddDays(1) <= asOfUtc)?.Close;
        var state = decision.IsTriggered ? "signal" : known.All(rule => rule.Passed || rule.NeedsBreakoutDay) || IsOnlyBreakoutOpen(known, signal) ? "near" : "open";
        // A stock that only waits for the unknown fact already shows the prices it would have.
        if ((decision.OrderPlan ?? (unknown is null ? null : described.OrderPlan)) is not { } plan)
            return new(symbol, day, state, direction, rules, state == "near" ? unknown : null, last.Close, StrategyRuleReporter.NextEntryPrice(strategy, days), null, null, snapshot.Atr, asOfUtc, decision.SemanticDecisionSha256, spy);
        var risk = Math.Abs(plan.TriggerReferencePrice - plan.InitialStopPrice);
        decimal? target = plan.ProfitTargetMode == "r_multiple" ? plan.TriggerReferencePrice + (direction == "short" ? -1m : 1m) * risk * plan.TargetRMultiple : plan.ProfitTargetReferencePrice;
        return new(symbol, day, state, direction, rules, null, last.Close, plan.TriggerReferencePrice, plan.InitialStopPrice, target, snapshot.Atr, asOfUtc, decision.SemanticDecisionSha256, spy)
        { Plan = strategy.Execution.NextDayStopOrder is { } order ? DescribePlan(strategy, order, plan, risk, snapshot, last.Close) : null };
    }

    // The next day's stop order and the way out in one paragraph, with the averages of the evening.
    private static string DescribePlan(StrategyDefinition strategy, NextDayStopOrderRules order, StrategyOrderPlan plan, decimal risk, IndicatorSnapshot day, decimal close)
    {
        var isShort = plan.Direction == "short";
        var targets = order.Targets(day.Ema10, day.Sma10, day.Atr ?? 0m)!.Value;
        var entry = FormattableString.Invariant($"For the next trading day only: {(isShort ? "sell short" : "buy")} with a stop order at {plan.TriggerReferencePrice:0.00}, {order.TicksBeyondRange} cent {(isShort ? "below the day's lowest" : "above the day's highest")} price; without a fill nothing is done.")
            + (isShort && NextDayStopOrderRules.IsShortSaleLimited(plan.TriggerReferencePrice, close) ? " That is 10% below the close or lower, where short sales are limited, so the order may not be filled." : "");
        var way = order.SellAllAtrAboveSma10 is { } distance ? FormattableString.Invariant($"Sell everything at {targets.First:0.00}, {distance:0.##} usual day ranges above the 10-day average.")
            : FormattableString.Invariant($"{(isShort ? "Buy back" : "Sell")} half at {targets.First:0.00} ({AverageName(order.HalfAt)}) and the rest at {targets.Last:0.00} ({AverageName(order.RestAt)}).");
        var trail = order.TrailEma10AfterR is { } gain ? FormattableString.Invariant($" From a gain of {gain:0.##} times the risk the stop follows the {AverageName(NextDayStopOrderRules.Ema10)}{(gain * risk >= Math.Abs(targets.First - plan.TriggerReferencePrice) ? "; today's target comes before that, so only when the average has risen" : "")}.") : "";
        return FormattableString.Invariant($"{entry} {way}{trail} The averages move every day.{(strategy.EntryRules.ExcludeDaysBeforeEarnings is null ? " Earnings dates are not checked." : "")} The first target is {NextDayStopOrderRules.NearestTargetR(plan.TriggerReferencePrice, plan.InitialStopPrice, targets):0.0} times the risk away.");
    }

    private static string AverageName(string? average) => average == NextDayStopOrderRules.Ema10 ? "10-day exponential average" : "10-day average";

    // A base strategy has its breakout inside its one setup rule; its detail says when nothing else is open.
    private static bool IsOnlyBreakoutOpen(IEnumerable<StrategyRuleCheck> rules, TradeSignal signal) =>
        signal.VcpContractionRejectionDetail == "close_not_above_pivot_high" && rules.Count(rule => !rule.Passed && !rule.NeedsBreakoutDay) == 1;

    // The market rule in words, or null when the strategy has none.
    private static StrategyRuleCheck? DescribeMarket(StrategyDefinition strategy, StrategyEligibilityEvidence regime)
    {
        if (strategy.Regime is not { IsActive: true } rule) return null;
        var words = $"Market: {rule.BenchmarkSymbol} {(rule.IsBearishRule ? "below its falling" : "above its rising")} {rule.SmaPeriod}-day average"
            + (rule.UsesNasdaqHomeMarket ? $", {rule.NasdaqListingBenchmark} too for Nasdaq stocks" : "")
            + (rule.VixNoLongsAbove is { } most ? $", VIX at most {most:0.#}" : rule.VixNoShortsBelow is { } least ? $", VIX at least {least:0.#}" : "");
        var reason = Rejection(regime);
        // The loan of the shares is a rule of its own, not of the market.
        return new(words, regime.IsEligible || reason == ShortBorrowEligibility.NotEasyToBorrowReason, regime.IsEligible || reason is null || reason == ShortBorrowEligibility.NotEasyToBorrowReason ? null
            : UnknownYet.GetValueOrDefault(reason) ?? reason.Replace('_', ' '), false);
    }

    // What the market rule does not know yet, in words; null when it could be answered.
    private static string? UnknownFact(StrategyEligibilityEvidence regime) => !regime.IsEligible && Rejection(regime) is { } reason ? UnknownYet.GetValueOrDefault(reason) : null;

    // The reason code with which the market gate refused, or null.
    private static string? Rejection(StrategyEligibilityEvidence regime)
    {
        using var evidence = JsonDocument.Parse(regime.EvidenceJson);
        return evidence.RootElement.TryGetProperty("rejection", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
    }

    // The funds of the market rule under their names, as the rule reads them.
    private static Dictionary<string, IReadOnlyList<OhlcvBar>> Benchmarks(StrategyDefinition strategy, StockStrategyEvidence stock)
    {
        var funds = new Dictionary<string, IReadOnlyList<OhlcvBar>>(StringComparer.OrdinalIgnoreCase);
        if (strategy.Regime is not { IsActive: true } rule) return funds;
        if (stock.HomeMarketBars is { } home) funds[rule.NasdaqListingBenchmark!] = home;
        if (stock.RegimeBars is { } market) funds[rule.BenchmarkSymbol] = market;
        return funds;
    }
}
