using Microsoft.Extensions.Caching.Memory;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;
using TradingFlow.Web.Services.LocalServices;

namespace TradingFlow.Web.Services.Desk;

/// <summary>The view before the open for one list: a line above it and a row for each stock.</summary>
/// <param name="IsEnough">Whether enough was read to keep an order made from these rows.</param>
public sealed record MorningList(MorningStatus Status, IReadOnlyDictionary<string, MorningRow> Stocks, bool IsEnough);

/// <summary>
/// Joins the volume before the open, the newest news and the sector fund of each stock on a list. It is display only: no order and no
/// strategy check reads it.
/// </summary>
public sealed class MorningReader(BeforeOpenClient services, DeskSources sources, SectorFundList funds, AlpacaQuoteService quotes, IMemoryCache cache, TimeProvider clock, ILogger<MorningReader> logger)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    /// <summary>Reads a whole list, because the order needs all its stocks; the result is kept for half a minute.</summary>
    public async Task<MorningList> ReadAsync(IEnumerable<string> symbols, CancellationToken cancellationToken)
    {
        var stocks = symbols.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return (await cache.GetOrCreateAsync($"desk-morning:{DeskStockOrder.MarketDay(clock.GetUtcNow())}:{String.Join(',', stocks)}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = Lifetime;
            return await BuildAsync(stocks, cancellationToken);
        }))!;
    }

    /// <summary>As ReadAsync, but a failure becomes the line above the list, so that the desk goes on without this view's values.</summary>
    public async Task<MorningList> TryReadAsync(IEnumerable<string> symbols, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadAsync(symbols, cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(error, "The view before the open could not be read.");
            return new(new("Before the open", "warn", "News, sector funds and volume could not be read; the desk tries again."), new Dictionary<string, MorningRow>(), false);
        }
    }

    /// <summary>
    /// True when both services answered and at least half of the stocks have minutes of this day and a price. An order made from less would keep a
    /// stock that moves with its news on a late page.
    /// </summary>
    public static bool IsEnough(BeforeOpenFacts facts, IReadOnlyCollection<MorningPrice> prices) =>
        facts is { Candles: { } candles, Headlines: not null } && candles.Stocks.Values.Count(stock => MorningPresenter.IsReadToday(stock, candles.OpensAtUtc)) * 2 >= candles.Stocks.Count
        && prices.Count(price => price.Now is not null) * 2 >= prices.Count;

    // Asks the services, the prices and the sectors, and writes one row for each stock.
    private async Task<MorningList> BuildAsync(IReadOnlyCollection<string> symbols, CancellationToken cancellationToken)
    {
        var rows = await sources.ReadSavedRowsAsync(cancellationToken);
        var fundOf = symbols.ToDictionary(symbol => symbol, symbol => rows.TryGetValue(DeskSources.SameStock(symbol), out var row) ? funds.Find(row.Sector, row.Industry) : null, StringComparer.Ordinal);
        var used = fundOf.Values.OfType<SectorFund>().DistinctBy(fund => fund.Symbol).ToArray();
        var facts = await services.ReadAsync(symbols.Select(DeskSources.SameStock).Distinct(StringComparer.Ordinal).ToArray(), used.Select(fund => fund.Symbol).ToArray(), cancellationToken);
        var prices = await ReadPricesAsync([.. symbols.Union(used.Select(fund => fund.Symbol), StringComparer.Ordinal)], facts.Candles?.Stocks, cancellationToken);
        var shownFunds = used.ToDictionary(fund => fund.Symbol, fund => MorningPresenter.PresentFund(fund, prices[fund.Symbol], Headline(fund.Symbol), facts.Headlines is not null), StringComparer.Ordinal);
        return new(MorningPresenter.DescribeList(facts.Candles, facts.Problems, clock.GetUtcNow()), symbols.ToDictionary(symbol => symbol, symbol => MorningPresenter.Present(
            facts.Candles?.Stocks.GetValueOrDefault(DeskSources.SameStock(symbol)), facts.Candles?.OpensAtUtc ?? default, Headline(symbol), facts.Headlines is not null, prices[symbol],
            fundOf[symbol] is { } fund ? shownFunds[fund.Symbol] : null), StringComparer.Ordinal), IsEnough(facts, [.. symbols.Select(symbol => prices[symbol])]));

        StockHeadline? Headline(string symbol) => facts.Headlines?.GetValueOrDefault(DeskSources.SameStock(symbol));
    }

    // The price now, from the same quotes the rows show, and its move since the last close. In the evening Alpaca still gives the close before today's;
    // then a fund, which has no candles, gets no move, because its stocks count from today's close.
    private async Task<IReadOnlyDictionary<string, MorningPrice>> ReadPricesAsync(string[] symbols, IReadOnlyDictionary<string, StockBeforeOpen?>? stocks, CancellationToken cancellationToken)
    {
        var newestDay = stocks?.Values.Max(stock => stock?.Days.LastOrDefault()?.Day);
        var now = await quotes.GetNewestQuotesAsync(symbols, cancellationToken);
        var closes = await quotes.GetDisplaySnapshotsAsync(symbols, "sip", clock.GetUtcNow(), cancellationToken);
        return symbols.ToDictionary(symbol => symbol, symbol => MorningPresenter.Compare(DeskPrice.Of(now.GetValueOrDefault(symbol), closes.GetValueOrDefault(symbol)?.LastTrade), LastClose(symbol)), StringComparer.Ordinal);

        (decimal, DateTimeOffset)? LastClose(string symbol)
        {
            if (stocks?.GetValueOrDefault(DeskSources.SameStock(symbol))?.Days.LastOrDefault() is { } day) return (day.Close, day.ClosedAtUtc);
            return closes.GetValueOrDefault(symbol)?.PreviousClose is { } close && !(close.SessionDate < newestDay) ? (close.Close, RegularClose(close.SessionDate)) : null;
        }
    }

    // 16:00 New York. On a half day the market closes earlier; a quote of the hours in between then counts as unknown.
    private static DateTimeOffset RegularClose(DateOnly day)
    {
        var close = day.ToDateTime(new(16, 0));
        return new(close, NewYork.GetUtcOffset(close));
    }
}
