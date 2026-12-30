using System.Text.Json;

namespace TradingFlow.NewsService;

/// <summary>A company of the SEC's list: its number, its main ticker and its name as registered.</summary>
public sealed record ListedCompany(string Ticker, string Name, long Number = 0);

/// <summary>
/// The SEC's list of all companies with a US ticker, read once a day for everything that needs it. An older list keeps working when a
/// refresh fails. It also sends the contact that the SEC requires with every request.
/// </summary>
public sealed class SecCompanies(HttpClient httpClient, Func<string?> readContact, TimeProvider clock) : IDisposable
{
    internal const string Url = "https://www.sec.gov/files/company_tickers.json";
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan PauseAfterFailure = TimeSpan.FromMinutes(1);
    private readonly SemaphoreSlim oneAtATime = new(1, 1);
    private Loaded? loaded;
    private DateTimeOffset nextRead;

    private sealed record Loaded(IReadOnlyDictionary<long, string> Tickers, IReadOnlyDictionary<string, string> MainTickers, CompanyNames Names,
        IReadOnlyDictionary<string, ListedCompany> Companies, DateTimeOffset ReadAtUtc);

    /// <summary>Whether the contact is set; without it the SEC refuses every request.</summary>
    public bool HasContact => !String.IsNullOrWhiteSpace(readContact());

    /// <summary>Which company number has which main ticker.</summary>
    public async Task<IReadOnlyDictionary<long, string>> ReadTickersAsync(CancellationToken cancellationToken) => (await ReadAsync(cancellationToken)).Tickers;

    /// <summary>The names, to find a company in a headline.</summary>
    public async Task<CompanyNames> ReadNamesAsync(CancellationToken cancellationToken) => (await ReadAsync(cancellationToken)).Names;

    /// <summary>When the list in use was read.</summary>
    public async Task<DateTimeOffset> ReadListTimeAsync(CancellationToken cancellationToken) => (await ReadAsync(cancellationToken)).ReadAtUtc;

    /// <summary>The company behind a stock in Alpaca's spelling, or null when the SEC does not list it.</summary>
    public ListedCompany? CompanyOf(string symbol) => loaded?.Companies.GetValueOrDefault(symbol);

    /// <summary>The company's main ticker in Alpaca's spelling, for example GOOGL for GOOG, so all its share classes share one flag. An unknown one stays as it is.</summary>
    public string MainTickerOf(string symbol) => loaded?.MainTickers.GetValueOrDefault(symbol) ?? symbol;

    /// <summary>The companies a provider named under an article, each once.</summary>
    public string[] MainTickersOf(TradingFlow.Domain.Market.NewsArticle article) => article.Symbols.Select(symbol => MainTickerOf(NewsPipe.ToAlpacaName(symbol))).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>All share classes of the companies with these main tickers, so a flag stays found when the SEC changes its order.</summary>
    public string[] ShareClassesOf(IReadOnlyCollection<string> mainTickers) =>
        [.. mainTickers.Union(loaded?.MainTickers.Where(share => mainTickers.Contains(share.Value)).Select(share => share.Key) ?? [])];

    /// <summary>Reads one SEC page as text.</summary>
    public async Task<string> GetTextAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", readContact()?.Trim());
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    /// <summary>Releases the lock.</summary>
    public void Dispose() => oneAtATime.Dispose();

    // Gives the list of the day. After a failure the SEC is asked again once a minute at most, however many callers wait.
    private async Task<Loaded> ReadAsync(CancellationToken cancellationToken)
    {
        await oneAtATime.WaitAsync(cancellationToken);
        try
        {
            var now = clock.GetUtcNow();
            if (now < nextRead) return loaded ?? throw new HttpRequestException("The SEC's company list could not be read a moment ago.");
            if (!HasContact) throw new HttpRequestException("The contact for the SEC is not set.");
            nextRead = now + PauseAfterFailure;
            loaded = Parse(await GetTextAsync(Url, cancellationToken), now);
            nextRead = now + Lifetime;
            return loaded;
        }
        catch (Exception) when (loaded is not null && !cancellationToken.IsCancellationRequested)
        {
            return loaded;
        }
        finally
        {
            oneAtATime.Release();
        }
    }

    // A company can have several share classes; the SEC lists its main one first. Names use Alpaca's spelling BRK.B instead of BRK-B.
    private static Loaded Parse(string json, DateTimeOffset readAt)
    {
        using var document = JsonDocument.Parse(json);
        var listed = document.RootElement.EnumerateObject().Select(entry => entry.Value)
            .Select(entry => new ListedCompany(entry.GetProperty("ticker").GetString()!.ToUpperInvariant(), entry.GetProperty("title").GetString()!, entry.GetProperty("cik_str").GetInt64()))
            .ToArray();
        var companies = listed.DistinctBy(company => company.Number).ToArray();
        var tickers = companies.ToDictionary(company => company.Number, company => company.Ticker);
        if (companies.Length == 0) throw new InvalidDataException("The SEC's company list was empty.");
        var mainTickers = listed.DistinctBy(company => company.Ticker).ToDictionary(company => AlpacaName(company.Ticker), company => AlpacaName(tickers[company.Number]), StringComparer.Ordinal);
        return new(tickers, mainTickers, new(companies.Select(company => company with { Ticker = AlpacaName(company.Ticker) }), mainTickers),
            listed.DistinctBy(company => company.Ticker).ToDictionary(company => AlpacaName(company.Ticker), StringComparer.Ordinal), readAt);
    }

    // Alpaca writes a share class with a dot.
    private static string AlpacaName(string ticker) => ticker.Replace('-', '.');
}
