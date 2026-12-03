using TradingFlow.Domain.Market;

namespace TradingFlow.Engine.Abstractions;

public enum RollingCandleAddResult { Added, Duplicate, Conflict }

/// <summary>Run-owned storage for execution-only source bars; implementations accept concurrent canonical events and retain only bounded read windows.</summary>
public interface IRollingCandleSeriesStore
{
    // Admit one canonical source row; equal retries are idempotent and conflicting revisions invalidate the source ticker.
    RollingCandleAddResult Add(OhlcvBar bar, CancellationToken cancellationToken);
    // Freeze one sorted series after ingestion; it must remain readable without materializing its full bar history.
    IReadOnlyList<OhlcvBar> OpenSeries(string ticker, string timeframe, CancellationToken cancellationToken);
}

/// <summary>Marks an immutable logical series whose records are loaded from bounded disk windows rather than retained as one array.</summary>
public interface IWindowedCandleSeries : IReadOnlyList<OhlcvBar> { }

/// <summary>Immutable source ordinals and exact interval lookup, without another materialized execution index.</summary>
public interface IIndexedCandleSeries : IWindowedCandleSeries
{
    // Resolve an exact source start; an absent interval remains absent.
    bool TryGetBar(DateTimeOffset timestamp, out OhlcvBar bar);
    // Return the first ordinal at or after a timestamp, or Count when none remains; read only indexed timestamp metadata.
    int LowerBoundTimestamp(DateTimeOffset timestamp);
}

/// <summary>Exact source availability metadata, readable without deserializing candle prices or indicators.</summary>
public interface ICandleAvailabilitySeries
{
    // Indexed metadata supports bounded setup-window searches without allocating a complete execution-clock array.
    IReadOnlyList<DateTimeOffset> AvailabilityClocks { get; }
    // Return completion/receipt instants clamped to the preceding source dependency, in canonical source order.
    IEnumerable<DateTimeOffset> ReadAvailability(CancellationToken cancellationToken);
}
