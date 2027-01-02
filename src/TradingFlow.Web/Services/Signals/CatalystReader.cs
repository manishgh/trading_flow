using System.Globalization;
using TradingFlow.Domain.Earnings;
using TradingFlow.Domain.News;
using TradingFlow.Earnings;
using TradingFlow.Web.Services.LocalServices;

namespace TradingFlow.Web.Services.Signals;

/// <summary>One fact that may explain a price rise, in words. Link is the web address of its article, or null.</summary>
public sealed record CatalystLine(string Title, string Text, string Detail, string? Link = null);

/// <summary>What the desk shows about a stock beside its signal: the last earnings first, then the newest good news. RefreshSeconds says how long the page may keep it.</summary>
public sealed record CatalystView(IReadOnlyList<CatalystLine> Lines, int RefreshSeconds);

/// <summary>
/// Reads the possible catalyst of one stock from the saved earnings calendar and the news service. It is information for the person who trades:
/// no signal, no record and no order code reads it.
/// </summary>
public sealed class CatalystReader(IEarningsRepository earnings, BadNewsReader news, TimeProvider clock, ILogger<CatalystReader> logger)
{
    // One quarter and the days by which a report can be later than the one before.
    private const int EarningsDays = 100;
    private const int MostNews = 3;
    // An incomplete answer is asked for again sooner.
    private const int Keep = 600;
    private const int KeepIncomplete = 60;
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly CultureInfo Text = CultureInfo.InvariantCulture;

    /// <summary>Both parts for one stock in Alpaca's spelling. A part that cannot be read says so and never looks like "nothing found".</summary>
    public async Task<CatalystView> ReadAsync(string symbol, CancellationToken cancellationToken)
    {
        var asked = news.ReadEveryGoodNewsAsync(symbol, cancellationToken);
        var (result, goodNews) = (await TryReadEarningsAsync(symbol, cancellationToken), await asked);
        return new([result ?? new("Earnings not checked", "", "The saved earnings cannot be read at the moment."), .. DescribeNews(goodNews, clock.GetUtcNow())],
            result is null || goodNews.Problem is not null ? KeepIncomplete : Keep);
    }

    // The newest report; while its result is not saved yet, that is said first and the result before it is named as such. Null when the database cannot be read.
    private async Task<CatalystLine?> TryReadEarningsAsync(string symbol, CancellationToken cancellationToken)
    {
        try
        {
            var now = clock.GetUtcNow();
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, NewYork).DateTime);
            // Finviz writes a share class with a dash.
            var reports = await earnings.GetCalendarAsync(today.AddDays(-EarningsDays), today, [symbol, symbol.Replace('.', '-')], cancellationToken);
            // A day that was only estimated and passed without a result was probably no report.
            var past = reports.Where(report => report.ScheduledAtUtc <= now && (!report.IsScheduleEstimate || ResultOf(report).Actual is not null)).OrderByDescending(report => report.ScheduledAtUtc).ToArray();
            var last = past.FirstOrDefault(report => ResultOf(report).Actual is not null) is { } known ? DescribeEarnings(known, now) : null;
            if (past.Length > 0 && ResultOf(past[0]).Actual is null)
                return new($"Newest earnings result not saved yet · {BadNewsPresenter.Age(now - past[0].ScheduledAtUtc)}", last is null ? "" : $"the one before: {last.Title}, {last.Text}", $"Due on {Day(past[0])} · {past[0].Provider}");
            return last ?? new("No earnings result", "", $"None is saved for the last {EarningsDays} days.");
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(error, "The saved earnings of {Symbol} could not be read for the desk.", symbol);
            return null;
        }
    }

    // Profit per share without special items where it is saved, otherwise as the company reported it. Finviz estimates both, and an estimate belongs only to its own result.
    private static EarningsEpsResult ResultOf(EarningsCalendarEvent report) => report.EpsActual is not null
        ? EarningsEpsOutcomeClassifier.Classify(report.EpsEstimate, report.EpsActual, report.EpsSurprisePercent)
        : EarningsEpsOutcomeClassifier.Classify(report.ReportedEpsEstimate, report.ReportedEpsActual, report.ReportedEpsSurprisePercent);

    // The result against what analysts expected, and the price move Finviz gives for it.
    private static CatalystLine DescribeEarnings(EarningsCalendarEvent report, DateTimeOffset now)
    {
        var eps = ResultOf(report);
        string?[] parts =
        [
            $"earnings per share {(report.EpsActual is null ? "with special items " : "")}{Number(eps.Actual)}{(eps.Estimate is { } expected ? $", expected {Number(expected)}" : "")}{(eps.SurprisePercent is { } surprise ? $" ({Percent(surprise)})" : "")}",
            report.RevenueSurprisePercent is { } revenue ? $"sales {Percent(revenue)} against the estimate" : null,
            report.OneDayPriceReactionPercent is { } price ? $"price {Percent(price)} in one day" : null
        ];
        return new($"{EarningsEpsOutcomeClassifier.Format(eps.Outcome)} · {BadNewsPresenter.Age(now - report.ScheduledAtUtc)}", String.Join("; ", parts.OfType<string>()),
            $"Reported on {Day(report)} · {report.Provider}");
    }

    private static string Day(EarningsCalendarEvent report) => report.ReportDateExchange.ToString("d MMM", Text);

    // The newest event of each kind, because several analyst upgrades would hide a raised outlook.
    private static IEnumerable<CatalystLine> DescribeNews(GoodNewsAnswer answer, DateTimeOffset now)
    {
        var lines = answer.Stories.GroupBy(story => story.Kind).Select(kind => kind.MaxBy(story => story.PublishedAtUtc)!).OrderByDescending(story => story.PublishedAtUtc).Take(MostNews)
            .Select(story => new CatalystLine($"{BadNewsPresenter.NameOf(story.Kind)} · {BadNewsPresenter.Age(now - story.PublishedAtUtc)}", story.Headline,
                (story.Source ?? "unknown source") + (answer.NotShown.Contains(story.Kind) ? " · found by headline rules that were not checked by hand yet; read the article" : ""), WebAddress(story.Link))).ToList();
        if (answer.Problem is { } problem) lines.Add(new("News check incomplete", "", problem));
        else if (lines.Count == 0) lines.Add(new("No good news found", "", "Looked at the saved headlines of the last three months. Unusual wording is missed, so this is no proof that there is none."));
        return lines;
    }

    // Only an address of the web may become a link on the page.
    private static string? WebAddress(string? link) => Uri.TryCreate(link, UriKind.Absolute, out var address) && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp) ? address.AbsoluteUri : null;

    private static string Number(decimal? value) => value!.Value.ToString("0.00##", Text);

    private static string Percent(decimal value) => value.ToString("+0.#;-0.#;0", Text) + "%";
}
