using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Pipeline;

namespace TradingFlow.Web.Services.Charts;

internal sealed record ChartHistoryBatch(
    ChartBarProjector Projector,
    IReadOnlyList<DateOnly> Sessions,
    IReadOnlyDictionary<DateTimeOffset, ChartSourceBar> Bars,
    IReadOnlyDictionary<DateTimeOffset, DateTimeOffset> Quiet,
    IReadOnlySet<DateTimeOffset> BasisBreaks,
    IReadOnlySet<DateOnly> AcquiredSessions,
    IReadOnlyDictionary<DateOnly, DateTimeOffset> RetryUnverifiedAfterUtc,
    IReadOnlyDictionary<DateOnly, ChartMinuteAcquisition> MinuteAcquisitions,
    DateTimeOffset? DailyReconciledAtUtc,
    DateTimeOffset? CoveredThroughUtc,
    string? Limitation,
    string? CalendarRevision = null,
    IReadOnlySet<DateOnly>? DailyConflicts = null)
{
    private readonly Lazy<string> rawRevision = new(() => ChartInputRevision.History(Sessions, Bars, Quiet, BasisBreaks, DailyConflicts));
    public string Revision => $"{CalendarRevision}:{rawRevision.Value}";
}

internal sealed record ChartMinuteAcquisition(
    DateTimeOffset? VerifiedThroughUtc, DateTimeOffset? FullReadAtUtc, bool NeedsFullRepair);

/// <summary>Acquires bounded, coalesced chart history through the existing SIP archive and shared candle store.</summary>
internal sealed class ChartHistorySource(
    Lazy<IMarketDataProvider> provider, ICandleStore candles, TimeProvider clock, TimeSpan liveSettlementDelay, ILogger logger)
{
    private const int MaximumEntries = 32;
    private const int MaximumMinutes = 16_000;
    private const int MaximumDaily = 500;
    private static readonly TimeSpan UnverifiedHistoryRetry = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FullReconciliationInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MinuteQueryOverlap = TimeSpan.FromMinutes(15);
    private readonly object gate = new();
    private readonly Dictionary<ChartHistoryKey, Entry> cache = [];
    private readonly SemaphoreSlim permits = new(2);
    private readonly SemaphoreSlim calendarGate = new(1);
    private (DateOnly Start, DateOnly End, DateTimeOffset Expires, IReadOnlyDictionary<DateOnly, MarketSessionSchedule> Calendar)? cachedCalendar;
    private sealed record Entry(Task<ChartHistoryBatch> Load, DateTimeOffset Expires, DateTimeOffset Used);
    private sealed class PartialCalendarException(IReadOnlyDictionary<DateOnly, MarketSessionSchedule> verified)
        : Exception("The exchange calendar does not cover every date requested for this chart.")
    {
        public IReadOnlyDictionary<DateOnly, MarketSessionSchedule> Verified { get; } = verified;
    }

    // Weekly history shares the daily cache and starts strictly before its signed session boundary.
    public async Task<ChartHistoryBatch> ReadWeeklyAsync(
        string symbol, DateTimeOffset cutoff, bool paged, CancellationToken cancellationToken)
    {
        if (paged && !IsWeeklyCursorBoundary(cutoff))
        {
            throw new ArgumentException("Weekly history requires an exchange session date boundary.", nameof(cutoff));
        }
        var anchor = ChartBarProjector.NewYorkDate(cutoff.AddTicks(-1));
        try
        {
            return await ReadAsync(symbol, true, anchor, cancellationToken);
        }
        catch (PartialCalendarException partial) when (!cancellationToken.IsCancellationRequested)
        {
            // Use the already verified dates. Weekly projection omits only the weeks with missing schedule proof.
            return await ReadAsync(symbol, true, anchor, cancellationToken, partial.Verified);
        }
    }

    // The boundary is the first scheduled session's New York midnight, including its historical DST offset.
    internal static bool IsWeeklyCursorBoundary(DateTimeOffset cutoff) =>
        cutoff == ChartBarProjector.At(ChartBarProjector.NewYorkDate(cutoff), TimeOnly.MinValue);

    // The minutes of the latest session, or of the one before it until the next has minutes: two provider reads instead of fifteen.
    // An intraday chart's loaded history is used when there is one.
    public Task<ChartHistoryBatch> ReadLatestMinutesAsync(string symbol, DateOnly anchor, CancellationToken cancellationToken)
    {
        bool full;
        lock (gate) full = cache.TryGetValue(new ChartHistoryKey(symbol, false, anchor), out var hit) &&
            hit.Load.IsCompletedSuccessfully && clock.GetUtcNow() < hit.Expires;
        return ReadAsync(symbol, false, anchor, cancellationToken, latestOnly: !full);
    }

    // Share underlying daily or minute work across display intervals and contexts.
    // Pending loads own a bounded deadline independent of any one subscriber.
    public Task<ChartHistoryBatch> ReadAsync(string symbol, bool daily, DateOnly anchor, CancellationToken cancellationToken,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? partialCalendar = null, bool latestOnly = false)
    {
        var key = new ChartHistoryKey(symbol, daily, anchor, partialCalendar is not null, latestOnly);
        var now = clock.GetUtcNow();
        Task<ChartHistoryBatch> load;
        lock (gate)
        {
            if (cache.TryGetValue(key, out var hit) && (!hit.Load.IsCompleted || now < hit.Expires))
            {
                cache[key] = hit with { Used = now };
                load = hit.Load;
            }
            else
            {
                var previous = hit?.Load.IsCompletedSuccessfully == true ? hit.Load.Result : MostRecentSeed(key);
                cache.Remove(key);
                if (cache.Count >= MaximumEntries)
                {
                    var oldest = cache.Where(item => item.Value.Load.IsCompleted)
                        .OrderBy(item => item.Value.Used).FirstOrDefault();
                    if (oldest.Value is null)
                    {
                        throw new InvalidOperationException("The bounded chart history queue is full.");
                    }
                    cache.Remove(oldest.Key);
                }

                load = LoadAsync(symbol, daily, anchor, previous, partialCalendar, latestOnly ? 2 : 15);
                var recent = anchor >= ChartBarProjector.NewYorkDate(now).AddDays(-1);
                var expires = now.Add(recent ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(15));
                cache.Add(key, new Entry(load, expires, now));
            }
        }

        return load.WaitAsync(cancellationToken);
    }

    // Only active source entries can own retained indicator profiles.
    public bool IsActive(ChartHistoryKey key)
    {
        lock (gate) return cache.ContainsKey(key);
    }

    // Reuse already loaded regular-session proof for RVOL without fetching or extending a history entry.
    public ChartHistoryBatch[] WarmMinuteHistory(string symbol, DateOnly first, DateOnly last)
    {
        lock (gate)
            return cache.Where(pair => pair.Key.Symbol == symbol && !pair.Key.Daily &&
                    pair.Key.Anchor >= first && pair.Value.Load.IsCompletedSuccessfully)
                .OrderByDescending(pair => pair.Key.Anchor)
                .Select(pair => pair.Value.Load.Result)
                .Where(batch => batch.Sessions.Count > 0 && batch.Sessions[0] <= last)
                .Distinct(ReferenceEqualityComparer.Instance)
                .Cast<ChartHistoryBatch>().ToArray();
    }

    // A forward calendar rollover can reuse a recent completed seed. Never seed an older page from a newer anchor.
    private ChartHistoryBatch? MostRecentSeed(ChartHistoryKey key) =>
        cache.Where(pair => pair.Key.Symbol == key.Symbol && pair.Key.Daily == key.Daily && pair.Key.PartialCalendar == key.PartialCalendar &&
                pair.Key.LatestOnly == key.LatestOnly &&
                pair.Key.Anchor < key.Anchor && pair.Key.Anchor >= key.Anchor.AddDays(-7) && pair.Value.Load.IsCompletedSuccessfully)
            .OrderByDescending(pair => pair.Key.Anchor)
            .Select(pair => pair.Value.Load.Result)
            .FirstOrDefault();

    // Load one bounded history batch and retain its retrieval clock when there is no new work.
    private async Task<ChartHistoryBatch> LoadAsync(string symbol, bool daily, DateOnly anchor, ChartHistoryBatch? previous,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? partialCalendar, int minuteSessions)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await permits.WaitAsync(budget.Token);
        try
        {
            var asOf = clock.GetUtcNow().ToUniversalTime();
            var calendar = partialCalendar ?? await LoadCalendarAsync(anchor, asOf, budget.Token);
            var projector = new ChartBarProjector(calendar);
            var calendarRevision = ChartInputRevision.Calendar(calendar);
            var eligible = partialCalendar is null
                ? calendar.Where(pair => pair.Key <= anchor && pair.Value.IsTradingDay)
                    .Select(pair => pair.Key).Order().TakeLast(daily ? MaximumDaily : minuteSessions).ToArray()
                : SelectPartialCalendarDates(partialCalendar, anchor);
            if (eligible.Length == 0)
            {
                return new ChartHistoryBatch(projector, eligible, new Dictionary<DateTimeOffset, ChartSourceBar>(),
                    new Dictionary<DateTimeOffset, DateTimeOffset>(), new HashSet<DateTimeOffset>(), new HashSet<DateOnly>(),
                    new Dictionary<DateOnly, DateTimeOffset>(), new Dictionary<DateOnly, ChartMinuteAcquisition>(),
                    null, null, "No scheduled exchange sessions were returned for this window.", calendarRevision);
            }

            var state = new HistoryRefresh(previous, eligible[0]);
            DateOnly[] dailyDates = daily ? SelectDailyDates(projector, eligible, state, asOf) : [];
            MinuteRead[] minuteReads = daily ? [] : PlanMinuteReads(eligible, state, asOf);
            var firstRequested = daily ? dailyDates.FirstOrDefault() : minuteReads.LastOrDefault()?.Date ?? default;
            if (firstRequested == default)
            {
                if (previous is not null && previous.Sessions.SequenceEqual(eligible))
                {
                    return previous with { Projector = projector, CalendarRevision = calendarRevision };
                }

                return state.ToBatch(projector, eligible, daily, asOf, previous?.Limitation, calendarRevision);
            }

            var lastRequested = daily ? dailyDates[^1] : minuteReads[0].Date;
            await LoadStoredAsync(symbol, daily, firstRequested, lastRequested, state, asOf, budget.Token);
            var limitation = daily
                ? await FetchDailyAsync(symbol, projector, dailyDates, state, asOf, budget.Token)
                : await FetchMinutesAsync(symbol, projector, minuteReads, state, asOf, budget.Token);
            if (!daily && limitation is null && eligible.Any(date => MinuteSessionEnd(date) + liveSettlementDelay <= asOf &&
                    !state.Acquired.Contains(date) && !state.Retry.ContainsKey(date)))
            {
                limitation = "Some scheduled SIP sessions have not completed history acquisition.";
            }
            return state.ToBatch(projector, eligible, daily, asOf, limitation, calendarRevision);
        }
        finally
        {
            permits.Release();
        }
    }

    // Count unverified dates against the daily acquisition cap in case the provider returns a candle for one.
    private static DateOnly[] SelectPartialCalendarDates(IReadOnlyDictionary<DateOnly, MarketSessionSchedule> calendar, DateOnly anchor)
    {
        if (calendar.Count == 0) return [];
        var dates = new Stack<DateOnly>();
        var first = calendar.Keys.Min();
        var slots = MaximumDaily;
        for (var date = anchor; date >= first && slots > 0; date = date.AddDays(-1))
        {
            if (!calendar.TryGetValue(date, out var session)) slots--;
            else if (session.IsTradingDay)
            {
                dates.Push(date);
                slots--;
            }
        }
        return dates.ToArray();
    }

    // Load stored prices only for eligible dates. Stored receipts cannot clear a known provider conflict.
    private async Task LoadStoredAsync(string symbol, bool daily, DateOnly first, DateOnly last,
        HistoryRefresh state, DateTimeOffset asOf, CancellationToken cancellationToken)
    {
        var interval = daily ? "1d" : "1m";
        var start = ChartBarProjector.At(first, TimeOnly.MinValue);
        var end = ChartBarProjector.At(last.AddDays(1), TimeOnly.MinValue);
        var stored = await candles.ReadBarsAsync(
            new CandleStoreReadRequest("market-state", "shared", "alpaca-sip", symbol, interval, start, end,
                Source: daily ? null : "stream", AsOfUtc: asOf), cancellationToken);
        var materialized = clock.GetUtcNow().ToUniversalTime();
        foreach (var bar in stored.Where(bar => Compatible(bar, symbol, interval)).TakeLast(daily ? MaximumDaily : MaximumMinutes))
        {
            var utc = bar.Timestamp.ToUniversalTime();
            var date = ChartBarProjector.NewYorkDate(utc);
            // A day whose download is complete needs no stored minutes any more.
            if (daily ? state.DailyConflicts.Contains(date) : state.Acquired.Contains(date)) continue;
            if (!state.Bars.TryGetValue(utc, out var prior) || bar.KnownAtUtc is { } received && received > prior.AvailableAtUtc)
            {
                state.Bars[utc] = Source(bar, "shared_store", materialized, TimeSpan.Zero);
                state.Quiet.Remove(utc);
            }
        }
    }

    // Plan completed native daily dates, with bounded active-hours overlap reconciliation.
    private DateOnly[] SelectDailyDates(ChartBarProjector projector, DateOnly[] eligible, HistoryRefresh state, DateTimeOffset asOf)
    {
        var due = eligible.Where(date => projector.Regular(date) is { } range && range.EndUtc + liveSettlementDelay <= asOf).ToArray();
        var reconcile = projector.Segment(asOf) == "regular" &&
            (state.DailyReconciledAtUtc is not { } previous || asOf - previous >= FullReconciliationInterval);
        var newClose = due.Length > 0 && !state.Acquired.Contains(due[^1]) && CanRetry(state, due[^1], asOf);
        var recent = due.TakeLast(2).ToHashSet();
        return due.Where(date => CanRetry(state, date, asOf) &&
            (!state.Acquired.Contains(date) || (reconcile || newClose) && recent.Contains(date))).ToArray();
    }

    // Plan advancing settled-minute ranges, a final full read at close and periodic full reconciliation while active.
    private MinuteRead[] PlanMinuteReads(DateOnly[] eligible, HistoryRefresh state, DateTimeOffset asOf)
    {
        var delayed = asOf - liveSettlementDelay;
        var settled = delayed.AddTicks(-(delayed.UtcTicks % TimeSpan.TicksPerMinute));
        var pending = new List<MinuteRead>();
        foreach (var date in eligible.Reverse())
        {
            if (state.Acquired.Contains(date)) continue;
            var start = ChartBarProjector.At(date, new TimeOnly(4, 0));
            var sessionEnd = MinuteSessionEnd(date);
            var end = settled < sessionEnd ? settled : sessionEnd;
            if (start >= end) continue;

            state.MinuteAcquisitions.TryGetValue(date, out var prior);
            var final = end == sessionEnd;
            var firstFinalAttempt = final && (prior?.FullReadAtUtc is not { } lastFull || lastFull < sessionEnd + liveSettlementDelay);
            if (!firstFinalAttempt && !CanRetry(state, date, asOf)) continue;

            var full = final || prior is null || prior.NeedsFullRepair || prior.VerifiedThroughUtc is null ||
                prior.FullReadAtUtc is not { } recent || asOf - recent >= FullReconciliationInterval;
            if (!full && prior?.VerifiedThroughUtc == end) continue;

            var overlap = prior?.VerifiedThroughUtc - MinuteQueryOverlap;
            var queryStart = !full && overlap is { } from && from > start ? from : start;
            pending.Add(new MinuteRead(date, start, sessionEnd, queryStart, end));
        }
        return pending.ToArray();
    }

    // A backed-off source date may be probed again at its recorded retry boundary.
    private static bool CanRetry(HistoryRefresh state, DateOnly date, DateTimeOffset asOf) =>
        !state.Retry.TryGetValue(date, out var retryAt) || retryAt <= asOf;

    // This is the chart's approved extended-hours cutoff for scheduled trading dates.
    private static DateTimeOffset MinuteSessionEnd(DateOnly date) => ChartBarProjector.At(date, new TimeOnly(20, 0));

    private sealed record MinuteRead(DateOnly Date, DateTimeOffset SessionStart, DateTimeOffset SessionEnd,
        DateTimeOffset Start, DateTimeOffset End)
    {
        public bool IsFull => Start == SessionStart;
    }

    // Verify all civil dates, including the final Sunday for the anchored weekly bucket.
    private async Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> LoadCalendarAsync(
        DateOnly anchor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await calendarGate.WaitAsync(cancellationToken);
        try
        {
            var start = anchor.AddDays(-780);
            var end = anchor.AddDays(12);
            if (cachedCalendar is { } existing && existing.Start <= start && existing.End >= end && existing.Expires > now)
            {
                return existing.Calendar;
            }
            if (provider.Value is not IMarketSessionScheduleProvider source)
            {
                throw new InvalidDataException("An authoritative New York exchange calendar is required for chart data.");
            }

            var bufferedStart = start.AddDays(-7);
            var bufferedEnd = end.AddDays(7);
            var loaded = await source.LoadMarketSessionSchedulesAsync(bufferedStart, bufferedEnd, cancellationToken);
            if (Enumerable.Range(bufferedStart.DayNumber, bufferedEnd.DayNumber - bufferedStart.DayNumber + 1)
                .Select(DateOnly.FromDayNumber).Any(date => !loaded.TryGetValue(date, out var day) || !IsVerifiedDate(date, day)))
            {
                throw new PartialCalendarException(loaded.Where(pair => pair.Key >= bufferedStart &&
                    pair.Key <= bufferedEnd && IsVerifiedDate(pair.Key, pair.Value)).ToDictionary());
            }

            cachedCalendar = (bufferedStart, bufferedEnd, now.AddHours(6), loaded);
            return loaded;
        }
        finally
        {
            calendarGate.Release();
        }
    }

    // Closed dates and a positive-duration regular window are the only usable schedule entries.
    private static bool IsVerifiedDate(DateOnly date, MarketSessionSchedule day) =>
        day.TradeDate == date && (!day.IsTradingDay || day.RegularOpen < day.RegularClose);

    // Native daily rows use one bounded query for due dates, including an overlap when the latest close arrives.
    private async Task<string?> FetchDailyAsync(string symbol, ChartBarProjector projector,
        DateOnly[] dates, HistoryRefresh state, DateTimeOffset asOf, CancellationToken cancellationToken)
    {
        var start = ChartBarProjector.At(dates[0], TimeOnly.MinValue);
        var end = ChartBarProjector.At(dates[^1].AddDays(1), TimeOnly.MinValue).AddTicks(-1);
        try
        {
            var loaded = await FetchAsync(symbol, "1d", start, end < asOf ? end : asOf, MaximumDaily, cancellationToken);
            var retrieved = clock.GetUtcNow().ToUniversalTime();
            // Keep completed rows between queued repair dates in the same coherent response.
            // Dropping them would make retained candles look like unverified islands after a revision.
            var confirmed = ReadDailyResponse(projector, state, loaded, asOf, retrieved);
            DropUnprovedStoredBars(state.Bars, confirmed, dates[0], dates[^1], retrieved);
            MergeHistory(state.Bars, confirmed, retrieved, state.Breaks);
            var observed = confirmed.Keys.Select(ChartBarProjector.NewYorkDate).ToHashSet();
            foreach (var date in dates)
            {
                // A revision probe omitting a previously verified daily row cannot retract it without removal evidence.
                if (!state.Acquired.Contains(date))
                {
                    TrackAcquisition(date, observed.Contains(date), retrieved, state.Acquired, state.Retry);
                }
            }
            state.DailyReconciledAtUtc = retrieved;
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Daily chart history unavailable for {Symbol}.", symbol);
            return "The daily SIP history read did not complete. Showing retained compatible candles.";
        }
    }

    // Remove only ambiguous confirmed sessions from chart state, and clear a conflict only on a coherent daily response.
    private Dictionary<DateTimeOffset, OhlcvBar> ReadDailyResponse(ChartBarProjector projector, HistoryRefresh state,
        RetrievedBars loaded, DateTimeOffset asOf, DateTimeOffset retrieved)
    {
        var complete = loaded.Bars.GroupBy(bar => ChartBarProjector.NewYorkDate(bar.Timestamp))
            .Where(group => projector.Regular(group.Key) is { } range && range.EndUtc + liveSettlementDelay <= asOf);
        var confirmed = new Dictionary<DateTimeOffset, OhlcvBar>();
        var conflicts = new HashSet<DateOnly>();
        foreach (var group in complete)
        {
            var rows = group.Take(2).ToArray();
            if (rows.Length > 1 || loaded.DailyConflicts.Contains(group.Key))
            {
                conflicts.Add(group.Key);
                state.DailyConflicts.Add(group.Key);
                TrackAcquisition(group.Key, false, retrieved, state.Acquired, state.Retry);
                continue;
            }
            if (state.DailyConflicts.Remove(group.Key))
                TrackAcquisition(group.Key, true, retrieved, state.Acquired, state.Retry);
            confirmed.Add(rows[0].Timestamp, rows[0]);
        }
        if (conflicts.Count > 0)
        {
            foreach (var stamp in state.Bars.Keys.Where(stamp => conflicts.Contains(ChartBarProjector.NewYorkDate(stamp))).ToArray())
                state.Bars.Remove(stamp);
        }
        return confirmed;
    }

    // Acquire each planned minute range atomically. Partial pagination never changes visible proof.
    private async Task<string?> FetchMinutesAsync(string symbol, ChartBarProjector projector,
        IReadOnlyList<MinuteRead> reads, HistoryRefresh state, DateTimeOffset asOf, CancellationToken cancellationToken)
    {
        foreach (var read in reads)
        {
            state.MinuteAcquisitions.TryGetValue(read.Date, out var prior);
            var fullAt = read.IsFull ? asOf : prior?.FullReadAtUtc;
            try
            {
                var expected = (int)(read.End - read.Start).TotalMinutes;
                var loaded = await FetchAsync(symbol, "1m", read.Start, read.End, expected, cancellationToken);
                var retrieved = clock.GetUtcNow().ToUniversalTime();
                var bars = loaded.Bars.Where(bar => projector.Segment(bar.Timestamp) is not null).ToDictionary(bar => bar.Timestamp);
                DropUnprovedStoredBars(state.Bars, bars, read.Date, read.Date, retrieved);
                var responseThrough = ApplyMinuteEvidence(state, read, loaded, bars, expected, retrieved);
                MergeHistory(state.Bars, bars, retrieved, state.Breaks);
                var through = AdvanceMinuteProof(state, read, prior?.VerifiedThroughUtc, responseThrough);
                var verified = through == read.End;
                state.MinuteAcquisitions[read.Date] = new ChartMinuteAcquisition(through, fullAt, !verified);
                if (read.IsFull)
                {
                    if (read.End == read.SessionEnd)
                    {
                        TrackAcquisition(read.Date, verified, retrieved, state.Acquired, state.Retry);
                    }
                    else if (!verified)
                    {
                        state.Retry[read.Date] = retrieved + UnverifiedHistoryRetry;
                    }
                    else
                    {
                        state.Retry.Remove(read.Date);
                    }
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || cancellationToken.IsCancellationRequested)
            {
                state.MinuteAcquisitions[read.Date] = new ChartMinuteAcquisition(prior?.VerifiedThroughUtc, fullAt, true);
                if (read.End == read.SessionEnd) state.Retry.Remove(read.Date);
                logger.LogWarning(exception, "Intraday chart history unavailable for {Symbol} on {SessionDate}.", symbol, read.Date);
                return "Part of the intraday SIP history is unavailable. Gaps remain visible.";
            }
        }
        return null;
    }

    // Bound omission evidence to an archived nonempty interval and preserve clocks for unchanged candles and quiet minutes.
    private static DateTimeOffset? ApplyMinuteEvidence(HistoryRefresh state, MinuteRead read, RetrievedBars loaded,
        IReadOnlyDictionary<DateTimeOffset, OhlcvBar> bars, int expected, DateTimeOffset retrieved)
    {
        foreach (var stamp in bars.Keys) state.Quiet.Remove(stamp);
        var provesOmissions = loaded.ProvesOmissions && bars.Count > 0;
        if (!provesOmissions) return loaded.Archived && bars.Count == expected ? read.End : null;

        var through = read.End;
        for (var minute = read.Start; minute < read.End; minute = minute.AddMinutes(1))
        {
            if (bars.ContainsKey(minute)) continue;
            if (state.Bars.TryGetValue(minute, out var retained))
            {
                if (retained.SourceKind != "retrieved_sip")
                {
                    // A later omission cannot undo independently accepted stored stream evidence.
                    if (minute < through) through = minute;
                    continue;
                }
                state.Bars.Remove(minute);
            }
            state.Quiet.TryAdd(minute, retrieved);
        }
        return through;
    }

    // Full archived intervals establish their own coverage. A suffix still needs a verified overlap.
    private static DateTimeOffset? AdvanceMinuteProof(HistoryRefresh state, MinuteRead read,
        DateTimeOffset? prior, DateTimeOffset? responseThrough)
    {
        if (responseThrough is { } fullThrough && read.IsFull)
        {
            return fullThrough > read.Start ? fullThrough : null;
        }

        var firstBreak = state.Breaks.Where(time => time >= read.Start && time < read.End)
            .DefaultIfEmpty(read.End).Min();
        var nextThrough = responseThrough ?? prior;
        if (prior is not { } established || established < read.Start || nextThrough is null) return prior;
        return nextThrough <= firstBreak ? nextThrough : firstBreak;
    }

    // Back off a completed but unproved old window without treating it as closed
    // evidence. Actual transport failures can retry at the normal cache refresh.
    private static void TrackAcquisition(DateOnly date, bool covered, DateTimeOffset retrieved,
        HashSet<DateOnly> acquired, Dictionary<DateOnly, DateTimeOffset> retry)
    {
        if (covered)
        {
            acquired.Add(date);
            retry.Remove(date);
        }
        else
        {
            acquired.Remove(date);
            retry[date] = retrieved + UnverifiedHistoryRetry;
        }
    }

    // Use the adapter's archival capture mode for explicit pagination proof and
    // an enforced row ceiling. Other sources can supply prices, not omission proof.
    private async Task<RetrievedBars> FetchAsync(
        string symbol, string interval, DateTimeOffset start, DateTimeOffset end, int cap, CancellationToken cancellationToken)
    {
        var owner = provider.Value;
        var output = new Dictionary<DateTimeOffset, OhlcvBar>();
        var daily = interval == "1d";
        var receivedDaily = 0;
        var dailyConflicts = new HashSet<DateOnly>();
        if (owner is IHistoricalMarketDataEvidenceProvider archive)
        {
            var capture = await archive.CaptureHistoricalBarsAsync(symbol, interval, start, end, daily ? cap : cap + 1L, cancellationToken);
            if (!capture.Evidence.PaginationCompleted || capture.Evidence.Responses.Count == 0)
            {
                throw new InvalidDataException("The chart provider could not prove complete archived pagination.");
            }

            foreach (var bar in capture.Bars)
            {
                Accept(bar);
            }

            var provesOmissions = output.Count > 0 && owner is IMarketDataCompletenessProvider
                { OmittedSubDailyIntervalsMeanNoQualifyingTrades: true } &&
                output.Values.All(bar => bar.CoverageVerifiedThroughUtc >= end);
            return new RetrievedBars(output.Values.ToArray(), true, provesOmissions, dailyConflicts);
        }

        await foreach (var bar in owner.GetBarsAsync([symbol], [interval], start, end, cancellationToken))
        {
            Accept(bar);
        }
        return new RetrievedBars(output.Values.ToArray(), false, false, dailyConflicts);

        // Count every daily row before grouping. Localize a duplicate daily timestamp while a duplicate minute breaks its read.
        void Accept(OhlcvBar input)
        {
            if (daily && ++receivedDaily > cap)
                throw new InvalidDataException("The chart provider exceeded the daily history row limit.");
            var bar = CanonicalMarketBarValidator.Normalize(input);
            if (bar.Timestamp == end)
            {
                return;
            }
            if (!Compatible(bar, symbol, interval) || bar.Timestamp < start || bar.Timestamp > end || output.Count == cap)
            {
                throw new InvalidDataException("The chart provider returned incompatible or out-of-window candles.");
            }
            if (output.TryAdd(bar.Timestamp, bar with { KnownAtUtc = null })) return;
            if (!daily) throw new InvalidDataException("The chart provider returned a duplicate minute candle.");
            dailyConflicts.Add(ChartBarProjector.NewYorkDate(bar.Timestamp));
        }
    }

    private sealed record RetrievedBars(
        IReadOnlyList<OhlcvBar> Bars, bool Archived, bool ProvesOmissions, IReadOnlySet<DateOnly> DailyConflicts);

    // Own a single bounded refresh's mutable copy and publish it only after acquisition completes.
    private sealed class HistoryRefresh(ChartHistoryBatch? previous, DateOnly firstDate)
    {
        public Dictionary<DateTimeOffset, ChartSourceBar> Bars { get; } = previous?.Bars
            .Where(pair => ChartBarProjector.NewYorkDate(pair.Key) >= firstDate).ToDictionary() ?? [];
        public Dictionary<DateTimeOffset, DateTimeOffset> Quiet { get; } = previous?.Quiet
            .Where(pair => ChartBarProjector.NewYorkDate(pair.Key) >= firstDate).ToDictionary() ?? [];
        public HashSet<DateTimeOffset> Breaks { get; } = previous?.BasisBreaks
            .Where(stamp => ChartBarProjector.NewYorkDate(stamp) >= firstDate).ToHashSet() ?? [];
        public HashSet<DateOnly> Acquired { get; } = previous?.AcquiredSessions.Where(date => date >= firstDate).ToHashSet() ?? [];
        public Dictionary<DateOnly, DateTimeOffset> Retry { get; } = previous?.RetryUnverifiedAfterUtc
            .Where(pair => pair.Key >= firstDate).ToDictionary() ?? [];
        public Dictionary<DateOnly, ChartMinuteAcquisition> MinuteAcquisitions { get; } = previous?.MinuteAcquisitions
            .Where(pair => pair.Key >= firstDate).ToDictionary() ?? [];
        public HashSet<DateOnly> DailyConflicts { get; } = previous?.DailyConflicts?.Where(date => date >= firstDate).ToHashSet() ?? [];
        public DateTimeOffset? DailyReconciledAtUtc { get; set; } = previous?.DailyReconciledAtUtc;

        // Report the end of the first contiguous run of scheduled dates. Later verified islands do not bridge an older gap.
        public ChartHistoryBatch ToBatch(ChartBarProjector projector, DateOnly[] sessions, bool daily,
            DateTimeOffset asOf, string? limitation, string calendarRevision)
        {
            DateTimeOffset? through = null;
            foreach (var date in sessions)
            {
                if (daily)
                {
                    if (!Acquired.Contains(date) || projector.Regular(date) is not { } range || range.EndUtc > asOf ||
                        Breaks.Any(time => time > (through ?? DateTimeOffset.MinValue) && time < range.EndUtc)) break;
                    through = range.EndUtc;
                }
                else
                {
                    if (!MinuteAcquisitions.TryGetValue(date, out var prior) || prior.VerifiedThroughUtc is null) break;
                    through = prior.VerifiedThroughUtc;
                    if (!Acquired.Contains(date)) break;
                }
            }
            return new ChartHistoryBatch(projector, sessions, Bars, Quiet, Breaks, Acquired, Retry,
                MinuteAcquisitions, DailyReconciledAtUtc, through, limitation, calendarRevision, DailyConflicts);
        }
    }

    /// <summary>
    /// Remove the stored live candles of the read days from this chart when the download does not show the same prices, or has none of their minutes.
    /// The download replaces them, so no gap in the averages is needed. Candles of the current day stay: a split or dividend never changes them.
    /// The stored files are not touched.
    /// </summary>
    private static void DropUnprovedStoredBars(Dictionary<DateTimeOffset, ChartSourceBar> history,
        IReadOnlyDictionary<DateTimeOffset, OhlcvBar> retrieved, DateOnly first, DateOnly last, DateTimeOffset retrievedAt)
    {
        var today = ChartBarProjector.NewYorkDate(retrievedAt);
        if (retrieved.Count == 0 || first == today) return;
        var stored = history.Where(item => item.Value.SourceKind == "shared_store" &&
            ChartBarProjector.NewYorkDate(item.Key) is var date && date >= first && date <= last).ToArray();
        if (HaveSamePriceBasis(stored.Where(item => retrieved.ContainsKey(item.Key)).Select(item => (item.Value.Bar, retrieved[item.Key])), today)) return;
        foreach (var (stamp, _) in stored) history.Remove(stamp);
    }

    // Take over one coherent download. When it is on another price basis than an earlier download of the same candles,
    // mark both ends of the replaced part, so no average is drawn across them.
    private static void MergeHistory(Dictionary<DateTimeOffset, ChartSourceBar> history,
        IReadOnlyDictionary<DateTimeOffset, OhlcvBar> retrieved, DateTimeOffset retrievedAt, HashSet<DateTimeOffset> breaks)
    {
        var overlapping = retrieved.Where(item => history.ContainsKey(item.Key)).OrderBy(item => item.Key).ToArray();
        // A split or dividend always changes the earliest day, so for daily candles that one decides and a corrected close of a later day is harmless.
        var deciding = overlapping.Take(overlapping.FirstOrDefault().Value?.Timeframe == "1d" ? 1 : overlapping.Length).ToArray();
        if (deciding.Length > 0 && !HaveSamePriceBasis(deciding.Select(item => (history[item.Key].Bar, item.Value)),
                ChartBarProjector.NewYorkDate(retrievedAt)))
        {
            var first = retrieved.Keys.Min();
            var last = retrieved.Keys.Max();
            if (history.Keys.Any(stamp => stamp < first)) breaks.Add(first);
            var after = history.Keys.Where(stamp => stamp > last).Order().FirstOrDefault();
            if (after != default) breaks.Add(after);
            // Earlier candles inside the replaced part that the download does not contain stand alone.
            breaks.UnionWith(history.Keys.Where(stamp => stamp > first && stamp < last && !retrieved.ContainsKey(stamp)));
        }
        foreach (var (utc, bar) in retrieved)
        {
            if (!history.TryGetValue(utc, out var stored) || !SamePrices(stored.Bar, bar))
            {
                history[utc] = Source(bar, "retrieved_sip", retrievedAt, TimeSpan.Zero);
            }
        }
    }

    /// <summary>
    /// Whether two sources give the candles they share on the same price basis. A split or a dividend changes every price of the days before it, while Alpaca's later
    /// corrections change single candles. So on every shared New York day the closes of at least half of the candles must agree within 0.1% or one cent; a smaller
    /// adjustment cannot be seen on the chart. Each day counts alone. The current day is never adjusted, so there only the feed must agree. Without a shared
    /// candle nothing is proven.
    /// </summary>
    internal static bool HaveSamePriceBasis(IEnumerable<(OhlcvBar Left, OhlcvBar Right)> shared, DateOnly today)
    {
        var days = shared.GroupBy(pair => ChartBarProjector.NewYorkDate(pair.Left.Timestamp),
            pair => HaveSameLabels(pair.Left, pair.Right) && (ChartBarProjector.NewYorkDate(pair.Left.Timestamp) == today ||
                Math.Abs(pair.Left.Close - pair.Right.Close) <= Allowed(pair.Right.Close))).ToArray();
        return days.Length > 0 && days.All(day => day.Count(agrees => agrees) * 2 >= day.Count());

        // The largest difference that is no change of the basis. One cent is the smallest price step of stocks from $1.
        static decimal Allowed(decimal close) => close >= 1m ? Math.Max(close * 0.001m, 0.01m) : close * 0.001m;
    }

    // Matching labels alone cannot prove a source join.
    internal static bool SamePrices(OhlcvBar left, OhlcvBar right) =>
        left.Open == right.Open && left.High == right.High && left.Low == right.Low &&
        left.Close == right.Close && left.Volume == right.Volume && HaveSameLabels(left, right);

    // The same feed and the same way of adjusting for splits and dividends.
    private static bool HaveSameLabels(OhlcvBar left, OhlcvBar right) =>
        left.DataFeed.Equals(right.DataFeed, StringComparison.OrdinalIgnoreCase) &&
        left.AdjustmentPolicy.Equals(right.AdjustmentPolicy, StringComparison.OrdinalIgnoreCase);

    // Carry actual source receipt where recorded, and a stable reconstruction stamp otherwise.
    internal static ChartSourceBar Source(OhlcvBar bar, string kind, DateTimeOffset retrievedAt, TimeSpan closeDelay)
    {
        var retrieved = bar.KnownAtUtc is null ? retrievedAt : (DateTimeOffset?)null;
        var clock = bar.KnownAtUtc?.ToUniversalTime() ?? retrievedAt;
        var end = bar.Timestamp.ToUniversalTime() + closeDelay;
        return new ChartSourceBar(bar, kind, retrieved, clock > end ? clock : end);
    }

    // Fail closed on mixed feed/basis data even when ticker and timestamps match.
    internal static bool Compatible(OhlcvBar bar, string symbol, string interval) =>
        bar.Ticker.Equals(symbol, StringComparison.OrdinalIgnoreCase) &&
        bar.Timeframe.Equals(interval, StringComparison.OrdinalIgnoreCase) &&
        bar.DataFeed.Equals("sip", StringComparison.OrdinalIgnoreCase) &&
        bar.AdjustmentPolicy.Equals("all", StringComparison.OrdinalIgnoreCase) &&
        CanonicalMarketBarValidator.IsValid(bar, interval == "1m", out _);
}
