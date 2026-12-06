using TradingFlow.Domain.Market;

namespace TradingFlow.Engine.Abstractions;

public interface IMarketDataProvider
{
    IAsyncEnumerable<OhlcvBar> GetBarsAsync(
        IReadOnlyCollection<string> tickers,
        IReadOnlyCollection<string> timeframes,
        DateTimeOffset start,
        DateTimeOffset end,
        CancellationToken cancellationToken);
}

/// <summary>
/// Declares the provider's omission semantics. Alpaca's authoritative stock-bar
/// response omits an interval when no qualifying trade occurred; an arbitrary
/// file or adapter must not inherit that assumption implicitly.
/// </summary>
public interface IMarketDataCompletenessProvider
{
    bool OmittedSubDailyIntervalsMeanNoQualifyingTrades { get; }
}

/// <summary>Reports the actual native request start when an adapter shortens a symbol's source prefix.</summary>
public interface IMarketDataRequestBoundsProvider
{
    DateTimeOffset ResolveRequestStart(string ticker, DateTimeOffset requestedStart);
}

/// <summary>
/// Optional batch-preparation scope that narrows an adapter's in-memory partition cache to the named symbols while active.
/// Disposing the returned handle clears the scoped cache state and restores unfiltered reads.
/// </summary>
public interface IPreparedMarketDataSymbolScope
{
    /// <summary>
    /// Restricts cached partition retention to <paramref name="symbols"/> until the returned handle is disposed.
    /// Out-of-scope symbols and partition-wide provenance validation remain unaffected.
    /// </summary>
    IDisposable BeginPreparedSymbolScope(IReadOnlyCollection<string> symbols);
}
