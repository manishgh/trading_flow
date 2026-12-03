using TradingFlow.Domain.Market;

namespace TradingFlow.Engine.Pipeline;

public sealed record CandleFanoutSeries(string Ticker, string Timeframe, IEnumerable<OhlcvBar> Bars);
public sealed record CandleFanoutSubscription(string Timeframe, string IndicatorKey,
    Func<CandleFanoutFrame, CancellationToken, ValueTask> OnClose);
public sealed record CandleFanoutFrame(OhlcvBar Candle, DateTimeOffset AvailableAtUtc, IndicatorSnapshot? Indicators);
public sealed record CandleAvailabilitySeries(string Ticker, string Timeframe, IEnumerable<DateTimeOffset> Instants);

/// <summary>Merges verified single-version streams, sharing each calculation and waiting for every subscriber before advancing.</summary>
public static class CandleCloseFanout
{
    // Merge exact per-source availability metadata with one lookahead; barriers do not deserialize or evaluate candle prices.
    public static async Task RunAvailabilityClocksAsync(IEnumerable<CandleAvailabilitySeries> series,
        Func<DateTimeOffset, CancellationToken, ValueTask> onClockClosed,
        Func<DateTimeOffset, CancellationToken, ValueTask>? beforeClockOpened, CancellationToken cancellationToken)
    {
        var queue = new PriorityQueue<AvailabilityCursor, (long At, int Rank)>();
        var cursors = new List<AvailabilityCursor>();
        var identities = new HashSet<(string, string)>();
        DateTimeOffset? clock = null;
        try
        {
            foreach (var source in series.OrderBy(item => item.Ticker, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(item => item.Timeframe, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!identities.Add((source.Ticker.ToUpperInvariant(), source.Timeframe.ToLowerInvariant())))
                    throw new InvalidDataException("A candle clock can have only one source per symbol and timeframe.");
                var cursor = new AvailabilityCursor(source.Instants.GetEnumerator(), cursors.Count);
                cursors.Add(cursor);
                cursor.Advance(queue);
            }
            while (queue.TryDequeue(out var cursor, out _))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (clock != cursor.At)
                {
                    if (clock is { } previous) await onClockClosed(previous, cancellationToken);
                    if (beforeClockOpened is not null) await beforeClockOpened(cursor.At, cancellationToken);
                    clock = cursor.At;
                }
                cursor.Advance(queue);
            }
            if (clock is { } last) await onClockClosed(last, cancellationToken);
        }
        finally
        {
            foreach (var cursor in cursors) cursor.Dispose();
        }
    }

    // The clock barrier lets a book decide after all symbols observable at that instant have been projected.
    public static async Task RunAsync(IEnumerable<CandleFanoutSeries> series, IEnumerable<CandleFanoutSubscription> subscribers,
        Func<string, OhlcvBar, IndicatorSnapshot?> calculate, Func<OhlcvBar, DateTimeOffset> availableAt,
        Func<DateTimeOffset, CancellationToken, ValueTask>? onClockClosed, CancellationToken cancellationToken,
        Func<DateTimeOffset, CancellationToken, ValueTask>? beforeClockOpened = null)
    {
        var routes = subscribers.GroupBy(s => s.Timeframe, StringComparer.OrdinalIgnoreCase).ToDictionary(
            g => g.Key, g => g.GroupBy(s => s.IndicatorKey, StringComparer.Ordinal)
                .Select(group => (Key: group.Key, Listeners: group.ToArray())).ToArray(), StringComparer.OrdinalIgnoreCase);
        var queue = new PriorityQueue<Cursor, (long Available, long Start, int Series)>();
        var cursors = new List<Cursor>();
        var keys = new HashSet<(string, string)>();
        DateTimeOffset? clock = null;
        try
        {
            foreach (var source in series.OrderBy(s => s.Ticker, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(s => s.Timeframe, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!routes.ContainsKey(source.Timeframe)) continue;
                if (!keys.Add((source.Ticker.ToUpperInvariant(), source.Timeframe.ToLowerInvariant())))
                    throw new InvalidDataException("A candle series can have only one source per symbol and timeframe.");
                var cursor = new Cursor(source, cursors.Count);
                cursors.Add(cursor);
                cursor.Advance(queue, availableAt);
            }
            while (queue.TryDequeue(out var cursor, out _))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (clock != cursor.Available)
                {
                    if (clock is { } previous && onClockClosed is not null)
                        await onClockClosed(previous, cancellationToken);
                    // Calendar timers between source instants run before any observation from the next instant is projected.
                    if (beforeClockOpened is not null) await beforeClockOpened(cursor.Available, cancellationToken);
                }
                clock = cursor.Available;
                var candle = cursor.Bar;
                foreach (var route in routes[candle.Timeframe])
                {
                    var frame = new CandleFanoutFrame(candle, cursor.Available, calculate(route.Key, candle));
                    foreach (var listener in route.Listeners)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await listener.OnClose(frame, cancellationToken);
                    }
                }
                cursor.Advance(queue, availableAt);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (clock is { } last && onClockClosed is not null) await onClockClosed(last, cancellationToken);
        }
        finally
        {
            foreach (var cursor in cursors) cursor.Dispose();
        }
    }

    private sealed class Cursor(CandleFanoutSeries source, int rank) : IDisposable
    {
        private readonly IEnumerator<OhlcvBar> reader = source.Bars.GetEnumerator();
        private DateTimeOffset? previousStart;
        public OhlcvBar Bar { get; private set; } = null!;
        public DateTimeOffset Available { get; private set; }

        // One lookahead per stream suffices because both bar starts and availability are ordered in the verified projection.
        public void Advance(PriorityQueue<Cursor, (long, long, int)> queue, Func<OhlcvBar, DateTimeOffset> availableAt)
        {
            if (!reader.MoveNext()) return;
            var bar = reader.Current;
            var known = availableAt(bar).ToUniversalTime();
            if (!String.Equals(source.Ticker, bar.Ticker, StringComparison.OrdinalIgnoreCase) ||
                !String.Equals(source.Timeframe, bar.Timeframe, StringComparison.OrdinalIgnoreCase) ||
                known < bar.Timestamp || (bar.KnownAtUtc is { } receipt && known < receipt) ||
                (previousStart.HasValue && (bar.Timestamp <= previousStart.Value || known < Available)))
                throw new InvalidDataException($"Invalid or unordered verified candle series {source.Ticker}/{source.Timeframe} at {bar.Timestamp:O}.");
            previousStart = bar.Timestamp;
            Available = known;
            Bar = bar;
            queue.Enqueue(this, (known.UtcTicks, bar.Timestamp.UtcTicks, rank));
        }

        // Release the source even if a consumer failed before the stream ended.
        public void Dispose() => reader.Dispose();
    }

    private sealed class AvailabilityCursor(IEnumerator<DateTimeOffset> source, int rank) : IDisposable
    {
        private DateTimeOffset? previous;
        public DateTimeOffset At { get; private set; }

        // Source dependency clamping guarantees nondecreasing metadata; equal receipts intentionally share one barrier.
        public void Advance(PriorityQueue<AvailabilityCursor, (long At, int Rank)> queue)
        {
            if (!source.MoveNext()) return;
            At = source.Current.ToUniversalTime();
            if (previous is { } earlier && At < earlier)
                throw new InvalidDataException("Canonical candle availability metadata moved backwards.");
            previous = At;
            queue.Enqueue(this, (At.UtcTicks, rank));
        }

        // Release a metadata cursor even when a strategy or source fails between instants.
        public void Dispose() => source.Dispose();
    }
}
