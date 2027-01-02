using Microsoft.Extensions.DependencyInjection;
using TradingFlow.Application.Preparation;
using TradingFlow.Data.ScreenCaptures;
using TradingFlow.Engine.Execution;
using TradingFlow.Web.Services.CohortPaper;
using TradingFlow.Web.Services.ScreenCaptures;
using TradingFlow.Web.Services.Wishlists;

namespace TradingFlow.Web.Services;

public sealed record RuntimeHostedServiceOptions(
    bool Enabled,
    bool EnableEarningsMonitor,
    bool EnableMarketFeeds = false,
    bool EnableStrategyAssessments = false,
    bool? MutationPause = null,
    bool ReceiveNewsFromService = false)
{
    public bool TradingMutationsPaused => MutationPause ?? !Enabled;
}

/// <summary>
/// Owns the complete background-service composition for the web host. Keeping the
/// registrations together makes autonomous runtime behavior reviewable and testable.
/// </summary>
public static class RuntimeHostedServiceRegistration
{
    /// <summary>
    /// Adds one list sender for each local service. Each works alone, so a stopped news service never delays the candle lists. Both are off
    /// unless the site's start script turns them on. The desk's bad-news flags belong to the news service and are on with it.
    /// </summary>
    public static IServiceCollection AddStockListSenders(this IServiceCollection services, IConfiguration configuration)
    {
        foreach (var (service, pipe, setting) in new[]
        {
            ("candle", LocalServices.LocalServicePipe.Candles, "CandleService:CollectOpenedGroups"),
            ("news", TradingFlow.Domain.News.NewsStreamMessage.Pipe, "NewsService:FollowOpenedGroups")
        })
            services.AddSingleton(provider => ActivatorUtilities.CreateInstance<LocalServices.StockListSender>(provider,
                new LocalServices.StockListClient(pipe), new LocalServices.StockListTarget(service, configuration.GetValue<bool>(setting),
                    // Beside a stock's news and its price moves; SPY stands for stocks whose sector is not known.
                    [.. provider.GetRequiredService<Desk.SectorFundList>().Symbols, Desk.StockFunds.Market])));
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<LocalServices.BadNewsReader>(provider,
            TradingFlow.Domain.News.NewsStreamMessage.Pipe, LocalServices.LocalServicePipe.Candles, configuration.GetValue<bool>("NewsService:FollowOpenedGroups")));
        var isOn = new LocalServices.BeforeOpenSwitch(configuration.GetValue<bool>("CandleService:CollectOpenedGroups"), configuration.GetValue<bool>("NewsService:FollowOpenedGroups"));
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<LocalServices.BeforeOpenClient>(provider,
            TradingFlow.Domain.News.NewsStreamMessage.Pipe, LocalServices.LocalServicePipe.Candles, isOn));
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<LocalServices.LocalServiceStatusReader>(provider,
            TradingFlow.Domain.News.NewsStreamMessage.Pipe, LocalServices.LocalServicePipe.Candles, isOn));
        services.AddSingleton<Desk.MorningReader>();
        services.AddSingleton<Desk.IPositionStartReader, Desk.PositionStartReader>();
        services.AddSingleton<Desk.IStockFunds, Desk.StockFunds>();
        services.AddSingleton<LocalServices.IHeldStockWatch>(provider => ActivatorUtilities.CreateInstance<LocalServices.HeldStockWatch>(provider, isOn));
        services.AddSingleton(provider => new LocalServices.PhoneMessages(provider.GetRequiredService<IHttpClientFactory>(),
            new(configuration["PhoneAlerts:Topic"], configuration["PhoneAlerts:Server"] ?? "https://ntfy.sh")));
        if (isOn is { News: true } or { Candles: true }) services.AddHostedService<LocalServices.HeldStockWorker>();
        services.AddSingleton<IHostedService>(provider => provider.GetServices<LocalServices.StockListSender>().First());
        services.AddSingleton<IHostedService>(provider => provider.GetServices<LocalServices.StockListSender>().Last());
        return services;
    }

    /// <summary>
    /// Adds the nightly check of the strategies on the evening lists, its record and the marks in the chart. The parts can always be read; they work only
    /// on a host that collects the evening lists itself.
    /// </summary>
    public static IServiceCollection AddStrategySignals(this IServiceCollection services, string databasePath, bool isEnabled)
    {
        services.AddSingleton(_ => new TradingFlow.Data.Signals.SqliteStrategySignalStore(databasePath));
        services.AddSingleton<TradingFlow.Domain.Signals.IStrategySignalStore>(provider => provider.GetRequiredService<TradingFlow.Data.Signals.SqliteStrategySignalStore>());
        services.AddSingleton<TradingFlow.Domain.Signals.IHeldTurnStore>(provider => provider.GetRequiredService<TradingFlow.Data.Signals.SqliteStrategySignalStore>());
        services.AddSingleton<TradingFlow.Domain.News.INewsPriceMoveStore>(provider => provider.GetRequiredService<TradingFlow.Data.Signals.SqliteStrategySignalStore>());
        services.AddSingleton<Signals.SignalFactReader>().AddSingleton<Signals.StrategySignalBook>().AddSingleton<Signals.IntradaySignalBook>()
            .AddSingleton<Signals.SignalMarkReader>().AddSingleton<Signals.StockSignals>().AddSingleton<Signals.BuyerNotes>().AddSingleton<Signals.CatalystReader>();
        if (!isEnabled) return services;
        services.AddHostedService(provider => provider.GetRequiredService<Signals.StrategySignalBook>());
        services.AddHostedService(provider => provider.GetRequiredService<Signals.IntradaySignalBook>());
        services.AddHostedService<Signals.SignalOutcomeWriter>();
        services.AddHostedService<Signals.NewsPriceMoveWriter>();
        return services;
    }

    // Exposes the same isolated cohort singleton to the status endpoint and hosted lifetime.
    public static IServiceCollection AddCohortPaperHosting(this IServiceCollection services)
    {
        services.AddSingleton<CohortPaperHostedService>();
        services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<CohortPaperHostedService>());
        return services;
    }

    // A paused trading host may collect only if market feeds and capture were explicitly enabled.
    public static IServiceCollection AddFinvizScreenCapture(this IServiceCollection services, FinvizScreenCaptureOptions options)
    {
        services.AddSingleton(options);
        services.AddSingleton<SqliteFinvizCaptureCatalog>();
        services.AddSingleton<FinvizScreenCaptureStatusReader>();
        if (options.Enabled)
        {
            services.AddSingleton<FinvizScreenCaptureScheduler>();
            services.AddHostedService<FinvizScreenCaptureHostedService>();
            services.AddHostedService<AfterCloseStrategyScreenHostedService>();
            services.AddHostedService<NightlyPriceLoader>();
        }
        return services;
    }

    // Daily options readings run only when explicitly requested on a host with market feeds and Alpaca keys.
    public static IServiceCollection AddOptionsDailyCollection(this IServiceCollection services, OptionsDailyCollectionOptions options)
    {
        services.AddSingleton(options);
        if (options.Enabled)
        {
            services.AddSingleton(serviceProvider => new TradingFlow.Engine.Market.OptionsDailyCollector(
                serviceProvider.GetRequiredService<TradingFlow.Engine.Abstractions.IOptionsSentimentSource>(),
                serviceProvider.GetRequiredService<TimeProvider>(),
                serviceProvider.GetRequiredService<ILogger<TradingFlow.Engine.Market.OptionsDailyCollector>>()));
            services.AddSingleton<OptionsDailyCollectionScheduler>();
            services.AddHostedService<OptionsDailyCollectionHostedService>();
        }
        return services;
    }

    // Register runtime ownership ahead of the services that create orders or journal broker state.
    public static IServiceCollection AddTradingFlowRuntimeHostedServices(
        this IServiceCollection services,
        RuntimeHostedServiceOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        services.AddSingleton(options);
        services.AddSingleton<PreparationWorkerCapability>();
        services.AddSingleton<IPreparationCollectionCapability>(sp => sp.GetRequiredService<PreparationWorkerCapability>());
        services.AddSingleton<OrderDispatchRecoveryHostedService>();
        services.AddSingleton<IOrderDispatchRecoveryHealth>(serviceProvider =>
            serviceProvider.GetRequiredService<OrderDispatchRecoveryHostedService>());
        if (!options.Enabled && !options.EnableMarketFeeds)
        {
            if (options.EnableStrategyAssessments) services.AddHostedService<DurableJobWorkerHostedService>();
            return services;
        }

        // Reverse shutdown order keeps the host run owned through the final broker drain.
        if (options.Enabled)
        {
            services.AddSingleton<TradingFlow.Data.Orders.SqliteProductionHostRunRepository>();
            services.AddHostedService<ProductionHostRunService>();
            services.AddHostedService<ExecutionShutdownHostedService>();
        }
        if (options.Enabled) services.AddHostedService<BrokerAccountValidationHostedService>();
        if (options.ReceiveNewsFromService)
        {
            services.AddHostedService(serviceProvider => ActivatorUtilities.CreateInstance<LocalServices.NewsReceiver>(serviceProvider, TradingFlow.Domain.News.NewsStreamMessage.Pipe));
        }
        else
        {
            services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<NewsFeedService>());
            services.AddHostedService<AlpacaNewsStreamService>();
        }
        if (options.EnableEarningsMonitor)
        {
            services.AddHostedService<EarningsMonitorHostedService>();
        }

        // Read-only provider feeds may run while jobs and broker mutations stay paused.
        if (!options.Enabled)
        {
            if (options.EnableStrategyAssessments) services.AddHostedService<DurableJobWorkerHostedService>();
            return services;
        }

        services.AddHostedService<DatabaseBackupHostedService>();
        services.AddHostedService(serviceProvider =>
            serviceProvider.GetRequiredService<AlpacaMarketStateStreamService>());
        services.AddHostedService<AlpacaOrderSynchronizationHostedService>();
        services.AddHostedService(serviceProvider =>
            serviceProvider.GetRequiredService<OrderDispatchRecoveryHostedService>());
        // Register durable workers last so host shutdown stops and drains jobs
        // before their market-data, order, and persistence dependencies.
        services.AddHostedService<DurableJobWorkerHostedService>();
        services.AddHostedService<PreparationSchedulerHostedService>();
        return services;
    }
}
