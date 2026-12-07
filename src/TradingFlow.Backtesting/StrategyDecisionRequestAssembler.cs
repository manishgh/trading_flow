using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Discovery;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Abstractions;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Market;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Backtesting;

/// <summary>
/// A session's provisional daily bar and the indicator snapshot computed with it, known at the decision time
/// (DecisionHourDailyBars): the setup evidence of a decision made before the session's final close exists.
/// </summary>
public sealed record ProvisionalSetupObservation(OhlcvBar Bar, IndicatorSnapshot Snapshot);

/// <summary>
/// Converts adapter-owned state into the immutable evidence contract consumed by
/// the strategy kernel. It truncates every series at the decision time so callers
/// cannot accidentally expose future bars to a backtest decision.
/// </summary>
public static class StrategyDecisionRequestAssembler
{
    // Retain at least 45 calendar days (~30+ trading sessions) of auxiliary 5m bars so daily News ORB baselines
    // survive extended-hours feeds (~192 bars/session), holidays, and skipped incomplete opening sessions.
    private const int DailyAuxiliaryFiveMinuteLookbackDays = 45;
    private static readonly ConditionalWeakTable<CatalystEvent, MemoizedCatalystSnapshot> CatalystSnapshotMemo = new();
    private static long catalystHashComputations;

    // Exposes total uncached catalyst SHA-256 snapshot builds for O(articles) memoization verification.
    internal static long CatalystHashComputations => Volatile.Read(ref catalystHashComputations);

    // Freeze completed adapter evidence and preserve the runtime selection mode for isolated Research diagnostics.
    public static StrategyDecisionRequest Create(
        AuthorizedRuntimeStrategy runtimeStrategy,
        string symbol,
        IReadOnlyDictionary<string, IReadOnlyList<OhlcvBar>> barsByTimeframe,
        IReadOnlyDictionary<string, IReadOnlyList<IndicatorSnapshot>> snapshotsByTimeframe,
        IReadOnlyCollection<CatalystEvent> catalysts,
        DateTimeOffset asOfUtc,
        StrategyDiscoveryEvidence discovery,
        StrategyEligibilityEvidence universe,
        StrategyEligibilityEvidence regime,
        StrategyCandidateState candidateState,
        int candidateVersion,
        string setupKey,
        DateTimeOffset discoveryWindowStartUtc,
        DateTimeOffset discoveryWindowEndUtc,
        int requiredWarmupBars,
        Guid runId,
        IReadOnlyList<OhlcvBar>? referenceBars = null,
        IReadOnlyList<DateOnly>? expectedReferenceSessions = null,
        DrawdownDecisionContext? drawdownContext = null,
        HistoricalNewsPresenceContext? historicalNewsPresence = null,
        IntradayBreakoutContext? previousSessionContext = null,
        ProvisionalSetupObservation? provisionalSetup = null,
        IReadOnlyDictionary<DateOnly, MarketSessionSchedule>? sessionSchedules = null,
        IReadOnlyDictionary<string, int>? totalCompletedBarsByTimeframe = null,
        int? maxBarsPerTimeframe = null,
        TimeSpan? maxCatalystLookback = null,
        StrategyEarningsContext? earningsContext = null)
    {
        ArgumentNullException.ThrowIfNull(runtimeStrategy);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(setupKey);
        if (runId == Guid.Empty)
        {
            throw new ArgumentException("Candidate identity requires its owning run ID.", nameof(runId));
        }
        if (maxBarsPerTimeframe is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBarsPerTimeframe), "Bounded lookback cap must be positive when specified.");
        }
        if (maxCatalystLookback is { } catalystLookback && catalystLookback < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCatalystLookback), "Catalyst lookback window cannot be negative.");
        }
        requiredWarmupBars = Math.Max(requiredWarmupBars, runtimeStrategy.Definition.EntryRules.TechnicalFactor?.RequiredCompletedBars ?? 0);
        // The squeeze ranks the previous bar's 20-session Bollinger width among its look-back widths: the earliest of those
        // widths needs 20 completed bars of its own, so look-back + 20 bars must exist before the setup can be judged.
        if (runtimeStrategy.Definition.EntryRules.BollingerSqueezeLookbackBars > 0)
            requiredWarmupBars = Math.Max(requiredWarmupBars, runtimeStrategy.Definition.EntryRules.BollingerSqueezeLookbackBars + 20);
        // Rising/falling SMA-50 requires both the current SMA-50 and the value N bars earlier (50 + N completed bars).
        if (runtimeStrategy.Definition.EntryRules.Sma50RisingLookbackBars > 0)
            requiredWarmupBars = Math.Max(requiredWarmupBars, 50 + runtimeStrategy.Definition.EntryRules.Sma50RisingLookbackBars);
        if (runtimeStrategy.Definition.EntryRules.Sma50FallingLookbackBars > 0)
            requiredWarmupBars = Math.Max(requiredWarmupBars, 50 + runtimeStrategy.Definition.EntryRules.Sma50FallingLookbackBars);
        if (runtimeStrategy.Definition.EntryRules.RequirePriceBelowSma50ForShort || runtimeStrategy.Definition.EntryRules.RequireBounceHighBelowSma50)
            requiredWarmupBars = Math.Max(requiredWarmupBars, 50 + Math.Max(0, runtimeStrategy.Definition.EntryRules.PullbackLookbackBars));
        if (runtimeStrategy.Definition.EntryRules.MinParabolicAtrAboveEma21 is not null)
            requiredWarmupBars = Math.Max(requiredWarmupBars, 22);
        // Strategy-owned ADR% and dollar-volume filters measure a 20-session rolling window matching DailyScreen.
        if (runtimeStrategy.Definition.EntryRules.MinAverageRangePct is not null ||
            runtimeStrategy.Definition.EntryRules.MinAverageDollarVolume is not null)
            requiredWarmupBars = Math.Max(requiredWarmupBars, 20);
        // Daily opening-range volume baseline needs 20 prior sessions plus the signal session (matching LongestIndicatorLookback).
        if (runtimeStrategy.Definition.EntryRules.OpeningRangeMinutes > 0)
            requiredWarmupBars = Math.Max(requiredWarmupBars, 21);
        // ORB needs its three completed five-minute range bars; its twenty-session volume qualification remains in the shared evaluator.
        if (runtimeStrategy.Definition.EntryRules.OpeningRangeBreakout is not null)
            requiredWarmupBars = Math.Max(requiredWarmupBars, 3);
        if (requiredWarmupBars < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(requiredWarmupBars));
        }

        asOfUtc = RequireUtc(asOfUtc, nameof(asOfUtc));
        discoveryWindowStartUtc = RequireUtc(discoveryWindowStartUtc, nameof(discoveryWindowStartUtc));
        discoveryWindowEndUtc = RequireUtc(discoveryWindowEndUtc, nameof(discoveryWindowEndUtc));
        var requiredTimeframes = ResolveRequiredTimeframes(runtimeStrategy.Definition);
        var bars = ImmutableDictionary.CreateBuilder<string, ImmutableArray<OhlcvBar>>(StringComparer.OrdinalIgnoreCase);
        var snapshots = ImmutableDictionary.CreateBuilder<string, ImmutableArray<IndicatorSnapshot>>(StringComparer.OrdinalIgnoreCase);
        var counts = ImmutableDictionary.CreateBuilder<string, int>(StringComparer.OrdinalIgnoreCase);
        var warmups = ImmutableDictionary.CreateBuilder<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var timeframe in requiredTimeframes)
        {
            // Auxiliary 5m bars on a daily strategy supply sub-session opening-range confirmation without allocating
            // 5m IndicatorSnapshots; when absent on early backtest days, treat as empty so counts["5m"] = 0 fails closed.
            var isDailyAuxiliaryFiveMinute =
                runtimeStrategy.Definition.EntryRules.OpeningRangeMinutes > 0 &&
                runtimeStrategy.Definition.Timeframe.Equals("1d", StringComparison.OrdinalIgnoreCase) &&
                timeframe.Equals("5m", StringComparison.OrdinalIgnoreCase);
            var hasBars = barsByTimeframe.TryGetValue(timeframe, out var sourceBars);
            var duration = TimeframeParser.Parse(timeframe);
            if (isDailyAuxiliaryFiveMinute)
            {
                // When bounded slicing is enabled, anchor at min(latestDailyBar.Timestamp, asOfUtc) - 45 calendar days so
                // delayed daily KnownAtUtc, extended-hours bars (~192/day), and skipped incomplete sessions do not truncate baselines.
                DateTimeOffset? auxiliaryMinTimestampUtc = null;
                if (maxBarsPerTimeframe is not null)
                {
                    var dailyAnchorUtc = barsByTimeframe.TryGetValue("1d", out var dailyBars) && dailyBars.Count > 0
                        ? ResolveLatestCompletedTimestampOrDefault(dailyBars, TimeSpan.FromDays(1), asOfUtc)
                        : asOfUtc;
                    auxiliaryMinTimestampUtc = (dailyAnchorUtc < asOfUtc ? dailyAnchorUtc : asOfUtc)
                        .AddDays(-DailyAuxiliaryFiveMinuteLookbackDays);
                }
                var (completedFiveMinuteBars, slicedCount) = hasBars
                    ? SliceCompletedBarsFastOrFallback(sourceBars!, duration, asOfUtc, auxiliaryMinTimestampUtc)
                    : (ImmutableArray<OhlcvBar>.Empty, 0);
                bars[timeframe] = completedFiveMinuteBars;
                snapshots[timeframe] = ImmutableArray<IndicatorSnapshot>.Empty;
                counts[timeframe] = ResolveTotalCompletedCount(timeframe, slicedCount, totalCompletedBarsByTimeframe);
                warmups[timeframe] = Math.Max(2, runtimeStrategy.Definition.EntryRules.OpeningRangeMinutes / 5);
                continue;
            }

            var hasSnapshots = snapshotsByTimeframe.TryGetValue(timeframe, out var sourceSnapshots);
            if (!hasBars || !hasSnapshots)
            {
                throw new InvalidOperationException($"Required timeframe {timeframe} is unavailable for {symbol}.");
            }

            var (completedBars, completedSnapshots, completedTotalCount) = SliceCompletedSeriesFastOrFallback(
                symbol,
                timeframe,
                sourceBars!,
                sourceSnapshots!,
                duration,
                asOfUtc,
                maxBarsPerTimeframe);
            var totalCount = ResolveTotalCompletedCount(timeframe, completedTotalCount, totalCompletedBarsByTimeframe);
            if (provisionalSetup is not null && timeframe.Equals(runtimeStrategy.Definition.Timeframe, StringComparison.OrdinalIgnoreCase))
            {
                (completedBars, completedSnapshots) = AppendProvisional(completedBars, completedSnapshots, provisionalSetup, asOfUtc);
                totalCount = checked(totalCount + 1);
            }
            bars[timeframe] = completedBars;
            snapshots[timeframe] = completedSnapshots;
            counts[timeframe] = totalCount;
            warmups[timeframe] = requiredWarmupBars;
        }

        var setupBars = bars[runtimeStrategy.Definition.Timeframe];
        var setupSnapshots = snapshots[runtimeStrategy.Definition.Timeframe];
        if (setupBars.IsDefaultOrEmpty || setupSnapshots.IsDefaultOrEmpty)
        {
            throw new InvalidOperationException($"No completed setup evidence is available for {symbol} at {asOfUtc:O}.");
        }

        var latestBar = setupBars[^1];
        var latestSnapshot = setupSnapshots[^1];
        var marketState = new StrategyMarketStateEvidence(
            requiredTimeframes.All(timeframe => counts[timeframe] >= warmups[timeframe]),
            EvidenceCanonicalJson.ComputeSha256(new
            {
                symbol,
                asOfUtc,
                series = requiredTimeframes.Select(timeframe => new
                {
                    timeframe,
                    count = counts[timeframe],
                    lastBar = bars[timeframe].LastOrDefault()?.Timestamp,
                    lastSnapshot = snapshots[timeframe].LastOrDefault()?.Timestamp
                })
            }),
            "alpaca",
            latestBar.DataFeed,
            latestBar.AdjustmentPolicy,
            latestSnapshot.MarketEvidenceReliability ?? String.Empty,
            asOfUtc,
            counts.ToImmutable(),
            warmups.ToImmutable());
        var identity = new StrategyCandidateIdentity(
            symbol.Trim().ToUpperInvariant(),
            runtimeStrategy.Identity.ContentSha256,
            setupKey.Trim(),
            discoveryWindowStartUtc,
            discoveryWindowEndUtc);

        return new StrategyDecisionRequest(
            runtimeStrategy.Identity,
            runtimeStrategy.AdmissionProfile,
            runtimeStrategy.Definition,
            new StrategyCandidateSnapshot(
                CreateDeterministicId(new { runId, identity }),
                identity,
                discovery,
                marketState,
                universe,
                regime,
                candidateState,
                candidateVersion),
            bars.ToImmutable(),
            snapshots.ToImmutable(),
            ResolveCatalystSnapshots(catalysts, latestBar.Timestamp.ToUniversalTime(), asOfUtc, maxCatalystLookback),
            asOfUtc,
            runtimeStrategy.Definition.EntryRules.TechnicalFactor?.Metric == TechnicalFactorRules.RelativeRoc
                ? CompletedReferenceBars(referenceBars ?? Array.Empty<OhlcvBar>(), asOfUtc) : null,
            runtimeStrategy.Definition.EntryRules.TechnicalFactor?.Metric == TechnicalFactorRules.RelativeRoc
                ? expectedReferenceSessions?.ToImmutableArray() : null,
            drawdownContext,
            historicalNewsPresence,
            runtimeStrategy.SelectionMode,
            previousSessionContext,
            SessionSchedules: (runtimeStrategy.Definition.EntryRules.OpeningRangeMinutes > 0 ||
                runtimeStrategy.Definition.EntryRules.UsePreviousSessionCloseNewsWindow) && sessionSchedules is not null
                ? sessionSchedules.ToImmutableDictionary()
                : null,
            EarningsContext: earningsContext);
    }

    // Resolves the authoritative total completed count so bounded tail slices keep identical StrategyMarketStateEvidence hashes.
    private static int ResolveTotalCompletedCount(
        string timeframe,
        int observedCompletedCount,
        IReadOnlyDictionary<string, int>? totalCompletedBarsByTimeframe)
    {
        if (totalCompletedBarsByTimeframe is null ||
            !totalCompletedBarsByTimeframe.TryGetValue(timeframe, out var declaredTotal))
        {
            return observedCompletedCount;
        }

        if (declaredTotal < observedCompletedCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(totalCompletedBarsByTimeframe),
                $"Declared completed count {declaredTotal} for {timeframe} cannot be smaller than sliced count {observedCompletedCount}.");
        }

        return declaredTotal;
    }

    // Fast path for already-ordered bar-only auxiliary series (e.g. 5m bars on daily ORB strategies without 5m snapshots),
    // falling back to full causal LINQ filtering and sorting when bars are unordered or contain delayed KnownAtUtc receipts.
    private static (ImmutableArray<OhlcvBar> Bars, int TotalCompletedCount) SliceCompletedBarsFastOrFallback(
        IReadOnlyList<OhlcvBar> sourceBars,
        TimeSpan duration,
        DateTimeOffset asOfUtc,
        DateTimeOffset? minTimestampUtc)
    {
        if (TrySliceCompletedBarsPrefixFast(sourceBars, duration, asOfUtc, minTimestampUtc, out var fastBars, out var totalCount))
        {
            return (fastBars, totalCount);
        }

        var full = sourceBars
            .Where(bar => bar.Timestamp.Add(duration) <= asOfUtc &&
                (bar.KnownAtUtc is null || bar.KnownAtUtc <= asOfUtc))
            .OrderBy(bar => bar.Timestamp)
            .ToArray();
        return (TakeFromTimestamp(full, minTimestampUtc), full.Length);
    }

    // Binary-searches the completed prefix in O(log N), verifies monotonic timestamps and causal KnownAtUtc receipts across
    // the entire completed prefix, and copies only bars at or after minTimestampUtc while reporting the full completed count.
    private static bool TrySliceCompletedBarsPrefixFast(
        IReadOnlyList<OhlcvBar> sourceBars,
        TimeSpan duration,
        DateTimeOffset asOfUtc,
        DateTimeOffset? minTimestampUtc,
        out ImmutableArray<OhlcvBar> completedBars,
        out int totalCompletedCount)
    {
        completedBars = default;
        totalCompletedCount = 0;
        var count = sourceBars.Count;
        if (count == 0)
        {
            completedBars = ImmutableArray<OhlcvBar>.Empty;
            return true;
        }

        var lo = 0;
        var hi = count - 1;
        var prefixLength = 0;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (sourceBars[mid].Timestamp.Add(duration) <= asOfUtc)
            {
                prefixLength = mid + 1;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        var suffixPrev = prefixLength > 0 ? sourceBars[prefixLength - 1].Timestamp : DateTimeOffset.MinValue;
        // Canonical disk series already guarantee strict source ordering; do not reread their future suffix per decision.
        for (var i = prefixLength; sourceBars is not IWindowedCandleSeries && i < count; i++)
        {
            var barTs = sourceBars[i].Timestamp;
            if (barTs <= suffixPrev || barTs.Add(duration) <= asOfUtc)
            {
                return false;
            }

            suffixPrev = barTs;
        }

        if (prefixLength == 0)
        {
            completedBars = ImmutableArray<OhlcvBar>.Empty;
            return true;
        }

        var startIndex = 0;
        if (minTimestampUtc is { } minTs)
        {
            var tLo = 0;
            var tHi = prefixLength - 1;
            startIndex = prefixLength;
            while (tLo <= tHi)
            {
                var mid = tLo + ((tHi - tLo) >> 1);
                if (sourceBars[mid].Timestamp >= minTs)
                {
                    startIndex = mid;
                    tHi = mid - 1;
                }
                else
                {
                    tLo = mid + 1;
                }
            }
        }

        // Canonical disk-backed availability series precompute the monotonic running max of max(barEnd, KnownAtUtc) in O(1);
        // when AvailabilityClocks[startIndex - 1] <= asOfUtc, every bar in [0..startIndex-1] is strictly ordered and causal.
        var previousTimestamp = DateTimeOffset.MinValue;
        var prefixProvenCausal = startIndex > 0 &&
            sourceBars is IWindowedCandleSeries &&
            sourceBars is ICandleAvailabilitySeries availability &&
            availability.AvailabilityClocks[startIndex - 1] <= asOfUtc;
        if (!prefixProvenCausal)
        {
            for (var i = 0; i < startIndex; i++)
            {
                var bar = sourceBars[i];
                if (bar.Timestamp <= previousTimestamp ||
                    bar.Timestamp.Add(duration) > asOfUtc ||
                    (bar.KnownAtUtc is { } knownAt && knownAt > asOfUtc))
                {
                    return false;
                }

                previousTimestamp = bar.Timestamp;
            }
        }
        else
        {
            previousTimestamp = sourceBars[startIndex - 1].Timestamp;
        }

        var sliceLength = prefixLength - startIndex;
        var barBuilder = ImmutableArray.CreateBuilder<OhlcvBar>(sliceLength);
        for (var i = startIndex; i < prefixLength; i++)
        {
            var bar = sourceBars[i];
            if (bar.Timestamp <= previousTimestamp ||
                bar.Timestamp.Add(duration) > asOfUtc ||
                (bar.KnownAtUtc is { } knownAt && knownAt > asOfUtc))
            {
                return false;
            }

            barBuilder.Add(bar);
            previousTimestamp = bar.Timestamp;
        }

        completedBars = barBuilder.MoveToImmutable();
        totalCompletedCount = prefixLength;
        return true;
    }

    // Copies bars at or after minTimestampUtc from an already-ordered array for the fallback path.
    private static ImmutableArray<OhlcvBar> TakeFromTimestamp(OhlcvBar[] bars, DateTimeOffset? minTimestampUtc)
    {
        if (bars.Length == 0) return ImmutableArray<OhlcvBar>.Empty;
        if (minTimestampUtc is not { } minTs) return [.. bars];
        var start = 0;
        while (start < bars.Length && bars[start].Timestamp < minTs) start++;
        if (start >= bars.Length) return ImmutableArray<OhlcvBar>.Empty;
        var builder = ImmutableArray.CreateBuilder<OhlcvBar>(bars.Length - start);
        for (var i = start; i < bars.Length; i++) builder.Add(bars[i]);
        return builder.MoveToImmutable();
    }

    // Fast path for already-ordered, timestamp-aligned bar/snapshot series (avoiding O(M log M) LINQ sorting and
    // tuple allocations on every daily evaluation when 5m bars are attached). Falls back to full LINQ sort +
    // RequireCausalSnapshotAlignment if the input is unordered, misaligned, or contains a receipt-delayed bar.
    private static (ImmutableArray<OhlcvBar> Bars, ImmutableArray<IndicatorSnapshot> Snapshots, int TotalCompletedCount) SliceCompletedSeriesFastOrFallback(
        string symbol,
        string timeframe,
        IReadOnlyList<OhlcvBar> sourceBars,
        IReadOnlyList<IndicatorSnapshot> sourceSnapshots,
        TimeSpan duration,
        DateTimeOffset asOfUtc,
        int? maxBars)
    {
        if (TrySliceAlignedPrefixFast(sourceBars, sourceSnapshots, duration, asOfUtc, maxBars, out var fastBars, out var fastSnapshots, out var totalCount))
        {
            return (fastBars, fastSnapshots, totalCount);
        }

        var completedBars = sourceBars
            .Where(bar => bar.Timestamp.Add(duration) <= asOfUtc &&
                (bar.KnownAtUtc is null || bar.KnownAtUtc <= asOfUtc))
            .OrderBy(bar => bar.Timestamp)
            .ToImmutableArray();
        var completedSnapshots = sourceSnapshots
            .Where(snapshot => snapshot.Timestamp.Add(duration) <= asOfUtc &&
                (snapshot.AvailableAtUtc is null || snapshot.AvailableAtUtc <= asOfUtc))
            .OrderBy(snapshot => snapshot.Timestamp)
            .ToImmutableArray();
        RequireCausalSnapshotAlignment(symbol, timeframe, sourceBars, completedBars, completedSnapshots, duration, asOfUtc);
        var fullCount = Math.Min(completedBars.Length, completedSnapshots.Length);
        return (TakeTail(completedBars, maxBars), TakeTail(completedSnapshots, maxBars), fullCount);
    }

    // Attempts a single-pass O(K) bounded tail slice when sourceBars and sourceSnapshots have matching counts, strictly
    // ascending aligned timestamps, no later bar completes at or before asOfUtc, and no completed bar has KnownAtUtc > asOfUtc.
    private static bool TrySliceAlignedPrefixFast(
        IReadOnlyList<OhlcvBar> sourceBars,
        IReadOnlyList<IndicatorSnapshot> sourceSnapshots,
        TimeSpan duration,
        DateTimeOffset asOfUtc,
        int? maxBars,
        out ImmutableArray<OhlcvBar> completedBars,
        out ImmutableArray<IndicatorSnapshot> completedSnapshots,
        out int totalCompletedCount)
    {
        completedBars = default;
        completedSnapshots = default;
        totalCompletedCount = 0;
        var count = sourceBars.Count;
        if (count != sourceSnapshots.Count)
        {
            return false;
        }

        if (count == 0)
        {
            completedBars = ImmutableArray<OhlcvBar>.Empty;
            completedSnapshots = ImmutableArray<IndicatorSnapshot>.Empty;
            return true;
        }

        // Binary-search the end of the completed prefix (assuming ascending order; verified right below).
        var lo = 0;
        var hi = count - 1;
        var prefixLength = 0;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (sourceBars[mid].Timestamp.Add(duration) <= asOfUtc)
            {
                prefixLength = mid + 1;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        // Confirm the suffix is also strictly ascending and never completes at or before asOfUtc so an out-of-order
        // bar in the tail always falls back to the full sort + alignment check.
        var suffixPrev = prefixLength > 0 ? sourceBars[prefixLength - 1].Timestamp : DateTimeOffset.MinValue;
        // Validate only consumed aligned observations for an immutable canonical source; arbitrary callers retain full checks.
        for (var i = prefixLength; sourceBars is not IWindowedCandleSeries && i < count; i++)
        {
            var barTs = sourceBars[i].Timestamp;
            if (barTs <= suffixPrev ||
                sourceSnapshots[i].Timestamp != barTs ||
                barTs.Add(duration) <= asOfUtc)
            {
                return false;
            }

            suffixPrev = barTs;
        }

        var startIndex = maxBars is { } cap && prefixLength > cap ? prefixLength - cap : 0;
        var sliceLength = prefixLength - startIndex;
        var barBuilder = ImmutableArray.CreateBuilder<OhlcvBar>(sliceLength);
        var snapshotBuilder = ImmutableArray.CreateBuilder<IndicatorSnapshot>(sliceLength);
        var previousTimestamp = DateTimeOffset.MinValue;
        // Canonical disk-backed bar + snapshot pairs are strictly 1-to-1 aligned and share monotonic AvailabilityClocks;
        // when AvailabilityClocks[startIndex - 1] <= asOfUtc, every bar/snapshot in [0..startIndex-1] is proven causal in O(1).
        var prefixProvenCausal = startIndex > 0 &&
            sourceBars is IWindowedCandleSeries &&
            sourceBars is ICandleAvailabilitySeries availability &&
            sourceSnapshots is ICanonicalAlignedSnapshotSeries &&
            availability.AvailabilityClocks[startIndex - 1] <= asOfUtc;
        if (!prefixProvenCausal)
        {
            for (var i = 0; i < startIndex; i++)
            {
                var bar = sourceBars[i];
                var snap = sourceSnapshots[i];
                if (bar.Timestamp <= previousTimestamp ||
                    snap.Timestamp != bar.Timestamp ||
                    snap.AvailableAtUtc > asOfUtc ||
                    bar.Timestamp.Add(duration) > asOfUtc ||
                    (bar.KnownAtUtc is { } knownAt && knownAt > asOfUtc))
                {
                    return false;
                }

                previousTimestamp = bar.Timestamp;
            }
        }
        else
        {
            previousTimestamp = sourceBars[startIndex - 1].Timestamp;
        }

        for (var i = startIndex; i < prefixLength; i++)
        {
            var bar = sourceBars[i];
            var snap = sourceSnapshots[i];
            if (bar.Timestamp <= previousTimestamp ||
                snap.Timestamp != bar.Timestamp ||
                snap.AvailableAtUtc > asOfUtc ||
                bar.Timestamp.Add(duration) > asOfUtc ||
                (bar.KnownAtUtc is { } knownAt && knownAt > asOfUtc))
            {
                return false;
            }

            barBuilder.Add(bar);
            snapshotBuilder.Add(snap);
            previousTimestamp = bar.Timestamp;
        }

        completedBars = barBuilder.MoveToImmutable();
        completedSnapshots = snapshotBuilder.MoveToImmutable();
        totalCompletedCount = prefixLength;
        return true;
    }

    // Copies only the final maxBars items of an already-ordered sequence when a bounded tail cap is active.
    private static ImmutableArray<T> TakeTail<T>(IReadOnlyList<T> items, int? maxBars)
    {
        if (items.Count == 0) return ImmutableArray<T>.Empty;
        if (maxBars is not { } cap || items.Count <= cap)
        {
            return items is ImmutableArray<T> immutable ? immutable : [.. items];
        }

        var builder = ImmutableArray.CreateBuilder<T>(cap);
        for (var i = items.Count - cap; i < items.Count; i++)
        {
            builder.Add(items[i]);
        }
        return builder.MoveToImmutable();
    }

    // A snapshot can depend on an earlier unavailable bar; timestamp filtering cannot reconstruct those indicator dependencies.
    private static void RequireCausalSnapshotAlignment(string symbol, string timeframe, IReadOnlyList<OhlcvBar> sourceBars,
        ImmutableArray<OhlcvBar> completedBars, ImmutableArray<IndicatorSnapshot> completedSnapshots,
        TimeSpan duration, DateTimeOffset asOfUtc)
    {
        var lastSnapshot = completedSnapshots.LastOrDefault()?.Timestamp;
        var hiddenDependency = sourceBars.FirstOrDefault(bar => bar.Timestamp.Add(duration) <= asOfUtc &&
            bar.KnownAtUtc is { } receipt && receipt > asOfUtc && lastSnapshot is { } latest && bar.Timestamp <= latest);
        if (hiddenDependency is null && completedBars.Length == completedSnapshots.Length &&
            completedBars.Zip(completedSnapshots).All(pair => pair.First.Timestamp == pair.Second.Timestamp)) return;
        var detail = hiddenDependency is null
            ? "completed bars and indicator snapshots do not contain the same ordered source observations"
            : $"source {hiddenDependency.Timestamp:O} is not known until {hiddenDependency.KnownAtUtc:O}, so its dependent indicator snapshots cannot be used";
        throw new InvalidOperationException($"point_in_time_indicator_snapshots_unavailable: {symbol} {timeframe} at {asOfUtc:O}: {detail}.");
    }

    /// <summary>
    /// Appends a session's provisional setup bar and its snapshot (decision-hour timing) after the completed series. The bar
    /// must be known exactly at the decision time and open after the last completed bar; nothing later is ever appended.
    /// </summary>
    private static (ImmutableArray<OhlcvBar> Bars, ImmutableArray<IndicatorSnapshot> Snapshots) AppendProvisional(
        ImmutableArray<OhlcvBar> completedBars, ImmutableArray<IndicatorSnapshot> completedSnapshots,
        ProvisionalSetupObservation provisional, DateTimeOffset asOfUtc)
    {
        if (provisional.Bar.KnownAtUtc != asOfUtc || provisional.Snapshot.Timestamp != provisional.Bar.Timestamp ||
            provisional.Bar.Timestamp >= asOfUtc || completedBars.LastOrDefault() is { } last && last.Timestamp >= provisional.Bar.Timestamp)
            throw new InvalidOperationException("A provisional setup bar must be known at the decision time and follow the completed bars.");
        return (completedBars.Add(provisional.Bar), completedSnapshots.Add(provisional.Snapshot));
    }

    public static async ValueTask<DrawdownDecisionContext?> ResolveDrawdownContextAsync(
        IStrategyDecisionContextProvider? provider, string symbol, DateTimeOffset asOfUtc,
        IReadOnlyDictionary<string, IReadOnlyList<OhlcvBar>> barsByTimeframe, string mode,
        CancellationToken cancellationToken = default)
    {
        if (provider is null) return null;
        var daily = barsByTimeframe.TryGetValue("1d", out var source) ? source : Array.Empty<OhlcvBar>();
        var completed = daily.Where(bar => bar.Timestamp.AddDays(1) <= asOfUtc &&
            (bar.KnownAtUtc is null || bar.KnownAtUtc <= asOfUtc)).OrderBy(bar => bar.Timestamp).ToImmutableArray();
        return await provider.ResolveAsync(new(symbol, RequireUtc(asOfUtc, nameof(asOfUtc)), completed, mode), cancellationToken);
    }

    private static ImmutableArray<OhlcvBar> CompletedReferenceBars(IReadOnlyList<OhlcvBar> source, DateTimeOffset asOfUtc) =>
        source.Where(bar => bar.Timestamp.AddDays(1) <= asOfUtc && (bar.KnownAtUtc is null || bar.KnownAtUtc <= asOfUtc))
            .GroupBy(bar => bar.Timestamp).OrderBy(group => group.Key).Select(group =>
            {
                var latestKnown = group.Max(bar => bar.KnownAtUtc ?? bar.Timestamp.AddDays(1));
                var versions = group.Where(bar => (bar.KnownAtUtc ?? bar.Timestamp.AddDays(1)) == latestKnown).Distinct().ToArray();
                if (versions.Length != 1) throw new InvalidDataException("Benchmark revision order is ambiguous.");
                return versions[0];
            }).ToImmutableArray();

    public static AuthorizedRuntimeStrategy CreateBacktestRuntimeStrategy(
        StrategyDefinition strategy,
        StrategyArtifactCatalog strategyArtifacts)
    {
        var exact = strategyArtifacts.GetSnapshot().ExecutableArtifacts
            .SingleOrDefault(artifact => artifact.ResolvedStrategy == strategy);
        var admissionProfile = exact?.AdmissionProfile ?? StrategyAdmissionProfiles.DeterministicV1;
        var semanticVersion = exact?.Identity.SemanticVersion ?? "0.0.0-backtest";
        var identity = exact?.Identity ?? new StrategyArtifactIdentity(
            strategy.StrategyId,
            semanticVersion,
            EvidenceCanonicalJson.ComputeSha256(new CanonicalStrategyDocument(
                strategy.StrategyId,
                semanticVersion,
                strategy,
                admissionProfile)));
        return new AuthorizedRuntimeStrategy(
            identity,
            StrategySelectionMode.Backtest,
            strategy,
            admissionProfile);
    }

    public static StrategyDiscoveryEvidence CreateBacktestDiscovery(
        string symbol,
        string setupKey,
        DateTimeOffset observedAtUtc,
        DateTimeOffset expiresAtUtc)
    {
        var evidence = new
        {
            source = "backtest_candidate_journal",
            symbol = symbol.Trim().ToUpperInvariant(),
            setupKey,
            observedAtUtc,
            expiresAtUtc
        };
        return new StrategyDiscoveryEvidence(
            CreateDeterministicId(evidence),
            1,
            false,
            true,
            observedAtUtc,
            expiresAtUtc,
            ["backtest_candidate_journal"],
            EvidenceCanonicalJson.ComputeSha256(evidence));
    }

    public static StrategyDiscoveryEvidence CreateLiveDiscovery(
        ActiveDiscoveryAggregate aggregate)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        return new StrategyDiscoveryEvidence(
            aggregate.AggregateId,
            aggregate.Version,
            true,
            true,
            aggregate.LastObservedAtUtc.ToUniversalTime(),
            aggregate.ExpiresAtUtc.ToUniversalTime(),
            aggregate.Sources
                .Select(source => $"{source.SourceKind}:{source.SourceKey}")
                .OrderBy(source => source, StringComparer.Ordinal)
                .ToImmutableArray(),
            EvidenceCanonicalJson.ComputeSha256(aggregate));
    }

    public static StrategyDiscoveryEvidence CreateConfiguredLiveDiscovery(
        Guid runId,
        string symbol,
        DateTimeOffset observedAtUtc,
        DateTimeOffset expiresAtUtc)
    {
        var evidence = new
        {
            source = "configured_run_universe",
            runId,
            symbol = symbol.Trim().ToUpperInvariant(),
            observedAtUtc,
            expiresAtUtc
        };
        return new StrategyDiscoveryEvidence(
            CreateDeterministicId(evidence),
            1,
            false,
            true,
            observedAtUtc,
            expiresAtUtc,
            ["configured_run_universe"],
            EvidenceCanonicalJson.ComputeSha256(evidence));
    }

    public static StrategyDiscoveryEvidence CreateAlertDiscovery(
        Guid runId,
        string symbol,
        string source,
        DateTimeOffset observedAtUtc,
        DateTimeOffset expiresAtUtc)
    {
        var evidence = new
        {
            source = source.Trim().ToLowerInvariant(),
            runId,
            symbol = symbol.Trim().ToUpperInvariant(),
            observedAtUtc,
            expiresAtUtc
        };
        return new StrategyDiscoveryEvidence(
            CreateDeterministicId(evidence),
            1,
            false,
            true,
            observedAtUtc,
            expiresAtUtc,
            [$"alert:{source.Trim().ToLowerInvariant()}"],
            EvidenceCanonicalJson.ComputeSha256(evidence));
    }

    // Projects a completed setup signal onto the planner's validated execution stop-context snapshot, preserving
    // volatility units (ATR and, when enabled, MTR-14) and binding the resolved structural stop price.
    // Fails closed if StopContextIndex is out of bounds for full-series inputs, or translates StopContextIndex
    // by (totalSnapshotCount - executionSnapshots.Count) when the caller explicitly passes a bounded tail slice.
    public static TradeSignal CreateExecutionSignal(
        TradeSignal signal,
        StrategyOrderPlan orderPlan,
        IReadOnlyList<IndicatorSnapshot> executionSnapshots,
        int? totalSnapshotCount = null)
    {
        var duration = TimeframeParser.Parse(orderPlan.ExecutionTimeframe);
        // The actionable decision can be later than its completed stop context.
        // Use the planner's context instead of inventing a bar from trigger time.
        var executionSnapshot = ResolveExecutionSnapshot(executionSnapshots, orderPlan, totalSnapshotCount);
        if (executionSnapshot is null)
            throw new InvalidOperationException("Triggered execution context is unavailable.");
        if (executionSnapshot.Timestamp != orderPlan.StopContextTimestampUtc ||
            !executionSnapshot.Timeframe.Equals(orderPlan.ExecutionTimeframe, StringComparison.OrdinalIgnoreCase) ||
            executionSnapshot.Timestamp.Add(duration) > orderPlan.TriggeredAtUtc ||
            executionSnapshot.AvailableAtUtc > orderPlan.TriggeredAtUtc ||
            executionSnapshot.CurrentPrice != orderPlan.TriggerReferencePrice)
            throw new InvalidOperationException("Triggered execution context is mismatched or not completed before the decision.");
        return signal with
        {
            Timestamp = executionSnapshot.Timestamp,
            Timeframe = executionSnapshot.Timeframe,
            CurrentPrice = orderPlan.TriggerReferencePrice,
            CurrentVolume = executionSnapshot.CurrentVolume,
            CurrentRsi = executionSnapshot.Rsi ?? signal.CurrentRsi,
            CurrentAtr = executionSnapshot.Atr ?? signal.CurrentAtr,
            CurrentMtr14 = signal.CurrentMtr14 is not null ? executionSnapshot.Mtr14 ?? signal.CurrentMtr14 : null,
            SetupStructuralStopPrice = orderPlan.InitialStopPrice
        };
    }

    // Resolves the exact stop-context snapshot in O(1) via direct index validation for full-series inputs,
    // or offset-translated index validation when a bounded tail slice is supplied with totalSnapshotCount.
    private static IndicatorSnapshot? ResolveExecutionSnapshot(
        IReadOnlyList<IndicatorSnapshot> executionSnapshots,
        StrategyOrderPlan orderPlan,
        int? totalSnapshotCount)
    {
        int localIndex;
        if (totalSnapshotCount is { } total)
        {
            if (total < executionSnapshots.Count)
            {
                return null;
            }

            localIndex = orderPlan.StopContextIndex - (total - executionSnapshots.Count);
        }
        else
        {
            localIndex = orderPlan.StopContextIndex;
        }

        if (localIndex < 0 || localIndex >= executionSnapshots.Count)
        {
            return null;
        }

        return executionSnapshots[localIndex];
    }

    // Finds the latest completed bar timestamp at or before asOfUtc to anchor auxiliary lookback windows without future leakage.
    private static DateTimeOffset ResolveLatestCompletedTimestampOrDefault(
        IReadOnlyList<OhlcvBar> bars,
        TimeSpan duration,
        DateTimeOffset asOfUtc)
    {
        for (var i = bars.Count - 1; i >= 0; i--)
        {
            var bar = bars[i];
            if (bar.Timestamp.Add(duration) <= asOfUtc && (bar.KnownAtUtc is null || bar.KnownAtUtc <= asOfUtc))
            {
                return bar.Timestamp.ToUniversalTime();
            }
        }

        return asOfUtc;
    }

    public static Guid CreateDeterministicId(object value)
    {
        var hash = SHA256.HashData(EvidenceCanonicalJson.SerializeToUtf8Bytes(value));
        return new Guid(hash.AsSpan(0, 16));
    }

    public static string CreateSetupKey(
        string strategyId,
        string signalTimeframe,
        DateTimeOffset signalBarTimestamp) =>
        $"{strategyId.Trim()}:{signalTimeframe.Trim().ToLowerInvariant()}:" +
        $"{signalBarTimestamp.ToUniversalTime():O}";

    // Resolves memoized catalyst snapshots, optionally restricted to [min(latestBarTimestampUtc, asOfUtc) - maxCatalystLookback, asOfUtc]
    // while preserving observed-receipt (DecisionAvailableAt), historical-delay (Timestamp), and revision (UpdatedAt) clocks.
    // Anchoring the start at latestBarTimestampUtc prevents delayed daily bar KnownAtUtc from dropping valid fresh-news vetoes.
    private static ImmutableArray<StrategyCatalystSnapshot> ResolveCatalystSnapshots(
        IReadOnlyCollection<CatalystEvent> catalysts,
        DateTimeOffset latestBarTimestampUtc,
        DateTimeOffset asOfUtc,
        TimeSpan? maxCatalystLookback)
    {
        if (catalysts.Count == 0)
        {
            return ImmutableArray<StrategyCatalystSnapshot>.Empty;
        }

        if (maxCatalystLookback is { } lookback && lookback == TimeSpan.Zero)
        {
            return ImmutableArray<StrategyCatalystSnapshot>.Empty;
        }

        var windowAnchorUtc = latestBarTimestampUtc < asOfUtc ? latestBarTimestampUtc : asOfUtc;
        if (catalysts is BacktestCatalystHistory.Series series)
        {
            var seriesSnapshots = maxCatalystLookback is { } window
                ? series.ReadSnapshotsInWindow(windowAnchorUtc - window, asOfUtc, ToCatalystSnapshot)
                : series.ReadAllSnapshots(ToCatalystSnapshot);
            return seriesSnapshots.Count == 0
                ? ImmutableArray<StrategyCatalystSnapshot>.Empty
                : [.. seriesSnapshots];
        }

        var windowStartUtc = maxCatalystLookback is { } span ? windowAnchorUtc - span : (DateTimeOffset?)null;
        var builder = ImmutableArray.CreateBuilder<StrategyCatalystSnapshot>();
        foreach (var catalyst in catalysts)
        {
            if (windowStartUtc is { } start && !IsWithinCatalystWindow(catalyst, start, asOfUtc))
            {
                continue;
            }

            var snapshot = ToCatalystSnapshot(catalyst);
            if (snapshot is not null)
            {
                builder.Add(snapshot);
            }
        }

        return builder.ToImmutable();
    }

    // Matches BacktestCatalystHistory's triple-clock window check so observed-receipt, historical-delay, and updated articles stay visible.
    private static bool IsWithinCatalystWindow(CatalystEvent catalyst, DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        var published = catalyst.Timestamp.ToUniversalTime();
        var updated = (catalyst.UpdatedAt ?? catalyst.Timestamp).ToUniversalTime();
        var available = (catalyst.DecisionAvailableAt ?? catalyst.Timestamp).ToUniversalTime();
        return (available >= startUtc && available <= endUtc) ||
            (published >= startUtc && published <= endUtc) ||
            (updated >= startUtc && updated <= endUtc);
    }

    // Memoizes StrategyCatalystSnapshot per CatalystEvent reference so SHA-256 digests are computed once per article instead of once per decision bar.
    private static StrategyCatalystSnapshot? ToCatalystSnapshot(CatalystEvent catalyst) =>
        CatalystSnapshotMemo.GetValue(catalyst, static item => new MemoizedCatalystSnapshot(ComputeCatalystSnapshotUncached(item))).Snapshot;

    /// <summary>Reason why a loaded catalyst cannot be converted into a causal <see cref="StrategyCatalystSnapshot"/>.</summary>
    internal enum CatalystDropReason
    {
        None = 0,
        MissingReceivedAt = 1,
        MissingDecisionAvailableAt = 2,
        MissingClassificationVersion = 3,
        MissingAvailabilityEvidence = 4,
        DecisionBeforeReceived = 5
    }

    // Classifies why a catalyst fails causal snapshot admissibility (single source of truth for filtering and diagnostics).
    internal static CatalystDropReason ClassifyCatalystDropReason(CatalystEvent catalyst)
    {
        if (catalyst.ReceivedAt is not { } receivedAt)
        {
            return CatalystDropReason.MissingReceivedAt;
        }

        if (catalyst.DecisionAvailableAt is not { } decisionKnownAt)
        {
            return CatalystDropReason.MissingDecisionAvailableAt;
        }

        if (String.IsNullOrWhiteSpace(catalyst.ClassificationVersion))
        {
            return CatalystDropReason.MissingClassificationVersion;
        }

        if (String.IsNullOrWhiteSpace(catalyst.DecisionAvailabilityEvidence ?? catalyst.AvailabilityEvidence))
        {
            return CatalystDropReason.MissingAvailabilityEvidence;
        }

        if (decisionKnownAt < receivedAt)
        {
            return CatalystDropReason.DecisionBeforeReceived;
        }

        return CatalystDropReason.None;
    }

    // Accumulates causal catalyst admissibility and per-reason drop counts so batch and streaming paths share one tally rule.
    internal struct CatalystFilterTally
    {
        public int TotalLoaded { get; private set; }
        public int UsableCount { get; private set; }
        public int DroppedMissingReceivedAt { get; private set; }
        public int DroppedMissingDecisionAvailableAt { get; private set; }
        public int DroppedMissingClassificationVersion { get; private set; }
        public int DroppedMissingAvailabilityEvidence { get; private set; }
        public int DroppedDecisionBeforeReceived { get; private set; }

        // Classifies one catalyst article and increments the matching admissibility counter using checked arithmetic.
        public void Record(CatalystEvent catalyst)
        {
            TotalLoaded = checked(TotalLoaded + 1);
            switch (ClassifyCatalystDropReason(catalyst))
            {
                case CatalystDropReason.None:
                    UsableCount = checked(UsableCount + 1);
                    break;
                case CatalystDropReason.MissingReceivedAt:
                    DroppedMissingReceivedAt = checked(DroppedMissingReceivedAt + 1);
                    break;
                case CatalystDropReason.MissingDecisionAvailableAt:
                    DroppedMissingDecisionAvailableAt = checked(DroppedMissingDecisionAvailableAt + 1);
                    break;
                case CatalystDropReason.MissingClassificationVersion:
                    DroppedMissingClassificationVersion = checked(DroppedMissingClassificationVersion + 1);
                    break;
                case CatalystDropReason.MissingAvailabilityEvidence:
                    DroppedMissingAvailabilityEvidence = checked(DroppedMissingAvailabilityEvidence + 1);
                    break;
                case CatalystDropReason.DecisionBeforeReceived:
                    DroppedDecisionBeforeReceived = checked(DroppedDecisionBeforeReceived + 1);
                    break;
            }
        }

        // Merges a per-ticker tally into a run-wide accumulator using checked integer addition.
        public void Merge(CatalystFilterTally other)
        {
            TotalLoaded = checked(TotalLoaded + other.TotalLoaded);
            UsableCount = checked(UsableCount + other.UsableCount);
            DroppedMissingReceivedAt = checked(DroppedMissingReceivedAt + other.DroppedMissingReceivedAt);
            DroppedMissingDecisionAvailableAt = checked(DroppedMissingDecisionAvailableAt + other.DroppedMissingDecisionAvailableAt);
            DroppedMissingClassificationVersion = checked(DroppedMissingClassificationVersion + other.DroppedMissingClassificationVersion);
            DroppedMissingAvailabilityEvidence = checked(DroppedMissingAvailabilityEvidence + other.DroppedMissingAvailabilityEvidence);
            DroppedDecisionBeforeReceived = checked(DroppedDecisionBeforeReceived + other.DroppedDecisionBeforeReceived);
        }

        // Projects accumulated counters to the immutable diagnostics contract.
        public readonly CatalystFilterDiagnostics ToDiagnostics() => new(
            TotalLoaded,
            UsableCount,
            DroppedMissingReceivedAt,
            DroppedMissingDecisionAvailableAt,
            DroppedMissingClassificationVersion,
            DroppedMissingAvailabilityEvidence,
            DroppedDecisionBeforeReceived);
    }

    // Summarizes loaded vs causally usable catalysts and per-reason drop counts for a collection of CatalystEvents.
    internal static CatalystFilterDiagnostics SummarizeCatalystFiltering(IEnumerable<CatalystEvent> catalysts)
    {
        var tally = new CatalystFilterTally();
        foreach (var catalyst in catalysts)
        {
            tally.Record(catalyst);
        }

        return tally.ToDiagnostics();
    }

    // Computes canonical provider/revision/dedup SHA-256 digests for a single catalyst article.
    private static StrategyCatalystSnapshot? ComputeCatalystSnapshotUncached(CatalystEvent catalyst)
    {
        if (ClassifyCatalystDropReason(catalyst) != CatalystDropReason.None)
        {
            return null;
        }

        var receivedAt = catalyst.ReceivedAt!.Value;
        var decisionKnownAt = catalyst.DecisionAvailableAt!.Value;

        Interlocked.Increment(ref catalystHashComputations);
        var provider = catalyst.Provider?.Trim().ToLowerInvariant() ?? "unknown";
        var articleId = !String.IsNullOrWhiteSpace(catalyst.ExternalId)
            ? catalyst.ExternalId.Trim()
            : EvidenceCanonicalJson.ComputeSha256(new
            {
                provider,
                catalyst.Ticker,
                catalyst.Timestamp,
                catalyst.Headline,
                catalyst.Url
            });
        var revision = EvidenceCanonicalJson.ComputeSha256(catalyst);
        var deduplicationKey = EvidenceCanonicalJson.ComputeSha256(new
        {
            provider,
            ticker = catalyst.Ticker.Trim().ToUpperInvariant(),
            headline = catalyst.Headline.Trim().ToUpperInvariant(),
            catalyst.Url
        });
        return new StrategyCatalystSnapshot(
            provider,
            articleId,
            revision,
            catalyst.Timestamp.ToUniversalTime(),
            catalyst.UpdatedAt?.ToUniversalTime(),
            receivedAt.ToUniversalTime(),
            decisionKnownAt.ToUniversalTime(),
            catalyst.ClassificationVersion!,
            catalyst.DecisionAvailabilityEvidence ?? catalyst.AvailabilityEvidence!,
            deduplicationKey,
            catalyst);
    }

    // Ephemeron-compatible reference box caching a CatalystEvent's nullable StrategyCatalystSnapshot in ConditionalWeakTable.
    private sealed class MemoizedCatalystSnapshot(StrategyCatalystSnapshot? snapshot)
    {
        public StrategyCatalystSnapshot? Snapshot { get; } = snapshot;
    }

    /// <summary>Returns exactly the setup, execution, enabled confluence, and daily sub-session confirmation timeframes consumed by the shared decision kernel.</summary>
    public static string[] ResolveRequiredTimeframes(StrategyDefinition strategy)
    {
        var timeframes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            strategy.Timeframe,
            strategy.Execution.Timeframe
        };
        if (strategy.Confluence.Enabled)
        {
            timeframes.Add(strategy.Confluence.Timeframe);
        }

        if (strategy.EntryRules.OpeningRangeMinutes > 0)
        {
            timeframes.Add("5m");
        }

        return timeframes.OrderBy(TimeframeParser.Parse).ToArray();
    }

    /// <summary>
    /// Returns only the timeframes whose <see cref="IndicatorSnapshot"/> series are required by <paramref name="strategy"/>
    /// (setup, execution, and enabled confluence), excluding bar-only auxiliary timeframes such as daily 5-minute ORB bars.
    /// </summary>
    public static string[] ResolveIndicatorTimeframes(StrategyDefinition strategy)
    {
        var timeframes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            strategy.Timeframe,
            strategy.Execution.Timeframe
        };
        if (strategy.Confluence.Enabled)
        {
            timeframes.Add(strategy.Confluence.Timeframe);
        }

        return timeframes.OrderBy(TimeframeParser.Parse).ToArray();
    }

    private static DateTimeOffset RequireUtc(DateTimeOffset value, string name) =>
        value != default && value.Offset == TimeSpan.Zero
            ? value
            : throw new InvalidOperationException($"{name} must be UTC.");
}
