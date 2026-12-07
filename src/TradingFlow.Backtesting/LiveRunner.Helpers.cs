using System.Text.Json;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Orders;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Pipeline;
using TradingFlow.Engine.Risk;
using TradingFlow.Engine.Strategies;
using TradingFlow.Engine.Storage;
using TradingFlow.Data.Catalysts;
using Microsoft.Extensions.Logging;
using TradingFlow.Engine.Execution;

namespace TradingFlow.Backtesting;

// Pipeline-failure audits + small helpers (LiveRunner partial split).
public sealed partial class LiveRunner
{
    private static TimeSpan ResolveIterationInterval(TimeSpan? configured)
    {
        var interval = configured ?? TimeSpan.FromMinutes(1);
        return interval > TimeSpan.Zero
            ? interval
            : throw new ArgumentOutOfRangeException(
                nameof(configured),
                configured,
                "LiveRunner iteration interval must be positive.");
    }

    // Keep empty/unusable market evidence distinct from ticker infrastructure exceptions.
    // An audit write error is logged separately and never halts another ticker's exits.
    private async Task SaveTickerPipelineAuditsAsync(
        BacktestRunConfig run,
        IReadOnlyCollection<StrategyDefinition> strategies,
        string ticker,
        string reason,
        bool marketEvidenceUnavailable,
        CancellationToken cancellationToken)
    {
        if (_auditRepo is null)
        {
            return;
        }

        var timestamp = _timeProvider.GetUtcNow();
        var signalJson = JsonSerializer.Serialize(new { ticker, reason, timestamp });
        try
        {
            foreach (var strategy in strategies)
            {
                await _auditRepo.SaveAuditAsync(new TradingFlow.Domain.Audit.DecisionAuditRecord
                {
                    RunName = run.RunName,
                    Ticker = ticker,
                    StrategyName = strategy.StrategyName,
                    Timestamp = timestamp,
                    Decision = marketEvidenceUnavailable ? "Skipped" : "Failed",
                    RejectionReason = marketEvidenceUnavailable ? reason : $"ticker_pipeline_failed ({reason})",
                    SignalJson = signalJson
                }, cancellationToken);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Could not save market pipeline audit for {RunName} {Ticker}.", run.RunName, ticker);
        }
    }

    private static StrategyDefinition[] ApplyRunSessionPolicy(BacktestRunConfig run, IReadOnlyCollection<StrategyDefinition> strategies)
    {
        _ = run;
        return strategies.ToArray();
    }

    // Unions configured run intervals with every timeframe required by the selected strategies.
    private static string[] ResolveRequiredTimeframes(BacktestRunConfig run, IReadOnlyCollection<StrategyDefinition> strategies)
    {
        var required = new HashSet<string>(run.Intervals.Where(x => !String.IsNullOrWhiteSpace(x)), StringComparer.OrdinalIgnoreCase);
        foreach (var strategy in strategies)
        {
            foreach (var timeframe in StrategyDecisionRequestAssembler.ResolveRequiredTimeframes(strategy))
            {
                required.Add(timeframe);
            }
        }

        return required.ToArray();
    }

    private static int FindFirstBarIndexAtOrAfter(IReadOnlyList<OhlcvBar> bars, DateTimeOffset timestamp)
    {
        for (var index = 0; index < bars.Count; index++)
        {
            if (bars[index].Timestamp >= timestamp)
            {
                return index;
            }
        }

        return bars.Count;
    }

    private static TimeSpan ParseTimeframe(string timeframe) => TimeframeParser.Parse(timeframe);

    private static string FormatLocalTime(DateTimeOffset timestamp)
    {
        try
        {
            var timezone = TimeZoneInfo.FindSystemTimeZoneById("Central Europe Standard Time");
            return TimeZoneInfo.ConvertTime(timestamp, timezone).ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        }
        catch
        {
            return timestamp.LocalDateTime.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static string ResolveExchangeTimezone(IReadOnlyCollection<StrategyDefinition> strategies)
    {
        return strategies
            .Select(strategy => strategy.Session.ExchangeTimezone)
            .FirstOrDefault(timezone => !String.IsNullOrWhiteSpace(timezone))
            ?? "America/New_York";
    }

    private static CandleStoreContext CreateCandleStoreContext(BacktestRunConfig run)
    {
        return new CandleStoreContext(
            String.IsNullOrWhiteSpace(run.Mode) ? "paper" : run.Mode,
            run.RunName,
            run.Provider);
    }

    private static bool IsEntryExposureOrder(ActiveBrokerOrder order)
    {
        return ClientOrderIdFactory.IsBindingFormat(order.ClientOrderId) &&
               !ClientOrderIdFactory.IsBindingFormat(order.ParentClientOrderId) &&
               IsOpenBrokerStatus(order.Status);
    }

    private static bool AllowsLong(StrategyDefinition strategy)
    {
        return strategy.Direction.Equals("long", StringComparison.OrdinalIgnoreCase) ||
            strategy.Direction.Equals("long_short", StringComparison.OrdinalIgnoreCase) ||
            strategy.Direction.Equals("both", StringComparison.OrdinalIgnoreCase);
    }

    private static bool AllowsShort(StrategyDefinition strategy)
    {
        return strategy.EntryRules.EnableShort &&
            (strategy.Direction.Equals("short", StringComparison.OrdinalIgnoreCase) ||
             strategy.Direction.Equals("long_short", StringComparison.OrdinalIgnoreCase) ||
             strategy.Direction.Equals("both", StringComparison.OrdinalIgnoreCase));
    }

    private static string ChoosePrimaryRejection(string longRejection, string shortRejection)
    {
        if (!longRejection.StartsWith("direction_", StringComparison.OrdinalIgnoreCase))
        {
            return longRejection;
        }

        if (!shortRejection.StartsWith("direction_", StringComparison.OrdinalIgnoreCase))
        {
            return shortRejection;
        }

        return longRejection;
    }

    private static bool IsOpenExposurePosition(BrokerPosition position)
    {
        return position.Qty != 0;
    }

    private static bool IsOpenBrokerStatus(string status)
    {
        return status.Equals("new", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("accepted", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("pending_new", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("accepted_for_bidding", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("partially_filled", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("pending_cancel", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("pending_replace", StringComparison.OrdinalIgnoreCase);
    }

    private static int ResolveWorkerCount(int configuredWorkerCount)
    {
        if (configuredWorkerCount > 0)
        {
            return configuredWorkerCount;
        }

        return Math.Max(1, Environment.ProcessorCount - 1);
    }

    // Returns true when an explicit broker position_intent identifies a position-closing order.
    private static bool IsClosingPositionIntent(string? positionIntent) =>
        !String.IsNullOrWhiteSpace(positionIntent) &&
        (positionIntent.Trim().Equals("buy_to_close", StringComparison.OrdinalIgnoreCase) ||
         positionIntent.Trim().Equals("sell_to_close", StringComparison.OrdinalIgnoreCase));

    // Determines whether a broker order or fill represents a new position entry rather than a closing order.
    // Respects explicit broker PositionIntent when present; falls back to buy-side entries when intent is absent.
    internal static bool IsOpeningEntryIntent(string side, string? positionIntent)
    {
        if (!String.IsNullOrWhiteSpace(positionIntent))
        {
            var intent = positionIntent.Trim();
            if (intent.Equals("buy_to_close", StringComparison.OrdinalIgnoreCase) ||
                intent.Equals("sell_to_close", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (intent.Equals("buy_to_open", StringComparison.OrdinalIgnoreCase) ||
                intent.Equals("sell_to_open", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return side.Equals("buy", StringComparison.OrdinalIgnoreCase);
    }

    // Checks whether an active broker order represents an opening entry order counted against a session's new-entry cap.
    internal static bool IsSessionEntryBrokerOrder(ActiveBrokerOrder order) =>
        IsOpeningEntryIntent(order.Side, order.PositionIntent) &&
        String.IsNullOrWhiteSpace(order.ParentClientOrderId) &&
        IsOpenBrokerStatus(order.Status);

    // Estimates remaining unexecuted notional across open opening entry orders so uninvested equity cannot double-spend
    // pending orders. Any opening order with remaining quantity but no limit/stop/fill/prepared price is recorded in
    // UnpriceableTickers so CashReservePct fails closed instead of assuming $0 notional.
    internal static PendingOpenEntryNotionalEstimate ComputePendingOpenBuyNotional(
        IReadOnlyCollection<ActiveBrokerOrder> openOrders,
        IReadOnlyDictionary<string, decimal> latestPricesByTicker)
    {
        var total = 0m;
        HashSet<string>? unpriceableTickers = null;
        foreach (var order in openOrders)
        {
            if (!IsOpenBrokerStatus(order.Status) ||
                !IsOpeningEntryIntent(order.Side, order.PositionIntent) ||
                !String.IsNullOrWhiteSpace(order.ParentClientOrderId))
            {
                continue;
            }

            var remainingQty = Math.Max(0m, (order.Qty ?? 0m) - order.FilledQuantity);
            if (remainingQty <= 0m)
            {
                continue;
            }

            var estimatedPrice = order.LimitPrice
                ?? order.StopPrice
                ?? order.FilledAveragePrice
                ?? (latestPricesByTicker.TryGetValue(order.Ticker, out var latest) && latest > 0m ? latest : 0m);
            if (estimatedPrice > 0m)
            {
                total += remainingQty * estimatedPrice;
            }
            else
            {
                unpriceableTickers ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                unpriceableTickers.Add(order.Ticker.Trim().ToUpperInvariant());
            }
        }

        return new PendingOpenEntryNotionalEstimate(
            total,
            unpriceableTickers is null
                ? Array.Empty<string>()
                : unpriceableTickers.OrderBy(static symbol => symbol, StringComparer.Ordinal).ToArray());
    }

    // Estimated pending opening order notional plus any tickers whose open opening orders lacked a usable price.
    internal sealed record PendingOpenEntryNotionalEstimate(
        decimal TotalNotional,
        IReadOnlyList<string> UnpriceableTickers);

    // Builds a per-ticker latest close price map from prepared market states to price pending open market buy orders.
    private static Dictionary<string, decimal> ExtractLatestPricesByTicker(
        IReadOnlyDictionary<string, TickerMarketState> preparedStates)
    {
        var prices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var (ticker, state) in preparedStates)
        {
            decimal? latestPrice = null;
            if (state.BarsByTimeframe.TryGetValue("1d", out var dailyBars) && dailyBars.Count > 0)
            {
                latestPrice = dailyBars[^1].Close;
            }
            else
            {
                var latestBar = state.BarsByTimeframe.Values
                    .Where(series => series.Count > 0)
                    .Select(series => series[^1])
                    .OrderByDescending(bar => bar.Timestamp)
                    .FirstOrDefault();
                latestPrice = latestBar?.Close;
            }

            if (latestPrice is > 0m)
            {
                prices[ticker] = latestPrice.Value;
            }
        }

        return prices;
    }

    // Validates portfolio-level cash reserve, per-session entry cap, and gross-exposure compatibility before starting live/paper polling.
    private static void ValidateLivePortfolioControls(PortfolioConfig portfolio) => portfolio.ValidateControls();

    // Thread-safe per-New-York-session counter combining observed broker entries and in-flight/submitted entries from this runner.
    internal sealed class LiveSessionEntryQuota
    {
        private readonly object gate = new();
        private DateOnly? trackedDate;
        private bool syncConfirmed = true;
        private string? syncUnavailableReason;
        private readonly HashSet<string> observedBrokerOrderKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string?> localReservations = new(StringComparer.OrdinalIgnoreCase);

        // Exposes the currently tracked New York session date for rollover verification.
        internal DateOnly? TrackedDate
        {
            get
            {
                lock (gate)
                {
                    return trackedDate;
                }
            }
        }

        // Exposes the current distinct entry count for diagnostics and tests.
        internal int CurrentEntryCount
        {
            get
            {
                lock (gate)
                {
                    return CountLocked();
                }
            }
        }

        // Advances tracking forward on New York date rollover and records broker-observed opening entries for that session.
        // Backwards session dates are ignored so late workers can never regress or clear newer-day state.
        public void SyncBrokerEntries(DateOnly sessionDate, IEnumerable<string> brokerOrderKeys)
        {
            lock (gate)
            {
                if (trackedDate is { } current && sessionDate < current)
                {
                    return;
                }

                EnsureDateLocked(sessionDate);
                observedBrokerOrderKeys.Clear();
                foreach (var key in brokerOrderKeys)
                {
                    if (!String.IsNullOrWhiteSpace(key))
                    {
                        observedBrokerOrderKeys.Add(key.Trim());
                    }
                }

                syncConfirmed = true;
                syncUnavailableReason = null;
            }
        }

        // Marks fill-history synchronization degraded for the current poll without clearing observedBrokerOrderKeys.
        public void MarkSyncUnavailable(DateOnly sessionDate, string reason)
        {
            lock (gate)
            {
                if (trackedDate is { } current && sessionDate < current)
                {
                    return;
                }

                EnsureDateLocked(sessionDate);
                syncConfirmed = false;
                syncUnavailableReason = String.IsNullOrWhiteSpace(reason) ? "fill_history_unavailable" : reason.Trim();
            }
        }

        // Reports whether broker fill-history sync is confirmed for sessionDate; fails closed on degraded or stale dates.
        public bool IsSyncConfirmed(DateOnly sessionDate, out string? unavailableReason)
        {
            lock (gate)
            {
                if (trackedDate is { } current && sessionDate < current)
                {
                    unavailableReason = $"stale_session_date ({sessionDate:yyyy-MM-dd} < {current:yyyy-MM-dd})";
                    return false;
                }

                if (!syncConfirmed)
                {
                    unavailableReason = syncUnavailableReason ?? "fill_history_unavailable";
                    return false;
                }

                unavailableReason = null;
                return true;
            }
        }

        // Atomically reserves one session entry slot if sync is confirmed and current distinct entries are below maxAllowed.
        public bool TryReserve(DateOnly sessionDate, string reservationKey, int maxAllowed, out int currentCount)
        {
            lock (gate)
            {
                if (trackedDate is { } current && sessionDate < current)
                {
                    currentCount = CountLocked();
                    return false;
                }

                EnsureDateLocked(sessionDate);
                currentCount = CountLocked();
                if (!syncConfirmed || currentCount >= maxAllowed)
                {
                    return false;
                }

                localReservations[reservationKey] = null;
                return true;
            }
        }

        // Links a submitted reservation to its broker order ID when still on the same New York session date.
        // Returns early after midnight rollover so a late confirmation can never regress trackedDate or wipe next-day state.
        public void ConfirmSubmitted(DateOnly sessionDate, string reservationKey, string? brokerOrderId)
        {
            lock (gate)
            {
                if (trackedDate != sessionDate)
                {
                    return;
                }

                localReservations[reservationKey] = String.IsNullOrWhiteSpace(brokerOrderId) ? null : brokerOrderId.Trim();
            }
        }

        // Releases a reserved slot when order submission fails, is skipped, or is cancelled before reaching the broker.
        public void Release(DateOnly sessionDate, string reservationKey)
        {
            lock (gate)
            {
                if (trackedDate != sessionDate)
                {
                    return;
                }

                localReservations.Remove(reservationKey);
            }
        }

        // Advances trackedDate forward only, clearing prior-day keys on a New York midnight rollover.
        private void EnsureDateLocked(DateOnly sessionDate)
        {
            if (trackedDate is { } current && sessionDate <= current)
            {
                return;
            }

            trackedDate = sessionDate;
            observedBrokerOrderKeys.Clear();
            localReservations.Clear();
        }

        // Counts distinct session entries across broker-observed order IDs and unreflected local reservations.
        private int CountLocked()
        {
            var count = observedBrokerOrderKeys.Count;
            foreach (var brokerId in localReservations.Values)
            {
                if (brokerId is null || !observedBrokerOrderKeys.Contains(brokerId))
                {
                    count++;
                }
            }

            return count;
        }
    }

    // Per-poll thread-safe coordinator tracking in-flight reserved entry notional across concurrent Parallel.ForEachAsync workers
    // so multiple simultaneous ticker entries cannot collectively breach PortfolioConfig.CashReservePct on cash or Reg-T margin accounts.
    internal sealed class LiveCashReserveTracker
    {
        private readonly object gate = new();
        private readonly Dictionary<string, decimal> reservations = new(StringComparer.OrdinalIgnoreCase);

        // Current sum of in-flight and poll-confirmed reserved buy notional across workers.
        internal decimal InFlightReservedNotional
        {
            get
            {
                lock (gate)
                {
                    return reservations.Values.Sum();
                }
            }
        }

        // Atomically computes available uninvested cash headroom, plans the order, and reserves its planned notional before submission.
        // Fails closed whenever open opening orders lack a usable price estimate while CashReservePct is enabled, and distinguishes
        // cash-reserve exhaustion from stop-distance/risk-budget rejection by checking unconstrained sizing on failure.
        public LiveCashReservePlanResult TryPlanAndReserve(
            string reservationKey,
            BrokerAccountSnapshot account,
            PendingOpenEntryNotionalEstimate pendingOpenBuyEstimate,
            decimal cashReservePct,
            Func<decimal?, StrategyOrderPlanningResult> planOrder)
        {
            if (cashReservePct <= 0m)
            {
                var unconstrained = planOrder(null);
                return new LiveCashReservePlanResult(
                    unconstrained,
                    ReservedKey: null,
                    EffectiveAvailableCash: Math.Min(account.BuyingPower, account.RegulationTBuyingPower),
                    CashReserve: 0m,
                    InFlightBefore: 0m,
                    Headroom: null,
                    IsCashReserveLimited: false);
            }

            lock (gate)
            {
                var cashReserve = account.Equity * (cashReservePct / 100m);
                var inFlightBefore = reservations.Values.Sum();
                if (pendingOpenBuyEstimate.UnpriceableTickers.Count > 0)
                {
                    return new LiveCashReservePlanResult(
                        Plan: null,
                        ReservedKey: null,
                        EffectiveAvailableCash: 0m,
                        CashReserve: cashReserve,
                        InFlightBefore: inFlightBefore,
                        Headroom: null,
                        IsCashReserveLimited: false,
                        UnpriceablePendingOrderTickers: pendingOpenBuyEstimate.UnpriceableTickers);
                }

                var uninvestedEquity = account.Equity - (Math.Abs(account.LongMarketValue) + Math.Abs(account.ShortMarketValue)) - pendingOpenBuyEstimate.TotalNotional;
                var effectiveAvailableCash = Math.Min(uninvestedEquity, Math.Min(account.BuyingPower, account.RegulationTBuyingPower));
                var headroom = effectiveAvailableCash - cashReserve - inFlightBefore;

                if (headroom <= 0m)
                {
                    return new LiveCashReservePlanResult(
                        Plan: null,
                        ReservedKey: null,
                        EffectiveAvailableCash: effectiveAvailableCash,
                        CashReserve: cashReserve,
                        InFlightBefore: inFlightBefore,
                        Headroom: headroom,
                        IsCashReserveLimited: true);
                }

                var constrainedPlan = planOrder(headroom);
                if (constrainedPlan.Order is { } order)
                {
                    var plannedNotional = order.ShareQuantity * order.LimitPrice;
                    reservations[reservationKey] = plannedNotional;
                    return new LiveCashReservePlanResult(
                        constrainedPlan,
                        ReservedKey: reservationKey,
                        EffectiveAvailableCash: effectiveAvailableCash,
                        CashReserve: cashReserve,
                        InFlightBefore: inFlightBefore,
                        Headroom: headroom,
                        IsCashReserveLimited: false);
                }

                var isCashReserveLimited = false;
                if (constrainedPlan.RiskRejection?.Code is OrderPlanRejectionCode.PositionNotionalTooSmall or OrderPlanRejectionCode.InvalidRequestedNotional)
                {
                    var unconstrainedPlan = planOrder(null);
                    isCashReserveLimited = unconstrainedPlan.Order is not null;
                }

                return new LiveCashReservePlanResult(
                    constrainedPlan,
                    ReservedKey: null,
                    EffectiveAvailableCash: effectiveAvailableCash,
                    CashReserve: cashReserve,
                    InFlightBefore: inFlightBefore,
                    Headroom: headroom,
                    IsCashReserveLimited: isCashReserveLimited);
            }
        }

        // Retains a confirmed reservation for the remainder of the current poll so concurrent workers observe its committed capital.
        public void ConfirmSubmitted(string reservationKey)
        {
            _ = reservationKey;
        }

        // Releases an unconfirmed reservation when submission fails, is skipped, or is cancelled.
        public void Release(string reservationKey)
        {
            lock (gate)
            {
                reservations.Remove(reservationKey);
            }
        }
    }

    // Outcome of atomic cash-reserve headroom evaluation and notional reservation prior to live order submission.
    internal sealed record LiveCashReservePlanResult(
        StrategyOrderPlanningResult? Plan,
        string? ReservedKey,
        decimal EffectiveAvailableCash,
        decimal CashReserve,
        decimal InFlightBefore,
        decimal? Headroom,
        bool IsCashReserveLimited,
        IReadOnlyList<string>? UnpriceablePendingOrderTickers = null);

}
