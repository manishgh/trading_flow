namespace TradingFlow.Finviz;

/// <summary>
/// One stock row from Finviz Elite's custom broad liquid snapshot export (v=152).
/// Used strictly as a broad superset pre-filter and broad-market T-1 breadth observation;
/// final strategy rules are always re-verified on authoritative Alpaca SIP bars.
/// </summary>
public sealed record FinvizBroadSnapshotRow(
    string Ticker,
    string? Company = null,
    string? Sector = null,
    decimal? MarketCapMillions = null,
    decimal? Price = null,
    decimal? Volume = null,
    decimal? AverageVolumeShares = null,
    decimal? RelativeVolume = null,
    decimal? Atr = null,
    decimal? VolatilityWeekPct = null,
    decimal? VolatilityMonthPct = null,
    decimal? Sma20Pct = null,
    decimal? Sma50Pct = null,
    decimal? Sma200Pct = null,
    decimal? High52WPct = null,
    decimal? Low52WPct = null,
    decimal? PerfQuarterPct = null,
    decimal? PerfHalfYearPct = null,
    decimal? PerfYearPct = null,
    string? Industry = null,
    decimal? EpsThisYearPct = null,
    decimal? EpsQoQPct = null,
    decimal? SalesQoQPct = null,
    decimal? InstitutionalOwnershipPct = null,
    decimal? RoePct = null)
{
    /// <summary>Estimated 20-day average daily dollar volume (Price * AverageVolumeShares).</summary>
    public decimal? AverageDollarVolume =>
        Price is > 0m && AverageVolumeShares is > 0m
            ? Price.Value * AverageVolumeShares.Value
            : null;

    /// <summary>
    /// Finviz weighted relative-strength proxy (0.50*Quarter + 0.25*HalfYear + 0.25*Year in decimal return units)
    /// used strictly for the looser broad-market pre-filter before exact 4-quarter Alpaca RS ranking.
    /// </summary>
    public decimal? RsProxyScore =>
        PerfQuarterPct is { } q && PerfHalfYearPct is { } h && PerfYearPct is { } y
            ? (0.50m * q + 0.25m * h + 0.25m * y) / 100m
            : null;
}

/// <summary>
/// Archived Finviz Elite broad liquid US stock snapshot with immutable SHA-256 provenance.
/// </summary>
public sealed record FinvizBroadSnapshot(
    IReadOnlyList<FinvizBroadSnapshotRow> Rows,
    DateTimeOffset ReceivedAtUtc,
    string NormalizedQuery,
    string RawReference,
    string PayloadSha256,
    DateTimeOffset? RequestedAtUtc = null);
