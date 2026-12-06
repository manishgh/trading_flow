using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Data.Evidence;
using TradingFlow.Data.Evidence.Parquet;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Domain.Research;
using TradingFlow.Engine.Indicators;
using TradingFlow.Engine.Research;
using TradingFlow.Engine.Storage;

namespace TradingFlow.Tests;

/// <summary>
/// The read-only evidence-catalog adapter of research-screen runs (design Part 2, item 2) and the coverage rule that checks
/// only member sessions (Part 1, item 7). Every catalog here is a synthetic fixture in a temporary folder.
/// </summary>
public sealed class EvidenceCatalogMarketDataProviderTests
{
    private static readonly DateTimeOffset Open = new(2026, 10, 1, 13, 30, 0, TimeSpan.Zero);

    // The adapter returns exactly the stored bars of the asked stock, timeframe and range, in time order, and archives a
    // receipt naming the dataset and partitions it read.
    [Fact]
    public async Task ReturnsExactStoredBarsInOrderWithAReceipt()
    {
        using var catalog = new SyntheticEvidenceCatalog();
        var (provider, config) = await catalog.ProviderAsync(new string('a', 64));

        var bars = new List<OhlcvBar>();
        await foreach (var bar in provider.GetBarsAsync(["ABC"], ["5m"], Open, Open.AddMinutes(10), default)) bars.Add(bar);
        var capture = await provider.CaptureHistoricalBarsAsync("ABC", "5m", Open, Open.AddMinutes(15), 100, default);

        Assert.Equal([Open, Open.AddMinutes(5)], bars.Select(bar => bar.Timestamp));
        Assert.Equal((100m, 101m, 99m, 100.5m, 1000m, "sip", "raw"), (bars[0].Open, bars[0].High, bars[0].Low, bars[0].Close, bars[0].Volume,
            bars[0].DataFeed, bars[0].AdjustmentPolicy));
        Assert.Equal(3, capture.Bars.Count);
        Assert.All(capture.Bars, bar => Assert.Equal("ABC", bar.Ticker));
        var receipt = Assert.Single(capture.Evidence.Responses);
        using var payload = JsonDocument.Parse(await File.ReadAllBytesAsync(receipt.PayloadPath));
        Assert.Equal(config.FiveMinuteDatasetIds.Single(), payload.RootElement.GetProperty("sources")[0].GetProperty("DatasetId").GetString());
        Assert.Equal(3, payload.RootElement.GetProperty("rows").GetInt32());
        var daily = await provider.CaptureHistoricalBarsAsync("ABC", "1d", Open.AddDays(-4), Open.AddDays(1), 100, default);
        Assert.Equal(3, daily.Bars.Count);
    }

    // Hourly bars frozen in providers.evidence_catalog.hourly_datasets are served like five-minute ones, in time order, and an
    // hourly dataset collected for another list is refused; without hourly datasets an hourly request finds no bars.
    [Fact]
    public async Task ServesFrozenHourlyBarsOfTheScreensListOnly()
    {
        using var catalog = new SyntheticEvidenceCatalog();
        var list = new string('a', 64);
        var (_, config) = await catalog.ProviderAsync(list);
        var fourteen = new DateTimeOffset(2026, 10, 1, 18, 0, 0, TimeSpan.Zero);
        var hourly = await catalog.BarsAsync("1h", list, [SyntheticEvidenceCatalog.Row("ABC", "1h", fourteen.AddHours(1), 101m),
            SyntheticEvidenceCatalog.Row("ABC", "1h", fourteen, 100m)]);
        var other = await catalog.BarsAsync("1h", new string('b', 64), [SyntheticEvidenceCatalog.Row("ABC", "1h", fourteen, 100m)]);
        var provider = catalog.Provider(config with { HourlyDatasetIds = [hourly.DatasetId] });

        var bars = new List<OhlcvBar>();
        await foreach (var bar in provider.GetBarsAsync(["ABC"], ["1h"], fourteen, fourteen.AddHours(2), default)) bars.Add(bar);
        var none = new List<OhlcvBar>();
        await foreach (var bar in catalog.Provider(config).GetBarsAsync(["ABC"], ["1h"], fourteen, fourteen.AddHours(2), default)) none.Add(bar);

        Assert.Equal([(fourteen, "1h", 100m), (fourteen.AddHours(1), "1h", 101m)], bars.Select(bar => (bar.Timestamp, bar.Timeframe, bar.Open)));
        Assert.Empty(none);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in catalog.Provider(config with { HourlyDatasetIds = [other.DatasetId] })
                               .GetBarsAsync(["ABC"], ["1h"], fourteen, fourteen.AddHours(2), default)) { }
        });
    }

    // A dataset whose manifest no longer produces its frozen ID, or a five-minute dataset not collected for the run's ranked
    // list, is refused; the calendar is refused past its recorded coverage instead of reading those days as closed.
    [Fact]
    public async Task RefusesAChangedDatasetAndACalendarThatDoesNotReachTheWindowEnd()
    {
        using var catalog = new SyntheticEvidenceCatalog();
        var (provider, config) = await catalog.ProviderAsync(new string('a', 64));
        var swapped = new EvidenceCatalogMarketDataProvider(config,
            (id, _) => Task.FromResult<EvidenceDatasetManifest?>(catalog.Datasets[config.DailyDatasetId]), catalog.Reader,
            new FileSystemRawArchiveWriter(new RawArchiveOptions(catalog.RawRoot)));
        var otherList = new EvidenceCatalogMarketDataProvider(config with { RankedListSha256 = new string('b', 64) },
            catalog.GetAsync, catalog.Reader, new FileSystemRawArchiveWriter(new RawArchiveOptions(catalog.RawRoot)));

        await Assert.ThrowsAsync<InvalidDataException>(() => swapped.CaptureHistoricalBarsAsync("ABC", "5m", Open, Open.AddHours(1), 100, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => otherList.CaptureHistoricalBarsAsync("ABC", "5m", Open, Open.AddHours(1), 100, default));
        var sessions = await provider.LoadMarketSessionSchedulesAsync(new(2026, 9, 28), new(2026, 10, 4), default);
        Assert.True(sessions[new(2026, 10, 1)].IsTradingDay);
        Assert.Equal(new TimeOnly(9, 30), sessions[new(2026, 10, 1)].RegularOpen);
        Assert.False(sessions[new(2026, 10, 3)].IsTradingDay);
        var beyond = await Assert.ThrowsAsync<InvalidDataException>(() => provider.LoadMarketSessionSchedulesAsync(new(2026, 10, 1), new(2026, 10, 20), default));
        Assert.Contains("covers", beyond.Message, StringComparison.Ordinal);
    }

    // The provider factory builds the adapter for market_data.provider evidence_catalog without creating any HTTP client,
    // and the adapter holds no network client at all.
    [Fact]
    public void ProviderFactory_CreatesTheAdapterWithoutAnyNetworkClient()
    {
        var created = 0;
        var providers = new ConfiguredDataProviders(() => throw new InvalidOperationException("no credentials"),
            () => throw new InvalidOperationException("no Finviz"), () => null, () => { created++; return new HttpClient(); });
        var config = new EvidenceCatalogProviderConfig(Path.Combine(Path.GetTempPath(), "absent-" + Guid.NewGuid().ToString("N"), "catalog.db"),
            Path.Combine(Path.GetTempPath(), "absent-objects"), new string('a', 64), "daily", "sessions", ["five"], ["one"]);
        var run = new TradingFlow.Engine.Configuration.SimpleYamlReader().ReadBacktestRun(
            RetiredStrategyFixtures.Profile("orb-published-recipe-whole-market-profile.yaml")) with
        { Provider = EvidenceCatalogMarketDataProvider.ProviderName, Providers = new(new("sip"), config) };

        var provider = providers.CreateMarket(run, new Moq.Mock<IRawArchiveWriter>(Moq.MockBehavior.Strict).Object);

        var evidenceProvider = Assert.IsType<EvidenceCatalogMarketDataProvider>(provider);
        Assert.Equal("evidence-catalog-market-bars-v2", evidenceProvider.HistoricalParserVersion);
        Assert.Equal(0, created);
        Assert.DoesNotContain(typeof(EvidenceCatalogMarketDataProvider).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic),
            field => typeof(HttpClient).IsAssignableFrom(field.FieldType));
        Assert.Equal(4_500_000, run.Engine.MaxRetainedReplayBars);
    }

    // With member sessions only those sessions (and each one's previous session) must be complete: a non-member session with
    // no bars at all fails nothing, while a missing bar on a member session still fails from that bar.
    [Theory]
    [InlineData(null, "2026-07-06T13:30:00Z")]
    [InlineData("2026-07-02", null)]
    [InlineData("2026-07-02,2026-07-06", "2026-07-06T13:30:00Z")]
    [InlineData("2026-07-02;gap", "2026-07-02T14:00:00Z")]
    public void Coverage_ChecksOnlyMemberSessions(string? members, string? expected)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        DateOnly[] trading = [new(2026, 7, 1), new(2026, 7, 2), new(2026, 7, 6)];
        var schedules = Enumerable.Range(0, 6).Select(day => new DateOnly(2026, 7, 1).AddDays(day))
            .ToDictionary(day => day, day => trading.Contains(day) ? MarketSessionSchedule.RegularDay(day) : MarketSessionSchedule.Closed(day));
        var sessions = trading[..2].ToDictionary(day => day, day => Enumerable.Range(0, 78)
            .Select(slot => new OhlcvBar("ABC", new DateTimeOffset(day.ToDateTime(new TimeOnly(13, 30)), TimeSpan.Zero).AddMinutes(slot * 5), "5m",
                10m, 11m, 9m, 10m, 100m, "sip", "raw")).ToArray());
        if (members?.EndsWith(";gap", StringComparison.Ordinal) == true)
            sessions[trading[1]] = sessions[trading[1]].Where(bar => bar.Timestamp != new DateTimeOffset(2026, 7, 2, 14, 0, 0, TimeSpan.Zero)).ToArray();
        var memberSet = members?.Split(';')[0].Split(',').Select(DateOnly.Parse).ToHashSet();
        var prior = new Dictionary<DateOnly, DateOnly> { [trading[1]] = trading[0], [trading[2]] = trading[1] };

        var boundary = BacktestRunner.FindIntradaySourceGap(sessions, schedules, prior, zone,
            new DateTimeOffset(2026, 7, 2, 13, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 7, 6, 20, 0, 0, TimeSpan.Zero), null, memberSet);

        Assert.Equal(expected is null ? null : DateTimeOffset.Parse(expected), boundary);
        Assert.Equal(trading.ToHashSet(), BacktestRunner.IntradayRequiredSessions(new HashSet<DateOnly> { trading[2] }, schedules, prior, 2).ToHashSet());
    }

    // The real opening-bar collection stores one partition per session and batch, so one stock sits in several partitions:
    // the ranking reads every partition's 09:30 bar, and the adapter merges them in time order.
    [Fact]
    public async Task OpeningVolumes_ReadAStockStoredInTwoPartitions()
    {
        using var catalog = new SyntheticEvidenceCatalog();
        var first = new DateTimeOffset(2026, 9, 30, 13, 30, 0, TimeSpan.Zero);
        var dataset = await catalog.BarsAsync("5m", new string('a', 64), [SyntheticEvidenceCatalog.Row("ABC", "5m", first, 10m, volume: 500),
            SyntheticEvidenceCatalog.Row("ABC", "5m", first.AddDays(1), 11m, volume: 700)], partitionPerSession: true);

        var volumes = await TradingFlow.Cli.DailyRankingOutput.ReadOpeningVolumesAsync(catalog.Reader, dataset, default);

        Assert.Equal(2, dataset.Partitions.Count);
        Assert.Equal((500m, 700m), (volumes[("sec-abc", new DateOnly(2026, 9, 30))], volumes[("sec-abc", new DateOnly(2026, 10, 1))]));
    }

    // Orders triggering at the same time are admitted by published rank: rank 1 scores highest; an unranked stock scores zero.
    [Fact]
    public void RankSelectionScore_PutsRankOneFirst()
    {
        var day = new DateOnly(2026, 10, 1);
        var ranks = new Dictionary<(string, DateOnly), int> { [("AAA", day)] = 1, [("BBB", day)] = 2 };

        Assert.Equal((1m, 0.5m, 0m), (BacktestRunner.RankSelectionScore(ranks, "aaa", day), BacktestRunner.RankSelectionScore(ranks, "BBB", day),
            BacktestRunner.RankSelectionScore(ranks, "CCC", day)));
    }

    // Verified catalog bars carry CoverageVerifiedThroughUtc from partition provenance, clamped to slice end and any
    // active protected holdout boundary so cached partition metadata never leaks future coverage.
    [Fact]
    public async Task StampsAndClampsCoverageVerifiedThroughUtc_ToPartitionEndSliceEndAndProtectedCutoff()
    {
        using var catalog = new SyntheticEvidenceCatalog();
        var (provider, config) = await catalog.ProviderAsync(new string('a', 64));
        var dailyPartition = Assert.Single(catalog.Datasets[config.DailyDatasetId].Partitions);
        var partitionEndUtc = dailyPartition.Provenance.RequestedEndUtc.ToUniversalTime(); // 2026-10-01T04:00:00Z

        // Slice end beyond partition end -> stamped with partition's RequestedEndUtc (never exceeds provenance).
        var fullCapture = await provider.CaptureHistoricalBarsAsync(
            "ABC", "1d", new DateTimeOffset(2026, 9, 28, 4, 0, 0, TimeSpan.Zero), partitionEndUtc.AddDays(5), 100, default);
        Assert.Equal(3, fullCapture.Bars.Count);
        Assert.All(fullCapture.Bars, bar => Assert.Equal(partitionEndUtc, bar.CoverageVerifiedThroughUtc));

        // Earlier slice end on the same cached provider -> clamped to slice end (cached partition does not leak later coverage).
        var earlierEndUtc = new DateTimeOffset(2026, 9, 30, 12, 0, 0, TimeSpan.Zero);
        var clampedCapture = await provider.CaptureHistoricalBarsAsync(
            "ABC", "1d", new DateTimeOffset(2026, 9, 28, 4, 0, 0, TimeSpan.Zero), earlierEndUtc, 100, default);
        Assert.Equal(3, clampedCapture.Bars.Count);
        Assert.All(clampedCapture.Bars, bar => Assert.Equal(earlierEndUtc, bar.CoverageVerifiedThroughUtc));

        // Re-reading the full slice on the same provider proves PartitionCache entries were not mutated by the clamped slice.
        var reReadFullCapture = await provider.CaptureHistoricalBarsAsync(
            "ABC", "1d", new DateTimeOffset(2026, 9, 28, 4, 0, 0, TimeSpan.Zero), partitionEndUtc.AddDays(5), 100, default);
        Assert.Equal(3, reReadFullCapture.Bars.Count);
        Assert.All(reReadFullCapture.Bars, bar => Assert.Equal(partitionEndUtc, bar.CoverageVerifiedThroughUtc));

        // Protected holdout boundary after partition MaximumSourceTimestampUtc (13:45Z) but earlier than partition
        // RequestedEndUtc (next day 13:40Z) -> passes holdout guard and clamps CoverageVerifiedThroughUtc to ProtectedCutoff.
        var fiveMinutePartition = Assert.Single(catalog.Datasets[config.FiveMinuteDatasetIds.Single()].Partitions,
            partition => partition.Provenance.Symbols.Contains("ABC", StringComparer.Ordinal));
        var protectedCutoffUtc = Open.AddHours(6); // 2026-10-01T19:30:00Z, strictly between 13:45Z and RequestedEndUtc
        Assert.True(fiveMinutePartition.MaximumSourceTimestampUtc < protectedCutoffUtc);
        Assert.True(protectedCutoffUtc < fiveMinutePartition.Provenance.RequestedEndUtc);
        var devProvider = provider.BeforeProtectedObservations(protectedCutoffUtc);
        var devBars = new List<OhlcvBar>();
        await foreach (var bar in devProvider.GetBarsAsync(
            ["ABC"], ["5m"], Open, fiveMinutePartition.Provenance.RequestedEndUtc.AddDays(1), default))
        {
            devBars.Add(bar);
        }
        Assert.Equal(3, devBars.Count);
        Assert.All(devBars, bar => Assert.Equal(protectedCutoffUtc, bar.CoverageVerifiedThroughUtc));
    }

    // Feeding 25+ daily bars read from EvidenceCatalogMarketDataProvider into IncrementalVolumeEvidenceState and
    // IndicatorEngine yields a valid 20-sample daily RVOL instead of rvol_baseline_not_ready; clamping sliceEnd mid-day
    // before priorBar.Timestamp + 1d causes both to fail closed (RelativeVolume == null).
    [Fact]
    public async Task DailyCatalogBars_YieldValid20SampleDailyRvolInVolumeStateAndIndicatorEngine()
    {
        using var catalog = new SyntheticEvidenceCatalog();
        var ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var tradingDays = new List<DateOnly>();
        for (var day = new DateOnly(2026, 8, 3); tradingDays.Count < 25; day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                tradingDays.Add(day);
        }

        var rows = tradingDays.Select((day, index) =>
        {
            var startUtc = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), ny), TimeSpan.Zero);
            var volume = index == tradingDays.Count - 1 ? 2_500_000L : 1_000_000L;
            return SyntheticEvidenceCatalog.Row("ABC", "1d", startUtc, 100m + index, volume: volume);
        }).ToArray();

        var daily = await catalog.BarsAsync("1d", null, rows);
        var sessions = await catalog.SessionsAsync(tradingDays[0].AddDays(-5), tradingDays[^1].AddDays(5));
        var config = new EvidenceCatalogProviderConfig(catalog.CatalogPath, catalog.ObjectRoot, new string('a', 64),
            daily.DatasetId, sessions.DatasetId, [], []);
        var provider = catalog.Provider(config);

        var sliceStart = rows[0].BarStartUtc;
        var sliceEnd = rows[^1].BarStartUtc.AddDays(1);
        var bars = new List<OhlcvBar>();
        await foreach (var bar in provider.GetBarsAsync(["ABC"], ["1d"], sliceStart, sliceEnd, default))
        {
            bars.Add(bar);
        }

        Assert.Equal(25, bars.Count);
        var schedules = await provider.LoadMarketSessionSchedulesAsync(tradingDays[0], tradingDays[^1], default);
        var profile = new MarketEvidenceProfile(
            MarketEvidenceProfile.ProductionVersion,
            MarketEvidenceProfile.DefaultLookbackSessions,
            MarketEvidenceProfile.DefaultMinimumValidSamples,
            "America/New_York",
            schedules,
            MarketEvidenceOperationalRules.Production with { RequiredAdjustmentPolicy = "raw" },
            allowStandardWeekdayFallback: false);

        var volumeState = new IncrementalVolumeEvidenceState(profile);
        VolumeEvidence? lastEvidence = null;
        foreach (var bar in bars)
        {
            lastEvidence = volumeState.Append(bar);
        }

        Assert.NotNull(lastEvidence);
        Assert.Equal("verified_same_feed", lastEvidence!.Reliability);
        Assert.Equal(20, lastEvidence.CumulativeSampleCount);
        Assert.Equal(2.5m, lastEvidence.CumulativeRelativeVolume);

        var snapshots = new IndicatorEngine(profile).Compute(bars);
        var lastSnapshot = snapshots[^1];
        Assert.Equal(20, lastSnapshot.RelativeVolumeSampleCount);
        Assert.Equal(2.5m, lastSnapshot.RelativeVolume);
        Assert.Equal("verified_same_feed", lastSnapshot.MarketEvidenceReliability);

        // Clamping sliceEnd mid-day on the prior bar (< priorBar.Timestamp + 1d) withholds verified completion for that
        // prior session, leaving only 19 verified baseline sessions so both IncrementalVolumeEvidenceState and
        // IndicatorEngine fail closed with RelativeVolume == null on the final bar.
        var midDayBeforePriorCompleteUtc = rows[^2].BarStartUtc.AddHours(12);
        Assert.True(midDayBeforePriorCompleteUtc < rows[^2].BarStartUtc.AddDays(1));
        var clampedPriorBars = new List<OhlcvBar>();
        await foreach (var bar in provider.GetBarsAsync(["ABC"], ["1d"], sliceStart, midDayBeforePriorCompleteUtc, default))
        {
            clampedPriorBars.Add(bar);
        }
        Assert.Equal(24, clampedPriorBars.Count);
        Assert.All(clampedPriorBars, bar => Assert.Equal(midDayBeforePriorCompleteUtc, bar.CoverageVerifiedThroughUtc));
        var mixedBars = clampedPriorBars.Append(bars[^1]).ToArray();

        var clampedState = new IncrementalVolumeEvidenceState(profile);
        VolumeEvidence? clampedEvidence = null;
        foreach (var bar in mixedBars)
        {
            clampedEvidence = clampedState.Append(bar);
        }
        Assert.NotNull(clampedEvidence);
        Assert.Equal(19, clampedEvidence!.CumulativeSampleCount);
        Assert.Null(clampedEvidence.CumulativeRelativeVolume);

        var clampedSnapshots = new IndicatorEngine(profile).Compute(mixedBars);
        Assert.Equal(19, clampedSnapshots[^1].RelativeVolumeSampleCount);
        Assert.Null(clampedSnapshots[^1].RelativeVolume);
    }

    // Feeding 21 regular sessions of 5m catalog bars whose per-session partition RequestedEndUtc equals the session's
    // regular close (16:00 NY) yields valid 20-sample intraday 5m RVOL in IncrementalVolumeEvidenceState and IndicatorEngine.
    [Fact]
    public async Task FiveMinuteCatalogBars_YieldValid20SampleIntradayRvolInVolumeStateAndIndicatorEngine()
    {
        using var catalog = new SyntheticEvidenceCatalog();
        var ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var rankedList = new string('a', 64);
        var tradingDays = new List<DateOnly>();
        for (var day = new DateOnly(2026, 8, 3); tradingDays.Count < 21; day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                tradingDays.Add(day);
        }

        DateTimeOffset AtNy(DateOnly day, int hour, int minute) =>
            new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(new TimeOnly(hour, minute)), ny), TimeSpan.Zero);

        var dailyRows = tradingDays.Select((day, idx) =>
            SyntheticEvidenceCatalog.Row("ABC", "1d", AtNy(day, 0, 0), 100m + idx, volume: 1_000_000L)).ToArray();
        var fiveMinuteRows = new List<MarketBarEvidenceRow>();
        for (var s = 0; s < tradingDays.Count; s++)
        {
            var day = tradingDays[s];
            var barVolume = s == tradingDays.Count - 1 ? 30_000L : 10_000L;
            for (var slot = 0; slot < 3; slot++)
            {
                fiveMinuteRows.Add(SyntheticEvidenceCatalog.Row("ABC", "5m", AtNy(day, 9, 30 + (slot * 5)), 100m + s, volume: barVolume));
            }
        }

        var daily = await catalog.BarsAsync("1d", null, dailyRows);
        var fiveMinute = await catalog.BarsAsync("5m", rankedList, fiveMinuteRows, partitionPerSession: true,
            requestedEndUtc: day => AtNy(day, 16, 0));
        var sessions = await catalog.SessionsAsync(tradingDays[0].AddDays(-5), tradingDays[^1].AddDays(5));
        var config = new EvidenceCatalogProviderConfig(catalog.CatalogPath, catalog.ObjectRoot, rankedList,
            daily.DatasetId, sessions.DatasetId, [fiveMinute.DatasetId], []);
        var provider = catalog.Provider(config);

        var bars = new List<OhlcvBar>();
        await foreach (var bar in provider.GetBarsAsync(["ABC"], ["5m"], AtNy(tradingDays[0], 9, 30), AtNy(tradingDays[^1], 16, 0), default))
        {
            bars.Add(bar);
        }

        Assert.Equal(21 * 3, bars.Count);
        // Each 5m bar carries its session partition's regular close (16:00 NY) as CoverageVerifiedThroughUtc.
        for (var i = 0; i < bars.Count; i++)
        {
            var expectedClose = AtNy(tradingDays[i / 3], 16, 0);
            Assert.Equal(expectedClose, bars[i].CoverageVerifiedThroughUtc);
        }

        var schedules = await provider.LoadMarketSessionSchedulesAsync(tradingDays[0], tradingDays[^1], default);
        var profile = new MarketEvidenceProfile(
            MarketEvidenceProfile.ProductionVersion,
            MarketEvidenceProfile.DefaultLookbackSessions,
            MarketEvidenceProfile.DefaultMinimumValidSamples,
            "America/New_York",
            schedules,
            MarketEvidenceOperationalRules.Production with { RequiredAdjustmentPolicy = "raw" },
            allowStandardWeekdayFallback: false);

        var volumeState = new IncrementalVolumeEvidenceState(profile);
        VolumeEvidence? lastEvidence = null;
        foreach (var bar in bars)
        {
            lastEvidence = volumeState.Append(bar);
        }

        Assert.NotNull(lastEvidence);
        Assert.Equal("verified_same_feed", lastEvidence!.Reliability);
        Assert.Equal(20, lastEvidence.CumulativeSampleCount);
        Assert.Equal(3.0m, lastEvidence.CumulativeRelativeVolume);

        var snapshots = new IndicatorEngine(profile).Compute(bars);
        var lastSnapshot = snapshots[^1];
        Assert.Equal(20, lastSnapshot.RelativeVolumeSampleCount);
        Assert.Equal(3.0m, lastSnapshot.RelativeVolume);
        Assert.Equal("verified_same_feed", lastSnapshot.MarketEvidenceReliability);
    }

    // ReadPartitionAsync fails closed when any stored bar starts at or after its partition's provenance RequestedEndUtc.
    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task GetBarsAsync_ThrowsInvalidDataWhenPartitionContainsBarAtOrAfterProvenanceRequestedEndUtc(int minutesPastRequestedEnd)
    {
        using var catalog = new SyntheticEvidenceCatalog();
        var (_, config) = await catalog.ProviderAsync(new string('a', 64));
        var dailyPartition = Assert.Single(catalog.Datasets[config.DailyDatasetId].Partitions);
        var outOfBoundsBar = SyntheticEvidenceCatalog.Row(
            "ABC", "1d", dailyPartition.Provenance.RequestedEndUtc.AddMinutes(minutesPastRequestedEnd), 100m);
        var provider = new EvidenceCatalogMarketDataProvider(
            config,
            catalog.GetAsync,
            new StubMarketBarPartitionReader([outOfBoundsBar]),
            new FileSystemRawArchiveWriter(new RawArchiveOptions(catalog.RawRoot)));

        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in provider.GetBarsAsync(
                ["ABC"], ["1d"], dailyPartition.MinimumSourceTimestampUtc, dailyPartition.Provenance.RequestedEndUtc.AddDays(1), default))
            {
            }
        });
        Assert.Contains("at or after provenance RequestedEndUtc", error.Message, StringComparison.Ordinal);
    }

    // Scoped batch preparation reads each shared multi-symbol partition once across scoped symbols, produces byte-for-byte
    // identical bars, coverage bounds and receipts, preserves out-of-scope reads without false misses, and clears the cache on dispose.
    [Fact]
    public async Task BeginPreparedSymbolScope_PreservesParityDeduplicatesReadsProtectsOutOfScopeAndClearsOnDispose()
    {
        using var catalog = new SyntheticEvidenceCatalog();
        var rankedList = new string('a', 64);
        var day1 = new DateTimeOffset(2026, 10, 1, 13, 30, 0, TimeSpan.Zero);
        var day2 = new DateTimeOffset(2026, 10, 2, 13, 30, 0, TimeSpan.Zero);
        var rows = new[]
        {
            SyntheticEvidenceCatalog.Row("AAA", "5m", day1, 100m, volume: 1100),
            SyntheticEvidenceCatalog.Row("AAA", "5m", day1.AddMinutes(5), 101m, volume: 1200),
            SyntheticEvidenceCatalog.Row("BBB", "5m", day1, 200m, volume: 2100),
            SyntheticEvidenceCatalog.Row("ZZZ", "5m", day1, 300m, volume: 3100),
            SyntheticEvidenceCatalog.Row("AAA", "5m", day2, 102m, volume: 1300),
            SyntheticEvidenceCatalog.Row("BBB", "5m", day2, 202m, volume: 2200),
            SyntheticEvidenceCatalog.Row("BBB", "5m", day2.AddMinutes(5), 203m, volume: 2300),
            SyntheticEvidenceCatalog.Row("ZZZ", "5m", day2, 302m, volume: 3200)
        };
        var daily = await catalog.BarsAsync("1d", null, [SyntheticEvidenceCatalog.Row("AAA", "1d", new DateTimeOffset(2026, 10, 1, 4, 0, 0, TimeSpan.Zero), 100m)]);
        var five = await catalog.BarsAsync("5m", rankedList, rows, singlePartitionPerSession: true);
        Assert.Equal(2, five.Partitions.Count);
        var sessions = await catalog.SessionsAsync(new DateOnly(2026, 9, 28), new DateOnly(2026, 10, 10));
        var config = new EvidenceCatalogProviderConfig(catalog.CatalogPath, catalog.ObjectRoot, rankedList,
            daily.DatasetId, sessions.DatasetId, [five.DatasetId], []);

        var baseline = new EvidenceCatalogMarketDataProvider(config, catalog.GetAsync, catalog.Reader,
            new FileSystemRawArchiveWriter(new RawArchiveOptions(Path.Combine(catalog.RawRoot, "baseline"))));
        var countingReader = new CountingMarketBarPartitionReader(catalog.Reader);
        var scoped = new EvidenceCatalogMarketDataProvider(config, catalog.GetAsync, countingReader,
            new FileSystemRawArchiveWriter(new RawArchiveOptions(Path.Combine(catalog.RawRoot, "scoped"))));

        var start = day1;
        var end = day2.AddHours(1);
        var baseAaaCapture = await baseline.CaptureHistoricalBarsAsync("AAA", "5m", start, end, 100, default);
        var baseBbbCapture = await baseline.CaptureHistoricalBarsAsync("BBB", "5m", start, end, 100, default);
        var baseZzzCapture = await baseline.CaptureHistoricalBarsAsync("ZZZ", "5m", start, end, 100, default);
        var baseAaaStream = await ReadAllBarsAsync(baseline, "AAA", "5m", start, end);
        var baseBbbStream = await ReadAllBarsAsync(baseline, "BBB", "5m", start, end);

        using (var scope = scoped.BeginPreparedSymbolScope(["aaa", "BBB"]))
        {
            var scopedAaaCapture = await scoped.CaptureHistoricalBarsAsync("AAA", "5m", start, end, 100, default);
            var scopedBbbCapture = await scoped.CaptureHistoricalBarsAsync("BBB", "5m", start, end, 100, default);
            var scopedAaaStream = await ReadAllBarsAsync(scoped, "AAA", "5m", start, end);
            var scopedBbbStream = await ReadAllBarsAsync(scoped, "BBB", "5m", start, end);

            Assert.Equal(baseAaaCapture.Bars, scopedAaaCapture.Bars);
            Assert.Equal(baseBbbCapture.Bars, scopedBbbCapture.Bars);
            Assert.Equal(baseAaaStream, scopedAaaStream);
            Assert.Equal(baseBbbStream, scopedBbbStream);
            Assert.Equal(
                await File.ReadAllBytesAsync(Assert.Single(baseAaaCapture.Evidence.Responses).PayloadPath),
                await File.ReadAllBytesAsync(Assert.Single(scopedAaaCapture.Evidence.Responses).PayloadPath));
            Assert.Equal(
                await File.ReadAllBytesAsync(Assert.Single(baseBbbCapture.Evidence.Responses).PayloadPath),
                await File.ReadAllBytesAsync(Assert.Single(scopedBbbCapture.Evidence.Responses).PayloadPath));

            // Each shared multi-symbol partition must be decoded only once across both scoped symbols.
            Assert.Equal(2, countingReader.PartitionReads.Count);
            Assert.All(countingReader.PartitionReads.Values, count => Assert.Equal(1, count));

            // An out-of-scope symbol read while the scope is active bypasses the filtered cache and returns exact bars and receipt.
            var outOfScopeZzz = await scoped.CaptureHistoricalBarsAsync("ZZZ", "5m", start, end, 100, default);
            Assert.Equal(baseZzzCapture.Bars, outOfScopeZzz.Bars);
            Assert.Equal(
                await File.ReadAllBytesAsync(Assert.Single(baseZzzCapture.Evidence.Responses).PayloadPath),
                await File.ReadAllBytesAsync(Assert.Single(outOfScopeZzz.Evidence.Responses).PayloadPath));
            Assert.All(countingReader.PartitionReads.Values, count => Assert.Equal(2, count));

            // BeforeProtectedObservations returns an isolated instance with its own unfiltered cache unaffected by the parent's scope.
            var devProvider = scoped.BeforeProtectedObservations(day2.AddHours(2));
            var devZzz = await ReadAllBarsAsync(devProvider, "ZZZ", "5m", start, end);
            Assert.Equal(baseZzzCapture.Bars, devZzz);
            Assert.All(countingReader.PartitionReads.Values, count => Assert.Equal(3, count));
            var devAaa = await ReadAllBarsAsync(devProvider, "AAA", "5m", start, end);
            Assert.Equal(baseAaaCapture.Bars, devAaa);
            Assert.All(countingReader.PartitionReads.Values, count => Assert.Equal(3, count));
        }

        // Disposing the scope clears the scoped cache: the next read decodes each partition once unfiltered, and a subsequent
        // read for another symbol hits that restored unfiltered cache without decoding again.
        var afterDisposeAaa = await scoped.CaptureHistoricalBarsAsync("AAA", "5m", start, end, 100, default);
        Assert.Equal(baseAaaCapture.Bars, afterDisposeAaa.Bars);
        Assert.All(countingReader.PartitionReads.Values, count => Assert.Equal(4, count));

        var afterDisposeZzz = await scoped.CaptureHistoricalBarsAsync("ZZZ", "5m", start, end, 100, default);
        Assert.Equal(baseZzzCapture.Bars, afterDisposeZzz.Bars);
        Assert.All(countingReader.PartitionReads.Values, count => Assert.Equal(4, count));
    }

    // Provenance validation still inspects every row in a read partition before symbol-scope filtering, so an out-of-bounds
    // bar on an out-of-scope symbol still fails closed with InvalidDataException.
    [Fact]
    public async Task BeginPreparedSymbolScope_StillThrowsOnOutOfBoundsRowForOutOfScopeSymbol()
    {
        using var catalog = new SyntheticEvidenceCatalog();
        var rankedList = new string('a', 64);
        var day1 = new DateTimeOffset(2026, 10, 1, 13, 30, 0, TimeSpan.Zero);
        var daily = await catalog.BarsAsync("1d", null, [SyntheticEvidenceCatalog.Row("AAA", "1d", new DateTimeOffset(2026, 10, 1, 4, 0, 0, TimeSpan.Zero), 100m)]);
        var five = await catalog.BarsAsync("5m", rankedList,
            [SyntheticEvidenceCatalog.Row("AAA", "5m", day1, 100m), SyntheticEvidenceCatalog.Row("ZZZ", "5m", day1, 300m)],
            singlePartitionPerSession: true);
        var partition = Assert.Single(five.Partitions);
        var sessions = await catalog.SessionsAsync(new DateOnly(2026, 9, 28), new DateOnly(2026, 10, 10));
        var config = new EvidenceCatalogProviderConfig(catalog.CatalogPath, catalog.ObjectRoot, rankedList,
            daily.DatasetId, sessions.DatasetId, [five.DatasetId], []);

        var rowsWithOutOfScopeViolation = new[]
        {
            SyntheticEvidenceCatalog.Row("AAA", "5m", day1, 100m),
            SyntheticEvidenceCatalog.Row("ZZZ", "5m", partition.Provenance.RequestedEndUtc, 300m)
        };
        var provider = new EvidenceCatalogMarketDataProvider(
            config,
            catalog.GetAsync,
            new StubMarketBarPartitionReader(rowsWithOutOfScopeViolation),
            new FileSystemRawArchiveWriter(new RawArchiveOptions(catalog.RawRoot)));

        using var scope = provider.BeginPreparedSymbolScope(["AAA"]);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            provider.CaptureHistoricalBarsAsync("AAA", "5m", day1, partition.Provenance.RequestedEndUtc.AddDays(1), 100, default));
        Assert.Contains("at or after provenance RequestedEndUtc", error.Message, StringComparison.Ordinal);
        Assert.Contains("ZZZ", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Collects all streamed bars for one symbol and timeframe into a list for parity assertions.</summary>
    private static async Task<List<OhlcvBar>> ReadAllBarsAsync(EvidenceCatalogMarketDataProvider provider, string symbol,
        string timeframe, DateTimeOffset start, DateTimeOffset end)
    {
        var result = new List<OhlcvBar>();
        await foreach (var bar in provider.GetBarsAsync([symbol], [timeframe], start, end, default)) result.Add(bar);
        return result;
    }

    /// <summary>
    /// Delegating <see cref="IEvidencePartitionDataReader"/> that counts how many times each market-bar partition is decoded.
    /// </summary>
    private sealed class CountingMarketBarPartitionReader(IEvidencePartitionDataReader inner) : IEvidencePartitionDataReader
    {
        public Dictionary<string, int> PartitionReads { get; } = new(StringComparer.Ordinal);

        /// <summary>Records each requested partition ID before delegating to the real verified Parquet reader.</summary>
        public Task<IReadOnlyList<MarketBarEvidenceRow>> ReadMarketBarsAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default)
        {
            foreach (var partition in manifest.Partitions)
                PartitionReads[partition.PartitionId] = PartitionReads.GetValueOrDefault(partition.PartitionId) + 1;
            return inner.ReadMarketBarsAsync(manifest, cancellationToken);
        }

        /// <summary>Delegates exchange session reads directly to the underlying reader.</summary>
        public Task<IReadOnlyList<ExchangeSessionEvidenceRow>> ReadExchangeSessionsAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            inner.ReadExchangeSessionsAsync(manifest, cancellationToken);

        /// <summary>Delegates news reads directly to the underlying reader.</summary>
        public Task<IReadOnlyList<NewsRevisionEvidenceRow>> ReadNewsRevisionsAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            inner.ReadNewsRevisionsAsync(manifest, cancellationToken);

        /// <summary>Delegates sentiment reads directly to the underlying reader.</summary>
        public Task<IReadOnlyList<SentimentAssessmentEvidenceRow>> ReadSentimentAssessmentsAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            inner.ReadSentimentAssessmentsAsync(manifest, cancellationToken);

        /// <summary>Delegates security-master reads directly to the underlying reader.</summary>
        public Task<IReadOnlyList<SecurityMasterSnapshotEvidenceRow>> ReadSecurityMasterSnapshotsAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            inner.ReadSecurityMasterSnapshotsAsync(manifest, cancellationToken);

        /// <summary>Delegates symbol-interval reads directly to the underlying reader.</summary>
        public Task<IReadOnlyList<SymbolIntervalEvidenceRow>> ReadSymbolIntervalsAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            inner.ReadSymbolIntervalsAsync(manifest, cancellationToken);

        /// <summary>Delegates corporate-action reads directly to the underlying reader.</summary>
        public Task<IReadOnlyList<CorporateActionEvidenceRow>> ReadCorporateActionsAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            inner.ReadCorporateActionsAsync(manifest, cancellationToken);

        /// <summary>Delegates universe-membership reads directly to the underlying reader.</summary>
        public Task<IReadOnlyList<UniverseMembershipEvidenceRow>> ReadUniverseMembershipAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            inner.ReadUniverseMembershipAsync(manifest, cancellationToken);

        /// <summary>Delegates SIP quote reads directly to the underlying reader.</summary>
        public Task<IReadOnlyList<SipQuoteEvidenceRow>> ReadSipQuotesAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            inner.ReadSipQuotesAsync(manifest, cancellationToken);
    }

    /// <summary>
    /// Minimal <see cref="IEvidencePartitionDataReader"/> stub that returns caller-supplied market bar rows without touching
    /// Parquet files, used to verify fail-closed provenance bounds inside <see cref="EvidenceCatalogMarketDataProvider"/>.
    /// </summary>
    private sealed class StubMarketBarPartitionReader(IReadOnlyList<MarketBarEvidenceRow> rows) : IEvidencePartitionDataReader
    {
        /// <summary>Returns the preconfigured synthetic bar rows regardless of partition contents.</summary>
        public Task<IReadOnlyList<MarketBarEvidenceRow>> ReadMarketBarsAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            Task.FromResult(rows);

        /// <summary>Not used by bar-reading tests.</summary>
        public Task<IReadOnlyList<NewsRevisionEvidenceRow>> ReadNewsRevisionsAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        /// <summary>Not used by bar-reading tests.</summary>
        public Task<IReadOnlyList<SentimentAssessmentEvidenceRow>> ReadSentimentAssessmentsAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        /// <summary>Not used by bar-reading tests.</summary>
        public Task<IReadOnlyList<SecurityMasterSnapshotEvidenceRow>> ReadSecurityMasterSnapshotsAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        /// <summary>Not used by bar-reading tests.</summary>
        public Task<IReadOnlyList<SymbolIntervalEvidenceRow>> ReadSymbolIntervalsAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        /// <summary>Not used by bar-reading tests.</summary>
        public Task<IReadOnlyList<CorporateActionEvidenceRow>> ReadCorporateActionsAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        /// <summary>Not used by bar-reading tests.</summary>
        public Task<IReadOnlyList<UniverseMembershipEvidenceRow>> ReadUniverseMembershipAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        /// <summary>Not used by bar-reading tests.</summary>
        public Task<IReadOnlyList<SipQuoteEvidenceRow>> ReadSipQuotesAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        /// <summary>Not used by bar-reading tests.</summary>
        public Task<IReadOnlyList<ExchangeSessionEvidenceRow>> ReadExchangeSessionsAsync(EvidenceDatasetManifest manifest, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}

/// <summary>
/// A synthetic immutable evidence catalog in a temporary folder: as-traded bar datasets (one partition per stock) and an XNYS
/// exchange-session dataset, published through the ordinary Parquet publisher and read through the ordinary verified reader.
/// </summary>
internal sealed class SyntheticEvidenceCatalog : IDisposable
{
    private const string RunId = "synthetic-run";
    private const string ConfigHash = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    private const string CodeVersion = "synthetic-code";
    private const string Normalizer = "synthetic-normalizer-v1";
    private static readonly EvidenceSourceReference Source = new("synthetic-observation",
        new EvidenceArtifactReference(new EvidenceContentAddress(new string('d', 64), 1, "application/json"), new EvidenceObjectNamespace("raw/synthetic")),
        new DateTimeOffset(2026, 10, 2, 0, 0, 0, TimeSpan.Zero));
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private readonly TemporaryFolder folder = new();
    private readonly FileSystemImmutableArtifactStore store;
    private readonly EvidenceParquetCodec codec = new();

    public SyntheticEvidenceCatalog()
    {
        store = new(new ImmutableArtifactStoreOptions(Path.Combine(folder.Path, "objects")));
        Reader = new ParquetEvidencePartitionDataReader(codec, store);
    }

    public ParquetEvidencePartitionDataReader Reader { get; }
    public string RawRoot => Path.Combine(folder.Path, "raw");
    public Dictionary<string, EvidenceDatasetManifest> Datasets { get; } = new(StringComparer.Ordinal);

    /// <summary>The dataset lookup the adapter uses: the committed manifest for an ID, or null.</summary>
    public Task<EvidenceDatasetManifest?> GetAsync(string id, CancellationToken token) => Task.FromResult(Datasets.GetValueOrDefault(id));

    /// <summary>One as-traded SIP row; high and low default to one dollar around the price.</summary>
    public static MarketBarEvidenceRow Row(string symbol, string timeframe, DateTimeOffset start, decimal price, decimal? high = null,
        decimal? low = null, decimal? close = null, long volume = 1000)
    {
        var length = timeframe switch { "1d" => TimeSpan.FromDays(1), "1h" => TimeSpan.FromHours(1), "1m" => TimeSpan.FromMinutes(1), _ => TimeSpan.FromMinutes(5) };
        return new(1, RunId, ConfigHash, CodeVersion, "sip", "sec-" + symbol.ToLowerInvariant(), symbol, start, start + length, timeframe,
            EvidenceFixedDecimal.ToPriceUnits(price), EvidenceFixedDecimal.ToPriceUnits(high ?? price + 1m), EvidenceFixedDecimal.ToPriceUnits(low ?? price - 1m),
            EvidenceFixedDecimal.ToPriceUnits(close ?? price + 0.5m), null, volume, null, "raw", "USD", start + length, start + length,
            [new EvidenceRowSourceAddress(Source.ObservationId, Source.Artifact.Content.Sha256)]);
    }

    /// <summary>
    /// Publishes an as-traded bar dataset with one partition per stock, per stock and UTC date when
    /// <paramref name="partitionPerSession"/>, or one multi-symbol partition per UTC date when
    /// <paramref name="singlePartitionPerSession"/>, tagged with a ranked list when given. Optional
    /// <paramref name="requestedEndUtc"/> overrides each partition's provenance query end.
    /// </summary>
    public async Task<EvidenceDatasetManifest> BarsAsync(string timeframe, string? rankedListSha256, IReadOnlyList<MarketBarEvidenceRow> rows,
        bool partitionPerSession = false, Func<DateOnly, DateTimeOffset>? requestedEndUtc = null, bool singlePartitionPerSession = false)
    {
        var publisher = new EvidenceParquetPartitionPublisher(codec, store);
        var partitions = new List<EvidenceDatasetPartitionManifest>();
        var groups = singlePartitionPerSession
            ? rows.GroupBy(row => (Symbol: "batch", Day: DateOnly.FromDateTime(row.BarStartUtc.UtcDateTime)))
            : rows.GroupBy(row => (row.Symbol, Day: partitionPerSession ? DateOnly.FromDateTime(row.BarStartUtc.UtcDateTime) : default));
        foreach (var group in groups)
        {
            var partitionDay = DateOnly.FromDateTime(group.Min(row => row.BarStartUtc).UtcDateTime);
            var partitionEnd = requestedEndUtc is not null ? requestedEndUtc(partitionDay) : group.Max(row => row.BarStartUtc).AddDays(1);
            var securityIds = group.Select(row => row.SecurityId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var symbols = group.Select(row => row.Symbol).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var provenance = new EvidencePartitionProvenance("alpaca", "/v2/stocks/bars", "sip", "raw", "USD",
                partitionDay, securityIds, [], symbols, timeframe,
                group.Min(row => row.BarStartUtc), partitionEnd);
            partitions.Add(await publisher.PublishMarketBarsAsTradedAsync(new EvidenceParquetPartitionRequest($"{timeframe}-{group.Key.Symbol}-{Guid.NewGuid():N}",
                EvidenceDatasetKind.MarketBarsAsTraded, 1, provenance, [Source], RunId, ConfigHash, Normalizer, CodeVersion,
                new EvidenceQualityReport(), new EvidenceObjectNamespace("normalized/synthetic")), group.ToArray()));
        }
        var attributes = rankedListSha256 is null ? null : new Dictionary<string, string> { ["ranked_list_sha256"] = rankedListSha256 };
        return Add(EvidenceParquetPartitionPublisher.BuildDatasetManifest(EvidenceDatasetKind.MarketBarsAsTraded, 1, DateTimeOffset.UtcNow,
            "job-" + Guid.NewGuid().ToString("N"), new string('f', 64), ConfigHash, CodeVersion, Normalizer, "sip", partitions,
            new EvidenceQualityReport(), attributes));
    }

    /// <summary>Publishes an XNYS calendar covering [from, toExclusive) whose trading days are the weekdays not in <paramref name="closed"/>.</summary>
    public async Task<EvidenceDatasetManifest> SessionsAsync(DateOnly from, DateOnly toExclusive, IReadOnlySet<DateOnly>? closed = null)
    {
        var rows = new List<ExchangeSessionEvidenceRow>();
        for (var day = from; day < toExclusive; day = day.AddDays(1))
        {
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || closed?.Contains(day) == true) continue;
            rows.Add(new(1, RunId, ConfigHash, CodeVersion, "alpaca-trading", "alpaca", "XNYS", day, At(day, 4, 0), At(day, 9, 30), At(day, 16, 0),
                At(day, 20, 0), false, "alpaca_official_market_calendar", At(day, 0, 0), [new EvidenceRowSourceAddress(Source.ObservationId, Source.Artifact.Content.Sha256)]));
        }
        var provenance = new EvidencePartitionProvenance("alpaca", "/v2/calendar", "alpaca-trading", "raw", "USD", from, [], [], ["US_EQUITIES"], "session",
            new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), new DateTimeOffset(toExclusive.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        var partition = await new EvidenceParquetPartitionPublisher(codec, store).PublishExchangeSessionsAsync(new EvidenceParquetPartitionRequest(
            "sessions-" + Guid.NewGuid().ToString("N"), EvidenceDatasetKind.ExchangeSessions, 1, provenance, [Source], RunId, ConfigHash, Normalizer,
            CodeVersion, new EvidenceQualityReport(), new EvidenceObjectNamespace("normalized/synthetic-sessions")), rows);
        return Add(EvidenceParquetPartitionPublisher.BuildDatasetManifest(EvidenceDatasetKind.ExchangeSessions, 1, DateTimeOffset.UtcNow,
            "job-" + Guid.NewGuid().ToString("N"), new string('f', 64), ConfigHash, CodeVersion, Normalizer, "alpaca-trading", [partition], new EvidenceQualityReport()));
    }

    /// <summary>
    /// Publishes a corporate-actions dataset of forward splits (symbol, ex-date, new shares per old share), with the Alpaca
    /// old_rate/new_rate fields the shared split reader parses.
    /// </summary>
    public async Task<EvidenceDatasetManifest> SplitsAsync(IReadOnlyList<(string Symbol, DateOnly ExDate, decimal Ratio)> splits)
    {
        var received = new DateTimeOffset(2026, 10, 2, 0, 0, 0, TimeSpan.Zero);
        var rows = splits.Select((split, index) => new CorporateActionEvidenceRow(1, RunId, ConfigHash, CodeVersion, "alpaca-market-data", "alpaca",
            CorporateActionEvidenceType.ForwardSplit, $"split-{index}-{split.Symbol}", null, null, split.Symbol, null, split.ExDate, split.ExDate,
            split.ExDate, null, null, new Dictionary<string, string> { ["symbol"] = split.Symbol, ["old_rate"] = "1",
                ["new_rate"] = split.Ratio.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            received, [new EvidenceRowSourceAddress(Source.ObservationId, Source.Artifact.Content.Sha256)])).ToArray();
        var first = splits.Min(split => split.ExDate);
        var provenance = new EvidencePartitionProvenance("alpaca", "/v1/corporate-actions", "alpaca-market-data", "raw", "USD", first, [], [],
            splits.Select(split => split.Symbol).Distinct().ToArray(), "event", new DateTimeOffset(first.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            new DateTimeOffset(splits.Max(split => split.ExDate).AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        var partition = await new EvidenceParquetPartitionPublisher(codec, store).PublishCorporateActionsAsync(new EvidenceParquetPartitionRequest(
            "actions-" + Guid.NewGuid().ToString("N"), EvidenceDatasetKind.CorporateActions, 1, provenance, [Source], RunId, ConfigHash, Normalizer,
            CodeVersion, new EvidenceQualityReport(), new EvidenceObjectNamespace("normalized/synthetic-actions")), rows);
        return Add(EvidenceParquetPartitionPublisher.BuildDatasetManifest(EvidenceDatasetKind.CorporateActions, 1, DateTimeOffset.UtcNow,
            "job-" + Guid.NewGuid().ToString("N"), new string('f', 64), ConfigHash, CodeVersion, Normalizer, "alpaca-market-data", [partition],
            new EvidenceQualityReport()));
    }

    /// <summary>The catalog file path a provider configuration names (the synthetic catalog serves datasets from memory).</summary>
    public string CatalogPath => Path.Combine(folder.Path, "catalog.db");

    /// <summary>The object store root a provider configuration names.</summary>
    public string ObjectRoot => Path.Combine(folder.Path, "objects");

    /// <summary>
    /// An adapter over a small market: ABC daily bars for three sessions, three ABC and one XYZ five-minute bars from 1 October
    /// 2026 13:30 UTC, two ABC one-minute bars, and an XNYS calendar for 21 September to 10 October 2026.
    /// </summary>
    /// <summary>A provider over this catalog with the given configuration.</summary>
    public EvidenceCatalogMarketDataProvider Provider(EvidenceCatalogProviderConfig config) =>
        new(config, GetAsync, Reader, new FileSystemRawArchiveWriter(new RawArchiveOptions(RawRoot)));

    public async Task<(EvidenceCatalogMarketDataProvider Provider, EvidenceCatalogProviderConfig Config)> ProviderAsync(string rankedListSha256)
    {
        var open = new DateTimeOffset(2026, 10, 1, 13, 30, 0, TimeSpan.Zero);
        var daily = await BarsAsync("1d", null, [.. Enumerable.Range(0, 3).Select(day => Row("ABC", "1d", new DateTimeOffset(2026, 9, 28 + day, 4, 0, 0, TimeSpan.Zero), 100m))]);
        var five = await BarsAsync("5m", rankedListSha256, [Row("ABC", "5m", open.AddMinutes(10), 102m), Row("ABC", "5m", open, 100m),
            Row("ABC", "5m", open.AddMinutes(5), 101m), Row("XYZ", "5m", open, 50m)]);
        var minute = await BarsAsync("1m", rankedListSha256, [Row("ABC", "1m", open, 100m), Row("ABC", "1m", open.AddMinutes(1), 100.5m)]);
        var sessions = await SessionsAsync(new DateOnly(2026, 9, 21), new DateOnly(2026, 10, 11));
        var config = new EvidenceCatalogProviderConfig(Path.Combine(folder.Path, "catalog.db"), Path.Combine(folder.Path, "objects"), rankedListSha256,
            daily.DatasetId, sessions.DatasetId, [five.DatasetId], [minute.DatasetId]);
        return (new EvidenceCatalogMarketDataProvider(config, GetAsync, Reader, new FileSystemRawArchiveWriter(new RawArchiveOptions(RawRoot))), config);
    }

    /// <summary>Records a dataset so the lookup returns it by its ID.</summary>
    private EvidenceDatasetManifest Add(EvidenceDatasetManifest dataset)
    {
        Datasets[dataset.DatasetId] = dataset;
        return dataset;
    }

    /// <summary>A New York wall-clock time on a date, as UTC.</summary>
    private static DateTimeOffset At(DateOnly day, int hour, int minute) =>
        new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(new TimeOnly(hour, minute)), NewYork), TimeSpan.Zero);

    /// <summary>Deletes the temporary catalog folder.</summary>
    public void Dispose() => folder.Dispose();
}
