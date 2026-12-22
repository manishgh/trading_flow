using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Strategies;

namespace TradingFlow.Web.Models;

public sealed record StrategyOption(
    string Path,
    string FileName,
    StrategyDefinition Definition,
    StrategyArtifactIdentity Identity,
    StrategyLifecycleState Lifecycle,
    StrategyAuditSummary? Audit,
    StrategyArtifact Artifact);

public sealed record StrategyAuditSummary(
    decimal ReturnPct,
    decimal MaxDrawdownPct,
    int Trades,
    decimal WinRatePct,
    string AverageHold,
    string? ResultPath);

public sealed record RunConfigSummary(
    string Path,
    string FileName,
    BacktestRunConfig Config,
    IReadOnlyList<StrategyOption> Strategies);

public sealed record BacktestRunRequest(
    string BaseConfigPath,
    string RunName,
    int LookbackDays,
    Guid? WishlistId,
    string? WishlistName,
    IReadOnlyList<string> Tickers,
    IReadOnlyList<string> StrategyPaths,
    decimal StartingCapital,
    decimal AccountRiskBudgetPct,
    decimal MaxPositionNotionalPct,
    int MaxConcurrentPositions,
    string CachePolicy,
    IReadOnlyList<StrategyParameterOverride> StrategyOverrides,
    DateTimeOffset? TestWindowStartUtc = null,
    DateTimeOffset? TestWindowEndUtc = null,
    Guid? UniverseSnapshotId = null,
    DateTimeOffset? UniverseResolvedAtUtc = null,
    string UniverseSource = "wishlist",
    EngineConfig? EvidenceBoundEngine = null,
    string? ExecutionReplayPolicyId = null,
    BacktestRunConfig? ResolvedProfile = null,
    TradingFlow.Domain.Market.DailyScreenRules? DailyEligibility = null,
    // A research-screen plan's frozen ranked list; the run reads each session's members from it.
    RankedMembershipReference? RankedMembership = null,
    RetrospectiveSubsetReference? RetrospectiveSubset = null);

public sealed record StrategyParameterOverride(
    string StrategyPath,
    decimal MinVolumeSpike,
    decimal MinEntryRsi,
    decimal MaxEntryRsi,
    decimal? MaxVwapExtensionAtr,
    bool ConfluenceEnabled,
    string ConfluenceTimeframe,
    int ConfluenceEmaPeriod,
    decimal StopAtrMultiple,
    decimal TargetRMultiple,
    decimal MaxHoldHours,
    bool EnableAtrTrailingStop,
    decimal TrailingStopAtrMultiple,
    decimal TrailingActivationR,
    int MinHoldBarsBeforeTechnicalExit,
    string ExecutionTimeframe,
    decimal SlippageBps,
    string? DerivedSemanticVersion = null,
    string Actor = "web-operator");

public sealed record BacktestJobSnapshot(
    Guid JobId,
    string RunName,
    string ConfigPath,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    string? ErrorMessage,
    string CurrentStage,
    int CompletedTickerCount,
    int TotalTickerCount,
    IReadOnlyList<string> Events,
    BacktestResult? Result,
    IReadOnlyList<BacktestStrategyRunGroup>? StrategyGroups = null,
    DateTimeOffset? CancellationRequestedAt = null,
    string? ArtifactDirectory = null,
    IReadOnlyList<TradingFlow.Contracts.V1.MonthlyRunResult>? MonthlyResults = null,
    string? MonthlyUnavailableReason = null,
    TradingFlow.Contracts.V1.BacktestCohortExecution? Cohort = null,
    PreparedMarketDataSummary? PreparedMarketData = null,
    LivePipelineHealth? PaperPipelineHealth = null,
    PaperExitOnlyContinuation? PaperExitOnly = null);

public sealed record BacktestStrategyRunGroup(
    string StrategyName,
    string Status,
    int CompletedTickerCount,
    int TotalTickerCount,
    string? CurrentTicker,
    IReadOnlyList<string> RecentEvents);

public sealed record PaperEnvironmentSnapshot(
    RunConfigSummary Config,
    bool AlpacaKeyIdPresent,
    bool AlpacaSecretKeyPresent,
    IReadOnlyDictionary<string, object?>? AlpacaReadOnlyCheck);
