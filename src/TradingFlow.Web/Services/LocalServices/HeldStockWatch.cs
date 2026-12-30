using Microsoft.Extensions.Caching.Memory;
using TradingFlow.Domain.News;
using TradingFlow.Domain.Signals;
using TradingFlow.Engine.Indicators;
using TradingFlow.Web.Services.Desk;

namespace TradingFlow.Web.Services.LocalServices;

/// <summary>One alert about a stock in the account. The id stays the same as long as it is about the same thing, so a page can remember what was seen.</summary>
/// <param name="IsPrice">True for a price sign, which can turn serious days after it was seen.</param>
public sealed record HeldStockAlert(string Id, string Ticker, bool IsSerious, string Title, string Headline, string Detail, DateTimeOffset KnownAtUtc, bool IsPrice = false);

/// <summary>All alerts, serious ones first. Problem says why the check is incomplete; without it, no alerts means that nothing was found.</summary>
/// <param name="IsWatched">False when the account, the news or all prices could not be read, so that nothing would be noticed.</param>
/// <param name="HasStocks">False when the account holds nothing.</param>
public sealed record HeldStockAlerts(IReadOnlyList<HeldStockAlert> Alerts, string? Problem, bool IsWatched = true, bool HasStocks = true);

/// <summary>Answers which held stocks have news or prices against them.</summary>
public interface IHeldStockWatch
{
    /// <summary>The alerts of every held stock. All pages and the background check share one answer for 45 seconds.</summary>
    Task<HeldStockAlerts> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Watches every stock in the paper account for news and price moves against the position: bad news and a turn down for a bought stock, good news and
/// a turn up for one sold short. A price sign is remembered from the first time it is seen until the price has recovered or the position is closed, so it speaks once.
/// It only informs: no order code knows it.
/// </summary>
public sealed class HeldStockWatch(
    IDeskAccountReader account, IPositionStartReader starts, BadNewsReader news, IStockFunds funds, IHeldTurnStore store, BeforeOpenSwitch isOn, IMemoryCache cache, TimeProvider clock,
    ILogger<HeldStockWatch> logger) : IHeldStockWatch, IDisposable
{
    private const string NoOrder = "This alert sends no order.";
    // The most stocks the news service answers at once.
    private const int MostAtATime = 200;
    // About as many days as the candle service gives, so that the best price since the purchase is known, and enough quarters for a whole day with the trading before and after it.
    private const int Days = 380;
    private const int Quarters = 64;
    // The candle service keeps no 15-minute candles for longer than some weeks.
    private const int MostDaysBack = 60;
    // Read again now and then, because a split changes them.
    private static readonly TimeSpan FirstDayLifetime = TimeSpan.FromHours(6);
    // How old news may be to make a break of the price serious.
    private const int NewsDays = 3;
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeSpan PriceLifetime = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan DayLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SentenceLifetime = TimeSpan.FromHours(12);
    private static readonly TimeSpan SentencesWithin = TimeSpan.FromSeconds(3);
    // Articles whose text is read for an alert; each takes some seconds the first time.
    private const int MostSentences = 10;
    private readonly SemaphoreSlim gate = new(1, 1);
    private (DateTimeOffset At, HeldStockAlerts Answer)? last;

    private sealed record Holding(string Symbol, bool IsLong, PositionStart? Start, bool IsStartMissing);

    /// <inheritdoc />
    public async Task<HeldStockAlerts> ReadAsync(CancellationToken cancellationToken)
    {
        if (isOn is { News: false, Candles: false }) return new([], null);
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (last is { } recent && clock.GetUtcNow() - recent.At < PriceLifetime) return recent.Answer;
            var answer = await CheckAsync(cancellationToken);
            last = (clock.GetUtcNow(), answer);
            return answer;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Releases the lock.</summary>
    public void Dispose() => gate.Dispose();

    // A part that could not be read is named, because silence would look like good news.
    private async Task<HeldStockAlerts> CheckAsync(CancellationToken cancellationToken)
    {
        var answer = await account.ReadAsync(cancellationToken);
        if (!answer.Available) return new([], $"Your stocks are not watched at the moment. {answer.Detail}", false);
        var held = await ReadHoldingsAsync(answer.Holdings, cancellationToken);
        var problems = new List<string>();
        var stories = isOn.News ? await ReadNewsAsync(held, problems, cancellationToken) : [];
        var isWatched = problems.Count == 0;
        var turns = Array.Empty<HeldTurn>();
        if (isOn.Candles)
        {
            var prices = await ReadPricesAsync(held, problems, cancellationToken);
            isWatched &= held.Length == 0 || prices.Count > 0;
            turns = await UpdateTurnsAsync(held, prices, cancellationToken);
        }

        return new(Join(stories, turns), problems.Count == 0 ? null : String.Join(" ", problems.Distinct()), isWatched, held.Length > 0);
    }

    // The open positions in the spelling of the services, each with its start as far as it is known.
    private async Task<Holding[]> ReadHoldingsAsync(IReadOnlyList<DeskHolding> holdings, CancellationToken cancellationToken)
    {
        var open = holdings.Where(holding => holding.Quantity != 0m).ToArray();
        var opened = isOn.Candles ? await starts.ReadAsync(open, cancellationToken) : new Dictionary<string, DateTimeOffset>();
        return open.Select(holding => opened.TryGetValue(holding.Symbol, out var since) && holding.AverageEntry is { } price
            ? new Holding(DeskSources.SameStock(holding.Symbol), holding.Quantity > 0m, new(since, price), false)
            : new Holding(DeskSources.SameStock(holding.Symbol), holding.Quantity > 0m, null, true)).DistinctBy(holding => holding.Symbol).ToArray();
    }

    // Gains given back are serious, and so is another sign with checked bad news of the last three trading days. Stocks with something serious come first.
    private static HeldStockAlert[] Join(IReadOnlyList<(HeldStockAlert Alert, bool IsChecked)> stories, HeldTurn[] turns)
    {
        var alerts = turns.Select(turn => ToAlert(turn, turn.Rule == PriceTurns.GiveBack || stories.Any(story => story.IsChecked && story.Alert.Ticker == turn.Symbol && IsNear(story.Alert.KnownAtUtc, turn.SeenAtUtc))));
        return stories.Select(story => story.Alert).Concat(alerts).GroupBy(alert => alert.Ticker)
            .OrderByDescending(stock => stock.Any(alert => alert.IsSerious)).ThenByDescending(stock => stock.Max(alert => alert.KnownAtUtc))
            .SelectMany(stock => stock.OrderByDescending(alert => alert.IsSerious).ThenByDescending(alert => alert.KnownAtUtc)).ToArray();
    }

    // Whether the news came at most three trading days before the price sign, or after it. Weekdays stand for trading days.
    private static bool IsNear(DateTimeOffset newsAt, DateTimeOffset turnAt)
    {
        var day = DayOf(turnAt);
        for (var left = NewsDays; left > 0;)
        {
            day = day.AddDays(-1);
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) left--;
        }

        return DayOf(newsAt) >= day;
    }

    // The checked bad-news flags of the bought stocks. For those sold short, good news of the kinds whose rules are checked, and for all other news headlines with a clearly good tone.
    private async Task<IReadOnlyList<(HeldStockAlert Alert, bool IsChecked)>> ReadNewsAsync(IReadOnlyCollection<Holding> held, List<string> problems, CancellationToken cancellationToken)
    {
        var alerts = new List<(HeldStockAlert, bool)>();
        foreach (var part in held.Where(stock => stock.IsLong).Select(stock => stock.Symbol).Chunk(MostAtATime))
        {
            var answer = await news.ReadStoriesAsync(part, cancellationToken);
            if (answer.Problem is { } problem) problems.Add(problem);
            var sentences = await ReadSentencesAsync(answer.Stories, cancellationToken);
            alerts.AddRange(answer.Stories.Select(story => (BadNewsPresenter.Alert(story, clock.GetUtcNow(), sentences.GetValueOrDefault(story.Article ?? 0)), true)));
        }

        foreach (var part in held.Where(stock => !stock.IsLong).Select(stock => stock.Symbol).Chunk(MostAtATime))
        {
            var good = await news.ReadGoodNewsAsync(part, cancellationToken);
            if (good.Problem is { } unread) problems.Add(unread);
            alerts.AddRange(good.Stories.Select(story => (BadNewsPresenter.Alert(story, clock.GetUtcNow()), true)));
            var answer = await news.ReadHeadlinesAsync(part, cancellationToken);
            if (answer.Problem is { } problem) problems.Add(problem);
            alerts.AddRange(answer.Headlines.Where(headline => headline.Score > StockHeadlineAnswer.ClearTone && !good.Stories.Any(story => story.Headline == headline.Headline)).Select(headline => (ToAlert(headline), false)));
        }

        return alerts;
    }

    // The worst sentence of the newest serious articles. It only explains an alert, so one that takes long is left out this time and asked for again at the next check.
    private async Task<IReadOnlyDictionary<long, string>> ReadSentencesAsync(IReadOnlyList<BadNewsStory> stories, CancellationToken cancellationToken)
    {
        var found = new Dictionary<long, string>();
        // One limit for all, because every page waits for this check.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(SentencesWithin);
        foreach (var article in stories.Where(story => story.IsSerious).OrderByDescending(story => story.PublishedAtUtc).Select(story => story.Article).OfType<long>().Distinct().Take(MostSentences))
        {
            if (!cache.TryGetValue(("held-stock-sentence", article), out string? sentence))
            {
                try
                {
                    sentence = await news.ReadWorstSentenceAsync(article, limit.Token);
                    cache.Set(("held-stock-sentence", article), sentence, SentenceLifetime);
                }
                catch (HttpRequestException error)
                {
                    logger.LogDebug(error, "The text of article {Article} could not be read; the next attempt follows in ten minutes.", article);
                    cache.Set(("held-stock-sentence", article), (string?)null, DayLifetime);
                }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogDebug(error, "The worst sentence of article {Article} is not known yet.", article);
                    break;
                }
            }

            if (sentence is not null) found[article] = sentence;
        }

        return found;
    }

    // The candles of every held stock and its fund, asked for at once, so that one that takes long does not add up with the others.
    private async Task<IReadOnlyDictionary<string, (PriceHistory Stock, PriceHistory? Fund)>> ReadPricesAsync(IReadOnlyCollection<Holding> held, List<string> problems, CancellationToken cancellationToken)
    {
        if (held.Count == 0) return new Dictionary<string, (PriceHistory, PriceHistory?)>();
        var fundOf = await cache.GetOrCreateAsync("held-stock-funds", entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = DayLifetime;
            return funds.ReadAsync(cancellationToken);
        });
        var names = held.ToDictionary(stock => stock.Symbol, stock => fundOf!(stock.Symbol), StringComparer.Ordinal);
        var read = (await Task.WhenAll(names.Keys.Concat(names.Values).Distinct(StringComparer.Ordinal).Select(async symbol => (Symbol: symbol, History: await ReadHistoryAsync(symbol, cancellationToken)))))
            .ToDictionary(item => item.Symbol, item => item.History, StringComparer.Ordinal);
        Name(names.Keys.Where(symbol => read[symbol] is null), "Prices are not checked for a turn at the moment");
        Name(names.Where(name => read[name.Key] is not null && read[name.Value] is null).Select(name => name.Key), "Breaks during the day are not checked, because the sector fund has no current price");
        Name(held.Where(stock => stock.IsStartMissing && read[stock.Symbol] is not null).Select(stock => stock.Symbol), "Gains given back are not checked, because Alpaca does not say when the stock was bought");
        var firstDays = (await Task.WhenAll(held.Where(stock => read[stock.Symbol] is not null).Select(async stock => (stock.Symbol, Candles: await ReadFirstDayAsync(stock, cancellationToken)))))
            .ToDictionary(item => item.Symbol, item => item.Candles, StringComparer.Ordinal);
        return names.Where(name => read[name.Key] is not null)
            .ToDictionary(name => name.Key, name => (read[name.Key]! with { Quarters = [.. firstDays[name.Key], .. read[name.Key]!.Quarters] }, read[name.Value]), StringComparer.Ordinal);

        void Name(IEnumerable<string> symbols, string reason)
        {
            if (symbols.Order(StringComparer.Ordinal).ToArray() is { Length: > 0 } named) problems.Add($"{reason}: {String.Join(", ", named)}.");
        }
    }

    // The candles of one stock or fund, or null while they cannot be read or are behind.
    private async Task<PriceHistory?> ReadHistoryAsync(string symbol, CancellationToken cancellationToken)
    {
        try
        {
            var days = (await cache.GetOrCreateAsync(("held-stock-days", symbol), async saved =>
            {
                var read = await news.ReadCandlesAsync(symbol, "1d", Days, cancellationToken);
                saved.AbsoluteExpirationRelativeToNow = read.Count > 0 ? DayLifetime : PriceLifetime;
                return read;
            }))!;
            var quarters = await news.ReadCandlesAsync(symbol, "15m", Quarters, cancellationToken);
            return days.Count == 0 || quarters.Count == 0 ? null : new(days, quarters);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(error, "The candles of {Symbol} could not be read.", symbol);
            return null;
        }
    }

    // The 15-minute candles of the day on which a position was opened, when that is an earlier day: the best price of that day must not be forgotten overnight. Empty while they cannot be read.
    private async Task<IReadOnlyList<PriceCandle>> ReadFirstDayAsync(Holding stock, CancellationToken cancellationToken)
    {
        if (stock.Start is not { } start || DayOf(clock.GetUtcNow()).DayNumber - DayOf(start.OpenedAtUtc).DayNumber is not (> 0 and var age)) return [];
        if (cache.TryGetValue(("held-stock-first-day", stock.Symbol, start.OpenedAtUtc), out IReadOnlyList<PriceCandle>? known)) return known!;
        try
        {
            var candles = (await news.ReadCandlesAsync(stock.Symbol, "15m", Math.Min(age + 1, MostDaysBack) * Quarters, cancellationToken)).Where(candle => DayOf(candle.Start) == DayOf(start.OpenedAtUtc)).ToArray();
            return cache.Set(("held-stock-first-day", stock.Symbol, start.OpenedAtUtc), candles, FirstDayLifetime);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(error, "The candles of the day {Symbol} was bought could not be read.", stock.Symbol);
            return [];
        }
    }

    // Ends the signs whose price recovered or whose position is gone, adds new ones, and returns all that are open. A rule with an open sign stays silent.
    private async Task<HeldTurn[]> UpdateTurnsAsync(Holding[] held, IReadOnlyDictionary<string, (PriceHistory Stock, PriceHistory? Fund)> prices, CancellationToken cancellationToken)
    {
        var bySymbol = held.ToDictionary(stock => stock.Symbol, StringComparer.Ordinal);
        var known = await store.ReadOpenTurnsAsync(cancellationToken);
        var ended = known.Where(turn => !bySymbol.TryGetValue(turn.Symbol, out var stock) || stock.IsLong != turn.IsLong).Select(turn => turn.Id).ToHashSet(StringComparer.Ordinal);
        var fresh = new List<HeldTurn>();
        foreach (var stock in held.Where(stock => prices.ContainsKey(stock.Symbol)))
        {
            var own = known.Where(turn => turn.Symbol == stock.Symbol && !ended.Contains(turn.Id)).Select(turn => new PriceTurn(turn.Rule, turn.Anchor, turn.Level, turn.SeenAtUtc, turn.Text)).ToArray();
            var changes = PriceTurns.Update(own, stock.IsLong, stock.Start, prices[stock.Symbol].Stock, prices[stock.Symbol].Fund);
            ended.UnionWith(changes.Ended.Select(turn => IdOf(stock, turn)));
            fresh.AddRange(changes.Fresh.Select(turn => new HeldTurn(IdOf(stock, turn), stock.Symbol, stock.IsLong, turn.Rule, turn.Anchor, turn.Level, turn.SeenAtUtc, turn.Text)));
        }

        await store.SaveTurnsAsync(fresh, ended, clock.GetUtcNow(), cancellationToken);
        // Read again, because a sign that has ended does not come back under the same id.
        return [.. await store.ReadOpenTurnsAsync(cancellationToken)];
    }

    // The same as long as the sign is about the same thing.
    private static string IdOf(Holding stock, PriceTurn turn) => $"{stock.Symbol}|{(stock.IsLong ? "long" : "short")}|{turn.Rule}|{turn.Anchor}";

    private static HeldStockAlert ToAlert(StockHeadline headline) => new($"{headline.Symbol}|good-news|{headline.PublishedAtUtc.UtcDateTime:yyyyMMddHHmmss}", headline.Symbol, false,
        "Good news, you are short", headline.Headline, $"{headline.Source ?? "unknown source"} · received {UiDisplayFormatter.FormatAuditInstant(headline.ReceivedAtUtc)}. Judged by its wording only. {NoOrder}", headline.ReceivedAtUtc);

    private static HeldStockAlert ToAlert(HeldTurn turn, bool isSerious) => new(turn.Id, turn.Symbol, isSerious, TitleOf(turn), turn.Text, $"Seen {UiDisplayFormatter.FormatAuditInstant(turn.SeenAtUtc)}. {NoOrder}", turn.SeenAtUtc, true);

    // What the price did, in a few words.
    private static string TitleOf(HeldTurn turn) => (turn.Rule, turn.IsLong) switch
    {
        (PriceTurns.GiveBack, true) => "Gains given back",
        (PriceTurns.GiveBack, false) => "Gains given back, you are short",
        (_, true) => "Price turned down",
        _ => "Price turned up, you are short"
    };

    private static DateOnly DayOf(DateTimeOffset moment) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(moment, NewYork).DateTime);
}
