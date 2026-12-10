using System;
using System.Collections.Generic;
using System.Linq;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Sessions;

namespace TradingFlow.Engine.Strategies;

// Swing breakout and confluence detectors for SignalGenerator.
public sealed partial class SignalGenerator
{
    private static decimal? ComputeCloseLocationValue(OhlcvBar bar)
    {
        var range = bar.High - bar.Low;
        return range <= 0m
            ? null
            : (bar.Close - bar.Low) / range;
    }

    private static decimal? ComputePriorEntryGainPct(
        IReadOnlyList<OhlcvBar> bars,
        int index,
        int lookbackBars)
    {
        var lookback = Math.Max(1, lookbackBars);
        var priorIndex = index - lookback;
        if (priorIndex < 0)
        {
            return null;
        }

        var priorClose = bars[priorIndex].Close;
        if (priorClose <= 0m)
        {
            return null;
        }

        return ((bars[index].Close / priorClose) - 1m) * 100m;
    }

    /// <summary>
    /// Returns true when bar <paramref name="index"/> closes strictly below the lowest low of the preceding
    /// <c>RecentLowLookbackBars</c> (or fallback <c>RecentHighLookbackBars</c>) completed bars.
    /// </summary>
    private static bool IsRecentLowBreakdown(
        StrategyDefinition strategy,
        IReadOnlyList<OhlcvBar> bars,
        int index)
    {
        var lookback = strategy.EntryRules.RecentLowLookbackBars > 0
            ? strategy.EntryRules.RecentLowLookbackBars
            : strategy.EntryRules.RecentHighLookbackBars;
        if (lookback <= 0 || index < lookback)
        {
            return false;
        }

        var priorLow = bars[index - lookback].Low;
        for (var i = index - lookback + 1; i < index; i++)
        {
            if (bars[i].Low < priorLow)
            {
                priorLow = bars[i].Low;
            }
        }

        return bars[index].Close < priorLow;
    }

    private static DateTime ConvertToExchangeTime(DateTimeOffset timestamp, string timezoneId)
    {
        return TimeZoneInfo.ConvertTime(timestamp, ResolveTimezone(timezoneId)).DateTime;
    }

    private static TimeZoneInfo ResolveTimezone(string timezoneId)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timezoneId);
        }
        catch (TimeZoneNotFoundException) when (timezoneId.Equals("America/New_York", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        }
    }

    public string? GetConfluenceRejection(
        StrategyDefinition strategy,
        DateTimeOffset timestamp,
        IReadOnlyDictionary<string, IReadOnlyList<IndicatorSnapshot>> snapshotsByTimeframe)
    {
        if (!strategy.Confluence.Enabled)
        {
            return null;
        }

        if (!snapshotsByTimeframe.TryGetValue(strategy.Confluence.Timeframe, out var confluenceSnapshots))
        {
            return $"confluence_missing_timeframe (Required: {strategy.Confluence.Timeframe})";
        }

        var confluence = confluenceSnapshots.LastOrDefault(x => x.Timestamp.Add(TimeframeParser.Parse(x.Timeframe)) <= timestamp);
        if (confluence is null)
        {
            return $"confluence_no_closed_bar (Required: {strategy.Confluence.Timeframe}, SignalTime: {timestamp:O})";
        }

        if (confluence.MacdHistogram is null)
        {
            return $"confluence_missing_macd (Timeframe: {confluence.Timeframe}, Bar: {confluence.Timestamp:O})";
        }

        var ema = strategy.Confluence.EmaPeriod switch
        {
            20 => confluence.Ema20,
            50 => confluence.Ema50,
            200 => confluence.Ema200,
            _ => throw new NotSupportedException($"Unsupported confluence EMA period: {strategy.Confluence.EmaPeriod}")
        };

        if (ema is null)
        {
            return $"confluence_missing_ema{strategy.Confluence.EmaPeriod} (Timeframe: {confluence.Timeframe}, Bar: {confluence.Timestamp:O})";
        }

        if (strategy.Confluence.MacdFilter.Equals("bearish", StringComparison.OrdinalIgnoreCase))
        {
            if (confluence.CurrentPrice >= ema.Value)
            {
                return $"confluence_price_above_ema{strategy.Confluence.EmaPeriod} (Price: {confluence.CurrentPrice:F2}, EMA: {ema.Value:F2}, Timeframe: {confluence.Timeframe})";
            }

            if (confluence.MacdHistogram.Value >= 0)
            {
                return $"confluence_macd_not_bearish (Histogram: {confluence.MacdHistogram.Value:F4}, Timeframe: {confluence.Timeframe})";
            }

            return null;
        }

        if (confluence.CurrentPrice <= ema.Value)
        {
            return $"confluence_price_below_ema{strategy.Confluence.EmaPeriod} (Price: {confluence.CurrentPrice:F2}, EMA: {ema.Value:F2}, Timeframe: {confluence.Timeframe})";
        }

        if (strategy.Confluence.MacdFilter.Equals("not_bearish", StringComparison.OrdinalIgnoreCase) &&
            confluence.MacdHistogram.Value < 0)
        {
            return $"confluence_macd_bearish (Histogram: {confluence.MacdHistogram.Value:F4}, Timeframe: {confluence.Timeframe})";
        }

        return null;
    }
}
