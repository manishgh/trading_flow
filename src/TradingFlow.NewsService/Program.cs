using System.Net;
using TradingFlow.Alpaca;
using TradingFlow.NewsService;

var builder = WebApplication.CreateBuilder(args);
var settings = NewsServiceSettings.Read(builder.Configuration);
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, settings.Port));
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
builder.Services.AddSingleton(services => new ArticleStore(services.GetRequiredService<NewsServiceSettings>().DatabasePath));
builder.Services.AddSingleton<INewsSource>(services => new AlpacaNewsSource(new AlpacaMarketNewsReader(
    Client(services, "alpaca"), services.GetRequiredService<AlpacaCredentialProvider>(), TimeProvider.System), TimeProvider.System));
builder.Services.AddSingleton<INewsSource>(services => new FinvizNewsSource(
    Client(services, "finviz"), NewsServiceSettings.UserSetting("FINVIZ_API_KEY"), TimeProvider.System));
builder.Services.AddSingleton<INewsSource>(services => new SecFilingsSource(
    Client(services, "sec"), () => NewsServiceSettings.UserSetting("SEC_USER_AGENT"), TimeProvider.System));
foreach (var feed in PublicFeedSource.Feeds)
    builder.Services.AddSingleton<INewsSource>(services => new PublicFeedSource(Client(services, feed.Name), feed, TimeProvider.System));
builder.Services.AddSingleton<NewsCollector>();
builder.Services.AddHostedService(services => services.GetRequiredService<NewsCollector>());

var app = builder.Build();
app.MapGet("/v1/health", (NewsCollector collector, ArticleStore store) => ServiceHealth.Read(collector, store, TimeProvider.System.GetUtcNow()));
app.Run();

// Each provider gets its own named client, so one provider's connections never wait for another's.
static HttpClient Client(IServiceProvider services, string name) => services.GetRequiredService<IHttpClientFactory>().CreateClient(name);
