using System.Text.Json;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.News;

namespace TradingFlow.Web.Services.LocalServices;

/// <summary>Which of the two services this site uses. Both are off in tests and in a second copy of the site.</summary>
public sealed record BeforeOpenSwitch(bool Candles, bool News);

/// <summary>What both services say about some stocks. A service that did not answer leaves its part null and is named in Problems.</summary>
public sealed record BeforeOpenFacts(BeforeOpenAnswer? Candles, IReadOnlyDictionary<string, StockHeadline>? Headlines, IReadOnlyList<string> Problems);

/// <summary>Asks the candle service for the volume before the open and the news service for the newest headline of each stock.</summary>
public sealed class BeforeOpenClient(string newsPipe, string candlePipe, BeforeOpenSwitch isOn, ILogger<BeforeOpenClient> logger) : IDisposable
{
    private const int StocksPerRequest = 100;
    // For the whole list; the first question of a day takes the candle service longest.
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(12);
    private static readonly JsonSerializerOptions CandleFormat = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient news = LocalServicePipe.Connect(newsPipe);
    private readonly HttpClient candles = LocalServicePipe.Connect(candlePipe);

    /// <summary>Reads both services at the same time, and gives up after twelve seconds.</summary>
    public async Task<BeforeOpenFacts> ReadAsync(IReadOnlyCollection<string> stocks, IReadOnlyCollection<string> funds, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(LongestWait);
        var problems = new List<string>();
        var volumes = ReadAsync<BeforeOpenAnswer>("candle", isOn.Candles, candles, stocks, names => "/v1/before-open?symbols=" + names, CandleFormat, deadline.Token);
        var headlines = ReadAsync<StockHeadlineAnswer>("news", isOn.News, news, stocks, names => $"/v1/headlines?stocks={names}&funds={Joined(funds)}", JsonSerializerOptions.Web, deadline.Token);
        var ((early, noVolume), (found, noNews)) = (await volumes, await headlines);
        cancellationToken.ThrowIfCancellationRequested();
        if (noVolume is not null) problems.Add(noVolume + " The volume before the open is missing.");
        if (noNews is not null) problems.Add(noNews + " It is not known which stocks have news.");
        problems.AddRange((found ?? []).Select(answer => answer.Problem).OfType<string>().Distinct());
        return new(early is not { Count: > 0 } ? null : early[0] with { Stocks = early.SelectMany(answer => answer.Stocks).ToDictionary(StringComparer.Ordinal) },
            found?.SelectMany(answer => answer.Headlines).DistinctBy(headline => headline.Symbol).ToDictionary(headline => headline.Symbol, StringComparer.Ordinal), problems);
    }

    /// <summary>Closes both connections.</summary>
    public void Dispose()
    {
        news.Dispose();
        candles.Dispose();
    }

    // Asks for the stocks in parts, or says why there is no answer when the service is off or a part failed: half a list would look complete.
    private async Task<(IReadOnlyList<T>? Answers, string? Problem)> ReadAsync<T>(string name, bool isUsed, HttpClient service, IReadOnlyCollection<string> stocks, Func<string, string> address, JsonSerializerOptions format, CancellationToken cancellationToken)
    {
        if (!isUsed) return (null, $"The {name} service is switched off on this site.");
        try
        {
            var answers = new List<T>();
            foreach (var part in stocks.Chunk(StocksPerRequest))
            {
                using var response = await service.AskAsync(new(HttpMethod.Get, address(Joined(part))), HttpCompletionOption.ResponseContentRead, cancellationToken);
                answers.Add((await response.Content.ReadFromJsonAsync<T>(format, cancellationToken))!);
            }

            return (answers, null);
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "The view before the open could not read {Answer}.", typeof(T).Name);
            return (null, error is HttpRequestException { StatusCode: not null } ? $"The {name} service refused: {error.Message}" : $"The {name} service did not answer in time; it is asked again in half a minute.");
        }
    }

    // The names as one part of an address.
    private static string Joined(IEnumerable<string> names) => Uri.EscapeDataString(String.Join(',', names));
}
