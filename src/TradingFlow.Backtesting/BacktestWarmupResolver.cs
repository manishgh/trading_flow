using TradingFlow.Data.Csv;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Storage;
using TradingFlow.Engine.Market;

namespace TradingFlow.Backtesting;

/// <summary>Resolves completed exchange-session history once before admission; old frozen configurations and prepared requests retain their exact windows.</summary>
public static class BacktestWarmupResolver
{
    // Historical files without a session declaration retain their exact source window; catalog metadata is for new admission.
    public static bool NeedsResolution(BacktestRunConfig run, IReadOnlyCollection<StrategyDefinition> strategies) =>
        run.Engine.Warmup is null && (run.TimeWindow.WarmupSessions is not null || strategies.Any(strategy =>
            strategy.Research is not null || strategy.CatalogResearch is { } declared &&
            declared.WarmupSessions > StrategyWarmupRequirements.MinimumSessions(strategy)));

    // A run file cannot bypass minimum checks by claiming that an invalid override was already resolved.
    public static void ValidateFrozen(BacktestRunConfig run, IReadOnlyCollection<StrategyDefinition> strategies)
    {
        if (run.Engine.Warmup is not { } frozen) return;
        var minimum = strategies.Max(StrategyWarmupRequirements.MinimumSessions);
        var dailySetup = strategies.All(strategy => strategy.Timeframe.Equals("1d", StringComparison.OrdinalIgnoreCase));
        if (frozen.MinimumSessions < minimum || frozen.EffectiveSessions < minimum ||
            dailySetup && run.Engine.IndicatorWarmupBars > frozen.EffectiveSessions || frozen.RequestedSessions != run.TimeWindow.WarmupSessions ||
            frozen.RequestedSessions is { } requested && requested != frozen.EffectiveSessions ||
            frozen.FirstEligibleSessionUtc.Offset != TimeSpan.Zero ||
            run.TimeWindow.Start is { } start && frozen.FirstEligibleSessionUtc < start ||
            run.TimeWindow.End is { } end && frozen.FirstEligibleSessionUtc >= end)
            throw new InvalidDataException($"Frozen warmup does not satisfy the strategy's {minimum}-session minimum, requested override or evaluation window.");
    }

    // Validate strategy/override requirements before any provider read, keeping existing recursive indicator seeds conservative.
    public static (int Minimum, int Strategy, int Effective) Requirements(BacktestRunConfig run,
        IReadOnlyCollection<StrategyDefinition> strategies)
    {
        if (strategies.Count == 0) throw new InvalidOperationException("Warmup resolution needs at least one selected strategy.");
        foreach (var strategy in strategies) (strategy.Research ?? strategy.CatalogResearch)?.Validate(strategy);
        var legacySwing = strategies.Any(strategy => strategy.Research is null && StrategyHorizonResolver.Resolve(strategy) == "swing");
        var minimum = Math.Max(strategies.Max(StrategyWarmupRequirements.MinimumSessions), legacySwing ? run.Engine.IndicatorWarmupBars : 0);
        var declared = strategies.Max(strategy => (strategy.Research ?? strategy.CatalogResearch)?.WarmupSessions
            ?? (StrategyHorizonResolver.Resolve(strategy) == "day" ? 20 : Math.Max(260, run.Engine.IndicatorWarmupBars)));
        var requested = run.TimeWindow.WarmupSessions;
        if (requested is < 1 or > 5000) throw new InvalidOperationException("Run warmup_sessions must be between 1 and 5000 completed exchange sessions.");
        var effective = requested ?? Math.Max(minimum, declared);
        if (effective < minimum)
            throw new InvalidOperationException($"Requested warmup {effective} sessions is below the required {minimum}; indicator seeds, Bollinger widths, participation and SPY/QQQ regime history must be available before evaluation.");
        return (minimum, declared, effective);
    }

    // Use authoritative completed sessions, including closed dates and early closes; never infer weekdays or count test-window observations as warmup.
    public static BacktestRunConfig ResolveCalendar(BacktestRunConfig run, IReadOnlyCollection<StrategyDefinition> strategies,
        DateTimeOffset startUtc, DateTimeOffset endUtc, IReadOnlyDictionary<DateOnly, MarketSessionSchedule> schedules)
    {
        var requirements = Requirements(run, strategies);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(strategies.First().Session.ExchangeTimezone);
        if (strategies.Any(strategy => strategy.Session.ExchangeTimezone != strategies.First().Session.ExchangeTimezone))
            throw new InvalidOperationException("A warmup calendar must use one exchange timezone for all selected consumers.");
        var available = schedules.Values.Where(session => session.IsTradingDay && ToUtc(session.TradeDate, session.RegularClose, zone) <= startUtc)
            .OrderByDescending(session => session.TradeDate).ToArray();
        var plan = StrategySubscriptionPlan.Create(strategies, run.Engine.IndicatorWarmupBars);
        var barSessions = RequiredBarSessions(plan, available);
        var effective = Math.Max(requirements.Effective, barSessions);
        if (run.TimeWindow.WarmupSessions is { } requested && requested < barSessions)
            throw new InvalidOperationException($"Requested warmup {requested} sessions cannot hold the required indicator bars; the authoritative calendar requires {barSessions} completed sessions.");
        var completed = available.Take(effective).ToArray();
        if (completed.Length != effective)
            throw new InvalidOperationException($"The authoritative calendar contains {completed.Length} completed sessions before {startUtc:O}; warmup requires {effective}.");
        var earliest = completed[^1];
        var startDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(startUtc, zone).DateTime);
        for (var date = earliest.TradeDate; date <= startDate; date = date.AddDays(1))
            if (!schedules.ContainsKey(date)) throw new InvalidOperationException($"Warmup calendar is missing {date:yyyy-MM-dd}; older sessions cannot replace a missing date.");
        var first = schedules.Values.Where(session => session.IsTradingDay)
            .Select(session => ToUtc(session.TradeDate, session.RegularOpen, zone))
            .Where(open => open >= startUtc && open < endUtc).Order().FirstOrDefault();
        if (first == default) throw new InvalidOperationException("The authoritative calendar contains no eligible session opening inside the requested test window.");
        // Daily provider bars may be stamped at exchange-local midnight; an opening-time anchor would omit the first required daily observation.
        var earliestBoundary = ToUtc(earliest.TradeDate, TimeOnly.MinValue, zone);
        var days = checked((int)Math.Ceiling((startUtc - earliestBoundary).TotalDays));
        var isDay = strategies.Any(strategy => StrategyHorizonResolver.Resolve(strategy) == "day");
        var preserveSeed = strategies.Any(strategy => strategy.Research is null);
        return run with
        {
            TimeWindow = run.TimeWindow with { WarmupLookbackDays = preserveSeed ? Math.Max(run.TimeWindow.WarmupLookbackDays, days) : days },
            Engine = run.Engine with { Warmup = new(requirements.Minimum, requirements.Strategy,
                run.TimeWindow.WarmupSessions, effective, first),
                IndicatorWarmupBars = isDay ? run.Engine.IndicatorWarmupBars : effective }
        };
    }

    // Share normal provider/calendar composition between saved-plan review, CLI and direct runners without collecting candles.
    public static async Task<BacktestRunConfig> ResolveAsync(BacktestRunConfig run, IReadOnlyCollection<StrategyDefinition> strategies,
        DateTimeOffset startUtc, DateTimeOffset endUtc, ConfiguredDataProviders providers, CancellationToken token,
        Func<BacktestRunConfig, IMarketDataProvider>? providerFactory = null)
    {
        _ = Requirements(run, strategies);
        if (endUtc <= startUtc) throw new InvalidOperationException("Warmup requires a nonempty evaluation window.");
        var cachePolicy = CalendarCachePolicy(run);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(strategies.First().Session.ExchangeTimezone);
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(startUtc, zone).DateTime);
        if (cachePolicy == "cache_only" && providerFactory is null && run.Provider.Equals("finviz", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Session warmup through {date:yyyy-MM-dd} requires a cached authoritative exchange calendar; Finviz does not supply one.");
        var provider = providerFactory?.Invoke(run) ?? providers.CreateCalendarSource(run,
            new FileSystemRawArchiveWriter(new RawArchiveOptions(run.RawRoot)));
        try
        {
            if (provider is not IMarketSessionScheduleProvider)
                throw new InvalidOperationException("Session warmup requires an authoritative exchange calendar; this provider cannot supply one.");
            var requirements = Requirements(run, strategies);
            var calendar = new CachedMarketDataProvider(provider, run.NormalizedRoot, cachePolicy);
            var plan = StrategySubscriptionPlan.Create(strategies, run.Engine.IndicatorWarmupBars);
            // At least one completed bar can fit in a trading session, so this is a safe metadata-only upper bound.
            var calendarSessions = Math.Max(requirements.Effective, plan.Consumers.Where(consumer =>
                consumer.IndicatorTimeframes.Any(timeframe => !TimeframeParser.IsDailyOrHigher(timeframe)))
                .Select(consumer => consumer.RequiredIndicatorBars).DefaultIfEmpty(0).Max());
            var schedules = await calendar.LoadSessionContextCalendarAsync(date, token, calendarSessions);
            // Find the first opening after a closed date without requiring evidence beyond the exclusive evaluation window.
            var lastDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(endUtc.AddTicks(-1), zone).DateTime);
            var through = date.AddDays(14);
            var future = await calendar.LoadMarketSessionSchedulesAsync(date, lastDate < through ? lastDate : through, token);
            return ResolveCalendar(run, strategies, startUtc, endUtc, schedules.Concat(future)
                .GroupBy(pair => pair.Key).ToDictionary(group => group.Key, group => group.Last().Value));
        }
        catch (FileNotFoundException exception) when (cachePolicy == "cache_only")
        {
            throw new InvalidDataException($"{exception.Message} Supply that date range in the existing calendar cache at " +
                $"'{exception.FileName}' or its compatible prepared calendar selection.", exception);
        }
        finally { (provider as IDisposable)?.Dispose(); }
    }

    // Calendar review retains its default reuse policy unless the run explicitly requires existing coverage.
    public static string CalendarCachePolicy(BacktestRunConfig run) =>
        run.CachePolicy.Equals("cache_only", StringComparison.OrdinalIgnoreCase) ? "cache_only" : "use_cache";

    // Exchange calendar boundaries are converted individually so DST and early-close sessions retain their true clocks.
    private static DateTimeOffset ToUtc(DateOnly date, TimeOnly time, TimeZoneInfo zone) =>
        new(TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(time, DateTimeKind.Unspecified), zone), TimeSpan.Zero);

    // Count actual regular-session capacity, respecting early closes; this requests history and never claims candles exist.
    private static int RequiredBarSessions(StrategySubscriptionPlan plan, IReadOnlyList<MarketSessionSchedule> completed)
    {
        var required = 0;
        foreach (var consumer in plan.Consumers)
        foreach (var timeframe in consumer.IndicatorTimeframes.Where(timeframe => !TimeframeParser.IsDailyOrHigher(timeframe)))
        {
            var bars = 0;
            var count = 0;
            var duration = TimeframeParser.Parse(timeframe);
            while (count < completed.Count && bars < consumer.RequiredIndicatorBars)
            {
                var session = completed[count++];
                var minutes = (session.RegularClose - session.RegularOpen).TotalMinutes;
                bars = checked(bars + Math.Max(1, (int)Math.Ceiling(minutes / duration.TotalMinutes)));
            }
            if (bars < consumer.RequiredIndicatorBars)
                throw new InvalidOperationException($"The authoritative calendar covers {bars} possible completed {timeframe} bars; {consumer.Strategy.StrategyId} needs {consumer.RequiredIndicatorBars} before evaluation.");
            required = Math.Max(required, count);
        }
        return required;
    }
}
