using TradingFlow.Backtesting;
using TradingFlow.Domain.Market;
using TradingFlow.Engine.Pipeline;

namespace TradingFlow.Tests;

public sealed class BacktestDecisionClockTests
{
    // A calendar timer between closes precedes the later source; a same-instant action sees every symbol at that close.
    [Fact]
    public async Task Clock_BarrierSeparatesCalendarTimersAndSameInstantDecisions()
    {
        using var clock = new BacktestDecisionClock();
        var origin = DateTimeOffset.Parse("2026-10-01T13:30:00Z");
        var observed = new List<string>();
        var participant = clock.CreateParticipant(0);
        var evaluation = EvaluateAsync();
        var first = new OhlcvBar("A", origin, "5m", 1, 1, 1, 1, 1);
        var later = first with { Timestamp = origin.AddMinutes(10) };
        await CandleCloseFanout.RunAsync([new("A", "5m", [first, later]), new("B", "5m", [later with { Ticker = "B" }])],
            [new("5m", "observations", (frame, _) =>
            {
                observed.Add(frame.Candle.Ticker + (frame.AvailableAtUtc - origin).TotalMinutes);
                return ValueTask.CompletedTask;
            })], (_, _) => null, bar => bar.Timestamp.AddMinutes(5), clock.DispatchThroughAsync, default,
            (next, token) => clock.DispatchThroughAsync(next.AddTicks(-1), token));
        await evaluation;
        Assert.Equal(["A5", "timer", "A15", "B15", "same-instant"], observed);

        // Read source state only when the ordinary decision coroutine is resumed by the shared barrier.
        async Task EvaluateAsync()
        {
            try
            {
                await participant.WaitAsync(origin.AddMinutes(8), default);
                observed.Add("timer");
                await participant.WaitAsync(origin.AddMinutes(15), default);
                observed.Add("same-instant");
            }
            finally { participant.Complete(); }
        }
    }

    // A resumed book registers its next action before the heap advances; equal instants retain declared book rank.
    [Fact]
    public async Task Clock_ResumesSharedAdaptersInTimeThenRankOrder()
    {
        using var clock = new BacktestDecisionClock();
        var origin = DateTimeOffset.Parse("2026-10-01T13:30:00Z");
        var observed = new List<string>();
        var laterRank = ConsumeAsync(1, [1, 2], "B");
        var earlierRank = ConsumeAsync(0, [1, 2], "A");
        Assert.Empty(observed);
        await clock.DispatchThroughAsync(origin.AddMinutes(1), default);
        Assert.Equal(["A1", "B1"], observed);
        await clock.DispatchThroughAsync(origin.AddMinutes(2), default);
        await Task.WhenAll(laterRank, earlierRank);
        Assert.Equal(["A1", "B1", "A2", "B2"], observed);

        // Model the existing asynchronous candidate adapter, including its guaranteed completion acknowledgement.
        async Task ConsumeAsync(int rank, int[] minutes, string name)
        {
            var participant = clock.CreateParticipant(rank);
            try
            {
                foreach (var minute in minutes)
                {
                    await participant.WaitAsync(origin.AddMinutes(minute), default);
                    await Task.Yield();
                    observed.Add(name + minute);
                }
            }
            finally { participant.Complete(); }
        }
    }

    // No thread is held for an unobserved close, and a failed owner can release and join every suspended adapter.
    [Fact]
    public async Task Clock_CancellationReleasesEverySuspendedAdapter()
    {
        using var clock = new BacktestDecisionClock();
        var participants = Enumerable.Range(0, 20).Select(clock.CreateParticipant).ToArray();
        var waits = participants.Select(async participant =>
        {
            try { await participant.WaitAsync(DateTimeOffset.UtcNow.AddDays(1), default); }
            finally { participant.Complete(); }
        }).ToArray();
        clock.Cancel();
        foreach (var wait in waits) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }

    // An adapter failure still acknowledges the active clock so dispatch cannot wait forever for its next request.
    [Fact]
    public async Task Clock_FailedAdapterAcknowledgesItsRelease()
    {
        using var clock = new BacktestDecisionClock();
        var at = DateTimeOffset.Parse("2026-10-01T14:00:00Z");
        var participant = clock.CreateParticipant(0);
        var evaluation = FailAsync();
        await clock.DispatchThroughAsync(at, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => evaluation);

        // Match the runner's finally contract when the real kernel or journal throws.
        async Task FailAsync()
        {
            try
            {
                await participant.WaitAsync(at, default);
                throw new InvalidOperationException("synthetic kernel failure");
            }
            finally { participant.Complete(); }
        }
    }
}
