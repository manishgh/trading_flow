using Microsoft.Extensions.Caching.Memory;
using TradingFlow.Domain.Market;
using TradingFlow.Web.Services.Signals;
using TradingFlow.Web.Services.Wishlists;

namespace TradingFlow.Web.Services.Desk;

/// <summary>How one open desk list is sorted, searched and paged.</summary>
/// <param name="ViewId">Changes when the list is opened or sorted again; until then no stock moves to another page.</param>
public sealed record DeskListView(Guid ViewId, string Sort, int Page, string Search);

/// <summary>
/// Puts the held stocks first into every list and sorts the whole list, not only the shown page. The order across pages is made once per
/// opened list, so the selected stock never leaves its page by itself; inside the page stocks follow the newest values.
/// </summary>
public sealed class DeskStockOrder(IDeskAccountReader account, AlpacaQuoteService quotes, IDailyObservationService daily,
    NewsFeedService news, MorningReader morning, IMemoryCache cache, TimeProvider clock, ILogger<DeskStockOrder> logger, StockSignals? signals = null)
{
    /// <summary>Volume today against a normal day; the desk's first choice.</summary>
    public const string Busiest = "busy";
    /// <summary>The view before the open: stocks whose price moves with their news, then new signals and stocks near their entry, then by volume before the open.</summary>
    public const string BeforeOpen = "morning";
    private static readonly string[] Sorts = [Busiest, "volume", "change", "news", "symbol", BeforeOpen];
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeSpan ValueLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OrderLifetime = TimeSpan.FromMinutes(30);
    // The share of stocks that must have a value before an order is kept: after a restart daily candles are still loading, and a refused
    // Alpaca request answers without values. Quotes are missing more often, so half is enough to sort by the price move.
    private const decimal CompleteShare = 0.9m, CompleteShareOfMoves = 0.5m;
    private const int NewsRecords = 3000;
    /// <summary>Trades from the first premarket minute, so its last volume says which session is the newest.</summary>
    public const string SessionStock = "SPY";

    private sealed record SortValues(IReadOnlyDictionary<string, decimal> BySymbol, bool WereRead);

    private sealed record KeptOrder(IReadOnlyDictionary<string, int> Places, DateTimeOffset SortedAtUtc);

    /// <summary>The asked way of sorting, or the first choice when the desk does not know it.</summary>
    public static string KnownSort(string? sort) => Sorts.Contains(sort) ? sort! : Busiest;

    /// <summary>
    /// Today's volume divided by the median of the 20 trading days before the last completed one, or null when either is unknown.
    /// It compares with a full day, so it stays small early in the session, for every stock alike.
    /// </summary>
    public static decimal? VolumeAgainstNormal(AlpacaSessionVolume? today, IndicatorSnapshot? completedDay) =>
        today is not null && completedDay?.CumulativeSameTimeMedianVolume is > 0m and var normal ? today.Volume / normal : null;

    /// <summary>Whether a stock's last volume is from the newest session any of these stocks, or SPY, has traded in.</summary>
    public static bool IsNewestSession(AlpacaSessionVolume volume, IReadOnlyDictionary<string, AlpacaDisplaySnapshot> snapshots) =>
        volume.SessionDate >= snapshots.Values.Max(snapshot => snapshot.SessionVolume?.SessionDate);

    /// <summary>The market's day at a moment. It begins with the first trades at 04:00 New York, so neither values nor an order last from the evening into the morning.</summary>
    public static DateOnly MarketDay(DateTimeOffset now) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, NewYork).DateTime.AddHours(-4));

    /// <summary>Returns the page of the sorted list. When the positions cannot be read no held stock is added; the desk already shows that reason.</summary>
    public async Task<DeskSelection> ArrangeAsync(DeskSelection list, DeskListView view, bool addHeld, CancellationToken ct)
    {
        var holdings = await account.ReadAsync(ct);
        var held = holdings.Holdings.Where(holding => holdings.Available && holding.Quantity != 0).Select(holding => DeskSources.SameStock(holding.Symbol)).ToHashSet(StringComparer.Ordinal);
        var added = addHeld ? held.Except(list.AllSymbols.Select(DeskSources.SameStock)).Order(StringComparer.Ordinal).Select(symbol => DeskSources.Member(symbol, list.Followed)).ToArray() : [];
        var members = added.Concat(list.AllMembers).Select(member => held.Contains(DeskSources.SameStock(member.Symbol)) ? member with { Tags = ["held", .. member.Tags] } : member).ToArray();
        var values = await ReadValuesAsync(view.Sort, members.Select(member => member.Symbol).ToArray(), ct);
        var isComplete = values.WereRead && (view.Sort is "symbol" or "news" or BeforeOpen || values.BySymbol.Count >= members.Length * (view.Sort == "change" ? CompleteShareOfMoves : CompleteShare));
        // A new day or a newly saved Finviz list is sorted anew.
        var order = KeepOrder($"desk-order:{view.ViewId:N}:{list.Source.Key}:{view.Sort}:{MarketDay(clock.GetUtcNow())}:{list.ScreenedAtUtc?.UtcTicks}", isComplete, () => Sort(members, held, values.BySymbol, view.Sort));

        // Held stocks lead at any time, also one bought a moment ago. Another stock that joined after the order was made goes to the end.
        var ordered = members.OrderByDescending(member => held.Contains(DeskSources.SameStock(member.Symbol))).ThenBy(member => order.Places.GetValueOrDefault(member.Symbol, Int32.MaxValue)).ToArray();
        var page = DeskSources.Window(list.Source, ordered, list.TotalCount + added.Length, list.ScreenedAtUtc, list.Error, view.Page, view.Search);
        return page with { Members = Sort(page.Members, held, values.BySymbol, view.Sort), ListNotice = list.ListNotice, SortedAtUtc = order.SortedAtUtc };
    }

    // The order made when this list was opened, or a new one. An order made while many values were missing is made again after half a minute.
    private KeptOrder KeepOrder(string key, bool isComplete, Func<DeskMembership[]> sort) => cache.GetOrCreate(key, entry =>
    {
        if (isComplete) entry.SlidingExpiration = OrderLifetime;
        else entry.AbsoluteExpirationRelativeToNow = ValueLifetime;
        return new KeptOrder(sort().Select((member, place) => (member.Symbol, place)).ToDictionary(item => item.Symbol, item => item.place, StringComparer.OrdinalIgnoreCase), clock.GetUtcNow());
    })!;

    // Held stocks first, then the highest values. Stocks without a value come last and keep the list's own order.
    private static DeskMembership[] Sort(IEnumerable<DeskMembership> members, HashSet<string> held, IReadOnlyDictionary<string, decimal> values, string sort)
    {
        var heldFirst = members.OrderByDescending(member => held.Contains(DeskSources.SameStock(member.Symbol)));
        return (sort == "symbol" ? heldFirst.ThenBy(member => member.Symbol, StringComparer.Ordinal)
            : heldFirst.ThenByDescending(member => values.TryGetValue(member.Symbol, out var value) ? value : Decimal.MinValue)).ToArray();
    }

    // The values to sort by. They are kept for half a minute; a failed read is logged and leaves the list in its own order.
    private async Task<SortValues> ReadValuesAsync(string sort, string[] symbols, CancellationToken ct)
    {
        if (sort == "symbol" || symbols.Length == 0) return new SortValues(new Dictionary<string, decimal>(), true);
        return (await cache.GetOrCreateAsync($"desk-sort:{sort}:{MarketDay(clock.GetUtcNow())}:{String.Join(',', symbols)}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = ValueLifetime;
            try
            {
                if (sort == BeforeOpen)
                {
                    var list = await morning.ReadAsync(symbols, ct);
                    var prices = signals is null ? null : await ReadPricesAsync(symbols, await quotes.GetDisplaySnapshotsAsync(symbols, "sip", clock.GetUtcNow(), ct), ct);
                    return Known(list.Stocks.Select(stock => (stock.Key, signals is null ? stock.Value.Place
                        : SignalPresenter.Place(stock.Value.Place, signals.Find(stock.Key), prices!.GetValueOrDefault(stock.Key).Price))), list.IsEnough);
                }

                var values = sort switch
                {
                    "news" => await ReadNewsTimesAsync(symbols, ct),
                    "change" => await ReadMovesAsync(symbols, ct),
                    _ => await ReadVolumesAsync(symbols, againstNormal: sort != "volume", ct)
                };
                return Known(values, true);
            }
            // A timeout of the provider also arrives as a cancellation; only the closed page may end the stream.
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(error, "The desk list could not be sorted by {Sort}.", sort);
                return new SortValues(new Dictionary<string, decimal>(), false);
            }
        }))!;

        // Leaves out the stocks without a value.
        static SortValues Known(IEnumerable<(string Symbol, decimal? Value)> values, bool wereRead) =>
            new(values.Where(value => value.Value is not null).ToDictionary(value => value.Symbol, value => value.Value!.Value, StringComparer.OrdinalIgnoreCase), wereRead);
    }

    // Shares traded in the newest session. A stock whose last volume is from an earlier day has not traded yet and counts as zero.
    private async Task<IEnumerable<(string Symbol, decimal? Value)>> ReadVolumesAsync(string[] symbols, bool againstNormal, CancellationToken ct)
    {
        var snapshots = await quotes.GetDisplaySnapshotsAsync([.. symbols, SessionStock], "sip", clock.GetUtcNow(), ct);
        var values = new List<(string, decimal?)>();
        foreach (var symbol in symbols)
        {
            var today = snapshots.GetValueOrDefault(symbol)?.SessionVolume;
            if (today is not null && !IsNewestSession(today, snapshots)) today = today with { Volume = 0m };
            values.Add((symbol, againstNormal ? VolumeAgainstNormal(today, (await daily.GetAsync(symbol, ct)).Snapshot) : today?.Volume));
        }

        return values;
    }

    // The size of the move since the previous close, up or down alike, from the same prices the rows show.
    private async Task<IEnumerable<(string Symbol, decimal? Value)>> ReadMovesAsync(string[] symbols, CancellationToken ct)
    {
        var snapshots = await quotes.GetDisplaySnapshotsAsync(symbols, "sip", clock.GetUtcNow(), ct);
        var prices = await ReadPricesAsync(symbols, snapshots, ct);
        return symbols.Select(symbol => (symbol, snapshots.GetValueOrDefault(symbol)?.PreviousClose is { Close: > 0m } close && prices.GetValueOrDefault(symbol).Price is { } price
            ? Math.Abs(price / close.Close - 1m) : (decimal?)null));
    }

    // The prices as the rows show them.
    private async Task<IReadOnlyDictionary<string, DeskPrice>> ReadPricesAsync(string[] symbols, IReadOnlyDictionary<string, AlpacaDisplaySnapshot> snapshots, CancellationToken ct)
    {
        var newest = await quotes.GetNewestQuotesAsync(symbols, ct);
        return symbols.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(symbol => symbol,
            symbol => DeskPrice.Of(newest.GetValueOrDefault(symbol), snapshots.GetValueOrDefault(symbol)?.LastTrade), StringComparer.OrdinalIgnoreCase);
    }

    // When each stock's newest stored news appeared.
    private async Task<IEnumerable<(string Symbol, decimal? Value)>> ReadNewsTimesAsync(string[] symbols, CancellationToken ct)
    {
        var stories = await news.GetStoriesAsync(new NewsStoryQuery(symbols, clock.GetUtcNow() - NewsFeedService.DisplayWindow, NewsRecords), ct);
        var newest = stories.Where(story => story.Lead.Timestamp <= clock.GetUtcNow()).SelectMany(story => story.Tickers.Select(symbol => (Symbol: symbol, story.Lead.Timestamp)))
            .GroupBy(item => item.Symbol, StringComparer.OrdinalIgnoreCase).ToDictionary(same => same.Key, same => same.Max(item => item.Timestamp), StringComparer.OrdinalIgnoreCase);
        return symbols.Select(symbol => (symbol, newest.TryGetValue(symbol, out var time) ? time.UtcTicks : (decimal?)null));
    }
}
