using System.Collections;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;

namespace TradingFlow.Backtesting;

/// <summary>Borrow an immutable execution prefix or filtered ordinal projection without retaining a second history of records.</summary>
internal sealed class BacktestEvidenceWindow<T>(IReadOnlyList<T> source, int count, IReadOnlyList<int>? positions = null) : IReadOnlyList<T>
{
    public int Count => count;
    public T this[int index] => index >= 0 && index < count
        ? source[positions is null ? index : positions[index]] : throw new ArgumentOutOfRangeException(nameof(index));

    // Preserve source ordinal order while loading only the current record from the shared bounded projection.
    public IEnumerator<T> GetEnumerator()
    {
        for (var index = 0; index < count; index++) yield return this[index];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Preserves canonical ordering and exact availability when a timing adapter borrows selected source ordinals.</summary>
internal sealed class BacktestCanonicalCandleWindow : IWindowedCandleSeries, ICandleAvailabilitySeries
{
    private readonly BacktestEvidenceWindow<OhlcvBar> bars;
    public IReadOnlyList<DateTimeOffset> AvailabilityClocks { get; }

    // The caller admits only canonical disk series, so a filtered window can safely retain their immutable metadata contract.
    public BacktestCanonicalCandleWindow(IReadOnlyList<OhlcvBar> source, ICandleAvailabilitySeries metadata,
        int count, IReadOnlyList<int>? positions = null)
    {
        bars = new(source, count, positions);
        AvailabilityClocks = new BacktestEvidenceWindow<DateTimeOffset>(metadata.AvailabilityClocks, count, positions);
    }

    public int Count => bars.Count;
    public OhlcvBar this[int index] => bars[index];
    public IEnumerator<OhlcvBar> GetEnumerator() => bars.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // Use the original dependency clocks even when a regular-session view omits an earlier source observation.
    public IEnumerable<DateTimeOffset> ReadAvailability(CancellationToken cancellationToken)
    {
        foreach (var at in AvailabilityClocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return at;
        }
    }
}
