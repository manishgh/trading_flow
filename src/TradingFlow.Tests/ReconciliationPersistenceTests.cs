using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TradingFlow.Data.Context;
using TradingFlow.Data.Orders;
using TradingFlow.Domain.Persistence;

namespace TradingFlow.Tests;

public sealed class ReconciliationPersistenceTests
{
    [Fact]
    public async Task PositionLedger_ExactExecutionReplayIsIdempotent_ConflictFailsClosed()
    {
        await using var database = await TestDatabase.CreateAsync();
        var repository = new SqlitePositionLedgerRepository(database.Factory);
        var request = CreatePositionRequest(CreateRun(), "execution-1", 10m);

        var first = await repository.AppendFillAsync(request);
        var replay = await repository.AppendFillAsync(request);

        Assert.Equal(first.PositionEventId, replay.PositionEventId);
        Assert.Equal("SWGA", first.StrategyId);
        Assert.Equal(10m, (await repository.GetCurrentAsync("paper-account", "msft"))?.Quantity);
        Assert.Equal(10m, await repository.GetAccountedFillQuantityAsync("paper-account", "broker-1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repository.AppendFillAsync(request with { QuantityAfter = 11m }));
    }

    [Fact]
    public async Task PositionLedger_ExitPreservesOwner_UntilFlatThenNewEntryChangesOwner()
    {
        await using var database = await TestDatabase.CreateAsync();
        var repository = new SqlitePositionLedgerRepository(database.Factory);
        var run = CreateRun();
        var opening = CreatePositionRequest(run, "execution-open", 10m);
        await repository.AppendFillAsync(opening);

        var partialExit = opening with
        {
            ExecutionStrategyId = "BACKSTOP",
            QuantityAfter = 5m,
            FillQuantity = 5m,
            Side = "sell",
            BrokerOrderId = "broker-exit-1",
            ClientOrderId = "BACKSTOP-S-MSFT-20260721-001-12345678",
            ExecutionId = "execution-partial-exit",
            LocalTimestampUtc = opening.LocalTimestampUtc.AddMinutes(1),
            BrokerTimestampUtc = opening.BrokerTimestampUtc.AddMinutes(1)
        };
        await repository.AppendFillAsync(partialExit);
        var partiallyExited = await repository.GetCurrentAsync("paper-account", "MSFT");

        Assert.Equal(5m, partiallyExited?.Quantity);
        Assert.Equal("SWGA", partiallyExited?.StrategyId);

        await repository.AppendFillAsync(partialExit with
        {
            QuantityAfter = 0m,
            BrokerOrderId = "broker-exit-2",
            ClientOrderId = "BACKSTOP-S-MSFT-20260721-002-12345678",
            ExecutionId = "execution-flat",
            LocalTimestampUtc = opening.LocalTimestampUtc.AddMinutes(2),
            BrokerTimestampUtc = opening.BrokerTimestampUtc.AddMinutes(2)
        });
        var flat = await repository.GetCurrentAsync("paper-account", "MSFT");
        Assert.Equal(0m, flat?.Quantity);
        Assert.Equal("SWGA", flat?.StrategyId);

        var reopened = await repository.AppendFillAsync(opening with
        {
            ExecutionStrategyId = "OTHER",
            QuantityAfter = 8m,
            FillQuantity = 8m,
            BrokerOrderId = "broker-open-2",
            ClientOrderId = "OTHER-B-MSFT-20260721-001-12345678",
            ExecutionId = "execution-reopen",
            LocalTimestampUtc = opening.LocalTimestampUtc.AddMinutes(3),
            BrokerTimestampUtc = opening.BrokerTimestampUtc.AddMinutes(3)
        });

        Assert.Equal(8m, reopened.Quantity);
        Assert.Equal("OTHER", reopened.StrategyId);
    }

    [Fact]
    public async Task PositionLedger_AcceptsDelayedBrokerTimestamp_InLocalAppendOrder()
    {
        await using var database = await TestDatabase.CreateAsync();
        var repository = new SqlitePositionLedgerRepository(database.Factory);
        var run = CreateRun();
        var first = CreatePositionRequest(run, "execution-1", 10m);
        await repository.AppendFillAsync(first);

        await repository.AppendFillAsync(first with
        {
            QuantityAfter = 15m,
            FillQuantity = 5m,
            ExecutionId = "execution-2",
            BrokerTimestampUtc = run.StartedAtUtc,
            LocalTimestampUtc = run.StartedAtUtc.AddSeconds(2)
        });

        Assert.Equal(15m, (await repository.GetCurrentAsync("paper-account", "MSFT"))?.Quantity);
        Assert.Equal(15m, await repository.GetAccountedFillQuantityAsync("paper-account", "broker-1"));
    }

    [Fact]
    public async Task ReconciliationRepository_DeduplicatesOutstandingDiff_AndPersistsReasonedAck()
    {
        await using var database = await TestDatabase.CreateAsync();
        var repository = new SqliteReconciliationRepository(database.Factory);
        var run = CreateRun();
        var request = new ReconciliationWriteRequest(
            run,
            Guid.NewGuid(),
            run.StartedAtUtc,
            run.StartedAtUtc.AddSeconds(1),
            "reconcile_mismatch",
            "{\"positions\":[]}",
            "{\"positions\":[]}",
            "[{\"kind\":\"position_quantity\"}]",
            new string('c', 64),
            true);

        var first = await repository.RecordAsync(request);
        var replay = await repository.RecordAsync(request with { ReconciliationId = Guid.NewGuid() });

        Assert.Equal(first.ReconciliationId, replay.ReconciliationId);
        var acknowledged = await repository.AcknowledgeAsync(new ReconciliationAcknowledgement(
            first.ReconciliationId,
            "operator@example.com",
            "Broker position was manually flattened and verified.",
            run.StartedAtUtc.AddMinutes(1)));

        Assert.False(acknowledged.RequiresAcknowledgement);
        Assert.Equal("operator@example.com", acknowledged.AcknowledgedBy);
        Assert.Equal("Broker position was manually flattened and verified.", acknowledged.AcknowledgementReason);
        Assert.Null(await repository.GetOutstandingAsync());

        var acknowledgedReplay = await repository.RecordAsync(request with
        {
            ReconciliationId = Guid.NewGuid(),
            StartedAtUtc = run.StartedAtUtc.AddMinutes(2),
            CompletedAtUtc = run.StartedAtUtc.AddMinutes(2).AddSeconds(1)
        });
        Assert.Equal(first.ReconciliationId, acknowledgedReplay.ReconciliationId);
        Assert.False(acknowledgedReplay.RequiresAcknowledgement);

        await repository.RecordAsync(request with
        {
            ReconciliationId = Guid.NewGuid(),
            StartedAtUtc = run.StartedAtUtc.AddMinutes(3),
            CompletedAtUtc = run.StartedAtUtc.AddMinutes(3).AddSeconds(1),
            Status = "clean",
            DiffJson = "[]",
            DiffHash = new string('d', 64),
            RequiresAcknowledgement = false
        });
        var recurrence = await repository.RecordAsync(request with
        {
            ReconciliationId = Guid.NewGuid(),
            StartedAtUtc = run.StartedAtUtc.AddMinutes(4),
            CompletedAtUtc = run.StartedAtUtc.AddMinutes(4).AddSeconds(1)
        });
        Assert.NotEqual(first.ReconciliationId, recurrence.ReconciliationId);
        Assert.True(recurrence.RequiresAcknowledgement);

        // The automatic order: the clean comparison is saved first, then the earlier difference is closed. Even with a clock that went back, the same one opens again.
        var resolved = await repository.AcknowledgeAsync(new ReconciliationAcknowledgement(
            recurrence.ReconciliationId, "automatic", "A later comparison found none.", run.StartedAtUtc.AddMinutes(5), IsResolved: true));
        Assert.Equal("resolved", resolved.Status);
        var again = await repository.RecordAsync(request with
        {
            ReconciliationId = Guid.NewGuid(),
            StartedAtUtc = run.StartedAtUtc.AddMinutes(6),
            CompletedAtUtc = run.StartedAtUtc.AddMinutes(6).AddSeconds(1)
        });
        Assert.True(again.RequiresAcknowledgement);
        Assert.NotEqual(recurrence.ReconciliationId, again.ReconciliationId);
    }

    /// <summary>
    /// The comparison with the broker runs several times a minute, so none of its searches may read the whole table: in December 2026 that kept the data drive busy
    /// all day. SQLite itself is asked how it answers every search that was really sent.
    /// </summary>
    [Fact]
    public async Task EveryComparison_FindsEarlierOnes_ThroughAnIndex()
    {
        await using var database = await TestDatabase.CreateAsync();
        var repository = new SqliteReconciliationRepository(database.Factory);
        var run = CreateRun();
        await repository.RecordAsync(new(run, Guid.NewGuid(), run.StartedAtUtc, run.StartedAtUtc.AddSeconds(1), "clean", "{}", "{}", "[]", new string('d', 64), false));
        Assert.Null(await repository.GetOutstandingAsync());

        // Saving looks for the newest comparison and for one that still waits for a decision; the last call looks for the waiting one again.
        var searches = database.Reads.Where(sql => sql.Contains("FROM reconciliations") || sql.Contains("FROM \"reconciliations\"")).ToArray();
        string[] expected = ["SCAN reconciliations USING INDEX IX_reconciliations_started_at_utc", "SEARCH reconciliations USING INDEX IX_reconciliations_requires_acknowledgement", "SEARCH reconciliations USING INDEX IX_reconciliations_requires_acknowledgement"];
        Assert.Equal(expected.Length, searches.Length);
        for (var i = 0; i < expected.Length; i++) Assert.Contains(await database.ExplainAsync(searches[i]), step => step.StartsWith(expected[i]));
    }

    private static PositionFillAppendRequest CreatePositionRequest(
        ProductionRun run,
        string executionId,
        decimal quantityAfter) => new(
        run,
        "paper-account",
        "MSFT",
        "SWGA",
        quantityAfter,
        10m,
        100.50m,
        "buy",
        "broker-1",
        "SWGA-B-MSFT-20260721-001-12345678",
        executionId,
        "broker_stream",
        run.StartedAtUtc.AddSeconds(1),
        run.StartedAtUtc.AddSeconds(1),
        "{\"event\":\"fill\"}");

    private static ProductionRun CreateRun() => new()
    {
        RunId = Guid.NewGuid(),
        Profile = "paper",
        Status = "running",
        StartedAtUtc = new DateTimeOffset(2026, 7, 21, 15, 0, 0, TimeSpan.Zero),
        ConfigHash = new string('a', 64),
        CodeVersion = new string('b', 40)
    };

    private sealed class TestDatabase : IAsyncDisposable
    {
        private readonly SqliteConnection connection;

        private TestDatabase(SqliteConnection connection, TestContextFactory factory, ReadRecorder recorder)
        {
            this.connection = connection;
            Factory = factory;
            Reads = recorder.Reads;
        }

        /// <summary>The text of every search sent to the database since it was made.</summary>
        public IReadOnlyList<string> Reads { get; }

        /// <summary>SQLite's own steps for one search, for example which index it uses.</summary>
        public async Task<IReadOnlyList<string>> ExplainAsync(string sql)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "EXPLAIN QUERY PLAN " + sql;
            await using var reader = await command.ExecuteReaderAsync();
            var steps = new List<string>();
            while (await reader.ReadAsync()) steps.Add(reader.GetString(3));
            return steps;
        }

        public TestContextFactory Factory { get; }

        public static async Task<TestDatabase> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var recorder = new ReadRecorder();
            var options = new DbContextOptionsBuilder<TradingFlowDbContext>()
                .UseSqlite(connection)
                .AddInterceptors(recorder)
                .Options;
            var factory = new TestContextFactory(options);
            await using var context = factory.CreateDbContext();
            await context.Database.MigrateAsync();
            return new TestDatabase(connection, factory, recorder);
        }

        public async ValueTask DisposeAsync() => await connection.DisposeAsync();
    }

    /// <summary>Keeps the text of every search that Entity Framework sends.</summary>
    private sealed class ReadRecorder : DbCommandInterceptor
    {
        public List<string> Reads { get; } = [];

        /// <summary>Notes the text and lets the search run unchanged.</summary>
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Reads.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    public sealed class TestContextFactory(DbContextOptions<TradingFlowDbContext> options)
        : IDbContextFactory<TradingFlowDbContext>
    {
        public TradingFlowDbContext CreateDbContext() => new(options);
    }
}
