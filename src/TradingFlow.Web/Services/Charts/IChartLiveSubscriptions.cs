namespace TradingFlow.Web.Services.Charts;

/// <summary>
/// Bounded, display-only live SIP bar and trade-preview membership for actively viewed intraday charts.
/// Isolated from paper-execution discovery scopes so chart browsing can never disrupt execution limits.
/// </summary>
public interface IChartLiveSubscriptions
{
    Task AcquireChartWatchAsync(Guid watchId, string symbol, CancellationToken cancellationToken);

    Task ReleaseChartWatchAsync(Guid watchId, CancellationToken cancellationToken);
}
