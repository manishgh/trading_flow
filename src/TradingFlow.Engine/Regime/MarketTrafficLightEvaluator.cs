using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Market;

namespace TradingFlow.Engine.Regime;

/// <summary>
/// Strictly causal O'Neil / Minervini Market Gate (M) evaluator: tracks 25-session rolling institutional
/// distribution days (expiring on time or +5% rally), Follow-Through Day (FTD) rally confirmations from
/// market corrections, and Green / Yellow / Red traffic-light risk scaling across Backtest, Paper, Live, and Desk.
/// </summary>
public static class MarketTrafficLightEvaluator
{
    public const string MarketRedReason = "market_traffic_light_red_on_entry_day";
    public const string NasdaqMarketRedReason = "nasdaq_market_traffic_light_red_on_entry_day";

    /// <summary>
    /// Evaluates the causal Market Gate (M) snapshot at <paramref name="decisionTime"/> using only benchmark daily
    /// bars whose availability timestamp is at or before <paramref name="decisionTime"/>. Fails closed (Red, 0x scale)
    /// when history is insufficient or stale against <paramref name="schedules"/>.
    /// </summary>
    public static MarketTrafficLightSnapshot EvaluateAt(
        string benchmarkSymbol,
        IReadOnlyList<OhlcvBar> benchmarkDailyBars,
        int smaPeriod,
        int slopeLookback,
        bool requireAboveEma21,
        MarketGateRules rules,
        DateTimeOffset decisionTime,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? schedules = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var valid = VixRegime.FilterTradingDayBars(benchmarkDailyBars, schedules);
        if (smaPeriod <= 0 || String.IsNullOrWhiteSpace(benchmarkSymbol) || valid.Count == 0)
        {
            return FailClosed(benchmarkSymbol, DateOnly.FromDateTime(decisionTime.UtcDateTime));
        }

        if (schedules is { Count: > 0 } &&
            !VixRegime.HasFreshBenchmarkSession(VixRegime.PreviousSession(valid, decisionTime), schedules, decisionTime))
        {
            return FailClosed(benchmarkSymbol, DateOnly.FromDateTime(decisionTime.UtcDateTime));
        }

        var collapsed = CollapseKnownTradingSessions(valid, decisionTime);
        var window = rules.RequiredCloses(smaPeriod, slopeLookback, requireAboveEma21);
        if (collapsed.Length < window)
        {
            // Same as-of session as the precomputed calendar: the latest known session, or the decision date with none.
            return FailClosed(benchmarkSymbol, collapsed.Length > 0 ? collapsed[^1].Day : DateOnly.FromDateTime(decisionTime.UtcDateTime));
        }

        return EvaluateWindow(benchmarkSymbol, collapsed, collapsed.Length - window, window, smaPeriod, slopeLookback, requireAboveEma21, rules);
    }

    /// <summary>
    /// Precomputes the causal Market Gate (M) snapshot after each completed benchmark session when benchmark bars have
    /// strictly increasing unique session dates in availability order (the fast O(log N) path). Whenever revised or
    /// out-of-order bars for an earlier session exist, returns null <c>Snapshots</c> so <see cref="RegimeCalendar"/>
    /// falls back to point-in-time <see cref="EvaluateAt"/> with 100% parity against live/paper evaluation.
    /// </summary>
    internal static (DateTimeOffset[] AvailableAt, DateOnly[] PrefixMaxSession, MarketTrafficLightSnapshot[]? Snapshots) BuildIndexedSeries(
        string benchmarkSymbol,
        IReadOnlyList<OhlcvBar> validBars,
        int smaPeriod,
        int slopeLookback,
        bool requireAboveEma21,
        MarketGateRules rules)
    {
        if (smaPeriod <= 0 || validBars.Count == 0)
        {
            return ([], [], null);
        }

        var entries = new SessionBar[validBars.Count];
        for (var i = 0; i < validBars.Count; i++)
        {
            entries[i] = ToSessionBar(validBars[i]);
        }

        Array.Sort(entries, static (a, b) =>
        {
            var cmp = a.AvailableAt.CompareTo(b.AvailableAt);
            return cmp != 0 ? cmp : a.Timestamp.CompareTo(b.Timestamp);
        });

        var availableAt = new DateTimeOffset[entries.Length];
        var prefixMaxSession = new DateOnly[entries.Length];
        var maxDay = entries[0].Day;
        var strictlyIncreasingDays = true;
        for (var i = 0; i < entries.Length; i++)
        {
            availableAt[i] = entries[i].AvailableAt;
            if (entries[i].Day > maxDay) maxDay = entries[i].Day;
            prefixMaxSession[i] = maxDay;
            if (i > 0 && entries[i].Day <= entries[i - 1].Day)
            {
                strictlyIncreasingDays = false;
            }
        }

        if (!strictlyIncreasingDays)
        {
            return (availableAt, prefixMaxSession, null);
        }

        var snapshots = EvaluateOrderedSessions(benchmarkSymbol, entries, smaPeriod, slopeLookback, requireAboveEma21, rules);
        return (availableAt, prefixMaxSession, snapshots);
    }

    /// <summary>
    /// Returns one snapshot per session. Each snapshot comes only from the fixed trailing window of
    /// <see cref="MarketGateRules.RequiredCloses"/> completed sessions that ends at that session. The rally and
    /// follow-through-day state therefore never depends on how much earlier history a caller loaded: a paper decision
    /// fed 110 sessions and a backtest fed ten years produce the same light on the same day. Sessions without a full
    /// window fail closed (Red). Cost is O(N x window).
    /// </summary>
    private static MarketTrafficLightSnapshot[] EvaluateOrderedSessions(
        string benchmarkSymbol,
        SessionBar[] sessions,
        int smaPeriod,
        int slopeLookback,
        bool requireAboveEma21,
        MarketGateRules rules)
    {
        var window = rules.RequiredCloses(smaPeriod, slopeLookback, requireAboveEma21);
        var results = new MarketTrafficLightSnapshot[sessions.Length];
        for (var end = 0; end < sessions.Length; end++)
        {
            results[end] = end + 1 < window
                ? FailClosed(benchmarkSymbol, sessions[end].Day)
                : EvaluateWindow(benchmarkSymbol, sessions, end + 1 - window, window, smaPeriod, slopeLookback, requireAboveEma21, rules);
        }

        return results;
    }

    /// <summary>
    /// Runs the distribution-day and follow-through-day state machine over sessions[start .. start+count) only, starting
    /// from an empty state, and returns the snapshot for the window's last session. The average, EMA21 and rally state are
    /// all seeded at the window start, so every caller passing the same window gets the same answer.
    /// </summary>
    private static MarketTrafficLightSnapshot EvaluateWindow(
        string benchmarkSymbol,
        SessionBar[] allSessions,
        int start,
        int count,
        int smaPeriod,
        int slopeLookback,
        bool requireAboveEma21,
        MarketGateRules rules)
    {
        var sessions = allSessions[start..(start + count)];
        var slope = Math.Max(0, slopeLookback);
        var trendWarmCount = Math.Max(smaPeriod + slope, requireAboveEma21 ? 21 : 0);
        var closes = new decimal[sessions.Length];
        var prefixCloseSums = new decimal[sessions.Length + 1];
        for (var i = 0; i < sessions.Length; i++)
        {
            closes[i] = sessions[i].Close;
            prefixCloseSums[i + 1] = prefixCloseSums[i] + closes[i];
        }

        var ema21 = requireAboveEma21 ? RegimeCalendarBuilder.ComputeEma21Series(closes) : null;
        var activeDistributions = new List<(int Index, decimal Close)>(rules.DistributionWindowSessions + 1);
        var rallyMultiplier = 1m + (rules.DistributionRallyExpirePct / 100m);
        var state = new FollowThroughState();
        var aboveSma = false;

        for (var i = 0; i < sessions.Length; i++)
        {
            var bar = sessions[i];

            // 1. Expire old distribution days (>= window sessions ago or rallied >= DistributionRallyExpirePct above dist close).
            activeDistributions.RemoveAll(dist =>
                (i - dist.Index) >= rules.DistributionWindowSessions ||
                (dist.Close > 0m && bar.Close >= dist.Close * rallyMultiplier));

            // 2. Record today as a distribution day when close drops >= DistributionMinDropPct on higher volume than prior day.
            if (i >= 1 && sessions[i - 1].Close > 0m && sessions[i - 1].Volume > 0m)
            {
                var pctChange = (bar.Close - sessions[i - 1].Close) / sessions[i - 1].Close * 100m;
                if (pctChange <= -rules.DistributionMinDropPct && bar.Volume > sessions[i - 1].Volume)
                {
                    activeDistributions.Add((i, bar.Close));
                }
            }

            // 3. Benchmark trend filter (Close > SMA, optional rising SMA slope, optional Close > EMA21).
            var trendIsWarm = (i + 1) >= trendWarmCount;
            aboveSma = trendIsWarm && IsAboveTrend(prefixCloseSums, ema21, i, smaPeriod, slope, bar.Close);

            // 4. Follow-through-day rally state, once the trend filter is warm.
            if (rules.EnableFollowThroughDay && trendIsWarm)
            {
                UpdateFollowThroughState(sessions, i, aboveSma, rules, activeDistributions, state);
            }
        }

        var last = sessions[^1];
        var (light, riskScale) = ClassifyLight(activeDistributions.Count, aboveSma, state.HasActiveFtd, rules);
        return new MarketTrafficLightSnapshot(
            benchmarkSymbol,
            last.Day,
            light,
            activeDistributions.Count,
            aboveSma,
            state.HasActiveFtd,
            state.RallyDayCount,
            riskScale);
    }

    // True when the close at index i is above the SMA (and EMA21 when required) and, with a slope lookback, the SMA is rising.
    private static bool IsAboveTrend(decimal[] prefixCloseSums, decimal[]? ema21, int i, int smaPeriod, int slope, decimal close)
    {
        var currentSma = (prefixCloseSums[i + 1] - prefixCloseSums[i + 1 - smaPeriod]) / smaPeriod;
        if (close <= currentSma || (ema21 is not null && close <= ema21[i]))
        {
            return false;
        }

        if (slope == 0)
        {
            return true;
        }

        var priorEnd = i + 1 - slope;
        var priorSma = (prefixCloseSums[priorEnd] - prefixCloseSums[priorEnd - smaPeriod]) / smaPeriod;
        return currentSma > priorSma;
    }

    // Approved colours (user, 21 Dec 2026, stricter than the original plan table, following O'Neil's "no new buys in a
    // correction"): Red at >= RedMinDistributionDays or below the trend without a follow-through day; Yellow at
    // >= YellowMinDistributionDays or below the trend with a follow-through day; otherwise Green.
    private static (MarketTrafficLightState Light, decimal RiskScale) ClassifyLight(
        int distributionDays, bool aboveSma, bool hasActiveFtd, MarketGateRules rules)
    {
        if (distributionDays >= rules.RedMinDistributionDays || (!aboveSma && !hasActiveFtd))
        {
            return (MarketTrafficLightState.Red, 0m);
        }

        return distributionDays >= rules.YellowMinDistributionDays || !aboveSma
            ? (MarketTrafficLightState.Yellow, rules.YellowRiskScale)
            : (MarketTrafficLightState.Green, 1m);
    }

    // Updates the rally-attempt day count and follow-through-day status for one completed benchmark session.
    private static void UpdateFollowThroughState(
        SessionBar[] sessions,
        int index,
        bool aboveSma,
        MarketGateRules rules,
        List<(int Index, decimal Close)> activeDistributions,
        FollowThroughState state)
    {
        var bar = sessions[index];

        // Once price reclaims the SMA after a follow-through day, mark graduation; a later loss of the SMA ends that cycle.
        if (state.HasActiveFtd && aboveSma)
        {
            state.ReclaimedSmaSinceFtd = true;
        }
        else if (state.HasActiveFtd && !aboveSma && state.ReclaimedSmaSinceFtd)
        {
            state.EndFollowThrough();
            state.EndRally();
        }

        if (aboveSma && !state.HasActiveFtd)
        {
            state.EndRally();
            return;
        }

        if (state.RallyDayCount > 0)
        {
            AdvanceRally(sessions, index, aboveSma, rules, activeDistributions, state);
            return;
        }

        if (!aboveSma && index >= 1 && IsBullishRallyDayOne(bar, sessions[index - 1]))
        {
            state.StartRally(index, bar.Low);
        }
    }

    // Advances a running rally attempt by one session: an undercut of the Day 1 low restarts or ends it; otherwise the
    // day count rises and a qualifying up day on higher volume becomes the follow-through day, clearing earlier
    // distribution days. Too many new distribution days cancel the follow-through day.
    private static void AdvanceRally(
        SessionBar[] sessions,
        int index,
        bool aboveSma,
        MarketGateRules rules,
        List<(int Index, decimal Close)> activeDistributions,
        FollowThroughState state)
    {
        var bar = sessions[index];
        var previous = sessions[index - 1];
        if (bar.Low < state.RallyDay1Low)
        {
            state.EndFollowThrough();
            if (IsBullishRallyDayOne(bar, previous))
            {
                state.StartRally(index, bar.Low);
            }
            else
            {
                state.EndRally();
            }

            return;
        }

        state.RallyDayCount++;
        if (!state.HasActiveFtd &&
            state.RallyDayCount >= rules.FtdMinRallyDay &&
            previous.Close > 0m &&
            previous.Volume > 0m)
        {
            var gainPct = (bar.Close - previous.Close) / previous.Close * 100m;
            if (gainPct >= rules.FtdMinGainPct && bar.Volume > previous.Volume)
            {
                state.HasActiveFtd = true;
                state.ReclaimedSmaSinceFtd = aboveSma;
                var startIdx = state.RallyStartIndex;
                activeDistributions.RemoveAll(dist => dist.Index < startIdx);
            }
        }

        if (state.HasActiveFtd && activeDistributions.Count >= rules.RedMinDistributionDays)
        {
            state.EndFollowThrough();
            state.EndRally();
        }
    }

    // Mutable rally / follow-through-day state carried across the sessions of one evaluation window.
    private sealed class FollowThroughState
    {
        public int RallyDayCount;
        public int RallyStartIndex = -1;
        public decimal RallyDay1Low;
        public bool HasActiveFtd;
        public bool ReclaimedSmaSinceFtd;

        // Begins a rally attempt whose Day 1 is the session at index.
        public void StartRally(int index, decimal day1Low)
        {
            RallyDayCount = 1;
            RallyStartIndex = index;
            RallyDay1Low = day1Low;
        }

        // Clears the rally attempt.
        public void EndRally()
        {
            RallyDayCount = 0;
            RallyStartIndex = -1;
            RallyDay1Low = 0m;
        }

        // Clears the follow-through day and its SMA-reclaim marker.
        public void EndFollowThrough()
        {
            HasActiveFtd = false;
            ReclaimedSmaSinceFtd = false;
        }
    }

    // True when a correction bar qualifies as Day 1 of an O'Neil rally attempt (up close or upper-half bullish reversal).
    private static bool IsBullishRallyDayOne(SessionBar current, SessionBar previous)
    {
        if (current.Close > previous.Close)
        {
            return true;
        }

        var range = current.High - current.Low;
        return current.Low < previous.Low &&
            range > 0m &&
            ((current.Close - current.Low) / range) >= 0.50m;
    }

    /// <summary>Returns the same latest-known record per completed benchmark session used for the traffic-light decision.</summary>
    public static IReadOnlyList<OhlcvBar> SelectKnownSessionBars(IReadOnlyList<OhlcvBar> bars, DateTimeOffset cutoffUtc,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? schedules = null) =>
        CollapseKnownTradingSessions(VixRegime.FilterTradingDayBars(bars, schedules), cutoffUtc)
            .Select(session => session.Bar).ToArray();

    // Collapses raw daily bars to one latest-known record per UTC date at or before cutoffUtc, sorted strictly by session date.
    private static SessionBar[] CollapseKnownTradingSessions(IReadOnlyList<OhlcvBar> validBars, DateTimeOffset cutoffUtc)
    {
        var byDay = new Dictionary<DateOnly, SessionBar>(validBars.Count);
        for (var i = 0; i < validBars.Count; i++)
        {
            var session = ToSessionBar(validBars[i]);
            if (session.AvailableAt > cutoffUtc)
            {
                continue;
            }

            if (!byDay.TryGetValue(session.Day, out var existing) ||
                session.AvailableAt > existing.AvailableAt ||
                (session.AvailableAt == existing.AvailableAt && session.Timestamp >= existing.Timestamp))
            {
                byDay[session.Day] = session;
            }
        }

        var ordered = byDay.Values.ToArray();
        Array.Sort(ordered, static (a, b) => a.Day.CompareTo(b.Day));
        return ordered;
    }

    // A native or aggregated benchmark bar is known only after its full interval and provider receipt time.
    private static SessionBar ToSessionBar(OhlcvBar bar)
    {
        var end = bar.Timestamp.Add(TimeframeParser.Parse(bar.Timeframe));
        var available = bar.KnownAtUtc is { } known && known > end ? known : end;
        return new(DateOnly.FromDateTime(bar.Timestamp.UtcDateTime), bar, available);
    }

    // Returns a fail-closed Red Market Gate snapshot when benchmark bars are missing, un-warmed, or stale.
    private static MarketTrafficLightSnapshot FailClosed(string benchmarkSymbol, DateOnly asOfDay) =>
        new(benchmarkSymbol, asOfDay, MarketTrafficLightState.Red, 0, AboveSma: false, HasActiveFollowThroughDay: false, RallyAttemptDay: 0, RiskScale: 0m);

    private readonly record struct SessionBar(DateOnly Day, OhlcvBar Bar, DateTimeOffset AvailableAt)
    {
        public decimal High => Bar.High;
        public decimal Low => Bar.Low;
        public decimal Close => Bar.Close;
        public decimal Volume => Bar.Volume;
        public DateTimeOffset Timestamp => Bar.Timestamp;
    }
}
