using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TradingFlow.Data.Csv;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Indicators;

/// <summary>Reads hash-verified immutable archive files after a change of storage volume.</summary>
internal sealed class ArchivedSources(string original, string relocated)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public string OriginalRoot { get; } = Path.GetFullPath(original);
    public string RelocatedRoot { get; } = Path.GetFullPath(relocated);

    // Map only files below the declared archive root and never rewrite frozen evidence records.
    private string Map(string path)
    {
        var relative = Path.GetRelativePath(OriginalRoot, Path.GetFullPath(path));
        if (relative.StartsWith(".." + Path.DirectorySeparatorChar) || relative == ".." || Path.IsPathRooted(relative))
            throw new InvalidDataException("Pinned source outside the declared original archive root.");
        return Path.Combine(RelocatedRoot, relative);
    }

    // Hold a read lease on the normalized bytes while checking every source receipt listed in the frozen manifest.
    private async Task<FileStream> OpenVerified(PreparedMarketDataVersion v)
    {
        var bytes = await File.ReadAllBytesAsync(Map(v.ManifestPath));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(v.ManifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Archived manifest checksum differs.");
        var m = JsonSerializer.Deserialize<JsonElement>(bytes);
        if (m.GetProperty("schemaVersion").GetInt32() != 1 ||
            m.GetProperty("requestSha256").GetString() != (v.SourceRequestSha256 ?? v.RequestSha256) ||
            !m.GetProperty("parserVersion").GetString()!.StartsWith("prepared_csv_v3+", StringComparison.Ordinal))
            throw new InvalidDataException("Unsupported archived prepared source.");
        var files = m.GetProperty("files").Deserialize<PreparedMarketDataEvidenceFile[]>(Json)!;
        if (files.Length < 2 || !StringComparer.OrdinalIgnoreCase.Equals(files[0].Path,v.DataPath) ||
            !StringComparer.OrdinalIgnoreCase.Equals(files[0].Sha256,v.ContentSha256))
            throw new InvalidDataException("Archived normalized data is not bound by the source receipt.");
        var data = new FileStream(Map(v.DataPath), FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            foreach (var (file, i) in files.Select((value, index) => (value, index)))
            {
                using var extra = i == 0 ? null : File.OpenRead(Map(file.Path));
                var stream = extra ?? data;
                if (stream.Length != file.Length || !Convert.ToHexString(await SHA256.HashDataAsync(stream)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Archived source file differs: " + file.Path);
            }
            data.Position = 0;
            return data;
        }
        catch { data.Dispose(); throw; }
    }

    // Keep the original provider's open/close hours and explicitly filter a containing calendar to its admitted dates.
    public async Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> CalendarAsync(PreparedMarketDataVersion v)
    {
        await using var stream = await OpenVerified(v);
        var doc = await JsonSerializer.DeserializeAsync<JsonElement>(stream);
        var first = DateOnly.FromDateTime(v.StartUtc.UtcDateTime);
        var last = DateOnly.FromDateTime(v.EndUtc.UtcDateTime);
        var sessions = doc.GetProperty("sessions").Deserialize<MarketSessionSchedule[]>(Json)!
            .Where(day => day.TradeDate >= first && day.TradeDate <= last).ToDictionary(day => day.TradeDate);
        if (sessions.Count != v.RowCount || sessions.Count != last.DayNumber - first.DayNumber + 1)
            throw new InvalidDataException("Archived calendar has incomplete date coverage.");
        return sessions;
    }

    // The prepared_csv_v3 rows contain only unquoted ticker/ISO/decimal/token columns; reject unfamiliar schemas.
    public async Task<IReadOnlyList<OhlcvBar>> BarsAsync(PreparedMarketDataVersion v)
    {
        await using var stream = await OpenVerified(v);
        using var reader = new StreamReader(stream);
        if (await reader.ReadLineAsync() != "ticker,timestamp,open,high,low,close,volume,data_feed,adjustment_policy,known_at_utc,coverage_verified_through_utc")
            throw new InvalidDataException("Unknown archived price schema.");
        var rows = new List<OhlcvBar>();
        while (await reader.ReadLineAsync() is { } line)
        {
            var c = line.Split(',');
            if (c.Length != 11 || c[0] != v.Ticker || c[7] != v.DataFeed || c[8] != v.AdjustmentPolicy)
                throw new InvalidDataException("Archived CSV provenance differs from the selection.");
            var at = DateTimeOffset.Parse(c[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            if (at < v.StartUtc || at >= v.EndUtc) continue;
            decimal Number(int n) => decimal.Parse(c[n], NumberStyles.Float, CultureInfo.InvariantCulture);
            rows.Add(new(v.Ticker, at, v.Timeframe, Number(2), Number(3), Number(4), Number(5), Number(6), c[7], c[8]));
        }
        if (rows.Count != v.RowCount) throw new InvalidDataException("Archived price slice has a different row count.");
        return rows;
    }
}
