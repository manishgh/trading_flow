using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;

namespace TradingFlow.Data.Catalysts;

public sealed class CatalystStreamer
{
    private readonly ICatalystProvider? _provider;

    public CatalystStreamer(ICatalystProvider? provider = null)
    {
        _provider = provider;
    }

    public async Task<IReadOnlyList<CatalystEvent>> LoadTickerCatalystsAsync(
        string ticker, 
        DateTimeOffset windowStart, 
        DateTimeOffset windowEnd, 
        CancellationToken cancellationToken)
    {
        if (_provider == null)
        {
            return Array.Empty<CatalystEvent>();
        }

        return await _provider.GetCatalystsAsync(ticker, windowStart, windowEnd, cancellationToken);
    }

    // Replay frozen archives incrementally; provider-only collection retains the source's configured per-ticker limit.
    public async IAsyncEnumerable<CatalystEvent> StreamTickerAsync(string ticker, DateTimeOffset start, DateTimeOffset end,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        if (_provider is CachedCatalystProvider cached)
        {
            await foreach (var article in cached.StreamWindowAsync(ticker, start, end, token)) yield return article;
            yield break;
        }
        foreach (var article in await LoadTickerCatalystsAsync(ticker, start, end, token)) yield return article;
    }
}
