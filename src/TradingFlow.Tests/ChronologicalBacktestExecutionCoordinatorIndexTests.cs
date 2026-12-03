using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Execution;

namespace TradingFlow.Tests;

public sealed partial class ChronologicalBacktestExecutionCoordinatorTests
{
    // A page boundary cannot finish an order, reset fees or change the execution event identity.
    [Fact]
    public void IndexedTimeline_PreservesPartialFillsAcrossEveryPageBoundary()
    {
        OhlcvBar[] bars = [Bar(0, 10m, 1_000m), Bar(5, 10.10m, 1_000m),
            Bar(10, 10.20m, 1_000m), Bar(15, 12m, 3_000m), Bar(20, 11.80m, 600m), Bar(25, 11.60m, 2_000m)];
        var referenceEvidence = new CollectingExecutionSink();
        var indexedEvidence = new CollectingExecutionSink();
        var index = new GeneratedMarketTimeIndex(bars.Length, position => bars[position]);
        using var reference = new ChronologicalBacktestExecutionCoordinator(Portfolio(10m), bars,
            executionEvidence: referenceEvidence);
        using var indexed = new ChronologicalBacktestExecutionCoordinator(Portfolio(10m), index,
            executionEvidence: indexedEvidence);
        var plan = new ChronologicalExecutionPlan(Candidate("page-fill", 0, 15), Strategy(), 250);

        Assert.True(reference.TrySchedule(plan, out _));
        Assert.True(indexed.TrySchedule(plan, out _));
        foreach (var minute in new[] { 5, 10, 15, 20, 25, 30 })
        {
            reference.AdvanceThrough(Start.AddMinutes(minute));
            indexed.AdvanceThrough(Start.AddMinutes(minute));
            Assert.Equal(JsonSerializer.Serialize(reference.Snapshot(Start.AddMinutes(minute))),
                JsonSerializer.Serialize(indexed.Snapshot(Start.AddMinutes(minute))));
        }
        reference.Complete();
        indexed.Complete();

        Assert.Equal(JsonSerializer.Serialize(reference.CompletedTrades), JsonSerializer.Serialize(indexed.CompletedTrades));
        Assert.Equal(JsonSerializer.Serialize(reference.Failures), JsonSerializer.Serialize(indexed.Failures));
        Assert.Equal(JsonSerializer.Serialize(referenceEvidence.Events), JsonSerializer.Serialize(indexedEvidence.Events));
        Assert.Equal(1, index.MaximumResidentBars);
    }

    // A long flat prefix is skipped by timestamp without allocating or decoding its history in the coordinator.
    [Theory]
    [InlineData(10)]
    [InlineData(1_000_000)]
    public void IndexedTimeline_FlatPrefixKeepsOneResidentBar(int historyCount)
    {
        var index = new GeneratedMarketTimeIndex(historyCount, position => Bar(position * 5, 10m, 1_000m));
        using var coordinator = new ChronologicalBacktestExecutionCoordinator(Portfolio(10m), index);

        coordinator.AdvanceThrough(Start.AddMinutes((historyCount - 2L) * 5));

        Assert.Equal(0, index.GeneratedBars);
        Assert.Equal(1, index.SkipCalls);
        Assert.Empty(coordinator.CompletedTrades);
        Assert.Empty(coordinator.Failures);
        Assert.Equal(0, index.MaximumResidentBars);
    }

    // Each independent portfolio cursor is disposed without taking ownership of its shared verified index.
    [Fact]
    public void IndexedTimeline_DisposesOnlyItsCursor()
    {
        var index = new GeneratedMarketTimeIndex(1, _ => Bar(0, 10m, 1_000m));
        using (var coordinator = new ChronologicalBacktestExecutionCoordinator(Portfolio(10m), index))
            coordinator.AdvanceThrough(Start);

        Assert.True(index.CursorDisposed);
        Assert.Equal(0, index.GeneratedBars);
    }

    // A bounded-study boundary retains its pending exit and signed position across source pages.
    [Fact]
    public void IndexedTimeline_FixedCutoffPreservesOpenStateAndPendingExit()
    {
        var index = new GeneratedMarketTimeIndex(1, _ => Bar(0, 10m, 1_000m));
        using var coordinator = new ChronologicalBacktestExecutionCoordinator(Portfolio(100m), index);
        var candidate = Candidate("page-open", 0, 5) with { ExitTimestamp = null, ExitPrice = null,
            ExitReason = "open_at_study_end", PendingExitDecision = new(Start.AddMinutes(5), "technical_exit_above_sma5") };

        Assert.True(coordinator.TrySchedule(new(candidate, Strategy(), 10), out _));
        coordinator.Complete(Start.AddMinutes(5));

        var state = coordinator.Snapshot(Start.AddMinutes(5));
        Assert.Single(state.PendingExits);
        Assert.Single(state.OpenPositions);
        Assert.Single(state.Fills);
        Assert.Empty(coordinator.CompletedTrades);
    }

    // A source interval is executable only after both completion and its original receipt clock, across page changes too.
    [Fact]
    public void IndexedTimeline_DelayedReceiptMatchesReferenceFillClock()
    {
        OhlcvBar[] bars = [Bar(0, 10m, 1_000m) with { KnownAtUtc = Start.AddMinutes(8) },
            Bar(5, 10m, 1_000m), Bar(10, 12m, 1_000m), Bar(15, 12m, 1_000m)];
        var index = new GeneratedMarketTimeIndex(bars.Length, position => bars[position]);
        using var reference = new ChronologicalBacktestExecutionCoordinator(Portfolio(100m), bars);
        using var indexed = new ChronologicalBacktestExecutionCoordinator(Portfolio(100m), index);
        var plan = new ChronologicalExecutionPlan(Candidate("receipt-page", 0, 15), Strategy(), 10);
        Assert.True(reference.TrySchedule(plan, out _));
        Assert.True(indexed.TrySchedule(plan, out _));

        foreach (var minute in new[] { 5, 8, 10, 15, 20 })
        {
            reference.AdvanceThrough(Start.AddMinutes(minute));
            indexed.AdvanceThrough(Start.AddMinutes(minute));
            Assert.Equal(JsonSerializer.Serialize(reference.Snapshot(Start.AddMinutes(minute))),
                JsonSerializer.Serialize(indexed.Snapshot(Start.AddMinutes(minute))));
            if (minute == 5) Assert.Empty(indexed.Snapshot(Start.AddMinutes(minute)).Fills);
        }

        var firstFill = indexed.Snapshot(Start.AddMinutes(20)).Fills[0];
        Assert.Equal(Start.AddMinutes(5), firstFill.TimestampUtc);
        Assert.Equal(Start, firstFill.FillTiming!.EconomicTimestampUtc);
        Assert.Equal(Start.AddMinutes(8), firstFill.FillTiming.AvailableAtUtc);
    }

    // Synthetic storage generates at most one decoded bar per cursor page; a million rows remain descriptors only.
    private sealed class GeneratedMarketTimeIndex(int count, Func<int, OhlcvBar> generate) : IExecutionMarketTimeIndex
    {
        private readonly int rowCount = count;
        private readonly Func<int, OhlcvBar> createBar = generate;
        public int GeneratedBars { get; private set; }
        public int MaximumResidentBars { get; private set; }
        public int SkipCalls { get; private set; }
        public bool CursorDisposed { get; private set; }
        public IReadOnlyDictionary<(string Symbol, DateTimeOffset Start), string> WindowKinds { get; } =
            new Dictionary<(string Symbol, DateTimeOffset Start), string>();

        // The synthetic receipt proves source coverage without decoding prices.
        public bool ContainsBar(string symbol, string timeframe, DateTimeOffset startUtc) => symbol == "TEST" && timeframe == "5m" &&
            startUtc >= Start && (startUtc - Start).Ticks % TimeSpan.FromMinutes(5).Ticks == 0 &&
            (startUtc - Start).TotalMinutes / 5 < rowCount;

        // This fixture's monotonic source has one physical row per identity.
        public bool HasDuplicateBar(string symbol, string timeframe, DateTimeOffset startUtc) => false;

        // No daily holding metadata is needed by this five-minute fixture.
        public IReadOnlyDictionary<string, DateOnly> LastDailySessionsThrough(DateOnly finalSession) =>
            new Dictionary<string, DateOnly>();

        // Each book gets its own cursor and never shares an account clock.
        public IExecutionTimelineCursor OpenTimeline() => new Cursor(this);

        private sealed class Cursor(GeneratedMarketTimeIndex owner) : IExecutionTimelineCursor
        {
            private int position;
            private ExecutionTimelineBar? current;

            // Decode lazily after a timestamp seek; repeated peeks reuse the same sole resident row.
            public bool TryPeek(out ExecutionTimelineBar bar)
            {
                if (position >= owner.rowCount) { bar = null!; return false; }
                if (current is null)
                {
                    var source = owner.createBar(position);
                    var end = source.Timestamp.AddMinutes(5);
                    current = new(source, source.Timestamp, end,
                        source.KnownAtUtc is { } known && known > end ? known : end);
                    owner.GeneratedBars++;
                    owner.MaximumResidentBars = 1;
                }
                bar = current;
                return true;
            }

            // Evict the prior page before the next source row is requested.
            public void MoveNext() { position++; current = null; }

            // Seek by known fixed source timestamps without consulting any price.
            public void SkipThrough(DateTimeOffset availableAtUtc)
            {
                position = Math.Max(position, Math.Min(owner.rowCount, (int)Math.Max(0, (availableAtUtc - Start).TotalMinutes / 5)));
                current = null;
                owner.SkipCalls++;
            }

            // Close this cursor while leaving the reusable source receipt intact.
            public void Dispose() { current = null; owner.CursorDisposed = true; }
        }
    }
}
