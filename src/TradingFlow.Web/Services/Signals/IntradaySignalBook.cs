using System.Collections.Concurrent;
using TradingFlow.Alpaca;
using TradingFlow.Application.Preparation;
using TradingFlow.Contracts.Preparation;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Signals;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Strategies;
using TradingFlow.Web.Services.Desk;

namespace TradingFlow.Web.Services.Signals;

/// <summary>
/// Checks the opening-range rules on the stocks that configs/desk-groups.json names for them, after every finished five-minute candle of the trading day.
/// It records each breakout and later how the strategy's own exits would have ended it. It places no orders, and the strategy is locked for every order and
/// backtest by its "signals only" entry in the strategy catalogue.
/// </summary>
public sealed class IntradaySignalBook(DeskSources desk, StrategyArtifactCatalog artifacts, ConfigCatalogService profiles, IStockStrategyEvidenceLoader evidence, IPreparationCalendar calendar,
    IStrategySignalStore store, SignalFactReader facts, TimeProvider clock, ILogger<IntradaySignalBook> logger) : BackgroundService
{
    /// <summary>The source name of this check in the notes.</summary>
    public const string Source = "intraday check";
    private static readonly TimeSpan Candle = TimeSpan.FromMinutes(5);
    // Alpaca needs some seconds to finish a candle.
    private static readonly TimeSpan Settling = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(1);
    // How long after the close a missing last candle is still asked for.
    private static readonly TimeSpan LastLook = TimeSpan.FromMinutes(30);
    // Trading days with marks in the chart, today included.
    private const int MarkedDays = 20;
    // Calendar days of candles: the marked days and the 20 trading days before the first of them, with holidays.
    private const int LoadedDays = 70;
    private readonly ConcurrentDictionary<string, Round> rounds = new(StringComparer.Ordinal);
    // When a strategy last failed; it is left alone for a minute, not asked again every ten seconds.
    private readonly Dictionary<string, DateTimeOffset> failedAt = new(StringComparer.Ordinal);
    // Names already reported as unknown, so the log is not filled every ten seconds.
    private readonly HashSet<string> unknown = new(StringComparer.Ordinal);

    // The state of one strategy: the day, the newest finished candle that was asked for and the one that came, today's results, the marks of the earlier days, and whether the results
    // and the notes that end the day are in the database. Without a candle time at least one stock had no candles.
    private sealed record Round(DateOnly Day, DateTimeOffset AskedForUtc, DateTimeOffset? CandleEndUtc, DateTimeOffset TriedAtUtc, bool SawTheSession, IReadOnlyDictionary<string, ListedStockCheck> Checks,
        IReadOnlyDictionary<string, IReadOnlyList<(StockDayCheck Signal, OpeningRangeTrade Trade)>> Earlier, IReadOnlyDictionary<string, IReadOnlyList<(StockDayCheck Signal, OpeningRangeTrade Trade)>> Today, bool IsSaved = false, bool IsClosed = false);

    /// <summary>All results of one stock; empty when no same-day strategy watches it or nothing was checked yet.</summary>
    public IReadOnlyList<ListedStockCheck> Find(string symbol) => rounds.OrderBy(round => round.Key, StringComparer.Ordinal)
        .Select(round => round.Value.Checks.GetValueOrDefault(DeskSources.SameStock(symbol))).OfType<ListedStockCheck>().ToArray();

    /// <summary>The breakouts of the last trading days for the chart, or null when the strategy is not one of these or was not checked yet.</summary>
    public SignalMarks? ReadMarks(string symbol, string strategyKey)
    {
        if (rounds.GetValueOrDefault(strategyKey) is not { } round) return null;
        var stock = DeskSources.SameStock(symbol);
        var marks = (round.Earlier.GetValueOrDefault(stock) ?? []).Concat(round.Today.GetValueOrDefault(stock) ?? []).Select(item => item.Signal)
            .Select(check => new SignalMark(check.Day!.Value, check.Entry!.Value, check.Stop!.Value, check.Target) { AtUtc = check.DecidedAtUtc!.Value - Candle, Direction = check.Direction }).ToArray();
        return new(strategyKey, "long", marks, $"Breakouts of the last {MarkedDays} trading days, on charts with candles shorter than a day, calculated today. A second one counts only as in a backtest: after the first trade ended and the price came back into the opening range.")
        {
            RefreshSeconds = 60
        };
    }

    /// <summary>Checks what is due now. A second call for the same candle costs no request.</summary>
    internal async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        if (StrategySignalBook.Settings(profiles) is not { } profile) return;
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, PreparationCalendarAdapter.Exchange).DateTime);
        var sessions = (await calendar.LoadAsync(today.AddDays(-LoadedDays), today, cancellationToken)).Sessions.Where(session => session.TradingDay && session.OpenUtc + Candle + Settling <= now)
            .OrderBy(session => session.Date).TakeLast(MarkedDays).ToArray();
        if (sessions.Length == 0) return;
        foreach (var strategy in Strategies())
        {
            if (failedAt.TryGetValue(strategy.Key, out var failed) && now - failed < Retry) continue;
            try
            {
                await CheckAsync(strategy, profile, sessions, now, cancellationToken);
                failedAt.Remove(strategy.Key);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "The same-day rules of {Strategy} could not be checked; the next attempt follows in a minute.", strategy.Key);
                failedAt[strategy.Key] = now;
            }
        }
    }

    // Looks every ten seconds whether a candle has finished.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10), clock);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "The same-day signals could not be checked; the next attempt follows.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // Loads the candles when a new one is finished, checks every stock and saves what is new.
    private async Task CheckAsync(IntradayStrategy strategy, BacktestRunConfig profile, IReadOnlyList<PreparationSession> sessions, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var session = sessions[^1];
        var newest = Newest(session, now);
        var known = rounds.GetValueOrDefault(strategy.Key) is { } round && round.Day == session.Date ? round : null;
        if (known is not null && !IsDue(known, newest, session, now))
        {
            // A failed save is repeated alone, and a day whose last candle never came is ended; the candles are not loaded again for either.
            if (!known.IsSaved || !known.IsClosed && IsOver(known, session, now)) await SaveRoundAsync(strategy, known, sessions, cancellationToken);
            return;
        }

        var batch = await evidence.LoadAsync(profile with { TimeWindow = profile.TimeWindow with { WarmupLookbackDays = LoadedDays } }, strategy.Strategy, strategy.Symbols.Select(AlpacaSymbolMapper.ToCanonicalSymbol).ToArray(),
            cancellationToken);
        var checks = strategy.Symbols.ToDictionary(DeskSources.SameStock, symbol => Check(symbol, session.Date), StringComparer.Ordinal);
        var earlier = strategy.Symbols.ToDictionary(DeskSources.SameStock, EarlierSignals, StringComparer.Ordinal);
        var current = new Round(session.Date, newest, checks.Values.Any(check => check.CandleEndUtc is null) ? null : checks.Values.Min(check => check.CandleEndUtc), now, known?.SawTheSession == true || now < session.CloseUtc && checks.Values.Any(check => check.Now.State != "missing"),
            checks.ToDictionary(check => check.Key, check => new ListedStockCheck(new(strategy.Strategy, strategy.GroupName, []), strategy.GroupName, check.Value.Now), StringComparer.Ordinal), earlier,
            checks.ToDictionary(check => check.Key, check => check.Value.Signals, StringComparer.Ordinal));
        // The desk shows the results even while the database cannot be written.
        rounds[strategy.Key] = current;
        await SaveRoundAsync(strategy, current, sessions, cancellationToken);

        // The earlier days are read once a day, and again for a stock whose candles were missing.
        IReadOnlyList<(StockDayCheck, OpeningRangeTrade)> EarlierSignals(string symbol)
        {
            var name = DeskSources.SameStock(symbol);
            return known is not null && known.Checks[name].Check.State != "missing" ? known.Earlier[name] : sessions.SkipLast(1).SelectMany(day => Check(symbol, day.Date).Signals).ToArray();
        }

        // One spelling on the desk and in the record; candles are asked for in Alpaca's.
        OpeningRangeCheck Check(string symbol, DateOnly day)
        {
            var check = OpeningRangeDayChecker.Check(strategy.Strategy.Definition, AlpacaSymbolMapper.ToCanonicalSymbol(symbol), batch, day, now);
            var name = DeskSources.SameStock(symbol);
            return check with { Now = check.Now with { Symbol = name }, Signals = check.Signals.Select(item => (item.Signal with { Symbol = name }, item.Trade)).ToArray() };
        }
    }

    // Saves a round and marks it as saved; when the database refuses, the next attempt follows in a minute.
    private async Task SaveRoundAsync(IntradayStrategy strategy, Round round, IReadOnlyList<PreparationSession> sessions, CancellationToken cancellationToken)
    {
        await SaveAsync(strategy, round, sessions, cancellationToken);
        rounds[strategy.Key] = round with { IsSaved = true, IsClosed = IsOver(round, sessions[^1], clock.GetUtcNow()) };
    }

    // True when the day's last candle came, or is no longer waited for.
    private static bool IsOver(Round round, PreparationSession session, DateTimeOffset now) => round.CandleEndUtc >= session.CloseUtc || now >= session.CloseUtc + LastLook;

    // The end of the newest candle that should be finished.
    private static DateTimeOffset Newest(PreparationSession session, DateTimeOffset now)
    {
        var candles = Math.Floor((now - Settling - session.OpenUtc) / Candle);
        var end = session.OpenUtc + candles * Candle;
        return end < session.CloseUtc ? end : session.CloseUtc;
    }

    // A new candle is asked for at once, one that did not come once a minute.
    private static bool IsDue(Round known, DateTimeOffset newest, PreparationSession session, DateTimeOffset now) =>
        newest > known.AskedForUtc || (known.CandleEndUtc is null || known.CandleEndUtc < newest) && now - known.TriedAtUtc >= Retry && now < session.CloseUtc + LastLook;

    // Records new breakouts, how earlier ones ended, and after the close whether the day was watched.
    private async Task SaveAsync(IntradayStrategy strategy, Round round, IReadOnlyList<PreparationSession> sessions, CancellationToken cancellationToken)
    {
        var recorded = (await store.ReadAsync(sessions[0].Date, cancellationToken)).Where(item => $"{item.Signal.StrategyId}@{item.Signal.StrategyVersion}" == strategy.Key).ToArray();
        var known = recorded.Select(item => (item.Signal.Symbol, item.Signal.DecidedAtUtc)).ToHashSet();
        var fresh = round.Today.Values.SelectMany(signals => signals).Select(item => item.Signal).Where(check => !known.Contains((check.Symbol, check.DecidedAtUtc!.Value))).ToLookup(check => clock.GetUtcNow() < check.DecidedAtUtc + Candle);
        var signals = await facts.DescribeAsync(fresh[true].Select(check => new ListedStockCheck(new(strategy.Strategy, strategy.GroupName, []), strategy.GroupName, check)).ToArray(), cancellationToken);
        var notes = fresh[false].Select(check => Note(strategy, check.Symbol, round.Day, "too_late " + OpeningRangeDayChecker.Clock(check.DecidedAtUtc!.Value), "The breakout was seen only after its entry candle and is not counted.")).ToList();
        if (IsOver(round, sessions[^1], clock.GetUtcNow())) notes.AddRange(await DescribeDaysAsync(strategy, round, sessions, recorded.Any(item => item.Signal.Day == round.Day), cancellationToken));
        await store.SaveAsync(signals, notes, cancellationToken);
        // While a candle is missing its prices would be wrong, and a saved price stays; after the end of the day the note about the gap explains it.
        var open = round.Checks.Values.Where(item => item.Check.Missing is not null && !IsOver(round, sessions[^1], clock.GetUtcNow())).Select(item => item.Check.Symbol).ToHashSet(StringComparer.Ordinal);
        await store.SaveOutcomesAsync(recorded.Where(item => item.Outcomes.All(outcome => outcome.Kind != "first") && !(item.Signal.Day == round.Day && open.Contains(item.Signal.Symbol))).SelectMany(item => Outcomes(item.Signal, round)).ToArray(), cancellationToken);
    }

    // The notes that end a day, and the days before it on which the site did not run. Before the first note nothing is claimed, and a day that was ended before a restart keeps its notes.
    private async Task<IReadOnlyList<StrategyDayNote>> DescribeDaysAsync(IntradayStrategy strategy, Round round, IReadOnlyList<PreparationSession> sessions, bool hasSignals, CancellationToken cancellationToken)
    {
        var noted = (await store.ReadNotesAsync(sessions[0].Date, cancellationToken)).Where(note => note.Source == Source && note.Strategy == strategy.Key && note.Symbol.Length == 0).Select(note => note.Day).ToArray();
        if (noted.Contains(round.Day)) return [];
        var last = noted.Where(day => day < round.Day).Select(day => (DateOnly?)day).Max();
        return
        [
            .. sessions.Where(session => session.Date > last && session.Date < round.Day).Select(session => Note(strategy, "", session.Date, "not_checked", "No check was saved for this day; the site probably did not run.")),
            round.SawTheSession || hasSignals ? Note(strategy, "", round.Day, "checked", "The day was checked while it ran.") : Note(strategy, "", round.Day, "not_checked", "No stock could be checked while the day ran."),
            .. round.Checks.Values.Where(item => item.Check.Missing is not null).Select(item => Note(strategy, item.Check.Symbol, round.Day, "no_data", item.Check.Missing))
        ];
    }

    // The entry price and the end of a recorded breakout, taken from the same day's replay. Candles that Alpaca corrected later can make a breakout disappear; it then stays without an end.
    private IEnumerable<StrategySignalOutcome> Outcomes(StrategySignal signal, Round round)
    {
        var trade = (round.Earlier.GetValueOrDefault(signal.Symbol) ?? []).Concat(round.Today.GetValueOrDefault(signal.Symbol) ?? [])
            .FirstOrDefault(item => item.Signal.DecidedAtUtc == signal.DecidedAtUtc && item.Signal.Direction == signal.Direction).Trade;
        if (trade?.EntryPrice is not { } entry) yield break;
        yield return new(signal.Id, "open", 1, signal.Day, entry, null, null, clock.GetUtcNow());
        if (trade.ExitPrice is { } price)
            yield return new(signal.Id, "first", 1, signal.Day, price, Math.Round((price / entry - 1m) * (signal.Direction == "short" ? -100m : 100m), 2),
                $"{trade.ExitReason} at {OpeningRangeDayChecker.Clock(trade.ExitAtUtc!.Value)}", clock.GetUtcNow());
    }

    private StrategyDayNote Note(IntradayStrategy strategy, string symbol, DateOnly day, string reason, string? detail) => new(Source, strategy.Key, symbol, day, reason, detail, clock.GetUtcNow());

    // The same-day strategies of the settings; a name that is not a "signals only" entry of the catalogue is logged and left out.
    private IReadOnlyList<IntradayStrategy> Strategies()
    {
        var known = artifacts.GetSelectable(StrategySelectionMode.SignalsOnly).ToDictionary(artifact => $"{artifact.Identity.StrategyId}@{artifact.Identity.SemanticVersion}", StringComparer.Ordinal);
        var found = new List<IntradayStrategy>();
        foreach (var group in desk.IntradayGroups)
        {
            if (known.GetValueOrDefault(group.Strategy!) is { } artifact)
                found.Add(new(new(artifact.Identity, StrategySelectionMode.SignalsOnly, artifact.ResolvedStrategy, artifact.AdmissionProfile), group.Name, group.Symbols));
            else if (unknown.Add(group.Strategy!)) logger.LogError("{Settings} names the same-day strategy {Strategy}, which the strategy catalogue does not list as signals only. It is not checked.", DeskGroupList.RelativePath, group.Strategy);
        }

        return found;
    }

    // One same-day strategy with its fixed stocks.
    private sealed record IntradayStrategy(AuthorizedRuntimeStrategy Strategy, string GroupName, IReadOnlyList<string> Symbols)
    {
        public string Key => $"{Strategy.Identity.StrategyId}@{Strategy.Identity.SemanticVersion}";
    }
}
