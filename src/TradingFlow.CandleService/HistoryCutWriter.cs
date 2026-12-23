using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Parquet;
using Parquet.Schema;
using Parquet.Serialization;
using Parquet.Serialization.Attributes;

namespace TradingFlow.CandleService;

/// <summary>
/// Copies the open months out of the daily research files, which also hold sealed months, into files of their own.
/// Download times are kept, and each candle gets the real exchange close as its end.
/// </summary>
public sealed class HistoryCutWriter(CandleServiceSettings settings, EvidenceDatasets datasets, ILogger<HistoryCutWriter> logger)
{
    private static readonly DataField Symbol = new DataField<string>("symbol"), SecurityId = new DataField<string>("security_id"),
        Timeframe = new DataField<string>("timeframe"), Adjustment = new DataField<string>("adjustment"), Feed = new DataField<string>("feed"),
        Arrival = new DataField<string>("arrival");
    // Times are whole numbers: for time columns the Parquet library writes summaries that make other programs skip rows.
    private static readonly DataField Start = new DataField<long>("start_utc_us"), End = new DataField<long>("end_utc_us"), Received = new DataField<long>("received_utc_us");
    private static readonly DataField Open = new DataField<double>("open"), High = new DataField<double>("high"), Low = new DataField<double>("low"),
        Close = new DataField<double>("close"), AveragePrice = new DataField<double?>("average_price");
    private static readonly DataField Volume = new DataField<long>("volume"), TradeCount = new DataField<long?>("trade_count");
    private static readonly ParquetSchema Schema = new(Symbol, SecurityId, Timeframe, Start, End, Received, Open, High, Low, Close,
        Volume, AveragePrice, TradeCount, Adjustment, Feed, Arrival);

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
        Directory.CreateDirectory(folder);
        var source = await datasets.ListFilesAsync(settings.HistoryCut.Dataset, cancellationToken);
        foreach (var (period, path) in missing) await WriteAsync(source, period, path, days, cancellationToken);
    }

    // Writes under a temporary name first, so a half-written file can never be taken for a finished one.
    internal async Task WriteAsync(IReadOnlyList<EvidenceDatasets.DatasetFile> source, DayPeriod period, string path, ExchangeDays days, CancellationToken cancellationToken)
    {
        var temporary = path + ".writing";
        long rows = 0;
        await using (var stream = File.Create(temporary))
        {
            await using (var writer = await ParquetWriter.CreateAsync(Schema, stream, new() { CompressionMethod = CompressionMethod.Zstd }, cancellationToken: cancellationToken))
                foreach (var file in source)
                {
                    var candles = await ReadOpenRowsAsync(file, period, cancellationToken);
                    if (candles.Length > 0) await WriteGroupAsync(writer, candles, days, cancellationToken);
                    rows += candles.Length;
                }

            // Closing the writer added the end of the file; it must be on the disk before the file gets its final name.
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path);
        logger.LogInformation("Wrote {Rows} daily candles from {From} to {Until}.", rows, period.From, period.Until);
    }

    // Reads one research file, checks its fingerprint and keeps only the candles inside the period.
    private static async Task<ResearchRow[]> ReadOpenRowsAsync(EvidenceDatasets.DatasetFile file, DayPeriod period, CancellationToken cancellationToken)
    {
        var content = await File.ReadAllBytesAsync(file.Path, cancellationToken);
        if (Convert.ToHexStringLower(SHA256.HashData(content)) != file.Sha256) throw new InvalidDataException("A daily research file no longer matches its checksum.");
        var rows = await ParquetSerializer.DeserializeAsync<ResearchRow>(new MemoryStream(content, writable: false), cancellationToken: cancellationToken);
        return rows.Data.Where(row => ExchangeDays.NewYorkDay(Time(row.Start)) is var day && day >= period.From && day <= period.Until)
            .OrderBy(row => row.Symbol, StringComparer.Ordinal).ThenBy(row => row.Start).ToArray();
    }

    // Writes the candles of one research file as one block, sorted by stock.
    private static async Task WriteGroupAsync(ParquetWriter writer, ResearchRow[] rows, ExchangeDays days, CancellationToken cancellationToken)
    {
        using var group = writer.CreateRowGroup();
        await group.WriteAsync(Symbol, Array.ConvertAll(rows, row => row.Symbol));
        await group.WriteAsync(SecurityId, Array.ConvertAll(rows, row => row.SecurityId));
        await group.WriteAsync(Timeframe, Array.ConvertAll(rows, _ => "1d"));
        await Write(Start, row => row.Start);
        await Write(End, row => Microseconds(days.CloseOf(ExchangeDays.NewYorkDay(Time(row.Start)))));
        await Write(Received, row => row.Received);
        await Write(Open, row => Price(row.Open, row.Scale));
        await Write(High, row => Price(row.High, row.Scale));
        await Write(Low, row => Price(row.Low, row.Scale));
        await Write(Close, row => Price(row.Close, row.Scale));
        await Write(Volume, row => row.Volume);
        await group.WriteAsync<double>(AveragePrice, Array.ConvertAll(rows, row => row.AveragePrice is { } price ? Price(price, row.Scale) : (double?)null), cancellationToken: cancellationToken);
        await group.WriteAsync<long>(TradeCount, Array.ConvertAll(rows, row => row.TradeCount), cancellationToken: cancellationToken);
        await group.WriteAsync(Adjustment, Array.ConvertAll(rows, _ => "raw"));
        await group.WriteAsync(Feed, Array.ConvertAll(rows, _ => "sip"));
        await group.WriteAsync(Arrival, Array.ConvertAll(rows, _ => "history"));
        group.CompleteValidate();

        // Writes one column that is never empty.
        async Task Write<T>(DataField field, Converter<ResearchRow, T> value) where T : struct =>
            await group.WriteAsync<T>(field, Array.ConvertAll(rows, value), cancellationToken: cancellationToken);
    }

    // One file per period, named after its days.
    private static string PathOf(string folder, DayPeriod period) => Path.Combine(folder, $"{period.From:yyyy-MM-dd}_{period.Until:yyyy-MM-dd}.parquet");

    private static DateTimeOffset Time(long microseconds) => DateTimeOffset.UnixEpoch.AddMicroseconds(microseconds);

    private static long Microseconds(DateTimeOffset time) => (time - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond;

    // Research files store prices as whole numbers with a fixed number of decimals.
    private static double Price(long units, int scale) => (double)(units / (decimal)Math.Pow(10, scale));
}
