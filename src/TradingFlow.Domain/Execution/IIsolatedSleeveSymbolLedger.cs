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

    /// <summary>Returns true when a broker order ID or client order ID belongs to an isolated sleeve.</summary>
    bool IsIsolatedOrder(string? brokerOrderId, string? clientOrderId);
}
