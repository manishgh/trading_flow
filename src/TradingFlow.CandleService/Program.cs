using System.Net;
using TradingFlow.Alpaca;
using TradingFlow.MarketData;
using TradingFlow.CandleService;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Storage;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
var settings = CandleServiceSettings.Read(builder.Configuration);
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Listen(IPAddress.Loopback, settings.Port);

    // By default only the signed-in Windows user can open the pipe.
    kestrel.ListenNamedPipe(settings.Pipe);
});
builder.Logging.ClearProviders().AddJsonConsole(console => console.UseUtcTimestamp = true);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new CandleCatalogue(Path.Combine(settings.ServiceRoot, "catalogue.db")));
builder.Services.AddSingleton<EvidenceDatasets>();
builder.Services.AddSingleton<HistoryCutWriter>();
builder.Services.AddSingleton<FixedDatasets>();
builder.Services.AddSingleton<CandleFiles>();
builder.Services.AddSingleton<FileInventory>();
builder.Services.AddHostedService(services => services.GetRequiredService<FileInventory>());

// Collecting: candles from Alpaca's market-data address and the exchange calendar, never the live connection and never an order.
builder.Services.ConfigureHttpClientDefaults(client => client.RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
    new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
    .ConfigureHttpClient(http => http.Timeout = TimeSpan.FromSeconds(30)));
builder.Services.AddSingleton<AlpacaCredentialProvider>();
builder.Services.AddMarketDataPages(MarketDataPipeKind.Candle);
builder.Services.AddSingleton(services => new AlpacaBarReader(Client(services, "candles"), services.GetRequiredService<AlpacaCredentialProvider>(), TimeProvider.System));
builder.Services.AddSingleton<IMarketSessionScheduleProvider>(services =>
{
    var keys = services.GetRequiredService<AlpacaCredentialProvider>();
    return new AlpacaMarketDataProvider(Client(services, "calendar"), new(ProductionProfile.Paper, keys.KeyId, keys.SecretKey),
        new FileSystemRawArchiveWriter(new RawArchiveOptions(Path.Combine(settings.ServiceRoot, "calendar-answers"))));
});
foreach (var part in new[] { typeof(StockRequests), typeof(MinuteStore), typeof(TradingDays), typeof(FinishedDays), typeof(DailyPrices), typeof(RecentCandles),
    typeof(MinuteGaps), typeof(BeforeTheOpen), typeof(LiveRequests), typeof(CollectionState), typeof(MinuteCollector), typeof(DailyCollector), typeof(IndicatorBoard),
    typeof(DailySnapshots), typeof(SessionAnswers) })
    builder.Services.AddSingleton(part);
builder.Services.AddHostedService(services => services.GetRequiredService<MinuteCollector>());
builder.Services.AddHostedService(services => services.GetRequiredService<DailyCollector>());
builder.Services.AddHostedService(services => services.GetRequiredService<IndicatorBoard>());
builder.Services.AddHostedService(services => services.GetRequiredService<DailySnapshots>());

var app = builder.Build();
var pipe = app.MapCandleRequests();
LiveRequests.Map(pipe);
DailySnapshots.Map(pipe);
SessionAnswers.Map(pipe);
app.Run();

// Each use gets its own named client, so the calendar and the candles never share settings.
static HttpClient Client(IServiceProvider services, string name) => services.GetRequiredService<IHttpClientFactory>().CreateClient(name);
