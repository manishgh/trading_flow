using Skender.Stock.Indicators;
using TradingFlow.Domain.Market;

namespace TradingFlow.Engine.Universe;

/// <summary>The measured values behind one screen decision, kept so every inclusion can be audited.</summary>
public sealed record DailyScreenValues(
    string Ticker,
    decimal Price,
    decimal AverageShareVolume,
    decimal AverageDollarVolume,
    decimal? Atr,
    int HistorySessions,
    decimal? AverageRangePercent = null);

public sealed record DailyScreenResult(bool Eligible, DailyScreenValues? Values, string? Rejection);

/// <summary>
/// One shared daily eligibility rule set. Inputs are completed sessions before the decision date,
/// already on the decision date's split basis, plus the session open when the rules use it.
/// </summary>
public static class DailyScreen
{
    public static DailyScreenResult Evaluate(string ticker, IReadOnlyList<OhlcvBar> priorBars, decimal? sessionOpen, DailyScreenRules rules)
    {
        ArgumentNullException.ThrowIfNull(priorBars);
        ArgumentNullException.ThrowIfNull(rules);
        rules.Validate();
        if (priorBars.Count == 0) return Reject($"{ticker}: no_prior_daily_data");
        if (priorBars.Count < rules.MinHistorySessions)
            return Reject($"{ticker}: history {priorBars.Count} < min {rules.MinHistorySessions}");

        var window = priorBars.Count <= rules.AverageLookbackSessions
            ? priorBars : priorBars.Skip(priorBars.Count - rules.AverageLookbackSessions).ToArray();
        var averageShareVolume = window.Average(bar => bar.Volume);
        var averageDollarVolume = window.Average(bar => bar.Close * bar.Volume);
        decimal? price = rules.PriceBasis == DailyScreenPriceBasis.PriorClose ? priorBars[^1].Close : sessionOpen;
        if (price is null) return Reject($"{ticker}: session_open_unavailable");
        if (price < rules.MinPrice) return Reject($"{ticker}: price {price:F2} < min {rules.MinPrice:F2}");
        if (rules.MinAverageDollarVolume is { } minDollars && averageDollarVolume < minDollars)
            return Reject($"{ticker}: adv {averageDollarVolume:F0} < min {minDollars:F0}");
        if (rules.MinAverageShareVolume is { } minShares && averageShareVolume < minShares)
            return Reject($"{ticker}: average_volume {averageShareVolume:F0} < min {minShares:F0}");
        decimal? atr = rules.AtrPeriod is { } period ? Atr(priorBars, period) : null;
        if (rules.MinAtr is { } minAtr && (atr is null || atr <= minAtr))
            return Reject($"{ticker}: atr {(atr?.ToString("F2") ?? "n/a")} <= min {minAtr:F2}");
        decimal? averageRange = rules.MinAverageRangePercent is null && rules.MaxAverageRangePercent is null
            ? null
            : AverageRangePercent(window, priorBars[^1].Close);
        if (rules.MinAverageRangePercent is { } minRange && (averageRange is null || averageRange < minRange))
            return Reject($"{ticker}: average_range_pct {(averageRange?.ToString("F2") ?? "n/a")} < min {minRange:F2}");
        if (rules.MaxAverageRangePercent is { } maxRange && (averageRange is null || averageRange > maxRange))
            return Reject($"{ticker}: average_range_pct {(averageRange?.ToString("F2") ?? "n/a")} > max {maxRange:F2}");
        if (rules.RequirePriceAboveSma200 && !IsAboveSma(priorBars, 200))
            return Reject($"{ticker}: price_not_above_sma200");
        if (rules.RequireStage2Template && !IsStage2Template(priorBars))
            return Reject($"{ticker}: stage2_trend_template_failed");
        return new(true, new(ticker, price.Value, averageShareVolume, averageDollarVolume, atr, priorBars.Count, averageRange), null);
    }

    /// <summary>Returns true when the latest completed T-1 close sits strictly above its simple moving average over <paramref name="period"/> sessions.</summary>
    public static bool IsAboveSma(IReadOnlyList<OhlcvBar> priorBars, int period)
    {
        if (priorBars.Count < period) return false;
        var sma = SimpleAverageClose(priorBars, priorBars.Count - period, period);
        return sma > 0m && priorBars[^1].Close > sma;
    }

    /// <summary>
    /// Evaluates Minervini's Stage-2 Trend Template strictly on completed T-1 split-adjusted daily bars:
    /// Close &gt; SMA50 &gt; SMA150 &gt; SMA200, SMA200 strictly higher than 20 sessions ago, Close &gt;= 1.30x 52-week low,
    /// and Close &gt;= 0.75x 52-week high (within 25% of 52-week high).
    /// </summary>
    public static bool IsStage2Template(IReadOnlyList<OhlcvBar> priorBars)
    {
        const int lookback52w = 252;
        if (priorBars.Count < lookback52w) return false;
        var close = priorBars[^1].Close;
        if (close <= 0m) return false;
        var sma50 = SimpleAverageClose(priorBars, priorBars.Count - 50, 50);
        var sma150 = SimpleAverageClose(priorBars, priorBars.Count - 150, 150);
        var sma200 = SimpleAverageClose(priorBars, priorBars.Count - 200, 200);
        var sma200TwentyAgo = SimpleAverageClose(priorBars, priorBars.Count - 220, 200);
        if (!(close > sma50 && sma50 > sma150 && sma150 > sma200 && sma200 > sma200TwentyAgo))
            return false;

        var start52w = priorBars.Count - lookback52w;
        var high52w = decimal.MinValue;
        var low52w = decimal.MaxValue;
        for (var i = start52w; i < priorBars.Count; i++)
        {
            if (priorBars[i].High > high52w) high52w = priorBars[i].High;
            if (priorBars[i].Low > 0m && priorBars[i].Low < low52w) low52w = priorBars[i].Low;
        }
        if (high52w <= 0m || low52w == decimal.MaxValue) return false;
        return close >= low52w * 1.30m && close >= high52w * 0.75m;
    }

    // Computes exact decimal arithmetic mean of Close over [startIndex, startIndex + count).
    private static decimal SimpleAverageClose(IReadOnlyList<OhlcvBar> bars, int startIndex, int count)
    {
        decimal sum = 0m;
        for (var i = startIndex; i < startIndex + count; i++) sum += bars[i].Close;
        return sum / count;
    }

    // ADR%: the average daily range, mean(high - low) over the window, divided by the latest completed close x 100 (the
    // user's definition, 18 Nov 2026). ATR differs by also counting overnight gaps; it stays the stop measure. Null when
    // the latest close is not positive.
    private static decimal? AverageRangePercent(IReadOnlyList<OhlcvBar> window, decimal latestClose) =>
        latestClose <= 0m ? null : window.Average(bar => bar.High - bar.Low) / latestClose * 100m;

    // Wilder ATR from the standard indicator library over every supplied completed session.
    private static decimal? Atr(IReadOnlyList<OhlcvBar> bars, int period)
    {
        if (bars.Count <= period) return null;
        var quotes = bars.Select(bar => new Quote
        {
            Date = bar.Timestamp.UtcDateTime, Open = bar.Open, High = bar.High, Low = bar.Low, Close = bar.Close, Volume = bar.Volume
        });
        return quotes.GetAtr(period).LastOrDefault()?.Atr is { } value ? (decimal)value : null;
    }

    private static DailyScreenResult Reject(string reason) => new(false, null, reason);
}

/// <summary>A split or reverse split: one old share becomes <see cref="Ratio"/> new shares from <see cref="ExDate"/>.</summary>
public sealed record ShareSplit(DateOnly ExDate, decimal Ratio);

/// <summary>Puts earlier sessions on the share basis in force on the decision date, using only splits already effective then.</summary>
public static class SplitBasis
{
    public static IReadOnlyList<OhlcvBar> AsOf(IReadOnlyList<OhlcvBar> bars, IReadOnlyList<ShareSplit> splits, DateOnly decisionDate)
    {
        var effective = splits.Where(split => split.ExDate <= decisionDate && split.Ratio > 0m && split.Ratio != 1m).ToArray();
        if (effective.Length == 0) return bars;
        return bars.Select(bar =>
        {
            var date = DateOnly.FromDateTime(bar.Timestamp.UtcDateTime);
            var ratio = effective.Where(split => split.ExDate > date).Aggregate(1m, (total, split) => total * split.Ratio);
            return ratio == 1m ? bar : bar with
            {
                Open = bar.Open / ratio, High = bar.High / ratio, Low = bar.Low / ratio, Close = bar.Close / ratio,
                Volume = bar.Volume * ratio
            };
        }).ToArray();
    }
}
