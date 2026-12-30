using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TradingFlow.CandleService;

/// <summary>Trading days without candles, first and last included, with exactly one reason.</summary>
public sealed record Gap(DateOnly From, DateOnly Until, string Reason, string? Symbol = null);

/// <summary>A file a reader may open. An empty download time means it is unknown. Rows counts the whole file; SymbolRows only the asked stock and year.</summary>
public sealed record FileAnswer(
    string Path, string Format, string Layout, string Adjustment, string? Filter, long Rows, long? SymbolRows, string Sha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? ReceivedUntilUtc);

/// <summary>Where one stock's candles of one year are and what is missing.</summary>
public sealed record FilesAnswer(string Symbol, string Timeframe, int Year, string Adjustment, bool Complete, IReadOnlyList<Gap> Gaps, IReadOnlyList<FileAnswer> Files);

/// <summary>Files that are not given out, so candles may exist that the answer does not have. Without days the period is unknown.</summary>
public sealed record Withheld(DateOnly? From, DateOnly? Until, int Files, string Reason)
{
    /// <summary>Whether such a file may hold candles of this day.</summary>
    public bool MayHold(DateOnly day) => From is null || day >= From && day <= Until;
}

/// <summary>What a reader wants to fix. Symbols is the word "all" or a list of stocks.</summary>
public sealed record DatasetRequest(string Timeframe, JsonElement Symbols, DateOnly From, DateOnly To, string Adjustment = "raw");

/// <summary>
/// A fixed list of files. The same content always has the same id, and an id never points to anything else.
/// An empty value for splits and dividends (actions version), the delay or the download time means it is not known.
/// </summary>
public sealed record DatasetAnswer(
    string? Id, string Timeframe, JsonElement Symbols, DateOnly From, DateOnly To, string Adjustment,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ActionsVersion, string Clock,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? KnownAfterSeconds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? ReceivedUntilUtc, IReadOnlyList<Gap> Gaps, IReadOnlyList<Withheld> NotGivenOut, IReadOnlyList<FileAnswer> Files);

/// <summary>A request that cannot be answered, with the reason in plain words.</summary>
public sealed class RequestRefused(int status, string message) : Exception(message)
{
    public int Status => status;
}

/// <summary>Answers where candles are. It knows nothing about how a program connects, so any connection can use it.</summary>
public sealed class CandleFiles(CandleServiceSettings settings, CandleCatalogue catalogue, FixedDatasets datasets, FileInventory inventory)
{
    /// <summary>Why a file is kept back that has sealed days.</summary>
    public const string HoldsSealedDays = "The file also holds sealed days.";

    private const string Changed = "The file changed or is gone; it is looked at again within the hour.";
    private const int MostListedStocks = 2_000;

    /// <summary>One way of writing for answers and stored datasets.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Lists the files of one stock and year that this reader may open.</summary>
    public FilesAnswer Find(Reader reader, string symbol, string timeframe, int year, string adjustment)
    {
        var series = SeriesOf(timeframe, adjustment);
        if (!IsSensible(year)) throw new RequestRefused(400, "Give a year such as 2023.");
        var period = new DayPeriod(new(year, 1, 1), new(year, 12, 31));
        if (reader.Sealed is not null && period.From >= reader.Sealed.From && period.Until <= reader.Sealed.Until) throw Closed(reader);
        var stock = symbol.Trim().ToUpperInvariant();
        var (found, changed) = FindParts(reader, stock, period, series, []);
        Withheld[] withheld = [.. FindWithheld(reader, series), .. CountChanged(changed)];
        if (found.Count == 0) throw new RequestRefused(404, $"No file that {reader.Name} may open has {stock} {timeframe} candles for {year}.");
        var gaps = FindGaps(reader, period, series, withheld, day => found.Any(part => part.Stock.Days.Contains(day)));
        return new(stock, timeframe, year, series.Adjustment, gaps.Count == 0, gaps,
            found.Select(part => Answer(part.File, series, $"symbol = '{stock}' and year = {year}", part.Stock.Rows)).ToArray());
    }

    /// <summary>Fixes the files for a period and stocks, and returns the stored text.</summary>
    public string CreateDataset(Reader reader, DatasetRequest request, CancellationToken cancellationToken = default)
    {
        if (String.IsNullOrWhiteSpace(request.Timeframe) || request.From == default || request.To == default)
            throw new RequestRefused(400, "Give timeframe, symbols, from and to.");
        var series = SeriesOf(request.Timeframe, request.Adjustment);
        if (request.From > request.To || !IsSensible(request.From.Year) || !IsSensible(request.To.Year)) throw new RequestRefused(400, "Give a period such as 2020-01-01 to 2023-12-31.");
        if (!reader.MayRead(request.From, request.To)) throw Closed(reader);
        var period = new DayPeriod(request.From, request.To);
        var stocks = StocksOf(request.Symbols);
        var (files, gaps, withheld) = stocks is null ? SelectAll(reader, period, series) : SelectStocks(reader, period, series, stocks, cancellationToken);
        if (files.Count == 0) throw new RequestRefused(404, "No file that this reader may open has these candles.");
        var received = files.Any(file => file.ReceivedUntilUtc is null) ? null : files.Max(file => file.ReceivedUntilUtc);
        var symbols = JsonSerializer.SerializeToElement(stocks is null ? "all" : (object)stocks);
        var filter = $"{(stocks is null ? "" : "symbol in symbols and ")}day from {period.From:yyyy-MM-dd} to {period.Until:yyyy-MM-dd}";
        var dataset = new DatasetAnswer(null, series.Timeframe, symbols, period.From, period.Until, series.Adjustment, null,
            reader.Clock, reader.KnownAfterSeconds.TryGetValue(series.Timeframe, out var delay) ? delay : null, received, gaps, withheld,
            files.Select(file => Answer(file, series, filter, null)).ToArray());
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(dataset, Json)));
        var id = $"candles-{series.Timeframe}-{fingerprint[..24]}";
        datasets.Save(id, JsonSerializer.Serialize(dataset with { Id = id }, Json));
        return datasets.Find(id)!;
    }

    /// <summary>Returns a fixed dataset, unless one of its files changed since: then the same numbers cannot be promised.</summary>
    public string ReadDataset(Reader reader, string id)
    {
        var content = datasets.Find(id) ?? throw new RequestRefused(404, "There is no dataset with this id.");
        var dataset = JsonSerializer.Deserialize<DatasetAnswer>(content, Json)!;
        if (!reader.MayRead(dataset.From, dataset.To)) throw Closed(reader);
        var known = SeriesOf(dataset.Timeframe, dataset.Adjustment).Sources.SelectMany(source => catalogue.ListFiles(source.Name)).ToDictionary(StringComparer.OrdinalIgnoreCase);
        foreach (var file in dataset.Files)
        {
            if (!known.TryGetValue(file.Path, out var now) || now.Sha256 != file.Sha256 || !IsStillThere(now)) throw new RequestRefused(409, $"This file changed or is gone since the dataset was fixed: {file.Path}");
            if (!reader.MayRead(now.FirstDay, now.LastDay)) throw Closed(reader);
        }

        return content;
    }

    // Finds the asked series and makes sure all its files were gone through, so an answer can never lack some by accident.
    private SeriesSettings SeriesOf(string timeframe, string adjustment)
    {
        var offered = settings.Series.Where(series => series.Timeframe == timeframe).ToArray();
        var series = offered.FirstOrDefault(series => series.Adjustment == adjustment) ?? throw new RequestRefused(404,
            $"There are no {timeframe} candles with adjustment '{adjustment}'. Available: {String.Join(", ", (offered.Length > 0 ? offered : settings.Series).Select(series => $"{series.Timeframe} {series.Adjustment}"))}.");
        return inventory.IsReady(series) ? series : throw new RequestRefused(503, "The service is still going through these files. Its health page shows how far it is.");
    }

    // Splits a stock's files that this reader may open into those still there and those that changed since they were inspected.
    // Each file is checked on disk once per request, however many stocks it holds.
    private (List<(KnownFile File, StockYear Stock)> Found, KnownFile[] Changed) FindParts(
        Reader reader, string stock, DayPeriod period, SeriesSettings series, Dictionary<string, bool> isStillThere)
    {
        var parts = catalogue.Find(stock, period.From.Year, period.Until.Year, series.Sources.Select(source => source.Name).ToArray())
            .Where(part => IsAllowed(reader, part.File)).ToArray();
        foreach (var part in parts.Where(part => !isStillThere.ContainsKey(part.File.Path))) isStillThere[part.File.Path] = IsStillThere(part.File);
        return (parts.Where(part => isStillThere[part.File.Path]).ToList(), parts.Where(part => !isStillThere[part.File.Path]).Select(part => part.File).ToArray());
    }

    // Every open file that touches the period; its gaps are the days no file reaches.
    private (IReadOnlyList<KnownFile> Files, IReadOnlyList<Gap> Gaps, IReadOnlyList<Withheld> Withheld) SelectAll(Reader reader, DayPeriod period, SeriesSettings series)
    {
        var there = series.Sources.SelectMany(source => catalogue.ListFiles(source.Name).Values)
            .Where(file => IsAllowed(reader, file) && file.FirstDay <= period.Until && file.LastDay >= period.From)
            .OrderBy(file => file.FirstDay).ThenBy(file => file.Path, StringComparer.Ordinal).ToLookup(IsStillThere);
        Withheld[] withheld = [.. FindWithheld(reader, series), .. CountChanged(there[false])];
        var ranges = there[true].Select(file => (file.FirstDay, file.LastDay)).Distinct().ToArray();
        return (there[true].ToArray(), FindGaps(reader, period, series, withheld, day => ranges.Any(range => day >= range.FirstDay && day <= range.LastDay)), Touching(withheld, period));
    }

    // The open files of the named stocks, with each stock's own gaps.
    private (IReadOnlyList<KnownFile> Files, IReadOnlyList<Gap> Gaps, IReadOnlyList<Withheld> Withheld) SelectStocks(
        Reader reader, DayPeriod period, SeriesSettings series, string[] stocks, CancellationToken cancellationToken)
    {
        var files = new Dictionary<string, KnownFile>(StringComparer.OrdinalIgnoreCase);
        var isStillThere = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var always = FindWithheld(reader, series);
        var allChanged = new List<KnownFile>();
        var gaps = new List<Gap>();
        foreach (var stock in stocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (parts, changed) = FindParts(reader, stock, period, series, isStillThere);
            Withheld[] withheld = [.. always, .. CountChanged(changed)];
            foreach (var part in parts.Where(part => part.File.FirstDay <= period.Until && part.File.LastDay >= period.From)) files.TryAdd(part.File.Path, part.File);
            allChanged.AddRange(changed);
            gaps.AddRange(FindGaps(reader, period, series, withheld, day => parts.Any(part => part.Stock.Year == day.Year && part.Stock.Days.Contains(day)))
                .Select(gap => gap with { Symbol = stock }));
        }

        return (files.Values.OrderBy(file => file.FirstDay).ThenBy(file => file.Path, StringComparer.Ordinal).ToArray(), gaps, Touching([.. always, .. CountChanged(allChanged)], period));
    }

    // Joins neighbouring trading days without candles into gaps with one reason each.
    private List<Gap> FindGaps(Reader reader, DayPeriod period, SeriesSettings series, IReadOnlyList<Withheld> withheld, Func<DateOnly, bool> hasCandles)
    {
        var days = inventory.Days!;
        var gaps = new List<Gap>();
        var isOpen = false;
        foreach (var day in days.Between(period.From, period.Until))
        {
            var reason = hasCandles(day) ? null : reader.IsSealed(day) ? "Sealed for this reader"
                : withheld.FirstOrDefault(files => files.MayHold(day)) is { } hidden ? $"May be in a file that is not given out. {hidden.Reason}" : series.MissingReason;
            if (reason is not null && isOpen && gaps[^1].Reason == reason) gaps[^1] = gaps[^1] with { Until = day };
            else if (reason is not null) gaps.Add(new(day, day, reason));
            isOpen = reason is not null;
        }

        var firstUnchecked = days.LastDay.AddDays(1) > period.From ? days.LastDay.AddDays(1) : period.From;
        if (firstUnchecked <= period.Until) gaps.Add(new(firstUnchecked, period.Until, $"Not checked: the stored exchange calendar ends on {days.LastDay:yyyy-MM-dd}"));
        return gaps;
    }

    // Counts the files of a series that this reader does not get, by period and reason.
    private IReadOnlyList<Withheld> FindWithheld(Reader reader, SeriesSettings series) => series.Sources.SelectMany(source => catalogue.CountByPeriod(source.Name))
        .Where(files => files.Problem is not null || !reader.MayRead(files.FirstDay, files.LastDay))
        .Select(files => files.LastDay == default ? new Withheld(null, null, files.Files, files.Problem!) : new(files.FirstDay, files.LastDay, files.Files, files.Problem ?? HoldsSealedDays)).ToArray();

    // Counts files that are no longer what was inspected.
    private static IEnumerable<Withheld> CountChanged(IEnumerable<KnownFile> files) => files.DistinctBy(file => file.Path).GroupBy(file => (file.FirstDay, file.LastDay))
        .Select(group => new Withheld(group.Key.FirstDay, group.Key.LastDay, group.Count(), Changed));

    // Keeps the withheld files that may matter for a period.
    private static Withheld[] Touching(IEnumerable<Withheld> withheld, DayPeriod period) =>
        withheld.Where(files => files.From is null || files.From <= period.Until && files.Until >= period.From).ToArray();

    // Keeps a mistyped year from starting endless work.
    private static bool IsSensible(int year) => year is >= 1990 and <= 2100;

    // Reads the word "all" or a list of stocks; null means all.
    private static string[]? StocksOf(JsonElement symbols)
    {
        if (symbols.ValueKind == JsonValueKind.String && symbols.GetString() == "all") return null;
        if (symbols.ValueKind != JsonValueKind.Array || symbols.EnumerateArray().Any(symbol => symbol.ValueKind != JsonValueKind.String))
            throw new RequestRefused(400, "Symbols must be \"all\" or a list of stocks.");
        var stocks = symbols.EnumerateArray().Select(symbol => symbol.GetString()!.Trim().ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal).ToArray();
        return stocks.Length is > 0 and <= MostListedStocks ? stocks : throw new RequestRefused(400, $"Name between 1 and {MostListedStocks} stocks, or \"all\".");
    }

    // A file is given out only when it is undamaged and wholly outside the reader's sealed period.
    private static bool IsAllowed(Reader reader, KnownFile file) => file.Problem is null && reader.MayRead(file.FirstDay, file.LastDay);

    // Whether the file on disk is still the one that was inspected.
    private static bool IsStillThere(KnownFile file) =>
        new FileInfo(file.Path) is { Exists: true } now && now.Length == file.Length && now.LastWriteTimeUtc == file.ModifiedUtc.UtcDateTime;

    // Describes a file for the reader.
    private FileAnswer Answer(KnownFile file, SeriesSettings series, string filter, long? symbolRows) => new(
        file.Path, file.Path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ? "json lines" : "parquet",
        FileInventory.LayoutOf(series.Sources.Single(source => source.Name == file.Source)), series.Adjustment, filter, file.Rows, symbolRows, file.Sha256!, file.ReceivedUntilUtc);

    private static RequestRefused Closed(Reader reader) => new(403,
        $"This touches {reader.Sealed!.From:yyyy-MM-dd} to {reader.Sealed!.Until:yyyy-MM-dd}, which is sealed for {reader.Name} so that finished work can be tested on unseen prices.");
}
