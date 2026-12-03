using System.Collections;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Indicators;

namespace TradingFlow.Backtesting;

// A session-indexed view over canonical candles retains only the declared lookback, independent of total source history.
internal sealed class IntradaySessionBarWindow : IReadOnlyDictionary<DateOnly, OhlcvBar[]>
{
    private readonly IReadOnlyList<OhlcvBar> bars;
    private readonly IReadOnlyDictionary<DateOnly, MarketSessionSchedule> schedules;
    private readonly TimeZoneInfo zone;
    private readonly int maximumSessions;
    private readonly Dictionary<DateOnly, OhlcvBar[]> cache = new();
    private readonly Queue<DateOnly> recent = new();
    private readonly DateOnly[] dates;
    public int PeakRetainedBars { get; private set; }

    // The source is immutable and timestamp-sorted; dates are calendar metadata, never per-candle identities.
    public IntradaySessionBarWindow(IReadOnlyList<OhlcvBar> bars,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule> schedules, TimeZoneInfo zone, int maximumSessions,
        IReadOnlySet<DateOnly>? required = null)
    {
        this.bars = bars;
        this.schedules = schedules;
        this.zone = zone;
        this.maximumSessions = Math.Max(2, maximumSessions);
        dates = schedules.Values.Where(session => session.IsTradingDay &&
                (required is null || required.Contains(session.TradeDate)) && HasBars(session.TradeDate))
            .Select(session => session.TradeDate).Order().ToArray();
    }

    public int Count => dates.Length;
    public IEnumerable<DateOnly> Keys => dates;
    public IEnumerable<OhlcvBar[]> Values => dates.Select(date => this[date]);
    public OhlcvBar[] this[DateOnly key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException();

    // Resolve a calendar session through binary search without scanning or materializing other sessions.
    public bool ContainsKey(DateOnly key) => schedules.TryGetValue(key, out var schedule) && schedule.IsTradingDay && HasBars(key);

    // Keep only fixed-count session arrays; callers may borrow the current/previous arrays during a single decision.
    public bool TryGetValue(DateOnly key, out OhlcvBar[] value)
    {
        if (cache.TryGetValue(key, out value!)) return true;
        if (!ContainsKey(key)) { value = null!; return false; }
        var session = schedules[key];
        var first = LowerBound(AtUtc(key, session.RegularOpen));
        var end = LowerBound(AtUtc(key, session.RegularClose));
        value = Enumerable.Range(first, end - first).Select(index => bars[index])
            .Where(bar => bar.Timestamp.AddMinutes(5) <= AtUtc(key, session.RegularClose)).ToArray();
        if (cache.Count == maximumSessions) cache.Remove(recent.Dequeue());
        cache.Add(key, value);
        recent.Enqueue(key);
        PeakRetainedBars = Math.Max(PeakRetainedBars, cache.Values.Sum(rows => rows.Length));
        return true;
    }

    // Check the first possible interval only; an empty session remains absent for the existing source coverage checks.
    private bool HasBars(DateOnly date)
    {
        var session = schedules[date];
        var first = LowerBound(AtUtc(date, session.RegularOpen));
        return first < bars.Count && bars[first].Timestamp.AddMinutes(5) <= AtUtc(date, session.RegularClose);
    }

    // Binary search only immutable candle timestamps, keeping observation and receipt clocks separate.
    private int LowerBound(DateTimeOffset timestamp)
    {
        var low = 0;
        var high = bars.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (bars[middle].Timestamp < timestamp) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    // Convert authoritative local calendar bounds to UTC, including daylight-saving and early-close sessions.
    private DateTimeOffset AtUtc(DateOnly date, TimeOnly time) =>
        new(TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(time, DateTimeKind.Unspecified), zone), TimeSpan.Zero);

    // Enumerate only one borrowed session at a time, preserving ordinary dictionary consumers.
    public IEnumerator<KeyValuePair<DateOnly, OhlcvBar[]>> GetEnumerator() =>
        dates.Select(date => new KeyValuePair<DateOnly, OhlcvBar[]>(date, this[date])).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
