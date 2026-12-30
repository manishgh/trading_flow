using System.Text.Json.Serialization;

namespace TradingFlow.Contracts.V1;

public sealed record ChartSeriesKey(string Symbol, string Interval, string SessionView, string Context = "auto", string Indicators = "");

public sealed record ChartWatchOptions(bool FormingPreview = false, string? AcceptanceCorrelation = null);

/// <summary>A display-only update on the live watch, outside every completed chart payload.</summary>
public sealed record ChartFormingCandle(
    string Status, string Feed = "sip", DateTimeOffset? StartUtc = null, DateTimeOffset? EndUtc = null,
    string? Segment = null, decimal? Open = null, decimal? High = null, decimal? Low = null,
    decimal? Close = null, decimal? EligibleVolume = null, string? LastEventAtUtc = null,
    DateTimeOffset? LastObservedAtUtc = null);

public sealed record ChartSeriesEvidence(
    string Provider,
    string Feed,
    string AdjustmentPolicy,
    string Coverage,
    DateTimeOffset? CoverageThroughUtc,
    DateTimeOffset? LastCompletedUtc,
    DateTimeOffset? LastSourceObservedUtc,
    string? SourceGeneration,
    bool Reconstructed,
    IReadOnlyList<string> Notes,
    IReadOnlyList<DateTimeOffset> BasisBreaks,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChartWeeklyPageEvidence? Weekly = null);

public sealed record ChartWeeklyPageEvidence(
    DateTimeOffset? EvaluatedFromUtc,
    string SourceRevision,
    bool Pending,
    IReadOnlyList<ChartWeeklyGap> Gaps);

public sealed record ChartWeeklyGap(DateOnly WeekOf, string Reason);

public sealed record ChartCandle(
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    DateOnly SessionDate,
    string Segment,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    decimal Volume,
    string SourceKind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? KnownAtUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RetrievedAtUtc,
    DateTimeOffset AvailableAtUtc,
    string CompletionState = "completed",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChartWeeklyCandleEvidence? Weekly = null);

public sealed record ChartWeeklyCandleEvidence(DateOnly LastSessionDate, IReadOnlyList<ChartWeeklyInputEvidence> Constituents);

public sealed record ChartWeeklyInputEvidence(
    DateOnly SessionDate,
    string SourceKind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? KnownAtUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RetrievedAtUtc);

public sealed record ChartZone(
    string Id,
    string Type,
    decimal Lower,
    decimal Upper,
    int PivotCount,
    string SourceTimeframe,
    DateTimeOffset FirstPivotUtc,
    DateTimeOffset LatestConfirmationUtc,
    DateTimeOffset EffectiveAtUtc,
    IReadOnlyList<DateOnly> SourceDates,
    bool IsPriceInBand,
    DateTimeOffset? UntilUtc = null,
    bool CurrentOnly = false);

public sealed record ChartLevelPoint(DateTimeOffset StartUtc, decimal Value, DateTimeOffset AvailableAtUtc);

public sealed record ChartLevel(
    string Key,
    string Label,
    decimal Value,
    decimal? DistancePct,
    DateTimeOffset EffectiveAtUtc,
    string SourceTimeframe,
    DateOnly? SourceDate = null,
    IReadOnlyList<ChartLevelPoint>? Points = null);

public sealed record ChartMarker(
    string Id,
    string Kind,
    DateTimeOffset EventAtUtc,
    DateTimeOffset? KnownAtUtc,
    string Title,
    string? Detail,
    string Source,
    string? Url = null,
    bool IsEstimate = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateOnly? WeeklySessionDate = null);

// Values are column-major and share the snapshot's bar indices. Availability runs are [index, count, UTC milliseconds].
public sealed record ChartIndicatorSeries(
    string Id,
    string SourceInterval,
    string SessionView,
    string AdjustmentPolicy,
    string FormulaVersion,
    string Parameters,
    DateTimeOffset? CutoffUtc,
    DateTimeOffset? AnchorUtc,
    string? SourceRevision,
    bool Reconstructed,
    DateTimeOffset? AvailableAtUtc,
    string Status,
    string? Reason,
    IReadOnlyList<string> Columns,
    IReadOnlyList<double?[]> Samples,
    IReadOnlyList<int> SegmentStarts,
    IReadOnlyList<long[]> AvailabilityRuns,
    int? SeedObservations = null,
    int? WarmupObservations = null,
    IReadOnlyList<DateTimeOffset?>? SegmentAnchorsUtc = null,
    int? BaselineSessions = null,
    int? BaselineSampleCount = null);

/// <summary>
/// VWAP and volume by price of one regular session, calculated from its one-minute candles up to ThroughUtc. Rows start at LowestPrice and rise by RowSize.
/// RowBuyVolumes is the part of each row traded in rising minutes and half of that in unchanged ones, the usual estimate of buying; the rest of the row counts as selling.
/// Rows FirstValueRow to LastValueRow hold 70% of the volume around the point of control.
/// VwapMinutes gives, for each VWAP price, the minutes from the open to the end of its candle; daily and weekly charts get only the last value.
/// </summary>
public sealed record ChartSessionVolume(
    DateOnly SessionDate,
    DateTimeOffset OpenUtc,
    DateTimeOffset ThroughUtc,
    bool IsComplete,
    decimal Vwap,
    decimal PointOfControl,
    decimal LowestPrice,
    decimal RowSize,
    IReadOnlyList<long> RowVolumes,
    IReadOnlyList<long> RowBuyVolumes,
    int FirstValueRow,
    int LastValueRow,
    IReadOnlyList<int> VwapMinutes,
    IReadOnlyList<decimal> VwapPrices);

public sealed record ChartSeriesSnapshot(
    ChartSeriesKey SeriesKey,
    DateTimeOffset AsOfUtc,
    string Status,
    string? Reason,
    ChartSeriesEvidence Evidence,
    IReadOnlyList<ChartCandle> Bars,
    IReadOnlyList<ChartZone> Zones,
    IReadOnlyList<ChartLevel> Levels,
    IReadOnlyList<ChartMarker> Markers,
    int ContractVersion = 2,
    string? Epoch = null,
    long Sequence = 0,
    string? HistoryCursor = null,
    IReadOnlyList<ChartIndicatorSeries>? Indicators = null,
    IReadOnlyList<ChartSessionVolume>? SessionVolumes = null);
