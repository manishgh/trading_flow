using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;

namespace TradingFlow.Engine.Risk;

public sealed record StrategyInitialStopRequest(
    StrategyDefinition Strategy,
    TradeSignal Signal,
    PlannedOrderSide Side,
    decimal EntryPrice,
    int StopContextIndex,
    IReadOnlyList<OhlcvBar> ExecutionBars,
    IReadOnlyList<IndicatorSnapshot> ExecutionSnapshots);

public sealed record StrategyInitialStopResult(
    bool IsResolved,
    PlannedStopRequest? Stop,
    decimal? StopPrice,
    decimal? StopDistance,
    string? RejectionReason)
{
    public static StrategyInitialStopResult Resolved(
        PlannedStopRequest stop,
        decimal stopPrice,
        decimal stopDistance) =>
        new(true, stop, stopPrice, stopDistance, null);

    public static StrategyInitialStopResult Rejected(string reason) =>
        new(false, null, null, null, reason);
}

/// <summary>
/// Resolves the strategy-defined initial stop without applying portfolio risk
/// limits. Position sizing and loss caps belong to <see cref="SharedOrderRiskPlanner"/>.
/// </summary>
public sealed class StrategyInitialStopResolver
{
    // Resolve the declared structural reference before account sizing; breakout context is B rather than C.
    public StrategyInitialStopResult Resolve(StrategyInitialStopRequest request)
    {
        if (request.EntryPrice <= 0m ||
            request.StopContextIndex < 0 ||
            request.StopContextIndex >= request.ExecutionBars.Count ||
            request.StopContextIndex >= request.ExecutionSnapshots.Count)
        {
            return StrategyInitialStopResult.Rejected("invalid_stop_context");
        }

        var mode = NormalizeRuleName(request.Strategy.ExitRules.InitialStopMode);
        var isShort = request.Side == PlannedOrderSide.Short;
        // A published no-stop rule (long or short) places no protective order; the price is 0 and the risk unit is the entry price.
        if (mode == ExitRules.NoStop)
        {
            return StrategyInitialStopResult.Resolved(PlannedStopRequest.NoStop(), 0m, request.EntryPrice);
        }
        decimal stopPrice;
        PlannedStopRequest stop;

        switch (mode)
        {
            case "breakout_candle":
                stopPrice = isShort ? request.ExecutionBars[request.StopContextIndex].High
                    : request.ExecutionBars[request.StopContextIndex].Low;
                stop = PlannedStopRequest.FromStructuralPrice(stopPrice);
                break;

            case "vwap_minus_atr" when !isShort:
                if (!TryGetVwapAtr(request, out var longVwap, out var longAtr))
                {
                    return StrategyInitialStopResult.Rejected("vwap_or_atr_unavailable_for_initial_stop");
                }

                stopPrice = longVwap - (request.Strategy.ExitRules.StopAtrMultiple * longAtr);
                stop = PlannedStopRequest.FromStructuralPrice(stopPrice);
                break;

            case "vwap_plus_atr" when isShort:
                if (!TryGetVwapAtr(request, out var shortVwap, out var shortAtr))
                {
                    return StrategyInitialStopResult.Rejected("vwap_or_atr_unavailable_for_initial_stop");
                }

                stopPrice = shortVwap + (request.Strategy.ExitRules.StopAtrMultiple * shortAtr);
                stop = PlannedStopRequest.FromStructuralPrice(stopPrice);
                break;

            case "swing_low" when !isShort:
                var swingLow = request.Signal.SetupStructuralStopPrice ??
                    request.Signal.ReversionStretchLow ??
                    LowestLowThroughStopContext(
                        request.ExecutionBars,
                        request.StopContextIndex,
                        Math.Max(1, request.Strategy.EntryRules.ReversionStretchLookbackBars));
                if (swingLow is not > 0m)
                {
                    return StrategyInitialStopResult.Rejected("swing_low_unavailable_for_initial_stop");
                }

                stopPrice = swingLow.Value - request.Strategy.ExitRules.StopTickBuffer;
                stop = PlannedStopRequest.FromStructuralPrice(stopPrice);
                break;

            case "swing_high" when isShort:
                var swingHigh = request.Signal.SetupStructuralStopPrice ??
                    HighestHighThroughStopContext(
                        request.ExecutionBars,
                        request.StopContextIndex,
                        Math.Max(1, request.Strategy.EntryRules.ReversionStretchLookbackBars));
                if (swingHigh is not > 0m)
                {
                    return StrategyInitialStopResult.Rejected("swing_high_unavailable_for_initial_stop");
                }

                stopPrice = swingHigh.Value + request.Strategy.ExitRules.StopTickBuffer;
                stop = PlannedStopRequest.FromStructuralPrice(stopPrice);
                break;

            case "atr":
                if (request.Strategy.ExitRules.UsesMtr14)
                {
                    if (request.Signal.CurrentMtr14 is not > 0m ||
                        request.Strategy.ExitRules.StopAtrMultiple <= 0m)
                    {
                        return StrategyInitialStopResult.Rejected("mtr14_unavailable_for_initial_stop");
                    }

                    var mtrDistance = request.Signal.CurrentMtr14.Value * request.Strategy.ExitRules.StopAtrMultiple;
                    stopPrice = isShort
                        ? request.EntryPrice + mtrDistance
                        : request.EntryPrice - mtrDistance;
                    stop = PlannedStopRequest.FromAtr(
                        request.Signal.CurrentMtr14.Value,
                        request.Strategy.ExitRules.StopAtrMultiple);
                    break;
                }

                if (request.Signal.CurrentAtr <= 0m ||
                    request.Strategy.ExitRules.StopAtrMultiple <= 0m)
                {
                    return StrategyInitialStopResult.Rejected("atr_unavailable_for_initial_stop");
                }

                var atrDistance = request.Signal.CurrentAtr * request.Strategy.ExitRules.StopAtrMultiple;
                stopPrice = isShort
                    ? request.EntryPrice + atrDistance
                    : request.EntryPrice - atrDistance;
                stop = PlannedStopRequest.FromAtr(
                    request.Signal.CurrentAtr,
                    request.Strategy.ExitRules.StopAtrMultiple);
                break;

            default:
                return StrategyInitialStopResult.Rejected(
                    $"unsupported_initial_stop_mode ({request.Strategy.ExitRules.InitialStopMode})");
        }

        var stopDistance = isShort
            ? stopPrice - request.EntryPrice
            : request.EntryPrice - stopPrice;
        return stopPrice <= 0m || stopDistance <= 0m
            ? StrategyInitialStopResult.Rejected("initial_stop_on_wrong_side_of_entry")
            : StrategyInitialStopResult.Resolved(
                stop,
                Decimal.Round(stopPrice, 4),
                stopDistance);
    }

    private static bool TryGetVwapAtr(
        StrategyInitialStopRequest request,
        out decimal vwap,
        out decimal atr)
    {
        var snapshot = request.ExecutionSnapshots[request.StopContextIndex];
        vwap = snapshot.Vwap ?? 0m;
        atr = snapshot.Atr ?? 0m;
        return vwap > 0m && atr > 0m;
    }

    private static decimal? LowestLowThroughStopContext(
        IReadOnlyList<OhlcvBar> bars,
        int stopContextIndex,
        int lookback)
    {
        var start = Math.Max(0, stopContextIndex - lookback);
        decimal? low = null;
        for (var i = start; i <= stopContextIndex && i < bars.Count; i++)
        {
            low = low is { } current ? Math.Min(current, bars[i].Low) : bars[i].Low;
        }

        return low;
    }

    // Computes the highest structural high across [stopContextIndex - lookback .. stopContextIndex] for short swing_high stops.
    private static decimal? HighestHighThroughStopContext(
        IReadOnlyList<OhlcvBar> bars,
        int stopContextIndex,
        int lookback)
    {
        var start = Math.Max(0, stopContextIndex - lookback);
        decimal? high = null;
        for (var i = start; i <= stopContextIndex && i < bars.Count; i++)
        {
            high = high is { } current ? Math.Max(current, bars[i].High) : bars[i].High;
        }

        return high;
    }


    private static string NormalizeRuleName(string? value) =>
        String.IsNullOrWhiteSpace(value)
            ? String.Empty
            : value.Trim().Replace("-", "_", StringComparison.Ordinal).ToLowerInvariant();
}
