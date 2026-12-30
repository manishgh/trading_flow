namespace TradingFlow.CandleService;

/// <summary>
/// How the collection of new candles is going. Loading counts stocks that still get their history, late those that are behind during
/// trading hours. It names no stocks; those are in the stream and in the gaps.
/// </summary>
public sealed record CollectionHealth(
    int Stocks, int Loading, int Late, int NotAccepted, DateTimeOffset? ReadUntilUtc, DateTimeOffset? NewestCandleUtc, string? Problem, bool WaitingForMemory,
    DateOnly? FinishedMinutesUntil, DateOnly? DailyUntil, string? DailyProblem, double IndicatorSeconds, string? IndicatorProblem);

/// <summary>What the service has gone through so far. It shows no file paths and no stocks.</summary>
public sealed record ServiceHealth(
    string Status, IReadOnlyDictionary<string, FileInventory.SourceState> Sources, CollectionHealth? Collection, string Pipe, long MemoryMegabytes, long? FreeGigabytes)
{
    /// <summary>Reads the current state: ok, preparing, or attention when something failed, a stock is late or the data folder is away.</summary>
    public static ServiceHealth Read(FileInventory inventory, CollectionHealth? collection = null)
    {
        var sources = inventory.States;
        var status = !inventory.HasDataFolder || inventory.Days is null || sources.Values.Any(source => source.State == "failed")
                || collection is { Problem: not null } or { DailyProblem: not null } or { IndicatorProblem: not null } or { Late: > 0 } or { NotAccepted: > 0 } ? "attention"
            : sources.Values.All(source => source.State == "ready") && collection is null or { Loading: 0 } ? "ok" : "preparing";
        return new(status, sources, collection, CandlePipe.Name, Environment.WorkingSet / (1024 * 1024), inventory.FreeGigabytes);
    }
}

/// <summary>Gathers the state of the collecting parts for the health page.</summary>
public sealed class CollectionState(
    MinuteStore store, MinuteCollector collector, FinishedDays finished, DailyCollector daily, IndicatorBoard indicators, TradingDays days)
{
    /// <summary>Reads the state now; before the journal is open only the reason is known.</summary>
    public CollectionHealth Read()
    {
        if (!store.IsOpen || !days.IsLoaded) return new(0, 0, 0, 0, null, null, collector.Problem, false, null, null, daily.Problem, 0, null);
        var stocks = collector.Stocks();
        var current = stocks.Values.Where(collector.IsCurrent).ToArray();
        return new(stocks.Count, stocks.Count - current.Length, stocks.Values.Count(collector.IsLate), store.Symbols.Count - stocks.Count,
            current.Length == 0 ? null : current.Min(read => read!.Until), store.NewestCandle, collector.Problem ?? collector.LoadProblem, collector.IsWaitingForMemory,
            finished.Newest, daily.Newest, daily.Problem, indicators.LastRoundSeconds, indicators.Problem);
    }
}
