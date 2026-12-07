using TradingFlow.Domain.Strategies;

namespace TradingFlow.Engine.Strategies;

/// <summary>
/// Shared candidate ranking engine used identically by backtest portfolio admission and live/paper two-phase submission.
/// Higher returned scores always represent higher priority when multiple candidates compete for capital or session slots.
/// </summary>
public static class PortfolioCandidateRanker
{
    public const string None = "none";
    public const string Rsi2Ascending = "rsi2_ascending";
    public const string Rsi2Descending = "rsi2_descending";
    public const string CloseVs52WeekHighDescending = "close_vs_52w_high_descending";
    public const string RelativeVolumeDescending = "relative_volume_descending";
    public const string Rsi14Descending = "rsi14_descending";
    public const string Rsi14Ascending = "rsi14_ascending";

    /// <summary>
    /// Returns true when <paramref name="mode"/> matches one of the supported <c>entry_rules.portfolio_rank_mode</c> values.
    /// </summary>
    public static bool IsSupported(string? mode)
    {
        if (String.IsNullOrWhiteSpace(mode))
        {
            return false;
        }

        return Normalize(mode) is None or Rsi2Ascending or Rsi2Descending or
            CloseVs52WeekHighDescending or RelativeVolumeDescending or Rsi14Descending or Rsi14Ascending;
    }

    /// <summary>
    /// Validates <paramref name="mode"/>, throwing <see cref="InvalidOperationException"/> for unsupported rank modes.
    /// </summary>
    public static void Validate(string? mode)
    {
        if (!IsSupported(mode))
        {
            throw new InvalidOperationException(
                $"Unsupported entry_rules.portfolio_rank_mode: '{mode}'. Supported values: " +
                $"{None}, {Rsi2Ascending}, {Rsi2Descending}, {CloseVs52WeekHighDescending}, " +
                $"{RelativeVolumeDescending}, {Rsi14Descending}, {Rsi14Ascending}.");
        }
    }

    /// <summary>
    /// Computes the deterministic portfolio selection score for <paramref name="signal"/> under
    /// <paramref name="strategy"/>'s <see cref="EntryRules.PortfolioRankMode"/>.
    /// Higher scores are admitted first; missing metrics for newly added modes fall back to <see cref="decimal.MinValue"/>
    /// while preserving historical <c>0m</c> fallback behavior for <c>rsi2_ascending</c> and <c>rsi2_descending</c>.
    /// </summary>
    public static decimal ResolveSelectionScore(StrategyDefinition strategy, TradeSignal signal)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        ArgumentNullException.ThrowIfNull(signal);

        return Normalize(strategy.EntryRules.PortfolioRankMode) switch
        {
            None => 0m,
            Rsi2Ascending => signal.CurrentRsi2 is { } rsi2 ? 100m - rsi2 : 0m,
            Rsi2Descending => signal.CurrentRsi2 ?? 0m,
            // SignalGenerator defines PriceVs52WeekHighPct = ((close / high52w) - 1) * 100 (0% at high, negative below high),
            // so higher (less negative) values rank stocks closest to their 52-week high first.
            CloseVs52WeekHighDescending => signal.PriceVs52WeekHighPct ?? Decimal.MinValue,
            RelativeVolumeDescending => signal.RelativeVolume ?? Decimal.MinValue,
            Rsi14Descending => signal.CurrentRsi,
            Rsi14Ascending => 100m - signal.CurrentRsi,
            _ => throw new NotSupportedException(
                $"Unsupported portfolio_rank_mode: {strategy.EntryRules.PortfolioRankMode}.")
        };
    }

    // Trims and lowercases a configured portfolio_rank_mode string for case-insensitive canonical matching.
    private static string Normalize(string? mode) =>
        String.IsNullOrWhiteSpace(mode) ? String.Empty : mode.Trim().ToLowerInvariant();
}
