namespace TradingFlow.Web.Services.CohortPaper;

public sealed record CohortAccountSnapshot(
    string AccountId,
    string Status,
    decimal Cash,
    decimal BuyingPower,
    decimal Equity,
    bool AccountBlocked,
    bool TradingBlocked);

public sealed record CohortBrokerClock(
    DateTimeOffset TimestampUtc,
    bool IsOpen,
    DateTimeOffset? NextOpenUtc,
    DateTimeOffset? NextCloseUtc);

public sealed record CohortMarketSession(
    DateOnly TradeDate,
    DateTimeOffset OpenUtc,
    DateTimeOffset CloseUtc);

public sealed record CohortPositionSnapshot(
    string Symbol,
    decimal Quantity,
    decimal MarketValue,
    decimal AverageEntryPrice,
    decimal UnrealizedPl);

public sealed record CohortOrderSnapshot(
    string OrderId,
    string ClientOrderId,
    string Symbol,
    string Side,
    string OrderType,
    string OrderClass,
    string Status,
    decimal RequestedQuantity,
    decimal FilledQuantity,
    decimal? FilledAveragePrice,
    decimal? LimitPrice,
    decimal? StopPrice);

public sealed record CohortQuoteSnapshot(
    string Symbol,
    decimal? BidPrice,
    decimal? AskPrice,
    DateTimeOffset? TimestampUtc)
{
    public decimal? MidPrice =>
        BidPrice is > 0m && AskPrice is > 0m ? (BidPrice.Value + AskPrice.Value) / 2m : null;

    public decimal? SpreadPct =>
        BidPrice is > 0m && AskPrice is > 0m && MidPrice is > 0m
            ? (AskPrice.Value - BidPrice.Value) / MidPrice.Value
            : null;
}

public sealed record CohortOrderRequest(
    string ClientOrderId,
    string Symbol,
    string Side,
    int WholeQuantity,
    decimal LimitPrice,
    decimal? AttachedStopLossPrice);

/// <summary>Hard-locked Alpaca Paper-only broker interface for cohort sleeve execution.</summary>
public interface ICohortPaperBroker
{
    Task<CohortAccountSnapshot> GetAccountAsync(CancellationToken ct);
    Task<CohortBrokerClock> GetClockAsync(CancellationToken ct);
    Task<CohortMarketSession?> GetSessionAsync(DateOnly date, CancellationToken ct);
    Task<IReadOnlyList<CohortPositionSnapshot>> GetPositionsAsync(CancellationToken ct);
    Task<IReadOnlyList<CohortOrderSnapshot>> GetOpenOrdersAsync(CancellationToken ct);
    Task<CohortOrderSnapshot?> FindOrderByClientIdAsync(string clientOrderId, CancellationToken ct);
    Task<CohortQuoteSnapshot> GetLatestQuoteAsync(string symbol, CancellationToken ct);
    Task<CohortOrderSnapshot> SubmitLimitOrderAsync(CohortOrderRequest request, CancellationToken ct);
    Task CancelOrderAsync(string brokerOrderId, CancellationToken ct);
}

/// <summary>Read-only abstraction over Market Predictor's verified research cohort API.</summary>
public interface ICohortSignalSource
{
    Task<CohortShadowShortlist> GetLatestShadowAsync(string cohort, int topK, CancellationToken ct);
    Task<CohortMonitorResult> MonitorAsync(
        string cohort,
        IReadOnlyList<CohortMonitorPosition> positions,
        IReadOnlyList<string> watchlist,
        CancellationToken ct);
}

public sealed class MarketPredictorCohortSignalSource(MarketPredictorHttpClient client) : ICohortSignalSource
{
    public Task<CohortShadowShortlist> GetLatestShadowAsync(string cohort, int topK, CancellationToken ct) =>
        client.GetLatestShadowAsync(cohort, topK, ct);

    public Task<CohortMonitorResult> MonitorAsync(
        string cohort,
        IReadOnlyList<CohortMonitorPosition> positions,
        IReadOnlyList<string> watchlist,
        CancellationToken ct) =>
        client.MonitorAsync(cohort, positions, watchlist, ct);
}

public sealed record CohortHeldLot(
    string Symbol,
    int Quantity,
    DateOnly EntryDate,
    decimal EntryPrice,
    decimal? StopLossPrice,
    string? EntryClientOrderId,
    bool IsDefensiveAsset);

public sealed record CohortSubmittedOrderRecord(
    string ClientOrderId,
    string BrokerOrderId,
    string Symbol,
    string Side,
    int WholeQuantity,
    decimal LimitPrice,
    decimal? StopLossPrice,
    string Reason,
    DateOnly SessionDate,
    DateTimeOffset SubmittedAtUtc);

public sealed class CohortSleeveState
{
    public string Cohort { get; set; } = String.Empty;
    public string? LastSnapshotManifestSha256 { get; set; }
    public string? LastDecisionDate { get; set; }
    public string? LastIntendedEntryDate { get; set; }
    public List<CohortHeldLot> Lots { get; set; } = [];
    public List<CohortSubmittedOrderRecord> Orders { get; set; } = [];
}

public sealed class CohortPaperStateDocument
{
    public int SchemaVersion { get; set; } = 1;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public Dictionary<string, CohortSleeveState> Sleeves { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record CohortPlannedAction(
    string Side,
    string Symbol,
    int WholeQuantity,
    decimal? LimitPrice,
    decimal? StopLossPrice,
    string Reason,
    string Status);

public sealed record CohortSleeveStatus(
    string Cohort,
    string DisplayName,
    decimal BudgetUsd,
    decimal DeployedMarketValueUsd,
    string State,
    string? DecisionDate,
    string? IntendedEntryDate,
    string? SnapshotManifestSha256,
    bool MacroStressActive,
    IReadOnlyList<CohortHeldLot> HeldLots,
    IReadOnlyList<CohortPlannedAction> Actions,
    string Detail,
    bool? BundleScorerParity = null);

public sealed record CohortPaperStatus(
    bool Enabled,
    bool DryRun,
    DateTimeOffset ObservedAtUtc,
    string MarketWindow,
    string AccountId,
    decimal BuyingPowerUsd,
    IReadOnlyList<CohortSleeveStatus> Sleeves,
    string Summary);
