using TradingFlow.Domain.Market;

namespace TradingFlow.Engine.Indicators;

/// <summary>ATR, directional movement and exact decimal range statistics from one completed transition.</summary>
internal sealed class PriceRangeIndicators
{
    private const int Period = 14;
    private readonly decimal[] window = new decimal[Period];
    private int transitions;
    private double atr, trueRangeSum, positiveSum, negativeSum, initialDx;
    private double adx = double.NaN;
    public double? Atr => transitions >= Period ? atr : null;
    public double? Adx { get; private set; }
    public decimal? Median { get; private set; }
    public decimal? Maximum { get; private set; }

    // Preserve decimal arithmetic for the project's MTR and double arithmetic for the library indicators.
    public void Add(OhlcvBar bar, OhlcvBar previous)
    {
        var high = (double)bar.High;
        var low = (double)bar.Low;
        var previousClose = (double)previous.Close;
        var tr = Math.Max(high - low, Math.Max(Math.Abs(high - previousClose), Math.Abs(low - previousClose)));
        var rise = high - (double)previous.High;
        var fall = (double)previous.Low - low;
        var positive = rise > fall ? Math.Max(0, rise) : 0;
        var negative = fall > rise ? Math.Max(0, fall) : 0;
        window[transitions % Period] = Math.Max(bar.High - bar.Low,
            Math.Max(Math.Abs(bar.High - previous.Close), Math.Abs(bar.Low - previous.Close)));
        transitions++;
        if (transitions <= Period)
        {
            trueRangeSum += tr;
            positiveSum += positive;
            negativeSum += negative;
            if (transitions < Period) return;
            atr = trueRangeSum / Period;
        }
        else
        {
            atr = (atr * (Period - 1) + tr) / Period;
            trueRangeSum = trueRangeSum - trueRangeSum / Period + tr;
            positiveSum = positiveSum - positiveSum / Period + positive;
            negativeSum = negativeSum - negativeSum / Period + negative;
        }
        Span<decimal> sorted = stackalloc decimal[Period];
        window.CopyTo(sorted);
        sorted.Sort();
        Median = (sorted[6] + sorted[7]) / 2m;
        Maximum = sorted[^1];
        Adx = DirectionalIndex();
    }

    // Skip a zero-range observation exactly as the reference ADX implementation does.
    private double? DirectionalIndex()
    {
        if (trueRangeSum == 0) return null;
        var plus = 100 * positiveSum / trueRangeSum;
        var minus = 100 * negativeSum / trueRangeSum;
        var dx = plus == minus ? 0 : 100 * Math.Abs(plus - minus) / (plus + minus);
        if (transitions < 2 * Period)
        {
            initialDx += dx;
            if (transitions < 2 * Period - 1) return null;
            return adx = initialDx / Period;
        }
        return adx = (adx * (Period - 1) + dx) / Period;
    }
}
