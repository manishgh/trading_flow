namespace TradingFlow.Domain.Market;

/// <summary>The feed and adjustment facts of an admitted series, including whole-series mixing known before playback.</summary>
public sealed record MarketSourceBasis(string DataFeed, string AdjustmentPolicy,
    bool HasMixedFeeds = false, bool HasMixedAdjustments = false)
{
    // Start from one admitted row, using the same empty-metadata convention as the batch indicator engine.
    public static MarketSourceBasis FromBar(OhlcvBar bar) => new(Normalize(bar.DataFeed), Normalize(bar.AdjustmentPolicy));

    // Reuse the current immutable facts unless this admitted row changes a source dimension.
    public MarketSourceBasis Observe(OhlcvBar bar)
    {
        var mixedFeed = HasMixedFeeds || !Matches(DataFeed, bar.DataFeed);
        var mixedAdjustment = HasMixedAdjustments || !Matches(AdjustmentPolicy, bar.AdjustmentPolicy);
        return mixedFeed == HasMixedFeeds && mixedAdjustment == HasMixedAdjustments ? this
            : new(mixedFeed ? "mixed" : DataFeed, mixedAdjustment ? "mixed" : AdjustmentPolicy, mixedFeed, mixedAdjustment);
    }

    // Legacy callers without canonical admission facts pay one bounded-state scan, never retain a second source collection.
    public static MarketSourceBasis? FromSeries(IEnumerable<OhlcvBar> bars)
    {
        MarketSourceBasis? basis = null;
        foreach (var bar in bars) basis = basis is null ? FromBar(bar) : basis.Observe(bar);
        return basis;
    }

    // Preserve literal provider values such as "mixed" separately from the flags that prove multiple values were admitted.
    private static string Normalize(string? value) => String.IsNullOrWhiteSpace(value) ? "unspecified" : value.Trim().ToLowerInvariant();

    // Compare canonical dimensions without allocating a lowercase string on every admitted candle.
    private static bool Matches(string normalized, string? value)
    {
        var trimmed = String.IsNullOrWhiteSpace(value) ? "unspecified" : value.Trim();
        foreach (var character in trimmed)
            if (character > 127 || character is >= 'A' and <= 'Z')
                return String.Equals(normalized, Normalize(trimmed), StringComparison.Ordinal);
        return String.Equals(normalized, trimmed, StringComparison.Ordinal);
    }
}
