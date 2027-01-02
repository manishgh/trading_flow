namespace TradingFlow.MarketData;

internal sealed class MarketDataPages(MarketDataPipeKind pipe, MarketDataTransport transport, CancellationToken stopping) : IDisposable
{
    private const int MaximumAsks = 4;
    private const int MaximumUniquePages = 6;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(28);

    private readonly object gate = new();
    private readonly SemaphoreSlim readers = new(MaximumAsks);
    private readonly Dictionary<string, Task<FetchOutcome>> inFlight = new(StringComparer.Ordinal);

    private sealed record FetchOutcome(ProviderReceipt? Receipt, MarketDataRefused? Refusal);

    // Includes request parsing and output writes in the memory and connection budget.
    internal bool TryAdmit() => readers.Wait(0);

    // Free one endpoint slot only after writing or abandoning the reply.
    internal void Release() => readers.Release();

    // A caller can cancel its wait without canceling the page for other readers.
    internal async Task<ProviderReceipt> ReadAsync(MarketDataQuery query, CancellationToken cancellationToken)
    {
        var page = MarketDataRoutes.Resolve(pipe, query);
        var outcome = await GetOrStart(page).WaitAsync(cancellationToken);
        return outcome.Receipt ?? throw outcome.Refusal!;
    }

    // Share only pending work. The next request after completion must have its own genuine receipt time.
    private Task<FetchOutcome> GetOrStart(ProviderPage page)
    {
        lock (gate)
        {
            if (inFlight.TryGetValue(page.Identity, out var existing)) return existing;
            if (inFlight.Count >= MaximumUniquePages)
                throw new MarketDataRefused(503, "The market data service is handling its maximum number of provider pages.");
            var started = FetchAsync(page);
            inFlight.Add(page.Identity, started);
            return started;
        }
    }

    // Transfer owns a fixed deadline and service shutdown token, independent from the first request.
    private async Task<FetchOutcome> FetchAsync(ProviderPage page)
    {
        await Task.Yield(); // Finish registering this task before a synchronous provider result can remove it.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        deadline.CancelAfter(Deadline);
        try
        {
            return new(await transport.FetchAsync(page, deadline.Token), null);
        }
        catch (MarketDataRefused error)
        {
            return new(null, error);
        }
        catch (OperationCanceledException)
        {
            return new(null, MarketDataTransport.Unavailable());
        }
        finally
        {
            lock (gate) inFlight.Remove(page.Identity);
        }
    }

    // Releases admission resources when the service shuts down.
    public void Dispose() => readers.Dispose();
}
