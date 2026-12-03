using System.Collections;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;

namespace TradingFlow.Backtesting;

/// <summary>Borrow canonical immutable source series for exact ORB lookup and reporting ranges without another candle copy.</summary>
internal sealed class IntradayMarketSeriesView : IReadOnlyCollection<OhlcvBar>, IIntradayMarketBarLookup
{
    private readonly Slice[] slices;
    private readonly Dictionary<string, Slice> bySymbol;
    private readonly DateTimeOffset? firstTimestamp;
    private readonly DateTimeOffset? lastTimestamp;
    public int Count { get; }

    // Preserve the original ticker-series insertion order, including within-ticker source ordinals, for existing report consumers.
    private IntradayMarketSeriesView(Slice[] slices, DateTimeOffset? firstTimestamp = null, DateTimeOffset? lastTimestamp = null)
    {
        this.slices = slices;
        this.firstTimestamp = firstTimestamp;
        this.lastTimestamp = lastTimestamp;
        bySymbol = slices.ToDictionary(slice => slice.Symbol, StringComparer.OrdinalIgnoreCase);
        Count = checked(slices.Sum(slice => slice.End - slice.First));
    }

    // Unverified in-memory prepared callers retain the original array/reference adapter; canonical empty series need no lookup handle.
    public static IntradayMarketSeriesView? TryBorrow(IEnumerable<KeyValuePair<string, IReadOnlyList<OhlcvBar>>> sources)
    {
        var slices = new List<Slice>();
        foreach (var source in sources)
        {
            if (source.Value.Count == 0) continue;
            if (source.Value is not IIndexedCandleSeries indexed) return null;
            slices.Add(new(source.Key, indexed, 0, indexed.Count));
        }
        return new(slices.ToArray());
    }

    // Report exactly the old completed-evaluation predicate using metadata lower bounds, without inspecting or copying intervening prices.
    public IntradayMarketSeriesView CompletedRange(DateTimeOffset start, DateTimeOffset end, TimeSpan duration)
    {
        var latest = end.Subtract(duration);
        var selected = slices.Select(slice => slice with
        {
            First = Math.Max(slice.First, slice.Series.LowerBoundTimestamp(start)),
            End = Math.Min(slice.End, slice.Series.LowerBoundTimestamp(latest.AddTicks(1)))
        }).Select(slice => slice.End < slice.First ? slice with { End = slice.First } : slice).ToArray();
        return new(selected, start, latest);
    }

    // Ticker counts are source metadata; avoid a full selected-market scan for every ticker result.
    public int CountForTicker(string ticker) => bySymbol.TryGetValue(ticker, out var slice) && slice.Symbol == ticker
        ? slice.End - slice.First : 0;

    public OhlcvBar this[(string Symbol, DateTimeOffset Time) key] => TryGetValue(key, out var bar)
        ? bar : throw new KeyNotFoundException("The requested intraday source interval is absent.");

    // Keep the exact missing-interval and original receipt semantics; the shared book remains responsible for executable prices and times.
    public bool TryGetValue((string Symbol, DateTimeOffset Time) key, out OhlcvBar bar)
    {
        if (bySymbol.TryGetValue(key.Symbol, out var slice) &&
            (firstTimestamp is null || key.Time >= firstTimestamp) && (lastTimestamp is null || key.Time <= lastTimestamp))
            return slice.Series.TryGetBar(key.Time, out bar);
        bar = null!;
        return false;
    }

    public OhlcvBar? GetValueOrDefault((string Symbol, DateTimeOffset Time) key) => TryGetValue(key, out var bar) ? bar : null;

    // Read only borrowed ordinal ranges in the same order that the former market and evaluation spools inserted their rows.
    public IEnumerator<OhlcvBar> GetEnumerator()
    {
        foreach (var slice in slices)
            for (var index = slice.First; index < slice.End; index++) yield return slice.Series[index];
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private sealed record Slice(string Symbol, IIndexedCandleSeries Series, int First, int End);
}
