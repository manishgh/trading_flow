using System.Collections.Concurrent;
using TradingFlow.Alpaca;
using TradingFlow.Application.Preparation;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Signals;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Web.Services.Desk;

namespace TradingFlow.Web.Services.Signals;

/// <summary>One strategy of the desk's settings with the evening lists it is checked on.</summary>
public sealed record StrategyOnLists(AuthorizedRuntimeStrategy Strategy, string GroupName, IReadOnlyList<DeskSource> Screens)
{
    /// <summary>The name in links, settings and notes, for example "technical.minervini-vcp@1.0.0".</summary>
    public string Key => $"{Strategy.Identity.StrategyId}@{Strategy.Identity.SemanticVersion}";

    /// <summary>Names of screens in the settings that are no longer saved, for example after renaming one.</summary>
    public IReadOnlyList<string> LostScreens { get; init; } = [];

    /// <summary>Stocks or funds that are checked together with the lists; a night without its list checks them neither.</summary>
    public IReadOnlyList<string> Symbols { get; init; } = [];

    /// <summary>Whether only <see cref="Symbols"/> are checked. The lists then only say whether the evening was saved.</summary>
    public bool IsForSymbolsOnly { get; init; }

    /// <summary>Whether the desk shows a stock's catalyst beside the rules; the check itself does not read it.</summary>
    public bool ShowsCatalyst { get; init; }
}

/// <summary>What one strategy says about one stock of its evening list.</summary>
public sealed record ListedStockCheck(StrategyOnLists Strategy, string ListName, StockDayCheck Check);

/// <summary>
/// Checks every stock of the saved evening lists for the strategies that configs/desk-groups.json names, once a day after midnight in New York,
/// when the last day's candle is final. New signals go into the signal record. It places no orders, and no order code reads it.
/// </summary>
public sealed class StrategySignalBook(DeskSources desk, StrategyArtifactCatalog artifacts, ConfigCatalogService profiles, IStockStrategyEvidenceLoader evidence, IPreparationCalendar calendar,
    IStrategySignalStore store, SignalFactReader facts, TimeProvider clock, ILogger<StrategySignalBook> logger) : BackgroundService
{
    /// <summary>The source name of this check in the notes.</summary>
    public const string Source = "signal check";
    // The candle of a day ends at midnight; the margin lets Alpaca finish it.
    private static readonly TimeSpan AfterMidnight = TimeSpan.FromMinutes(5);
    // Stocks with a missing fact are asked again this often: seldom in the night, more often after the open, when the VIX close appears.
    private static readonly TimeSpan NightRetry = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DayRetry = TimeSpan.FromMinutes(10);
    // How long after the open missing facts are still asked for. FRED publishes the VIX close of the day before a few minutes after the open.
    private static readonly TimeSpan LastLook = TimeSpan.FromHours(2);
    // Stocks per Alpaca request round; small, so that a slow answer loses little.
    private const int BatchSize = 25;
    // After this many failed rounds in a row the rest waits for the next attempt.
    private const int MostFailures = 2;
    // Calendar days in which days without a check are looked for.
    private const int DaysBack = 30;
    private readonly ConcurrentDictionary<string, Round> rounds = new(StringComparer.Ordinal);
    // Notes about a whole day that this process has already written; the database keeps only the first one anyway.
    private readonly HashSet<(string Strategy, DateOnly Day, string Reason)> noted = [];

    // The state of one strategy: which day and list it was checked for, the results, and whether they are in the database. Nothing more is asked once it is finished.
    private sealed record Round(DateOnly Day, DateTimeOffset ListSavedAtUtc, DateTimeOffset TriedAtUtc, bool IsFinished, IReadOnlyDictionary<string, ListedStockCheck> Checks, bool IsSaved = false);

    // The last finished trading day, the moment its candle is final, the next open, and the trading days before it.
    private sealed record Moment(DateOnly Day, DateTimeOffset ClosedAtUtc, DateTimeOffset FinalAtUtc, DateTimeOffset NextOpenUtc, IReadOnlyList<DateOnly> Earlier);

    /// <summary>All strategies' results for one stock; empty when it is on no strategy's list or not checked yet.</summary>
    public IReadOnlyList<ListedStockCheck> Find(string symbol) => rounds.OrderBy(round => round.Key, StringComparer.Ordinal)
        .Select(round => round.Value.Checks.GetValueOrDefault(DeskSources.SameStock(symbol))).OfType<ListedStockCheck>().ToArray();

    /// <summary>The strategies named in the settings. A name that is not in the strategy catalogue is logged as an error and left out; the others go on.</summary>
    public async Task<IReadOnlyList<StrategyOnLists>> StrategiesAsync(CancellationToken cancellationToken) =>
        (await desk.StrategyScreensAsync(cancellationToken)).GroupBy(item => item.Strategy, StringComparer.Ordinal).Select(TryResolve).OfType<StrategyOnLists>().ToArray();

    /// <summary>
    /// The paper profile's data settings without its fixed candle sizes, so that only the candles a strategy uses are downloaded: for daily strategies the
    /// daily candles that backtests use, not hourly ones.
    /// </summary>
    internal static BacktestRunConfig? Settings(ConfigCatalogService profiles) => profiles.DefaultPaperConfig()?.Config is { } profile ? profile with { Intervals = [] } : null;

    /// <summary>Checks what is due now. A second call at the same time of day costs no request.</summary>
    internal async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        if (Settings(profiles) is not { } profile) return;
        var now = clock.GetUtcNow();
        if (await FindMomentAsync(now, cancellationToken) is not { } moment) return;
        foreach (var strategy in await StrategiesAsync(cancellationToken))
        {
            try
            {
                await NoteDaysOffAsync(strategy, moment, now, cancellationToken);
                await CheckAsync(strategy, profile, moment, now, cancellationToken);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "The stocks of {Strategy} could not be checked; the next attempt follows in a minute.", strategy.Key);
            }
        }
    }

    // Looks once a minute whether something is due.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "The strategy signals could not be checked; the next attempt follows in a minute.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // Reads one strategy's evening lists and checks what has no result yet.
    private async Task CheckAsync(StrategyOnLists strategy, BacktestRunConfig profile, Moment moment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (strategy.LostScreens.Count > 0)
            await NoteDayAsync(strategy, moment.Day, "lost_screen", $"Not saved under this name any longer: {String.Join(", ", strategy.LostScreens)}.", now, cancellationToken);
        if (strategy.Screens.Count == 0) return;
        var lists = new List<DeskSelection>();
        foreach (var screen in strategy.Screens) lists.Add(await desk.ResolveAsync(screen.Key, cancellationToken));
        if (await FindListTimeAsync(strategy, lists, moment, now, cancellationToken) is not { } saved) return;

        var known = rounds.GetValueOrDefault(strategy.Key) is { } round && round.Day == moment.Day && round.ListSavedAtUtc == saved ? round : null;
        // A failed save is tried again on its own; the candles are not loaded a second time for it.
        if (known is { IsSaved: false }) known = await SaveRoundAsync(strategy, known, moment, cancellationToken);
        var namesOf = (strategy.IsForSymbolsOnly ? [] : lists).SelectMany(list => list.AllSymbols.Select(symbol => (Symbol: DeskSources.SameStock(symbol), list.Source.Name)))
            .Concat(strategy.Symbols.Select(symbol => (Symbol: DeskSources.SameStock(symbol), Name: strategy.GroupName))).ToLookup(item => item.Symbol, item => item.Name, StringComparer.Ordinal);
        var open = Unanswered(namesOf.Select(stock => stock.Key), known?.Checks);
        if (known is not null && !IsDue(known, open.Length, moment, now)) return;

        var checks = new Dictionary<string, ListedStockCheck>(known?.Checks ?? new Dictionary<string, ListedStockCheck>(), StringComparer.Ordinal);
        foreach (var check in await LoadAllAsync(strategy, profile, open, moment.FinalAtUtc, cancellationToken))
            checks[check.Symbol] = new(strategy, String.Join(" · ", namesOf[check.Symbol].Distinct()), check);
        var isFinished = now >= moment.NextOpenUtc + LastLook || now >= moment.NextOpenUtc && Unanswered(checks.Keys, checks).Length == 0;
        // The desk shows the results even while the database cannot be written.
        rounds[strategy.Key] = new(moment.Day, saved, now, isFinished, checks);
        await SaveRoundAsync(strategy, rounds[strategy.Key], moment, cancellationToken);
        logger.LogInformation("{Strategy}: {Count} stocks checked for {Day}, {Signals} signals, {Missing} without data.", strategy.Key, checks.Count, moment.Day,
            checks.Values.Count(item => item.Check.State == "signal"), checks.Values.Count(item => item.Check.State == "missing"));
    }

    // Writes a round's signals and notes and marks it as saved. When the database refuses, the round stays unsaved and the next minute tries again.
    private async Task<Round> SaveRoundAsync(StrategyOnLists strategy, Round round, Moment moment, CancellationToken cancellationToken)
    {
        await SaveAsync(strategy, round.Checks, moment, round.IsFinished, cancellationToken);
        return rounds[strategy.Key] = round with { IsSaved = true };
    }

    // When the evening lists of this day were saved, or null when there is nothing to check now.
    private async Task<DateTimeOffset?> FindListTimeAsync(StrategyOnLists strategy, IReadOnlyList<DeskSelection> lists, Moment moment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // A list that cannot be read now may be readable in a minute; the last results stay until then.
        var error = lists.Select(list => list.Error).FirstOrDefault(text => text is not null);
        var saved = error is not null || lists.Any(list => list.ScreenedAtUtc is null) ? null : lists.Min(list => list.ScreenedAtUtc);
        // The next evening's list waits until its own day is final; until then the last results stay.
        if (saved >= moment.NextOpenUtc) return null;
        if (saved >= moment.ClosedAtUtc) return saved;
        if (error is null) rounds.TryRemove(strategy.Key, out _);
        if (now >= moment.NextOpenUtc + LastLook) await NoteNoListAsync(strategy, moment.Day, error ?? "The evening list of this day was not saved completely.", now, cancellationToken);
        return null;
    }

    // Notes that a day had no usable list, unless the day already has a note, for example from a check before a restart.
    private async Task NoteNoListAsync(StrategyOnLists strategy, DateOnly day, string detail, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (noted.Contains((strategy.Key, day, "no_list"))) return;
        if ((await ReadDaysAsync(strategy, day, cancellationToken)).Any(note => note.Day == day && note.Reason is ("checked" or "not_checked"))) noted.Add((strategy.Key, day, "no_list"));
        else await NoteDayAsync(strategy, day, "no_list", detail, now, cancellationToken);
    }

    // Stocks without a result, or with one that lacks a fact.
    private static string[] Unanswered(IEnumerable<string> symbols, IReadOnlyDictionary<string, ListedStockCheck>? checks) =>
        symbols.Where(symbol => checks?.GetValueOrDefault(symbol) is null or { Check.Missing: not null }).Order(StringComparer.Ordinal).ToArray();

    // Stocks with a missing fact are asked again until the day is finished. Without any, one more pass after the open ends the day.
    private static bool IsDue(Round known, int open, Moment moment, DateTimeOffset now) =>
        !known.IsFinished && (open == 0 ? now >= moment.NextOpenUtc : now - known.TriedAtUtc >= (now >= moment.NextOpenUtc ? DayRetry : NightRetry));

    // Checks the stocks in small rounds. A failed round leaves its stocks without data and keeps the results of the others.
    private async Task<IReadOnlyList<StockDayCheck>> LoadAllAsync(StrategyOnLists strategy, BacktestRunConfig profile, string[] symbols, DateTimeOffset asOfUtc, CancellationToken cancellationToken)
    {
        var checks = new List<StockDayCheck>();
        var (failures, reason) = (0, "");
        foreach (var part in symbols.Chunk(BatchSize))
        {
            if (failures < MostFailures)
            {
                try
                {
                    checks.AddRange(await LoadAsync(strategy, profile, part, asOfUtc, cancellationToken));
                    failures = 0;
                    continue;
                }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(error, "{Count} stocks of {Strategy} could not be loaded.", part.Length, strategy.Key);
                    failures++;
                    reason = $"The data could not be loaded: {error.Message}";
                }
            }

            checks.AddRange(part.Select(symbol => new StockDayCheck(symbol, null, "missing", strategy.Strategy.Definition.Direction, [], reason)));
        }

        return checks;
    }

    // Loads candles and other facts of some stocks and asks the shared decision code. Candles name class shares with a hyphen, the desk with a dot.
    private async Task<IReadOnlyList<StockDayCheck>> LoadAsync(StrategyOnLists strategy, BacktestRunConfig profile, string[] symbols, DateTimeOffset asOfUtc, CancellationToken cancellationToken)
    {
        var tickers = symbols.Select(AlpacaSymbolMapper.ToCanonicalSymbol).ToArray();
        var batch = await evidence.LoadAsync(profile, strategy.Strategy, tickers, cancellationToken, asOfUtc);
        return tickers.Select(ticker => StrategyDayChecker.Check(strategy.Strategy, profile, ticker, batch, asOfUtc, isLive: true) with { Symbol = DeskSources.SameStock(ticker) }).ToArray();
    }

    // Before the open new signals are recorded. What is seen only after it is noted at the end, not counted, because its next open is already known.
    private async Task SaveAsync(StrategyOnLists strategy, IReadOnlyDictionary<string, ListedStockCheck> checks, Moment moment, bool isFinished, CancellationToken cancellationToken)
    {
        var signals = checks.Values.Where(item => item.Check.State == "signal").ToArray();
        // Loading takes time, so the clock is read again: a signal counts only when it is really saved before the open.
        if (clock.GetUtcNow() < moment.NextOpenUtc)
        {
            var recorded = await facts.DescribeAsync(signals, cancellationToken);
            if (clock.GetUtcNow() < moment.NextOpenUtc)
            {
                // A night in which no stock could be evaluated is not a checked one.
                var isChecked = checks.Count == 0 || checks.Values.Any(item => item.Check.Rules.Count > 0);
                await store.SaveAsync(recorded, isChecked ? [Note(strategy, "", moment.Day, "checked", "The evening list was checked before the open.", clock.GetUtcNow())] : [], cancellationToken);
                return;
            }
        }

        if (isFinished) await store.SaveAsync([], await DescribeRestAsync(strategy, checks, signals, moment.Day, cancellationToken), cancellationToken);
    }

    // The notes that end a day: stocks without data, signals seen too late, and whether the list was checked before the open at all.
    private async Task<IReadOnlyCollection<StrategyDayNote>> DescribeRestAsync(StrategyOnLists strategy, IReadOnlyDictionary<string, ListedStockCheck> checks, IReadOnlyList<ListedStockCheck> signals, DateOnly day,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var saved = (await store.ReadAsync(day, cancellationToken)).Select(item => item.Signal).Where(signal => signal.Day == day && $"{signal.StrategyId}@{signal.StrategyVersion}" == strategy.Key)
            .Select(signal => signal.Symbol).ToHashSet(StringComparer.Ordinal);
        var notes = checks.Values.Where(item => item.Check.State == "missing").Select(item => Note(strategy, item.Check.Symbol, day, "no_data", item.Check.Missing, now))
            .Concat(signals.Where(item => !saved.Contains(item.Check.Symbol)).Select(item => Note(strategy, item.Check.Symbol, day, "too_late", "The signal was seen only after the open and is not counted.", now))).ToList();
        if (!(await ReadDaysAsync(strategy, day, cancellationToken)).Any(note => note.Day == day && note.Reason == "checked"))
            notes.Add(Note(strategy, "", day, "not_checked", "The evening list was not checked before the open.", now));
        return notes;
    }

    // Trading days since the last note about this strategy on which the site did not run in time. Before the first note nothing is claimed.
    private async Task NoteDaysOffAsync(StrategyOnLists strategy, Moment moment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (noted.Contains((strategy.Key, moment.Day, "days_off")) || moment.Earlier.Count == 0) return;
        var last = (await ReadDaysAsync(strategy, moment.Earlier[0], cancellationToken)).Where(note => note.Day < moment.Day).Select(note => (DateOnly?)note.Day).Max();
        var missed = moment.Earlier.Where(day => day > last).Select(day => Note(strategy, "", day, "not_checked", "No check was saved for this day; the site probably did not run between its close and the next open.", now)).ToArray();
        await store.SaveAsync([], missed, cancellationToken);
        noted.Add((strategy.Key, moment.Day, "days_off"));
    }

    // The notes about whole days of one strategy.
    private async Task<IReadOnlyList<StrategyDayNote>> ReadDaysAsync(StrategyOnLists strategy, DateOnly since, CancellationToken cancellationToken) =>
        (await store.ReadNotesAsync(since, cancellationToken)).Where(note => note.Source == Source && note.Strategy == strategy.Key && note.Symbol.Length == 0).ToArray();

    // Writes a note about a whole day once.
    private async Task NoteDayAsync(StrategyOnLists strategy, DateOnly day, string reason, string detail, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (noted.Contains((strategy.Key, day, reason))) return;
        await store.SaveAsync([], [Note(strategy, "", day, reason, detail, now)], cancellationToken);
        noted.Add((strategy.Key, day, reason));
    }

    private static StrategyDayNote Note(StrategyOnLists strategy, string symbol, DateOnly day, string reason, string? detail, DateTimeOffset now) =>
        new(Source, strategy.Key, symbol, day, reason, detail, now);

    // The newest trading day whose candle is final, or null when the calendar has none.
    private async Task<Moment?> FindMomentAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, PreparationCalendarAdapter.Exchange).DateTime);
        var days = (await calendar.LoadAsync(today.AddDays(-DaysBack), today.AddDays(10), cancellationToken)).Sessions.Where(session => session.TradingDay).OrderBy(session => session.Date).ToArray();
        var last = Array.FindLastIndex(days, session => FinalAt(session.Date) <= now);
        return last < 0 || last + 1 >= days.Length ? null : new(days[last].Date, days[last].CloseUtc, FinalAt(days[last].Date), days[last + 1].OpenUtc,
            days[..last].Select(session => session.Date).ToArray());
    }

    /// <summary>When the daily candle of a trading day is final: shortly after midnight in New York.</summary>
    internal static DateTimeOffset FinalAt(DateOnly day) => PreparationCalendarAdapter.Utc(day.AddDays(1), TimeOnly.MinValue) + AfterMidnight;

    // Finds the strategy of some screens among the ones for backtests and the ones for signals only; null and an error in the log when it is in neither.
    private StrategyOnLists? TryResolve(IGrouping<string, StrategyScreen> screens)
    {
        var (mode, artifact) = new[] { StrategySelectionMode.DiagnosticReplay, StrategySelectionMode.SignalsOnly }.SelectMany(mode => artifacts.GetSelectable(mode).Select(artifact => (mode, artifact)))
            .SingleOrDefault(item => $"{item.artifact.Identity.StrategyId}@{item.artifact.Identity.SemanticVersion}" == screens.Key);
        if (artifact is null)
        {
            logger.LogError("{Settings} names the strategy {Strategy}, which the strategy catalogue offers neither for backtests nor for signals. Its lists are not checked.", DeskGroupList.RelativePath, screens.Key);
            return null;
        }

        return new(new(artifact.Identity, mode, artifact.ResolvedStrategy, artifact.AdmissionProfile), screens.First().GroupName,
            screens.Select(item => item.Screen).OfType<DeskSource>().ToArray()) { LostScreens = screens.Where(item => item.Screen is null).Select(item => item.Name).ToArray(),
            Symbols = screens.SelectMany(item => item.Symbols).Distinct(StringComparer.Ordinal).ToArray(), IsForSymbolsOnly = screens.All(item => item.IsForSymbolsOnly),
            ShowsCatalyst = screens.Any(item => item.ShowsCatalyst) };
    }
}
