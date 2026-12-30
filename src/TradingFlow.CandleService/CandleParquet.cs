using System.Text.Json.Serialization;
using Parquet;
using Parquet.Schema;
using Parquet.Serialization;
using static TradingFlow.CandleService.StoredTime;

namespace TradingFlow.CandleService;

/// <summary>Writes and reads the finished candle files of this service. A finished file is never written again.</summary>
public static class CandleParquet
{
    private static readonly DataField Symbol = new DataField<string>("symbol"), SecurityId = new DataField<string>("security_id"),
        Timeframe = new DataField<string>("timeframe"), Adjustment = new DataField<string>("adjustment"), Feed = new DataField<string>("feed"),
        Arrival = new DataField<string>("arrival");
    // Times are whole numbers: for time columns the Parquet library writes summaries that make other programs skip rows.
    private static readonly DataField Start = new DataField<long>("start_utc_us"), End = new DataField<long>("end_utc_us"), Received = new DataField<long>("received_utc_us");
    private static readonly DataField Open = new DataField<double>("open"), High = new DataField<double>("high"), Low = new DataField<double>("low"),
        Close = new DataField<double>("close"), AveragePrice = new DataField<double?>("average_price");
    private static readonly DataField Volume = new DataField<long>("volume"), TradeCount = new DataField<long?>("trade_count"), Sequence = new DataField<long?>("sequence");
    private static readonly ParquetSchema Schema = new(Symbol, SecurityId, Timeframe, Start, End, Received, Open, High, Low, Close,
        Volume, AveragePrice, TradeCount, Adjustment, Feed, Arrival, Sequence);

    /// <summary>
    /// Writes every group of candles as one block, under a temporary name first. The file gets its final name only after it was
    /// read back with the same number of candles, so a half-written file can never be taken for a finished one.
    /// </summary>
    public static async Task<long> WriteAsync(string path, IAsyncEnumerable<IReadOnlyList<Candle>> groups, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".writing";
        long rows = 0;
        await using (var stream = File.Create(temporary))
        {
            await using (var writer = await ParquetWriter.CreateAsync(Schema, stream, new() { CompressionMethod = CompressionMethod.Zstd }, cancellationToken: cancellationToken))
                await foreach (var group in groups.WithCancellation(cancellationToken))
                {
                    if (group.Count > 0) await WriteGroupAsync(writer, group, cancellationToken);
                    rows += group.Count;
                }

            // Closing the writer added the end of the file; it must be on the disk before the file gets its final name.
            stream.Flush(flushToDisk: true);
        }

        var (_, stocks) = await CandleFileReader.InspectAsync(temporary, "candle-service", cancellationToken);
        if (stocks.Sum(stock => stock.Rows) != rows) throw new InvalidDataException("The new candle file does not hold what was written.");
        File.Move(temporary, path);
        return rows;
    }

    /// <summary>Reads all candles of a finished file.</summary>
    public static async Task<IReadOnlyList<Candle>> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var rows = await ParquetSerializer.DeserializeAsync<Row>(stream, cancellationToken: cancellationToken);
        return rows.Data.Select(row => new Candle(row.Symbol!, row.Timeframe!, Time(row.Start), Time(row.End), Time(row.Received), row.Open, row.High, row.Low, row.Close,
            row.Volume, row.AveragePrice, row.TradeCount, row.Arrival!, row.Sequence) { SecurityId = row.SecurityId, Adjustment = row.Adjustment ?? "raw" }).ToArray();
    }

    // Writes one block, column by column.
    private static async Task WriteGroupAsync(ParquetWriter writer, IReadOnlyList<Candle> candles, CancellationToken cancellationToken)
    {
        var rows = candles as Candle[] ?? candles.ToArray();
        using var group = writer.CreateRowGroup();
        await group.WriteAsync(Symbol, Array.ConvertAll(rows, row => row.Symbol));
        await group.WriteAsync(SecurityId, Array.ConvertAll(rows, row => row.SecurityId));
        await group.WriteAsync(Timeframe, Array.ConvertAll(rows, row => row.Timeframe));
        await Write(Start, row => Microseconds(row.Start));
        await Write(End, row => Microseconds(row.End));
        await Write(Received, row => Microseconds(row.Received));
        await Write(Open, row => row.Open);
        await Write(High, row => row.High);
        await Write(Low, row => row.Low);
        await Write(Close, row => row.Close);
        await Write(Volume, row => row.Volume);
        await WriteOptional(AveragePrice, row => row.AveragePrice);
        await WriteOptional(TradeCount, row => row.TradeCount);
        await group.WriteAsync(Adjustment, Array.ConvertAll(rows, row => row.Adjustment));
        await group.WriteAsync(Feed, Array.ConvertAll(rows, _ => "sip"));
        await group.WriteAsync(Arrival, Array.ConvertAll(rows, row => row.Arrival));
        await WriteOptional(Sequence, row => row.Sequence);
        group.CompleteValidate();

        // Writes one column that is never empty.
        async Task Write<T>(DataField field, Converter<Candle, T> value) where T : struct =>
            await group.WriteAsync<T>(field, Array.ConvertAll(rows, value), cancellationToken: cancellationToken);

        // Writes one column that can be empty.
        async Task WriteOptional<T>(DataField field, Converter<Candle, T?> value) where T : struct =>
            await group.WriteAsync<T>(field, Array.ConvertAll(rows, value), cancellationToken: cancellationToken);
    }

    /// <summary>The columns of a finished file.</summary>
    private sealed class Row
    {
        [JsonPropertyName("symbol")] public string? Symbol { get; set; }
        [JsonPropertyName("security_id")] public string? SecurityId { get; set; }
        [JsonPropertyName("timeframe")] public string? Timeframe { get; set; }
        [JsonPropertyName("start_utc_us")] public long Start { get; set; }
        [JsonPropertyName("end_utc_us")] public long End { get; set; }
        [JsonPropertyName("received_utc_us")] public long Received { get; set; }
        [JsonPropertyName("open")] public double Open { get; set; }
        [JsonPropertyName("high")] public double High { get; set; }
        [JsonPropertyName("low")] public double Low { get; set; }
        [JsonPropertyName("close")] public double Close { get; set; }
        [JsonPropertyName("volume")] public long Volume { get; set; }
        [JsonPropertyName("average_price")] public double? AveragePrice { get; set; }
        [JsonPropertyName("trade_count")] public long? TradeCount { get; set; }
        [JsonPropertyName("arrival")] public string? Arrival { get; set; }
        [JsonPropertyName("adjustment")] public string? Adjustment { get; set; }
        [JsonPropertyName("sequence")] public long? Sequence { get; set; }
    }
}
