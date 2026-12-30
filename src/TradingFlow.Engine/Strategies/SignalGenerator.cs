using System;
using System.Collections.Generic;
using System.Linq;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Catalysts;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Sessions;

namespace TradingFlow.Engine.Strategies;

public sealed partial class SignalGenerator
{

    // Computes all technical, liquidity, sub-session opening-range, and Tier-1 catalyst features for bar D from
    // completed history through index (never reading bars or news after asOfUtc / session close).
    public TradeSignal? CreateTradeSignal(
        StrategyDefinition strategy,
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int index,
        IReadOnlyList<OhlcvBar>? referenceBars = null,
        DateTimeOffset? asOfUtc = null,
        IReadOnlyList<DateOnly>? expectedReferenceSessions = null,
        TechnicalFactorEvidence? validatedFactor = null,
        IReadOnlyList<OhlcvBar>? fiveMinuteBars = null,
        IReadOnlyList<CatalystEvent>? availableCatalysts = null,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? sessionSchedules = null,
        bool ignoreObservedReceiptForHistoricalResearch = false,
        bool fiveMinuteBarsSortedAscending = false)
    {
        var snapshot = snapshots[index];
        var previous = snapshots[index - 1];
        var bar = bars[index];
        if (snapshot.Atr is null || !HasRequiredEntryIndicators(strategy, snapshot))
        {
            return null;
        }

        var currentRsi = snapshot.Rsi ?? 50m;
        var currentHistogram = snapshot.MacdHistogram ?? 0m;
        var previousHistogram = previous.MacdHistogram ?? currentHistogram;
        var isAboveVwap = snapshot.Vwap is not null && snapshot.CurrentPrice > snapshot.Vwap.Value;
        var isVwapPullback = previous.Vwap is not null &&
            snapshot.Vwap is not null &&
            previous.CurrentPrice >= previous.Vwap.Value &&
            bar.Low <= snapshot.Vwap.Value &&
            snapshot.CurrentPrice >= snapshot.Vwap.Value;
        var isVwapReclaim = previous.Vwap is not null &&
            snapshot.Vwap is not null &&
            previous.CurrentPrice < previous.Vwap.Value &&
            snapshot.CurrentPrice >= snapshot.Vwap.Value;
        var isVwapRejection = previous.Vwap is not null &&
            snapshot.Vwap is not null &&
            previous.CurrentPrice <= previous.Vwap.Value &&
            bar.High >= snapshot.Vwap.Value &&
            snapshot.CurrentPrice <= snapshot.Vwap.Value;
        var isEma20Pullback = snapshot.Ema20 is not null &&
            previous.Ema20 is not null &&
            previous.CurrentPrice >= previous.Ema20.Value &&
            bar.Low <= snapshot.Ema20.Value &&
            snapshot.CurrentPrice >= snapshot.Ema20.Value;
        var isPriceAboveEma10 = snapshot.Ema10 is not null && snapshot.CurrentPrice > snapshot.Ema10.Value;
        var isPriceAboveEma20 = snapshot.Ema20 is not null && snapshot.CurrentPrice > snapshot.Ema20.Value;
        var isPriceAboveEma50 = snapshot.Ema50 is not null && snapshot.CurrentPrice > snapshot.Ema50.Value;
        var isEma20AboveEma50 = snapshot.Ema20 is not null &&
            snapshot.Ema50 is not null &&
            snapshot.Ema20.Value > snapshot.Ema50.Value;
        var isPriceAboveSma10 = snapshot.Sma10 is not null && snapshot.CurrentPrice > snapshot.Sma10.Value;
        var isPriceAboveSma20 = snapshot.Sma20 is not null && snapshot.CurrentPrice > snapshot.Sma20.Value;
        var isPriceAboveSma50 = snapshot.Sma50 is not null && snapshot.CurrentPrice > snapshot.Sma50.Value;
        var isSma10AboveSma20 = snapshot.Sma10 is not null &&
            snapshot.Sma20 is not null &&
            snapshot.Sma10.Value > snapshot.Sma20.Value;
        var isSma20AboveSma50 = snapshot.Sma20 is not null &&
            snapshot.Sma50 is not null &&
            snapshot.Sma20.Value > snapshot.Sma50.Value;
        var isEma10AboveEma20 = snapshot.Ema10 is not null &&
            snapshot.Ema20 is not null &&
            snapshot.Ema10.Value > snapshot.Ema20.Value;
        var isPriceAboveSma150 = snapshot.Sma150 is not null && snapshot.CurrentPrice > snapshot.Sma150.Value;
        var isPriceAboveSma200 = snapshot.Sma200 is not null && snapshot.CurrentPrice > snapshot.Sma200.Value;
        var isSma50AboveSma150 = snapshot.Sma50 is not null &&
            snapshot.Sma150 is not null &&
            snapshot.Sma50.Value > snapshot.Sma150.Value;
        var isSma150AboveSma200 = snapshot.Sma150 is not null &&
            snapshot.Sma200 is not null &&
            snapshot.Sma150.Value > snapshot.Sma200.Value;
        var slopeLookback = strategy.EntryRules.Sma200RisingLookbackBars;
        var isSma200Rising = slopeLookback > 0 && index >= slopeLookback && snapshot.Sma200 is { } currentSma200 &&
            snapshots[index - slopeLookback].Sma200 is { } priorSma200 && currentSma200 > priorSma200;
        var sma50SlopeLookback = strategy.EntryRules.Sma50RisingLookbackBars;
        var isSma50Rising = sma50SlopeLookback > 0 && index >= sma50SlopeLookback && snapshot.Sma50 is { } currentSma50 &&
            snapshots[index - sma50SlopeLookback].Sma50 is { } priorSma50 && currentSma50 > priorSma50;
        var isPriceBelowSma50 = strategy.EntryRules.RequirePriceBelowSma50ForShort &&
            snapshot.Sma50 is { } shortSma50 &&
            snapshot.CurrentPrice < shortSma50;
        var sma50FallingLookback = strategy.EntryRules.Sma50FallingLookbackBars;
        var isSma50Falling = sma50FallingLookback > 0 && index >= sma50FallingLookback && snapshot.Sma50 is { } currentShortSma50 &&
            snapshots[index - sma50FallingLookback].Sma50 is { } priorShortSma50 && currentShortSma50 < priorShortSma50;
        // SEC Rule 201: a >= 10% intraday drop from prior regular close on bar D triggers Rule 201 through session D+1.
        var isSecRule201Triggered = strategy.Execution.EnforceSecRule201 &&
            index >= 1 &&
            bars[index - 1].Close > 0m &&
            bar.Low <= bars[index - 1].Close * 0.90m;
        var needsAdrOrAdv = strategy.EntryRules.MinAverageRangePct is not null || strategy.EntryRules.MinAverageDollarVolume is not null;
        var (averageRangePct, averageDollarVolume) = needsAdrOrAdv
            ? ComputeAverageRangeAndDollarVolume(bars, index, 20, strategy.EntryRules.AverageRangeMethod)
            : (null, null);
        decimal? breakoutVolume50 = ComputeBreakoutVolumeVs50DayAverage(bars, index);
        var isPriceAboveEma5 = snapshot.Ema5 is not null && snapshot.CurrentPrice > snapshot.Ema5.Value;
        var anchoredVwap = ComputePrimaryAnchoredVwap(strategy, bars, index);
        var isAboveAnchoredVwap = anchoredVwap is not null && snapshot.CurrentPrice > anchoredVwap.Value;
        var isBelowAnchoredVwap = anchoredVwap is not null && snapshot.CurrentPrice < anchoredVwap.Value;
        var anchoredVwapExtensionAtr = anchoredVwap is null || snapshot.Atr.Value <= 0m
            ? (decimal?)null
            : Math.Abs(snapshot.CurrentPrice - anchoredVwap.Value) / snapshot.Atr.Value;
        var shortAnchoredVwap = ComputeAnchoredVwap(strategy.EntryRules.ShortAnchoredVwapMode, strategy.EntryRules.ShortAnchoredVwapLookbackBars, bars, index);
        var isBelowShortAnchoredVwap = shortAnchoredVwap is not null && snapshot.CurrentPrice < shortAnchoredVwap.Value;
        var shortAnchoredVwapExtensionAtr = shortAnchoredVwap is null || snapshot.Atr.Value <= 0m
            ? (decimal?)null
            : Math.Abs(snapshot.CurrentPrice - shortAnchoredVwap.Value) / snapshot.Atr.Value;
        decimal? vwapExtensionAtr = snapshot.Vwap is null || snapshot.Atr.Value <= 0
            ? null
            : Math.Max(0, snapshot.CurrentPrice - snapshot.Vwap.Value) / snapshot.Atr.Value;
        var priceLogTrend = ComputeLogTrendFast(
            bars,
            index,
            strategy.EntryRules.LogPriceLookbackBars,
            useVolumePlusOne: false);
        var volumeLogTrend = ComputeLogTrendFast(
            bars,
            index,
            strategy.EntryRules.LogVolumeLookbackBars,
            useVolumePlusOne: true);
        var previousRegularClose = GetPreviousRegularCloseFast(strategy, bars, snapshots, index);
        decimal? gapUpPct = previousRegularClose is null ? null : ((bar.Open / previousRegularClose.Value) - 1m) * 100m;
        decimal? gapUpAtr = strategy.EntryRules.MinGapUpAtr is not null
            ? ComputeGapUpAtr(bars, snapshots, index)
            : null;
        decimal? gapDownAtr = strategy.EntryRules.MinGapDownAtr is not null
            ? ComputeGapDownAtr(bars, snapshots, index)
            : null;
        var barEndUtc = bar.Timestamp.Add(TimeframeParser.Parse(strategy.Timeframe)).ToUniversalTime();
        var signalEndTimeUtc = asOfUtc is { } cutoff && cutoff.ToUniversalTime() < barEndUtc
            ? cutoff.ToUniversalTime()
            : barEndUtc;
        // For daily bars, cap catalyst and sub-session availability at day D's regular exchange close (e.g., 16:00 NY
        // or 13:00 NY on early closes) so post-close news on day D cannot leak into day D, and anchor the lookback
        // window for opening-range news strategies to openingRangeEndUtc - MaxNewsAgeHours (e.g., 10:00 NY - 18h = 16:00 NY_{D-1}).
        DailySessionBounds? dailySessionBounds = TimeframeParser.IsDailyOrHigher(strategy.Timeframe) &&
            (strategy.EntryRules.OpeningRangeMinutes > 0 || strategy.EntryRules.AllowedCatalystCategories is not null)
            ? DailyOpeningRangeSummary.ResolveSessionBounds(
                bar.Timestamp,
                strategy.Session.ExchangeTimezone,
                strategy.EntryRules.OpeningRangeMinutes,
                sessionSchedules)
            : null;
        var dailyDecisionCutoffUtc = dailySessionBounds is { IsTradingDay: true } bounds && bounds.SessionCloseUtc < signalEndTimeUtc
            ? bounds.SessionCloseUtc
            : signalEndTimeUtc;
        DailyOpeningRangeEvidence? openingRangeEvidence = strategy.EntryRules.OpeningRangeMinutes > 0
            ? DailyOpeningRangeSummary.Compute(
                bar,
                fiveMinuteBars,
                strategy.EntryRules.OpeningRangeMinutes,
                strategy.Session.ExchangeTimezone,
                dailyDecisionCutoffUtc,
                sessionSchedules,
                fiveMinuteBarsSortedAscending)
            : null;
        TierOneCatalystEvaluation? tierOneCatalyst = null;
        if (strategy.EntryRules.AllowedCatalystCategories is { } allowedCatalystCategories)
        {
            var allowed = TierOneCatalystEvaluator.ParseAllowedCategories(allowedCatalystCategories);
            var windowCatalysts = availableCatalysts
                ?? (snapshot.Catalyst is not null ? [snapshot.Catalyst] : Array.Empty<CatalystEvent>());
            if (!TryResolveCatalystWindowStartUtc(
                strategy.EntryRules,
                dailySessionBounds,
                dailyDecisionCutoffUtc,
                strategy.Session.ExchangeTimezone,
                sessionSchedules,
                out var catalystWindowStartUtc))
            {
                tierOneCatalyst = new TierOneCatalystEvaluation(
                    false,
                    null,
                    null,
                    null,
                    "previous_session_schedule_unavailable");
            }
            else
            {
                var requireNegativeBias = UsesShortSetup(strategy, "news_orb_breakdown") ||
                    strategy.Direction.Equals("short", StringComparison.OrdinalIgnoreCase);
                tierOneCatalyst = TierOneCatalystEvaluator.Evaluate(
                    snapshot.Ticker,
                    windowCatalysts,
                    dailyDecisionCutoffUtc,
                    strategy.EntryRules.MaxNewsAgeHours,
                    strategy.EntryRules.CatalystReceiptDelayMinutes ?? 0,
                    allowed,
                    vetoSentimentAtOrBelow: strategy.EntryRules.VetoNewsSentimentBelow,
                    vetoSentimentAtOrAbove: strategy.EntryRules.VetoShortNewsSentimentAtOrAbove,
                    windowStartUtc: catalystWindowStartUtc,
                    ignoreObservedReceiptForHistoricalResearch: ignoreObservedReceiptForHistoricalResearch,
                    requireNegativeBias: requireNegativeBias,
                    vetoContradictoryGuidance: strategy.EntryRules.VetoContradictoryGuidance);
            }
        }

        var effectiveCatalyst = tierOneCatalyst is not null ? tierOneCatalyst.SelectedCatalyst : snapshot.Catalyst;
        var catalystContext = GetCatalystContext(effectiveCatalyst, bars, snapshots, index);
        var effectiveCatalystAgeHours = tierOneCatalyst is not null ? tierOneCatalyst.SelectedAgeHours : catalystContext.AgeHours;
        var reversionContext = UsesLongSetup(strategy, "mean_reversion_reclaim")
            ? GetMeanReversionReclaimContext(strategy, bars, snapshots, index)
            : (IsReclaim: false, StretchLow: (decimal?)null);
        var ema21PullbackContext = UsesLongSetup(strategy, "ema21_pullback_reclaim")
            ? GetEma21PullbackReclaimContext(strategy, bars, snapshots, index)
            : (IsReclaim: false, RejectionDetail: (string?)null, PullbackLow: (decimal?)null);
        var vcpContractionContext = UsesLongSetup(strategy, VcpContractionRules.SetupType)
            ? GetVcpContractionBreakoutContext(strategy, bars, index)
            : (IsBreakout: false, RejectionDetail: (string?)null, ContractionLow: (decimal?)null, PivotPrice: (decimal?)null, PivotExtensionPct: (decimal?)null);
        var oneilBaseContext = UsesLongSetup(strategy, OneilBaseBreakoutRules.SetupType)
            ? OneilBaseDetector.Evaluate(strategy, bars, snapshots, index)
            : default;
        var connorsRsi2Context = UsesLongSetup(strategy, "rsi2_oversold")
            ? new ConnorsRsi2SignalAnalyzer().AnalyzeCompletedDailyBar(
                bar,
                snapshot,
                new ConnorsRsi2SignalOptions(
                    strategy.EntryRules.MaxReversionRsi2 ?? 5m,
                    strategy.EntryRules.RequirePriceAboveSma200))
            : null;
        var bollingerContext = GetBollingerContext(snapshot);
        var price52WeekContext = Compute52WeekPriceContextFast(bars, index);
        // Compute volume-SMA trend and prior-entry gain unconditionally so TradeSignal audit fields and rule evidence
        // remain populated even when the corresponding entry gates are disabled.
        var volumeSmaTrend = GetVolumeSmaTrend(strategy, bars, index);
        var adxTrend = strategy.EntryRules.RequireAdxRising
            ? GetNullableIndicatorTrend(snapshots, index, strategy.EntryRules.AdxRisingLookbackBars, item => item.Adx)
            : (IsRising: false, Previous: (decimal?)null, Change: (decimal?)null);
        var obvTrend = (strategy.EntryRules.RequireObvRising || strategy.EntryRules.MinObvChange is not null)
            ? GetNullableIndicatorTrend(snapshots, index, strategy.EntryRules.ObvRisingLookbackBars, item => item.Obv)
            : (IsRising: false, Previous: (decimal?)null, Change: (decimal?)null);
        var priorEntryGainPct = ComputePriorEntryGainPct(bars, index, strategy.EntryRules.PriorEntryGainLookbackBars);
        return new TradeSignal(
            Ticker: snapshot.Ticker,
            Timestamp: snapshot.Timestamp,
            Timeframe: snapshot.Timeframe,
            CurrentPrice: snapshot.CurrentPrice,
            CurrentVolume: snapshot.CurrentVolume,
            CurrentRsi: currentRsi,
            CurrentAtr: snapshot.Atr.Value,
            IsAboveVwap: isAboveVwap,
            IsVwapPullback: isVwapPullback,
            IsVwapReclaim: isVwapReclaim,
            IsVwapRejection: isVwapRejection,
            IsEma20Pullback: isEma20Pullback,
            IsRecentHighBreakout: ComputeRecentHighBreakoutFast(strategy, bars, index),
            IsRecentLowBreakdown: IsRecentLowBreakdown(strategy, bars, index),
            IsVolatilityContraction: ComputeVolatilityContractionFast(strategy, bars, snapshots, index),
            IsPriceAboveEma20: isPriceAboveEma20,
            IsPriceAboveEma50: isPriceAboveEma50,
            IsEma20AboveEma50: isEma20AboveEma50,
            VwapExtensionAtr: vwapExtensionAtr,
            IsAboveBollingerMiddle: snapshot.BollingerMiddle is not null && snapshot.CurrentPrice > snapshot.BollingerMiddle.Value,
            IsMacdHistogramPositive: currentHistogram > 0,
            IsMacdNotBearish: currentHistogram >= 0 || currentHistogram >= previousHistogram,
            PriceLogSlope: priceLogTrend?.Slope,
            PriceLogR2: priceLogTrend?.R2,
            VolumeLogSlope: volumeLogTrend?.Slope,
            VolumeLogR2: volumeLogTrend?.R2,
            CloseLocationValue: ComputeCloseLocationValue(bar),
            Catalyst: effectiveCatalyst,
            CatalystAgeHours: effectiveCatalystAgeHours,
            CatalystPriceMovePct: catalystContext.PriceMovePct,
            SignalBarMidpoint: (bar.High + bar.Low) / 2m,
            BollingerPosition: bollingerContext.Position,
            BollingerWidthPct: bollingerContext.WidthPct,
            IsPriceAboveSma10: isPriceAboveSma10,
            IsPriceAboveSma20: isPriceAboveSma20,
            IsPriceAboveSma50: isPriceAboveSma50,
            IsSma10AboveSma20: isSma10AboveSma20,
            IsSma20AboveSma50: isSma20AboveSma50,
            AnchoredVwap: anchoredVwap,
            AnchoredVwapExtensionAtr: anchoredVwapExtensionAtr,
            IsAboveAnchoredVwap: isAboveAnchoredVwap,
            IsBelowAnchoredVwap: isBelowAnchoredVwap,
            ShortAnchoredVwap: shortAnchoredVwap,
            ShortAnchoredVwapExtensionAtr: shortAnchoredVwapExtensionAtr,
            IsBelowShortAnchoredVwap: isBelowShortAnchoredVwap,
            IsPriceAboveEma10: isPriceAboveEma10,
            IsEma10AboveEma20: isEma10AboveEma20,
            GapUpPct: gapUpPct,
            PriceVs52WeekLowPct: price52WeekContext.PriceVsLowPct,
            PriceVs52WeekHighPct: price52WeekContext.PriceVsHighPct,
            IsPriceAboveSma150: isPriceAboveSma150,
            IsPriceAboveSma200: isPriceAboveSma200,
            IsSma50AboveSma150: isSma50AboveSma150,
            IsSma150AboveSma200: isSma150AboveSma200,
            IsPriceAboveEma5: isPriceAboveEma5,
            SlotRelativeVolume: snapshot.SlotRelativeVolume,
            IsVolumeSmaRising: volumeSmaTrend.IsRising,
            VolumeSma: volumeSmaTrend.CurrentSma,
            PreviousVolumeSma: volumeSmaTrend.PreviousSma,
            VolumeSmaRisePct: volumeSmaTrend.RisePct,
            CatalystAgeBars: catalystContext.AgeBars,
            CurrentAdx: snapshot.Adx,
            PreviousAdx: adxTrend.Previous,
            IsAdxRising: adxTrend.IsRising,
            CurrentObv: snapshot.Obv,
            PreviousObv: obvTrend.Previous,
            IsObvRising: obvTrend.IsRising,
            ObvChange: obvTrend.Change,
            MacdHistogram: snapshot.MacdHistogram,
            PriorEntryGainPct: priorEntryGainPct,
            IsMeanReversionReclaim: reversionContext.IsReclaim,
            ReversionStretchLow: reversionContext.StretchLow,
            IsConnorsRsi2Oversold: connorsRsi2Context?.IsSignal ?? false,
            CurrentRsi2: snapshot.Rsi2,
            IsSma200Rising: isSma200Rising,
            BreakoutVolumeVs50DayAverage: breakoutVolume50,
            CloseBelowSmaPct: CloseBelowSmaPct(strategy, snapshot),
            IsConnorsRsi2Overbought: IsConnorsRsi2Overbought(strategy, snapshot),
            CloseAboveSmaPct: CloseAboveSmaPct(strategy, snapshot),
            TechnicalFactor: strategy.EntryRules.TechnicalFactor is { } factor
                ? validatedFactor ?? TechnicalFactorCalculator.Analyze(factor, bars, snapshots, index, referenceBars,
                    asOfUtc ?? bar.Timestamp.AddDays(1), expectedReferenceSessions) : null,
            PriorBollingerWidthPercentile: PriorBollingerWidthPercentile(snapshots, index, strategy.EntryRules.BollingerSqueezeLookbackBars),
            AverageRangePct: strategy.EntryRules.MinAverageRangePct is not null ? averageRangePct : null,
            AverageDollarVolume: strategy.EntryRules.MinAverageDollarVolume is not null ? averageDollarVolume : null,
            IsSma50Rising: isSma50Rising,
            IsEma21PullbackReclaim: ema21PullbackContext.IsReclaim,
            Ema21PullbackRejectionDetail: ema21PullbackContext.RejectionDetail,
            SetupStructuralStopPrice: ema21PullbackContext.PullbackLow ?? vcpContractionContext.ContractionLow ?? oneilBaseContext.StructuralStopLow,
            CurrentMtr14: strategy.ExitRules.UsesMtr14 ? snapshot.Mtr14 : null,
            GapUpAtr: gapUpAtr,
            OpeningRangeHigh: openingRangeEvidence?.OpeningRangeHigh,
            OpeningRangeLow: openingRangeEvidence?.OpeningRangeLow,
            OpeningVolume: openingRangeEvidence?.OpeningVolume,
            OpeningRelativeVolume: openingRangeEvidence?.OpeningRelativeVolume,
            SessionVwap: openingRangeEvidence?.SessionVwap,
            OpeningStayedAtOrBelowVwap: openingRangeEvidence?.OpeningStayedAtOrBelowVwap,
            OpeningRangeRejectionDetail: openingRangeEvidence?.UnavailableReason,
            MatchedCatalystCategory: tierOneCatalyst?.MatchedCategory,
            CatalystCategoryRejectionDetail: tierOneCatalyst?.RejectionReason,
            IsSecRule201Triggered: isSecRule201Triggered,
            GapDownAtr: gapDownAtr,
            IsPriceBelowSma50: isPriceBelowSma50,
            IsSma50Falling: isSma50Falling,
            RelativeVolume: StrategyDecisionBrain.ResolveEntryRelativeVolume(strategy, snapshot),
            IsVcpContractionBreakout: vcpContractionContext.IsBreakout,
            VcpContractionRejectionDetail: vcpContractionContext.RejectionDetail,
            IsOneilBaseBreakout: oneilBaseContext.IsBreakout,
            OneilBasePattern: oneilBaseContext.Pattern,
            OneilBaseRejectionDetail: oneilBaseContext.RejectionDetail,
            SetupPivotPrice: vcpContractionContext.PivotPrice ?? oneilBaseContext.PivotPrice,
            SetupPivotExtensionPct: vcpContractionContext.PivotExtensionPct ?? oneilBaseContext.PivotExtensionPct,
            DailyShape: strategy.EntryRules.DailyShape is { } shape ? MeasureDailyShape(shape, bars, snapshot, index) : null);
    }

    /// <summary>
    /// Computes the ATR-normalized opening gap <c>(Open_D - Close_{D-1}) / ATR(14)_{D-1}</c> using strictly the prior
    /// completed bar's close and ATR(14). Fails closed (returns null) when <paramref name="index"/> &lt; 1 or prior ATR &lt;= 0.
    /// </summary>
    public static decimal? ComputeGapUpAtr(
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int index)
    {
        if (index < 1 || index >= bars.Count || index >= snapshots.Count)
        {
            return null;
        }

        if (snapshots[index - 1].Atr is not { } priorAtr || priorAtr <= 0m)
        {
            return null;
        }

        return (bars[index].Open - bars[index - 1].Close) / priorAtr;
    }

    /// <summary>
    /// Computes the ATR-normalized opening gap down <c>(Close_{D-1} - Open_D) / ATR(14)_{D-1}</c> using strictly the prior
    /// completed bar's close and ATR(14). Fails closed (returns null) when <paramref name="index"/> &lt; 1 or prior ATR &lt;= 0.
    /// </summary>
    public static decimal? ComputeGapDownAtr(
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int index) =>
        ComputeGapUpAtr(bars, snapshots, index) is { } gapUp ? -gapUp : null;

    /// <summary>
    /// Computes the strategy-owned ADR% and average dollar volume (mean(Close * Volume)) over the
    /// <paramref name="lookbackSessions"/> completed bars ending at <paramref name="index"/>. ADR% is, by
    /// <paramref name="method"/>: latest_close (the default, matching <c>DailyScreen.Evaluate</c>), mean(High - Low) divided
    /// by Close[index]; or per_day, the mean of each bar's own High / Low - 1. Fails closed (returns nulls) when fewer than
    /// <paramref name="lookbackSessions"/> completed bars exist, and returns no ADR% when a price it divides by is not positive.
    /// </summary>
    public static (decimal? AverageRangePct, decimal? AverageDollarVolume) ComputeAverageRangeAndDollarVolume(
        IReadOnlyList<OhlcvBar> bars,
        int index,
        int lookbackSessions = 20,
        string? method = null)
    {
        if (method is not null && !AverageRangeMethods.IsKnown(method))
            throw new ArgumentException($"Unknown average range method '{method}'.", nameof(method));
        if (lookbackSessions <= 0 || index < lookbackSessions - 1 || index >= bars.Count)
        {
            return (null, null);
        }

        var perDay = method == AverageRangeMethods.PerDay;
        decimal rangeSum = 0m;
        decimal? perDaySum = 0m;
        decimal dollarVolumeSum = 0m;
        var start = index - lookbackSessions + 1;
        for (var i = start; i <= index; i++)
        {
            var item = bars[i];
            rangeSum += item.High - item.Low;
            if (perDay) perDaySum = item.Low > 0m ? perDaySum + (item.High / item.Low - 1m) : null;
            dollarVolumeSum += item.Close * item.Volume;
        }

        var latestClose = bars[index].Close;
        var averageRangePct = perDay
            ? perDaySum / lookbackSessions * 100m
            : latestClose <= 0m
                ? (decimal?)null
                : (rangeSum / lookbackSessions) / latestClose * 100m;
        var averageDollarVolume = dollarVolumeSum / lookbackSessions;
        return (averageRangePct, averageDollarVolume);
    }

    /// <summary>
    /// Rank (0-1) of the previous bar's Bollinger band width ((upper - lower) / middle, as <see cref="GetBollingerContext"/>)
    /// among the <paramref name="lookback"/> widths ending on that previous bar: the share of those widths at or below it.
    /// The signal bar is excluded because its own breakout widens the bands. Null when the rule is off, history is too
    /// short or any width in the window is unavailable (the setup then fails closed).
    /// </summary>
    public static decimal? PriorBollingerWidthPercentile(IReadOnlyList<IndicatorSnapshot> snapshots, int index, int lookback)
    {
        if (lookback <= 0 || index < lookback) return null;
        var widths = new decimal[lookback];
        for (var offset = 0; offset < lookback; offset++)
        {
            if (GetBollingerContext(snapshots[index - lookback + offset]).WidthPct is not { } width) return null;
            widths[offset] = width;
        }

        var previous = widths[^1];
        return widths.Count(width => width <= previous) / (decimal)lookback;
    }

    private static bool HasRequiredEntryIndicators(
        StrategyDefinition strategy,
        IndicatorSnapshot snapshot)
    {
        var rules = strategy.EntryRules;
        var usesShortEntries = rules.EnableShort &&
            (strategy.Direction.Equals("short", StringComparison.OrdinalIgnoreCase) ||
             strategy.Direction.Equals("long_short", StringComparison.OrdinalIgnoreCase) ||
             strategy.Direction.Equals("both", StringComparison.OrdinalIgnoreCase));
        var requiresRsi = rules.MinEntryRsi > 0m ||
            rules.MaxEntryRsi < 100m ||
            (usesShortEntries && (rules.MinShortEntryRsi is not null || rules.MaxShortEntryRsi is not null));
        var requiresVwap = rules.RequirePriceAboveVwap ||
            (usesShortEntries && rules.RequirePriceBelowVwapForShort) ||
            rules.TrendFilter.Equals("vwap", StringComparison.OrdinalIgnoreCase) ||
            strategy.ExitRules.InitialStopMode.Contains("vwap", StringComparison.OrdinalIgnoreCase);
        var requiresBollinger = rules.RequirePriceAboveBollingerMiddle ||
            rules.EnableLowerBollingerStretch;
        var requiresMacd = rules.RequireMacdHistogramPositive ||
            (usesShortEntries && rules.RequireMacdBearishForShort) ||
            !rules.MacdFilter.Equals("none", StringComparison.OrdinalIgnoreCase);

        return (!requiresRsi || snapshot.Rsi is not null) &&
            (!requiresVwap || snapshot.Vwap is not null) &&
            (!requiresBollinger || snapshot.BollingerMiddle is not null) &&
            (!requiresMacd || snapshot.MacdHistogram is not null);
    }

    private static (bool IsRising, decimal? Previous, decimal? Change) GetNullableIndicatorTrend(
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int index,
        int lookbackBars,
        Func<IndicatorSnapshot, decimal?> selector)
    {
        var lookback = Math.Max(1, lookbackBars);
        if (index - lookback < 0)
        {
            return (false, null, null);
        }

        for (var i = index - lookback; i <= index; i++)
        {
            if (selector(snapshots[i]) is null)
            {
                return (false, null, null);
            }
        }

        var previous = selector(snapshots[index - lookback]);
        var current = selector(snapshots[index]);
        var change = current - previous;
        return (change > 0m, previous, change);
    }

    private static (bool IsRising, decimal? CurrentSma, decimal? PreviousSma, decimal? RisePct) GetVolumeSmaTrend(
        StrategyDefinition strategy,
        IReadOnlyList<OhlcvBar> bars,
        int index)
    {
        var period = Math.Max(1, strategy.EntryRules.VolumeSmaPeriod);
        var lookbackBars = Math.Max(1, strategy.EntryRules.VolumeSmaRisingLookbackBars);
        if (index - lookbackBars - period + 1 < 0)
        {
            return (false, null, null, null);
        }

        decimal? previousSma = null;
        for (var offset = lookbackBars; offset >= 0; offset--)
        {
            var sma = AverageVolumeEndingAt(bars, index - offset, period);
            if (sma is null)
            {
                return (false, null, null, null);
            }

            if (previousSma is not null && sma.Value <= previousSma.Value)
            {
                return (false, AverageVolumeEndingAt(bars, index, period), AverageVolumeEndingAt(bars, index - lookbackBars, period), null);
            }

            previousSma = sma;
        }

        var current = AverageVolumeEndingAt(bars, index, period);
        var prior = AverageVolumeEndingAt(bars, index - lookbackBars, period);
        var risePct = current is not null && prior is > 0m
            ? ((current.Value / prior.Value) - 1m) * 100m
            : (decimal?)null;

        return (true, current, prior, risePct);
    }

    private static decimal? AverageVolumeEndingAt(IReadOnlyList<OhlcvBar> bars, int endIndex, int period)
    {
        if (endIndex < period - 1 || endIndex >= bars.Count)
        {
            return null;
        }

        decimal sum = 0m;
        for (var i = endIndex - period + 1; i <= endIndex; i++)
        {
            sum += bars[i].Volume;
        }

        return sum / period;
    }

    // Resolves the earliest catalyst publication UTC timestamp for Tier-1 news evaluation:
    // for opening-range daily setups, anchors to OpeningRangeEndUtc - MaxNewsAgeHours; for non-ORB daily setups,
    // anchors to dailyDecisionCutoffUtc - MaxNewsAgeHours. When UsePreviousSessionCloseNewsWindow is enabled,
    // requires trading-day bounds and an authoritative prior trading session close (returning false so callers fail
    // closed instead of silently falling back to MaxNewsAgeHours), extending the window start backward to that prior
    // session close whenever earlier (capturing Friday AMC earnings on Monday or post-holiday Tuesday without narrowing).
    private static bool TryResolveCatalystWindowStartUtc(
        EntryRules rules,
        DailySessionBounds? dailySessionBounds,
        DateTimeOffset dailyDecisionCutoffUtc,
        string exchangeTimezone,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? sessionSchedules,
        out DateTimeOffset? windowStartUtc)
    {
        windowStartUtc = dailySessionBounds is { IsTradingDay: true } orbBounds && rules.OpeningRangeMinutes > 0
            ? orbBounds.OpeningRangeEndUtc.AddHours(-(double)rules.MaxNewsAgeHours)
            : null;

        if (!rules.UsePreviousSessionCloseNewsWindow)
        {
            return true;
        }

        if (dailySessionBounds is not { IsTradingDay: true } bounds)
        {
            windowStartUtc = null;
            return false;
        }

        var previousSessionCloseUtc = DailyOpeningRangeSummary.TryResolvePreviousSessionCloseUtc(
            bounds.SessionDate,
            exchangeTimezone,
            sessionSchedules);
        if (previousSessionCloseUtc is not { } priorCloseUtc)
        {
            windowStartUtc = null;
            return false;
        }

        var baselineWindowStartUtc = windowStartUtc
            ?? dailyDecisionCutoffUtc.AddHours(-(double)rules.MaxNewsAgeHours);
        windowStartUtc = priorCloseUtc < baselineWindowStartUtc ? priorCloseUtc : baselineWindowStartUtc;
        return true;
    }

    private static bool UsesLongSetup(StrategyDefinition strategy, string setupType)
    {
        return strategy.EntryRules.SetupType.Equals(setupType, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns true when <paramref name="strategy"/> enables short entries with <paramref name="setupType"/>.</summary>
    private static bool UsesShortSetup(StrategyDefinition strategy, string setupType) =>
        strategy.EntryRules.EnableShort &&
        strategy.EntryRules.ShortSetupType.Equals(setupType, StringComparison.OrdinalIgnoreCase);

    // Connors short mirror on the completed bar: RSI(2) strictly above the threshold and, when required, the close below SMA200.
    // Only evaluated for a strategy whose short setup is rsi2_overbought; missing indicators never qualify.
    private static bool IsConnorsRsi2Overbought(StrategyDefinition strategy, IndicatorSnapshot snapshot)
    {
        var rules = strategy.EntryRules;
        if (!rules.EnableShort || !rules.ShortSetupType.Equals("rsi2_overbought", StringComparison.OrdinalIgnoreCase) ||
            rules.MinShortReversionRsi2 is not { } threshold || snapshot.Rsi2 is not { } rsi2) return false;
        if (rules.RequirePriceBelowSma200ForShort && (snapshot.Sma200 is not { } sma200 || snapshot.CurrentPrice >= sma200)) return false;
        return rsi2 > threshold;
    }

    // Percent the completed close sits above the configured SMA (negative when below); null when the gate is off or the SMA is not warm.
    private static decimal? CloseAboveSmaPct(StrategyDefinition strategy, IndicatorSnapshot snapshot)
    {
        var sma = strategy.EntryRules.CloseAboveSmaPeriod switch
        {
            5 => snapshot.Sma5, 10 => snapshot.Sma10, 20 => snapshot.Sma20,
            50 => snapshot.Sma50, 150 => snapshot.Sma150, 200 => snapshot.Sma200,
            _ => null
        };
        return sma is > 0m ? (snapshot.CurrentPrice - sma.Value) / sma.Value * 100m : null;
    }

    // Percent the completed close sits below the configured SMA (negative when above); null when the gate is off or the SMA is not warm.
    private static decimal? CloseBelowSmaPct(StrategyDefinition strategy, IndicatorSnapshot snapshot)
    {
        var sma = strategy.EntryRules.CloseBelowSmaPeriod switch
        {
            5 => snapshot.Sma5, 10 => snapshot.Sma10, 20 => snapshot.Sma20,
            50 => snapshot.Sma50, 150 => snapshot.Sma150, 200 => snapshot.Sma200,
            _ => null
        };
        return sma is > 0m ? (sma.Value - snapshot.CurrentPrice) / sma.Value * 100m : null;
    }

    // Computes current-bar volume divided by the prior 50 completed bars' mean volume without LINQ allocations.
    private static decimal? ComputeBreakoutVolumeVs50DayAverage(IReadOnlyList<OhlcvBar> bars, int index)
    {
        if (index < 50) return null;
        decimal sum = 0m;
        for (var i = index - 50; i < index; i++)
        {
            sum += bars[i].Volume;
        }
        var average = sum / 50m;
        return average > 0m ? bars[index].Volume / average : null;
    }

    // Computes 252-session high/low percentage distance in a single allocation-free scan; returns nulls when history < 252 bars.
    private static (decimal? PriceVsLowPct, decimal? PriceVsHighPct) Compute52WeekPriceContextFast(
        IReadOnlyList<OhlcvBar> bars,
        int index)
    {
        const int tradingSessions = 252;
        if (index < tradingSessions - 1)
        {
            return (null, null);
        }

        var start = index - tradingSessions + 1;
        var high = bars[start].High;
        var low = bars[start].Low;
        for (var i = start + 1; i <= index; i++)
        {
            var bar = bars[i];
            if (bar.High > high) high = bar.High;
            if (bar.Low < low) low = bar.Low;
        }

        var price = bars[index].Close;
        return (
            low <= 0m ? null : ((price / low) - 1m) * 100m,
            high <= 0m ? null : ((price / high) - 1m) * 100m);
    }

    // Computes OLS log-linear slope and R2 over the trailing lookback window using stackalloc for small windows to avoid heap allocations.
    private static (decimal Slope, decimal R2)? ComputeLogTrendFast(
        IReadOnlyList<OhlcvBar> bars,
        int index,
        int lookback,
        bool useVolumePlusOne)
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
        Span<double> yValues = n <= 64 ? stackalloc double[n] : new double[n];

        for (var offset = 0; offset < n; offset++)
        {
            var bar = bars[startIndex + offset];
            var rawValue = useVolumePlusOne ? (double)bar.Volume + 1d : (double)bar.Close;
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

    // Finds the latest completed regular-session close on a prior exchange date by scanning backwards with a single timezone lookup.
    private static decimal? GetPreviousRegularCloseFast(
        StrategyDefinition strategy,
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int index)
    {
        var zone = ResolveTimezone(strategy.Session.ExchangeTimezone);
        var currentDate = TimeZoneInfo.ConvertTime(snapshots[index].Timestamp, zone).Date;
        var regularOpen = new TimeSpan(9, 30, 0);
        var regularClose = new TimeSpan(16, 0, 0);
        for (var i = index - 1; i >= 0; i--)
        {
            var exchangeTime = TimeZoneInfo.ConvertTime(bars[i].Timestamp, zone).DateTime;
            if (exchangeTime.Date < currentDate &&
                exchangeTime.TimeOfDay >= regularOpen &&
                exchangeTime.TimeOfDay <= regularClose)
            {
                return bars[i].Close;
            }
        }

        return null;
    }

    // Allocation-free check whether bar[index] closes strictly above the highest high of the prior RecentHighLookbackBars.
    private static bool ComputeRecentHighBreakoutFast(
        StrategyDefinition strategy,
        IReadOnlyList<OhlcvBar> bars,
        int index)
    {
        var lookback = strategy.EntryRules.RecentHighLookbackBars;
        if (lookback <= 0 || index <= lookback)
        {
            return false;
        }

        var priorHigh = bars[index - lookback].High;
        for (var i = index - lookback + 1; i < index; i++)
        {
            if (bars[i].High > priorHigh) priorHigh = bars[i].High;
        }
        return bars[index].Close > priorHigh;
    }

    // Allocation-free volatility contraction check matching IsVolatilityContraction without LINQ allocations.
    private static bool ComputeVolatilityContractionFast(
        StrategyDefinition strategy,
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int index)
    {
        var lookback = strategy.EntryRules.VolatilityContractionLookbackBars;
        if (lookback <= 0 ||
            index <= lookback ||
            snapshots[index].Atr is null ||
            snapshots[index - lookback].Atr is null)
        {
            return false;
        }

        decimal rangeSum = 0m;
        for (var i = index - lookback; i < index; i++)
        {
            rangeSum += bars[i].High - bars[i].Low;
        }
        var priorWindowAverageRange = rangeSum / lookback;
        var currentRange = bars[index].High - bars[index].Low;
        return snapshots[index].Atr!.Value < snapshots[index - lookback].Atr!.Value &&
            currentRange <= priorWindowAverageRange;
    }

    private static (decimal? Position, decimal? WidthPct) GetBollingerContext(IndicatorSnapshot snapshot)
    {
        if (snapshot.BollingerLower is null ||
            snapshot.BollingerUpper is null ||
            snapshot.BollingerMiddle is null ||
            snapshot.BollingerUpper.Value <= snapshot.BollingerLower.Value)
        {
            return (null, null);
        }

        var width = snapshot.BollingerUpper.Value - snapshot.BollingerLower.Value;
        var position = (snapshot.CurrentPrice - snapshot.BollingerLower.Value) / width;
        var widthPct = snapshot.BollingerMiddle.Value == 0m
            ? (decimal?)null
            : (width / snapshot.BollingerMiddle.Value) * 100m;

        return (position, widthPct);
    }
}
