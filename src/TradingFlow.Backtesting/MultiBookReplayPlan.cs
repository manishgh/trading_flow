using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Strategies;
using TradingFlow.Domain.Research;

namespace TradingFlow.Backtesting;

public sealed record ReplayBookSpec(
    Guid BookId,
    BacktestRunConfig Run,
    IReadOnlyList<AuthorizedRuntimeStrategy> Strategies,
    IReadOnlyList<string> CohortSymbols,
    PortfolioConfig Portfolio,
    string ResultPath,
    PreparedMarketDataRequestReference? PreparedReference,
    int BatchSessions = 20,
    bool CompactIntradayAudit = false);

/// <summary>Supplies a book's independent stop signal to the shared replay session.</summary>
public sealed record ReplayBookExecution(ReplayBookSpec Book, CancellationToken CancellationToken,
    DateTimeOffset? ObservationCutoffUtc, RetrospectiveWishlistAdmission? RetrospectiveWishlist);

/// <summary>Isolates one book's data or simulation failure from successful siblings.</summary>
public sealed record ReplayBookOutcome(BacktestResult? Result, string? ErrorMessage = null);

/// <summary>Borrows one verified source handle for a compatible group. The durable worker owns its lifetime and publishes results.</summary>
public interface IMultiBookBacktestExecutor
{
    Task<IReadOnlyDictionary<Guid, ReplayBookOutcome>> ExecuteAsync(IReadOnlyList<ReplayBookExecution> books,
        PreparedMarketDataHandle prepared, CancellationToken cancellationToken);
}
