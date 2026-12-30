using System.Security.Cryptography;
using System.Text.Json;

namespace TradingFlow.CandleService;

/// <summary>From when until when a stock was on at least one list. An empty start means before this was noted, an empty end means still.</summary>
public sealed record RegisteredPeriod(DateTimeOffset? FromUtc, DateTimeOffset? UntilUtc);

/// <summary>
/// How one stock's minutes of one session arrived. LaterDownloaded counts minutes that came more than three minutes after their end; the two times say when they
/// closed their gap. When a gap was noticed is not stored. LiveInRegularHours is true when every regular minute arrived in time or had no trades.
/// </summary>
public sealed record SessionStock(
    string Symbol, IReadOnlyList<RegisteredPeriod> Registered, DateTimeOffset? FirstLiveCandle, int LiveMinutes, int Corrections, int LaterDownloaded, DateTimeOffset? LaterDownloadedFirstUtc,
    DateTimeOffset? LaterDownloadedLastUtc, int MinutesWithoutTrades, int MissingMinutes, IReadOnlyList<MinuteGap> Missing, bool LiveInRegularHours);

/// <summary>
/// Gives one description of a finished session: which files hold it, their checksums, and for every stock what arrived when and what is missing. It is made once for
/// a dataset and never changes, so a finished comparison can always be repeated.
/// </summary>
public sealed class SessionAnswers(CandleFiles files, MinuteStore store, MinuteGaps gaps, TradingDays days, CandleServiceSettings settings, TimeProvider clock)
{
    private const string Contract = "session-minutes.v1";
    private const string NoTrades = "No trades";
    private const string Closed = "Market closed";
    private static readonly TimeOnly Open = new(9, 30);

    /// <summary>Adds the request to the pipe.</summary>
    public static void Map(RouteGroupBuilder pipe) => pipe.MapGet("/sessions/{date}", async (HttpContext context, SessionAnswers sessions, DateOnly date, string dataset) =>
        Results.Text(await sessions.ReadAsync(CandlePipe.ReaderOf(context), date, dataset, context.RequestAborted), "application/json"));

    /// <summary>Returns the stored description, or makes it on the first request.</summary>
    internal async Task<string> ReadAsync(Reader reader, DateOnly date, string datasetId, CancellationToken cancellationToken)
    {
        if (!store.IsOpen || !days.IsLoaded) throw new RequestRefused(503, "The service is starting.");
        // This also checks that the reader may see the days and that no file changed since the dataset was fixed.
        var dataset = JsonSerializer.Deserialize<DatasetAnswer>(files.ReadDataset(reader, datasetId), CandleFiles.Json)!;
        if (dataset is not { Timeframe: "1m", Adjustment: "raw" } || date != dataset.From || date != dataset.To) throw new RequestRefused(400, "Name a dataset of one-minute candles as traded for exactly this day.");
        var path = PathOf(date, datasetId, "session");
        if (File.Exists(path)) return await File.ReadAllTextAsync(path, cancellationToken);
        if (days.All.FirstOrDefault(day => day.Day == date) is not { } session) throw new RequestRefused(404, "The exchange was closed on this day.");
        // One stock's own history file can be there before the file of all stocks; the others would look as if they never traded.
        if (!dataset.Files.Any(file => Path.GetFileName(file.Path) == $"{date:yyyy-MM-dd}.parquet")) throw new RequestRefused(404, "The dataset lacks the finished file of this day's collected minutes. Make a new dataset when the file is there.");
        var rows = await ReadRowsAsync(dataset, session, cancellationToken);
        var registered = store.ReadRegistered();
        // Without named stocks these are all with a candle and all that were asked for on this day, so one without any candle is named too.
        var asked = dataset.Symbols.ValueKind == JsonValueKind.Array ? dataset.Symbols.Deserialize<string[]>()!
            : rows.Select(stock => stock.Key).Union(registered.Where(stock => During(session, stock).Any()).Select(stock => stock.Key)).ToArray();
        var stocks = asked.Order(StringComparer.Ordinal).Select(symbol => Describe(symbol, session, [.. rows[symbol]], registered[symbol])).ToArray();

        var gapPath = PathOf(date, datasetId, "gaps");
        FixedDatasets.SaveOnce(gapPath, JsonSerializer.Serialize(new { contract = "session-gaps.v1", date, dataset = datasetId, stocks = stocks.Select(stock => new { stock.Symbol, gaps = gaps.Find(stock.Symbol, date, date) }) }, CandleFiles.Json));
        FixedDatasets.SaveOnce(path, JsonSerializer.Serialize(new
        {
            contract = Contract, date, open = TradingDays.At(date, Open), close = session.Close, collected_from = session.Start, collected_until = session.End, dataset = datasetId, created_at_utc = clock.GetUtcNow(),
            candle_files = dataset.Files.Select(file => new { path = file.Path, sha256 = file.Sha256, rows = file.Rows }), gap_file = new { path = gapPath, sha256 = await ChecksumAsync(gapPath, cancellationToken) },
            highest_sequence = rows.SelectMany(stock => stock).Max(row => (long?)row.Sequence), stocks_live_in_regular_hours = stocks.Count(stock => stock.LiveInRegularHours), stocks
        }, CandleFiles.Json));
        return await File.ReadAllTextAsync(path, cancellationToken);
    }

    // Reads the day's rows from all files of the dataset; a stock that was listed later has a file of its own, whose rows have no number.
    private static async Task<ILookup<string, Candle>> ReadRowsAsync(DatasetAnswer dataset, TradingDay session, CancellationToken cancellationToken)
    {
        var rows = new List<Candle>();
        foreach (var file in dataset.Files) rows.AddRange((await CandleParquet.ReadAsync(file.Path, cancellationToken)).Where(row => row.Start >= session.Start && row.Start < session.End));
        return rows.DistinctBy(row => (row.Symbol, row.Start, row.Sequence)).ToLookup(row => row.Symbol, StringComparer.Ordinal);
    }

    // The times on lists that lie within the hours in which minutes are collected.
    private static IEnumerable<(DateTimeOffset? From, DateTimeOffset? Until)> During(TradingDay session, IEnumerable<(DateTimeOffset? From, DateTimeOffset? Until)> registered) =>
        registered.Where(period => (period.From is null || period.From < session.End) && (period.Until is null || period.Until > session.Start));

    // Counts one stock's minutes by the arrival of their first version; a correction does not make a minute late.
    private SessionStock Describe(string symbol, TradingDay session, Candle[] rows, IEnumerable<(DateTimeOffset? From, DateTimeOffset? Until)> registered)
    {
        var first = rows.GroupBy(row => row.Start).Select(minute => minute.MinBy(row => row.Sequence)!).OrderBy(row => row.Start).ToArray();
        var live = first.Where(row => row.Arrival == Arrival.Live).ToArray();
        var later = first.Where(row => row.Arrival != Arrival.Live).ToArray();
        var holes = gaps.Find(symbol, session.Day, session.Day);
        var missing = holes.Where(gap => gap.Reason is not (NoTrades or Closed)).ToArray();
        var regular = (From: TradingDays.At(session.Day, Open), Until: session.Close);
        return new(symbol, During(session, registered).Select(period => new RegisteredPeriod(period.From, period.Until)).ToArray(),
            live.FirstOrDefault()?.Start, live.Length, rows.Count(row => row.Arrival == Arrival.Correction), later.Length, later.MinBy(row => row.Received)?.Received, later.MaxBy(row => row.Received)?.Received,
            Minutes(holes.Where(gap => gap.Reason == NoTrades)), Minutes(missing), missing,
            rows.Length > 0 && !later.Any(row => row.Start >= regular.From && row.Start < regular.Until) && !missing.Any(gap => gap.From < regular.Until && gap.Until > regular.From));
    }

    // How many minutes the gaps have together.
    private static int Minutes(IEnumerable<MinuteGap> gaps) => (int)gaps.Sum(gap => (gap.Until - gap.From).TotalMinutes);

    // The checksum of a finished file.
    private static async Task<string> ChecksumAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken));
    }

    private string PathOf(DateOnly date, string datasetId, string kind) => Path.Combine(settings.ServiceRoot, "sessions", $"{date:yyyy-MM-dd}_{datasetId}_{kind}.json");
}
