using TradingFlow.Domain.Earnings;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Market;

namespace TradingFlow.Engine.Earnings;

/// <summary>
/// Point-in-time proximity from a decision session to the nearest known upcoming earnings event.
/// </summary>
public sealed record UpcomingEarningsProximity(
    DateOnly ReportDateExchange,
    EarningsReleaseWindow ReleaseWindow,
    int TradingSessionsAway,
    DateTimeOffset FirstSeenAtUtc);

/// <summary>
/// Shared point-in-time earnings proximity engine consumed identically by backtest, paper, and live execution.
/// Strictly enforces <c>FirstSeenAtUtc &lt;= asOfUtc</c> and New York trading-session distance semantics.
/// </summary>
public static class EarningsProximityCalculator
{
    private static readonly TimeZoneInfo NewYorkTimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    /// <summary>
    /// Returns true when a strategy configures either pre-earnings entry blackout or exit-before-earnings-close.
    /// </summary>
    public static bool StrategyUsesEarningsRules(StrategyDefinition strategy) =>
        strategy.EntryRules.ExcludeDaysBeforeEarnings is not null ||
        strategy.ExitRules.ExitBeforeEarningsClose;

    /// <summary>
    /// Resolves the exchange-local date for <paramref name="timestamp"/> using <paramref name="exchangeTimezone"/>
    /// (defaulting to America/New_York when blank).
    /// </summary>
    public static DateOnly ResolveExchangeDate(DateTimeOffset timestamp, string? exchangeTimezone = null)
    {
        var zone = ResolveTimeZone(exchangeTimezone);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timestamp, zone).DateTime);
    }

    /// <summary>
    /// Resolves the UTC close timestamp of <paramref name="bar"/> for causal earnings checks, honoring early-close
    /// exchange schedules when available for daily bars and falling back to regular 16:00 local close (or bar end for
    /// intraday/continuous markets) so daily signals never peek past session close to midnight D+1.
    /// </summary>
    public static DateTimeOffset ResolveDecisionCloseUtc(
        OhlcvBar bar,
        string timeframe,
        string? exchangeTimezone,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? schedules,
        bool isContinuousMarket = false) =>
        ResolveDecisionCloseUtc(bar.Timestamp, timeframe, exchangeTimezone, schedules, isContinuousMarket);

    /// <summary>
    /// Resolves the UTC close timestamp of a bar stamped at <paramref name="barTimestamp"/> for causal earnings checks.
    /// For non-continuous daily bars, returns the authoritative session regular close (honoring early closes) or 16:00
    /// exchange-local time when no schedule row is present; for intraday or continuous bars, returns bar end UTC.
    /// </summary>
    public static DateTimeOffset ResolveDecisionCloseUtc(
        DateTimeOffset barTimestamp,
        string timeframe,
        string? exchangeTimezone,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? schedules,
        bool isContinuousMarket = false)
    {
        if (TimeframeParser.IsDailyOrHigher(timeframe) && !isContinuousMarket)
        {
            var zone = ResolveTimeZone(exchangeTimezone);
            var sessionDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(barTimestamp, zone).DateTime);
            var closeTime = schedules is not null &&
                            schedules.TryGetValue(sessionDate, out var schedule) &&
                            schedule.IsTradingDay
                ? schedule.RegularClose
                : new TimeOnly(16, 0);
            var localClose = sessionDate.ToDateTime(closeTime, DateTimeKind.Unspecified);
            return new DateTimeOffset(localClose, zone.GetUtcOffset(localClose)).ToUniversalTime();
        }

        return barTimestamp.Add(TimeframeParser.Parse(timeframe)).ToUniversalTime();
    }

    /// <summary>
    /// Resolves the aligned exchange decision session date and causal UTC observation cutoff for an entry signal across
    /// backtest, paper, and live execution:
    /// - For daily setup + daily execution strategies (next-open fill), the decision session is always the completed
    ///   setup bar's exchange date D so backtest (evaluated after D close) and live (evaluated after D close or on
    ///   D+1 pre-open/open) compute identical trading-session distances. Backtest caps <c>AsOfUtc</c> at D's regular
    ///   close (never D+1 00:00 midnight); live uses wall-clock <paramref name="evaluationUtc"/> so newly arrived rows fail safe.
    /// - For intraday setup or intraday execution-confirmation strategies, both date and cutoff follow <paramref name="evaluationUtc"/>.
    /// </summary>
    public static (DateOnly DecisionDateExchange, DateTimeOffset AsOfUtc) ResolveEntryDecisionClock(
        StrategyDefinition strategy,
        DateTimeOffset setupBarTimestamp,
        DateTimeOffset evaluationUtc,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? schedules,
        bool isLive)
    {
        ArgumentNullException.ThrowIfNull(strategy);
        var isDailyNextOpen = TimeframeParser.IsDailyOrHigher(strategy.Timeframe) &&
            TimeframeParser.IsDailyOrHigher(strategy.Execution.Timeframe);
        if (isDailyNextOpen)
        {
            var decisionDate = ResolveExchangeDate(setupBarTimestamp, strategy.Session.ExchangeTimezone);
            if (isLive)
            {
                return (decisionDate, evaluationUtc.ToUniversalTime());
            }

            var barCloseUtc = ResolveDecisionCloseUtc(
                setupBarTimestamp,
                strategy.Timeframe,
                strategy.Session.ExchangeTimezone,
                schedules,
                strategy.Session.IsContinuousMarket);
            var evalUtc = evaluationUtc.ToUniversalTime();
            return (decisionDate, evalUtc < barCloseUtc ? evalUtc : barCloseUtc);
        }

        var intradayAsOfUtc = evaluationUtc.ToUniversalTime();
        var intradayDate = ResolveExchangeDate(intradayAsOfUtc, strategy.Session.ExchangeTimezone);
        return (intradayDate, intradayAsOfUtc);
    }

    /// <summary>
    /// Computes an upper calendar-date bound covering weekends and holidays for upcoming earnings queries.
    /// </summary>
    public static DateOnly ResolveLookupEndDate(
        DateOnly decisionDateExchange,
        int? excludeDaysBeforeEarnings,
        bool exitBeforeEarningsClose)
    {
        var maxSessions = Math.Max(excludeDaysBeforeEarnings ?? 0, exitBeforeEarningsClose ? 2 : 0);
        var calendarDays = checked(Math.Max(10, maxSessions * 2 + 10));
        return decisionDateExchange.AddDays(calendarDays);
    }

    /// <summary>
    /// Finds the nearest upcoming earnings event on or after <paramref name="decisionDateExchange"/> whose
    /// <see cref="EarningsScheduleEntry.FirstSeenAtUtc"/> is at or before <paramref name="asOfUtc"/>, and computes
    /// its trading-session distance (0 = same session, 1 = next session, etc.).
    /// </summary>
    public static UpcomingEarningsProximity? FindNearestKnownUpcoming(
        DateOnly decisionDateExchange,
        DateTimeOffset asOfUtc,
        IReadOnlyList<EarningsScheduleEntry> knownEvents,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? schedules = null)
    {
        if (knownEvents.Count == 0)
        {
            return null;
        }

        var cutoffUtc = asOfUtc.ToUniversalTime();
        EarningsScheduleEntry? nearest = null;
        foreach (var evt in knownEvents)
        {
            if (evt.FirstSeenAtUtc.ToUniversalTime() > cutoffUtc ||
                evt.ReportDateExchange < decisionDateExchange)
            {
                continue;
            }

            if (nearest is null || IsEarlierOrMoreConservative(evt, nearest))
            {
                nearest = evt;
            }
        }

        if (nearest is null)
        {
            return null;
        }

        var sessionsAway = CountTradingSessionsBetween(decisionDateExchange, nearest.ReportDateExchange, schedules);
        return new UpcomingEarningsProximity(
            nearest.ReportDateExchange,
            nearest.ReleaseWindow,
            sessionsAway,
            nearest.FirstSeenAtUtc.ToUniversalTime());
    }

    /// <summary>
    /// Counts trading sessions strictly after <paramref name="fromDate"/> through and including <paramref name="toDate"/>
    /// (0 when <paramref name="toDate"/> &lt;= <paramref name="fromDate"/>; 1 for the immediately following trading session).
    /// Uses authoritative <paramref name="schedules"/> per date when present, falling back to Monday–Friday weekdays.
    /// </summary>
    public static int CountTradingSessionsBetween(
        DateOnly fromDate,
        DateOnly toDate,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? schedules = null)
    {
        if (toDate <= fromDate)
        {
            return 0;
        }

        var sessions = 0;
        for (var day = fromDate.AddDays(1); day <= toDate; day = day.AddDays(1))
        {
            if (schedules is not null && schedules.TryGetValue(day, out var schedule))
            {
                if (schedule.IsTradingDay)
                {
                    sessions++;
                }

                continue;
            }

            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                sessions++;
            }
        }

        return sessions;
    }

    /// <summary>
    /// Returns true when <paramref name="excludeDaysBeforeEarnings"/> blocks a new entry given <paramref name="proximity"/>.
    /// </summary>
    public static bool IsEntryBlocked(int? excludeDaysBeforeEarnings, UpcomingEarningsProximity? proximity) =>
        excludeDaysBeforeEarnings is { } maxDays &&
        proximity is not null &&
        proximity.TradingSessionsAway <= maxDays;

    /// <summary>
    /// Resolves the maximum trading-session distance at which <c>exit_before_earnings_close</c> must close a position
    /// (and block new entries that would otherwise be trapped across the earnings gap):
    /// AMC: &lt;= 1 for next-open fills (D-1 close -> D open), 0 for immediate fills (D before close);
    /// BMO / DuringMarket / Unknown (fail conservative): &lt;= 2 for next-open fills (D-2 close -> D-1 open),
    /// &lt;= 1 for immediate fills (D-1 before close).
    /// </summary>
    public static int ResolveExitBeforeEarningsMaxSessionsAway(
        EarningsReleaseWindow releaseWindow,
        bool fillAtNextOpen) =>
        releaseWindow == EarningsReleaseWindow.AfterMarketClose
            ? (fillAtNextOpen ? 1 : 0)
            : (fillAtNextOpen ? 2 : 1);

    /// <summary>
    /// Returns true when <paramref name="exitBeforeEarningsClose"/> requires rejecting a new entry at
    /// <paramref name="tradingSessionsAway"/> sessions before <paramref name="releaseWindow"/> so the strategy never
    /// admits a trade that cannot exit before the earnings overnight gap (or would churn immediately on fill).
    /// </summary>
    public static bool IsEntryBlockedByExitBeforeEarningsClose(
        bool exitBeforeEarningsClose,
        int tradingSessionsAway,
        EarningsReleaseWindow releaseWindow,
        bool fillAtNextOpen) =>
        exitBeforeEarningsClose &&
        tradingSessionsAway <= ResolveExitBeforeEarningsMaxSessionsAway(releaseWindow, fillAtNextOpen);

    /// <summary>
    /// Determines whether an open position must trigger <c>pre_earnings_exit</c> to be flat before the earnings gap.
    /// <list type="bullet">
    /// <item><description><see cref="EarningsReleaseWindow.AfterMarketClose"/> (AMC) on session D: triggers at &lt;= 1 session away when <paramref name="fillAtNextOpen"/> is true (D-1 close fills at D open) and at 0 sessions away when <paramref name="fillAtNextOpen"/> is false (immediate exit on D before close).</description></item>
    /// <item><description><see cref="EarningsReleaseWindow.BeforeMarketOpen"/> (BMO), <see cref="EarningsReleaseWindow.DuringMarket"/>, or <see cref="EarningsReleaseWindow.Unknown"/> (fail conservative) on session D: triggers at &lt;= 2 sessions away when <paramref name="fillAtNextOpen"/> is true (D-2 close fills at D-1 open) and at &lt;= 1 session away when <paramref name="fillAtNextOpen"/> is false (immediate exit on D-1 before close).</description></item>
    /// </list>
    /// </summary>
    public static bool ShouldExitBeforeEarningsClose(
        bool exitBeforeEarningsClose,
        UpcomingEarningsProximity? proximity,
        bool fillAtNextOpen)
    {
        if (!exitBeforeEarningsClose || proximity is null)
        {
            return false;
        }

        return proximity.TradingSessionsAway <=
            ResolveExitBeforeEarningsMaxSessionsAway(proximity.ReleaseWindow, fillAtNextOpen);
    }

    // Prefers the earliest report date, breaking same-date ties conservatively (BMO/Unknown before DuringMarket before AMC).
    private static bool IsEarlierOrMoreConservative(EarningsScheduleEntry candidate, EarningsScheduleEntry current)
    {
        var dateComparison = candidate.ReportDateExchange.CompareTo(current.ReportDateExchange);
        if (dateComparison != 0)
        {
            return dateComparison < 0;
        }

        var windowComparison = WindowPriority(candidate.ReleaseWindow).CompareTo(WindowPriority(current.ReleaseWindow));
        if (windowComparison != 0)
        {
            return windowComparison < 0;
        }

        return candidate.FirstSeenAtUtc < current.FirstSeenAtUtc;
    }

    // Ranks same-day release windows from earliest/most conservative (BMO, Unknown) to latest (AMC) for deterministic tie-breaking.
    private static int WindowPriority(EarningsReleaseWindow window) => window switch
    {
        EarningsReleaseWindow.BeforeMarketOpen => 0,
        EarningsReleaseWindow.Unknown => 1,
        EarningsReleaseWindow.DuringMarket => 2,
        EarningsReleaseWindow.AfterMarketClose => 3,
        _ => 1
    };

    // Resolves the configured exchange timezone, returning the cached America/New_York instance for blank or NY values.
    private static TimeZoneInfo ResolveTimeZone(string? exchangeTimezone) =>
        String.IsNullOrWhiteSpace(exchangeTimezone) ||
        exchangeTimezone.Equals("America/New_York", StringComparison.OrdinalIgnoreCase)
            ? NewYorkTimeZone
            : TimeZoneInfo.FindSystemTimeZoneById(exchangeTimezone);
}
