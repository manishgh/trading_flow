using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Parquet.Serialization;
using Parquet.Serialization.Attributes;
using static TradingFlow.CandleService.StoredTime;

namespace TradingFlow.CandleService;

/// <summary>
/// Copies the open months out of the daily research files, which also hold sealed months, into files of their own.
/// Download times are kept, and each candle gets the real exchange close as its end.
/// </summary>
public sealed class HistoryCutWriter(CandleServiceSettings settings, EvidenceDatasets datasets, ILogger<HistoryCutWriter> logger)
{
    /// <summary>The columns taken from a daily research file.</summary>
    private sealed class ResearchRow
    {
        [JsonPropertyName("symbol"), ParquetRequired] public string Symbol { get; set; } = String.Empty;
        [JsonPropertyName("security_id"), ParquetRequired] public string SecurityId { get; set; } = String.Empty;
        [JsonPropertyName("bar_start_utc_us")] public long Start { get; set; }
        [JsonPropertyName("price_scale")] public int Scale { get; set; }
        [JsonPropertyName("open_price_units")] public long Open { get; set; }
        [JsonPropertyName("high_price_units")] public long High { get; set; }
        [JsonPropertyName("low_price_units")] public long Low { get; set; }
        [JsonPropertyName("close_price_units")] public long Close { get; set; }
        [JsonPropertyName("vwap_price_units")] public long? AveragePrice { get; set; }
        [JsonPropertyName("volume")] public long Volume { get; set; }
        [JsonPropertyName("trade_count")] public long? TradeCount { get; set; }
        [JsonPropertyName("received_at_utc_us")] public long Received { get; set; }
    }

    /// <summary>Writes every configured period that does not exist yet. A finished file is never written again.</summary>
    public async Task WriteMissingAsync(string folder, ExchangeDays days, CancellationToken cancellationToken)
    {
        var missing = settings.HistoryCut.Periods.Select(period => (Period: period, Path: PathOf(folder, period))).Where(cut => !File.Exists(cut.Path)).ToArray();
        if (missing.Length == 0) return;
        if (missing.FirstOrDefault(cut => Reader.All.All(reader => !reader.MayRead(cut.Period.From, cut.Period.Until))) is { Path: not null } closed)
            throw new InvalidOperationException($"{closed.Path} would mix sealed and open months.");
        var source = await datasets.ListFilesAsync(settings.HistoryCut.Dataset, cancellationToken);
        foreach (var (period, path) in missing) await WriteAsync(source, period, path, days, cancellationToken);
    }

    // Writes one period, one block of candles for each research file.
    internal async Task WriteAsync(IReadOnlyList<EvidenceDatasets.DatasetFile> source, DayPeriod period, string path, ExchangeDays days, CancellationToken cancellationToken)
    {
        var rows = await CandleParquet.WriteAsync(path, ReadGroupsAsync(source, period, days, cancellationToken), cancellationToken);
        logger.LogInformation("Wrote {Rows} daily candles from {From} to {Until}.", rows, period.From, period.Until);
    }

    // Reads the research files one after another, so only one is in memory.
    private static async IAsyncEnumerable<IReadOnlyList<Candle>> ReadGroupsAsync(IReadOnlyList<EvidenceDatasets.DatasetFile> source, DayPeriod period, ExchangeDays days,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var file in source) yield return Array.ConvertAll(await ReadOpenRowsAsync(file, period, cancellationToken), row => ToCandle(row, days));
    }

    // Gives a research row the real exchange close as its end and prices in dollars.
    private static Candle ToCandle(ResearchRow row, ExchangeDays days) => new(row.Symbol, "1d", Time(row.Start), days.CloseOf(ExchangeDays.NewYorkDay(Time(row.Start))),
        Time(row.Received), Price(row.Open, row.Scale), Price(row.High, row.Scale), Price(row.Low, row.Scale), Price(row.Close, row.Scale), row.Volume,
        row.AveragePrice is { } average ? Price(average, row.Scale) : null, row.TradeCount, Arrival.History) { SecurityId = row.SecurityId };

    // Reads one research file, checks its fingerprint and keeps only the candles inside the period.
    private static async Task<ResearchRow[]> ReadOpenRowsAsync(EvidenceDatasets.DatasetFile file, DayPeriod period, CancellationToken cancellationToken)
    {
        var content = await File.ReadAllBytesAsync(file.Path, cancellationToken);
        if (Convert.ToHexStringLower(SHA256.HashData(content)) != file.Sha256) throw new InvalidDataException("A daily research file no longer matches its checksum.");
        var rows = await ParquetSerializer.DeserializeAsync<ResearchRow>(new MemoryStream(content, writable: false), cancellationToken: cancellationToken);
        return rows.Data.Where(row => ExchangeDays.NewYorkDay(Time(row.Start)) is var day && day >= period.From && day <= period.Until)
            .OrderBy(row => row.Symbol, StringComparer.Ordinal).ThenBy(row => row.Start).ToArray();
    }

    // One file per period, named after its days.
    private static string PathOf(string folder, DayPeriod period) => Path.Combine(folder, $"{period.From:yyyy-MM-dd}_{period.Until:yyyy-MM-dd}.parquet");

    // Research files store prices as whole numbers with a fixed number of decimals.
    private static double Price(long units, int scale) => (double)(units / (decimal)Math.Pow(10, scale));
}
