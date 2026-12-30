namespace TradingFlow.CandleService;

/// <summary>
/// Goes through every configured source, inspects files it has not seen or that changed, and remembers what they hold.
/// Files that mix sealed and open days for every reader are only noted, never opened beyond their summary block.
/// </summary>
public sealed class FileInventory(
    CandleServiceSettings settings, CandleCatalogue catalogue, EvidenceDatasets datasets, HistoryCutWriter historyCut,
    TimeProvider clock, ILogger<FileInventory> logger, TradingDays? collectedDays = null) : BackgroundService
{
    private static readonly TimeSpan RepeatInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);
    private readonly Dictionary<string, SourceState> states = settings.Series.SelectMany(series => series.Sources)
        .ToDictionary(source => source.Name, _ => new SourceState("waiting", 0, 0, null));

    /// <summary>How far one source is: waiting, reading, ready or failed.</summary>
    public sealed record SourceState(string State, int Files, int NotGivenOut, string? Problem);

    /// <summary>A file as its source lists it. Expected values are known only for research datasets.</summary>
    private sealed record ListedFile(string Path, DayPeriod? Period = null, string? Sha256 = null, DateTimeOffset? ReceivedUntilUtc = null);

    /// <summary>The exchange calendar, once it could be read.</summary>
    public ExchangeDays? Days { get; internal set; }

    /// <summary>The state of every source by name.</summary>
    public IReadOnlyDictionary<string, SourceState> States
    {
        get { lock (states) return new Dictionary<string, SourceState>(states); }
    }

    /// <summary>Whether the data folder is there now, also between two rounds.</summary>
    public bool HasDataFolder => Directory.Exists(settings.DataRoot);

    /// <summary>Free space on the data drive, or null while it is away.</summary>
    public long? FreeGigabytes
    {
        get
        {
            try
            {
                return HasDataFolder ? new DriveInfo(settings.DataRoot).AvailableFreeSpace >> 30 : null;
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    /// <summary>Whether every source of a series has been gone through at least once since the start.</summary>
    public bool IsReady(SeriesSettings series) => States is var now && series.Sources.All(source => now[source.Name].State is "ready");

    /// <summary>Repeats the round until the service stops; a missing drive only delays it.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
            await Task.Delay(await TryRoundAsync(stoppingToken) ? RepeatInterval : RetryInterval, clock, stoppingToken);
    }

    /// <summary>Goes through all sources once. Returns false when a source or the drive could not be read, so the next try comes soon.</summary>
    internal async Task<bool> TryRoundAsync(CancellationToken cancellationToken)
    {
        try
        {
            // The folder must already exist: creating it could silently start a second store on the wrong drive.
            if (!Directory.Exists(settings.DataRoot)) throw new DirectoryNotFoundException();
            catalogue.Create();
            Days ??= await datasets.ReadCalendarAsync(cancellationToken);
            // The stored calendar ends with the research files; the days since then come from the calendar the service collects by.
            if (collectedDays is { IsLoaded: true }) Days = Days.Extend(collectedDays.All.Where(day => day.Close <= clock.GetUtcNow()).Select(day => (day.Day, day.Close)));
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("The candle data folder cannot be read. Error={ErrorType}", error.GetType().Name);
            foreach (var source in settings.Series.SelectMany(series => series.Sources)) SetState(source, new("failed", 0, 0, "The candle data folder cannot be read."));
            return false;
        }

        foreach (var source in settings.Series.SelectMany(series => series.Sources)) await ReadSourceAsync(source, Days, cancellationToken);
        return States.Values.All(source => source.State == "ready");
    }

    // Inspects one source; its failure never stops the others.
    private async Task ReadSourceAsync(SourceSettings source, ExchangeDays days, CancellationToken cancellationToken)
    {
        if (States[source.Name].State != "ready") SetState(source, new("reading", 0, 0, null));
        try
        {
            if (source.Kind == "history-cut") await historyCut.WriteMissingAsync(FolderOf(source), days, cancellationToken);
            var known = catalogue.ListFiles(source.Name);
            var listed = await ListAsync(source, known, cancellationToken);
            foreach (var file in listed)
                if (!IsUnchanged(file.Path, known)) await InspectAsync(source, file, cancellationToken);
            catalogue.Finish(source, listed.Select(file => file.Path));
            var files = catalogue.ListFiles(source.Name);
            var present = listed.Select(file => files[file.Path]).ToArray();
            SetState(source, new("ready", present.Length, present.Count(file => file.Problem is not null), null));
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            SetState(source, new("failed", 0, 0, $"The files could not be read ({error.GetType().Name})."));
            logger.LogWarning(error, "Candle source {Source} failed.", source.Name);
        }
    }

    // A research dataset never changes, so its long list with the expected checksums is read again only when a file is new or changed.
    private async Task<IReadOnlyList<ListedFile>> ListAsync(SourceSettings source, IReadOnlyDictionary<string, KnownFile> known, CancellationToken cancellationToken)
    {
        if (source.Kind != "evidence")
        {
            var pattern = source.Kind == "live-cache" ? "*.jsonl" : "*.parquet";
            // Before the first day is finished its folder does not exist.
            if (source.Kind == "collected" && !Directory.Exists(FolderOf(source))) return [];
            return Directory.EnumerateFiles(FolderOf(source), pattern, SearchOption.AllDirectories).Select(path => new ListedFile(path)).ToArray();
        }

        if (catalogue.IsFinished(source) && known.Keys.All(path => IsUnchanged(path, known))) return known.Keys.Select(path => new ListedFile(path)).ToArray();
        var files = await datasets.ListFilesAsync(source.Location, cancellationToken);
        return files.Select(file => new ListedFile(file.Path, new(ExchangeDays.NewYorkDay(file.FirstUtc), ExchangeDays.NewYorkDay(file.LastUtc)), file.Sha256, file.ReceivedUntilUtc)).ToArray();
    }

    // Inspects one file and stores the result; a file that cannot be read is stored with its problem and not given out.
    private async Task InspectAsync(SourceSettings source, ListedFile listed, CancellationToken cancellationToken)
    {
        var info = new FileInfo(listed.Path);
        var file = new KnownFile(source.Name, listed.Path, info.Exists ? info.Length : 0, info.LastWriteTimeUtc, default, default, null, 0, listed.ReceivedUntilUtc, null);
        try
        {
            var layout = LayoutOf(source);
            var period = listed.Period ?? (source.Kind == "live-cache" ? null : await ReadPeriodAsync(listed.Path, layout, cancellationToken));
            if (period is not null && !Reader.All.Any(reader => reader.MayRead(period.From, period.Until)))
            {
                catalogue.Save(file with { FirstDay = period.From, LastDay = period.Until, Problem = CandleFiles.HoldsSealedDays }, []);
                return;
            }

            var (sha256, stocks) = await CandleFileReader.InspectAsync(listed.Path, layout, cancellationToken);
            if (listed.Sha256 is not null && listed.Sha256 != sha256) throw new InvalidDataException("The file no longer matches its checksum.");
            if (layout == "candle-service") file = file with { ReceivedUntilUtc = await CandleFileReader.ReadReceivedUntilAsync(listed.Path, cancellationToken) };
            var (first, last) = PeriodOf(stocks);
            catalogue.Save(file with { FirstDay = first, LastDay = last, Sha256 = sha256, Rows = stocks.Sum(stock => stock.Rows) }, stocks);
        }
        catch (Exception error) when (error is not (OperationCanceledException or Microsoft.Data.Sqlite.SqliteException) && HasDataFolder)
        {
            logger.LogWarning(error, "The candle file {Path} cannot be used.", listed.Path);
            catalogue.Save(file with { Problem = $"The file is damaged or missing ({error.GetType().Name})." }, []);
        }
    }

    // The first and last day found in a file.
    private static (DateOnly First, DateOnly Last) PeriodOf(IReadOnlyList<StockYear> stocks)
    {
        if (stocks.Count == 0) throw new InvalidDataException("The file has no candles.");
        var days = stocks.SelectMany(stock => Enumerable.Range(0, DateTime.IsLeapYear(stock.Year) ? 366 : 365)
            .Select(offset => new DateOnly(stock.Year, 1, 1).AddDays(offset)).Where(stock.Days.Contains)).ToHashSet();
        return (days.Min(), days.Max());
    }

    // Reads the period of a Parquet file from its summary block.
    private static async Task<DayPeriod> ReadPeriodAsync(string path, string layout, CancellationToken cancellationToken)
    {
        var (first, last) = await CandleFileReader.ReadPeriodAsync(path, layout, cancellationToken);
        return new(first, last);
    }

    // A file with the same size and change time was already inspected; one that could not be read is tried again.
    private static bool IsUnchanged(string path, IReadOnlyDictionary<string, KnownFile> known) =>
        known.TryGetValue(path, out var file) && file.LastDay != default && file.Problem != CandleFiles.HoldsSealedDays
        && new FileInfo(path) is { Exists: true } now && now.Length == file.Length && now.LastWriteTimeUtc == file.ModifiedUtc.UtcDateTime;

    /// <summary>The name of the column format a source's files use.</summary>
    public static string LayoutOf(SourceSettings source) => source.Kind switch
    {
        "evidence" => "tradingflow-evidence",
        "history-cut" or "collected" => "candle-service",
        "live-cache" => "tradingflow-live-cache",
        _ => source.Kind
    };

    // Market Predictor's folders are in its own project; the others are in TradingFlow's data folder.
    private string FolderOf(SourceSettings source) =>
        Path.Combine(source.Kind == "market-predictor" ? settings.MarketPredictorRoot : settings.DataRoot, source.Location);

    // Publishes a source's state to requests running at the same time.
    private void SetState(SourceSettings source, SourceState state)
    {
        lock (states) states[source.Name] = state;
    }
}
