using System.Runtime.CompilerServices;
using System.Text.Json;
using TradingFlow.Data.Csv;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Indicators;

namespace TradingFlow.Backtesting;

/// <summary>Owns verified read-only source leases for a fixed comparison; no provider exposed here can collect replacements.</summary>
public sealed class PreparedMarketDataHandle : IDisposable
{
    internal sealed record VerifiedPart(CachedMarketDataProvider.VerifiedPreparedVersion Source,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? Calendar);

    private readonly PreparedMarketDataFileSet leases;
    private readonly PreparedMarketDataRequest request;
    private readonly IReadOnlyList<PreparedMarketDataService.Query> queries;
    private readonly IReadOnlyList<PreparedMarketDataPart> parts;
    private readonly IReadOnlyDictionary<string, VerifiedPart> verifiedParts;
    private bool disposed;

    /// <summary>Constructs a handle only after the complete request, selection and source files have been verified.</summary>
    internal PreparedMarketDataHandle(PreparedMarketDataRequest request,
        IReadOnlyList<PreparedMarketDataService.Query> queries, IReadOnlyList<PreparedMarketDataPart> parts,
        PreparedMarketDataSummary summary, PreparedMarketDataFileSet leases,
        IReadOnlyDictionary<string, VerifiedPart> verifiedParts, BacktestReplayMetrics metrics)
    {
        this.request = request;
        this.queries = queries;
        this.parts = parts;
        this.leases = leases;
        Summary = summary;
        VerifiedFiles = leases.Paths.Order(StringComparer.Ordinal).ToArray();
        this.verifiedParts = verifiedParts;
        Metrics = metrics;
    }

    public PreparedMarketDataSummary Summary { get; }
    public BacktestReplayMetrics Metrics { get; }
    public IReadOnlyList<string> VerifiedFiles { get; }
    // Index this book's verified native sources once, so each projection can bind its exact prefix without scanning the comparison.
    internal Func<string, string, DateTimeOffset, DateTimeOffset, object?> CreateProjectionSourceLookup(BacktestRunConfig run)
    {
        var selected = SelectParts(run);
        var calendars = selected.Where(part => part.Version.IsCalendar).OrderBy(part => part.QueryId, StringComparer.Ordinal)
            .Select(Describe).ToArray();
        var sources = selected.Where(part => !part.Version.IsCalendar).ToLookup(part => SourceKey.ForVersion(part.Version), Describe);
        return (ticker, timeframe, start, end) =>
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var matches = sources[new SourceKey(ticker.ToUpperInvariant(), timeframe.ToUpperInvariant(), start, end)].Take(2).ToArray();
            return matches.Length == 1 ? matches.Concat(calendars).ToArray() : null;
        };

        object Describe(PreparedMarketDataPart part) => new
        {
            part.Version.Ticker, part.Version.Timeframe, part.Version.StartUtc, part.Version.EndUtc,
            part.Version.IsCalendar, part.Version.ProviderIdentity, part.Version.DataFeed, part.Version.AdjustmentPolicy,
            part.Version.OmittedSubDailyIntervalsMeanNoQualifyingTrades,
            Files = verifiedParts[part.QueryId].Source.Evidence.Select(file => new { file.Length, file.Sha256 })
                .Distinct().OrderBy(file => file.Sha256, StringComparer.Ordinal).ThenBy(file => file.Length).ToArray()
        };
    }

    /// <summary>Restricts a child to admitted book requirements while ignoring its disposable workspace paths.</summary>
    public IMarketDataProvider CreateProvider(BacktestRunConfig run)
    {
        var selected = SelectParts(run).Select(part => verifiedParts[part.QueryId]).ToArray();
        return selected.Any(part => part.Calendar is not null)
            ? new CalendarProvider(this, selected, run.Engine.MaxRetainedReplayBars)
            : new PinnedProvider(this, selected, run.Engine.MaxRetainedReplayBars);
    }

    private PreparedMarketDataPart[] SelectParts(BacktestRunConfig run)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var resolved = PreparedMarketDataService.ResolveRun(run, request.EvaluationCutoffUtc);
        var matches = request.Books.Where(book => Matches(PreparedMarketDataService.ResolveRun(book.Run, request.EvaluationCutoffUtc), resolved))
            .Select(book => book.BookId).ToHashSet(StringComparer.Ordinal);
        if (matches.Count == 0) throw new InvalidDataException("Run is not a book admitted to this prepared comparison.");
        var allowed = queries.Where(query => query.Books.Any(matches.Contains)).Select(query => query.Id).ToHashSet(StringComparer.Ordinal);
        return parts.Where(part => allowed.Contains(part.QueryId)).ToArray();
    }

    private readonly record struct SourceKey(string Ticker, string Timeframe, DateTimeOffset Start, DateTimeOffset End)
    {
        internal static SourceKey ForVersion(PreparedMarketDataVersion version) =>
            new(version.Ticker.ToUpperInvariant(), version.Timeframe.ToUpperInvariant(), version.StartUtc, version.EndUtc);
    }

    /// <summary>Matches source semantics and accepted bounds, permitting only resolved historical-universe subsets.</summary>
    private static bool Matches(BacktestRunConfig admitted, BacktestRunConfig actual) =>
        admitted.Provider.Equals(actual.Provider, StringComparison.OrdinalIgnoreCase) &&
        admitted.Providers.Alpaca.DataFeed.Equals(actual.Providers.Alpaca.DataFeed, StringComparison.OrdinalIgnoreCase) &&
        admitted.Engine.ExecutionReplayPolicyId == actual.Engine.ExecutionReplayPolicyId &&
        admitted.TimeWindow == actual.TimeWindow &&
        actual.Tickers.All(ticker => admitted.Tickers.Concat(admitted.Universe?.Candidates ?? []).Contains(ticker, StringComparer.OrdinalIgnoreCase)) &&
        actual.Intervals.All(interval => admitted.Intervals.Contains(interval, StringComparer.OrdinalIgnoreCase));

    /// <summary>Releases read sharing only; committed request, candles, calendars and original receipts remain retained.</summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        leases.Dispose();
    }

    private class PinnedProvider : IMarketDataProvider, IMarketDataProvenanceProvider, IMarketDataCompletenessProvider
    {
        protected readonly PreparedMarketDataHandle Owner;
        protected readonly IReadOnlyList<VerifiedPart> Parts;
        private readonly ILookup<SourceKey, CachedMarketDataProvider.VerifiedPreparedVersion> nativeVersions;
        private readonly long maximum;

        /// <summary>Retains immutable version descriptors without opening another source adapter.</summary>
        public PinnedProvider(PreparedMarketDataHandle owner, IReadOnlyList<VerifiedPart> parts, long maximum)
        {
            Owner = owner;
            Parts = parts;
            this.maximum = maximum;
            nativeVersions = parts.Where(part => part.Calendar is null).Select(part => part.Source)
                .ToLookup(source => SourceKey.ForVersion(source.Version));
        }

        public bool OmittedSubDailyIntervalsMeanNoQualifyingTrades =>
            Parts.Select(part => part.Source.Version).Where(version => !version.IsCalendar).All(version => version.OmittedSubDailyIntervalsMeanNoQualifyingTrades);

        public MarketDataProvenance MarketDataProvenance
        {
            get
            {
                var identities = Parts.Select(part => part.Source.Version).Where(version => !version.IsCalendar).Select(version =>
                    new MarketDataProvenance(version.ProviderIdentity, version.DataFeed, version.AdjustmentPolicy)).Distinct().ToArray();
                return identities.Length == 1 ? identities[0] : throw new InvalidDataException("Prepared book contains inconsistent source provenance.");
            }
        }

        /// <summary>Reads only exact admitted source slices; absent or corrupt versions fail without any network fallback.</summary>
        public async IAsyncEnumerable<OhlcvBar> GetBarsAsync(IReadOnlyCollection<string> tickers,
            IReadOnlyCollection<string> timeframes, DateTimeOffset start, DateTimeOffset end,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Owner.disposed, Owner);
            await Task.CompletedTask;
            foreach (var ticker in tickers)
                foreach (var timeframe in timeframes)
                {
                    var selected = nativeVersions[new SourceKey(ticker.ToUpperInvariant(), timeframe.ToUpperInvariant(), start, end)]
                        .Take(2).ToArray();
                    if (selected.Length != 1) throw new InvalidDataException($"No unique pinned source request for {ticker} {timeframe} {start:O} through {end:O}.");
                    foreach (var bar in CachedMarketDataProvider.ReadVerifiedPreparedBars(selected[0], maximum, cancellationToken,
                                 Owner.Metrics.RecordCsvRowsParsed))
                        yield return bar;
                }
        }
    }

    private sealed class CalendarProvider : PinnedProvider, IMarketSessionScheduleProvider
    {
        /// <summary>Exposes calendars only for books whose admitted source actually supplied authoritative sessions.</summary>
        public CalendarProvider(PreparedMarketDataHandle owner, IReadOnlyList<VerifiedPart> parts, long maximum)
            : base(owner, parts, maximum) { }

        /// <summary>Reads the exact selected calendar; newly requested dates cannot trigger provider collection.</summary>
        public async Task<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> LoadMarketSessionSchedulesAsync(
            DateOnly startDateInclusive, DateOnly endDateInclusive, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Owner.disposed, Owner);
            await Task.CompletedTask;
            cancellationToken.ThrowIfCancellationRequested();
            var selected = Parts.Where(part => part.Calendar is not null &&
                DateOnly.FromDateTime(part.Source.Version.StartUtc.UtcDateTime) == startDateInclusive &&
                DateOnly.FromDateTime(part.Source.Version.EndUtc.UtcDateTime) == endDateInclusive).ToArray();
            if (selected.Length != 1)
                throw new InvalidDataException($"Exchange dates {startDateInclusive:yyyy-MM-dd} through {endDateInclusive:yyyy-MM-dd} are not pinned in this prepared book.");
            return selected[0].Calendar!;
        }
    }
}

public sealed partial class PreparedMarketDataService
{
    /// <summary>Checks the full selection and its source graph on the same leases used by every admitted provider.</summary>
    private static async Task<PreparedMarketDataHandle> OpenHandleAsync(PreparedMarketDataRequest request,
        IReadOnlyList<Query> queries, PreparedMarketDataSelection selection, PreparedMarketDataBinding binding,
        PreparedMarketDataFileSet files, BacktestReplayMetrics metrics, CancellationToken token)
    {
        var verified = await VerifyPartsAsync(request, queries, selection.Parts, files, metrics, token);
        await VerifyFrozenCalendarsAsync(request, verified.Values.Select(part => part.Calendar).OfType<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>>(),
            files, token);
        return new(request, queries, selection.Parts, binding.Summary, files, verified, metrics);
    }

    /// <summary>Rejects conflicting REST session times using the same verified calendar and frozen SIP bytes already leased for replay.</summary>
    private static async Task VerifyFrozenCalendarsAsync(PreparedMarketDataRequest request,
        IEnumerable<IReadOnlyDictionary<DateOnly, MarketSessionSchedule>> calendars, PreparedMarketDataFileSet files, CancellationToken token)
    {
        foreach (var book in request.Books.Where(book => book.Run.Engine.ExecutionSourceManifestPath is not null))
        {
            var engine = book.Run.Engine;
            var manifestPath = engine.ExecutionSourceManifestPath!;
            await files.AcquireAsync(manifestPath, engine.ExecutionSourceManifestSha256 ?? String.Empty, null,
                "Execution source manifest differs from the frozen profile hash.", token);
            using var manifestStream = files.OpenRead(manifestPath);
            var source = EventPortfolioSourceBinding.ReadVerifiedManifest(manifestStream);
            var frozen = await FrozenExchangeCalendar.ReadAsync(source.CalendarReceiptPath, source.CalendarReceiptSha256, ReadCalendarJsonAsync);
            var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
            var sessions = frozen.Sessions.ToDictionary(session => session.Date);
            foreach (var calendar in calendars)
                foreach (var schedule in calendar.Values.Where(schedule => schedule.TradeDate >= frozen.From && schedule.TradeDate <= frozen.Through))
                {
                    var session = sessions.GetValueOrDefault(schedule.TradeDate);
                    if (schedule.IsTradingDay != (session is not null) || session is not null &&
                        (TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(session.OpenUtc, zone).DateTime) != schedule.RegularOpen ||
                         TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(session.CloseUtc, zone).DateTime) != schedule.RegularClose))
                        throw new InvalidDataException($"Prepared calendar conflicts with frozen SIP exchange session {schedule.TradeDate:yyyy-MM-dd}.");
                }
        }

        // Verify each frozen calendar document's own recorded checksum before parsing the leased contents.
        async ValueTask<JsonDocument> ReadCalendarJsonAsync(string path, string expectedHash)
        {
            const string mismatch = "Frozen exchange calendar content differs from its recorded SHA-256.";
            if (expectedHash is not { Length: 64 }) throw new InvalidDataException(mismatch);
            await files.AcquireAsync(path, expectedHash, null, mismatch, token);
            using var stream = files.OpenRead(path);
            return await JsonDocument.ParseAsync(stream, cancellationToken: token);
        }
    }
}
