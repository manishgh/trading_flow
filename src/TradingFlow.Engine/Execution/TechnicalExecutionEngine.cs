using System;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Market;

namespace TradingFlow.Engine.Execution;

public sealed class TechnicalExecutionEngine
{
    /// <summary>Identifies exit rules which express progress in units of the original entry-to-stop risk.</summary>
    public static bool UsesOriginalRiskForProgress(StrategyDefinition strategy) =>
        strategy.ExitRules.BreakevenActivationR is not null || strategy.ExitRules.StaleTradeMaxHoldBars is not null;

    /// <summary>
    /// Returns the strategy without its stale-trade and breakeven rules when they measure progress in original fill risk
    /// and that risk is not positive (the fill gapped through the stop, which the resting stop then handles). Otherwise
    /// returns the strategy unchanged. Shared by the daily, short and five-minute backtest paths.
    /// </summary>
    public static StrategyDefinition WithoutProgressRulesUnlessRiskPositive(StrategyDefinition strategy, decimal progressDistance) =>
        UsesOriginalRiskForProgress(strategy) && progressDistance <= 0m
            ? strategy with
            {
                ExitRules = strategy.ExitRules with
                {
                    StaleTradeMaxHoldBars = null,
                    StaleTradeMinProfitR = null,
                    BreakevenActivationR = null,
                    BreakevenOffsetR = null
                }
            }
            : strategy;

    /// <summary>Uses the actual fill and original protective stop for progress rules, preserving legacy planning risk otherwise.</summary>
    public static decimal ResolveProgressRiskDistance(StrategyDefinition strategy, bool isShort, decimal fillPrice,
        decimal initialStop, decimal planningDistance)
    {
        if (!UsesOriginalRiskForProgress(strategy)) return planningDistance;
        return isShort ? initialStop - fillPrice : fillPrice - initialStop;
    }

    /// <summary>Finds the completed entry session for daily progress rules, whose source timestamp is midnight rather than the fill time.</summary>
    public static int FindProgressEntryIndex(StrategyDefinition strategy, IReadOnlyList<OhlcvBar> bars, DateTimeOffset entryTimestamp)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(strategy.Session.ExchangeTimezone);
        var entryDate = TimeZoneInfo.ConvertTime(entryTimestamp, zone).Date;
        var daily = TimeframeParser.IsDailyOrHigher(strategy.Execution.Timeframe);
        for (var index = 0; index < bars.Count; index++)
        {
            if (daily)
            {
                var sessionDate = TimeZoneInfo.ConvertTime(bars[index].Timestamp, zone).Date;
                if (sessionDate == entryDate) return index;
                if (sessionDate > entryDate) return bars.Count;
            }
            else if (bars[index].Timestamp >= entryTimestamp) return index;
        }
        return bars.Count;
    }

    /// <summary>Rejects policies whose paired stop/target lifecycle is not supported by the caller.</summary>
    public static void RequireSupportedExitPolicy(StrategyDefinition strategy)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        if (strategy.ExitRules.ContinuationProtection is not null)
            throw new NotSupportedException(
                "Continuation protection requires the day-trading order lifecycle; this execution path cannot apply its stop and target updates yet.");
        if (UsesOriginalRiskForProgress(strategy) && !strategy.ExitRules.HasProtectiveStop)
            throw new NotSupportedException("Breakeven and stale-trade exits require an original protective stop to establish entry risk.");
    }

    /// <summary>
    /// Refuses, before any order work, a strategy that uses rules only the daily backtest replay implements: a decision schedule
    /// (paper and live do not yet pass the exchange calendar's next session), the entry-factor exit (the paper position
    /// guardian does not apply it, so a position without a stop or target would never be sold) and a stop order for the next day.
    /// </summary>
    public static void RequireNoBacktestOnlyRules(StrategyDefinition strategy)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        // The shared stop-replacement command can only raise sell stops. A short position's buy stop would be
        // refused at the broker step after entry, leaving the backtest's tighter stop unapplied, so refuse it first.
        if (strategy.AllowsShortEntries() &&
            (strategy.ExitRules.BreakevenActivationR is not null || strategy.ExitRules.EnableAtrTrailingStop))
            throw new NotSupportedException(
                $"{strategy.StrategyName} is a short strategy with a break-even or ATR trailing stop; paper and live trading can only move stops for long positions.");
        if (strategy.EntryRules.DecisionSchedule is not null || strategy.ExitRules.ExitOnEntryFactorAtOrBelow is not null ||
            strategy.ExitRules.EntryFactorExitSchedule is not null || strategy.ExitRules.ExitWhenOffList)
            throw new NotSupportedException(
                $"{strategy.StrategyName} uses a decision schedule, the entry-factor exit or the off-list exit, which only the daily backtest replay applies; it cannot run in paper or live trading yet.");
        if (strategy.Execution.NextDayStopOrder is not null)
            throw new NotSupportedException($"{strategy.StrategyName} enters by a stop order for the next day and sells in parts. Only a daily backtest applies that; it cannot run in paper or live trading.");
    }

    public const string EntryFactorExitReason = "technical_exit_entry_factor";
    public const string PreEarningsExitReason = "pre_earnings_exit";
    public const string AdverseNewsReversalExitReason = "adverse_news_reversal_exit";

    /// <summary>
    /// Evaluates whether an open position must trigger <see cref="AdverseNewsReversalExitReason"/> because BOTH:
    /// (1) an adverse FinBERT-classified catalyst was published strictly after entry and was causally available at or before
    /// <paramref name="decisionUtc"/> within <see cref="ExitRules.EffectiveAdverseNewsLookbackHours"/> (honoring the frozen
    /// historical receipt-delay contract when <paramref name="ignoreObservedReceiptForHistoricalResearch"/> is true, and observed
    /// <c>DecisionAvailableAt</c>/<c>ReceivedAt</c> plus <c>UpdatedAt</c> otherwise), AND
    /// (2) objective price weakness confirms a real reversal according to <see cref="ExitRules.EffectiveAdverseNewsReversalMode"/>.
    /// Shared across BacktestRunner and LiveRunner so both modes obey identical decision semantics.
    /// </summary>
    public static string? GetAdverseNewsReversalExitReason(
        StrategyDefinition strategy,
        bool isShort,
        decimal entryPrice,
        DateTimeOffset entryTimestampUtc,
        decimal currentPrice,
        decimal? priorBarLow,
        decimal? priorBarHigh,
        decimal? sessionVwap,
        DateTimeOffset decisionUtc,
        IReadOnlyList<CatalystEvent>? catalysts,
        int receiptDelayMinutes = 0,
        bool ignoreObservedReceiptForHistoricalResearch = false)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        if (!strategy.ExitRules.ExitOnAdverseNewsReversal ||
            catalysts is null ||
            catalysts.Count == 0 ||
            entryPrice <= 0m ||
            currentPrice <= 0m)
        {
            return null;
        }

        if (!IsAdverseNewsPriceReversalConfirmed(
                strategy.ExitRules.EffectiveAdverseNewsReversalMode,
                isShort,
                entryPrice,
                currentPrice,
                priorBarLow,
                priorBarHigh,
                sessionVwap))
        {
            return null;
        }

        return HasFreshPostEntryAdverseCatalyst(
            strategy.ExitRules,
            isShort,
            entryTimestampUtc,
            decisionUtc,
            catalysts,
            receiptDelayMinutes,
            ignoreObservedReceiptForHistoricalResearch)
            ? AdverseNewsReversalExitReason
            : null;
    }

    // Requires objective price weakness before acting on an adverse headline so noisy articles on rising positions do not trigger exits.
    // Exposed publicly so callers can short-circuit before querying indexed historical catalyst storage when price has not reversed.
    public static bool IsAdverseNewsPriceReversalConfirmed(
        string reversalMode,
        bool isShort,
        decimal entryPrice,
        decimal currentPrice,
        decimal? priorBarLow,
        decimal? priorBarHigh,
        decimal? sessionVwap)
    {
        if (entryPrice <= 0m || currentPrice <= 0m)
        {
            return false;
        }

        if (reversalMode.Equals(ExitRules.PriceBelowVwapAndEntryMode, StringComparison.OrdinalIgnoreCase))
        {
            return isShort
                ? currentPrice > entryPrice && sessionVwap is > 0m && currentPrice > sessionVwap.Value
                : currentPrice < entryPrice && sessionVwap is > 0m && currentPrice < sessionVwap.Value;
        }

        return isShort
            ? currentPrice > entryPrice || (priorBarHigh is > 0m && currentPrice > priorBarHigh.Value)
            : currentPrice < entryPrice || (priorBarLow is > 0m && currentPrice < priorBarLow.Value);
    }

    // Scans catalysts strictly inside (entryTimestampUtc, decisionUtc] within the configured lookback window for adverse FinBERT sentiment.
    // Enforces TierOneCatalystEvaluator.EffectiveAvailableAtUtc (including UpdatedAt and ReceivedAt/DecisionAvailableAt) so live/paper
    // never leaks unreceived/unrevised stories while historical backtests honor their explicit frozen receipt-delay assumption.
    private static bool HasFreshPostEntryAdverseCatalyst(
        ExitRules exitRules,
        bool isShort,
        DateTimeOffset entryTimestampUtc,
        DateTimeOffset decisionUtc,
        IReadOnlyList<CatalystEvent> catalysts,
        int receiptDelayMinutes,
        bool ignoreObservedReceiptForHistoricalResearch)
    {
        var entryUtc = entryTimestampUtc.ToUniversalTime();
        var cutoffUtc = decisionUtc.ToUniversalTime();
        var maxAgeHours = (double)exitRules.EffectiveAdverseNewsLookbackHours;
        var longThreshold = exitRules.EffectiveAdverseNewsSentimentThreshold;
        var shortThreshold = Math.Abs(longThreshold);

        for (var i = 0; i < catalysts.Count; i++)
        {
            var catalyst = catalysts[i];
            var publishedUtc = catalyst.Timestamp.ToUniversalTime();
            if (publishedUtc <= entryUtc || publishedUtc > cutoffUtc)
            {
                continue;
            }

            if (!ignoreObservedReceiptForHistoricalResearch &&
                catalyst.ReceivedAt is { } receivedAt &&
                receivedAt.ToUniversalTime() > cutoffUtc)
            {
                continue;
            }

            var availableUtc = TradingFlow.Engine.Catalysts.TierOneCatalystEvaluator.EffectiveAvailableAtUtc(
                catalyst,
                receiptDelayMinutes,
                ignoreObservedReceiptForHistoricalResearch);
            if (availableUtc > cutoffUtc)
            {
                continue;
            }

            if ((cutoffUtc - publishedUtc).TotalHours > maxAgeHours)
            {
                continue;
            }

            var isAdverse = isShort
                ? catalyst.SentimentScore >= shortThreshold
                : catalyst.SentimentScore <= longThreshold;
            if (isAdverse)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Evaluates whether an open position must trigger <see cref="PreEarningsExitReason"/> on the current decision session
    /// using strictly causal point-in-time earnings schedule entries (<c>FirstSeenAtUtc &lt;= asOfUtc</c>).
    /// </summary>
    public static string? GetPreEarningsExitReason(
        StrategyDefinition strategy,
        DateOnly decisionDateExchange,
        DateTimeOffset asOfUtc,
        IReadOnlyList<TradingFlow.Domain.Earnings.EarningsScheduleEntry> knownEvents,
        bool fillAtNextOpen,
        IReadOnlyDictionary<DateOnly, TradingFlow.Engine.Indicators.MarketSessionSchedule>? schedules = null)
    {
        if (!strategy.ExitRules.ExitBeforeEarningsClose)
        {
            return null;
        }

        var proximity = TradingFlow.Engine.Earnings.EarningsProximityCalculator.FindNearestKnownUpcoming(
            decisionDateExchange,
            asOfUtc,
            knownEvents,
            schedules);
        return TradingFlow.Engine.Earnings.EarningsProximityCalculator.ShouldExitBeforeEarningsClose(
            strategy.ExitRules.ExitBeforeEarningsClose,
            proximity,
            fillAtNextOpen)
            ? PreEarningsExitReason
            : null;
    }

    /// <summary>
    /// Shared completed-bar pre-earnings exit evaluator used by both the native daily backtest simulator and
    /// fine/SIP daily exit planning. Resolves the bar's exchange decision date and causal close UTC timestamp,
    /// queries <paramref name="earningsLookup"/>, and returns <see cref="PreEarningsExitReason"/> when due.
    /// </summary>
    public static string? GetCompletedBarPreEarningsExitReason(
        StrategyDefinition strategy,
        OhlcvBar bar,
        TradingFlow.Domain.Earnings.IEarningsScheduleLookup? earningsLookup,
        bool fillAtNextOpen,
        IReadOnlyDictionary<DateOnly, TradingFlow.Engine.Indicators.MarketSessionSchedule>? schedules = null)
    {
        if (!strategy.ExitRules.ExitBeforeEarningsClose || earningsLookup is null)
        {
            return null;
        }

        var decisionDate = TradingFlow.Engine.Earnings.EarningsProximityCalculator.ResolveExchangeDate(
            bar.Timestamp,
            strategy.Session.ExchangeTimezone);
        var asOfUtc = TradingFlow.Engine.Earnings.EarningsProximityCalculator.ResolveDecisionCloseUtc(
            bar,
            strategy.Execution.Timeframe,
            strategy.Session.ExchangeTimezone,
            schedules,
            strategy.Session.IsContinuousMarket);
        var lookupEndDate = TradingFlow.Engine.Earnings.EarningsProximityCalculator.ResolveLookupEndDate(
            decisionDate,
            excludeDaysBeforeEarnings: null,
            exitBeforeEarningsClose: true);
        var events = earningsLookup.GetKnownUpcomingEarnings(bar.Ticker, asOfUtc, decisionDate, lookupEndDate);
        return GetPreEarningsExitReason(
            strategy,
            decisionDate,
            asOfUtc,
            events,
            fillAtNextOpen,
            schedules);
    }

    /// <summary>
    /// Exit when the entry rule's technical factor, recomputed on completed bar <paramref name="index"/>, is at or below the
    /// strategy's exit threshold (for example the close falling below its 210-day average). Checked only when
    /// <paramref name="isScheduledSession"/> says this session is on the exit schedule. The caller fills at the next open.
    /// A factor that cannot be computed keeps the position: no exit is invented from missing history.
    /// </summary>
    public static string? GetEntryFactorExitReason(StrategyDefinition strategy, IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots, int index, bool isScheduledSession)
    {
        if (strategy.ExitRules.ExitOnEntryFactorAtOrBelow is not { } threshold || !isScheduledSession) return null;
        var factor = strategy.EntryRules.TechnicalFactor
            ?? throw new InvalidOperationException("exit_on_entry_factor_at_or_below requires entry_rules.technical_factor.");
        var evidence = TradingFlow.Engine.Strategies.TechnicalFactorCalculator.Analyze(
            factor, bars, snapshots, index, null, bars[index].Timestamp);
        return evidence.Value is { } value && value <= threshold ? EntryFactorExitReason : null;
    }

    /// <summary>Evaluates supported long exits with resting protection first; a breakeven update from this completed bar applies to the next bar.</summary>
    public (decimal? ExitPrice, string? ExitReason) EvaluateBarForExit(
        StrategyDefinition strategy,
        OhlcvBar bar,
        IndicatorSnapshot snapshot,
        decimal entryPrice,
        decimal initialStopLossPrice,
        decimal takeProfitPrice,
        DateTimeOffset entryTimestamp,
        decimal stopDistance,
        int barsHeld,
        ref decimal currentStopLossPrice,
        ref decimal highestHighSinceEntry,
        decimal? priceLogSlope = null,
        decimal? volumeLogSlope = null,
        IndicatorSnapshot? previousSnapshot = null)
    {
        RequireSupportedExitPolicy(strategy);
        // Update Effective Stop Loss
        if (strategy.ExitRules.BreakevenActivationR is null)
            currentStopLossPrice = CalculateEffectiveStopLoss(
            strategy,
            snapshot,
            entryPrice,
            stopDistance,
            initialStopLossPrice,
            currentStopLossPrice,
            highestHighSinceEntry);

        // Check Hard Stop Loss
        if (strategy.ExitRules.HasProtectiveStop && bar.Low <= currentStopLossPrice)
        {
            var exitReason = currentStopLossPrice > initialStopLossPrice ? "trailing_stop" : "stop_loss";
            return (currentStopLossPrice, exitReason);
        }

        // Check Hard Take Profit
        if (strategy.ExitRules.HasProfitTarget && bar.High >= takeProfitPrice)
        {
            return (takeProfitPrice, "take_profit");
        }

        var scheduledReason = GetTechnicalOrTimeExitReason(strategy, snapshot, barsHeld,
            bar.Timestamp, entryTimestamp, priceLogSlope, volumeLogSlope, previousSnapshot,
            entryPrice: entryPrice, stopDistance: stopDistance);
        if (scheduledReason is not null) return (bar.Close, scheduledReason);

        // Update High Watermark for next iteration
        highestHighSinceEntry = Math.Max(highestHighSinceEntry, bar.High);
        if (strategy.ExitRules.BreakevenActivationR is not null)
            currentStopLossPrice = CalculateEffectiveStopLoss(strategy, snapshot, entryPrice, stopDistance,
                initialStopLossPrice, currentStopLossPrice, highestHighSinceEntry);

        return (null, null);
    }

    /// <summary>
    /// Evaluates supported short exits on one completed bar with existing protection before technical or time exits,
    /// mirroring <see cref="EvaluateBarForExit"/> so backtest and live short execution share identical precedence.
    /// Updates <paramref name="currentStopLossPrice"/> when ATR trailing is active or breakeven tightens on the completed bar,
    /// and <paramref name="lowestLowSinceEntry"/> when the position remains open.
    /// </summary>
    public (decimal? ExitPrice, string? ExitReason) EvaluateShortBarForExit(
        StrategyDefinition strategy,
        OhlcvBar bar,
        IndicatorSnapshot snapshot,
        decimal entryPrice,
        decimal initialStopLossPrice,
        decimal takeProfitPrice,
        DateTimeOffset entryTimestamp,
        decimal stopDistance,
        int barsHeld,
        ref decimal currentStopLossPrice,
        ref decimal lowestLowSinceEntry,
        IndicatorSnapshot? previousSnapshot = null)
    {
        RequireSupportedExitPolicy(strategy);
        if (strategy.ExitRules.BreakevenActivationR is null)
            currentStopLossPrice = CalculateEffectiveShortStopLoss(
            strategy,
            snapshot,
            entryPrice,
            stopDistance,
            initialStopLossPrice,
            currentStopLossPrice,
            lowestLowSinceEntry);

        if (strategy.ExitRules.HasProtectiveStop && bar.High >= currentStopLossPrice)
        {
            var exitReason = currentStopLossPrice < initialStopLossPrice ? "trailing_stop" : "stop_loss";
            return (currentStopLossPrice, exitReason);
        }

        if (strategy.ExitRules.HasProfitTarget && bar.Low <= takeProfitPrice)
        {
            return (takeProfitPrice, "take_profit");
        }

        var scheduledReason = GetShortTechnicalOrTimeExitReason(
            strategy,
            snapshot,
            barsHeld,
            bar.Timestamp,
            entryTimestamp,
            previousSnapshot,
            entryPrice: entryPrice,
            stopDistance: stopDistance);
        if (scheduledReason is not null)
        {
            return (bar.Close, scheduledReason);
        }

        lowestLowSinceEntry = Math.Min(lowestLowSinceEntry, bar.Low);
        if (strategy.ExitRules.BreakevenActivationR is not null)
            currentStopLossPrice = CalculateEffectiveShortStopLoss(strategy, snapshot, entryPrice, stopDistance,
                initialStopLossPrice, currentStopLossPrice, lowestLowSinceEntry);
        return (null, null);
    }

    // The short side's technical exits (after the minimum hold), then the bar-count and hour limits, read from one observation:
    // shared by the daily and decision-hour backtest builders and research signal studies. Returns
    // the first exit reason or null; optional observations retain all true conditions in the same precedence.
    public static string? GetShortTechnicalOrTimeExitReason(StrategyDefinition strategy, IndicatorSnapshot snapshot, int barsHeld,
        DateTimeOffset sourceTimestamp, DateTimeOffset entryTimestamp, IndicatorSnapshot? previousSnapshot,
        ICollection<BacktestExitCondition>? observations = null, decimal entryPrice = 0m, decimal stopDistance = 0m)
    {
        var match = new ExitConditionSelection(observations);
        if (barsHeld >= strategy.ExitRules.MinHoldBarsBeforeTechnicalExit)
        {
            if (strategy.ExitRules.ExitOnCloseBelowVwap && snapshot.Vwap is { } vwap && snapshot.CurrentPrice > vwap &&
                match.Add("technical_exit_above_vwap", BacktestExitCondition.CloseAboveVwap))
                return match.Reason;
            if (strategy.ExitRules.ExitOnMacdHistogramNegative && snapshot.MacdHistogram is { } histogram && histogram > 0 &&
                match.Add("technical_exit_macd_histogram_positive", BacktestExitCondition.PositiveMacdHistogram))
                return match.Reason;
            // Connors short mirror: cover when the close falls below its 5-day average.
            if (strategy.ExitRules.ExitOnCloseBelowSma5 && snapshot.Sma5 is { } sma5 && snapshot.CurrentPrice < sma5 &&
                match.Add("technical_exit_below_sma5", BacktestExitCondition.CloseBelowSma5))
                return match.Reason;
            if (strategy.ExitRules.ExitShortOnSma10CrossAboveSma20 && IsSma10CrossedAboveSma20(snapshot, previousSnapshot) &&
                match.Add("technical_exit_sma10_cross_above_sma20", BacktestExitCondition.Sma10CrossAboveSma20))
                return match.Reason;
        }

        return CheckTimeExits(strategy, snapshot, barsHeld, sourceTimestamp, entryTimestamp, entryPrice, stopDistance, isShort: true, match);
    }

    // Use the same technical and time predicates for the primary reason and reporting.
    public string? GetTechnicalOrTimeExitReason(StrategyDefinition strategy,
        IndicatorSnapshot snapshot, int barsHeld, DateTimeOffset sourceTimestamp,
        DateTimeOffset entrySourceTimestamp, decimal? priceLogSlope = null,
        decimal? volumeLogSlope = null, IndicatorSnapshot? previousSnapshot = null,
        ICollection<BacktestExitCondition>? observations = null,
        decimal entryPrice = 0m, decimal stopDistance = 0m)
    {
        var technical = GetTechnicalExitReason(strategy, snapshot, barsHeld,
            priceLogSlope, volumeLogSlope, previousSnapshot, observations);
        if (technical is not null && observations is null) return technical;
        return CheckTimeExits(strategy, snapshot, barsHeld, sourceTimestamp, entrySourceTimestamp, entryPrice, stopDistance, isShort: false, new(observations, technical));
    }

    // Evaluates stale-trade no-progress exit first (closing laggards below StaleTradeMinProfitR), then absolute bar and elapsed-hour caps.
    private static string? CheckTimeExits(StrategyDefinition strategy, IndicatorSnapshot snapshot, int barsHeld, DateTimeOffset sourceTimestamp,
        DateTimeOffset entryTimestamp, decimal entryPrice, decimal stopDistance, bool isShort, ExitConditionSelection match)
    {
        if (strategy.ExitRules.StaleTradeMaxHoldBars is { } staleBars &&
            strategy.ExitRules.StaleTradeMinProfitR is { } minProfitR &&
            barsHeld >= staleBars)
        {
            if (entryPrice <= 0m || stopDistance <= 0m)
                throw new InvalidOperationException("Stale-trade exits require the actual entry fill price and its positive distance to the original protective stop.");
            var currentProfitR = isShort
                ? (entryPrice - snapshot.CurrentPrice) / stopDistance
                : (snapshot.CurrentPrice - entryPrice) / stopDistance;
            if (currentProfitR < minProfitR &&
                match.Add("stale_trade_exit", BacktestExitCondition.StaleTradeNoProgress))
            {
                return match.Reason;
            }
        }
        if (strategy.ExitRules.MaxHoldBars is { } maximum && maximum > 0 && barsHeld >= maximum &&
            match.Add("max_hold_bars", BacktestExitCondition.MaxHoldBars))
            return match.Reason;
        if (sourceTimestamp >= entryTimestamp.AddHours((double)strategy.ExitRules.MaxHoldHours))
            match.Add("max_hold", BacktestExitCondition.MaxHoldTime);
        return match.Reason;
    }

    // Record the first matching legacy reason and tell ordinary callers when to short-circuit.
    private struct ExitConditionSelection(ICollection<BacktestExitCondition>? observations, string? reason = null)
    {
        public string? Reason { get; private set; } = reason;

        public bool Add(string candidateReason, BacktestExitCondition condition)
        {
            Reason ??= candidateReason;
            observations?.Add(condition);
            return observations is null;
        }
    }

    /// <summary>Calculates the existing ATR stop; continuation protection needs its own stateful lifecycle.</summary>
    public decimal CalculateEffectiveStopLoss(
        StrategyDefinition strategy,
        IndicatorSnapshot snapshot,
        decimal entryPrice,
        decimal stopDistance,
        decimal initialStopLossPrice,
        decimal currentStopLossPrice,
        decimal highestHighSinceEntry)
    {
        RequireSupportedExitPolicy(strategy);
        if (stopDistance <= 0m)
        {
            return currentStopLossPrice;
        }

        var profitR = (highestHighSinceEntry - entryPrice) / stopDistance;
        var updatedStop = currentStopLossPrice;
        if (strategy.ExitRules.BreakevenActivationR is { } beActR && profitR >= beActR)
        {
            var offsetR = strategy.ExitRules.BreakevenOffsetR ?? 0.05m;
            var breakevenStop = entryPrice + (offsetR * stopDistance);
            updatedStop = Math.Max(initialStopLossPrice, Math.Max(updatedStop, breakevenStop));
        }

        var volatilityUnit = strategy.ExitRules.ResolveVolatilityUnit(snapshot);
        if (!strategy.ExitRules.EnableAtrTrailingStop ||
            volatilityUnit is not > 0m ||
            profitR < strategy.ExitRules.TrailingActivationR)
        {
            return updatedStop;
        }

        var trailingStop = highestHighSinceEntry - (strategy.ExitRules.TrailingStopAtrMultiple * volatilityUnit.Value);
        return Math.Max(initialStopLossPrice, Math.Max(updatedStop, trailingStop));
    }

    /// <summary>
    /// Calculates the short-side ATR/MTR trailing stop, monotonically lowering the protective buy-stop
    /// once unrealized profit reaches <see cref="ExitRules.TrailingActivationR"/> without ever loosening above
    /// <paramref name="initialStopLossPrice"/> or <paramref name="currentStopLossPrice"/>.
    /// </summary>
    public decimal CalculateEffectiveShortStopLoss(
        StrategyDefinition strategy,
        IndicatorSnapshot snapshot,
        decimal entryPrice,
        decimal stopDistance,
        decimal initialStopLossPrice,
        decimal currentStopLossPrice,
        decimal lowestLowSinceEntry)
    {
        RequireSupportedExitPolicy(strategy);
        if (stopDistance <= 0m)
        {
            return currentStopLossPrice;
        }

        var profitR = (entryPrice - lowestLowSinceEntry) / stopDistance;
        var updatedStop = currentStopLossPrice;
        if (strategy.ExitRules.BreakevenActivationR is { } beActR && profitR >= beActR)
        {
            var offsetR = strategy.ExitRules.BreakevenOffsetR ?? 0.05m;
            var breakevenStop = entryPrice - (offsetR * stopDistance);
            updatedStop = Math.Min(initialStopLossPrice, Math.Min(updatedStop, breakevenStop));
        }

        var volatilityUnit = strategy.ExitRules.ResolveVolatilityUnit(snapshot);
        if (!strategy.ExitRules.EnableAtrTrailingStop ||
            volatilityUnit is not > 0m ||
            profitR < strategy.ExitRules.TrailingActivationR)
        {
            return updatedStop;
        }

        var trailingStop = lowestLowSinceEntry + (strategy.ExitRules.TrailingStopAtrMultiple * volatilityUnit.Value);
        return Math.Min(initialStopLossPrice, Math.Min(updatedStop, trailingStop));
    }

    // Observe true long technical predicates only after the configured minimum holding period.
    public string? GetTechnicalExitReason(
        StrategyDefinition strategy,
        IndicatorSnapshot snapshot,
        int barsHeld,
        decimal? priceLogSlope = null,
        decimal? volumeLogSlope = null,
        IndicatorSnapshot? previousSnapshot = null,
        ICollection<BacktestExitCondition>? observations = null)
    {
        if (barsHeld < strategy.ExitRules.MinHoldBarsBeforeTechnicalExit)
        {
            return null;
        }

        var match = new ExitConditionSelection(observations);
        // A confirmed EMA20 exit requires the previous completed close below its own EMA20 too.
        if (strategy.ExitRules.ExitOnCloseBelowEma20 &&
            snapshot.Ema20 is not null &&
            snapshot.CurrentPrice < snapshot.Ema20.Value &&
            (!strategy.ExitRules.RequireConfirmedEma20Exit ||
                (previousSnapshot is { Ema20: { } previousEma20 } && previousSnapshot.CurrentPrice < previousEma20)) &&
            match.Add("technical_exit_below_ema20", BacktestExitCondition.CloseBelowEma20))
            return match.Reason;

        // Institutional 10-week (50-SMA) floor exit (PDF Figure 6): triggers on a heavy-volume break below SMA50 (today's
        // volume >= Sma50ExitMinVolumeVs50DayAverage x the prior 50 sessions' mean volume) or on 2 consecutive closes below
        // SMA50 when confirmed exit is enabled. Without 50 earlier sessions the heavy-volume test cannot pass.
        if (strategy.ExitRules.ExitOnCloseBelowSma50 &&
            snapshot.Sma50 is { } sma50 &&
            snapshot.CurrentPrice < sma50)
        {
            var heavyVolumeBreak = strategy.ExitRules.Sma50ExitMinVolumeVs50DayAverage is { } minVolumeRatio &&
                snapshot.AverageVolume50 is { } averageVolume50 &&
                averageVolume50 > 0m &&
                snapshot.CurrentVolume >= minVolumeRatio * averageVolume50;
            var confirmedBreak = !strategy.ExitRules.RequireConfirmedSma50Exit ||
                (previousSnapshot is { Sma50: { } prevSma50 } && previousSnapshot.CurrentPrice < prevSma50);
            if (strategy.ExitRules.Sma50ExitMinVolumeVs50DayAverage is not null && !strategy.ExitRules.RequireConfirmedSma50Exit)
            {
                if (heavyVolumeBreak && match.Add("technical_exit_below_sma50_heavy_volume", BacktestExitCondition.CloseBelowSma50))
                    return match.Reason;
            }
            else if ((heavyVolumeBreak || confirmedBreak) &&
                match.Add(heavyVolumeBreak ? "technical_exit_below_sma50_heavy_volume" : "technical_exit_below_sma50", BacktestExitCondition.CloseBelowSma50))
            {
                return match.Reason;
            }
        }

        // If confirmed VWAP failure is enabled, a single close below VWAP is only a warning.
        // The caller should use ShouldExitLongOnConfirmedVwapFailure before evaluating standard exits.
        if (strategy.ExitRules.ExitOnCloseBelowVwap &&
            !strategy.ExitRules.EnableConfirmedVwapExit &&
            snapshot.Vwap is not null &&
            snapshot.CurrentPrice < snapshot.Vwap.Value &&
            match.Add("technical_exit_below_vwap", BacktestExitCondition.CloseBelowVwap))
            return match.Reason;

        if (strategy.ExitRules.ExitOnEma10CrossBelowEma20 &&
            IsEma10CrossedBelowEma20(snapshot, previousSnapshot) &&
            match.Add("technical_exit_ema10_cross_below_ema20", BacktestExitCondition.Ema10CrossBelowEma20))
            return match.Reason;

        if (strategy.ExitRules.ExitOnMacdHistogramNegative &&
            snapshot.MacdHistogram is not null &&
            snapshot.MacdHistogram.Value < 0 &&
            match.Add("technical_exit_macd_histogram_negative", BacktestExitCondition.NegativeMacdHistogram))
            return match.Reason;

        if (strategy.ExitRules.ExitOnCloseAboveSma5 && snapshot.Sma5 is { } sma5 && snapshot.CurrentPrice > sma5 &&
            match.Add("technical_exit_above_sma5", BacktestExitCondition.CloseAboveSma5))
            return match.Reason;

        if (strategy.ExitRules.ExitOnRsi2Above is { } maxRsi2 &&
            snapshot.Rsi2 is { } rsi2 &&
            rsi2 > maxRsi2 &&
            match.Add("technical_exit_rsi2_recovered", BacktestExitCondition.Rsi2Recovery))
            return match.Reason;

        if (strategy.ExitRules.ExitOnSma10NearSma20 &&
            IsSma10NearSma20(snapshot, strategy.ExitRules.Sma10NearSma20Pct) &&
            match.Add("technical_exit_sma10_near_sma20", BacktestExitCondition.Sma10NearSma20))
            return match.Reason;

        if (strategy.ExitRules.ExitOnSma10CrossBelowSma20 &&
            previousSnapshot is not null &&
            previousSnapshot.Sma10 is { } previousSma10 &&
            previousSnapshot.Sma20 is { } previousSma20 &&
            snapshot.Sma10 is { } currentSma10 &&
            snapshot.Sma20 is { } currentSma20 &&
            previousSma10 >= previousSma20 &&
            currentSma10 < currentSma20 &&
            match.Add("technical_exit_sma10_cross_below_sma20", BacktestExitCondition.Sma10CrossBelowSma20))
            return match.Reason;

        if (strategy.ExitRules.ExitOnLogPriceFade &&
            priceLogSlope is { } slope &&
            slope <= strategy.ExitRules.MaxExitLogPriceSlope &&
            (!strategy.ExitRules.RequireRisingVolumeForLogFadeExit ||
                (volumeLogSlope is { } volumeSlope && volumeSlope >= strategy.ExitRules.MinExitLogVolumeSlope)) &&
            (!strategy.ExitRules.RequireBelowVwapForLogFadeExit ||
                (snapshot.Vwap is { } vwap && snapshot.CurrentPrice < vwap)) &&
            match.Add("technical_exit_log_price_fade", BacktestExitCondition.LogPriceFade))
            return match.Reason;

        return match.Reason;
    }

    public static bool IsSma10NearSma20(IndicatorSnapshot snapshot, decimal nearPct)
    {
        if (snapshot.Sma10 is null || snapshot.Sma20 is null || snapshot.Sma20.Value == 0m)
        {
            return false;
        }

        var distancePct = Math.Abs(snapshot.Sma10.Value - snapshot.Sma20.Value) / Math.Abs(snapshot.Sma20.Value) * 100m;
        return distancePct <= nearPct;
    }

    public static bool IsSma10CrossedAboveSma20(IndicatorSnapshot snapshot, IndicatorSnapshot? previousSnapshot)
    {
        return previousSnapshot is not null &&
            previousSnapshot.Sma10 is { } previousSma10 &&
            previousSnapshot.Sma20 is { } previousSma20 &&
            snapshot.Sma10 is { } currentSma10 &&
            snapshot.Sma20 is { } currentSma20 &&
            previousSma10 <= previousSma20 &&
            currentSma10 > currentSma20;
    }

    public static bool IsEma10CrossedBelowEma20(IndicatorSnapshot snapshot, IndicatorSnapshot? previousSnapshot)
    {
        return previousSnapshot is not null &&
            previousSnapshot.Ema10 is { } previousEma10 &&
            previousSnapshot.Ema20 is { } previousEma20 &&
            snapshot.Ema10 is { } currentEma10 &&
            snapshot.Ema20 is { } currentEma20 &&
            previousEma10 >= previousEma20 &&
            currentEma10 < currentEma20;
    }

    // A runner can dip below session VWAP and still continue. This treats VWAP loss as actionable
    // only after consecutive closes below VWAP by a configurable ATR buffer before the trade has proven itself.
    public bool ShouldExitLongOnConfirmedVwapFailure(
        StrategyDefinition strategy,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int index,
        int entryIndex,
        decimal entryPrice,
        decimal stopDistance,
        decimal highestHighSinceEntry,
        int barsHeld)
    {
        if (!strategy.ExitRules.EnableConfirmedVwapExit ||
            barsHeld < strategy.ExitRules.MinHoldBarsBeforeTechnicalExit ||
            stopDistance <= 0)
        {
            return false;
        }

        if (strategy.ExitRules.DisableConfirmedVwapExitAfterR is { } disableAfterR &&
            ((highestHighSinceEntry - entryPrice) / stopDistance) >= disableAfterR)
        {
            return false;
        }

        var confirmationBars = Math.Max(strategy.ExitRules.ConfirmedVwapExitBars, 1);
        if (index - confirmationBars + 1 < entryIndex)
        {
            return false;
        }

        for (var i = index - confirmationBars + 1; i <= index; i++)
        {
            var snapshot = snapshots[i];
            if (snapshot.Vwap is null || snapshot.Atr is null)
            {
                return false;
            }

            var failureLevel = snapshot.Vwap.Value - (snapshot.Atr.Value * strategy.ExitRules.ConfirmedVwapExitAtrBuffer);
            if (snapshot.CurrentPrice >= failureLevel)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Evaluates whether a short position must cover on confirmed VWAP reclaim after consecutive closes above
    /// session VWAP plus the configured ATR buffer, honoring <see cref="ExitRules.MinHoldBarsBeforeTechnicalExit"/>
    /// and <see cref="ExitRules.DisableConfirmedVwapExitAfterR"/>.
    /// </summary>
    public bool ShouldExitShortOnConfirmedVwapReclaim(
        StrategyDefinition strategy,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int index,
        int entryIndex,
        decimal entryPrice,
        decimal stopDistance,
        decimal lowestLowSinceEntry,
        int barsHeld)
    {
        if (!strategy.ExitRules.EnableConfirmedVwapExit ||
            barsHeld < strategy.ExitRules.MinHoldBarsBeforeTechnicalExit ||
            stopDistance <= 0)
        {
            return false;
        }

        if (strategy.ExitRules.DisableConfirmedVwapExitAfterR is { } disableAfterR &&
            ((entryPrice - lowestLowSinceEntry) / stopDistance) >= disableAfterR)
        {
            return false;
        }

        var confirmationBars = Math.Max(strategy.ExitRules.ConfirmedVwapExitBars, 1);
        if (index - confirmationBars + 1 < entryIndex)
        {
            return false;
        }

        for (var i = index - confirmationBars + 1; i <= index; i++)
        {
            var snapshot = snapshots[i];
            if (snapshot.Vwap is null || snapshot.Atr is null)
            {
                return false;
            }

            var reclaimLevel = snapshot.Vwap.Value + (snapshot.Atr.Value * strategy.ExitRules.ConfirmedVwapExitAtrBuffer);
            if (snapshot.CurrentPrice <= reclaimLevel)
            {
                return false;
            }
        }

        return true;
    }

    public static (decimal Slope, decimal R2)? ComputeLogTrend(
        IReadOnlyList<OhlcvBar> bars,
        int index,
        int lookback,
        Func<OhlcvBar, decimal> valueSelector,
        bool addOne)
    {
        if (lookback < 2 || index < lookback - 1)
        {
            return null;
        }

        var startIndex = index - lookback + 1;
        var n = lookback;
        var sumX = 0d;
        var sumY = 0d;
        var sumX2 = 0d;
        var sumXY = 0d;
        var yValues = new double[n];

        for (var offset = 0; offset < n; offset++)
        {
            var rawValue = (double)valueSelector(bars[startIndex + offset]);
            if (addOne)
            {
                rawValue += 1d;
            }

            if (rawValue <= 0d)
            {
                return null;
            }

            var x = (double)offset;
            var y = Math.Log(rawValue);
            yValues[offset] = y;
            sumX += x;
            sumY += y;
            sumX2 += x * x;
            sumXY += x * y;
        }

        var denominator = n * sumX2 - sumX * sumX;
        if (Math.Abs(denominator) < Double.Epsilon)
        {
            return null;
        }

        var slope = (n * sumXY - sumX * sumY) / denominator;
        var intercept = (sumY - slope * sumX) / n;
        var meanY = sumY / n;
        var sse = 0d;
        var sst = 0d;

        for (var offset = 0; offset < n; offset++)
        {
            var predicted = intercept + slope * offset;
            var residual = yValues[offset] - predicted;
            sse += residual * residual;

            var variance = yValues[offset] - meanY;
            sst += variance * variance;
        }

        var r2 = sst <= Double.Epsilon
            ? 1d
            : Math.Clamp(1d - sse / sst, 0d, 1d);

        return ((decimal)slope, (decimal)r2);
    }
}
