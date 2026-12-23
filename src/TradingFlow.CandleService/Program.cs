using System.Net;
using TradingFlow.CandleService;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
var settings = CandleServiceSettings.Read(builder.Configuration);
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Listen(IPAddress.Loopback, settings.Port);

    // By default only the signed-in Windows user can open the pipe.
    kestrel.ListenNamedPipe(CandlePipe.Name);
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

var app = builder.Build();
app.MapCandleRequests();
app.Run();
