using System.Globalization;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;

namespace TradingFlow.Web.Services.Desk;

/// <summary>A stock's newest clear headline as the row shows it. Tone is "good" or "bad".</summary>
public sealed record MorningNews(string Headline, string Tone, string When, string Detail);

/// <summary>The fund of the stock's sector: its move since the close, and in the detail its newest headline.</summary>
public sealed record MorningFund(string Label, string Tone, string Detail);

/// <summary>What the view before the open shows for one stock.</summary>
/// <param name="NoNews">What stands in the place of a missing headline: that there is none, or that nobody knows.</param>
/// <param name="Place">Orders the list, highest first; null when nothing is known about the stock yet.</param>
public sealed record MorningRow(string Volume, string VolumeDetail, string NoNews, MorningNews? News, MorningFund? Fund, [property: System.Text.Json.Serialization.JsonIgnore] decimal? Place);

/// <summary>The line above the list. Tone is "warn" when something is missing.</summary>
public sealed record MorningStatus(string Label, string Tone, string Detail);

/// <summary>A stock's price now against its last close, as a fraction; null when one of the two is unknown.</summary>
public sealed record MorningPrice(decimal? Now, decimal? Move, DateTimeOffset? LastTradeAt = null);

/// <summary>
/// Turns volume, news and prices before the open into the words of the desk. It describes what happened and never says what to do; no order
/// code uses it.
/// </summary>
public static class MorningPresenter
{
    /// <summary>For how many finished trading days news can still count. This limit and the two below are first proposals that no test has confirmed yet.</summary>
    public const int LongestEffect = 3;

    // At least this share of the first day's move must still be there.
    private const decimal RemainingShare = 0.5m;
    /// <summary>News with a move in its direction goes before every other stock, however much those trade.</summary>
    public const decimal NewsPlace = 1_000m;
    // A first proposal, not tested: 1% of a normal whole day before the open.
    private const decimal ShareOfDayThatCounts = 0.01m;
    // From 04:00 until 09:30 New York.
    private static readonly TimeSpan EarlySession = TimeSpan.FromHours(5.5);
    private static readonly CultureInfo Text = CultureInfo.InvariantCulture;
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    /// <summary>
    /// The price now against a close. A price from before that close says nothing about the time since then and counts as unknown;
    /// a last trade from before it is known, but there is no move yet.
    /// </summary>
    public static MorningPrice Compare(DeskPrice price, (decimal Price, DateTimeOffset At)? close)
    {
        if (price is not { Price: > 0m and var now, At: { } time } || close is not { Price: > 0m } last) return new(null, null);
        var tradedAt = price.IsLastTrade ? time : (DateTimeOffset?)null;
        return time > last.At ? new(now, now / last.Price - 1m, tradedAt) : new(price.IsLastTrade ? now : null, null, tradedAt);
    }

    /// <summary>Whether at least one minute of the day that opens then was read. Without one the volume is unknown, not zero.</summary>
    public static bool IsReadToday(StockBeforeOpen? early, DateTimeOffset opensAt) => early is not null && early.ReadUntilUtc > opensAt - EarlySession;

    /// <summary>Builds one row. A missing part says so and is never shown as zero.</summary>
    public static MorningRow Present(StockBeforeOpen? early, DateTimeOffset opensAt, StockHeadline? headline, bool isNewsKnown, MorningPrice price, MorningFund? fund)
    {
        var (news, isWorking) = headline is null ? (null, false) : DescribeNews(headline, early, price);
        var isReadToday = IsReadToday(early, opensAt);
        var ratio = isReadToday && early!.NormalVolume is > 0m and var normal ? early.Volume / normal : (decimal?)null;
        // Shares where none are usual have no ratio, but nothing is less normal. A few shares of a rarely traded stock are no sign of anything.
        var isUnusual = isReadToday && early is { NormalVolume: 0m, NormalDayVolume: > 0m and var day } && early.Volume >= day * ShareOfDayThatCounts;
        var volumePlace = isUnusual ? NewsPlace - 1m : Math.Min(ratio ?? 0m, NewsPlace - 1m);
        var isMovingWithNews = isWorking && price.Move is { } move && Math.Sign(move) == Math.Sign(headline!.Score);
        return new(ratio is null ? "—" : ratio.Value.ToString("0.0", Text) + "×", DescribeVolume(early, opensAt, isReadToday), isNewsKnown ? "No clear news" : "News unknown", news, fund,
            early is null && news is null ? null : (isMovingWithNews ? NewsPlace : 0m) + volumePlace);
    }

    /// <summary>The fund's label, for example "SMH −1.2%", with its newest headline as the detail.</summary>
    public static MorningFund PresentFund(SectorFund fund, MorningPrice price, StockHeadline? headline, bool isNewsKnown) => new(
        $"{fund.Symbol} {(price.Move is { } move ? Percent(move) : "—")}", price.Move switch { > 0m => "good", < 0m => "bad", _ => "muted" },
        $"{fund.Symbol} is the {fund.Name}. " + (headline is null ? isNewsKnown ? "No clear news about it in the last days." : "Whether there is news about it is not known." : $"Its newest clear news, {Moment(headline.PublishedAtUtc)}: {headline.Headline}")
        + (price.LastTradeAt is { } traded ? $" Its price is the last trade, {Moment(traded)}, because bid and ask are far apart." : "") + " It is shown for comparison and says nothing certain about this stock.");

    /// <summary>The line above the list: which open is meant, how long it takes until then, and what is missing.</summary>
    public static MorningStatus DescribeList(BeforeOpenAnswer? candles, IReadOnlyList<string> problems, DateTimeOffset now)
    {
        if (candles is null && problems.Count == 0) return new("Before the open", "muted", "This list has no stocks.");
        if (candles is null) return new("Before the open", "warn", String.Join(" ", problems));
        var loading = candles.Stocks.Count(stock => stock.Value is null);
        var late = candles.Stocks.Count(stock => stock.Value is { IsLate: true });
        var wait = (int)Math.Ceiling((candles.OpensAtUtc - now).TotalMinutes);
        var opening = $"New York opens at {Clock(candles.OpensAtUtc, NewYork)}, {Clock(candles.OpensAtUtc, Berlin)} in Berlin";
        var parts = new List<string>
        {
            wait > 0 ? $"{opening}, in {(wait >= 60 ? $"{wait / 60} h " : "")}{wait % 60} min."
                : $"The market opened at {Clock(candles.OpensAtUtc, Berlin)} in Berlin. Volume is what was traded before; the next values come with the first trades from 04:00 New York on the next trading day."
        };
        if (loading > 0) parts.Add($"No candles yet for {Stocks(loading)}: still being loaded, or on no list that is collected.");
        if (late > 0) parts.Add($"The volume of {Stocks(late)} is not up to date.");
        parts.AddRange(problems);
        return new($"Before the open of {candles.Day.ToString("d MMM", Text)}", loading + late + problems.Count > 0 ? "warn" : "muted", String.Join(" ", parts));
    }

    // Says what the ratio compares, with both numbers.
    private static string DescribeVolume(StockBeforeOpen? early, DateTimeOffset opensAt, bool isReadToday)
    {
        if (early is null) return "The volume before the open is not known: the stock is still being loaded, is on no list that is collected, or the candle service does not answer.";
        if (!isReadToday) return "No minutes of this day have been read yet.";
        var until = early.ReadUntilUtc < opensAt ? early.ReadUntilUtc : opensAt;
        var traded = $"{early.Volume.ToString("N0", Text)} shares from 04:00 until {Clock(until, NewYork)} New York" + (early.IsLate ? ", not up to date" : "");
        return early.NormalVolume switch
        {
            null => $"{traded}. There is no earlier day to compare with.",
            0m => $"{traded}. On the last {Days(early.Sessions)} nothing was traded by this time, so there is no normal volume.",
            { } normal => $"{traded}. Normal by this time is {normal.ToString("N0", Text)}, the average of the last {Days(early.Sessions)}."
        };
    }

    // The headline with its age, or null when it is older than news can count, and whether it can still move the price.
    private static (MorningNews? News, bool IsWorking) DescribeNews(StockHeadline headline, StockBeforeOpen? early, MorningPrice price)
    {
        var (age, isWorking) = DescribeAge(headline, early, price);
        return age is null ? (null, false) : (new(headline.Headline, headline.Score > 0m ? "good" : "bad", age,
            $"{(headline.Score > 0m ? "Good" : "Bad")} news by its wording (score {headline.Score.ToString("+0.00;−0.00", Text)}), {Moment(headline.PublishedAtUtc)}, {headline.Source}. The program judges the headline only and can be wrong."), isWorking);
    }

    // How old the news is in finished trading days, null when that is too old, and whether it is new or the price still shows it.
    private static (string? Age, bool IsWorking) DescribeAge(StockHeadline headline, StockBeforeOpen? early, MorningPrice price)
    {
        // The first day that closed after the news is the first whose price could show it.
        if (early is not { Days: { Count: > 0 } days }) return (Moment(headline.PublishedAtUtc), false);
        var first = days.Count(day => day.ClosedAtUtc <= headline.PublishedAtUtc);
        var age = days.Count - first;
        if (age == 0) return ("since the last close", true);
        if (age > LongestEffect) return (null, false);
        var old = age == 1 ? "1 day old" : $"{age} days old";
        if (first == 0) return (old, false);
        var firstMove = days[first].Close - days[first - 1].Close;
        if (Math.Sign(firstMove) == -Math.Sign(headline.Score)) return (old + ", price moved the other way", false);
        var stillMoving = IsStillMoving(days[first - 1].Close, days[first].Close, days[^1].Volume, early.NormalDayVolume, price.Now);
        return (old + stillMoving switch { true => ", still moving", false => ", no longer moving", null => "" }, stillMoving == true);
    }

    // Whether the price keeps at least half of its first move and yesterday's volume was above normal; null when a value is missing.
    private static bool? IsStillMoving(decimal before, decimal firstClose, long lastVolume, decimal? normalDayVolume, decimal? now) =>
        before <= 0m || normalDayVolume is null || now is null ? null
            : firstClose != before && (now.Value - before) / (firstClose - before) >= RemainingShare && lastVolume > normalDayVolume;

    private static string Stocks(int count) => count == 1 ? "1 stock" : $"{count} stocks";

    private static string Days(int count) => count == 1 ? "trading day" : $"{count} trading days";

    private static string Percent(decimal share) => (share * 100m).ToString("+0.0;−0.0;0.0", Text) + "%";

    private static string Moment(DateTimeOffset time) => $"{TimeZoneInfo.ConvertTime(time, NewYork).ToString("d MMM HH:mm", Text)} New York, {Clock(time, Berlin)} Berlin";

    private static string Clock(DateTimeOffset time, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(time, zone).ToString("HH:mm", Text);
}
