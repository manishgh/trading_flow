using System.Globalization;

namespace LeanOrbComparison;

public static class CsvInputs
{
    /// <summary>Loads only positively attested quiet intervals; missing files grant no quiet assumptions.</summary>
    public static (string Symbol, DateTimeOffset TimeUtc)[] Quiet(string path)
    {
        if (!File.Exists(path)) return [];
        return File.ReadLines(path).Where(line => !String.IsNullOrWhiteSpace(line) && !line.StartsWith("symbol,", StringComparison.OrdinalIgnoreCase))
            .Select(line => {
                var fields = line.Split(',');
                if (fields.Length != 2) throw new InvalidDataException("Expected quiet symbol,timeUtc.");
                var time = DateTimeOffset.Parse(fields[1], CultureInfo.InvariantCulture);
                if (time.Offset != TimeSpan.Zero || time.Second != 0 || time.Minute % 5 != 0) throw new InvalidDataException("Quiet interval must be a UTC five-minute start.");
                return (fields[0].Trim().ToUpperInvariant(), time);
            }).ToArray();
    }

    /// <summary>Writes parsed native data once into per-date subscription sources, preserving every decimal without rereading full histories per date.</summary>
    public static void WriteSubscriptionSlices(string directory, IEnumerable<Candle> source)
    {
        foreach (var group in source.GroupBy(bar => (bar.Symbol, Date: bar.TimeUtc.UtcDateTime.Date)))
        {
            var folder = Path.Combine(directory, group.Key.Symbol);
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder, group.Key.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".csv"),
                group.Select(bar => String.Join(",", bar.Symbol, bar.TimeUtc.ToString("O", CultureInfo.InvariantCulture),
                    bar.Open.ToString("G29", CultureInfo.InvariantCulture), bar.High.ToString("G29", CultureInfo.InvariantCulture),
                    bar.Low.ToString("G29", CultureInfo.InvariantCulture), bar.Close.ToString("G29", CultureInfo.InvariantCulture), bar.Volume.ToString("G29", CultureInfo.InvariantCulture))));
        }
    }

    /// <summary>Parses invariant decimal source values without changing timestamp meaning, prices or volume.</summary>
    public static Candle ParseCandle(string line)
    {
        var p = line.Split(',');
        if (p.Length != 7) throw new InvalidDataException("Expected symbol,timeUtc,open,high,low,close,volume.");
        var t = DateTimeOffset.Parse(p[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        decimal V(int i) => Decimal.Parse(p[i], NumberStyles.Number, CultureInfo.InvariantCulture);
        var result = new Candle(p[0].Trim().ToUpperInvariant(), t, V(2), V(3), V(4), V(5), V(6));
        if (t.Offset != TimeSpan.Zero || result.Open <= 0 || result.Low <= 0 || result.High < result.Low ||
            result.Open < result.Low || result.Open > result.High || result.Close < result.Low || result.Close > result.High || result.Volume < 0)
            throw new InvalidDataException("Invalid source candle; source gaps and invalid prices cannot be repaired by the algorithm.");
        return result;
    }

    /// <summary>Reads one ordered source file and refuses duplicate or reversed timestamps.</summary>
    public static Candle[] Candles(string path)
    {
        var rows = File.ReadLines(path).Where(line => !String.IsNullOrWhiteSpace(line) && !line.StartsWith("symbol,", StringComparison.OrdinalIgnoreCase)).Select(ParseCandle).ToArray();
        if (rows.Zip(rows.Skip(1)).Any(pair => pair.Second.TimeUtc <= pair.First.TimeUtc))
            throw new InvalidDataException("Source timestamps must be unique and strictly increasing: " + path);
        return rows;
    }

    /// <summary>Uses explicit authoritative UTC exchange bounds, including early closes, instead of weekday guesses.</summary>
    public static TradingSession[] Sessions(string path) => File.ReadLines(path)
        .Where(line => !String.IsNullOrWhiteSpace(line) && !line.StartsWith("date,", StringComparison.OrdinalIgnoreCase))
        .Select(line => line.Split(',')).Select(p => new TradingSession(DateOnly.ParseExact(p[0], "yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(p[1], CultureInfo.InvariantCulture), DateTimeOffset.Parse(p[2], CultureInfo.InvariantCulture)))
        .OrderBy(session => session.Date).ToArray();
}
