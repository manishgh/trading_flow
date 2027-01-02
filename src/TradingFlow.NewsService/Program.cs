using System.Net;
using TradingFlow.Alpaca;
using TradingFlow.MarketData;
using TradingFlow.NewsService;

var builder = WebApplication.CreateBuilder(args);
var settings = NewsServiceSettings.Read(builder.Configuration);
builder.WebHost.ConfigureKestrel(kestrel => {
    kestrel.Listen(IPAddress.Loopback, settings.Port);

    // By default only the signed-in Windows user can open the pipe.
    kestrel.ListenNamedPipe(settings.Pipe);
});
builder.Logging.ClearProviders().AddJsonConsole(console => console.UseUtcTimestamp = true);

// The default request log prints full links, and a Finviz link contains the key.
builder.Services.ConfigureHttpClientDefaults(client => client.RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
    new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
    .ConfigureHttpClient(http =>
    {
        http.Timeout = TimeSpan.FromSeconds(30);
        http.MaxResponseContentBufferSize = 16 * 1024 * 1024;
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "TradingFlow/1.0");
    }));

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<AlpacaCredentialProvider>();
builder.Services.AddMarketDataPages(MarketDataPipeKind.News, NewsServiceSettings.UserSetting);
builder.Services.AddSingleton(services => new ArticleStore(services.GetRequiredService<NewsServiceSettings>().DatabasePath));
builder.Services.AddSingleton(services => new AlpacaMarketNewsReader(
    Client(services, "alpaca"), services.GetRequiredService<AlpacaCredentialProvider>(), TimeProvider.System));
builder.Services.AddSingleton<INewsSource, AlpacaNewsSource>();
builder.Services.AddSingleton<INewsSource>(services => new FinvizNewsSource(
    Client(services, "finviz"), NewsServiceSettings.UserSetting("FINVIZ_API_KEY"), TimeProvider.System, settings.ReplacesSite));
builder.Services.AddSingleton(services => new SecCompanies(Client(services, "sec"), () => NewsServiceSettings.UserSetting("SEC_USER_AGENT"), TimeProvider.System));
builder.Services.AddSingleton<INewsSource, SecFilingsSource>();
foreach (var feed in PublicFeedSource.Feeds)
    builder.Services.AddSingleton<INewsSource>(services => new PublicFeedSource(Client(services, feed.Name), feed, TimeProvider.System));
builder.Services.AddSingleton<NewsCollector>();
builder.Services.AddSingleton<NewsSentimentAnalyzer>();
builder.Services.AddSingleton<ArticleTextFetcher>();
builder.Services.AddSingleton<ArticleScorer>();
builder.Services.AddSingleton<BadNewsFlagger>();
builder.Services.AddSingleton<GoodNewsFinder>();
builder.Services.AddSingleton<ArticleSentences>();
builder.Services.AddSingleton<StockHeadlines>();
builder.Services.AddSingleton<ListedStockNews>();
builder.Services.AddSingleton<NewsHistory>();
builder.Services.AddSingleton<OlderNews>();
builder.Services.AddSingleton<AlpacaLiveNews>();
builder.Services.AddSingleton<NewsPipe>();
builder.Services.AddHostedService(services => services.GetRequiredService<NewsCollector>());
builder.Services.AddHostedService(services => services.GetRequiredService<ArticleScorer>());
builder.Services.AddHostedService(services => services.GetRequiredService<BadNewsFlagger>());
builder.Services.AddHostedService(services => services.GetRequiredService<GoodNewsFinder>());
builder.Services.AddHostedService(services => services.GetRequiredService<ListedStockNews>());
builder.Services.AddHostedService(services => services.GetRequiredService<AlpacaLiveNews>());
builder.Services.AddHostedService(services => services.GetRequiredService<OlderNews>());

var app = builder.Build();
app.MapGet("/v1/health", (NewsCollector collector, ArticleStore store, ListedStockNews listed, AlpacaLiveNews live, ArticleScorer scorer, BadNewsFlagger flagger, OlderNews older) =>
    ServiceHealth.Read(collector, store, TimeProvider.System.GetUtcNow(), listed, live, scorer, flagger, older));
NewsPipe.Map(app);
app.Run();

// Each provider gets its own named client, so one provider's connections never wait for another's.
static HttpClient Client(IServiceProvider services, string name) => services.GetRequiredService<IHttpClientFactory>().CreateClient(name);
