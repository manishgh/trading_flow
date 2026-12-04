using System.Collections;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Market;

namespace TradingFlow.Backtesting;

/// <summary>
/// Direct bounded k-way chronological view over canonical rolling candle series.
/// Eliminates the duplicate execution-*.db SQLite spool while preserving exact timeline ordering,
/// monotonic-receipt checks, frame-filtered scans, and O(1) data-quality metadata.
/// </summary>
internal sealed class RollingExecutionMarketView
    : IReadOnlyCollection<OhlcvBar>, IExecutionMarketTimeIndex, IIntradayMarketBarLookup
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private readonly Slice[] slices;
    private readonly Dictionary<(string Symbol, string Frame), Slice> byKey;
    private readonly Dictionary<string, Slice> dailyBySymbol;
    private readonly DateTimeOffset windowStartUtc;
    private readonly DateTimeOffset windowEndUtc;
    private readonly string lookupTimeframe;

    public int Count { get; }
    internal int InvalidOhlc { get; }
    internal int NegativeVolume { get; }
    internal int ZeroVolume { get; }
    public IReadOnlyDictionary<(string Symbol, DateTimeOffset Start), string> WindowKinds { get; } =
        new Dictionary<(string Symbol, DateTimeOffset Start), string>();

    private RollingExecutionMarketView(
        Slice[] slices,
        DateTimeOffset windowStartUtc,
        DateTimeOffset windowEndUtc,
        string lookupTimeframe,
        int invalidOhlc,
        int negativeVolume,
        int zeroVolume)
    {
        this.slices = slices;
        this.windowStartUtc = windowStartUtc;
        this.windowEndUtc = windowEndUtc;
        this.lookupTimeframe = lookupTimeframe;
        InvalidOhlc = invalidOhlc;
        NegativeVolume = negativeVolume;
        ZeroVolume = zeroVolume;
        Count = checked(slices.Sum(slice => slice.End - slice.First));
        byKey = slices.ToDictionary(slice => (slice.Symbol, slice.Frame));
        dailyBySymbol = slices
            .Where(slice => slice.Frame == "1d" && slice.End > slice.First)
            .ToDictionary(slice => slice.Symbol, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Attempts to borrow all series in <paramref name="sources"/> directly without creating a second SQLite copy.
    /// Returns null if any non-empty series does not expose indexed window metadata so callers fall back safely.
    /// </summary>
    public static RollingExecutionMarketView? TryBorrow(
        IEnumerable<(string Ticker, IReadOnlyDictionary<string, IReadOnlyList<OhlcvBar>> BarsByTimeframe)> sources,
        DateTimeOffset windowStartUtc,
        DateTimeOffset windowEndUtc,
        CancellationToken cancellationToken,
        bool requireMonotonicReceipts = true,
        string lookupTimeframe = "5m")
    {
        var slices = new List<Slice>();
        var totalInvalid = 0;
        var totalNegative = 0;
        var totalZero = 0;
        var order = 0;

        foreach (var (ticker, frames) in sources)
        {
            var normalizedSymbol = ticker.Trim().ToUpperInvariant();
            foreach (var (timeframe, series) in frames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (series.Count == 0) continue;
                if (series is not IIndexedCandleSeries indexed) return null;

                var normalizedFrame = timeframe.Trim().ToLowerInvariant();
                var duration = TimeframeParser.Parse(normalizedFrame);
                var first = indexed.LowerBoundTimestamp(windowStartUtc);
                var end = windowEndUtc == DateTimeOffset.MaxValue
                    ? indexed.Count
                    : indexed.LowerBoundTimestamp(windowEndUtc.AddTicks(1));
                if (end < first) end = first;
                if (end == first) continue;

                if (indexed is ICandleQualitySummarySeries quality)
                {
                    var nonMonotonic = quality.HasNonMonotonicReceipts(windowStartUtc, windowEndUtc);
                    if (nonMonotonic)
                    {
                        if (requireMonotonicReceipts)
                        {
                            throw new InvalidDataException("Execution candles become available out of event-time order.");
                        }
                        // Fall back to ExecutionCandleSpool when non-monotonic receipts are explicitly permitted so SQL timeline_order sorts them.
                        return null;
                    }

                    var counts = quality.CountQuality(windowStartUtc, windowEndUtc);
                    totalInvalid = checked(totalInvalid + counts.InvalidOhlc);
                    totalNegative = checked(totalNegative + counts.NegativeVolume);
                    totalZero = checked(totalZero + counts.ZeroVolume);
                }
                else
                {
                    var prevAvailable = DateTimeOffset.MinValue;
                    for (var i = first; i < end; i++)
                    {
                        var bar = indexed[i];
                        var available = ComputeAvailability(bar, duration);
                        if (available < prevAvailable)
                        {
                            if (requireMonotonicReceipts)
                            {
                                throw new InvalidDataException("Execution candles become available out of event-time order.");
                            }
                            return null;
                        }
                        prevAvailable = available;
                        if (BacktestValidator.IsInvalidOhlc(bar)) totalInvalid++;
                        if (bar.Volume < 0) totalNegative++;
                        if (bar.Volume == 0) totalZero++;
                    }
                }

                slices.Add(new Slice(normalizedSymbol, normalizedFrame, duration, indexed, first, end, order++));
            }
        }

        return new RollingExecutionMarketView(
            slices.ToArray(),
            windowStartUtc,
            windowEndUtc,
            lookupTimeframe.Trim().ToLowerInvariant(),
            totalInvalid,
            totalNegative,
            totalZero);
    }

    // Checks exact bar existence inside the evaluation window via indexed lookup without deserializing unrelated rows.
    public bool ContainsBar(string symbol, string timeframe, DateTimeOffset startUtc)
    {
        if (startUtc < windowStartUtc || startUtc > windowEndUtc) return false;
        var key = (symbol.Trim().ToUpperInvariant(), timeframe.Trim().ToLowerInvariant());
        return byKey.TryGetValue(key, out var slice) && slice.Series.TryGetBar(startUtc, out _);
    }

    // Only canonical deduplicated pipeline series enter this view.
    public bool HasDuplicateBar(string symbol, string timeframe, DateTimeOffset startUtc) => false;

    // Resolves the last daily New York session date on or before finalSession per ticker using binary search.
    public IReadOnlyDictionary<string, DateOnly> LastDailySessionsThrough(DateOnly finalSession)
    {
        var result = new Dictionary<string, DateOnly>(StringComparer.OrdinalIgnoreCase);
        foreach (var (symbol, slice) in dailyBySymbol)
        {
            var low = slice.First;
            var high = slice.End - 1;
            DateOnly? best = null;
            while (low <= high)
            {
                var mid = low + ((high - low) >> 1);
                var session = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(slice.Series[mid].Timestamp, NewYork).DateTime);
                if (session <= finalSession)
                {
                    best = session;
                    low = mid + 1;
                }
                else
                {
                    high = mid - 1;
                }
            }

            if (best is { } found)
            {
                result.Add(symbol, found);
            }
        }

        return result;
    }

    // Opens a forward-only k-way min-heap cursor ordered identically to ExecutionCandleSpool: (available, start, symbol, duration, seq).
    public IExecutionTimelineCursor OpenTimeline() => new KWayTimelineCursor(slices);

    // Reads only slices whose timeframe is in frames, avoiding 5m reads for daily reporting and ledgers.
    internal IEnumerable<OhlcvBar> ReadFrames(IReadOnlySet<string> frames)
    {
        foreach (var slice in slices)
        {
            if (!frames.Contains(slice.Frame)) continue;
            for (var i = slice.First; i < slice.End; i++)
            {
                yield return slice.Series[i];
            }
        }
    }

    public OhlcvBar this[(string Symbol, DateTimeOffset Time) key] => TryGetValue(key, out var bar)
        ? bar
        : throw new KeyNotFoundException("The requested execution interval is absent from its rolling source view.");

    // Resolves an exact interval for lookupTimeframe within the evaluation window.
    public bool TryGetValue((string Symbol, DateTimeOffset Time) key, out OhlcvBar bar)
    {
        if (key.Time >= windowStartUtc && key.Time <= windowEndUtc &&
            byKey.TryGetValue((key.Symbol.Trim().ToUpperInvariant(), lookupTimeframe), out var slice))
        {
            return slice.Series.TryGetBar(key.Time, out bar);
        }

        bar = null!;
        return false;
    }

    public OhlcvBar? GetValueOrDefault((string Symbol, DateTimeOffset Time) key) =>
        TryGetValue(key, out var bar) ? bar : null;

    // Enumerates all in-window bars in original ticker/timeframe insertion order.
    public IEnumerator<OhlcvBar> GetEnumerator()
    {
        foreach (var slice in slices)
        {
            for (var i = slice.First; i < slice.End; i++)
            {
                yield return slice.Series[i];
            }
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // Computes canonical bar availability matching ExecutionCandleSpool: max(bar.KnownAtUtc, barEnd).
    private static DateTimeOffset ComputeAvailability(OhlcvBar bar, TimeSpan duration)
    {
        var end = bar.Timestamp.Add(duration);
        return bar.KnownAtUtc is { } known && known > end ? known : end;
    }

    private sealed record Slice(
        string Symbol,
        string Frame,
        TimeSpan Duration,
        IIndexedCandleSeries Series,
        int First,
        int End,
        int InsertionOrder);

    private readonly record struct TimelineOrderKey(
        long AvailableTicks,
        long StartTicks,
        string Symbol,
        long DurationTicks,
        int SliceOrder,
        int BarIndex) : IComparable<TimelineOrderKey>
    {
        public int CompareTo(TimelineOrderKey other)
        {
            var c = AvailableTicks.CompareTo(other.AvailableTicks);
            if (c != 0) return c;
            c = StartTicks.CompareTo(other.StartTicks);
            if (c != 0) return c;
            c = StringComparer.Ordinal.Compare(Symbol, other.Symbol);
            if (c != 0) return c;
            c = DurationTicks.CompareTo(other.DurationTicks);
            if (c != 0) return c;
            c = SliceOrder.CompareTo(other.SliceOrder);
            if (c != 0) return c;
            return BarIndex.CompareTo(other.BarIndex);
        }
    }

    private sealed class SliceState
    {
        public SliceState(Slice slice)
        {
            Slice = slice;
            Index = slice.First;
        }

        public Slice Slice { get; }
        public int Index { get; set; }
        public ExecutionTimelineBar? Current { get; set; }
    }

    // Bounded k-way merge cursor holding at most one bar per active (symbol, timeframe) slice.
    private sealed class KWayTimelineCursor : IExecutionTimelineCursor
    {
        private readonly PriorityQueue<SliceState, TimelineOrderKey> heap = new();
        private bool disposed;

        public KWayTimelineCursor(Slice[] slices)
        {
            foreach (var slice in slices)
            {
                if (slice.First >= slice.End) continue;
                var state = new SliceState(slice);
                LoadAndEnqueue(state);
            }
        }

        // Peeks at the next earliest-available bar without advancing the merge heap.
        public bool TryPeek(out ExecutionTimelineBar bar)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (heap.TryPeek(out var state, out _) && state.Current is not null)
            {
                bar = state.Current;
                return true;
            }

            bar = null!;
            return false;
        }

        // Consumes the current head bar and refills its source slice with the next bar if present.
        public void MoveNext()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!heap.TryDequeue(out var state, out _)) return;
            state.Index++;
            if (state.Index < state.Slice.End)
            {
                LoadAndEnqueue(state);
            }
            else
            {
                state.Current = null;
            }
        }

        // Advances every slice with availability <= availableAtUtc using indexed availability binary search when exposed.
        public void SkipThrough(DateTimeOffset availableAtUtc)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            while (heap.TryPeek(out var state, out var key) && key.AvailableTicks <= availableAtUtc.UtcTicks)
            {
                heap.Dequeue();
                var nextIndex = FindFirstIndexAfterAvailability(state.Slice, state.Index + 1, availableAtUtc);
                state.Index = nextIndex;
                if (state.Index < state.Slice.End)
                {
                    LoadAndEnqueue(state);
                }
                else
                {
                    state.Current = null;
                }
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            heap.Clear();
        }

        // Loads the bar at state.Index and pushes it onto the priority queue with exact tie-break ordering.
        private void LoadAndEnqueue(SliceState state)
        {
            var bar = state.Slice.Series[state.Index];
            var start = bar.Timestamp;
            var end = start.Add(state.Slice.Duration);
            var available = bar.KnownAtUtc is { } known && known > end ? known : end;
            state.Current = new ExecutionTimelineBar(bar, start, end, available);
            heap.Enqueue(state, new TimelineOrderKey(
                available.UtcTicks,
                start.UtcTicks,
                state.Slice.Symbol,
                state.Slice.Duration.Ticks,
                state.Slice.InsertionOrder,
                state.Index));
        }

        // Uses metadata availability binary search when available so skipping quiet periods avoids deserializing skipped bars.
        private static int FindFirstIndexAfterAvailability(Slice slice, int startIndex, DateTimeOffset availableAtUtc)
        {
            if (startIndex >= slice.End) return slice.End;
            if (slice.Series is ICandleAvailabilitySeries availability)
            {
                var clocks = availability.AvailabilityClocks;
                var low = startIndex;
                var high = slice.End;
                while (low < high)
                {
                    var mid = low + ((high - low) >> 1);
                    if (clocks[mid] <= availableAtUtc) low = mid + 1;
                    else high = mid;
                }
                return low;
            }

            var index = startIndex;
            while (index < slice.End)
            {
                var bar = slice.Series[index];
                if (ComputeAvailability(bar, slice.Duration) > availableAtUtc) break;
                index++;
            }
            return index;
        }
    }
}
