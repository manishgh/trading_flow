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
    decimal? StopPrice)
{
    public string? ParentOrderId { get; init; }
    public string? ParentClientOrderId { get; init; }
    public string? ReplacedByOrderId { get; init; }
    public string? TimeInForce { get; init; }
    public IReadOnlyList<CohortOrderSnapshot> Legs { get; init; } = [];
}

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

public sealed record CohortStopOrderRequest(
    string ClientOrderId, string Symbol, int WholeQuantity, decimal StopPrice);

/// <summary>Hard-locked Alpaca Paper-only broker interface for cohort sleeve execution.</summary>
public interface ICohortPaperBroker
{
    Task<CohortAccountSnapshot> GetAccountAsync(CancellationToken ct);
    Task<CohortBrokerClock> GetClockAsync(CancellationToken ct);
    Task<CohortMarketSession?> GetSessionAsync(DateOnly date, CancellationToken ct);
    Task<IReadOnlyList<CohortPositionSnapshot>> GetPositionsAsync(CancellationToken ct);
    Task<IReadOnlyList<CohortOrderSnapshot>> GetOpenOrdersAsync(CancellationToken ct);
    Task<CohortOrderSnapshot?> FindOrderByClientIdAsync(string clientOrderId, CancellationToken ct);
    Task<CohortOrderSnapshot?> FindOrderByIdAsync(string brokerOrderId, CancellationToken ct);
    Task<IReadOnlyList<CohortOrderSnapshot>> GetClosedOrdersAsync(string symbol, DateTimeOffset submittedAfterUtc, CancellationToken ct);
    Task<CohortQuoteSnapshot> GetLatestQuoteAsync(string symbol, CancellationToken ct);
    Task<CohortOrderSnapshot> SubmitLimitOrderAsync(CohortOrderRequest request, CancellationToken ct);
    Task<CohortOrderSnapshot> SubmitStopOrderAsync(CohortStopOrderRequest request, CancellationToken ct);
    Task CancelOrderAsync(string brokerOrderId, CancellationToken ct);
}

/// <summary>Tells why the account's loss limits refuse a new buy now, or null when they allow it.</summary>
public interface ICohortEntryLossCheck
{
    Task<string?> GetRefusalAsync(DateOnly session, CancellationToken ct);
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
    bool IsDefensiveAsset)
{
    // Newly submitted entry orders are reconciled by their individual fills, even for pooled SPY.
    public bool TrackEntryFills { get; init; }
    // Legacy lots enter fill-based reconciliation only when an explicit exit begins.
    public int? LegacyExitBaselineQuantity { get; init; }
    public string? LegacyHandoffStopId { get; init; }
    public decimal LegacyHandoffStopFilledBefore { get; init; }
    // Shares of this lot that Alpaca's order history shows as sold by orders this automation did not send.
    public int SharesSoldElsewhere { get; init; }
}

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
    DateTimeOffset SubmittedAtUtc)
{
    public string? LotEntryClientOrderId { get; init; }
    public bool IsProtectiveStop { get; init; }
    public string? HandoffStopBrokerOrderId { get; init; }
    // Persist intent before touching the broker. An attempted POST with no broker confirmation is ambiguous.
    public bool SubmissionAttempted { get; init; } = true;
    public bool BrokerRejectedSubmission { get; init; }
    // Refused only because of too many requests, so the same sale may be tried again this session under a new ID.
    public bool BrokerRateLimited { get; init; }
    // Marks an unsubmitted exit handoff as given up: its signal cleared, or its stop was put back before the sale was sent.
    public bool HandoffAbandoned { get; init; }
}

public sealed class CohortSleeveState
{
    public string Cohort { get; set; } = String.Empty;
    public string? LastSnapshotManifestSha256 { get; set; }
    public string? LastDecisionDate { get; set; }
    public string? LastIntendedEntryDate { get; set; }
    // When a list of Market Predictor was last read for this part, also one for another day.
    public DateTimeOffset? LastListReadAtUtc { get; set; }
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
    bool? IsApprovedModel = null)
{
    // When a list of Market Predictor was last read, also one for another day; null when there was none.
    public DateTimeOffset? LastListReadAtUtc { get; init; }
    // Whether this part may buy at all, apart from every other check.
    public bool AllowNewEntries { get; init; }
    // Held stocks whose sell check has no usable answer, each with the reason.
    public IReadOnlyList<string> UncheckedStocks { get; init; } = [];
    // Shares of held stocks, and how many of them had a working stop at Alpaca at this check.
    public int SharesNeedingStop { get; init; }
    public int SharesWithStop { get; init; }
}

public sealed record CohortPaperStatus(
    bool Enabled,
    bool DryRun,
    DateTimeOffset ObservedAtUtc,
    string MarketWindow,
    string AccountId,
    decimal BuyingPowerUsd,
    IReadOnlyList<CohortSleeveStatus> Sleeves,
    string Summary)
{
    // When the parts above were really checked. After a failed check the parts are still those of the last complete one.
    public DateTimeOffset? LastCompletedCheckUtc { get; init; }

    // Shares, stops or sales that the last complete check could not confirm at Alpaca.
    public IReadOnlyList<string> Problems { get; init; } = [];

    // Why the record of sale decisions is incomplete, or null.
    public string? DecisionLogProblem { get; init; }
}
