namespace TradingFlow.Web.Services.Desk;

/// <summary>Finds the fund a stock is compared with.</summary>
public interface IStockFunds
{
    /// <summary>Reads the lists once and returns the fund of any stock.</summary>
    Task<Func<string, string>> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>The fund of a stock's sector as the saved Finviz lists know it today, and SPY for all others.</summary>
public sealed class StockFunds(DeskSources sources, SectorFundList funds) : IStockFunds
{
    public const string Market = "SPY";

    /// <inheritdoc />
    public async Task<Func<string, string>> ReadAsync(CancellationToken cancellationToken)
    {
        var rows = await sources.ReadSavedRowsAsync(cancellationToken);
        return symbol => rows.TryGetValue(symbol, out var row) && funds.Find(row.Sector, row.Industry) is { } fund ? fund.Symbol : Market;
    }
}
