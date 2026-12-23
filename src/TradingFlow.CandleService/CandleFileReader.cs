using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Parquet;
using Parquet.Schema;

namespace TradingFlow.CandleService;

/// <summary>Reads only the stock and start time of every candle in a file; prices are never read here.</summary>
internal static class CandleFileReader
{
    /// <summary>The column names of each Parquet layout.</summary>
    private static readonly Dictionary<string, (string Symbol, string Start)> Columns = new()
    {
        ["tradingflow-evidence"] = ("symbol", "bar_start_utc_us"),
        ["market-predictor"] = ("ticker", "bar_start_utc"),
        ["candle-service"] = ("symbol", "start_utc_us")
    };

    /// <summary>Counts the candles per stock and year, marks the days that have any, and fingerprints the bytes it read.</summary>
    public static async Task<(string Sha256, IReadOnlyList<StockYear> Stocks)> InspectAsync(string path, string layout, CancellationToken cancellationToken)
    {
        await using var stream = Open(path);
        var content = new byte[stream.Length];
        await stream.ReadExactlyAsync(content, cancellationToken);
        var tally = new Tally();
        if (layout == "tradingflow-live-cache") CountLines(content, tally);
        else await CountRowsAsync(content, Columns[layout], tally, cancellationToken);
        return (Convert.ToHexStringLower(SHA256.HashData(content)), tally.Stocks);
    }

    /// <summary>The first and last day of a Parquet file from its summary block, without reading any candle.</summary>
    public static async Task<(DateOnly First, DateOnly Last)> ReadPeriodAsync(string path, string layout, CancellationToken cancellationToken)
    {
        var (first, last) = await ReadTimesAsync(path, Columns[layout].Start, cancellationToken);
        return (ExchangeDays.NewYorkDay(first), ExchangeDays.NewYorkDay(last));
    }

    /// <summary>When the last candle of a file written by this service was downloaded.</summary>
    public static async Task<DateTimeOffset> ReadReceivedUntilAsync(string path, CancellationToken cancellationToken) =>
        (await ReadTimesAsync(path, "received_utc_us", cancellationToken)).Last;

    // The first and last value of a time column from the summary block.
    private static async Task<(DateTimeOffset First, DateTimeOffset Last)> ReadTimesAsync(string path, string column, CancellationToken cancellationToken)
    {
        await using var stream = Open(path);
        await using var reader = await ParquetReader.CreateAsync(stream, cancellationToken: cancellationToken);
        var start = reader.Schema.DataFields.Single(field => field.Name == column);
        var times = new List<DateTimeOffset>();
        for (var group = 0; group < reader.RowGroupCount; group++)
        {
            using var rows = reader.OpenRowGroupReader(group);
            var summary = rows.GetStatistics(start);
            if (summary?.MinValue is null || summary.MaxValue is null) throw new InvalidDataException("The file has no summary of its times.");
            times.Add(Time(summary.MinValue));
            times.Add(Time(summary.MaxValue));
        }

        return times.Count == 0 ? throw new InvalidDataException("The file has no candles.") : (times.Min(), times.Max());
    }

    // Lets the app that owns the file keep writing to it.
    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);

    // Reads the two columns of every row group.
    private static async Task CountRowsAsync(byte[] content, (string Symbol, string Start) columns, Tally tally, CancellationToken cancellationToken)
    {
        await using var reader = await ParquetReader.CreateAsync(new MemoryStream(content, writable: false), cancellationToken: cancellationToken);
        var symbolField = reader.Schema.DataFields.Single(field => field.Name == columns.Symbol);
        var startField = reader.Schema.DataFields.Single(field => field.Name == columns.Start);
        for (var group = 0; group < reader.RowGroupCount; group++)
        {
            using var rows = reader.OpenRowGroupReader(group);
            var symbols = new string?[rows.RowCount];
            await rows.ReadAsync(symbolField, symbols, cancellationToken: cancellationToken);
            var starts = await ReadStartsAsync(rows, startField, cancellationToken);
            for (var row = 0; row < symbols.Length; row++)
                tally.Add(symbols[row] ?? throw new InvalidDataException("A candle has no stock."), starts[row]);
        }
    }

    // TradingFlow stores whole microseconds, Market Predictor a time type that may be empty.
    private static async Task<DateTimeOffset[]> ReadStartsAsync(ParquetRowGroupReader rows, DataField field, CancellationToken cancellationToken)
    {
        if (field.ClrType == typeof(long))
        {
            var numbers = new long[rows.RowCount];
            await rows.ReadAsync<long>(field, numbers, cancellationToken: cancellationToken);
            return Array.ConvertAll(numbers, number => Time(number));
        }

        var times = new DateTime?[rows.RowCount];
        if (field.IsNullable) await rows.ReadAsync<DateTime>(field, times, cancellationToken: cancellationToken);
        else
        {
            var filled = new DateTime[rows.RowCount];
            await rows.ReadAsync<DateTime>(field, filled, cancellationToken: cancellationToken);
            times = Array.ConvertAll(filled, time => (DateTime?)time);
        }

        return Array.ConvertAll(times, time => Time(time ?? throw new InvalidDataException("A candle has no time.")));
    }

    // Reads the two values from each line of a live cache file. The last line may still be being written, so it needs its end.
    private static void CountLines(byte[] content, Tally tally)
    {
        using var lines = new StreamReader(new MemoryStream(content, 0, Array.LastIndexOf(content, (byte)'\n') + 1, writable: false));
        while (lines.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            using var candle = JsonDocument.Parse(line);
            tally.Add(candle.RootElement.GetProperty("ticker").GetString()!, candle.RootElement.GetProperty("timestamp").GetDateTimeOffset());
        }
    }

    // Converts either stored form of a start time.
    private static DateTimeOffset Time(object value) => value switch
    {
        long microseconds => DateTimeOffset.UnixEpoch.AddMicroseconds(microseconds),
        DateTime time => new(DateTime.SpecifyKind(time, DateTimeKind.Utc)),
        _ => throw new InvalidDataException(String.Create(CultureInfo.InvariantCulture, $"Unknown time type {value.GetType().Name}."))
    };

    /// <summary>Collects counts and days per stock and year.</summary>
    private sealed class Tally
    {
        private readonly Dictionary<(string Symbol, int Year), (long Rows, YearDays Days)> stocks = [];

        public IReadOnlyList<StockYear> Stocks => stocks.Select(entry => new StockYear(entry.Key.Symbol, entry.Key.Year, entry.Value.Rows, entry.Value.Days)).ToArray();

        // Adds one candle.
        public void Add(string symbol, DateTimeOffset start)
        {
            var day = ExchangeDays.NewYorkDay(start);
            var key = (symbol, day.Year);
            var (rows, days) = stocks.TryGetValue(key, out var found) ? found : (0, new YearDays());
            days.Add(day);
            stocks[key] = (rows + 1, days);
        }
    }
}
