namespace TradingFlow.CandleService;

/// <summary>What the service has gone through so far. It shows no file paths and no stocks.</summary>
public sealed record ServiceHealth(string Status, IReadOnlyDictionary<string, FileInventory.SourceState> Sources, string Pipe, long MemoryMegabytes, long? FreeGigabytes)
{
    /// <summary>Reads the current state: ok, preparing, or attention when a source failed or the data folder is away.</summary>
    public static ServiceHealth Read(FileInventory inventory)
    {
        var sources = inventory.States;
        var status = !inventory.HasDataFolder || inventory.Days is null || sources.Values.Any(source => source.State == "failed") ? "attention"
            : sources.Values.All(source => source.State == "ready") ? "ok" : "preparing";
        return new(status, sources, CandlePipe.Name, Environment.WorkingSet / (1024 * 1024), inventory.FreeGigabytes);
    }
}
