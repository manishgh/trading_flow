using TradingFlow.Domain.Market;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Market;

namespace TradingFlow.Tests;

// Frozen from IndicatorEngine before incremental RVOL. Keep the full-history scans here:
// this is an independent mathematical oracle, never a production implementation.
internal sealed class FrozenVolumeEvidenceReference
{
    private static readonly TimeOnly PremarketOpen = new(4, 0);
    private static readonly TimeOnly PostmarketClose = new(20, 0);
    private readonly MarketEvidenceProfile marketEvidenceProfile;
    private readonly TimeZoneInfo exchangeTimeZone;

    public FrozenVolumeEvidenceReference(MarketEvidenceProfile profile)
    {
        marketEvidenceProfile = profile;
        exchangeTimeZone = ResolveExchangeTimeZone(profile.ExchangeTimeZone);
    }

    public VolumeEvidenceSeries Compute(IReadOnlyList<OhlcvBar> bars)
    {
        var cumulativeRelativeVolume = new decimal?[bars.Count];
        var slotRelativeVolume = new decimal?[bars.Count];
        var cumulativeMedianVolume = new decimal?[bars.Count];
        var slotMedianVolume = new decimal?[bars.Count];
        var cumulativeSampleCount = new int[bars.Count];
        var slotSampleCount = new int[bars.Count];
        var cohorts = new string?[bars.Count];
        var sessionVolumeHistory = new Dictionary<VolumeSessionKey, SessionVolumeState>();
        var slotHistory = new Dictionary<VolumeSlotKey, List<SessionVolumeSample>>();

        for (var i = 0; i < bars.Count; i++)
        {
            if (!TryResolveVolumeSlot(bars[i], out var resolvedSlot))
            {
                continue;
            }

            if (!sessionVolumeHistory.TryGetValue(resolvedSlot.SessionKey, out var currentSession))
            {
                currentSession = new SessionVolumeState();
                sessionVolumeHistory[resolvedSlot.SessionKey] = currentSession;
            }

            currentSession.Slots[resolvedSlot.SequenceMinute] = bars[i].Volume;
            if (bars[i].CoverageVerifiedThroughUtc is { } verifiedThrough &&
                (currentSession.CoverageVerifiedThroughUtc is null ||
                 verifiedThrough.ToUniversalTime() > currentSession.CoverageVerifiedThroughUtc.Value))
            {
                currentSession.CoverageVerifiedThroughUtc = verifiedThrough.ToUniversalTime();
            }

            var cumulative = currentSession.Slots
                .Where(pair => pair.Key <= resolvedSlot.SequenceMinute)
                .Sum(pair => pair.Value);
            cohorts[i] = resolvedSlot.Cohort.ToString().ToLowerInvariant();
            var priorTradingSessions = ResolvePriorTradingSessions(resolvedSlot.SessionKey.TradeDate);

            EvaluateCumulativeBaseline(
                sessionVolumeHistory,
                priorTradingSessions,
                resolvedSlot,
                cumulative,
                out cumulativeRelativeVolume[i],
                out cumulativeMedianVolume[i],
                out cumulativeSampleCount[i]);
            EvaluateBaseline(
                slotHistory,
                priorTradingSessions,
                resolvedSlot.SlotKey,
                resolvedSlot.SessionKey.TradeDate,
                bars[i].Volume,
                out slotRelativeVolume[i],
                out slotMedianVolume[i],
                out slotSampleCount[i]);
        }

        return new VolumeEvidenceSeries(
            cumulativeRelativeVolume,
            slotRelativeVolume,
            cumulativeMedianVolume,
            slotMedianVolume,
            cumulativeSampleCount,
            slotSampleCount,
            cohorts);
    }

    private void EvaluateCumulativeBaseline(
        IReadOnlyDictionary<VolumeSessionKey, SessionVolumeState> sessionHistory,
        IReadOnlyList<DateOnly>? priorTradingSessions,
        ResolvedVolumeSlot currentSlot,
        decimal currentVolume,
        out decimal? relativeVolume,
        out decimal? medianVolume,
        out int sampleCount)
    {
        relativeVolume = null;
        medianVolume = null;
        sampleCount = 0;
        if (priorTradingSessions is null)
        {
            return;
        }

        var lookback = priorTradingSessions
            .Select(tradeDate =>
            {
                if (!TryResolveComparableSlot(
                        tradeDate,
                        currentSlot,
                        out var comparableSequenceMinute,
                        out var requiredCoverageUtc) ||
                    !sessionHistory.TryGetValue(
                        new VolumeSessionKey(tradeDate, currentSlot.Cohort),
                        out var session) ||
                    session.CoverageVerifiedThroughUtc is null ||
                    session.CoverageVerifiedThroughUtc.Value < requiredCoverageUtc)
                {
                    return (decimal?)null;
                }

                var comparableSlots = session.Slots
                    .Where(slot => slot.Key <= comparableSequenceMinute)
                    .Select(slot => slot.Value)
                    .ToArray();
                return comparableSlots.Length == 0
                    ? (decimal?)null
                    : comparableSlots.Sum();
            })
            .Where(volume => volume.HasValue)
            .Select(volume => volume!.Value)
            .ToArray();
        sampleCount = lookback.Length;
        if (sampleCount < marketEvidenceProfile.MinimumValidSamples)
        {
            return;
        }

        var median = Median(lookback);
        medianVolume = median;
        relativeVolume = median <= 0m ? null : currentVolume / median;
    }

    private void EvaluateBaseline(
        IDictionary<VolumeSlotKey, List<SessionVolumeSample>> history,
        IReadOnlyList<DateOnly>? priorTradingSessions,
        VolumeSlotKey slotKey,
        DateOnly currentTradeDate,
        decimal currentVolume,
        out decimal? relativeVolume,
        out decimal? medianVolume,
        out int sampleCount)
    {
        if (!history.TryGetValue(slotKey, out var samples))
        {
            samples = [];
            history[slotKey] = samples;
        }

        var priorDates = priorTradingSessions?.ToHashSet() ?? [];
        var lookback = samples
            .Where(sample => priorDates.Contains(sample.TradeDate))
            .OrderBy(sample => sample.TradeDate)
            .Select(sample => sample.Volume)
            .ToArray();
        sampleCount = lookback.Length;
        relativeVolume = null;
        medianVolume = null;
        if (sampleCount >= marketEvidenceProfile.MinimumValidSamples)
        {
            var median = Median(lookback);
            medianVolume = median;
            relativeVolume = median <= 0m ? null : currentVolume / median;
        }

        var existingIndex = samples.FindIndex(sample => sample.TradeDate == currentTradeDate);
        var current = new SessionVolumeSample(currentTradeDate, currentVolume);
        if (existingIndex >= 0)
        {
            samples[existingIndex] = current;
        }
        else
        {
            samples.Add(current);
        }
    }

    private bool TryResolveVolumeSlot(
        OhlcvBar bar,
        out ResolvedVolumeSlot resolvedSlot)
    {
        var exchangeTimestamp = TimeZoneInfo.ConvertTime(bar.Timestamp, exchangeTimeZone);
        var exchangeDate = DateOnly.FromDateTime(exchangeTimestamp.DateTime);
        var timeframe = TimeframeParser.Parse(bar.Timeframe);
        if (IsDailyTimeframe(bar.Timeframe))
        {
            if (!marketEvidenceProfile.TryResolveSchedule(exchangeDate, out var dailySchedule) ||
                !dailySchedule.IsTradingDay)
            {
                resolvedSlot = default;
                return false;
            }

            resolvedSlot = new ResolvedVolumeSlot(
                new VolumeSessionKey(exchangeDate, MarketVolumeCohort.Daily),
                new VolumeSlotKey(MarketVolumeCohort.Daily, 0),
                MarketVolumeCohort.Daily,
                0,
                timeframe);
            return true;
        }

        var time = TimeOnly.FromDateTime(exchangeTimestamp.DateTime);
        var tradeDate = time >= PostmarketClose ? exchangeDate.AddDays(1) : exchangeDate;
        if (!TryClassifyClock(tradeDate, time, out var cohort, out var sequenceMinute))
        {
            resolvedSlot = default;
            return false;
        }

        resolvedSlot = new ResolvedVolumeSlot(
            new VolumeSessionKey(tradeDate, cohort),
            new VolumeSlotKey(cohort, MinutesBetween(TimeOnly.MinValue, time)),
            cohort,
            sequenceMinute,
            timeframe);
        return true;
    }

    private IReadOnlyList<DateOnly>? ResolvePriorTradingSessions(DateOnly currentTradeDate)
    {
        var result = new List<DateOnly>(marketEvidenceProfile.LookbackSessions);
        var cursor = currentTradeDate.AddDays(-1);
        var safetyLimit = marketEvidenceProfile.LookbackSessions * 4 + 31;
        for (var inspected = 0; inspected < safetyLimit && result.Count < marketEvidenceProfile.LookbackSessions; inspected++)
        {
            if (!marketEvidenceProfile.TryResolveSchedule(cursor, out var schedule))
            {
                return null;
            }

            if (schedule.IsTradingDay)
            {
                result.Add(cursor);
            }

            cursor = cursor.AddDays(-1);
        }

        return result.Count == marketEvidenceProfile.LookbackSessions ? result : null;
    }

    private bool TryResolveComparableSlot(
        DateOnly tradeDate,
        ResolvedVolumeSlot currentSlot,
        out int sequenceMinute,
        out DateTimeOffset requiredCoverageUtc)
    {
        if (currentSlot.Cohort == MarketVolumeCohort.Daily)
        {
            if (!marketEvidenceProfile.TryResolveSchedule(tradeDate, out var dailySchedule) ||
                !dailySchedule.IsTradingDay)
            {
                sequenceMinute = default;
                requiredCoverageUtc = default;
                return false;
            }

            sequenceMinute = 0;
            requiredCoverageUtc = ToUtc(tradeDate, TimeOnly.MinValue).Add(currentSlot.Timeframe);
            return true;
        }

        var clock = TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(currentSlot.SlotKey.ClockMinute));
        if (!TryClassifyClock(tradeDate, clock, out var cohort, out sequenceMinute) ||
            cohort != currentSlot.Cohort)
        {
            requiredCoverageUtc = default;
            return false;
        }

        var localDate = currentSlot.Cohort == MarketVolumeCohort.Overnight && clock >= PostmarketClose
            ? tradeDate.AddDays(-1)
            : tradeDate;
        requiredCoverageUtc = ToUtc(localDate, clock).Add(currentSlot.Timeframe);
        return true;
    }

    private bool TryClassifyClock(
        DateOnly tradeDate,
        TimeOnly time,
        out MarketVolumeCohort cohort,
        out int sequenceMinute)
    {
        if (!marketEvidenceProfile.TryResolveSchedule(tradeDate, out var schedule) || !schedule.IsTradingDay)
        {
            cohort = default;
            sequenceMinute = default;
            return false;
        }

        if (time >= PostmarketClose || time < PremarketOpen)
        {
            cohort = MarketVolumeCohort.Overnight;
            sequenceMinute = time >= PostmarketClose
                ? MinutesBetween(PostmarketClose, time)
                : 240 + MinutesBetween(TimeOnly.MinValue, time);
            return true;
        }

        if (time < schedule.RegularOpen)
        {
            cohort = MarketVolumeCohort.Premarket;
            sequenceMinute = MinutesBetween(PremarketOpen, time);
            return true;
        }

        if (time < schedule.RegularClose)
        {
            cohort = MarketVolumeCohort.Regular;
            sequenceMinute = MinutesBetween(schedule.RegularOpen, time);
            return true;
        }

        if (time < PostmarketClose)
        {
            cohort = MarketVolumeCohort.Postmarket;
            sequenceMinute = MinutesBetween(schedule.RegularClose, time);
            return true;
        }

        cohort = default;
        sequenceMinute = default;
        return false;
    }

    private static bool IsDailyTimeframe(string timeframe) =>
        timeframe.EndsWith("d", StringComparison.OrdinalIgnoreCase) ||
        timeframe.EndsWith("w", StringComparison.OrdinalIgnoreCase) ||
        timeframe.EndsWith("mo", StringComparison.OrdinalIgnoreCase);

    private static int MinutesBetween(TimeOnly start, TimeOnly end) =>
        (int)(end.ToTimeSpan() - start.ToTimeSpan()).TotalMinutes;

    private DateTimeOffset ToUtc(DateOnly date, TimeOnly time)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, exchangeTimeZone.GetUtcOffset(local)).ToUniversalTime();
    }

    private static TimeZoneInfo ResolveExchangeTimeZone(string timeZoneId)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException) when (timeZoneId.Equals("America/New_York", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        }
    }

    private readonly record struct VolumeSessionKey(DateOnly TradeDate, MarketVolumeCohort Cohort);

    private readonly record struct VolumeSlotKey(MarketVolumeCohort Cohort, int ClockMinute);

    private readonly record struct SessionVolumeSample(DateOnly TradeDate, decimal Volume);

    private readonly record struct ResolvedVolumeSlot(
        VolumeSessionKey SessionKey,
        VolumeSlotKey SlotKey,
        MarketVolumeCohort Cohort,
        int SequenceMinute,
        TimeSpan Timeframe);

    private sealed class SessionVolumeState
    {
        public SortedDictionary<int, decimal> Slots { get; } = [];

        public DateTimeOffset? CoverageVerifiedThroughUtc { get; set; }
    }

    public sealed record VolumeEvidenceSeries(
        decimal?[] CumulativeRelativeVolume,
        decimal?[] SlotRelativeVolume,
        decimal?[] CumulativeMedianVolume,
        decimal?[] SlotMedianVolume,
        int[] CumulativeSampleCount,
        int[] SlotSampleCount,
        string?[] Cohort)
    {
        public static VolumeEvidenceSeries Unavailable(int count) => new(
            new decimal?[count],
            new decimal?[count],
            new decimal?[count],
            new decimal?[count],
            new int[count],
            new int[count],
            new string?[count]);
    }

    private static decimal Median(decimal[] samples)
    {
        var ordered = samples.Order().ToArray();
        var middle = ordered.Length / 2;
        return ordered.Length % 2 == 0 ? (ordered[middle - 1] + ordered[middle]) / 2m : ordered[middle];
    }

}
