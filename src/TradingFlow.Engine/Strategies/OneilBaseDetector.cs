using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;

namespace TradingFlow.Engine.Strategies;

/// <summary>Result of evaluating a William O'Neil CAN SLIM base breakout on completed bar D.</summary>
public readonly record struct OneilBaseEvaluation(
    bool IsBreakout,
    string? Pattern,
    string? RejectionDetail,
    decimal? PivotPrice,
    decimal? StructuralStopLow,
    decimal? PivotExtensionPct);

/// <summary>
/// Strictly causal detector for William O'Neil CAN SLIM continuation bases (Cup-with-Handle, Saucer-with-Handle,
/// Double Bottom "W" middle-peak pivot, and Flat Base) plus shared Minervini/O'Neil volatility contraction and
/// heavy-red-pause failure-sign checks. Uses only completed bars prior to breakout bar D for geometry and volume baselines.
/// </summary>
public static class OneilBaseDetector
{
    public const string CupWithHandlePattern = "cup_with_handle";
    public const string SaucerWithHandlePattern = "saucer_with_handle";
    public const string DoubleBottomPattern = "double_bottom";
    public const string FlatBasePattern = "flat_base";

    /// <summary>
    /// Evaluates <paramref name="rules"/> at breakout bar <paramref name="index"/> across enabled O'Neil base archetypes
    /// (Cup/Saucer with Upper-Half Handle -> Double Bottom "W" -> Flat Base) and enforces breakout close, max extension,
    /// heavy-red-pause veto, and maximum structural stop distance.
    /// </summary>
    public static OneilBaseEvaluation Evaluate(
        StrategyDefinition strategy,
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int index)
    {
        if (strategy.EntryRules.OneilBase is not { } rules)
        {
            return Rejected("oneil_base_rules_missing");
        }

        // The full base search plus its prior-uptrend lookback must exist; a shorter history would quietly shrink both.
        if (index < rules.RequiredHistoryBars - 1 || index >= bars.Count || index >= snapshots.Count)
        {
            return Rejected("insufficient_oneil_base_history");
        }

        var vol50Avg = ComputePriorAverageVolume(bars, index, 50);
        if (vol50Avg <= 0m)
        {
            return Rejected("invalid_prior_50d_volume");
        }

        string? lastFailure = null;

        if (rules.EnableCupWithHandle)
        {
            if (TryMatchCupOrSaucerWithHandle(rules, bars, snapshots, index, vol50Avg, out var cupEval, out var cupFailure))
            {
                return cupEval;
            }
            if (cupFailure is not null)
            {
                lastFailure = cupFailure;
            }
        }

        if (rules.EnableDoubleBottom)
        {
            if (TryMatchDoubleBottom(rules, bars, index, vol50Avg, out var dbEval, out var dbFailure))
            {
                return dbEval;
            }
            if (lastFailure is null && dbFailure is not null)
            {
                lastFailure = dbFailure;
            }
        }

        if (rules.EnableFlatBase)
        {
            if (TryMatchFlatBase(rules, bars, index, vol50Avg, out var flatEval, out var flatFailure))
            {
                return flatEval;
            }
            if (lastFailure is null && flatFailure is not null)
            {
                lastFailure = flatFailure;
            }
        }

        return Rejected(lastFailure ?? "no_constructive_oneil_base");
    }

    // Validates one candidate O'Neil base geometry against heavy-red-pause, breakout close, extension cap, and stop cap rules.
    private static bool TryValidateBreakoutCandidate(
        CandidateGeometry candidate,
        OneilBaseBreakoutRules rules,
        IReadOnlyList<OhlcvBar> bars,
        int index,
        decimal vol50Avg,
        out OneilBaseEvaluation evaluation,
        out string? failureReason)
    {
        if (rules.MaxHeavyRedPauseBars is { } maxRedBars)
        {
            var redBars = CountHeavyRedPauseBars(
                bars, candidate.PauseStartIndex, index, vol50Avg, rules.HeavyRedVolumeRatio, rules.HeavyRedMinDropPct);
            if (redBars > maxRedBars)
            {
                failureReason = "heavy_red_selling_bars_in_pause";
                evaluation = default;
                return false;
            }
        }

        var breakoutBar = bars[index];
        if (breakoutBar.Close <= candidate.PivotHigh)
        {
            failureReason = "close_not_above_pivot_high";
            evaluation = default;
            return false;
        }

        var extensionPct = (breakoutBar.Close - candidate.PivotHigh) / candidate.PivotHigh * 100m;
        if (extensionPct > rules.MaxPivotExtensionPct)
        {
            failureReason = "pivot_extension_exceeds_maximum";
            evaluation = default;
            return false;
        }

        if (candidate.StopLow <= 0m || candidate.StopLow >= breakoutBar.Close)
        {
            failureReason = "invalid_structural_stop";
            evaluation = default;
            return false;
        }

        var stopPct = (breakoutBar.Close - candidate.StopLow) / breakoutBar.Close * 100m;
        if (stopPct > rules.MaxStopPct)
        {
            failureReason = "structural_stop_exceeds_maximum";
            evaluation = default;
            return false;
        }

        failureReason = null;
        evaluation = new OneilBaseEvaluation(
            IsBreakout: true,
            Pattern: candidate.Pattern,
            RejectionDetail: null,
            PivotPrice: candidate.PivotHigh,
            StructuralStopLow: candidate.StopLow,
            PivotExtensionPct: extensionPct);
        return true;
    }

    /// <summary>
    /// Counts heavy red bars inside [<paramref name="fromInclusive"/>, <paramref name="toExclusive"/>): a close below the
    /// prior close that either drops at least <paramref name="minDropPct"/> or closes in the bottom quarter of its range,
    /// on volume &gt;= <paramref name="volumeMultiple"/> x the prior 50-day average (plan: -2.5% on 1.5x volume).
    /// </summary>
    public static int CountHeavyRedPauseBars(
        IReadOnlyList<OhlcvBar> bars,
        int fromInclusive,
        int toExclusive,
        decimal vol50Avg,
        decimal volumeMultiple,
        decimal minDropPct)
    {
        if (vol50Avg <= 0m || fromInclusive >= toExclusive)
        {
            return 0;
        }

        var threshold = vol50Avg * volumeMultiple;
        var count = 0;
        var start = Math.Max(1, fromInclusive);
        var end = Math.Min(bars.Count, toExclusive);
        for (var i = start; i < end; i++)
        {
            var bar = bars[i];
            if (IsHeavyRedBar(bar, bars[i - 1], threshold, minDropPct))
            {
                count++;
            }
        }

        return count;
    }

    // True when bar closes below the prior close on volume >= threshold and either falls >= minDropPct or closes in the
    // bottom quarter of its own high-low range.
    private static bool IsHeavyRedBar(OhlcvBar bar, OhlcvBar previous, decimal volumeThreshold, decimal minDropPct)
    {
        if (previous.Close <= 0m || bar.Close >= previous.Close || bar.Volume < volumeThreshold)
        {
            return false;
        }

        var dropPct = (previous.Close - bar.Close) / previous.Close * 100m;
        var range = bar.High - bar.Low;
        var closesInBottomQuarter = range > 0m && (bar.Close - bar.Low) / range <= 0.25m;
        return dropPct >= minDropPct || closesInBottomQuarter;
    }

    /// <summary>
    /// Computes the causal mean True Range ratio <c>ATR(shortWindow) / ATR(longWindow)</c> over completed bars
    /// strictly before <paramref name="endExclusive"/> (ending on <c>D-1</c>). Returns null when history is insufficient.
    /// </summary>
    public static decimal? ComputePriorTrueRangeRatio(
        IReadOnlyList<OhlcvBar> bars,
        int endExclusive,
        int shortWindow,
        int longWindow)
    {
        if (shortWindow < 1 || longWindow <= shortWindow || endExclusive <= longWindow || endExclusive > bars.Count)
        {
            return null;
        }

        decimal shortSum = 0m;
        decimal longSum = 0m;
        var shortStart = endExclusive - shortWindow;
        var longStart = endExclusive - longWindow;
        for (var i = longStart; i < endExclusive; i++)
        {
            var bar = bars[i];
            var prevClose = bars[i - 1].Close;
            var highLow = bar.High - bar.Low;
            var highPrev = Math.Abs(bar.High - prevClose);
            var lowPrev = Math.Abs(bar.Low - prevClose);
            var tr = Math.Max(highLow, Math.Max(highPrev, lowPrev));
            longSum += tr;
            if (i >= shortStart)
            {
                shortSum += tr;
            }
        }

        var longAvg = longSum / longWindow;
        if (longAvg <= 0m)
        {
            return null;
        }

        var shortAvg = shortSum / shortWindow;
        return shortAvg / longAvg;
    }

    /// <summary>Computes the arithmetic mean volume over [<paramref name="endExclusive"/> - <paramref name="window"/>, <paramref name="endExclusive"/>).</summary>
    public static decimal ComputePriorAverageVolume(IReadOnlyList<OhlcvBar> bars, int endExclusive, int window)
    {
        if (window < 1 || endExclusive < window || endExclusive > bars.Count)
        {
            return 0m;
        }

        decimal sum = 0m;
        for (var i = endExclusive - window; i < endExclusive; i++)
        {
            sum += bars[i].Volume;
        }

        return sum / window;
    }

    // Attempts to match a Cup-with-Handle (depth >= CupMinDepthPct) or Saucer-with-Handle (SaucerMinDepthPct..CupMinDepthPct)
    // with a quiet handle strictly in the upper half of the base and above SMA(50), validating breakout conditions per candidate.
    private static bool TryMatchCupOrSaucerWithHandle(
        OneilBaseBreakoutRules rules,
        IReadOnlyList<OhlcvBar> bars,
        IReadOnlyList<IndicatorSnapshot> snapshots,
        int index,
        decimal vol50Avg,
        out OneilBaseEvaluation evaluation,
        out string? failureReason)
    {
        evaluation = default;
        failureReason = null;
        var maxBaseSpan = Math.Min(rules.CupMaxBars, index - 10);
        if (maxBaseSpan < rules.CupMinBars)
        {
            return false;
        }

        // Evaluate candidate handle lengths from tightest to widest so we lock onto the tightest valid breakout pivot.
        for (var handleLen = rules.HandleMinBars; handleLen <= rules.HandleMaxBars; handleLen += 1)
        {
            var handleStart = index - handleLen;
            if (handleStart < rules.CupMinBars)
            {
                break;
            }

            var (handleHigh, handleLow, handleVolAvg) = SummarizeSlice(bars, handleStart, index);
            if (handleHigh <= 0m)
            {
                continue;
            }

            var handleDepthPct = (handleHigh - handleLow) / handleHigh * 100m;
            if (handleDepthPct > rules.HandleMaxDepthPct)
            {
                failureReason ??= "handle_depth_exceeds_maximum";
                continue;
            }

            if ((handleVolAvg / vol50Avg) > rules.MaxHandleVolumeRatio)
            {
                failureReason ??= "handle_volume_not_dried_up";
                continue;
            }

            if (snapshots[index - 1].Sma50 is not { } priorSma50 || handleLow < priorSma50)
            {
                failureReason ??= "handle_below_sma50";
                continue;
            }

            var searchStart = Math.Max(1, index - maxBaseSpan);
            var cupBodyEnd = handleStart;
            if (cupBodyEnd - searchStart < (rules.CupMinBars - handleLen))
            {
                continue;
            }

            // Locate the left lip peak inside [searchStart .. handleStart - 10] and cup bottom strictly between left peak and handleStart.
            var leftPeakEnd = cupBodyEnd - Math.Max(8, (rules.CupMinBars - handleLen) / 2);
            if (leftPeakEnd <= searchStart)
            {
                continue;
            }

            var leftPeakIdx = FindHighestHighIndex(bars, searchStart, leftPeakEnd);
            var baseLen = index - leftPeakIdx;
            if (baseLen < rules.CupMinBars || baseLen > rules.CupMaxBars)
            {
                continue;
            }

            if (!HasRequiredPriorUptrend(bars, leftPeakIdx, rules.PriorUptrendLookbackBars, rules.MinPriorUptrendPct, index - 1))
            {
                failureReason ??= "prior_uptrend_below_minimum";
                continue;
            }

            var leftHigh = bars[leftPeakIdx].High;
            // Handle cannot tower far above left lip (> +3%) — otherwise the base already broke out earlier.
            if (handleHigh > leftHigh * 1.03m || handleHigh < leftHigh * 0.85m)
            {
                continue;
            }

            var cupLowIdx = FindLowestLowIndex(bars, leftPeakIdx + 2, cupBodyEnd - 1);
            if (cupLowIdx <= leftPeakIdx + 1 || cupLowIdx >= cupBodyEnd - 1)
            {
                continue;
            }

            var cupLow = bars[cupLowIdx].Low;
            var baseHigh = Math.Max(leftHigh, handleHigh);
            var cupDepthPct = (baseHigh - cupLow) / baseHigh * 100m;
            if (cupDepthPct < rules.SaucerMinDepthPct || cupDepthPct > rules.CupMaxDepthPct)
            {
                failureReason ??= cupDepthPct > rules.CupMaxDepthPct ? "cup_depth_exceeds_maximum" : "cup_too_shallow";
                continue;
            }

            // PDF Figure 6 Failure Sign #1: Handle MUST form in the upper half of the base (and handle midpoint >= midpoint).
            var baseMidpoint = cupLow + ((baseHigh - cupLow) * 0.50m);
            if (handleLow < baseMidpoint)
            {
                failureReason = "handle_in_lower_half_of_base";
                continue;
            }

            // Reject V-shaped spikes: require at least 3 bars in the lower third of the cup so institutions shook out weak holders.
            var lowerThirdCeiling = cupLow + ((baseHigh - cupLow) * 0.35m);
            var bottomDwellBars = CountBarsWithLowAtOrBelow(bars, leftPeakIdx + 1, cupBodyEnd, lowerThirdCeiling);
            if (bottomDwellBars < 3)
            {
                failureReason ??= "v_shaped_base_rejected";
                continue;
            }

            var pattern = cupDepthPct < rules.CupMinDepthPct ? SaucerWithHandlePattern : CupWithHandlePattern;
            if (TryValidateBreakoutCandidate(new CandidateGeometry(pattern, handleHigh, handleLow, handleStart),
                rules, bars, index, vol50Avg, out evaluation, out var breakoutFailure))
            {
                return true;
            }

            failureReason = breakoutFailure;
        }

        return false;
    }

    // Attempts to match an O'Neil Double Bottom ("W", PDF Figure 3): two distinct legs down separated by an upper-half
    // middle peak, where the second low tests or slightly undercuts the first low, and the buy pivot is the middle peak.
    private static bool TryMatchDoubleBottom(
        OneilBaseBreakoutRules rules,
        IReadOnlyList<OhlcvBar> bars,
        int index,
        decimal vol50Avg,
        out OneilBaseEvaluation evaluation,
        out string? failureReason)
    {
        evaluation = default;
        failureReason = null;
        var maxSpan = Math.Min(rules.DoubleBottomMaxBars, index - 10);
        if (maxSpan < rules.CupMinBars)
        {
            return false;
        }

        var searchStart = Math.Max(1, index - maxSpan);
        var leftPeakLimit = index - rules.CupMinBars;
        if (leftPeakLimit <= searchStart)
        {
            return false;
        }

        var leftPeakIdx = FindHighestHighIndex(bars, searchStart, leftPeakLimit);
        var totalSpan = index - leftPeakIdx;
        if (totalSpan < rules.CupMinBars || totalSpan > rules.DoubleBottomMaxBars)
        {
            return false;
        }

        if (!HasRequiredPriorUptrend(bars, leftPeakIdx, rules.PriorUptrendLookbackBars, rules.MinPriorUptrendPct, index - 1))
        {
            failureReason = "prior_uptrend_below_minimum";
            return false;
        }

        var leftHigh = bars[leftPeakIdx].High;
        var rightEnd = index - 3;
        var spanBody = rightEnd - (leftPeakIdx + 2);
        if (spanBody < 15)
        {
            return false;
        }

        var midSplit = leftPeakIdx + 2 + (spanBody / 2);
        var firstLowIdx = FindLowestLowIndex(bars, leftPeakIdx + 2, midSplit);
        if (firstLowIdx + 4 >= rightEnd - 3)
        {
            return false;
        }

        // Locate middle peak of the "W" between first low and second low.
        var midPeakSearchEnd = rightEnd - 4;
        if (midPeakSearchEnd <= firstLowIdx + 2)
        {
            return false;
        }

        var midPeakIdx = FindHighestHighIndex(bars, firstLowIdx + 2, midPeakSearchEnd);
        if (midPeakIdx + 2 >= rightEnd)
        {
            return false;
        }

        var secondLowIdx = FindLowestLowIndex(bars, midPeakIdx + 2, rightEnd);
        var firstLow = bars[firstLowIdx].Low;
        var midPeakHigh = bars[midPeakIdx].High;
        var secondLow = bars[secondLowIdx].Low;

        // Middle peak must stay at or below left peak (classic W geometry) and reach the upper half of the base.
        var lowestLow = Math.Min(firstLow, secondLow);
        var totalDepthPct = (leftHigh - lowestLow) / leftHigh * 100m;
        if (totalDepthPct < rules.CupMinDepthPct || totalDepthPct > rules.DoubleBottomMaxDepthPct)
        {
            failureReason = "double_bottom_depth_out_of_bounds";
            return false;
        }

        var midpoint = lowestLow + ((leftHigh - lowestLow) * 0.50m);
        if (midPeakHigh > leftHigh * 1.01m || midPeakHigh < midpoint)
        {
            failureReason = "double_bottom_middle_peak_invalid";
            return false;
        }

        // The two lows must sit within DoubleBottomLowsTolerancePct of each other and at least
        // DoubleBottomMinLowSpacingBars sessions apart, so two adjacent dips are not read as a "W".
        if (Math.Abs(secondLow - firstLow) / firstLow * 100m > rules.DoubleBottomLowsTolerancePct)
        {
            failureReason = "double_bottom_second_leg_not_undercut_or_test";
            return false;
        }

        if (secondLowIdx - firstLowIdx < rules.DoubleBottomMinLowSpacingBars)
        {
            failureReason = "double_bottom_lows_too_close";
            return false;
        }

        // Prior bars after secondLow through index-1 cannot have already closed above the middle-peak buy pivot.
        for (var i = secondLowIdx + 1; i < index; i++)
        {
            if (bars[i].Close > midPeakHigh)
            {
                return false;
            }
        }

        // Anchor structural stop to the tight right-side shelf approaching the W middle peak (last 3-5 bars, after secondLow).
        var pauseWindow = Math.Min(5, Math.Max(3, (index - secondLowIdx) / 2));
        var pauseStart = Math.Max(secondLowIdx + 1, index - pauseWindow);
        var (_, pauseLow, pauseVol) = SummarizeSlice(bars, pauseStart, index);
        if ((pauseVol / vol50Avg) > Math.Max(rules.MaxHandleVolumeRatio, 0.95m))
        {
            failureReason = "double_bottom_right_side_volume_high";
            return false;
        }

        return TryValidateBreakoutCandidate(
            new CandidateGeometry(DoubleBottomPattern, midPeakHigh, pauseLow, pauseStart),
            rules, bars, index, vol50Avg, out evaluation, out failureReason);
    }

    // Attempts to match an O'Neil Flat Base (PDF Figure 5): >= FlatBaseMinBars (5 weeks = 25 sessions),
    // total depth <= FlatBaseMaxDepthPct (15%), preceded by a >= 30% advance, with right-side VDU.
    private static bool TryMatchFlatBase(
        OneilBaseBreakoutRules rules,
        IReadOnlyList<OhlcvBar> bars,
        int index,
        decimal vol50Avg,
        out OneilBaseEvaluation evaluation,
        out string? failureReason)
    {
        evaluation = default;
        failureReason = null;
        for (var span = rules.FlatBaseMinBars; span <= rules.FlatBaseMaxBars; span += 5)
        {
            if (index <= span + 10)
            {
                break;
            }

            var baseStart = index - span;
            if (!HasRequiredPriorUptrend(bars, baseStart, rules.PriorUptrendLookbackBars, rules.MinPriorUptrendPct, index - 1))
            {
                failureReason ??= "prior_uptrend_below_minimum";
                continue;
            }

            var (baseHigh, baseLow, _) = SummarizeSlice(bars, baseStart, index);
            if (baseHigh <= 0m)
            {
                continue;
            }

            var depthPct = (baseHigh - baseLow) / baseHigh * 100m;
            if (depthPct > rules.FlatBaseMaxDepthPct)
            {
                failureReason ??= "flat_base_depth_exceeds_maximum";
                continue;
            }

            var pauseBars = Math.Min(8, span / 3);
            var pauseStart = index - pauseBars;
            var (_, pauseLow, pauseVol) = SummarizeSlice(bars, pauseStart, index);
            if ((pauseVol / vol50Avg) > rules.MaxHandleVolumeRatio)
            {
                failureReason ??= "flat_base_volume_not_dried_up";
                continue;
            }

            if (TryValidateBreakoutCandidate(
                new CandidateGeometry(FlatBasePattern, baseHigh, pauseLow, pauseStart),
                rules, bars, index, vol50Avg, out evaluation, out var breakoutFailure))
            {
                return true;
            }

            failureReason = breakoutFailure;
        }

        return false;
    }

    // Checks that the stock advanced >= minAdvancePct from its lowest low over lookbackBars leading into anchorIndex,
    // strictly bounded by maxIndex (D - 1) so no breakout-day or future data can ever enter the prior-trend check.
    private static bool HasRequiredPriorUptrend(
        IReadOnlyList<OhlcvBar> bars,
        int anchorIndex,
        int lookbackBars,
        decimal minAdvancePct,
        int maxIndex)
    {
        if (minAdvancePct <= 0m)
        {
            return true;
        }

        var start = Math.Max(0, anchorIndex - lookbackBars);
        var peakEnd = Math.Min(maxIndex, anchorIndex + 3);
        if (peakEnd <= start)
        {
            return false;
        }

        var low = bars[start].Low;
        for (var i = start + 1; i <= anchorIndex; i++)
        {
            if (bars[i].Low < low) low = bars[i].Low;
        }

        var peak = bars[anchorIndex].High;
        for (var i = Math.Max(start, anchorIndex - 3); i <= peakEnd; i++)
        {
            if (bars[i].High > peak) peak = bars[i].High;
        }

        if (low <= 0m)
        {
            return false;
        }

        var gainPct = (peak - low) / low * 100m;
        return gainPct >= minAdvancePct;
    }

    // Computes high, low, and mean volume across [fromInclusive, toExclusive).
    private static (decimal High, decimal Low, decimal AvgVolume) SummarizeSlice(
        IReadOnlyList<OhlcvBar> bars,
        int fromInclusive,
        int toExclusive)
    {
        var high = bars[fromInclusive].High;
        var low = bars[fromInclusive].Low;
        decimal volSum = 0m;
        for (var i = fromInclusive; i < toExclusive; i++)
        {
            if (bars[i].High > high) high = bars[i].High;
            if (bars[i].Low < low) low = bars[i].Low;
            volSum += bars[i].Volume;
        }

        var count = Math.Max(1, toExclusive - fromInclusive);
        return (high, low, volSum / count);
    }

    // Returns the index of the bar with the highest High across [fromInclusive, toInclusive].
    private static int FindHighestHighIndex(IReadOnlyList<OhlcvBar> bars, int fromInclusive, int toInclusive)
    {
        var best = fromInclusive;
        for (var i = fromInclusive + 1; i <= toInclusive; i++)
        {
            if (bars[i].High >= bars[best].High) best = i;
        }

        return best;
    }

    // Returns the index of the bar with the lowest Low across [fromInclusive, toInclusive].
    private static int FindLowestLowIndex(IReadOnlyList<OhlcvBar> bars, int fromInclusive, int toInclusive)
    {
        var best = fromInclusive;
        for (var i = fromInclusive + 1; i <= toInclusive; i++)
        {
            if (bars[i].Low < bars[best].Low) best = i;
        }

        return best;
    }

    // Counts bars in [fromInclusive, toExclusive) whose Low sits at or below ceilingPrice.
    private static int CountBarsWithLowAtOrBelow(
        IReadOnlyList<OhlcvBar> bars,
        int fromInclusive,
        int toExclusive,
        decimal ceilingPrice)
    {
        var count = 0;
        for (var i = fromInclusive; i < toExclusive; i++)
        {
            if (bars[i].Low <= ceilingPrice) count++;
        }

        return count;
    }

    private static OneilBaseEvaluation Rejected(string reason) =>
        new(false, null, reason, null, null, null);

    private readonly record struct CandidateGeometry(
        string Pattern,
        decimal PivotHigh,
        decimal StopLow,
        int PauseStartIndex);
}
