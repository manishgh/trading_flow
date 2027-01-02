namespace TradingFlow.MarketData;

internal sealed class MarketDataProviderPace(TimeProvider clock, TimeSpan interval)
{
    private readonly object gate = new();
    private DateTimeOffset nextStart;

    // Serializes request starts, leaving capacity for the provider's other live consumers.
    internal async Task WaitAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TimeSpan delay;
            lock (gate)
            {
                var now = clock.GetUtcNow();
                delay = nextStart - now;
                if (delay <= TimeSpan.Zero)
                {
                    nextStart = now + interval;
                    return;
                }
            }

            await Task.Delay(delay, clock, cancellationToken);
        }
    }

    // Other requests to this provider also respect the backoff from a throttled response.
    internal void BackOff(TimeSpan delay)
    {
        lock (gate)
        {
            var until = clock.GetUtcNow() + delay;
            if (nextStart < until) nextStart = until;
        }
    }
}
