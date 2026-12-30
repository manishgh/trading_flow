using TradingFlow.Contracts.V1;

namespace TradingFlow.Contracts.Transport;

public sealed partial class TradingWorkflowClient
{
    /// <summary>Reads how the candle service and the news service are doing.</summary>
    public Task<LocalServiceStatus[]> LocalServicesAsync(CancellationToken token = default) =>
        GetAsync<LocalServiceStatus[]>("local-services", token);
}
