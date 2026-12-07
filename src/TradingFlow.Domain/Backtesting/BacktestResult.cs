using TradingFlow.Domain.Orders;

using TradingFlow.Domain.Persistence;

namespace TradingFlow.Domain.Backtesting;

public sealed record BacktestResult(
    string RunName,
    string ResultPath,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    decimal StartingCapital,
    decimal EndingCapital,
    decimal NetProfit,
    decimal TotalReturnPct,
    decimal AverageDailyReturnPct,
    int TradingDayCount,
    decimal MaxDrawdownPct,
    WinnerStrategySummary? Winner,
    int ProcessedBarCount,
    int CandidateTradeCount,
    int AcceptedTradeCount,
    int RejectedTradeCount,
    int WinningTradeCount,
    int LosingTradeCount,
    IReadOnlyList<StrategyBacktestResult> StrategyResults,
    IReadOnlyList<TickerBacktestResult> TickerResults,
    BacktestValidationReport Validation,
    IReadOnlyList<BacktestTrade> CompletedTrades,
    IReadOnlyList<StrategyDiagnosticReport> Diagnostics,
    IReadOnlyList<MissedMoveAudit> MissedMoves,
    IReadOnlyList<FinalizedOrder> AcceptedOrders,
    UnifiedPortfolioBacktestResult? UnifiedPortfolio = null,
    UniversePromotionEligibility? UniversePromotion = null,
    string? CandidateDecisionAuditPath = null,
    IReadOnlyList<BacktestCandidateDecisionAudit>? CandidateDecisionAudit = null,
    string? ExecutionAuditPath = null,
    IReadOnlyList<BacktestExecutionAuditEvent>? ExecutionAudit = null,
    string? ArtifactManifestPath = null,
    IReadOnlyList<BacktestArtifactReference>? ArtifactReferences = null,
    string? CandidateHypothesisAuditPath = null,
    string? PortfolioExecutionAuditPath = null,
    string SummaryScope = "winner_strategy",
    string ExecutionEvidenceScope = "unified_portfolio",
    bool EconomicResultsComplete = true,
    PreparedMarketDataSummary? PreparedMarketData = null)
{
    public BacktestPortfolioState? PortfolioState { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BacktestAccountLossReplayReport? AccountLossReplay { get; init; }
    public IReadOnlyList<BacktestHistoryEligibility> HistoryEligibility { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DecisionContextEvidenceProvenance? DecisionContextEvidence { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RetrospectiveWishlistProvenance? RetrospectiveWishlist { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RetrospectiveSubsetProvenance? RetrospectiveSubset { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CatalystFilterDiagnostics? CatalystDiagnostics { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public EarningsScheduleDiagnostics? EarningsScheduleDiagnostics { get; init; }
}

/// <summary>Summarizes backtest earnings-schedule date coverage and rule actions without fabricating missing historical schedules.</summary>
public sealed record EarningsScheduleDiagnostics(
    DateOnly? CoverageStartDate,
    DateOnly? CoverageEndDate,
    int SignalsEvaluatedWithCoverage,
    int SignalsWithoutScheduleCoverage,
    int EntriesBlockedByEarnings,
    int ExitsTriggeredBeforeEarnings);

/// <summary>Summarizes loaded catalysts versus catalysts dropped during causal snapshot filtering by exact missing or invalid field.</summary>
public sealed record CatalystFilterDiagnostics(
    int TotalLoaded,
    int UsableCount,
    int DroppedMissingReceivedAt,
    int DroppedMissingDecisionAvailableAt,
    int DroppedMissingClassificationVersion,
    int DroppedMissingAvailabilityEvidence,
    int DroppedDecisionBeforeReceived);

/// <summary>Explicitly identifies hindsight selection separately from the original screen, VIX and prepared market evidence.</summary>
public sealed record RetrospectiveSubsetProvenance(string OriginalPlanSha256, string SymbolsSha256, string SourceSha256,
    DateTimeOffset ObservedAtUtc, string SelectionRule, string OriginalScreenManifestSha256, string PreparedSnapshotSha256,
    string EvidenceNote);

public sealed record RetrospectiveWishlistProvenance(string PlanSha256, string ReviewReference, DateTimeOffset ObservationCutoffUtc,
    Guid UniverseSnapshotId, string PreparedSnapshotSha256, string EvidenceNote);

/// <summary>Identifies the verified context graph actually loaded by the runner without exposing server storage paths.</summary>
public sealed record DecisionContextEvidenceProvenance(string ManifestSha256, string DependencyGraphSha256,
    string Provider, string Version, IReadOnlyList<string> SourceSha256s,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? DiagnosticPolicyId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? DiagnosticPolicySha256 = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? StrictCatalystProviderUsed = null);

public sealed record BacktestArtifactReference(
    int SchemaVersion,
    string Kind,
    string Path,
    long RecordCount,
    long ByteLength,
    string Sha256,
    bool Complete);

public sealed record BacktestArtifactManifest(
    int SchemaVersion,
    string ArtifactSetId,
    string RunName,
    DateTimeOffset PublishedAtUtc,
    bool PublicationComplete,
    BacktestArtifactCoverage Coverage,
    IReadOnlyList<BacktestArtifactReference> Artifacts,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? CandidateAuditEncoding = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BacktestAccountLossReplayReport? AccountLossReplay { get; init; }
}

public sealed record BacktestArtifactCoverage(
    int ExpectedWorkItemCount,
    int SucceededWorkItemCount,
    int FailedWorkItemCount,
    IReadOnlyList<string> FailedWorkItems,
    int ExecutionFailureCount = 0,
    IReadOnlyList<BacktestExecutionFailure>? ExecutionFailures = null)
{
    public string Status => FailedWorkItemCount == 0 && ExecutionFailureCount == 0
        ? "complete"
        : "partial";
}

public sealed record BacktestExecutionFailure(
    string CandidateId,
    string Ticker,
    string StrategyName,
    string StrategyId,
    string Direction,
    DateTimeOffset EntryTimestamp,
    string Reason,
    int RequestedQuantity,
    int EntryFilledQuantity,
    int ExitFilledQuantity,
    int OpenSignedQuantity,
    decimal EntryFilledNotional,
    decimal ExitFilledNotional,
    decimal Fees,
    decimal? LastMarkedPrice,
    DateTimeOffset? LastMarketTimestampUtc,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool EvidenceUnavailable = false);

public sealed record BacktestExecutionAuditEvent(
    string Ticker,
    string StrategyName,
    DateTimeOffset Timestamp,
    string State,
    string Message,
    string EvidenceScope,
    string? ReferenceId = null,
    string? EvidenceJson = null);

public sealed record BacktestCandidateDecisionAudit(
    CandidateRecord Candidate,
    IReadOnlyList<CandidateTransitionRecord> Transitions);

public sealed record WinnerStrategySummary(
    string StrategyId,
    string StrategyName,
    decimal EndingCapital,
    decimal NetProfit,
    decimal TotalReturnPct,
    decimal AverageDailyReturnPct,
    decimal MaxDrawdownPct,
    int AcceptedTradeCount,
    int RejectedTradeCount);

public sealed record UnifiedPortfolioBacktestResult(
    decimal StartingCapital,
    decimal EndingCapital,
    decimal NetProfit,
    decimal TotalReturnPct,
    decimal MaxDrawdownPct,
    int CandidateTradeCount,
    int AcceptedTradeCount,
    int RejectedTradeCount,
    int WinningTradeCount,
    int LosingTradeCount,
    IReadOnlyList<BacktestTrade> CompletedTrades,
    IReadOnlyDictionary<string, int>? AdmissionRejectionCounts = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? AdmissionRejectionExamples = null,
    IReadOnlyList<BacktestExecutionFailure>? ExecutionFailures = null,
    bool EconomicResultsComplete = true)
{
    public BacktestPortfolioState? PortfolioState { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BacktestAccountLossBookSummary? AccountLoss { get; init; }
}


public sealed record MissedMoveAudit(
    string Ticker,
    string Timeframe,
    DateTimeOffset StartTimestamp,
    DateTimeOffset PeakTimestamp,
    decimal StartClose,
    decimal PeakHigh,
    decimal MovePct,
    int BarsToPeak,
    IReadOnlyList<string> StrategiesWithEntries,
    IReadOnlyList<string> StrategiesWithoutEntries);
public sealed record StrategyBacktestResult(
    string StrategyId,
    string StrategyName,
    string Source,
    decimal StartingCapital,
    decimal EndingCapital,
    decimal NetProfit,
    decimal TotalReturnPct,
    decimal AverageDailyReturnPct,
    int TradingDayCount,
    decimal MaxDrawdownPct,
    int CandidateTradeCount,
    int AcceptedTradeCount,
    int RejectedTradeCount,
    int WinningTradeCount,
    int LosingTradeCount,
    IReadOnlyList<BacktestTrade> CompletedTrades,
    IReadOnlyList<BacktestExecutionFailure>? ExecutionFailures = null,
    bool EconomicResultsComplete = true)
{
    public BacktestPortfolioState? PortfolioState { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BacktestAccountLossBookSummary? AccountLoss { get; init; }
}

public sealed record TickerBacktestResult(
    string Ticker,
    bool Succeeded,
    int ProcessedBarCount,
    int CandidateOrderCount,
    string? ErrorMessage)
{
    public static TickerBacktestResult Completed(string ticker, int processedBarCount, int candidateOrderCount)
    {
        return new TickerBacktestResult(ticker, true, processedBarCount, candidateOrderCount, null);
    }

    public static TickerBacktestResult Failed(string ticker, Exception exception)
    {
        return new TickerBacktestResult(ticker, false, 0, 0, exception.Message);
    }
}

public sealed record StrategyDiagnosticReport(
    string StrategyId,
    string StrategyName,
    int EvaluatedBarCount,
    int CandidateTradeCount,
    int AcceptedTradeCount,
    decimal WinRatePct,
    decimal AverageWin,
    decimal AverageLoss,
    decimal RealizedRewardRiskRatio,
    DailyPnlSummary DailyPnl,
    IReadOnlyList<DirectionPnlSummary> DirectionPnl,
    IReadOnlyDictionary<string, int> ExitReasonCounts,
    IReadOnlyDictionary<string, int> RejectionCounts,
    IReadOnlyDictionary<string, IReadOnlyList<string>> RejectionExamples,
    IReadOnlyList<string> Suggestions,
    int ExecutionFailureCount = 0,
    bool EconomicResultsComplete = true);

public sealed record DailyPnlSummary(
    int TradingDayCount,
    int ActiveTradeDayCount,
    int WinningDayCount,
    int LosingDayCount,
    decimal NetProfit,
    decimal AverageNetProfitPerTradingDay,
    decimal AverageNetProfitPerActiveTradeDay,
    decimal BestDayNetProfit,
    DateOnly? BestDay,
    decimal WorstDayNetProfit,
    DateOnly? WorstDay);

public sealed record DirectionPnlSummary(
    string Direction,
    int TradeCount,
    int WinningTradeCount,
    int LosingTradeCount,
    decimal NetProfit,
    decimal AverageNetProfit,
    decimal BestTradeNetProfit,
    decimal WorstTradeNetProfit);




