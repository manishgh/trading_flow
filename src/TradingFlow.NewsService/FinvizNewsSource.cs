using TradingFlow.Domain.Market;
using TradingFlow.Finviz;

namespace TradingFlow.NewsService;

/// <summary>
/// Reads Finviz's two current news lists, one for the market and one for stocks. Finviz offers no history, so news that
/// left a list while nobody read it cannot be recovered and shows as a hole in the coverage.
/// </summary>
public sealed class FinvizNewsSource(HttpClient httpClient, string? key, TimeProvider clock, bool isOnlyReader = false) : INewsSource
{
    private const int MarketView = 1;
    private const int StocksView = 3;
    private const string NoStock = "MARKET";

    public string Name => "finviz";

    // Slower while the site still reads the same lists every minute.
    public TimeSpan Interval => TimeSpan.FromMinutes(isOnlyReader ? 1 : 2);

    public string? MissingSetting => !String.IsNullOrWhiteSpace(key) ? null : "FINVIZ_API_KEY";

    /// <summary>Reads both lists and merges rows for the same link into one article naming all its stocks.</summary>
    public async Task<SourceRead> ReadAsync(DateTimeOffset? coveredUntilUtc, CancellationToken cancellationToken)
    {
        var (stocks, undatedStocks) = await ReadListAsync(StocksView, cancellationToken);
        var (market, undatedMarket) = await ReadListAsync(MarketView, cancellationToken);
        var skipped = undatedStocks + undatedMarket;
        var receivedAt = clock.GetUtcNow();
        var articles = stocks.Concat(market).GroupBy(ArticleId, StringComparer.Ordinal)
            .Select(rows => new ReceivedArticle(ToArticle(rows.Key, rows.ToArray()), receivedAt)).ToArray();
        return stocks.Count == 0 || market.Count == 0
            ? new(articles, null, null, skipped, "Finviz returned a news list without usable rows.", ListsStocksInParts: true)
            : new(articles, ReachedBackTo(stocks.Concat(market)), receivedAt, skipped, ListsStocksInParts: true);
    }

    // Reads one list with the site's own parser. Articles are kept in the news database, so no copy of the file is saved.
    // That parser gives a row with an unreadable date the current time, which would look like a new version on every read,
    // so such rows are left out and counted.
    private async Task<(IReadOnlyList<CatalystEvent> Rows, int Undated)> ReadListAsync(int view, CancellationToken cancellationToken)
    {
        var address = new Uri(FinvizOptions.CreateDefault().BaseUrl, $"/export/news?v={view}&auth={Uri.EscapeDataString(key!)}");
        var csv = await httpClient.GetStringAsync(address, cancellationToken);
        var parsingFrom = DateTimeOffset.UtcNow;
        var parsed = FinvizClient.ParseNewsExportCsv(csv, "finviz", clock.GetUtcNow());
        var parsedUntil = DateTimeOffset.UtcNow;
        var dated = parsed.Where(row => row.Timestamp < parsingFrom || row.Timestamp > parsedUntil).ToArray();
        return (dated, parsed.Count - dated.Length);
    }

    // The link identifies a Finviz article; a row without one falls back to its time and headline.
    private static string ArticleId(CatalystEvent row) => String.IsNullOrWhiteSpace(row.Url) ? $"{row.Timestamp.UtcDateTime:O}|{row.Headline}" : row.Url;

    // The first row speaks for the article. Finviz marks a story without a stock as MARKET, which is not a ticker.
    private static NewsArticle ToArticle(string id, IReadOnlyList<CatalystEvent> rows)
    {
        var first = rows[0];
        var symbols = rows.Select(row => row.Ticker).Where(ticker => ticker != NoStock).Distinct(StringComparer.Ordinal).ToArray();
        return new("finviz", id, first.Headline, first.Timestamp, symbols, Source: first.Source, Url: first.Url);
    }

    // Each list section ends at its own oldest row; everything is covered only from the latest of those ends.
    private static DateTimeOffset ReachedBackTo(IEnumerable<CatalystEvent> rows) =>
        rows.GroupBy(row => row.Summary, StringComparer.OrdinalIgnoreCase).Max(section => section.Min(row => row.Timestamp));
}
