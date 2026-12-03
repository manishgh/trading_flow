using System.Diagnostics;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;

namespace TradingFlow.Tests;

public sealed partial class PreparedMarketDataServiceTests
{
    private const int StartupRowsPerStock = 6240;
    private const int StartupStockCount = 24;

    /// <summary>Measures startup on the fixed 24-stock fixture and checks every leased path's actual SHA-256 count.</summary>
    [Fact]
    public async Task CommittedStartup_HashesEachReadLeaseOnce()
    {
        using var fixture = new Fixture();
        var provider = new CalendarSyntheticProvider(Path.Combine(fixture.Root, "raw")) { RowsPerSymbol = StartupRowsPerStock };
        var service = new PreparedMarketDataService(ConfiguredDataProviders.FromEnvironment(), _ => provider);
        var tickers = Enumerable.Range(1, StartupStockCount).Select(index => $"FIX{index:D2}").ToArray();
        var end = Start.AddMinutes(5 * StartupRowsPerStock);
        var run = fixture.Run("verify-only-measurement", tickers);
        run = run with
        {
            Intervals = ["5m"],
            Engine = run.Engine with { MaxRetainedReplayBars = 249600 },
            TimeWindow = new("fixed", 0, Start, end)
        };
        var (reference, binding) = await PrepareForCommittedStartupAsync(fixture, service, run, "verify-24-stocks");

        // One warm-up followed by five observations of the same captured bytes.
        for (var iteration = 0; iteration < 6; iteration++)
        {
            var clock = Stopwatch.StartNew();
            using var handle = await service.OpenCommittedAsync(reference, binding, default);
            clock.Stop();
            var metrics = handle.Metrics.Snapshot();
            var passes = handle.Metrics.Sha256PassesByPath;
            Assert.Equal(StartupRowsPerStock * StartupStockCount, metrics.CsvRowsParsed);
            Assert.Equal(handle.VerifiedFiles.Count, metrics.SourceFileOpens);
            Assert.Equal(handle.VerifiedFiles.Count, metrics.Sha256Passes);
            Assert.Equal(handle.VerifiedFiles.Order(), passes.Keys.Order());
            Assert.All(passes.Values, count => Assert.Equal(1, count));
            Assert.Equal(handle.VerifiedFiles.Sum(path => new FileInfo(path).Length), metrics.Sha256BytesHashed);

            if (iteration > 0)
                Console.WriteLine(FormattableString.Invariant(
                    $"iteration={iteration},openMs={clock.Elapsed.TotalMilliseconds:F3},csvMs={metrics.StageMilliseconds["prepared_csv_parse"]},actualFileHashMs={metrics.StageMilliseconds["prepared_sha256"]},rows={metrics.CsvRowsParsed},hashBytes={metrics.Sha256BytesHashed},hashPasses={metrics.Sha256Passes},filePassCounts=1x:{passes.Count}files"));
        }
        Assert.Equal(StartupStockCount, provider.Calls);
    }

    /// <summary>Continues to reject changed admitted documents, normalized data and original receipts by their reviewed checksums.</summary>
    [Theory]
    [InlineData("request")]
    [InlineData("snapshot")]
    [InlineData("version")]
    [InlineData("candles")]
    [InlineData("calendar")]
    [InlineData("receipt")]
    [InlineData("raw payload")]
    public async Task CommittedStartup_RejectsTamperedLeasedFile(string kind)
    {
        using var fixture = new Fixture();
        var provider = new CalendarSyntheticProvider(Path.Combine(fixture.Root, "raw"));
        var service = new PreparedMarketDataService(ConfiguredDataProviders.FromEnvironment(), _ => provider);
        var run = fixture.Run("tamper", ["AAA"]);
        var (reference, binding) = await PrepareForCommittedStartupAsync(fixture, service, run, "tamper-" + kind);
        string changed;
        using (var handle = await service.OpenCommittedAsync(reference, binding, default))
        {
            var files = handle.VerifiedFiles;
            changed = kind switch
            {
                "request" => reference.Path,
                "snapshot" => binding.SnapshotPath,
                "version" => files.First(path => Path.GetFileName(path).StartsWith("version-", StringComparison.Ordinal)),
                "candles" => Assert.Single(files, path => path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)),
                "calendar" => files.First(path => Path.GetFileName(path).StartsWith("sessions-", StringComparison.Ordinal) &&
                    path.StartsWith(run.NormalizedRoot, StringComparison.Ordinal)),
                "receipt" => files.First(path => path.StartsWith(run.RawRoot, StringComparison.Ordinal) &&
                    path.EndsWith(".manifest.json", StringComparison.Ordinal)),
                _ => files.First(path => path.StartsWith(run.RawRoot, StringComparison.Ordinal) &&
                    !path.EndsWith(".manifest.json", StringComparison.Ordinal))
            };
        }

        // A same-length change verifies byte hashing rather than the file-size check, and failure releases all acquired leases.
        var original = await File.ReadAllBytesAsync(changed);
        var tampered = original.ToArray();
        tampered[^1] ^= 1;
        await File.WriteAllBytesAsync(changed, tampered);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.OpenCommittedAsync(reference, binding, default));
        await File.WriteAllBytesAsync(changed, original);
        using var recovered = await service.OpenCommittedAsync(reference, binding, default);
        Assert.Equal(binding.SnapshotSha256, recovered.Summary.SnapshotSha256);
        Assert.Equal(1, provider.Calls);
    }

    /// <summary>Two child streams over the same lease keep independent positions and leave startup hash counts unchanged.</summary>
    [Fact]
    public async Task CommittedChildren_ReuseVerifiedFileWithIndependentReadPositions()
    {
        using var fixture = new Fixture();
        var provider = new CalendarSyntheticProvider(Path.Combine(fixture.Root, "raw")) { RowsPerSymbol = 780 };
        var service = new PreparedMarketDataService(ConfiguredDataProviders.FromEnvironment(), _ => provider);
        var end = Start.AddMinutes(5 * 780);
        var run = fixture.Run("independent-cursors", ["AAA"]);
        run = run with
        {
            Intervals = ["5m"],
            Engine = run.Engine with { MaxRetainedReplayBars = 780 },
            TimeWindow = new("fixed", 0, Start, end)
        };
        var (reference, binding) = await PrepareForCommittedStartupAsync(fixture, service, run, "independent-cursors");
        using var handle = await service.OpenCommittedAsync(reference, binding, default);
        var startup = handle.Metrics.Snapshot();
        var child = handle.CreateProvider(run);
        await using var first = child.GetBarsAsync(["AAA"], ["5m"], Start, end, default).GetAsyncEnumerator();
        await using var second = child.GetBarsAsync(["AAA"], ["5m"], Start, end, default).GetAsyncEnumerator();

        for (var index = 0; index < 780; index++)
        {
            Assert.True(await first.MoveNextAsync());
            Assert.True(await second.MoveNextAsync());
            Assert.Equal(Start.AddMinutes(5 * index), first.Current.Timestamp);
            Assert.Equal(first.Current, second.Current);
        }
        Assert.False(await first.MoveNextAsync());
        Assert.False(await second.MoveNextAsync());
        Assert.Equal(startup.CsvRowsParsed * 3, handle.Metrics.CsvRowsParsed);
        Assert.Equal(startup.Sha256Passes, handle.Metrics.Sha256Passes);
        Assert.Equal(startup.SourceFileOpens, handle.Metrics.SourceFileOpens);
    }

    /// <summary>A child entering a stricter observation boundary still cannot read protected parent rows.</summary>
    [Fact]
    public async Task CommittedChild_HonorsActiveResearchBoundary()
    {
        using var fixture = new Fixture();
        var run = fixture.Run("cutoff", ["AAA"]);
        var (reference, binding) = await PrepareForCommittedStartupAsync(fixture, fixture.Service, run, "cutoff");
        using var handle = await fixture.Service.OpenCommittedAsync(reference, binding, default);
        var child = handle.CreateProvider(run);

        using var boundary = ResearchObservationBoundary.Enter(Start.AddHours(1));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(child, "AAA"));
        Assert.Contains("protected observations", error.Message);
    }

    /// <summary>Commits an isolated synthetic source graph before the measured verify-only reopen.</summary>
    private static async Task<(PreparedMarketDataRequestReference Reference, PreparedMarketDataBinding Binding)>
        PrepareForCommittedStartupAsync(Fixture fixture, PreparedMarketDataService service, BacktestRunConfig run, string id)
    {
        var reference = await PreparedMarketDataService.WriteRequestAsync(fixture.Request(id, run),
            Path.Combine(fixture.Root, "admission", "request.json"), default);
        using var prepared = await service.PrepareAsync(reference, null, default);
        var snapshot = Assert.Single(prepared.VerifiedFiles, path => Path.GetFileName(path) == "snapshot.json");
        var binding = await PreparedMarketDataService.ReadCommittedBindingAsync(reference, snapshot, prepared.Summary.SnapshotSha256, default);
        return (reference, binding);
    }
}
