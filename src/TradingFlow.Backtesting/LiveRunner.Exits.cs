using System.Text.Json;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Earnings;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Orders;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Earnings;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Pipeline;
using TradingFlow.Engine.Strategies;
using TradingFlow.Engine.Storage;
using TradingFlow.Data.Catalysts;
using Microsoft.Extensions.Logging;
using TradingFlow.Engine.Execution;

namespace TradingFlow.Backtesting;

// Technical-exit, pre-earnings exit, and bidirectional broker trailing-stop handling (LiveRunner partial split).
public sealed partial class LiveRunner
{
    // Checks the entry's immutable identity when available; older entries recorded the raw YAML identifier.
    internal static bool OwnsTechnicalExit(OrderIntentRecord intent, StrategyDefinition strategy, StrategyArtifactIdentity? authorized)
    {
        var matchesLegacy = intent.StrategyId.Equals(strategy.StrategyId, StringComparison.Ordinal);
        if (authorized is null) return matchesLegacy;
        if (!matchesLegacy && intent.StrategyId != authorized.StrategyId) return false;
        try
        {
            using var request = JsonDocument.Parse(intent.RequestJson);
            if (request.RootElement.TryGetProperty("strategyIdentity", out var identity) && identity.ValueKind != JsonValueKind.Null)
                return identity.Deserialize<StrategyArtifactIdentity>() == authorized;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return matchesLegacy;
        }
        return matchesLegacy;
    }

    // Evaluates technical, time, pre-earnings, and continuous adverse-news reversal exits for a run-owned open long or
    // short position and updates protective broker trailing stops (raising sell stops for longs; lowering buy stops for shorts).
    private async Task<bool> TrySubmitTechnicalExitAsync(
        BacktestRunConfig run,
        StrategyDefinition strategy,
        string ticker,
        IReadOnlyDictionary<string, List<OhlcvBar>> barsByTimeframe,
        IReadOnlyDictionary<string, IReadOnlyList<IndicatorSnapshot>> snapshotsByTimeframe,
        IReadOnlyDictionary<string, List<OhlcvBar>> warmBarsByTimeframe,
        IReadOnlyDictionary<string, List<IndicatorSnapshot>> warmSnapshotsByTimeframe,
        IReadOnlyList<CatalystEvent> catalysts,
        IReadOnlyCollection<ActiveBrokerOrder> openOrders,
        IReadOnlyCollection<BrokerPosition> openPositions,
        IEarningsScheduleLookup? pollEarningsLookup,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? schedules,
        CancellationToken cancellationToken,
        IProgress<string>? progress)
    {
        if (_brokerClient is null ||
            _orderIntents is null ||
            _orderEvents is null ||
            _positionLedger is null ||
            _executionRunContext is null ||
            run.Execution.DryRun ||
            !run.Execution.AllowLiveOrders)
        {
            return false;
        }

        var position = openPositions.FirstOrDefault(x =>
            x.Ticker.Equals(ticker, StringComparison.OrdinalIgnoreCase) &&
            x.Qty != 0m);
        if (position is null)
        {
            return false;
        }

        var isShort = IsShortBrokerPosition(position);

        var ownedPositions = (await _positionLedger.ListCurrentForRunAsync(
                _executionRunContext.RunId,
                cancellationToken))
            .Where(item => item.Position.Symbol.Equals(ticker, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (ownedPositions.Length != 1)
        {
            logger.LogWarning(
                "Technical exit for {Ticker} {StrategyName} requires exactly one run-owned position generation; found {Count}.",
                ticker,
                strategy.StrategyName,
                ownedPositions.Length);
            return false;
        }

        var ownedPosition = ownedPositions[0].Position;
        var entryIntent = await _orderIntents.GetByClientOrderIdAsync(
            ownedPosition.PositionGenerationClientOrderId,
            cancellationToken);
        if (entryIntent is null || !OwnsTechnicalExit(entryIntent, strategy, runtimeStrategies.GetValueOrDefault(strategy)?.Identity))
        {
            logger.LogDebug(
                "Open position for {Ticker} is not owned by strategy {StrategyId}; technical exit evaluation skipped.",
                ticker,
                strategy.StrategyId);
            return false;
        }

        var entryState = await _orderEvents.GetCurrentAsync(entryIntent.ClientOrderId, cancellationToken);
        if (entryState is null || entryState.State is not (OrderState.PartiallyFilled or OrderState.Filled))
        {
            logger.LogWarning(
                "Open position for {Ticker} has no authoritative partial/full entry fill for {ClientOrderId}; technical exit evaluation skipped.",
                ticker,
                entryIntent.ClientOrderId);
            return false;
        }

        if (!barsByTimeframe.TryGetValue(strategy.Execution.Timeframe, out var executionBars) ||
            !snapshotsByTimeframe.TryGetValue(strategy.Execution.Timeframe, out var executionSnapshots) ||
            executionBars.Count == 0 ||
            executionSnapshots.Count == 0)
        {
            logger.LogWarning(
                "Cannot evaluate technical exit for {Ticker} {StrategyName}; execution timeframe {Timeframe} is missing.",
                ticker,
                strategy.StrategyName,
                strategy.Execution.Timeframe);
            return false;
        }

        var entryPrice = position.EntryPrice > 0
            ? position.EntryPrice
            : entryState.FillPrice ?? entryIntent.LimitPrice ?? 0m;
        if (entryPrice <= 0)
        {
            logger.LogWarning(
                "Cannot evaluate technical exit for {Ticker} {StrategyName}; entry price is unavailable.",
                ticker,
                strategy.StrategyName);
            return false;
        }

        var entryTimestamp = entryState.BrokerTimestampUtc ?? entryIntent.CreatedAtUtc;
        var entryIndex = FindFirstBarIndexAtOrAfter(executionBars, entryTimestamp);
        if (entryIndex >= executionBars.Count)
        {
            // Even when filled on the current still-open session bar, honor pre-earnings and continuous adverse-news reversal exits immediately.
            await TrySubmitImmediateProtectionExitAsync(
                run,
                strategy,
                ticker,
                isShort,
                position,
                ownedPosition,
                entryPrice,
                entryTimestamp,
                executionBars,
                executionSnapshots,
                warmBarsByTimeframe,
                warmSnapshotsByTimeframe,
                catalysts,
                pollEarningsLookup,
                schedules,
                cancellationToken,
                progress);
            return true;
        }

        var latestSnapshot = executionSnapshots[^1];
        var fallbackVolatility = strategy.ExitRules.ResolveVolatilityUnit(latestSnapshot) ?? 0m;
        var initialStopLossPrice = entryIntent.StopPrice is > 0m
            ? entryIntent.StopPrice.Value
            : isShort
                ? entryPrice + (fallbackVolatility * strategy.ExitRules.StopAtrMultiple)
                : entryPrice - (fallbackVolatility * strategy.ExitRules.StopAtrMultiple);
        var stopDistance = isShort
            ? initialStopLossPrice - entryPrice
            : entryPrice - initialStopLossPrice;
        if (stopDistance <= 0)
        {
            // Honor pre-earnings and continuous adverse-news reversal exits even for no-stop strategies.
            if (await TrySubmitImmediateProtectionExitAsync(
                run,
                strategy,
                ticker,
                isShort,
                position,
                ownedPosition,
                entryPrice,
                entryTimestamp,
                executionBars,
                executionSnapshots,
                warmBarsByTimeframe,
                warmSnapshotsByTimeframe,
                catalysts,
                pollEarningsLookup,
                schedules,
                cancellationToken,
                progress))
            {
                return true;
            }

            logger.LogWarning(
                "Cannot evaluate technical exit for {Ticker} {StrategyName}; stop distance is invalid. Entry={EntryPrice} Stop={StopLossPrice}",
                ticker,
                strategy.StrategyName,
                entryPrice,
                initialStopLossPrice);
            return false;
        }

        var configuredTakeProfitPrice = ReadDecimalProperty(entryIntent.RequestJson, "takeProfitPrice");
        var takeProfitPrice = configuredTakeProfitPrice is > 0m
            ? configuredTakeProfitPrice.Value
            : isShort
                ? entryPrice - (stopDistance * strategy.ExitRules.TargetRMultiple)
                : entryPrice + (stopDistance * strategy.ExitRules.TargetRMultiple);
        var currentStopLossPrice = initialStopLossPrice;
        var (exitReason, exitPrice, exitSignalTimestamp) = EvaluateOpenPositionExits(
            strategy,
            isShort,
            executionBars,
            executionSnapshots,
            entryIndex,
            entryTimestamp,
            entryPrice,
            initialStopLossPrice,
            takeProfitPrice,
            stopDistance,
            ref currentStopLossPrice);

        if (exitReason is null &&
            TryGetLivePreEarningsExitReason(strategy, ticker, pollEarningsLookup, schedules) is { } preEarningsReason)
        {
            exitReason = preEarningsReason;
            exitPrice = executionBars[^1].Close;
            exitSignalTimestamp = _timeProvider.GetUtcNow();
        }

        if (exitReason is null && strategy.ExitRules.ExitOnAdverseNewsReversal)
        {
            var nowUtc = _timeProvider.GetUtcNow();
            if (ResolveContinuousLivePrice(warmBarsByTimeframe, position, strategy.Execution.Timeframe, nowUtc, entryTimestamp) is { } continuousLivePrice &&
                TryGetLiveAdverseNewsReversalExitReason(
                    run,
                    strategy,
                    ticker,
                    isShort,
                    entryPrice,
                    entryTimestamp,
                    continuousLivePrice,
                    executionBars,
                    executionSnapshots,
                    warmSnapshotsByTimeframe,
                    catalysts) is { } adverseNewsReason)
            {
                exitReason = adverseNewsReason;
                exitPrice = continuousLivePrice;
                exitSignalTimestamp = nowUtc;
            }
        }

        if (exitReason is null)
        {
            await TryUpdateBrokerTrailingStopAsync(
                strategy,
                ticker,
                isShort,
                ownedPosition.PositionGenerationEventId,
                openOrders,
                initialStopLossPrice,
                currentStopLossPrice,
                cancellationToken,
                progress);

            return false;
        }

        return await SubmitConfirmedLiveExitAsync(
            run,
            strategy,
            ticker,
            isShort,
            position,
            ownedPosition,
            entryPrice,
            exitReason,
            exitPrice,
            exitSignalTimestamp,
            cancellationToken,
            progress);
    }

    // Walks completed execution bars since entry for either a long or short open position, updating the trailing stop
    // watermark and returning the first triggered stop, target, technical, or time exit.
    private (string? ExitReason, decimal? ExitPrice, DateTimeOffset SignalTimestamp) EvaluateOpenPositionExits(
        StrategyDefinition strategy,
        bool isShort,
        IReadOnlyList<OhlcvBar> executionBars,
        IReadOnlyList<IndicatorSnapshot> executionSnapshots,
        int entryIndex,
        DateTimeOffset entryTimestamp,
        decimal entryPrice,
        decimal initialStopLossPrice,
        decimal takeProfitPrice,
        decimal stopDistance,
        ref decimal currentStopLossPrice)
    {
        var exitStartIndex = TimeframeParser.IsDailyOrHigher(strategy.Execution.Timeframe) ||
            !strategy.ExitRules.AllowSameBarStopTarget
            ? entryIndex + 1
            : entryIndex;

        if (isShort)
        {
            var lowestLowSinceEntry = entryPrice;
            for (var index = exitStartIndex; index < executionBars.Count; index++)
            {
                var bar = executionBars[index];
                var snapshot = executionSnapshots[index];
                var previousSnapshot = index > 0 ? executionSnapshots[index - 1] : null;
                currentStopLossPrice = _technicalExecutionEngine.CalculateEffectiveShortStopLoss(
                    strategy,
                    snapshot,
                    entryPrice,
                    stopDistance,
                    initialStopLossPrice,
                    currentStopLossPrice,
                    lowestLowSinceEntry);

                if (strategy.ExitRules.HasProtectiveStop && bar.High >= currentStopLossPrice)
                {
                    var stopReason = currentStopLossPrice < initialStopLossPrice ? "trailing_stop" : "stop_loss";
                    return (stopReason, currentStopLossPrice, bar.Timestamp);
                }

                if (strategy.ExitRules.HasProfitTarget && bar.Low <= takeProfitPrice)
                {
                    return ("take_profit", takeProfitPrice, bar.Timestamp);
                }

                var shortReason = TechnicalExecutionEngine.GetShortTechnicalOrTimeExitReason(
                    strategy,
                    snapshot,
                    index - entryIndex,
                    bar.Timestamp,
                    entryTimestamp,
                    previousSnapshot);
                if (shortReason is not null)
                {
                    return (shortReason, bar.Close, bar.Timestamp);
                }

                lowestLowSinceEntry = Math.Min(lowestLowSinceEntry, bar.Low);
            }

            return (null, null, DateTimeOffset.UtcNow);
        }

        var highestHighSinceEntry = entryPrice;
        for (var index = exitStartIndex; index < executionBars.Count; index++)
        {
            var exitPriceLogTrend = TechnicalExecutionEngine.ComputeLogTrend(
                executionBars,
                index,
                strategy.ExitRules.ExitLogPriceLookbackBars,
                x => x.Close,
                addOne: false);
            var exitVolumeLogTrend = TechnicalExecutionEngine.ComputeLogTrend(
                executionBars,
                index,
                strategy.ExitRules.ExitLogVolumeLookbackBars,
                x => x.Volume,
                addOne: true);
            if (_technicalExecutionEngine.ShouldExitLongOnConfirmedVwapFailure(
                strategy,
                executionSnapshots,
                index,
                entryIndex,
                entryPrice,
                stopDistance,
                Math.Max(highestHighSinceEntry, executionBars[index].High),
                index - entryIndex))
            {
                return ("confirmed_vwap_failure", executionBars[index].Close, executionBars[index].Timestamp);
            }

            var (candidateExitPrice, candidateExitReason) = _technicalExecutionEngine.EvaluateBarForExit(
                strategy,
                executionBars[index],
                executionSnapshots[index],
                entryPrice,
                initialStopLossPrice,
                takeProfitPrice,
                entryTimestamp,
                stopDistance,
                index - entryIndex,
                ref currentStopLossPrice,
                ref highestHighSinceEntry,
                exitPriceLogTrend?.Slope,
                exitVolumeLogTrend?.Slope,
                index > 0 ? executionSnapshots[index - 1] : null);

            if (candidateExitReason is not null)
            {
                return (candidateExitReason, candidateExitPrice, executionBars[index].Timestamp);
            }
        }

        return (null, null, DateTimeOffset.UtcNow);
    }

    // Evaluates exit_before_earnings_close for an open live/paper position using immediate-exit timing (fillAtNextOpen = false)
    // against the per-poll prefetched earnings lookup. Logs errors without throwing so unrelated technical exits still run.
    private string? TryGetLivePreEarningsExitReason(
        StrategyDefinition strategy,
        string ticker,
        IEarningsScheduleLookup? pollEarningsLookup,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? schedules)
    {
        if (!strategy.ExitRules.ExitBeforeEarningsClose)
        {
            return null;
        }

        if (pollEarningsLookup is UnavailableEarningsScheduleLookup)
        {
            return null;
        }

        if (pollEarningsLookup is null)
        {
            logger.LogError(
                "Earnings schedule lookup is unavailable while evaluating exit_before_earnings_close for open position {Ticker} {StrategyName}.",
                ticker,
                strategy.StrategyName);
            return null;
        }

        try
        {
            var nowUtc = _timeProvider.GetUtcNow().ToUniversalTime();
            var decisionDate = EarningsProximityCalculator.ResolveExchangeDate(nowUtc, strategy.Session.ExchangeTimezone);
            var lookupEndDate = EarningsProximityCalculator.ResolveLookupEndDate(
                decisionDate,
                excludeDaysBeforeEarnings: null,
                exitBeforeEarningsClose: true);
            var events = pollEarningsLookup.GetKnownUpcomingEarnings(ticker, nowUtc, decisionDate, lookupEndDate);
            return TechnicalExecutionEngine.GetPreEarningsExitReason(
                strategy,
                decisionDate,
                nowUtc,
                events,
                fillAtNextOpen: false,
                schedules);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Earnings schedule lookup failed while evaluating exit_before_earnings_close for open position {Ticker} {StrategyName}.",
                ticker,
                strategy.StrategyName);
            return null;
        }
    }

    // Shared helper evaluating immediate pre-earnings and continuous adverse-news reversal exits for same-day and no-stop positions.
    private async Task<bool> TrySubmitImmediateProtectionExitAsync(
        BacktestRunConfig run,
        StrategyDefinition strategy,
        string ticker,
        bool isShort,
        BrokerPosition position,
        PositionLedgerSnapshot ownedPosition,
        decimal entryPrice,
        DateTimeOffset entryTimestamp,
        IReadOnlyList<OhlcvBar> executionBars,
        IReadOnlyList<IndicatorSnapshot> executionSnapshots,
        IReadOnlyDictionary<string, List<OhlcvBar>> warmBarsByTimeframe,
        IReadOnlyDictionary<string, List<IndicatorSnapshot>> warmSnapshotsByTimeframe,
        IReadOnlyList<CatalystEvent> catalysts,
        IEarningsScheduleLookup? pollEarningsLookup,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? schedules,
        CancellationToken cancellationToken,
        IProgress<string>? progress)
    {
        var nowUtc = _timeProvider.GetUtcNow();
        var livePrice = ResolveContinuousLivePrice(warmBarsByTimeframe, position, strategy.Execution.Timeframe, nowUtc, entryTimestamp);
        var exitReason = TryGetLivePreEarningsExitReason(strategy, ticker, pollEarningsLookup, schedules);
        if (exitReason is null && livePrice is { } freshPrice)
        {
            exitReason = TryGetLiveAdverseNewsReversalExitReason(
                run,
                strategy,
                ticker,
                isShort,
                entryPrice,
                entryTimestamp,
                freshPrice,
                executionBars,
                executionSnapshots,
                warmSnapshotsByTimeframe,
                catalysts);
        }

        if (exitReason is null)
        {
            return false;
        }

        var markPrice = livePrice ?? (position.CurrentPrice > 0m ? position.CurrentPrice : executionBars[^1].Close);
        return await SubmitConfirmedLiveExitAsync(
            run,
            strategy,
            ticker,
            isShort,
            position,
            ownedPosition,
            entryPrice,
            exitReason,
            markPrice,
            nowUtc,
            cancellationToken,
            progress);
    }

    // Evaluates continuous adverse-news + confirmed price reversal exit on every live/paper poll cycle using the
    // shared TechnicalExecutionEngine predicate. Fails safe (keeps broker bracket stop active) when news is unavailable.
    private string? TryGetLiveAdverseNewsReversalExitReason(
        BacktestRunConfig run,
        StrategyDefinition strategy,
        string ticker,
        bool isShort,
        decimal entryPrice,
        DateTimeOffset entryTimestamp,
        decimal currentLivePrice,
        IReadOnlyList<OhlcvBar> completedExecutionBars,
        IReadOnlyList<IndicatorSnapshot> completedExecutionSnapshots,
        IReadOnlyDictionary<string, List<IndicatorSnapshot>> warmSnapshotsByTimeframe,
        IReadOnlyList<CatalystEvent> catalysts)
    {
        if (!strategy.ExitRules.ExitOnAdverseNewsReversal)
        {
            return null;
        }

        if (!run.News.Enabled && catalystProvider is null)
        {
            logger.LogWarning(
                "Strategy {StrategyName} enables exit_on_adverse_news_reversal for open position {Ticker}, but no catalyst provider is configured; keeping protective bracket stop active.",
                strategy.StrategyName,
                ticker);
            return null;
        }

        if (catalysts.Count == 0)
        {
            return null;
        }

        var nowUtc = _timeProvider.GetUtcNow();
        var isDailyOrHigher = TimeframeParser.IsDailyOrHigher(strategy.Execution.Timeframe);
        OhlcvBar? priorBar = null;
        if (completedExecutionBars.Count > 0)
        {
            var latestCompleted = completedExecutionBars[^1];
            if (isDailyOrHigher)
            {
                var sameExchangeDay = EarningsProximityCalculator.ResolveExchangeDate(latestCompleted.Timestamp, strategy.Session.ExchangeTimezone)
                    == EarningsProximityCalculator.ResolveExchangeDate(nowUtc, strategy.Session.ExchangeTimezone);
                priorBar = sameExchangeDay && completedExecutionBars.Count >= 2
                    ? completedExecutionBars[^2]
                    : sameExchangeDay
                        ? null
                        : latestCompleted;
            }
            else
            {
                priorBar = latestCompleted;
            }
        }

        var sessionVwap = ResolveLiveSessionVwap(
            strategy,
            isDailyOrHigher,
            nowUtc,
            completedExecutionSnapshots,
            warmSnapshotsByTimeframe);
        return TechnicalExecutionEngine.GetAdverseNewsReversalExitReason(
            strategy,
            isShort,
            entryPrice,
            entryTimestamp,
            currentLivePrice,
            priorBar?.Low,
            priorBar?.High,
            sessionVwap,
            nowUtc,
            catalysts,
            receiptDelayMinutes: strategy.EntryRules.CatalystReceiptDelayMinutes ?? 0,
            ignoreObservedReceiptForHistoricalResearch: false);
    }

    // Resolves today's session VWAP for continuous live news-reversal confirmation: on daily strategies uses today's warm
    // intraday (1m/5m/15m) VWAP rather than yesterday's stale completed daily VWAP.
    private static decimal? ResolveLiveSessionVwap(
        StrategyDefinition strategy,
        bool isDailyOrHigher,
        DateTimeOffset nowUtc,
        IReadOnlyList<IndicatorSnapshot> completedExecutionSnapshots,
        IReadOnlyDictionary<string, List<IndicatorSnapshot>> warmSnapshotsByTimeframe)
    {
        if (!isDailyOrHigher)
        {
            return completedExecutionSnapshots.Count > 0 ? completedExecutionSnapshots[^1].Vwap : null;
        }

        var todayExchange = EarningsProximityCalculator.ResolveExchangeDate(nowUtc, strategy.Session.ExchangeTimezone);
        string[] intradayOrder = ["1m", "5m", "15m"];
        foreach (var tf in intradayOrder)
        {
            if (warmSnapshotsByTimeframe.TryGetValue(tf, out var snaps) && snaps.Count > 0)
            {
                var latest = snaps[^1];
                if (latest.Vwap is > 0m &&
                    EarningsProximityCalculator.ResolveExchangeDate(latest.Timestamp, strategy.Session.ExchangeTimezone) == todayExchange)
                {
                    return latest.Vwap;
                }
            }
        }

        return null;
    }

    // Resolves a fresh post-entry real-time mark price for continuous open-position monitoring: prefers a recent warm
    // intraday bar (1m/5m/15m within 30 minutes of nowUtc), then the broker position's live CurrentPrice, then a warm
    // execution bar newer than entryTimestampUtc. Returns null if only stale pre-entry bars exist so yesterday's close
    // can never trigger a false adverse-news exit.
    internal static decimal? ResolveContinuousLivePrice(
        IReadOnlyDictionary<string, List<OhlcvBar>> warmBarsByTimeframe,
        BrokerPosition position,
        string executionTimeframe,
        DateTimeOffset nowUtc,
        DateTimeOffset entryTimestampUtc)
    {
        var freshCutoffUtc = nowUtc.ToUniversalTime().AddMinutes(-30);
        string[] intradayOrder = ["1m", "5m", "15m"];
        foreach (var tf in intradayOrder)
        {
            if (warmBarsByTimeframe.TryGetValue(tf, out var bars) && bars.Count > 0)
            {
                var latest = bars[^1];
                var barEndUtc = latest.Timestamp.Add(TimeframeParser.Parse(tf)).ToUniversalTime();
                if (latest.Close > 0m && barEndUtc >= freshCutoffUtc && barEndUtc > entryTimestampUtc.ToUniversalTime())
                {
                    return latest.Close;
                }
            }
        }

        if (position.CurrentPrice > 0m)
        {
            return position.CurrentPrice;
        }

        if (warmBarsByTimeframe.TryGetValue(executionTimeframe, out var execBars) && execBars.Count > 0)
        {
            var latest = execBars[^1];
            var barEndUtc = latest.Timestamp.Add(TimeframeParser.Parse(executionTimeframe)).ToUniversalTime();
            if (latest.Close > 0m && barEndUtc > entryTimestampUtc.ToUniversalTime())
            {
                return latest.Close;
            }
        }

        return null;
    }

    // Resolves the latest warm market close price and bar end timestamp from the finest available live timeframe
    // (1m -> 5m -> 15m -> 1h -> execution TF) so opening-gap entry guards verify observation freshness against the trigger bar.
    internal static (decimal Price, DateTimeOffset TimestampUtc)? ResolveLatestWarmMarketObservation(
        IReadOnlyDictionary<string, List<OhlcvBar>> warmBarsByTimeframe,
        string executionTimeframe)
    {
        string[] preferenceOrder = ["1m", "5m", "15m", "1h", executionTimeframe];
        foreach (var tf in preferenceOrder)
        {
            if (warmBarsByTimeframe.TryGetValue(tf, out var bars) && bars.Count > 0 && bars[^1].Close > 0m)
            {
                var latest = bars[^1];
                var barEndUtc = latest.Timestamp.Add(TimeframeParser.Parse(tf)).ToUniversalTime();
                return (latest.Close, barEndUtc);
            }
        }

        return null;
    }

    // Confirms the live broker position is still open in the same direction, submits the durable position exit command,
    // and records execution and decision audit entries.
    private async Task<bool> SubmitConfirmedLiveExitAsync(
        BacktestRunConfig run,
        StrategyDefinition strategy,
        string ticker,
        bool isShort,
        BrokerPosition position,
        PositionLedgerSnapshot ownedPosition,
        decimal entryPrice,
        string exitReason,
        decimal? exitPrice,
        DateTimeOffset exitSignalTimestamp,
        CancellationToken cancellationToken,
        IProgress<string>? progress)
    {
        logger.LogInformation(
            "Technical exit triggered for {Ticker} {StrategyName}. Reason={ExitReason} SignalTime={SignalTime} EstimatedExitPrice={ExitPrice}",
            ticker,
            strategy.StrategyName,
            exitReason,
            exitSignalTimestamp,
            exitPrice);
        progress?.Report($"Technical exit triggered for {ticker}: {exitReason}. Closing broker position...");

        if (_orderSubmissionService is null || _executionRunContext is null)
        {
            throw new InvalidOperationException(
                "Technical exits require the durable order command service and execution run context.");
        }

        var refreshedPosition = (await _brokerClient!.GetOpenPositionsAsync(cancellationToken))
            .FirstOrDefault(candidate =>
                candidate.Ticker.Equals(ticker, StringComparison.OrdinalIgnoreCase) &&
                candidate.Qty != 0m &&
                IsShortBrokerPosition(candidate) == isShort);
        if (refreshedPosition is null)
        {
            logger.LogInformation(
                "Technical exit for {Ticker} did not submit because the broker position is flat.",
                ticker);
            progress?.Report($"{ticker} is flat; no additional exit was submitted.");
            return true;
        }

        var closeQuantity = Math.Min(
            Math.Abs(ownedPosition.Quantity),
            Math.Abs(refreshedPosition.Qty));
        var submittedAtUtc = _timeProvider.GetUtcNow().ToUniversalTime();
        OrderSubmissionResult exitSubmission;
        try
        {
            exitSubmission = await _orderSubmissionService.SubmitPositionExitAsync(
                new PositionExitSubmission(
                    _executionRunContext,
                    ticker,
                    closeQuantity,
                    exitReason,
                    submittedAtUtc,
                    run.Execution.AllowExtendedHoursTrading),
                _brokerClient,
                cancellationToken);
        }
        catch (PositionExitNoLongerRequiredException)
        {
            progress?.Report($"{ticker} became flat while its owned protection was being resolved.");
            return true;
        }
        _auditor.LogEvent(
            ticker,
            strategy.StrategyName,
            submittedAtUtc,
            ExecutionState.ExitSubmitted,
            $"Technical exit submitted: {exitReason}");
        if (_auditRepo is not null)
        {
            await _auditRepo.SaveAuditAsync(new TradingFlow.Domain.Audit.DecisionAuditRecord
            {
                RunName = run.RunName,
                Ticker = ticker,
                StrategyName = strategy.StrategyName,
                Timestamp = DateTimeOffset.UtcNow,
                Decision = "ExitSubmitted",
                RejectionReason = exitReason,
                SignalJson = JsonSerializer.Serialize(new
                {
                    ticker,
                    strategy = strategy.StrategyName,
                    exitReason,
                    exitSubmission.IntentId,
                    exitSubmission.ClientOrderId,
                    exitSubmission.BrokerOrderId,
                    exitSignalTimestamp,
                    estimatedExitPrice = exitPrice,
                    entryPrice,
                    currentPrice = position.CurrentPrice,
                    unrealizedPl = position.UnrealizedPl
                })
            }, cancellationToken);
        }

        progress?.Report($"Submitted technical exit for {ticker}: {exitReason}.");
        return true;
    }

    // Updates run-owned protective broker stop legs when ATR/MTR trailing stop tightens beyond $0.01:
    // raises sell stops for long positions and lowers buy stops for short positions, never loosening past initialStopLossPrice.
    private async Task TryUpdateBrokerTrailingStopAsync(
        StrategyDefinition strategy,
        string ticker,
        bool isShort,
        long positionGenerationEventId,
        IReadOnlyCollection<ActiveBrokerOrder> openOrders,
        decimal initialStopLossPrice,
        decimal calculatedStopLossPrice,
        CancellationToken cancellationToken,
        IProgress<string>? progress)
    {
        var tightenedFromInitial = isShort
            ? calculatedStopLossPrice < initialStopLossPrice
            : calculatedStopLossPrice > initialStopLossPrice;
        if (_brokerClient is null ||
            _orderIntents is null ||
            !strategy.ExitRules.EnableAtrTrailingStop ||
            calculatedStopLossPrice <= 0m ||
            !tightenedFromInitial ||
            positionGenerationEventId <= 0)
        {
            return;
        }

        var expectedStopSide = isShort ? "buy" : "sell";
        var candidateStopOrders = openOrders
            .Where(order =>
                order.Ticker.Equals(ticker, StringComparison.OrdinalIgnoreCase) &&
                order.Side.Equals(expectedStopSide, StringComparison.OrdinalIgnoreCase) &&
                order.OrderType is "stop" or "stop_limit" &&
                order.StopPrice is not null &&
                (isShort
                    ? calculatedStopLossPrice < order.StopPrice.Value - 0.01m
                    : calculatedStopLossPrice > order.StopPrice.Value + 0.01m))
            .OrderByDescending(order => order.CreatedAt)
            .ToArray();
        if (candidateStopOrders.Length == 0)
        {
            return;
        }

        var stopOrders = new List<ActiveBrokerOrder>();
        foreach (var candidate in candidateStopOrders)
        {
            var owner = await _orderIntents.GetByClientOrderIdAsync(
                candidate.ParentClientOrderId ?? candidate.ClientOrderId,
                cancellationToken);
            if (owner is not null &&
                owner.Kind == OrderIntentKind.ProtectiveStop &&
                owner.PositionGenerationEventId == positionGenerationEventId)
            {
                stopOrders.Add(candidate);
            }
        }
        if (stopOrders.Count == 0)
        {
            return;
        }

        if (_orderSubmissionService is null)
        {
            throw new InvalidOperationException(
                "Trailing-stop replacement requires the common order command service.");
        }

        var replacementReason = isShort ? "atr_trailing_stop_lower" : "atr_trailing_stop_raise";
        foreach (var stopOrder in stopOrders)
        {
            await _orderSubmissionService.ReplaceProtectiveStopAsync(
                new ProtectiveStopReplacementSubmission(
                    stopOrder.ParentClientOrderId ?? stopOrder.ClientOrderId,
                    stopOrder.OrderId,
                    ticker,
                    calculatedStopLossPrice,
                    replacementReason,
                    _timeProvider.GetUtcNow().ToUniversalTime()),
                _brokerClient,
                cancellationToken);
        }

        var actionVerb = isShort ? "Lowered" : "Raised";
        logger.LogInformation(
            "{ActionVerb} {StopCount} trailing stop tranche(s) for {Ticker} {StrategyName}. NewStop={StopLossPrice}",
            actionVerb,
            stopOrders.Count,
            ticker,
            strategy.StrategyName,
            calculatedStopLossPrice);
        progress?.Report($"{actionVerb} trailing stop for {ticker} to {calculatedStopLossPrice:0.00}.");
    }

    // Resolves short broker position direction from explicit Side or signed Qty.
    private static bool IsShortBrokerPosition(BrokerPosition position) =>
        position.Side.Equals("short", StringComparison.OrdinalIgnoreCase) || position.Qty < 0m;

    private static decimal? ReadDecimalProperty(string json, string propertyName)
    {
        if (String.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty(propertyName, out var property) &&
               property.TryGetDecimal(out var value)
            ? value
            : null;
    }
}
