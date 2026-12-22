using TradingFlow.Contracts.Operator;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Execution;

namespace TradingFlow.Web.Services;

/// <summary>Resolves ordinary saved-profile selections into one explicit strategy-compatible research execution policy.</summary>
public static class BacktestExecutionProfileResolver
{
    public static IReadOnlyList<BacktestExecutionReplayChoice> Choices { get; } = [
        new("", "Selected strategy / profile", "auto"),
        new(ExecutionReplayPolicy.DailyRthFiveMinuteV1, "Daily setup · five-minute diagnostic replay", "swing"),
        new(ExecutionReplayPolicy.DailyRthSipPortfolioV1, "Daily setup · SIP portfolio replay", "swing")
    ];

    /// <summary>Rejects same-day strategies and incompatible assumptions before any generated files or market-data request exists.</summary>
    public static BacktestRunConfig Resolve(BacktestRunConfig profile, IReadOnlyCollection<StrategyDefinition> strategies,
        string? requestedPolicy = null)
    {
        if (strategies.Count == 0) throw new InvalidOperationException("Select at least one strategy.");
        var policy = String.IsNullOrWhiteSpace(requestedPolicy) ? profile.Engine.ExecutionReplayPolicyId : requestedPolicy;
        if (strategies.Any(strategy => StrategyHorizonResolver.Resolve(strategy) == "day") || ExecutionReplayPolicy.IsIntradayCandle(policy))
            throw new InvalidOperationException(ExecutionReplayPolicy.RemovedIntradayReplayMessage);
        profile.Engine.AccountLossReplay?.Validate(profile.Mode, policy);
        if (policy is not (null or ExecutionReplayPolicy.DailyRthFiveMinuteV1 or ExecutionReplayPolicy.DailyRthSipPortfolioV1))
            throw new InvalidOperationException($"Unsupported execution replay policy: {policy}.");
        var engine = profile.Engine with { ExecutionReplayPolicyId = policy };
        var intervals = policy == ExecutionReplayPolicy.DailyRthFiveMinuteV1 &&
            !profile.Intervals.Contains(ExecutionReplayPolicy.Timeframe, StringComparer.OrdinalIgnoreCase)
            ? profile.Intervals.Append(ExecutionReplayPolicy.Timeframe).ToArray()
            : profile.Intervals;
        return profile with { Engine = engine, Intervals = intervals };
    }
}
