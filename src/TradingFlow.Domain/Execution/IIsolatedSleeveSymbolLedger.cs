namespace TradingFlow.Domain.Execution;

/// <summary>
/// Read-only boundary exposing symbols and broker orders owned by isolated capital sleeves
/// (such as ML CohortPaper) so technical strategies never collide on those symbols and
/// isolated sleeve positions or fills do not starve technical slot or daily-entry limits.
/// </summary>
public interface IIsolatedSleeveSymbolLedger
{
    /// <summary>Normalized uppercase tickers currently owned by isolated sleeves.</summary>
    IReadOnlySet<string> GetOwnedSymbols();

    /// <summary>
    /// Normalized uppercase tickers whose shares and stops a running isolated sleeve checks itself.
    /// Empty when that automation is off, so the main account check then covers those positions.
    /// </summary>
    IReadOnlySet<string> GetSelfCheckedSymbols();

    /// <summary>
    /// The self-checked tickers whose shares the sleeve found without a stop and could not protect itself.
    /// The main protection check places a stop for them; the sleeve still accounts for the shares.
    /// </summary>
    IReadOnlySet<string> GetSymbolsWithoutSleeveStop();

    /// <summary>Returns true when a broker order ID or client order ID belongs to an isolated sleeve.</summary>
    bool IsIsolatedOrder(string? brokerOrderId, string? clientOrderId);
}
