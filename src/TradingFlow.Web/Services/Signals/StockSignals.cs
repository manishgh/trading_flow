namespace TradingFlow.Web.Services.Signals;

/// <summary>Joins the nightly checks of the evening lists and the same-day checks, so the desk and the chart ask one place.</summary>
public sealed class StockSignals(StrategySignalBook nightly, IntradaySignalBook intraday, SignalMarkReader nightlyMarks)
{
    /// <summary>All results of one stock, the nightly ones first.</summary>
    public IReadOnlyList<ListedStockCheck> Find(string symbol) => [.. nightly.Find(symbol), .. intraday.Find(symbol)];

    /// <summary>The marks of one strategy in the stock's chart, or null when the settings do not name the strategy.</summary>
    public async Task<SignalMarks?> ReadMarksAsync(string symbol, string strategyKey, CancellationToken cancellationToken) =>
        intraday.ReadMarks(symbol, strategyKey) ?? await nightlyMarks.ReadAsync(symbol, strategyKey, cancellationToken);
}
