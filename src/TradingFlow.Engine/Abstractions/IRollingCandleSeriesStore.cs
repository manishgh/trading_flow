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

/// <summary>Precomputed OHLC and volume quality counts for a canonical bar range without re-deserializing bar payloads.</summary>
public readonly record struct CandleQualityCounts(int TotalBars, int InvalidOhlc, int NegativeVolume, int ZeroVolume);

/// <summary>Metadata-only quality and receipt-monotonicity queries over an admitted rolling candle series.</summary>
public interface ICandleQualitySummarySeries
{
    // Counts total, invalid-OHLC, negative-volume, and zero-volume bars within [startUtc, endUtc] using indexed admission flags.
    CandleQualityCounts CountQuality(DateTimeOffset startUtc, DateTimeOffset endUtc);
    // Returns true when any bar in [startUtc, endUtc] becomes available earlier than a preceding bar in the same series.
    bool HasNonMonotonicReceipts(DateTimeOffset startUtc, DateTimeOffset endUtc);
}

/// <summary>Marks a canonical disk-backed snapshot series that is strictly 1-to-1 aligned with its canonical bar series and monotonic availability clocks.</summary>
public interface ICanonicalAlignedSnapshotSeries { }
