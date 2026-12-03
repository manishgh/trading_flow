using TradingFlow.Domain.Market;
using TradingFlow.Engine.Market;

namespace TradingFlow.Engine.Indicators;

/// <summary>
/// Ordered completed-bar RVOL for one symbol and timeframe. Retains only the configured
/// exchange-session window. Corrections older than the latest bar require a new state and replay.
/// </summary>
public sealed class IncrementalVolumeEvidenceState
{
    private static readonly TimeOnly PremarketOpen = new(4, 0);
    private static readonly TimeOnly PostmarketClose = new(20, 0);
    private readonly MarketEvidenceProfile marketEvidenceProfile;
    private readonly TimeZoneInfo exchangeTimeZone;
    private readonly Dictionary<VolumeSessionKey, SessionVolumeState> sessions = [];
    private DateOnly? activeTradeDate;
    private IReadOnlyList<DateOnly>? priorTradingSessions;
    private string? ticker;
    private string? timeframe;
    private DateTimeOffset? latestTimestamp;
    private string? dataFeed;
    private string? adjustmentPolicy;
    private bool mixedFeed;
    private bool mixedAdjustment;

    // Optional admission facts preserve the batch engine's whole-series refusal when a later candle changes source basis.
    public IncrementalVolumeEvidenceState(MarketEvidenceProfile profile, MarketSourceBasis? sourceBasis = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        marketEvidenceProfile = profile;
        exchangeTimeZone = ResolveExchangeTimeZone(profile.ExchangeTimeZone);
        dataFeed = sourceBasis?.DataFeed;
        adjustmentPolicy = sourceBasis?.AdjustmentPolicy;
        mixedFeed = sourceBasis?.HasMixedFeeds ?? false;
        mixedAdjustment = sourceBasis?.HasMixedAdjustments ?? false;
    }

    public int RetainedSessionCount => sessions.Count;
    public int RetainedSlotCount => sessions.Values.Sum(session => session.Points.Count);

    /// <summary>Consumes each close once; a same-timestamp replacement updates that last slot.</summary>
    public VolumeEvidence Append(OhlcvBar bar)
    {
        ArgumentNullException.ThrowIfNull(bar);
        if (ticker is not null && (!ticker.Equals(bar.Ticker, StringComparison.OrdinalIgnoreCase) ||
            !String.Equals(timeframe, bar.Timeframe, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("RVOL state belongs to one symbol and timeframe.", nameof(bar));
        }
        if (latestTimestamp is { } latest && bar.Timestamp < latest)
        {
            throw new InvalidOperationException("An older candle correction requires rebuilding RVOL state in timestamp order.");
        }

        ticker ??= bar.Ticker;
        timeframe ??= bar.Timeframe;
        latestTimestamp = bar.Timestamp;
        var feed = Normalize(bar.DataFeed);
        var adjustment = Normalize(bar.AdjustmentPolicy);
        mixedFeed |= dataFeed is not null && dataFeed != feed;
        mixedAdjustment |= adjustmentPolicy is not null && adjustmentPolicy != adjustment;
        dataFeed ??= feed;
        adjustmentPolicy ??= adjustment;
        var reliability = ResolveReliability();
        var outputFeed = mixedFeed ? "mixed" : dataFeed;
        var outputAdjustment = mixedAdjustment ? "mixed" : adjustmentPolicy;
        var unavailable = new VolumeEvidence(null, null, null, null, 0, 0, null,
            marketEvidenceProfile.Version, marketEvidenceProfile.MinimumValidSamples,
            outputFeed!, outputAdjustment!, reliability, [], []);
        if (!TryResolveVolumeSlot(bar, out var slot))
        {
            return unavailable;
        }

        AdvanceSessionWindow(slot.SessionKey.TradeDate);
        if (!sessions.TryGetValue(slot.SessionKey, out var session))
        {
            session = new SessionVolumeState();
            sessions.Add(slot.SessionKey, session);
        }
        session.Append(slot.SequenceMinute, slot.SlotKey.ClockMinute, bar);
        if (reliability != "verified_same_feed")
        {
            return unavailable;
        }

        var cumulativeSamples = new List<VolumeBaselineSample>(marketEvidenceProfile.LookbackSessions);
        var slotSamples = new List<VolumeBaselineSample>(marketEvidenceProfile.LookbackSessions);
        if (priorTradingSessions is not null)
        {
            foreach (var date in priorTradingSessions)
            {
                if (!sessions.TryGetValue(new VolumeSessionKey(date, slot.Cohort), out var prior))
                {
                    continue;
                }
                // Interval observations do not require cumulative coverage, matching the frozen engine.
                if (prior.ClockPoints.TryGetValue(slot.SlotKey.ClockMinute, out var interval))
                {
                    slotSamples.Add(Sample(date, slot.Cohort, interval, prior, cumulative: false));
                }
                if (TryResolveComparableSlot(date, slot, out var sequence, out var coverageRequired) &&
                    prior.CoverageVerifiedThroughUtc is { } coverage && coverage >= coverageRequired &&
                    prior.TryGetPrefix(sequence, out var prefix))
                {
                    cumulativeSamples.Add(Sample(date, slot.Cohort, prefix, prior, cumulative: true));
                }
            }
        }

        var cumulativeMedian = Median(cumulativeSamples);
        var slotMedian = Median(slotSamples);
        var current = session.Points[^1].CumulativeVolume;
        return unavailable with
        {
            CumulativeRelativeVolume = cumulativeMedian is { } cm ? RelativeVolume.Ratio(current, cm) : null,
            SlotRelativeVolume = slotMedian is { } sm ? RelativeVolume.Ratio(bar.Volume, sm) : null,
            CumulativeMedianVolume = cumulativeMedian,
            SlotMedianVolume = slotMedian,
            CumulativeSampleCount = cumulativeSamples.Count,
            SlotSampleCount = slotSamples.Count,
            Cohort = slot.Cohort.ToString().ToLowerInvariant(),
            CumulativeSamples = cumulativeSamples.AsReadOnly(),
            SlotSamples = slotSamples.AsReadOnly()
        };
    }

    private void AdvanceSessionWindow(DateOnly tradeDate)
    {
        if (activeTradeDate == tradeDate)
        {
            return;
        }
        activeTradeDate = tradeDate;
        priorTradingSessions = ResolvePriorTradingSessions(tradeDate);
        // The reference refuses the entire baseline if any requested calendar date is unknown.
        // Keep the same finite calendar search horizon in that case, so a later covered date can recover.
        var oldest = priorTradingSessions is { Count: > 0 }
            ? priorTradingSessions[^1]
            : tradeDate.AddDays(-(marketEvidenceProfile.LookbackSessions * 4 + 31));
        foreach (var key in sessions.Keys.Where(key => key.TradeDate < oldest).ToArray())
        {
            sessions.Remove(key);
        }
    }

    private decimal? Median(List<VolumeBaselineSample> samples) =>
        samples.Count < marketEvidenceProfile.MinimumValidSamples
            ? null
            : RelativeVolume.Baseline(samples.Select(sample => sample.Volume).ToArray(), VolumeBaselineAverage.Median);

    private static VolumeBaselineSample Sample(DateOnly date, MarketVolumeCohort cohort,
        VolumePoint point, SessionVolumeState session, bool cumulative) => new(
            date, cohort.ToString().ToLowerInvariant(), point.Bar.Timestamp,
            cumulative ? point.CumulativeVolume : point.Bar.Volume,
            cumulative ? point.CumulativeKnownAtUtc : point.Bar.KnownAtUtc,
            session.CoverageVerifiedThroughUtc, session.CoverageKnownAtUtc,
            cumulative ? session.Points[0].Bar.Timestamp : point.Bar.Timestamp,
            cumulative ? point.ContributorCount : 1,
            point.Bar.DataFeed, point.Bar.AdjustmentPolicy);

    private static string Normalize(string? value) =>
        String.IsNullOrWhiteSpace(value) ? "unspecified" : value.Trim().ToLowerInvariant();

    private string ResolveReliability()
    {
        if (mixedFeed) return "mixed_feed";
        if (dataFeed == "unspecified") return "feed_unspecified";
        if (!String.Equals(dataFeed, marketEvidenceProfile.OperationalRules.RequiredDataFeed, StringComparison.OrdinalIgnoreCase))
            return "unexpected_feed";
        if (mixedAdjustment) return "mixed_adjustment_policy";
        if (adjustmentPolicy == "unspecified") return "adjustment_policy_unspecified";
        return String.Equals(adjustmentPolicy, marketEvidenceProfile.OperationalRules.RequiredAdjustmentPolicy, StringComparison.OrdinalIgnoreCase)
            ? "verified_same_feed" : "unexpected_adjustment_policy";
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
    private readonly record struct ResolvedVolumeSlot(VolumeSessionKey SessionKey, VolumeSlotKey SlotKey,
        MarketVolumeCohort Cohort, int SequenceMinute, TimeSpan Timeframe);
    private sealed record VolumePoint(int SequenceMinute, OhlcvBar Bar, decimal CumulativeVolume,
        DateTimeOffset? CumulativeKnownAtUtc, int ContributorCount);

    private sealed class SessionVolumeState
    {
        public List<VolumePoint> Points { get; } = [];
        public Dictionary<int, VolumePoint> ClockPoints { get; } = [];
        public DateTimeOffset? CoverageVerifiedThroughUtc { get; private set; }
        public DateTimeOffset? CoverageKnownAtUtc { get; private set; }

        public void Append(int sequence, int clockMinute, OhlcvBar bar)
        {
            if (Points.Count > 0 && Points[^1].SequenceMinute == sequence)
            {
                Points.RemoveAt(Points.Count - 1);
            }
            var previous = Points.Count > 0 ? Points[^1] : null;
            var knownAt = previous is null ? bar.KnownAtUtc :
                previous.CumulativeKnownAtUtc is null || bar.KnownAtUtc is null
                    ? null : Later(previous.CumulativeKnownAtUtc, bar.KnownAtUtc);
            var point = new VolumePoint(sequence, bar, (previous?.CumulativeVolume ?? 0m) + bar.Volume,
                knownAt, (previous?.ContributorCount ?? 0) + 1);
            Points.Add(point);
            ClockPoints[clockMinute] = point;
            if (bar.CoverageVerifiedThroughUtc is { } verified &&
                (CoverageVerifiedThroughUtc is null || verified > CoverageVerifiedThroughUtc))
            {
                CoverageVerifiedThroughUtc = verified.ToUniversalTime();
                CoverageKnownAtUtc = bar.KnownAtUtc;
            }
        }

        public bool TryGetPrefix(int sequence, out VolumePoint point)
        {
            var left = 0;
            var right = Points.Count - 1;
            var found = -1;
            while (left <= right)
            {
                var middle = left + (right - left) / 2;
                if (Points[middle].SequenceMinute <= sequence)
                {
                    found = middle;
                    left = middle + 1;
                }
                else
                {
                    right = middle - 1;
                }
            }
            point = found >= 0 ? Points[found] : null!;
            return found >= 0;
        }

        private static DateTimeOffset? Later(DateTimeOffset? left, DateTimeOffset? right) =>
            left is null ? right : right is null ? left : left > right ? left : right;
    }
}

/// <summary>One exact baseline contribution and the source timing used to make it eligible.</summary>
public sealed record VolumeBaselineSample(DateOnly TradeDate, string Cohort, DateTimeOffset LastBarTimestamp,
    decimal Volume, DateTimeOffset? KnownAtUtc, DateTimeOffset? CoverageVerifiedThroughUtc,
    DateTimeOffset? CoverageKnownAtUtc, DateTimeOffset FirstBarTimestamp, int ContributorCount,
    string DataFeed, string AdjustmentPolicy);

/// <summary>Immutable interval and cumulative same-time evidence for one completed candle.</summary>
public sealed record VolumeEvidence(decimal? CumulativeRelativeVolume, decimal? SlotRelativeVolume,
    decimal? CumulativeMedianVolume, decimal? SlotMedianVolume, int CumulativeSampleCount, int SlotSampleCount,
    string? Cohort, string ProfileVersion, int MinimumSamples, string DataFeed, string AdjustmentPolicy,
    string Reliability, IReadOnlyList<VolumeBaselineSample> CumulativeSamples, IReadOnlyList<VolumeBaselineSample> SlotSamples)
{
    public IndicatorSnapshot ApplyTo(IndicatorSnapshot snapshot) => snapshot with
    {
        RelativeVolume = CumulativeRelativeVolume,
        SlotRelativeVolume = SlotRelativeVolume,
        CumulativeSameTimeMedianVolume = CumulativeMedianVolume,
        SlotMedianVolume = SlotMedianVolume,
        RelativeVolumeSampleCount = CumulativeSampleCount,
        SlotRelativeVolumeSampleCount = SlotSampleCount,
        RelativeVolumeCohort = Cohort,
        MarketEvidenceProfileVersion = ProfileVersion,
        RelativeVolumeMinimumSamples = MinimumSamples,
        DataFeed = DataFeed,
        AdjustmentPolicy = AdjustmentPolicy,
        MarketEvidenceReliability = Reliability
    };
}
