using TradingFlow.Alpaca;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Signals;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Configuration;
using TradingFlow.Web.Services.Desk;

namespace TradingFlow.Web.Services.Signals;

/// <summary>Adds the later prices to recorded signals once a day. It asks Alpaca only for signals whose last value is still open.</summary>
public sealed class SignalOutcomeWriter(IStrategySignalStore store, PaperRuntimeFactory providers, ConfigCatalogService profiles, StrategyArtifactCatalog artifacts, TimeProvider clock, ILogger<SignalOutcomeWriter> logger) : BackgroundService
{
    // Long enough for 21 trading days with holidays, and for a few days on which the site was off.
    private static readonly int CalendarDays = 60;
    private DateOnly doneFor;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10), clock);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "The later prices of recorded signals could not be added; the next attempt follows in ten minutes.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Reads the finished candles after each open signal and saves what they show; the same values add nothing.</summary>
    internal async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, PreparationCalendarAdapter.Exchange).DateTime);
        if (doneFor == today || now < StrategySignalBook.FinalAt(today.AddDays(-1)) || StrategySignalBook.Settings(profiles) is not { } profile) return;
        // Same-day signals end on their own day; the intraday check saves how.
        var signalsOnly = artifacts.GetSelectable(StrategySelectionMode.SignalsOnly);
        var sameDay = signalsOnly.Where(artifact => artifact.ResolvedStrategy.EntryRules.OpeningRangeBreakout is not null).Select(artifact => (artifact.Identity.StrategyId, artifact.Identity.SemanticVersion)).ToHashSet();
        var open = (await store.ReadAsync(today.AddDays(-CalendarDays), cancellationToken)).Where(item => item.Signal.Day < today && !sameDay.Contains((item.Signal.StrategyId, item.Signal.StrategyVersion)) && item.Outcomes.All(outcome => outcome.Kind != "day" + SignalOutcomes.LastDay && !SignalOutcomes.IsWithoutEntry(outcome)))
            .Select(item => item.Signal).ToArray();
        if (open.Length > 0)
        {
            var candles = await LoadAsync(profile, open, now, today, cancellationToken);
            var rules = artifacts.GetSelectable(StrategySelectionMode.DiagnosticReplay).Concat(signalsOnly).ToDictionary(artifact => (artifact.Identity.StrategyId, artifact.Identity.SemanticVersion), artifact => artifact.ResolvedStrategy.Execution);
            // Without the rules of a removed strategy its way of entering is unknown, so its saved values stay as they are.
            var outcomes = open.Where(signal => rules.ContainsKey((signal.StrategyId, signal.StrategyVersion))).SelectMany(signal => SignalOutcomes.Calculate(signal,
                candles[signal.Symbol].Where(candle => candle.Day >= signal.Day).OrderBy(candle => candle.Day).ToArray(), now, rules[(signal.StrategyId, signal.StrategyVersion)])).ToArray();
            var added = await store.SaveOutcomesAsync(outcomes, cancellationToken);
            logger.LogInformation("{Added} later prices added for {Count} recorded signals.", added, open.Length);
        }

        doneFor = today;
    }

    // Finished daily candles of the signals' stocks. Candles name class shares with a hyphen, the record with a dot.
    private async Task<ILookup<string, (DateOnly Day, OhlcvBar Bar)>> LoadAsync(TradingFlow.Domain.Backtesting.BacktestRunConfig profile, IReadOnlyCollection<StrategySignal> signals, DateTimeOffset now, DateOnly today,
        CancellationToken cancellationToken)
    {
        var provider = providers.CreateProvider(profile);
        try
        {
            var bars = new List<OhlcvBar>();
            var from = PreparationCalendarAdapter.Utc(signals.Min(signal => signal.Day), TimeOnly.MinValue);
            await foreach (var bar in provider.GetBarsAsync(signals.Select(signal => AlpacaSymbolMapper.ToCanonicalSymbol(signal.Symbol)).Distinct(StringComparer.Ordinal).ToArray(), ["1d"], from, now, cancellationToken)) bars.Add(bar);
            return bars.Select(bar => (bar.Ticker, Day: DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.Timestamp, PreparationCalendarAdapter.Exchange).DateTime), Bar: bar)).Where(item => item.Day < today)
                .ToLookup(item => DeskSources.SameStock(item.Ticker), item => (item.Day, item.Bar), StringComparer.Ordinal);
        }
        finally
        {
            (provider as IDisposable)?.Dispose();
        }
    }
}
