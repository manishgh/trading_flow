using System.Globalization;
using TradingFlow.Domain.Strategies;

namespace TradingFlow.Engine.Risk;

/// <summary>
/// Evaluates optional opening-gap entry guards (<see cref="ExecutionRules.MaxChaseOpenGapR"/> and
/// <see cref="ExecutionRules.MaxAdverseOpenGapR"/>) identically across backtesting and live/paper execution.
/// </summary>
public static class OpeningGapEntryGuard
{
    public const string ChaseExceededReason = "open_gap_chase_exceeded";
    public const string AdverseExceededReason = "open_gap_adverse_exceeded";
    public const string FillPivotExtensionExceededReason = "fill_pivot_extension_exceeded";
    public const string FillStopPctExceededReason = "fill_stop_pct_exceeded";
    public const string FillPivotMissingReason = "fill_pivot_missing";

    /// <summary>
    /// The pivot-extension and stop-width caps of a VCP v2 or O'Neil base setup, or nulls when the strategy declares
    /// none. VCP v1 (no <c>max_pivot_extension_pct</c>) has no fill caps, so its behavior and identity are unchanged.
    /// </summary>
    public static (decimal? MaxExtensionPct, decimal? MaxStopPct) FillCaps(StrategyDefinition strategy)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        if (strategy.EntryRules.OneilBase is { } oneil)
        {
            return (oneil.MaxPivotExtensionPct, oneil.MaxStopPct);
        }

        return strategy.EntryRules.VcpContraction is { MaxPivotExtensionPct: { } maxExtension } vcp
            ? (maxExtension, vcp.MaxStopPct)
            : (null, null);
    }

    /// <summary>True when the strategy's setup caps must be re-checked against the actual fill price.</summary>
    public static bool HasFillCaps(StrategyDefinition strategy) => FillCaps(strategy).MaxExtensionPct is not null;

    /// <summary>
    /// Re-checks a breakout setup's caps at the actual fill (the next open), because the signal checked them only against
    /// the breakout close and a gap can carry the fill far past both. Rejects when the fill is more than the cap above the
    /// pivot (below it for a short), or when the planned stop sits more than the stop cap away from the fill. Returns null
    /// when entry is allowed or the strategy has no caps; fails closed when caps exist but the signal carries no pivot.
    /// Pure and clock-independent; the backtest and paper both call it with the price they fill at.
    /// </summary>
    public static string? GetFillCapRejectionReason(
        StrategyDefinition strategy,
        bool isShort,
        decimal? setupPivotPrice,
        decimal fillPrice,
        decimal initialStopPrice)
    {
        var (maxExtensionPct, maxStopPct) = FillCaps(strategy);
        if (maxExtensionPct is null || fillPrice <= 0m)
        {
            return null;
        }

        if (setupPivotPrice is not { } pivot || pivot <= 0m)
        {
            return FillPivotMissingReason;
        }

        var extensionPct = (isShort ? pivot - fillPrice : fillPrice - pivot) / pivot * 100m;
        if (extensionPct > maxExtensionPct)
        {
            return FormattableString.Invariant(
                $"{FillPivotExtensionExceededReason} (ExtensionPct: {extensionPct:F2}, MaxPct: {maxExtensionPct:F2}, Fill: {fillPrice:F4}, Pivot: {pivot:F4})");
        }

        var stopPct = (isShort ? initialStopPrice - fillPrice : fillPrice - initialStopPrice) / fillPrice * 100m;
        if (maxStopPct is { } maxStop && stopPct > maxStop)
        {
            return FormattableString.Invariant(
                $"{FillStopPctExceededReason} (StopPct: {stopPct:F2}, MaxPct: {maxStop:F2}, Fill: {fillPrice:F4}, Stop: {initialStopPrice:F4})");
        }

        return null;
    }

    /// <summary>
    /// Evaluates whether <paramref name="executionOpenPrice"/> breaches the configured favorable-chase or
    /// adverse-toward-stop gap limits relative to <paramref name="planningReferencePrice"/> and planned 1R
    /// (<paramref name="plannedStopDistance"/>). Returns <c>null</c> when entry is permitted or no guard is
    /// configured, or a concrete rejection reason string when entry must be skipped. Pure and clock-independent.
    /// </summary>
    public static string? GetRejectionReason(
        ExecutionRules execution,
        bool isShort,
        decimal planningReferencePrice,
        decimal executionOpenPrice,
        decimal plannedStopDistance)
    {
        ArgumentNullException.ThrowIfNull(execution);
        if (execution.MaxChaseOpenGapR is null && execution.MaxAdverseOpenGapR is null)
        {
            return null;
        }

        if (planningReferencePrice <= 0m || executionOpenPrice <= 0m || plannedStopDistance <= 0m)
        {
            return null;
        }

        // Positive signedGapR means price gapped in the trade's favor (chasing away from the stop);
        // negative signedGapR means price gapped against the trade (toward the stop).
        var signedGap = isShort
            ? planningReferencePrice - executionOpenPrice
            : executionOpenPrice - planningReferencePrice;
        var signedGapR = signedGap / plannedStopDistance;

        if (execution.MaxChaseOpenGapR is { } maxChaseR && signedGapR > maxChaseR)
        {
            return FormattableString.Invariant(
                $"{ChaseExceededReason} (GapR: {signedGapR:F2}, MaxChaseR: {maxChaseR:F2}, Open: {executionOpenPrice:F4}, Ref: {planningReferencePrice:F4})");
        }

        if (execution.MaxAdverseOpenGapR is { } maxAdverseR && (-signedGapR) > maxAdverseR)
        {
            return FormattableString.Invariant(
                $"{AdverseExceededReason} (AdverseGapR: {-signedGapR:F2}, MaxAdverseR: {maxAdverseR:F2}, Open: {executionOpenPrice:F4}, Ref: {planningReferencePrice:F4})");
        }

        return null;
    }
}
