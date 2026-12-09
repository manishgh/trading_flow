using System;
using System.Collections.Generic;
using System.Linq;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Catalysts;
using TradingFlow.Engine.Market;

namespace TradingFlow.Engine.Strategies;

// Swing setup and trigger detectors for SignalGenerator.
public sealed partial class SignalGenerator
{
    private static (decimal? PriceVsLowPct, decimal? PriceVsHighPct) Get52WeekPriceContext(
        IReadOnlyList<OhlcvBar> bars,
        int index)
    {
        const int tradingSessions = 252;
        if (index < tradingSessions - 1)
        {
            return (null, null);
        }

        var window = bars
            .Skip(index - tradingSessions + 1)
            .Take(tradingSessions)
            .ToArray();
        var high = window.Max(bar => bar.High);
        var low = window.Min(bar => bar.Low);
        var price = bars[index].Close;

        return (
            low <= 0m ? null : ((price / low) - 1m) * 100m,
            high <= 0m ? null : ((price / high) - 1m) * 100m);
    }

    // Archetype C / Rubber-Band Reclaim: the L4 trigger is today's close back above the prior day's high,
    // and the L3 setup is an oversold "stretch" within the lookback ending at the prior bar. When
    // RequireCombinedBollingerAndRsi2Stretch is true, at least one bar in the lookback must satisfy BOTH
    // Close < BollingerLower AND Rsi2 < MaxReversionRsi2; otherwise any enabled stretch condition qualifies.
    // StretchLow is the lowest low across the stretch (and the reclaim bar) and feeds the swing-low stop.
    private static (bool IsReclaim, decimal? StretchLow) GetMeanReversionReclaimContext(
        StrategyDefinition strategy,
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int index)
    {
        var rules = strategy.EntryRules;
        if (index <= 0 || bars[index].Close <= bars[index - 1].High)
        {
            return (false, null);
        }

        var start = Math.Max(1, index - Math.Max(1, rules.ReversionStretchLookbackBars));
        var stretchFound = false;
        decimal? stretchLow = null;
        for (var j = start; j <= index - 1; j++)
        {
            bool isStretch;
            if (rules.RequireCombinedBollingerAndRsi2Stretch)
            {
                isStretch =
                    rules.EnableLowerBollingerStretch &&
                    snapshots[j].BollingerLower is { } combinedLower &&
                    bars[j].Close < combinedLower &&
                    rules.MaxReversionRsi2 is { } combinedMaxRsi2 &&
                    snapshots[j].Rsi2 is { } combinedRsi2 &&
                    combinedRsi2 < combinedMaxRsi2;
            }
            else
            {
                isStretch =
                    (rules.MinConsecutiveDownClosesForStretch > 0 &&
                        CountConsecutiveDownCloses(bars, j) >= rules.MinConsecutiveDownClosesForStretch) ||
                    (rules.MaxReversionRsi2 is { } maxRsi2 && snapshots[j].Rsi2 is { } rsi2 && rsi2 < maxRsi2) ||
                    (rules.EnableLowerBollingerStretch && snapshots[j].BollingerLower is { } lower && bars[j].Close < lower);
            }

            if (isStretch)
            {
                stretchFound = true;
                stretchLow = stretchLow is { } low ? Math.Min(low, bars[j].Low) : bars[j].Low;
            }
        }

        if (!stretchFound)
        {
            return (false, null);
        }

        stretchLow = stretchLow is { } finalLow ? Math.Min(finalLow, bars[index].Low) : bars[index].Low;
        return (true, stretchLow);
    }

    /// <summary>
    /// Evaluates the 21-EMA trend pullback reclaim setup on completed bar D (<paramref name="index"/>):
    /// bar D must close above EMA(21)_D and above High_{D-1}; within the prior <c>PullbackLookbackBars</c> completed bars
    /// at least one bar k must pull into within <c>MaxEma21PullbackAtr * ATR_k</c> of EMA(21)_k on dry-up relative volume
    /// (<c>RelativeVolume_k &lt; MaxPullbackRelativeVolume</c>); and when <c>RequirePullbackLowAboveSma50</c> is true,
    /// every bar from k through D must keep <c>Low &gt;= SMA(50)</c>. Also returns the lowest low across [k..D] so
    /// <c>initial_stop_mode: swing_low</c> can anchor protective stops below the structural pullback low.
    /// Missing indicators or RVOL fail closed with a concrete diagnostic reason.
    /// </summary>
    internal static (bool IsReclaim, string? RejectionDetail, decimal? PullbackLow) GetEma21PullbackReclaimContext(
        StrategyDefinition strategy,
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int index)
    {
        var rules = strategy.EntryRules;
        if (index < 1 ||
            rules.PullbackLookbackBars < 1 ||
            rules.MaxEma21PullbackAtr is not { } maxAtr || maxAtr <= 0m ||
            rules.MaxPullbackRelativeVolume is not { } maxRvol || maxRvol <= 0m)
        {
            return (false, "invalid_pullback_configuration", null);
        }

        if (snapshots[index].Ema21 is not { } triggerEma21)
        {
            return (false, "ema21_unavailable_on_trigger_bar", null);
        }

        if (bars[index].Close <= triggerEma21)
        {
            return (false, "trigger_close_not_above_ema21", null);
        }

        if (bars[index].Close <= bars[index - 1].High)
        {
            return (false, "trigger_close_not_above_prior_high", null);
        }

        if (rules.RequirePullbackLowAboveSma50)
        {
            if (snapshots[index].Sma50 is not { } triggerSma50)
            {
                return (false, "sma50_unavailable_on_trigger_bar", null);
            }

            if (bars[index].Low < triggerSma50)
            {
                return (false, "trigger_low_below_sma50", null);
            }
        }

        var start = Math.Max(0, index - rules.PullbackLookbackBars);
        var sawZoneTouch = false;
        var sawMissingRvolInZone = false;
        var sawWetVolumeInZone = false;
        var sawSma50Failure = false;
        var sawMissingIndicators = false;

        for (var k = start; k <= index - 1; k++)
        {
            var snapK = snapshots[k];
            var barK = bars[k];
            if (snapK.Ema21 is not { } ema21K || snapK.Atr is not { } atrK || atrK <= 0m)
            {
                sawMissingIndicators = true;
                continue;
            }

            var band = maxAtr * atrK;
            var inZone = barK.Low <= ema21K + band && barK.Close >= ema21K - band;
            if (!inZone)
            {
                continue;
            }

            sawZoneTouch = true;
            if (snapK.RelativeVolume is not { } rvolK)
            {
                sawMissingRvolInZone = true;
                continue;
            }

            if (rvolK >= maxRvol)
            {
                sawWetVolumeInZone = true;
                continue;
            }

            if (rules.RequirePullbackLowAboveSma50 && !AllLowsAtOrAboveSma50(bars, snapshots, k, index))
            {
                sawSma50Failure = true;
                continue;
            }

            return (true, null, ComputeRangeLow(bars, k, index));
        }

        var detail = sawSma50Failure
            ? "pullback_low_below_sma50_or_sma50_missing"
            : sawZoneTouch
                ? (sawWetVolumeInZone ? "pullback_volume_not_dried_up" : sawMissingRvolInZone ? "pullback_rvol_unavailable" : "pullback_volume_not_dried_up")
                : (sawMissingIndicators ? "pullback_indicators_unavailable" : "no_ema21_zone_pullback_in_lookback");
        return (false, detail, null);
    }

    /// <summary>Computes the lowest bar low across the inclusive completed-bar slice [<paramref name="fromIndex"/>, <paramref name="toIndex"/>].</summary>
    private static decimal ComputeRangeLow(IReadOnlyList<OhlcvBar> bars, int fromIndex, int toIndex)
    {
        var lowest = bars[fromIndex].Low;
        for (var m = fromIndex + 1; m <= toIndex; m++)
        {
            if (bars[m].Low < lowest) lowest = bars[m].Low;
        }

        return lowest;
    }

    /// <summary>Computes the highest bar high across the inclusive completed-bar slice [<paramref name="fromIndex"/>, <paramref name="toIndex"/>].</summary>
    private static decimal ComputeRangeHigh(IReadOnlyList<OhlcvBar> bars, int fromIndex, int toIndex)
    {
        var highest = bars[fromIndex].High;
        for (var m = fromIndex + 1; m <= toIndex; m++)
        {
            if (bars[m].High > highest) highest = bars[m].High;
        }

        return highest;
    }

    /// <summary>Verifies that every bar in [<paramref name="fromIndex"/>, <paramref name="toIndex"/>] has a known SMA(50) and Low &gt;= SMA(50).</summary>
    private static bool AllLowsAtOrAboveSma50(
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int fromIndex,
        int toIndex)
    {
        for (var m = fromIndex; m <= toIndex; m++)
        {
            if (snapshots[m].Sma50 is not { } sma50 || bars[m].Low < sma50)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Evaluates the 21-EMA trend rejection breakdown setup on completed bar D (<paramref name="index"/>):
    /// bar D must close below EMA(21)_D and below Low_{D-1}; within the prior <c>PullbackLookbackBars</c> completed
    /// bars at least one bar k must bounce into within <c>MaxEma21PullbackAtr * ATR_k</c> of EMA(21)_k on weak
    /// relative volume (<c>RelativeVolume_k &lt; MaxPullbackRelativeVolume</c>); and when
    /// <c>RequireBounceHighBelowSma50</c> is true, every bar from k through D must keep <c>High &lt;= SMA(50)</c>.
    /// Also returns the highest high across [k..D] as structural stop context. Missing indicators or RVOL fail closed.
    /// </summary>
    internal static (bool IsBreakdown, string? RejectionDetail, decimal? BounceHigh) GetEma21RejectionBreakdownContext(
        StrategyDefinition strategy,
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int index)
    {
        var rules = strategy.EntryRules;
        if (index < 1 ||
            rules.PullbackLookbackBars < 1 ||
            rules.MaxEma21PullbackAtr is not { } maxAtr || maxAtr <= 0m ||
            rules.MaxPullbackRelativeVolume is not { } maxRvol || maxRvol <= 0m)
        {
            return (false, "invalid_bounce_configuration", null);
        }

        if (snapshots[index].Ema21 is not { } triggerEma21)
        {
            return (false, "ema21_unavailable_on_trigger_bar", null);
        }

        if (bars[index].Close >= triggerEma21)
        {
            return (false, "trigger_close_not_below_ema21", null);
        }

        if (bars[index].Close >= bars[index - 1].Low)
        {
            return (false, "trigger_close_not_below_prior_low", null);
        }

        if (rules.RequireBounceHighBelowSma50)
        {
            if (snapshots[index].Sma50 is not { } triggerSma50)
            {
                return (false, "sma50_unavailable_on_trigger_bar", null);
            }

            if (bars[index].High > triggerSma50)
            {
                return (false, "trigger_high_above_sma50", null);
            }
        }

        var start = Math.Max(0, index - rules.PullbackLookbackBars);
        var sawZoneTouch = false;
        var sawMissingRvolInZone = false;
        var sawWetVolumeInZone = false;
        var sawSma50Failure = false;
        var sawMissingIndicators = false;

        for (var k = start; k <= index - 1; k++)
        {
            var snapK = snapshots[k];
            var barK = bars[k];
            if (snapK.Ema21 is not { } ema21K || snapK.Atr is not { } atrK || atrK <= 0m)
            {
                sawMissingIndicators = true;
                continue;
            }

            var band = maxAtr * atrK;
            var inZone = barK.High >= ema21K - band && barK.Close <= ema21K + band;
            if (!inZone)
            {
                continue;
            }

            sawZoneTouch = true;
            if (snapK.RelativeVolume is not { } rvolK)
            {
                sawMissingRvolInZone = true;
                continue;
            }

            if (rvolK >= maxRvol)
            {
                sawWetVolumeInZone = true;
                continue;
            }

            if (rules.RequireBounceHighBelowSma50 && !AllHighsAtOrBelowSma50(bars, snapshots, k, index))
            {
                sawSma50Failure = true;
                continue;
            }

            return (true, null, ComputeRangeHigh(bars, k, index));
        }

        var detail = sawSma50Failure
            ? "bounce_high_above_sma50_or_sma50_missing"
            : sawZoneTouch
                ? (sawWetVolumeInZone ? "bounce_volume_not_dried_up" : sawMissingRvolInZone ? "bounce_rvol_unavailable" : "bounce_volume_not_dried_up")
                : (sawMissingIndicators ? "bounce_indicators_unavailable" : "no_ema21_zone_bounce_in_lookback");
        return (false, detail, null);
    }

    /// <summary>Verifies that every bar in [<paramref name="fromIndex"/>, <paramref name="toIndex"/>] has a known SMA(50) and High &lt;= SMA(50).</summary>
    private static bool AllHighsAtOrBelowSma50(
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int fromIndex,
        int toIndex)
    {
        for (var m = fromIndex; m <= toIndex; m++)
        {
            if (snapshots[m].Sma50 is not { } sma50 || bars[m].High > sma50)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Evaluates the parabolic exhaustion shooting-star breakdown setup on completed bar D (<paramref name="index"/>):
    /// prior bar D-1 must spike to at least <c>EMA(21)_{D-1} + MinParabolicAtrAboveEma21 * ATR(14)_{D-1}</c>, print a
    /// shooting star (<c>upper_wick &gt;= MinShootingStarWickToBody * max(|Close - Open|, 0.01)</c> and
    /// <c>CLV_{D-1} &lt;= MaxShootingStarCloseLocation</c>), and trigger bar D must close strictly below <c>Low_{D-1}</c>.
    /// Missing indicators or zero range fail closed with a concrete diagnostic reason.
    /// </summary>
    internal static (bool IsBreakdown, string? RejectionDetail) GetParabolicShootingStarBreakdownContext(
        StrategyDefinition strategy,
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int index)
    {
        var rules = strategy.EntryRules;
        if (index < 1 ||
            rules.MinParabolicAtrAboveEma21 is not { } minAtrAbove || minAtrAbove <= 0m ||
            rules.MinShootingStarWickToBody is not { } minWickRatio || minWickRatio <= 0m ||
            rules.MaxShootingStarCloseLocation is not { } maxClv || maxClv <= 0m || maxClv > 1m)
        {
            return (false, "invalid_parabolic_shooting_star_configuration");
        }

        var prev = bars[index - 1];
        var prevSnap = snapshots[index - 1];
        if (prevSnap.Ema21 is not { } prevEma21 || prevSnap.Atr is not { } prevAtr || prevAtr <= 0m)
        {
            return (false, "prior_bar_indicators_unavailable");
        }

        var requiredHigh = prevEma21 + (minAtrAbove * prevAtr);
        if (prev.High < requiredHigh)
        {
            return (false, "prior_high_not_parabolic_above_ema21");
        }

        var body = Math.Max(Math.Abs(prev.Close - prev.Open), 0.01m);
        var upperWick = prev.High - Math.Max(prev.Open, prev.Close);
        if (upperWick < minWickRatio * body)
        {
            return (false, "prior_bar_upper_wick_too_small");
        }

        var prevClv = ComputeCloseLocationValue(prev);
        if (prevClv is null || prevClv.Value > maxClv)
        {
            return (false, "prior_bar_close_location_too_high");
        }

        if (bars[index].Close >= prev.Low)
        {
            return (false, "trigger_close_not_below_prior_low");
        }

        return (true, null);
    }

    private static int CountConsecutiveDownCloses(IReadOnlyList<OhlcvBar> bars, int index)
    {
        var count = 0;
        for (var j = index; j >= 1 && bars[j].Close < bars[j - 1].Close; j--)
        {
            count++;
        }

        return count;
    }

    private static (decimal? AgeHours, decimal? PriceMovePct, int? AgeBars) GetCatalystContext(
        CatalystEvent? catalyst,
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int index)
    {
        if (catalyst is null)
        {
            return (null, null, null);
        }

        var ageHours = (decimal)Math.Abs((snapshots[index].Timestamp - catalyst.Timestamp).TotalHours);
        var ageBars = bars
            .Take(index + 1)
            .Count(bar => bar.Timestamp > catalyst.Timestamp);
        var catalystBar = bars
            .Take(index + 1)
            .LastOrDefault(bar => bar.Timestamp <= catalyst.Timestamp);
        if (catalystBar is null || catalystBar.Close <= 0m)
        {
            return (ageHours, null, ageBars);
        }

        var priceMovePct = ((snapshots[index].CurrentPrice / catalystBar.Close) - 1m) * 100m;
        return (ageHours, priceMovePct, ageBars);
    }

}
