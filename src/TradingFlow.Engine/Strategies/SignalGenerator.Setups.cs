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

    /// <summary>
    /// Evaluates the clean Minervini VCP contraction breakout setup on completed bar D (<paramref name="index"/>) using
    /// strictly prior completed bars for base depth, progressive range contraction into the tight pivot window, volume
    /// dry-up against the 50-bar average, optional v2 ATR(5)/ATR(20) &amp; VDU(5/50) &amp; heavy-red-pause vetoes, close breakout
    /// above the tight pivot high with optional max-extension cap, and a structural stop distance cap.
    /// </summary>
    internal static (bool IsBreakout, string? RejectionDetail, decimal? ContractionLow, decimal? PivotPrice, decimal? PivotExtensionPct) GetVcpContractionBreakoutContext(
        StrategyDefinition strategy,
        IReadOnlyList<OhlcvBar> bars,
        int index)
    {
        if (strategy.EntryRules.VcpContraction is not { } rules || rules.TightWindowBars < 1 || rules.BaseLookbackBars <= rules.TightWindowBars)
        {
            return (false, "vcp_contraction_rules_missing", null, null, null);
        }

        var requiredPrior = Math.Max(rules.BaseLookbackBars, 50);
        if (index < requiredPrior || index >= bars.Count)
        {
            return (false, "insufficient_vcp_history", null, null, null);
        }

        var baseStart = index - rules.BaseLookbackBars;
        var tightStart = index - rules.TightWindowBars;
        var baseHigh = bars[baseStart].High;
        var baseLow = bars[baseStart].Low;
        var outerHigh = bars[baseStart].High;
        var outerLow = bars[baseStart].Low;
        for (var i = baseStart; i < tightStart; i++)
        {
            if (bars[i].High > baseHigh) baseHigh = bars[i].High;
            if (bars[i].Low < baseLow) baseLow = bars[i].Low;
            if (bars[i].High > outerHigh) outerHigh = bars[i].High;
            if (bars[i].Low < outerLow) outerLow = bars[i].Low;
        }

        var tightHigh = bars[tightStart].High;
        var tightLow = bars[tightStart].Low;
        decimal tightVolumeSum = 0m;
        for (var i = tightStart; i < index; i++)
        {
            if (bars[i].High > baseHigh) baseHigh = bars[i].High;
            if (bars[i].Low < baseLow) baseLow = bars[i].Low;
            if (bars[i].High > tightHigh) tightHigh = bars[i].High;
            if (bars[i].Low < tightLow) tightLow = bars[i].Low;
            tightVolumeSum += bars[i].Volume;
        }

        if (baseHigh <= 0m || tightHigh <= 0m || outerHigh <= 0m)
        {
            return (false, "invalid_vcp_base_prices", null, null, null);
        }

        var baseDepthPct = (baseHigh - baseLow) / baseHigh * 100m;
        if (baseDepthPct > rules.MaxBaseDepthPct)
        {
            return (false, "base_depth_exceeds_maximum", null, null, null);
        }

        var tightRangePct = (tightHigh - tightLow) / tightHigh * 100m;
        if (tightRangePct > rules.MaxTightRangePct)
        {
            return (false, "tight_range_exceeds_maximum", null, null, null);
        }

        var outerRangePct = (outerHigh - outerLow) / outerHigh * 100m;
        if (outerRangePct <= 0m || (tightRangePct / outerRangePct) > rules.MaxContractionRatio)
        {
            return (false, "contraction_ratio_exceeds_maximum", null, null, null);
        }

        if (rules.RequireProgressiveContractions &&
            !HasProgressiveOuterToTightContraction(bars, baseStart, tightStart, tightRangePct, tightLow))
        {
            return (false, "progressive_contraction_not_confirmed", null, null, null);
        }

        if (rules.MaxAtrContractionRatio is { } maxAtrRatio)
        {
            var atrRatio = OneilBaseDetector.ComputePriorTrueRangeRatio(bars, index, 5, 20);
            if (atrRatio is null || atrRatio.Value > maxAtrRatio)
            {
                return (false, "atr_contraction_ratio_exceeds_maximum", null, null, null);
            }
        }

        var vol50Avg = OneilBaseDetector.ComputePriorAverageVolume(bars, index, 50);
        var tightAvgVol = tightVolumeSum / rules.TightWindowBars;
        if (vol50Avg <= 0m || (tightAvgVol / vol50Avg) > rules.MaxDryUpVolumeRatio)
        {
            return (false, "tight_volume_not_dried_up", null, null, null);
        }

        if (rules.MaxVduVolumeRatio5Vs50 is { } maxVdu5Ratio)
        {
            var vol5Avg = OneilBaseDetector.ComputePriorAverageVolume(bars, index, 5);
            if ((vol5Avg / vol50Avg) > maxVdu5Ratio)
            {
                return (false, "vdu_5d_volume_not_dried_up", null, null, null);
            }
        }

        if (rules.MaxHeavyRedPauseBars is { } maxHeavyRedBars)
        {
            var redMult = rules.HeavyRedVolumeRatio ?? 1.5m;
            var redBars = OneilBaseDetector.CountHeavyRedPauseBars(
                bars, tightStart, index, vol50Avg, redMult, rules.HeavyRedMinDropPct ?? 2.5m);
            if (redBars > maxHeavyRedBars)
            {
                return (false, "heavy_red_selling_bars_in_pause", null, null, null);
            }
        }

        var breakoutBar = bars[index];
        if (breakoutBar.Close <= tightHigh)
        {
            return (false, "close_not_above_pivot_high", null, null, null);
        }

        var extensionPct = (breakoutBar.Close - tightHigh) / tightHigh * 100m;
        if (rules.MaxPivotExtensionPct is { } maxExtPct && extensionPct > maxExtPct)
        {
            return (false, "pivot_extension_exceeds_maximum", null, null, null);
        }

        var structuralStop = rules.UseBreakoutBarLowStopFloor
            ? Math.Max(tightLow, Math.Min(breakoutBar.Low, tightHigh * 0.985m))
            : tightLow;
        if (structuralStop <= 0m || structuralStop >= breakoutBar.Close)
        {
            return (false, "invalid_contraction_stop", null, null, null);
        }

        var stopPct = (breakoutBar.Close - structuralStop) / breakoutBar.Close * 100m;
        if (stopPct > rules.MaxStopPct)
        {
            return (false, "contraction_stop_exceeds_maximum", null, null, null);
        }

        return (true, null, structuralStop, tightHigh, extensionPct);
    }

    // Verifies progressive 3-stage contraction (left outer half -> right outer half -> tight pivot) with rising lows.
    private static bool HasProgressiveOuterToTightContraction(
        IReadOnlyList<OhlcvBar> bars,
        int baseStart,
        int tightStart,
        decimal tightRangePct,
        decimal tightLow)
    {
        var outerSpan = tightStart - baseStart;
        if (outerSpan < 10)
        {
            return false;
        }

        var midSplit = baseStart + (outerSpan / 2);
        decimal leftHigh = bars[baseStart].High, leftLow = bars[baseStart].Low;
        for (var i = baseStart + 1; i < midSplit; i++)
        {
            if (bars[i].High > leftHigh) leftHigh = bars[i].High;
            if (bars[i].Low < leftLow) leftLow = bars[i].Low;
        }

        decimal midHigh = bars[midSplit].High, midLow = bars[midSplit].Low;
        for (var i = midSplit + 1; i < tightStart; i++)
        {
            if (bars[i].High > midHigh) midHigh = bars[i].High;
            if (bars[i].Low < midLow) midLow = bars[i].Low;
        }

        if (leftHigh <= 0m || midHigh <= 0m)
        {
            return false;
        }

        var leftRangePct = (leftHigh - leftLow) / leftHigh * 100m;
        var midRangePct = (midHigh - midLow) / midHigh * 100m;
        return leftRangePct > midRangePct &&
            midRangePct > tightRangePct &&
            midLow >= leftLow * 0.99m &&
            tightLow >= midLow * 0.99m;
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

    // Measures the finished day against its last 20 days, the day itself included. A value without enough days or without a usual range stays null.
    private static DailyShape MeasureDailyShape(DailyShapeRules rules, IReadOnlyList<OhlcvBar> bars, IndicatorSnapshot snapshot, int index)
    {
        var day = bars[index];
        var (average, highest) = ((decimal?)null, (decimal?)null);
        if (index >= DailyShapeRules.Days - 1)
        {
            var (volume, high) = (0m, 0m);
            for (var past = index - DailyShapeRules.Days + 1; past <= index; past++) (volume, high) = (volume + bars[past].Volume, Math.Max(high, bars[past].High));
            (average, highest) = (volume / DailyShapeRules.Days, high);
        }

        var rising = 0;
        while (rising < index && rising < DailyShapeRules.Days && bars[index - rising].Close > bars[index - rising - 1].Close) rising++;
        var range = snapshot.Atr is > 0m ? snapshot.Atr : null;
        return new(average, average is > 0m ? day.Volume / average : null, ((rules.ExtensionFrom == DailyShapeRules.High ? day.High : day.Close) - snapshot.Sma10) / range,
            rising, (day.High - day.Low) / range, highest is > 0m ? day.Close / highest * 100m : null);
    }
}
