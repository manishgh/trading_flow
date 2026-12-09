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
