using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Mvc;
using TradingFlow.MarketData;
using TradingFlow.Domain.News;

namespace TradingFlow.NewsService;

/// <summary>The stocks of one list.</summary>
public sealed record StockListRequest(string[]? Symbols);

/// <summary>
/// Connects programs on this computer to the service through a Windows named pipe, a direct connection between two programs that only the
/// signed-in Windows user can open. The browser port shows nothing but the health page.
/// </summary>
public sealed class NewsPipe(ArticleStore store, NewsCollector collector, ArticleScorer scorer, TimeProvider clock, IHostApplicationLifetime lifetime)
{
    private const string ReaderHeader = "X-Reader";
    private const string TradingFlow = "tradingflow";
    private static readonly string[] Readers = [TradingFlow, "market-predictor"];
    private const int MostAtATime = 200;
    private const int LongestListName = 200;
    private static readonly TimeSpan LookInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(30);

    /// <summary>Adds the requests for the stock lists, stored news and the open connection for new articles. Both programs may use all of them.</summary>
    public static void Map(WebApplication app)
    {
        app.MapMarketDataPages();
        var pipe = app.MapGroup("/v1").AddEndpointFilter(AnswerOnPipeAsync);
        pipe.MapGet("/registrations", (HttpContext context, ArticleStore store) => Results.Json(new { lists = store.ReadLists(ReaderOf(context)) }));
        pipe.MapPut("/registrations/{name}", (HttpContext context, ArticleStore store, string name, StockListRequest request) =>
        {
            if (name.Length > LongestListName || request.Symbols is not { } symbols || symbols.Any(symbol => String.IsNullOrWhiteSpace(symbol)))
                return Refusal(400, "Give a list name and the names of its stocks.");
            store.SaveList(ReaderOf(context), name, symbols.Select(ToAlpacaName).ToHashSet(StringComparer.Ordinal));
            return Results.NoContent();
        });
        pipe.MapDelete("/registrations/{name}", (HttpContext context, ArticleStore store, string name) =>
        {
            store.SaveList(ReaderOf(context), name, null);
            return Results.NoContent();
        });
        pipe.MapGet("/bad-news", (HttpContext context, [FromServices] BadNewsFlagger flagger, string symbols) =>
            symbols.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: > 0 and <= MostAtATime } asked
                ? Results.Json(ForReader(context, flagger.Read(asked.Select(ToAlpacaName).ToHashSet(StringComparer.Ordinal)))) : Refusal(400, $"Name 1 to {MostAtATime} stocks, separated by commas."));
        pipe.MapGet("/bad-news/history", ([FromServices] BadNewsFlagger flagger, DateTimeOffset since) => Results.Json(flagger.ReadHistory(since.ToUniversalTime())));
        pipe.MapGet("/good-news", ([FromServices] GoodNewsFinder finder, string symbols, bool everyKind = false) =>
            NamesIn(symbols) is { Length: > 0 and <= MostAtATime } asked ? Results.Json(everyKind ? finder.ReadEveryKind(asked) : finder.Read(asked)) : Refusal(400, $"Name 1 to {MostAtATime} stocks, separated by commas."));
        pipe.MapGet("/articles/{article:long}/worst-sentence", async ([FromServices] ArticleSentences sentences, long article, CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Json(await sentences.ReadAsync(article, cancellationToken));
            }
            catch (InvalidOperationException error)
            {
                return Refusal(503, error.Message);
            }
        });
        pipe.MapGet("/headlines", async ([FromServices] StockHeadlines headlines, NewsPipe news, string stocks, string? funds, CancellationToken cancellationToken) =>
            NamesIn(stocks) is { Length: > 0 and <= MostAtATime } asked && NamesIn(funds) is { Length: <= MostAtATime } askedFunds
                ? Results.Json(news.WithScoringProblem(await headlines.ReadAsync(asked, askedFunds, cancellationToken))) : Refusal(400, $"Name 1 to {MostAtATime} stocks, separated by commas."));
        pipe.MapPost("/history", async (HttpContext context, [FromServices] NewsHistory history) =>
            Results.Json(await history.ReadAsync(await JsonSerializer.DeserializeAsync<HistoryRequest>(context.Request.Body, NewsHistory.Json, context.RequestAborted), context.RequestAborted), NewsHistory.Json));
        pipe.MapGet("/history/categories", ([FromServices] NewsHistory history) => Results.Json(history.ReadCategories(), NewsHistory.Json));
        // Without the live connection and scores nothing new would arrive, while the site believes that it gets its news from here.
        pipe.MapGet("/tradingflow/stream", (HttpContext context, NewsPipe news, NewsServiceSettings settings, long? after) =>
            !settings.ReplacesSite ? Refusal(503, "The news service has not taken over from the site: NewsService:ReplacesSite is off.")
            : TypedResults.ServerSentEvents(news.StreamAsync(after, context.RequestAborted)));
    }

    // The article's number is TradingFlow's own; the answer agreed with Market Predictor stays as it is.
    private static BadNewsAnswer ForReader(HttpContext context, BadNewsAnswer answer) => ReaderOf(context) == TradingFlow ? answer
        : answer with { Stories = answer.Stories.Select(story => story with { Article = null }).ToArray() };

    // Adds that good and bad come from the word list, unless a more important problem is named already.
    private StockHeadlineAnswer WithScoringProblem(StockHeadlineAnswer answer) => answer.Problem is null && scorer?.Problem is { } problem
        ? answer with { Problem = $"A simple word list judges good and bad news at the moment. {problem}" } : answer;

    /// <summary>
    /// Sends scored articles as they come, up to 200 in one message, and the service's state every 30 seconds. A reader without a number gets
    /// everything published in the last five days; one that was away continues after its last number.
    /// </summary>
    internal async IAsyncEnumerable<SseItem<NewsStreamMessage>> StreamAsync(long? lastHandled, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var open = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.ApplicationStopping);
        var after = store.StartAfter(lastHandled, clock.GetUtcNow() - ArticleScorer.Period);
        DateTimeOffset? statusSent = null;
        long? looked = null;
        while (!open.IsCancellationRequested)
        {
            var now = clock.GetUtcNow();
            var newest = store.NewestSequence;
            var articles = newest == looked ? [] : store.ReadScored(after, now - ArticleScorer.Period, MostAtATime);
            var isStatusDue = statusSent is null || now - statusSent >= StatusInterval;
            if (articles.Count > 0) after = articles[^1].Sequence;
            if (isStatusDue) statusSent = now;
            if (articles.Count > 0 || isStatusDue)
                yield return new(new(articles, isStatusDue ? ReadStatus(now) : null)) { EventId = after.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            if (articles.Count == MostAtATime) continue;
            looked = newest;
            try
            {
                await Task.Delay(LookInterval, clock, open.Token);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
        }
    }

    // Each source's last read and its latest unbroken period.
    private NewsServiceStatus ReadStatus(DateTimeOffset now)
    {
        var periods = store.ListCoverage(now).GroupBy(period => period.Source).ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        return new(now, collector.Statuses.Select(status => (Status: status, Period: periods.GetValueOrDefault(status.Source)))
            .Select(source => new NewsSourceState(source.Status.Source, source.Status.State, source.Status.LastReadUtc, source.Status.Problem, source.Status.Received,
                source.Period?.FromUtc, source.Period?.UntilUtc)).ToArray(), scorer.Problem, store.ListUnscored(now - ArticleScorer.Period, null, 1).Count > 0);
    }

    // Refuses the browser port and unnamed programs, and turns a failure into a plain sentence.
    private static async ValueTask<object?> AnswerOnPipeAsync(EndpointFilterInvocationContext call, EndpointFilterDelegate next)
    {
        if (call.HttpContext.Features.Get<IConnectionNamedPipeFeature>() is null) return Refusal(404, $"News requests are answered only on the pipe {NewsStreamMessage.Pipe}.");
        if (!Readers.Contains(ReaderOf(call.HttpContext))) return Refusal(401, $"Name the program in the {ReaderHeader} header: {String.Join(" or ", Readers)}.");
        if (!call.HttpContext.RequestServices.GetRequiredService<NewsCollector>().StoreReady) return Refusal(503, "The news file is not available.");
        try
        {
            return await next(call);
        }
        catch (HistoryRefused refused)
        {
            return refused.Reset ? Results.Json(new { error = refused.Message, reset = true }, statusCode: refused.Status) : Refusal(refused.Status, refused.Message);
        }
        catch (JsonException)
        {
            return Refusal(400, "The request is not valid.");
        }
        catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            return Refusal(503, "The news file cannot be read at the moment.");
        }
    }

    // The name the asking program gives itself, or empty.
    private static string ReaderOf(HttpContext context) => context.Request.Headers[ReaderHeader].ToString();

    // The different stocks of a comma-separated text.
    private static string[] NamesIn(string? text) => (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(ToAlpacaName).Distinct(StringComparer.Ordinal).ToArray();

    // Alpaca writes a share class with a dot, Finviz with a dash.
    internal static string ToAlpacaName(string symbol) => symbol.Trim().ToUpperInvariant().Replace('-', '.');

    // A refusal with one plain sentence.
    private static IResult Refusal(int status, string error) => Results.Json(new { error }, statusCode: status);
}
