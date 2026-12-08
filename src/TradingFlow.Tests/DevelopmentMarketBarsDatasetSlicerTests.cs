using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingFlow.Cli;
using TradingFlow.Data.Evidence;
using TradingFlow.Data.Evidence.Parquet;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;
using TradingFlow.Engine.Storage;

namespace TradingFlow.Tests;

/// <summary>
/// Focused unit and integration tests for <see cref="DevelopmentMarketBarsDatasetSlicer"/> and
/// <see cref="DevelopmentSliceCommand"/> verifying physical holdout isolation, straddling-bar exclusion,
/// screen-bound dataset refusal, catalog lineage, zero-orphan idempotency, quality preservation, and CLI validation.
/// </summary>
public sealed class DevelopmentMarketBarsDatasetSlicerTests
{
    private const string SourceRunId = "slice-test-run";
    private const string SourceCodeVersion = "slice-test-code-v1";
    private const string SourceNormalizer = "slice-test-normalizer-v1";
    private static readonly string SourceConfigHash = new('a', 64);

    [Fact]
    public async Task SliceAsync_ExcludesPostCutoffAndStraddlingBars_NarrowsProvenance_AndUnblocksEvidenceProvider()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var (catalog, store, sourceDataset, _) = await SeedMultiYearCatalogAsync(tempDir);
            var cutoffUtc = new DateTimeOffset(2023, 1, 1, 5, 0, 0, TimeSpan.Zero);
            var reader = new ParquetEvidencePartitionDataReader(new EvidenceParquetCodec(), store);
            var rawArchive = new FileSystemRawArchiveWriter(new RawArchiveOptions(Path.Combine(tempDir, "raw")));

            // Confirm the source dataset is refused by EvidenceCatalogMarketDataProvider under the protected boundary.
            var sourceProvider = new EvidenceCatalogMarketDataProvider(
                new EvidenceCatalogProviderConfig(
                    CatalogPath: Path.Combine(tempDir, "catalog.db"),
                    ArtifactRoot: Path.Combine(tempDir, "objects"),
                    RankedListSha256: new string('1', 64),
                    DailyDatasetId: sourceDataset.DatasetId,
                    ExchangeSessionsDatasetId: new string('0', 64),
                    FiveMinuteDatasetIds: [],
                    OneMinuteDatasetIds: []),
                catalog.GetDatasetAsync,
                reader,
                rawArchive);
            using (ResearchObservationBoundary.Enter(cutoffUtc))
            {
                var blocked = await Assert.ThrowsAsync<InvalidDataException>(() =>
                    sourceProvider.CaptureHistoricalBarsAsync(
                        "AAA",
                        "1d",
                        new DateTimeOffset(2022, 1, 1, 5, 0, 0, TimeSpan.Zero),
                        cutoffUtc,
                        10_000,
                        CancellationToken.None));
                Assert.Contains("crosses the protected research boundary", blocked.Message, StringComparison.Ordinal);
            }

            // Slice offline strictly before 2023-01-01T05:00:00Z.
            var slicer = new DevelopmentMarketBarsDatasetSlicer(catalog, store);
            var result = await slicer.SliceAsync(new DevelopmentDatasetSliceRequest(sourceDataset.DatasetId, cutoffUtc));

            Assert.Equal(sourceDataset.DatasetId, result.SourceDatasetId);
            Assert.False(result.AlreadyExisted);
            Assert.NotEqual(sourceDataset.DatasetId, result.DerivedDatasetId);
            Assert.Equal(2, result.SourcePartitions);
            Assert.Equal(1, result.PublishedPartitions);
            Assert.Equal(1, result.SkippedPartitions);
            // Partition 1 seeded 5 bars for AAA + BBB:
            //   1) AAA 2022-06-01 [04:00Z, +1d) -> RETAINED
            //   2) AAA 2022-12-31 [05:00Z, 2023-01-01T05:00Z) exact BarEndUtc == cutoff -> RETAINED
            //   3) AAA 2022-12-31 [12:00Z, 2023-01-01T12:00Z) straddling BarEndUtc > cutoff -> EXCLUDED
            //   4) AAA 2023-01-01 [05:00Z, +1d) BarStartUtc == cutoff -> EXCLUDED
            //   5) BBB 2024-03-01 [05:00Z, +1d) post-cutoff symbol (obs-2) -> EXCLUDED
            Assert.Equal(2, result.RetainedRows);
            Assert.True(result.MaximumSourceTimestampUtc < cutoffUtc);

            // Verify derived manifest metadata, lineage, narrowed symbols/securities/issuers, pruned observations, and preserved quality warnings.
            var derived = await catalog.GetDatasetAsync(result.DerivedDatasetId);
            Assert.NotNull(derived);
            Assert.Equal(sourceDataset.CollectionJobId, derived!.CollectionJobId);
            Assert.Equal(sourceDataset.CollectionPlanHash, derived.CollectionPlanHash);
            Assert.Equal(sourceDataset.DatasetId, derived.Attributes["derived_from_dataset_id"]);
            Assert.Equal(cutoffUtc.ToString("O"), derived.Attributes["development_end_before_utc"]);
            Assert.Equal("offline_development_slice", derived.Attributes["derivation_kind"]);
            Assert.Contains(derived.Quality.Issues, issue => issue.Code == "source_dataset_note");

            var derivedPartition = Assert.Single(derived.Partitions);
            Assert.True(derivedPartition.MaximumSourceTimestampUtc < cutoffUtc);
            Assert.True(derivedPartition.Provenance.RequestedEndUtc <= cutoffUtc);
            Assert.Equal(["AAA"], derivedPartition.Provenance.Symbols);
            Assert.Equal(["sec-aaa"], derivedPartition.Provenance.SecurityIds);
            Assert.Empty(derivedPartition.Provenance.IssuerIds); // BBB dropped -> unmapped issuer list cleared
            Assert.Equal(["obs-1"], derivedPartition.SourceObservations.Select(o => o.ObservationId).ToArray());
            Assert.Contains(derivedPartition.Quality.Issues, issue => issue.Code == "source_partition_note");

            var derivedRows = await reader.ReadMarketBarsAsync(derived);
            Assert.Equal(2, derivedRows.Count);
            Assert.All(derivedRows, row =>
            {
                Assert.True(row.BarStartUtc < cutoffUtc);
                Assert.True(row.BarEndUtc <= cutoffUtc);
                Assert.True(row.SourceTimestampUtc < cutoffUtc);
            });

            // Confirm untouched source dataset still retains all 6 original rows across both partitions.
            var untouchedSource = await catalog.GetDatasetAsync(sourceDataset.DatasetId);
            Assert.NotNull(untouchedSource);
            var untouchedRows = await reader.ReadMarketBarsAsync(untouchedSource!);
            Assert.Equal(6, untouchedRows.Count);

            // Confirm EvidenceCatalogMarketDataProvider now serves the sliced development dataset cleanly under the exact same protected boundary.
            var derivedProvider = new EvidenceCatalogMarketDataProvider(
                new EvidenceCatalogProviderConfig(
                    CatalogPath: Path.Combine(tempDir, "catalog.db"),
                    ArtifactRoot: Path.Combine(tempDir, "objects"),
                    RankedListSha256: new string('1', 64),
                    DailyDatasetId: result.DerivedDatasetId,
                    ExchangeSessionsDatasetId: new string('0', 64),
                    FiveMinuteDatasetIds: [],
                    OneMinuteDatasetIds: []),
                catalog.GetDatasetAsync,
                reader,
                rawArchive);
            using (ResearchObservationBoundary.Enter(cutoffUtc))
            {
                var capture = await derivedProvider.CaptureHistoricalBarsAsync(
                    "AAA",
                    "1d",
                    new DateTimeOffset(2022, 1, 1, 5, 0, 0, TimeSpan.Zero),
                    cutoffUtc,
                    10_000,
                    CancellationToken.None);
                Assert.Equal(2, capture.Bars.Count);
                Assert.All(capture.Bars, bar => Assert.True(bar.Timestamp < cutoffUtc));
            }
        }
        finally
        {
            DeleteTempDirectory(tempDir);
        }
    }

    [Fact]
    public async Task SliceAsync_RepeatedCallAtLaterClock_IsIdempotentWithZeroOrphanManifestsOrSupersededRows()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var (catalog, store, sourceDataset, _) = await SeedMultiYearCatalogAsync(tempDir);
            var cutoffUtc = new DateTimeOffset(2023, 1, 1, 5, 0, 0, TimeSpan.Zero);
            var clock = new SteppingTimeProvider(new DateTimeOffset(2026, 12, 8, 6, 0, 0, TimeSpan.Zero));
            var slicer = new DevelopmentMarketBarsDatasetSlicer(catalog, store, clock);

            var first = await slicer.SliceAsync(new DevelopmentDatasetSliceRequest(sourceDataset.DatasetId, cutoffUtc));
            var manifestsRoot = Path.Combine(tempDir, "objects", "manifests", "datasets");
            var manifestFilesAfterFirst = Directory.GetFiles(manifestsRoot, "*", SearchOption.AllDirectories).Length;

            // Advance the clock and re-run the exact same slice request.
            clock.Advance(TimeSpan.FromMinutes(15));
            var second = await slicer.SliceAsync(new DevelopmentDatasetSliceRequest(sourceDataset.DatasetId, cutoffUtc));
            var manifestFilesAfterSecond = Directory.GetFiles(manifestsRoot, "*", SearchOption.AllDirectories).Length;

            Assert.False(first.AlreadyExisted);
            Assert.True(second.AlreadyExisted);
            Assert.Equal(first.DerivedDatasetId, second.DerivedDatasetId);
            Assert.Equal(first.RetainedRows, second.RetainedRows);
            Assert.Equal(first.MinimumSourceTimestampUtc, second.MinimumSourceTimestampUtc);
            Assert.Equal(first.MaximumSourceTimestampUtc, second.MaximumSourceTimestampUtc);
            Assert.Equal(manifestFilesAfterFirst, manifestFilesAfterSecond);

            // Confirm zero duplicate rows in the committed dataset and zero Superseded rows in artifact_publications.
            var reader = new ParquetEvidencePartitionDataReader(new EvidenceParquetCodec(), store);
            var derived = await catalog.GetDatasetAsync(first.DerivedDatasetId);
            Assert.Equal(2, (await reader.ReadMarketBarsAsync(derived!)).Count);

            await using var conn = new SqliteConnection($"Data Source={Path.Combine(tempDir, "catalog.db")}");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM artifact_publications WHERE state = 'Superseded';";
            var supersededCount = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            Assert.Equal(0, supersededCount);
        }
        finally
        {
            DeleteTempDirectory(tempDir);
        }
    }

    [Fact]
    public async Task SliceAsync_FailsClosedOnInvalidCutoffNonMarketBarsScreenBoundDatasetOrEmptySlice()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var (catalog, store, sourceDataset, extraDatasets) = await SeedMultiYearCatalogAsync(tempDir);
            var slicer = new DevelopmentMarketBarsDatasetSlicer(catalog, store);
            var validCutoff = new DateTimeOffset(2023, 1, 1, 5, 0, 0, TimeSpan.Zero);

            // Non-UTC offset rejected.
            await Assert.ThrowsAsync<ArgumentException>(() =>
                slicer.SliceAsync(new DevelopmentDatasetSliceRequest(
                    sourceDataset.DatasetId,
                    new DateTimeOffset(2023, 1, 1, 0, 0, 0, TimeSpan.FromHours(-5)))));

            // Historical floor (<= 2016-01-01T00:00:00Z) rejected.
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                slicer.SliceAsync(new DevelopmentDatasetSliceRequest(
                    sourceDataset.DatasetId,
                    new DateTimeOffset(2016, 1, 1, 0, 0, 0, TimeSpan.Zero))));

            // Future cutoff rejected.
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                slicer.SliceAsync(new DevelopmentDatasetSliceRequest(
                    sourceDataset.DatasetId,
                    DateTimeOffset.UtcNow.AddDays(5))));

            // Cutoff before all rows (0 retained rows) rejected.
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                slicer.SliceAsync(new DevelopmentDatasetSliceRequest(
                    sourceDataset.DatasetId,
                    new DateTimeOffset(2020, 1, 1, 5, 0, 0, TimeSpan.Zero))));

            // Missing dataset rejected.
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                slicer.SliceAsync(new DevelopmentDatasetSliceRequest(new string('9', 64), validCutoff)));

            // Non-MarketBarsAsTraded dataset kind rejected (approved design Section 3.3 #3).
            var wrongKindEx = await Assert.ThrowsAsync<InvalidDataException>(() =>
                slicer.SliceAsync(new DevelopmentDatasetSliceRequest(extraDatasets.AdjustedDatasetId, validCutoff)));
            Assert.Contains("MarketBarsAsTraded", wrongKindEx.Message, StringComparison.Ordinal);

            // Screen-bound ranked_list_sha256 dataset rejected to prevent ResearchScreenSources auto-discovery collisions.
            var screenBoundEx = await Assert.ThrowsAsync<InvalidDataException>(() =>
                slicer.SliceAsync(new DevelopmentDatasetSliceRequest(extraDatasets.ScreenBoundDatasetId, validCutoff)));
            Assert.Contains("ranked_list_sha256", screenBoundEx.Message, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDirectory(tempDir);
        }
    }

    [Fact]
    public async Task DevelopmentSliceCommand_ValidatesPathsAndOptionsAndExecutesWithCustomPrefix()
    {
        var tempDir = CreateTempDirectory();
        try
        {
            var (_, _, sourceDataset, _) = await SeedMultiYearCatalogAsync(tempDir);
            var catalogPath = Path.Combine(tempDir, "catalog.db");
            var artifactRoot = Path.Combine(tempDir, "objects");

            // Non-UTC offset rejected.
            using (var badOut = new StringWriter())
            {
                await Assert.ThrowsAsync<ArgumentException>(() => DevelopmentSliceCommand.RunAsync(
                    [
                        "--catalog", catalogPath,
                        "--artifact-root", artifactRoot,
                        "--source-dataset", sourceDataset.DatasetId,
                        "--end-before-utc", "2023-01-01T00:00:00-05:00"
                    ],
                    badOut,
                    CancellationToken.None));
            }

            // Ambiguous suffix-less timestamp rejected.
            using (var badOut = new StringWriter())
            {
                await Assert.ThrowsAsync<ArgumentException>(() => DevelopmentSliceCommand.RunAsync(
                    [
                        "--catalog", catalogPath,
                        "--artifact-root", artifactRoot,
                        "--source-dataset", sourceDataset.DatasetId,
                        "--end-before-utc", "2023-01-01T05:00:00"
                    ],
                    badOut,
                    CancellationToken.None));
            }

            // Unknown or duplicate options rejected.
            using (var badOut = new StringWriter())
            {
                await Assert.ThrowsAsync<ArgumentException>(() => DevelopmentSliceCommand.RunAsync(
                    ["--catalog", catalogPath, "--unknown", "value"], badOut, CancellationToken.None));
                await Assert.ThrowsAsync<ArgumentException>(() => DevelopmentSliceCommand.RunAsync(
                    ["--catalog", catalogPath, "--catalog", catalogPath], badOut, CancellationToken.None));
            }

            // Nonexistent --artifact-root fails without creating the directory on disk.
            var missingRoot = Path.Combine(tempDir, "does-not-exist-objects");
            using (var badOut = new StringWriter())
            {
                await Assert.ThrowsAsync<DirectoryNotFoundException>(() => DevelopmentSliceCommand.RunAsync(
                    [
                        "--catalog", catalogPath,
                        "--artifact-root", missingRoot,
                        "--source-dataset", sourceDataset.DatasetId,
                        "--end-before-utc", "2023-01-01T05:00:00Z"
                    ],
                    badOut,
                    CancellationToken.None));
            }
            Assert.False(Directory.Exists(missingRoot));

            // Valid CLI execution with custom --partition-prefix prints JSON summary and commits dataset.
            using var output = new StringWriter();
            var exitCode = await DevelopmentSliceCommand.RunAsync(
                [
                    "--catalog", catalogPath,
                    "--artifact-root", artifactRoot,
                    "--source-dataset", sourceDataset.DatasetId,
                    "--end-before-utc", "2023-01-01T05:00:00Z",
                    "--partition-prefix", "dev-2022"
                ],
                output,
                CancellationToken.None);

            Assert.Equal(0, exitCode);
            using var json = JsonDocument.Parse(output.ToString());
            Assert.Equal(sourceDataset.DatasetId, json.RootElement.GetProperty("sourceDatasetId").GetString());
            Assert.Equal(2, json.RootElement.GetProperty("retainedRows").GetInt64());
            Assert.Equal(1, json.RootElement.GetProperty("publishedPartitions").GetInt32());
            Assert.Equal(1, json.RootElement.GetProperty("skippedPartitions").GetInt32());
        }
        finally
        {
            DeleteTempDirectory(tempDir);
        }
    }

    // Holds secondary seeded datasets used to verify kind and ranked_list_sha256 refusal guards.
    private sealed record ExtraSeedDatasets(string AdjustedDatasetId, string ScreenBoundDatasetId);

    // Seeds a SQLite evidence catalog with one un-scoped MarketBarsAsTraded dataset (2 partitions including a straddling bar
    // and post-cutoff symbol/observation), plus a MarketBarsResearchAdjusted dataset and a screen-bound ranked_list_sha256 dataset.
    private static async Task<(SqliteEvidenceCatalog Catalog, FileSystemImmutableArtifactStore Store, EvidenceDatasetManifest Source, ExtraSeedDatasets Extra)>
        SeedMultiYearCatalogAsync(string root)
    {
        var store = new FileSystemImmutableArtifactStore(new ImmutableArtifactStoreOptions(Path.Combine(root, "objects")));
        var catalog = new SqliteEvidenceCatalog(
            new EvidenceCatalogOptions(Path.Combine(root, "catalog.db"), EvidenceCatalogOpenMode.BootstrapNew),
            store);

        var createdAt = new DateTimeOffset(2026, 10, 31, 0, 0, 0, TimeSpan.Zero);
        var plan = new EvidenceCollectionPlan(
            createdAt,
            SourceRunId,
            SourceConfigHash,
            SourceCodeVersion,
            "synthetic-collector-v1",
            "slice-test-v1",
            [
                new EvidenceCollectionRequest(
                    "req-1",
                    "alpaca",
                    "/v2/stocks/bars",
                    ["AAA", "BBB", "IPO24"],
                    new DateTimeOffset(2022, 1, 1, 5, 0, 0, TimeSpan.Zero),
                    createdAt,
                    "sip",
                    "raw",
                    "USD",
                    new DateOnly(2026, 10, 31))
            ]);
        await catalog.RegisterCollectionPlanAsync(plan);

        var sourceRef1 = await SeedObservationAsync(catalog, store, plan, "obs-1", """{"bars":["obs1"]}""", createdAt);
        var sourceRef2 = await SeedObservationAsync(catalog, store, plan, "obs-2", """{"bars":["obs2"]}""", createdAt);

        var publisher = new EvidenceParquetPartitionPublisher(new EvidenceParquetCodec(), store);
        var partitionQuality = new EvidenceQualityReport(
            [new EvidenceQualityIssue("source_partition_note", EvidenceQualitySeverity.Information, "Preserved partition note.")]);
        var datasetQuality = new EvidenceQualityReport(
            [new EvidenceQualityIssue("source_dataset_note", EvidenceQualitySeverity.Information, "Preserved dataset note.")]);

        var p1Rows = new[]
        {
            MakeBar(sourceRef1, "AAA", new DateTimeOffset(2022, 6, 1, 4, 0, 0, TimeSpan.Zero), TimeSpan.FromDays(1), 100m),
            // Exact half-open boundary: BarEndUtc == 2023-01-01T05:00:00Z -> must be retained.
            MakeBar(sourceRef1, "AAA", new DateTimeOffset(2022, 12, 31, 5, 0, 0, TimeSpan.Zero), TimeSpan.FromDays(1), 105m),
            // Straddling bar: BarStartUtc < cutoff but BarEndUtc == 2023-01-01T12:00:00Z > cutoff -> must be excluded.
            MakeBar(sourceRef1, "AAA", new DateTimeOffset(2022, 12, 31, 12, 0, 0, TimeSpan.Zero), TimeSpan.FromDays(1), 106m),
            // Exact start boundary: BarStartUtc == cutoff -> must be excluded.
            MakeBar(sourceRef1, "AAA", new DateTimeOffset(2023, 1, 1, 5, 0, 0, TimeSpan.Zero), TimeSpan.FromDays(1), 110m),
            // Post-cutoff second symbol tied to obs-2 -> must be excluded and obs-2 pruned from partition lineage.
            MakeBar(sourceRef2, "BBB", new DateTimeOffset(2024, 3, 1, 5, 0, 0, TimeSpan.Zero), TimeSpan.FromDays(1), 140m)
        };
        var p1 = await publisher.PublishMarketBarsAsTradedAsync(
            new EvidenceParquetPartitionRequest(
                "request-daily-bars-00000",
                EvidenceDatasetKind.MarketBarsAsTraded,
                1,
                new EvidencePartitionProvenance(
                    "alpaca", "/v2/stocks/bars", "sip", "raw", "USD",
                    new DateOnly(2026, 10, 31),
                    ["sec-aaa", "sec-bbb"], ["issuer-aaa", "issuer-bbb"], ["AAA", "BBB"], "1d",
                    new DateTimeOffset(2022, 1, 1, 5, 0, 0, TimeSpan.Zero),
                    new DateTimeOffset(2026, 10, 31, 4, 0, 0, TimeSpan.Zero)),
                [sourceRef1, sourceRef2],
                SourceRunId,
                SourceConfigHash,
                SourceNormalizer,
                SourceCodeVersion,
                partitionQuality,
                new EvidenceObjectNamespace("normalized/market-bars-as-traded")),
            p1Rows);

        var p2Rows = new[]
        {
            MakeBar(sourceRef2, "IPO24", new DateTimeOffset(2024, 6, 3, 4, 0, 0, TimeSpan.Zero), TimeSpan.FromDays(1), 50m)
        };
        var p2 = await publisher.PublishMarketBarsAsTradedAsync(
            new EvidenceParquetPartitionRequest(
                "request-daily-bars-00001",
                EvidenceDatasetKind.MarketBarsAsTraded,
                1,
                new EvidencePartitionProvenance(
                    "alpaca", "/v2/stocks/bars", "sip", "raw", "USD",
                    new DateOnly(2026, 10, 31),
                    ["sec-ipo24"], ["issuer-ipo24"], ["IPO24"], "1d",
                    new DateTimeOffset(2022, 1, 1, 5, 0, 0, TimeSpan.Zero),
                    new DateTimeOffset(2026, 10, 31, 4, 0, 0, TimeSpan.Zero)),
                [sourceRef2],
                SourceRunId,
                SourceConfigHash,
                SourceNormalizer,
                SourceCodeVersion,
                new EvidenceQualityReport(),
                new EvidenceObjectNamespace("normalized/market-bars-as-traded")),
            p2Rows);

        var dataset = EvidenceParquetPartitionPublisher.BuildDatasetManifest(
            EvidenceDatasetKind.MarketBarsAsTraded,
            1,
            createdAt.AddMinutes(1),
            plan.JobId,
            plan.LogicalPlanHash,
            SourceConfigHash,
            SourceCodeVersion,
            SourceNormalizer,
            "sip",
            [p1, p2],
            datasetQuality);
        await catalog.CommitDatasetAsync(dataset);

        // Seed a non-MarketBarsAsTraded dataset (MarketBarsResearchAdjusted) to test kind refusal.
        var adjustedRow = new MarketBarEvidenceRow(
            1, SourceRunId, SourceConfigHash, SourceCodeVersion, "sip", "sec-aaa", "AAA",
            new DateTimeOffset(2022, 6, 1, 4, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2022, 6, 2, 4, 0, 0, TimeSpan.Zero),
            "1d",
            EvidenceFixedDecimal.ToPriceUnits(100m), EvidenceFixedDecimal.ToPriceUnits(101m),
            EvidenceFixedDecimal.ToPriceUnits(99m), EvidenceFixedDecimal.ToPriceUnits(100.5m),
            null, 100_000, null, "all", "USD",
            new DateTimeOffset(2022, 6, 1, 4, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2022, 6, 2, 4, 0, 0, TimeSpan.Zero),
            [new EvidenceRowSourceAddress(sourceRef1.ObservationId, sourceRef1.Artifact.Content.Sha256)]);
        var adjustedPartition = await publisher.PublishResearchAdjustedMarketBarsAsync(
            new EvidenceParquetPartitionRequest(
                "adjusted-bars-00000",
                EvidenceDatasetKind.MarketBarsResearchAdjusted,
                1,
                new EvidencePartitionProvenance(
                    "alpaca", "/v2/stocks/bars", "sip", "all", "USD",
                    new DateOnly(2026, 10, 31),
                    ["sec-aaa"], [], ["AAA"], "1d",
                    new DateTimeOffset(2022, 1, 1, 5, 0, 0, TimeSpan.Zero),
                    new DateTimeOffset(2026, 10, 31, 4, 0, 0, TimeSpan.Zero)),
                [sourceRef1],
                SourceRunId,
                SourceConfigHash,
                SourceNormalizer,
                SourceCodeVersion,
                new EvidenceQualityReport(),
                new EvidenceObjectNamespace("normalized/market-bars-adjusted")),
            [adjustedRow]);
        var adjustedDataset = EvidenceParquetPartitionPublisher.BuildDatasetManifest(
            EvidenceDatasetKind.MarketBarsResearchAdjusted,
            1,
            createdAt.AddMinutes(2),
            plan.JobId,
            plan.LogicalPlanHash,
            SourceConfigHash,
            SourceCodeVersion,
            SourceNormalizer,
            "sip",
            [adjustedPartition],
            new EvidenceQualityReport());
        await catalog.CommitDatasetAsync(adjustedDataset);

        // Seed a screen-bound ranked_list_sha256 dataset to verify refusal against screen auto-discovery collisions.
        var screenBoundDataset = EvidenceParquetPartitionPublisher.BuildDatasetManifest(
            EvidenceDatasetKind.MarketBarsAsTraded,
            1,
            createdAt.AddMinutes(3),
            plan.JobId,
            plan.LogicalPlanHash,
            SourceConfigHash,
            SourceCodeVersion,
            SourceNormalizer,
            "sip",
            [p1],
            new EvidenceQualityReport(),
            new Dictionary<string, string> { ["ranked_list_sha256"] = new string('b', 64) });
        await catalog.CommitDatasetAsync(screenBoundDataset);

        return (catalog, store, dataset, new ExtraSeedDatasets(adjustedDataset.DatasetId, screenBoundDataset.DatasetId));
    }

    // Stores one raw provider JSON payload in the immutable store and registers its source observation in the catalog.
    private static async Task<EvidenceSourceReference> SeedObservationAsync(
        SqliteEvidenceCatalog catalog,
        FileSystemImmutableArtifactStore store,
        EvidenceCollectionPlan plan,
        string observationId,
        string jsonPayload,
        DateTimeOffset createdAt)
    {
        var rawBytes = Encoding.UTF8.GetBytes(jsonPayload);
        var rawArtifact = new EvidenceArtifactReference(
            new EvidenceContentAddress(
                Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant(),
                rawBytes.LongLength,
                "application/json"),
            new EvidenceObjectNamespace("raw/synthetic"));
        await store.PutIfAbsentAsync(new(rawArtifact), rawBytes);
        var observation = new EvidenceSourceObservation(
            observationId,
            plan.JobId,
            plan.LogicalPlanHash,
            plan.CollectionAttemptHash,
            "req-1",
            "page-" + observationId,
            "alpaca",
            "/v2/stocks/bars",
            EvidenceTransportKind.Http,
            200,
            ["AAA", "BBB", "IPO24"],
            new DateTimeOffset(2022, 1, 1, 5, 0, 0, TimeSpan.Zero),
            createdAt,
            "sip",
            "raw",
            "USD",
            new DateOnly(2026, 10, 31),
            null,
            null,
            null,
            createdAt,
            rawArtifact,
            plan.RunId,
            plan.ConfigHash,
            plan.CodeVersion,
            new Dictionary<string, string> { ["content-type"] = "application/json" });
        await catalog.RegisterSourceObservationAsync(observation);
        return observation.ToReference();
    }

    // Constructs one as-traded SIP bar row with explicit start timestamp and duration for boundary tests.
    private static MarketBarEvidenceRow MakeBar(
        EvidenceSourceReference source,
        string symbol,
        DateTimeOffset startUtc,
        TimeSpan duration,
        decimal price) =>
        new(
            1,
            SourceRunId,
            SourceConfigHash,
            SourceCodeVersion,
            "sip",
            "sec-" + symbol.ToLowerInvariant(),
            symbol,
            startUtc,
            startUtc + duration,
            "1d",
            EvidenceFixedDecimal.ToPriceUnits(price),
            EvidenceFixedDecimal.ToPriceUnits(price + 1m),
            EvidenceFixedDecimal.ToPriceUnits(price - 1m),
            EvidenceFixedDecimal.ToPriceUnits(price + 0.5m),
            null,
            100_000,
            null,
            "raw",
            "USD",
            startUtc,
            startUtc + duration,
            [new EvidenceRowSourceAddress(source.ObservationId, source.Artifact.Content.Sha256)]);

    // Creates a unique temporary directory under the system temp root for isolated SQLite catalog tests.
    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "tf-dev-slice-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    // Clears pooled SQLite handles before deleting a test temp folder on Windows.
    private static void DeleteTempDirectory(string path)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    // Deterministic controllable UTC clock for verifying repeat-call idempotency across distinct timestamps.
    private sealed class SteppingTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset currentUtc = initialUtc;

        /// <summary>Advances the synthetic UTC clock by <paramref name="delta"/>.</summary>
        public void Advance(TimeSpan delta) => currentUtc += delta;

        /// <inheritdoc />
        public override DateTimeOffset GetUtcNow() => currentUtc;
    }
}
