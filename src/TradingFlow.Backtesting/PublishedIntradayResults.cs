using TradingFlow.Domain.Backtesting;

namespace TradingFlow.Backtesting;

/// <summary>
/// What is still needed to open and re-check published results of the same-day (opening-range) replay, which was removed
/// after its strategies were retired. Nothing here can start a run.
/// </summary>
public static class PublishedIntradayResults
{
    /// <summary>The valuation label stored in those results; their fills belong to the New York day they executed on.</summary>
    public const string ValuationBasis = "intraday_ohlc_diagnostic_marked_to_market";

    /// <summary>Payload names of a stored fill's five-minute interval start and execution step.</summary>
    internal const string SourceIntervalStartUtc = "SourceIntervalStartUtc", ExecutionPhase = "ExecutionPhase";

    /// <summary>Rebuilds a stored fill's reporting times from its five-minute interval and execution step, to compare with the published ones.</summary>
    internal static BacktestFillTiming DescribeFill(DateOnly sourceSession, DateTimeOffset intervalStart,
        DateTimeOffset stamp, string phase)
    {
        var basis = phase switch
        {
            "opening_entry" or "opening_entry_lagged_liquidity" or "opening_protection" or "scheduled_opening_liquidation" => "source_bar_open",
            "session_close_auction" => "regular_session_close",
            _ => "source_bar_range"
        };
        var available = phase == "scheduled_opening_liquidation" ? stamp : intervalStart.AddMinutes(5);
        return new(sourceSession, basis == "source_bar_range" ? null : stamp.ToUniversalTime(), basis,
            stamp.ToUniversalTime(), available.ToUniversalTime());
    }
}
