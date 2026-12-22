using System.Threading.Channels;
using TradingFlow.Application.Preparation;
using TradingFlow.Contracts.Preparation;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Indicators;

namespace TradingFlow.Web.Services.Wishlists;

public sealed record DeskVolatilitySummary(decimal? DailyRangePct, decimal? WeekRangePct, decimal? MonthRangePct);

public sealed record DailyObservationResult(
    string State,
    string Detail,
    IndicatorSnapshot? Snapshot = null,
    DateTimeOffset? ObservedAtUtc = null,
    decimal? CompletedSessionGapPercent = null,
    DeskVolatilitySummary? Volatility = null);

/// <summary>How many of a list's stocks have their completed daily prices loaded, and what is wrong with the first 30 others.</summary>
public sealed record DailyPriceReadiness(int Ready, int Total, IReadOnlyList<DailyPriceGap> NotReady);

/// <summary>One stock without a full set of loaded daily prices and the reason.</summary>
public sealed record DailyPriceGap(string Symbol, string Detail);

public interface IDailyObservationService
{
    Task<DailyObservationResult> GetAsync(string symbol, CancellationToken cancellationToken);

    /// <summary>Counts loaded stocks without requesting anything.</summary>
    DailyPriceReadiness Summarize(IReadOnlyCollection<string> symbols);
}

public sealed record DailyObservationOptions(
    int ConcurrentLoads = 4,
    int CachedSymbols = 1024,
    TimeSpan? LoadTimeout = null,
    TimeSpan? ReadyLifetime = null,
    TimeSpan? RetryLifetime = null,
    int MaxBatchSize = 1);

/// <summary>
/// Current, read-only daily observations. This owns neither subscriptions nor
/// execution state. The queue, cache, and provider concurrency are all bounded;
/// requests never wait for a cold provider read and never cancel a shared load.
/// </summary>
public sealed class DailyObservationService : IDailyObservationService, IDisposable, IAsyncDisposable
{
    public const int RequiredSessions = 260;
    private static readonly TimeSpan ClosingPriceDelay = TimeSpan.FromMinutes(30);
    private static readonly TimeZoneInfo Exchange = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private readonly Lazy<IMarketDataProvider> provider;
    private readonly IPreparationCalendar calendar;
    private readonly TimeProvider clock;
    private readonly ILogger<DailyObservationService> logger;
    private readonly DailyObservationOptions options;
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly Channel<Entry> queue;
    private readonly CancellationTokenSource stopping = new();
    private readonly Task[] workers;
    private bool disposed;

    /// <summary>Starts bounded technical-history workers; no independent strategy thresholds are evaluated here.</summary>
    public DailyObservationService(Lazy<IMarketDataProvider> provider, IPreparationCalendar calendar,
        TimeProvider clock, ILogger<DailyObservationService> logger,
        DailyObservationOptions? options = null)
    {
        this.provider = provider;
        this.calendar = calendar;
        this.clock = clock;
        this.logger = logger;
        this.options = options ?? new();
        if (this.options.ConcurrentLoads is < 1 or > 16 || this.options.CachedSymbols is < 1 or > 4096 ||
            (this.options.LoadTimeout ?? TimeSpan.FromSeconds(60)) <= TimeSpan.Zero ||
            (this.options.ReadyLifetime ?? TimeSpan.FromMinutes(10)) <= TimeSpan.Zero ||
            (this.options.RetryLifetime ?? TimeSpan.FromMinutes(1)) <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options));
        queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(this.options.CachedSymbols)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = false,
            SingleReader = this.options.ConcurrentLoads == 1
        });
        workers = Enumerable.Range(0, this.options.ConcurrentLoads).Select(_ => Task.Run(WorkAsync)).ToArray();
    }

    public Task<DailyObservationResult> GetAsync(string symbol, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        symbol = (symbol ?? String.Empty).Trim().ToUpperInvariant();
        if (symbol.Length is < 1 or > 20 || symbol.Any(c => !Char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-'))
            return Task.FromResult(new DailyObservationResult("unavailable", "A valid equity symbol is required."));
        lock (gate)
        {
            if (disposed)
                return Task.FromResult(new DailyObservationResult("unavailable", "Daily observation service is stopped."));
            var now = clock.GetUtcNow();
            if (entries.TryGetValue(symbol, out var existing))
            {
                existing.LastAccess = now;
                if (existing.Loading || existing.ExpiresAt > now)
                    return Task.FromResult(existing.Result);
                entries.Remove(symbol);
            }
            if (entries.Count >= options.CachedSymbols)
            {
                var victim = entries.Values.Where(x => !x.Loading).MinBy(x => x.LastAccess);
                if (victim is null)
                    return Task.FromResult(new DailyObservationResult("loading", "Daily observation capacity is busy; retry shortly."));
                entries.Remove(victim.Symbol);
            }
            var entry = new Entry(symbol, now);
            entries.Add(symbol, entry);
            if (!queue.Writer.TryWrite(entry))
            {
                entries.Remove(symbol);
                return Task.FromResult(new DailyObservationResult("loading", "Daily observation queue is busy; retry shortly."));
            }
            return Task.FromResult(entry.Result);
        }
    }

    /// <summary>Reads the current in-memory state only; stocks nobody has requested yet count as not loaded.</summary>
    public DailyPriceReadiness Summarize(IReadOnlyCollection<string> symbols)
    {
        var gaps = new List<DailyPriceGap>();
        var now = clock.GetUtcNow();
        lock (gate)
        {
            foreach (var symbol in symbols)
            {
                if (!entries.TryGetValue(symbol, out var entry))
                    gaps.Add(new DailyPriceGap(symbol, "Prices have not been requested yet."));
                else if (entry.Result.State != "ready")
                    gaps.Add(new DailyPriceGap(symbol, entry.Result.Detail));
                else if (entry.ExpiresAt <= now)
                    gaps.Add(new DailyPriceGap(symbol, "Prices are out of date and wait to be loaded again."));
            }
        }
        return new DailyPriceReadiness(symbols.Count - gaps.Count, symbols.Count, gaps.Take(30).ToArray());
    }

    private async Task WorkAsync()
    {
        var maxBatch = Math.Clamp(options.MaxBatchSize, 1, 50);
        try
        {
            while (await queue.Reader.WaitToReadAsync(stopping.Token))
            {
                var batch = new List<Entry>(maxBatch);
                while (batch.Count < maxBatch && queue.Reader.TryRead(out var next))
                    batch.Add(next);
                if (batch.Count == 0) continue;

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                timeout.CancelAfter(options.LoadTimeout ?? TimeSpan.FromSeconds(60));
                Dictionary<string, (DailyObservationResult Result, DateTimeOffset? RefreshAt)> outcomes;
                try
                {
                    outcomes = batch.Count == 1
                        ? new Dictionary<string, (DailyObservationResult, DateTimeOffset?)>(StringComparer.OrdinalIgnoreCase)
                        {
                            [batch[0].Symbol] = await LoadAsync(batch[0].Symbol, timeout.Token)
                        }
                        : await LoadBatchAsync(batch.Select(e => e.Symbol).ToArray(), timeout.Token);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException)
                {
                    outcomes = batch.ToDictionary(
                        e => e.Symbol,
                        e =>
                        {
                            logger.LogWarning("Daily observation timed out for {Symbol}.", e.Symbol);
                            return (new DailyObservationResult("unavailable", "Completed daily history timed out; it will be retried."), (DateTimeOffset?)null);
                        },
                        StringComparer.OrdinalIgnoreCase);
                }
                catch (Exception exception)
                {
                    outcomes = batch.ToDictionary(
                        e => e.Symbol,
                        e =>
                        {
                            logger.LogWarning("Daily observation failed for {Symbol}: {FailureType}.", e.Symbol, exception.GetType().Name);
                            return (new DailyObservationResult("unavailable", "Completed daily history or its exchange calendar is unavailable; it will be retried."), (DateTimeOffset?)null);
                        },
                        StringComparer.OrdinalIgnoreCase);
                }

                lock (gate)
                {
                    var now = clock.GetUtcNow();
                    foreach (var entry in batch)
                    {
                        var (result, refreshAt) = outcomes.TryGetValue(entry.Symbol, out var resolved)
                            ? resolved
                            : (new DailyObservationResult("unavailable", "Daily history was not returned for this symbol; it will be retried."), (DateTimeOffset?)null);
                        entry.Result = result;
                        entry.Loading = false;
                        entry.ExpiresAt = now + (result.State is "ready" or "insufficient"
                            ? options.ReadyLifetime ?? TimeSpan.FromMinutes(10)
                            : options.RetryLifetime ?? TimeSpan.FromMinutes(1));
                        if (refreshAt is { } due && due < entry.ExpiresAt)
                            entry.ExpiresAt = due;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }

    // The next moment these prices are out of date: the coming close, or 30 minutes after a close that has just happened,
    // because late closing trades can still change that day's bar.
    private static DateTimeOffset? NextRefresh(IEnumerable<PreparationSession> sessions, DateTimeOffset cutoff) => sessions
        .Where(x => x.TradingDay && x.CloseUtc + ClosingPriceDelay > cutoff)
        .Select(x => (DateTimeOffset?)(x.CloseUtc > cutoff ? x.CloseUtc : x.CloseUtc + ClosingPriceDelay)).Min();

    /// <summary>Loads authoritative completed daily indicators for a batch of symbols in one provider request while isolating per-symbol validation.</summary>
    private async Task<Dictionary<string, (DailyObservationResult Result, DateTimeOffset? RefreshAt)>> LoadBatchAsync(
        string[] symbols, CancellationToken token)
    {
        var cutoff = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(cutoff, Exchange).DateTime);
        var start = today.AddDays(-RequiredSessions * 2 - 40);
        var schedule = await calendar.LoadAsync(start, today, token);
        var sessions = ValidateCalendar(schedule, start, today, clock.GetUtcNow());
        var completed = sessions.Values.Where(x => x.TradingDay && x.CloseUtc <= cutoff)
            .OrderBy(x => x.Date).TakeLast(RequiredSessions).ToArray();
        var refreshAt = NextRefresh(sessions.Values, cutoff);
        if (completed.Length != RequiredSessions)
        {
            return symbols.ToDictionary(
                s => s,
                _ => (new DailyObservationResult("unavailable", "The exchange calendar does not cover the daily warm-up window."), refreshAt),
                StringComparer.OrdinalIgnoreCase);
        }

        var expected = completed.ToDictionary(x => x.Date);
        var perSymbol = symbols.ToDictionary(s => s, _ => new Dictionary<DateOnly, OhlcvBar>(), StringComparer.OrdinalIgnoreCase);
        var invalidReason = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        await foreach (var bar in provider.Value.GetBarsAsync(symbols, ["1d"], Utc(completed[0].Date, TimeOnly.MinValue), cutoff, token))
        {
            if (!perSymbol.TryGetValue(bar.Ticker, out var barsByDate) || invalidReason.ContainsKey(bar.Ticker))
                continue;
            var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.Timestamp, Exchange).DateTime);
            if (!expected.TryGetValue(date, out var session)) continue;
            if (bar.Timeframe != "1d" || bar.DataFeed != "sip" || bar.AdjustmentPolicy != "all" ||
                bar.CoverageVerifiedThroughUtc is not { } coverage || coverage < session.CloseUtc ||
                bar.KnownAtUtc > clock.GetUtcNow() || bar.Timestamp > cutoff ||
                bar.Open <= 0 || bar.Close <= 0 || bar.Low <= 0 || bar.High < bar.Low ||
                bar.High < Math.Max(bar.Open, bar.Close) || bar.Low > Math.Min(bar.Open, bar.Close) || bar.Volume < 0)
            {
                invalidReason[bar.Ticker] = "Daily history has unverified, future, or invalid market evidence.";
                continue;
            }
            if (!barsByDate.TryAdd(date, bar))
                invalidReason[bar.Ticker] = "Daily history contains conflicting rows for the same exchange session.";
        }
        token.ThrowIfCancellationRequested();

        var observedAt = clock.GetUtcNow();
        var profile = MarketEvidenceProfile.ProductionDefault.WithSessionSchedules(sessions.ToDictionary(x => x.Key,
            x => new MarketSessionSchedule(x.Key, x.Value.TradingDay,
                TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(x.Value.OpenUtc, Exchange).DateTime),
                TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(x.Value.CloseUtc, Exchange).DateTime))));
        var outcomes = new Dictionary<string, (DailyObservationResult, DateTimeOffset?)>(StringComparer.OrdinalIgnoreCase);
        foreach (var sym in symbols)
        {
            if (invalidReason.TryGetValue(sym, out var reason))
            {
                outcomes[sym] = (new DailyObservationResult("unavailable", reason, ObservedAtUtc: observedAt), refreshAt);
                continue;
            }
            outcomes[sym] = BuildObservation(perSymbol[sym], completed, profile, observedAt, refreshAt);
        }
        return outcomes;
    }

    private static (DailyObservationResult Result, DateTimeOffset? RefreshAt) BuildObservation(
        Dictionary<DateOnly, OhlcvBar> barsByDate,
        PreparationSession[] completed,
        MarketEvidenceProfile profile,
        DateTimeOffset observedAt,
        DateTimeOffset? refreshAt)
    {
        if (!barsByDate.ContainsKey(completed[^1].Date))
            return (new("unavailable", "The latest completed exchange session is missing from daily history.", ObservedAtUtc: observedAt), refreshAt);
        var bars = barsByDate.OrderBy(x => x.Key).Select(x => x.Value).ToArray();
        var first = barsByDate.Keys.Min();
        if (completed.Any(x => x.Date >= first && !barsByDate.ContainsKey(x.Date)))
            return (new("unavailable", "Daily history has a gap between completed exchange sessions.", ObservedAtUtc: observedAt), refreshAt);
        var snapshots = new IndicatorEngine(profile).Compute(bars);
        var current = snapshots[^1];
        decimal? gap = bars.Length >= 2 ? (bars[^1].Open / bars[^2].Close - 1m) * 100m : null;
        var volatility = ComputeVolatility(bars);
        if (bars.Length < RequiredSessions)
            return (new("insufficient", $"{bars.Length}/{RequiredSessions} real completed daily sessions; observation is warming. No pre-listing history is synthesized.",
                current, ObservedAtUtc: observedAt, CompletedSessionGapPercent: gap, Volatility: volatility), refreshAt);
        return (new("ready", $"Completed SIP/all daily indicators through {completed[^1].Date:yyyy-MM-dd}. Select a strategy to evaluate its conditions.",
            current, observedAt, gap, volatility), refreshAt);
    }

    /// <summary>Loads authoritative completed daily indicators only; selected strategy checks belong to the shared decision kernel.</summary>
    private async Task<(DailyObservationResult Result, DateTimeOffset? RefreshAt)> LoadAsync(string symbol, CancellationToken token)
    {
        var cutoff = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(cutoff, Exchange).DateTime);
        var start = today.AddDays(-RequiredSessions * 2 - 40);
        var schedule = await calendar.LoadAsync(start, today, token);
        var sessions = ValidateCalendar(schedule, start, today, clock.GetUtcNow());
        var completed = sessions.Values.Where(x => x.TradingDay && x.CloseUtc <= cutoff)
            .OrderBy(x => x.Date).TakeLast(RequiredSessions).ToArray();
        var refreshAt = NextRefresh(sessions.Values, cutoff);
        if (completed.Length != RequiredSessions)
            return (new("unavailable", "The exchange calendar does not cover the daily warm-up window."), refreshAt);

        var expected = completed.ToDictionary(x => x.Date);
        var barsByDate = new Dictionary<DateOnly, OhlcvBar>();
        await foreach (var bar in provider.Value.GetBarsAsync([symbol], ["1d"], Utc(completed[0].Date, TimeOnly.MinValue), cutoff, token))
        {
            var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.Timestamp, Exchange).DateTime);
            // Daily bars from an open session are never included, even if the provider returns them.
            if (!expected.TryGetValue(date, out var session)) continue;
            if (!String.Equals(bar.Ticker, symbol, StringComparison.OrdinalIgnoreCase) || bar.Timeframe != "1d" ||
                bar.DataFeed != "sip" || bar.AdjustmentPolicy != "all" ||
                bar.CoverageVerifiedThroughUtc is not { } coverage || coverage < session.CloseUtc ||
                bar.KnownAtUtc > clock.GetUtcNow() || bar.Timestamp > cutoff ||
                bar.Open <= 0 || bar.Close <= 0 || bar.Low <= 0 || bar.High < bar.Low ||
                bar.High < Math.Max(bar.Open, bar.Close) || bar.Low > Math.Min(bar.Open, bar.Close) || bar.Volume < 0)
                return (new("unavailable", "Daily history has unverified, future, or invalid market evidence."), refreshAt);
            if (!barsByDate.TryAdd(date, bar))
                return (new("unavailable", "Daily history contains conflicting rows for the same exchange session."), refreshAt);
        }
        token.ThrowIfCancellationRequested();
        var observedAt = clock.GetUtcNow();
        if (!barsByDate.ContainsKey(completed[^1].Date))
            return (new("unavailable", "The latest completed exchange session is missing from daily history.", ObservedAtUtc: observedAt), refreshAt);
        var bars = barsByDate.OrderBy(x => x.Key).Select(x => x.Value).ToArray();
        var first = barsByDate.Keys.Min();
        if (completed.Any(x => x.Date >= first && !barsByDate.ContainsKey(x.Date)))
            return (new("unavailable", "Daily history has a gap between completed exchange sessions.", ObservedAtUtc: observedAt), refreshAt);
        var profile = MarketEvidenceProfile.ProductionDefault.WithSessionSchedules(sessions.ToDictionary(x => x.Key,
            x => new MarketSessionSchedule(x.Key, x.Value.TradingDay,
                TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(x.Value.OpenUtc, Exchange).DateTime),
                TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(x.Value.CloseUtc, Exchange).DateTime))));
        var snapshots = new IndicatorEngine(profile).Compute(bars);
        var current = snapshots[^1];
        decimal? gap = bars.Length >= 2 ? (bars[^1].Open / bars[^2].Close - 1m) * 100m : null;
        var volatility = ComputeVolatility(bars);
        if (bars.Length < RequiredSessions)
            return (new("insufficient", $"{bars.Length}/{RequiredSessions} real completed daily sessions; observation is warming. No pre-listing history is synthesized.",
                current, ObservedAtUtc: observedAt, CompletedSessionGapPercent: gap, Volatility: volatility), refreshAt);
        return (new("ready", $"Completed SIP/all daily indicators through {completed[^1].Date:yyyy-MM-dd}. Select a strategy to evaluate its conditions.",
            current, observedAt, gap, volatility), refreshAt);
    }

    /// <summary>
    /// Computes completed-bar high-low range percentages (1D, 5-session week, 21-session month) relative to the latest
    /// verified daily close. Returns null horizons when insufficient completed sessions exist and fails closed on non-positive close.
    /// </summary>
    public static DeskVolatilitySummary? ComputeVolatility(IReadOnlyList<OhlcvBar> bars)
    {
        if (bars is null || bars.Count == 0)
            return null;
        var latest = bars[^1];
        if (latest.Close <= 0m || latest.High < latest.Low)
            return null;

        var dailyRangePct = Math.Round((latest.High - latest.Low) / latest.Close * 100m, 2);
        decimal? weekRangePct = null;
        if (bars.Count >= 5)
        {
            var (minLow, maxHigh) = WindowBounds(bars, 5);
            weekRangePct = Math.Round((maxHigh - minLow) / latest.Close * 100m, 2);
        }

        decimal? monthRangePct = null;
        if (bars.Count >= 21)
        {
            var (minLow, maxHigh) = WindowBounds(bars, 21);
            monthRangePct = Math.Round((maxHigh - minLow) / latest.Close * 100m, 2);
        }

        return new DeskVolatilitySummary(dailyRangePct, weekRangePct, monthRangePct);
    }

    // Scans the trailing completed-bar window in one pass without slicing allocations.
    private static (decimal MinLow, decimal MaxHigh) WindowBounds(IReadOnlyList<OhlcvBar> bars, int windowCount)
    {
        var start = bars.Count - windowCount;
        var minLow = bars[start].Low;
        var maxHigh = bars[start].High;
        for (var i = start + 1; i < bars.Count; i++)
        {
            if (bars[i].Low < minLow) minLow = bars[i].Low;
            if (bars[i].High > maxHigh) maxHigh = bars[i].High;
        }
        return (minLow, maxHigh);
    }

    private static Dictionary<DateOnly, PreparationSession> ValidateCalendar(PreparationCalendar calendar,
        DateOnly start, DateOnly end, DateTimeOffset now)
    {
        if (calendar.Provider != "alpaca-calendar" || calendar.RetrievedAtUtc == default || calendar.RetrievedAtUtc > now ||
            calendar.Sessions.Length != end.DayNumber - start.DayNumber + 1)
            throw new InvalidOperationException("Authoritative calendar coverage is unavailable.");
        var sessions = calendar.Sessions.ToDictionary(x => x.Date);
        for (var date = start; date <= end; date = date.AddDays(1))
        {
            if (!sessions.TryGetValue(date, out var session) || session.TradingDay &&
                (session.OpenUtc >= session.CloseUtc ||
                 DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(session.OpenUtc, Exchange).DateTime) != date ||
                 DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(session.CloseUtc, Exchange).DateTime) != date))
                throw new InvalidOperationException("Authoritative calendar coverage is incomplete or invalid.");
        }
        return sessions;
    }

    private static DateTimeOffset Utc(DateOnly date, TimeOnly time) =>
        new(TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(time, DateTimeKind.Unspecified), Exchange));

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            queue.Writer.TryComplete();
            stopping.Cancel();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await Task.WhenAll(workers);
    }

    private sealed class Entry(string symbol, DateTimeOffset now)
    {
        public string Symbol { get; } = symbol;
        public bool Loading { get; set; } = true;
        public DateTimeOffset LastAccess { get; set; } = now;
        public DateTimeOffset ExpiresAt { get; set; }
        public DailyObservationResult Result { get; set; } = new("loading", "Loading completed daily SIP history.");
    }
}
