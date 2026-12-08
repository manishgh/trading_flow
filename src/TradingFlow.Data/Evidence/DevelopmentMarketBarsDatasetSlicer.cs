using System.Globalization;
using TradingFlow.Data.Evidence.Parquet;
using TradingFlow.Domain.Research;
using TradingFlow.Engine.Research;
using TradingFlow.Engine.Storage;

namespace TradingFlow.Data.Evidence;

/// <summary>Inputs describing one offline development-only slice of an existing <see cref="EvidenceDatasetKind.MarketBarsAsTraded"/> dataset.</summary>
public sealed record DevelopmentDatasetSliceRequest(
    string SourceDatasetId,
    DateTimeOffset EndBeforeUtc,
    string? PartitionPrefix = null);

/// <summary>Summary returned after slicing and committing a development-only <see cref="EvidenceDatasetKind.MarketBarsAsTraded"/> dataset.</summary>
public sealed record DevelopmentDatasetSliceResult(
    string SourceDatasetId,
    string DerivedDatasetId,
    bool AlreadyExisted,
    DateTimeOffset EndBeforeUtc,
    int SourcePartitions,
    int PublishedPartitions,
    int SkippedPartitions,
    long RetainedRows,
    DateTimeOffset MinimumSourceTimestampUtc,
    DateTimeOffset MaximumSourceTimestampUtc);

/// <summary>
/// Derives an immutable development-only <see cref="EvidenceDatasetKind.MarketBarsAsTraded"/> dataset offline from an
/// existing committed catalog dataset by physically excluding every bar that starts at or after, or completes after,
/// an exclusive UTC cutoff. Preserves original collection-job, plan, quality, and provider-receipt lineage while leaving
/// the source dataset untouched and making zero external provider calls.
/// </summary>
public sealed class DevelopmentMarketBarsDatasetSlicer(
    SqliteEvidenceCatalog catalog,
    IImmutableArtifactStore artifactStore,
    TimeProvider? timeProvider = null)
{
    public const string SliceCodeVersion = "evidence-slice-development-v1";
    public const string SliceNormalizerVersion = "development-slice-v1";
    private static readonly DateTimeOffset EvidenceFloorUtc = new(2016, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly SqliteEvidenceCatalog catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    private readonly IImmutableArtifactStore artifactStore = artifactStore ?? throw new ArgumentNullException(nameof(artifactStore));
    private readonly TimeProvider timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Reads verified Parquet partitions from <paramref name="request"/>.<see cref="DevelopmentDatasetSliceRequest.SourceDatasetId"/>,
    /// publishes new immutable Parquet partitions retaining only completed bars strictly bounded by
    /// <see cref="DevelopmentDatasetSliceRequest.EndBeforeUtc"/>, and commits the derived dataset idempotently into the
    /// evidence catalog without creating superseded publications on repeat calls.
    /// </summary>
    public async Task<DevelopmentDatasetSliceResult> SliceAsync(
        DevelopmentDatasetSliceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var nowUtc = timeProvider.GetUtcNow();
        var (sourceDatasetId, endBeforeUtc, partitionPrefix) = ValidateRequest(request, nowUtc);
        var source = await LoadVerifiedSourceDatasetAsync(sourceDatasetId, cancellationToken);
        var derivedConfigHash = ComputeDerivedConfigHash(source.DatasetId, endBeforeUtc, partitionPrefix);

        // Short-circuit idempotent repeat calls before decoding/encoding Parquet partitions or writing new manifest objects.
        var existing = await FindExistingDerivedDatasetAsync(source, derivedConfigHash, endBeforeUtc, cancellationToken);
        if (existing is not null)
        {
            return BuildResultFromCommitted(source, existing, alreadyExisted: true, endBeforeUtc);
        }

        var codec = new EvidenceParquetCodec();
        var reader = new ParquetEvidencePartitionDataReader(codec, artifactStore);
        var publisher = new EvidenceParquetPartitionPublisher(codec, artifactStore);

        var publishedPartitions = new List<EvidenceDatasetPartitionManifest>();
        var skippedPartitions = 0;

        foreach (var sourcePartition in source.Partitions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sliced = await SlicePartitionAsync(
                source,
                sourcePartition,
                endBeforeUtc,
                partitionPrefix,
                derivedConfigHash,
                reader,
                publisher,
                cancellationToken);
            if (sliced is null)
            {
                skippedPartitions++;
                continue;
            }

            publishedPartitions.Add(sliced);
        }

        if (publishedPartitions.Count == 0)
        {
            throw new InvalidDataException(
                $"Source dataset '{source.DatasetId}' contains no completed market bars bounded by {endBeforeUtc:O}; cannot publish an empty development dataset.");
        }

        var manifest = EvidenceParquetPartitionPublisher.BuildDatasetManifest(
            source.Kind,
            source.SchemaVersion,
            nowUtc,
            source.CollectionJobId,
            source.CollectionPlanHash,
            derivedConfigHash,
            SliceCodeVersion,
            SliceNormalizerVersion,
            source.DataFeed,
            publishedPartitions,
            source.Quality,
            BuildDerivedAttributes(source, endBeforeUtc));

        var commit = await catalog.CommitDatasetAsync(manifest, cancellationToken);
        var authoritative = commit.AlreadyCommitted
            ? await catalog.GetDatasetAsync(commit.Id, cancellationToken) ?? manifest
            : manifest;
        return BuildResultFromCommitted(source, authoritative, commit.AlreadyCommitted, endBeforeUtc);
    }

    // Validates request parameters against UTC, historical floor, and non-future bounds before opening catalog artifacts.
    private static (string SourceDatasetId, DateTimeOffset EndBeforeUtc, string PartitionPrefix) ValidateRequest(
        DevelopmentDatasetSliceRequest request,
        DateTimeOffset nowUtc)
    {
        var sourceDatasetId = ResearchStartIdentity.RequireSha256(request.SourceDatasetId);
        if (request.EndBeforeUtc.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException(
                $"EndBeforeUtc must be a UTC timestamp with zero offset; got '{request.EndBeforeUtc:O}'.",
                nameof(request));
        }

        if (request.EndBeforeUtc <= EvidenceFloorUtc)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                $"EndBeforeUtc ({request.EndBeforeUtc:O}) must be strictly after {EvidenceFloorUtc:O}.");
        }

        if (request.EndBeforeUtc > nowUtc)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                $"EndBeforeUtc ({request.EndBeforeUtc:O}) cannot be in the future relative to {nowUtc:O}.");
        }

        var prefix = String.IsNullOrWhiteSpace(request.PartitionPrefix)
            ? String.Create(CultureInfo.InvariantCulture, $"dev-slice-{request.EndBeforeUtc:yyyyMMddTHHmmss}Z")
            : request.PartitionPrefix.Trim();
        return (sourceDatasetId, request.EndBeforeUtc, prefix);
    }

    // Loads and verifies the committed source dataset manifest, refusing missing, mutated, non-as-traded, or screen-scoped datasets.
    private async Task<EvidenceDatasetManifest> LoadVerifiedSourceDatasetAsync(
        string sourceDatasetId,
        CancellationToken cancellationToken)
    {
        var source = await catalog.GetDatasetAsync(sourceDatasetId, cancellationToken)
            ?? throw new InvalidDataException($"Source dataset '{sourceDatasetId}' was not found in the evidence catalog.");
        if (!source.DatasetId.Equals(sourceDatasetId, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Source dataset '{sourceDatasetId}' failed identity check (manifest computed '{source.DatasetId}').");
        }

        if (source.Kind != EvidenceDatasetKind.MarketBarsAsTraded)
        {
            throw new InvalidDataException(
                $"Source dataset '{sourceDatasetId}' has kind '{source.Kind}'; development slicing supports only '{EvidenceDatasetKind.MarketBarsAsTraded}'.");
        }

        if (source.Attributes.ContainsKey("ranked_list_sha256"))
        {
            throw new InvalidDataException(
                $"Source dataset '{sourceDatasetId}' is bound to a research screen ('ranked_list_sha256'). Slicing screen-bound datasets into the same catalog would collide with screen auto-discovery; slice un-scoped bar datasets only.");
        }

        return source;
    }

    // Looks up an already-committed derived slice matching the deterministic request parameters so repeat calls do zero redundant work.
    private async Task<EvidenceDatasetManifest?> FindExistingDerivedDatasetAsync(
        EvidenceDatasetManifest source,
        string derivedConfigHash,
        DateTimeOffset endBeforeUtc,
        CancellationToken cancellationToken)
    {
        var expectedCutoff = endBeforeUtc.ToString("O", CultureInfo.InvariantCulture);
        var candidates = await catalog.FindDatasetsAsync(
            new EvidenceDatasetQuery(source.Kind, source.DataFeed),
            cancellationToken);
        foreach (var candidate in candidates)
        {
            if (candidate.CollectionJobId.Equals(source.CollectionJobId, StringComparison.Ordinal) &&
                candidate.CollectionPlanHash.Equals(source.CollectionPlanHash, StringComparison.Ordinal) &&
                candidate.ConfigHash.Equals(derivedConfigHash, StringComparison.Ordinal) &&
                candidate.CodeVersion.Equals(SliceCodeVersion, StringComparison.Ordinal) &&
                candidate.NormalizerVersion.Equals(SliceNormalizerVersion, StringComparison.Ordinal) &&
                candidate.Attributes.GetValueOrDefault("derived_from_dataset_id") == source.DatasetId &&
                candidate.Attributes.GetValueOrDefault("development_end_before_utc") == expectedCutoff &&
                candidate.Attributes.GetValueOrDefault("derivation_kind") == "offline_development_slice")
            {
                return candidate;
            }
        }

        return null;
    }

    // Reads one source partition, drops bars starting at/after or ending after endBeforeUtc, narrows provenance, and publishes a new Parquet partition.
    private static async Task<EvidenceDatasetPartitionManifest?> SlicePartitionAsync(
        EvidenceDatasetManifest source,
        EvidenceDatasetPartitionManifest sourcePartition,
        DateTimeOffset endBeforeUtc,
        string partitionPrefix,
        string derivedConfigHash,
        ParquetEvidencePartitionDataReader reader,
        EvidenceParquetPartitionPublisher publisher,
        CancellationToken cancellationToken)
    {
        if (sourcePartition.MinimumSourceTimestampUtc >= endBeforeUtc ||
            sourcePartition.Provenance.RequestedStartUtc >= endBeforeUtc)
        {
            return null;
        }

        var singlePartitionView = new EvidenceDatasetManifest(
            source.Kind,
            source.SchemaVersion,
            source.CreatedAtUtc,
            source.CollectionJobId,
            source.CollectionPlanHash,
            source.ConfigHash,
            source.CodeVersion,
            source.NormalizerVersion,
            source.DataFeed,
            [sourcePartition],
            source.Quality,
            source.Attributes);

        var rows = await reader.ReadMarketBarsAsync(singlePartitionView, cancellationToken);
        var retained = new List<MarketBarEvidenceRow>(rows.Count);
        foreach (var row in rows)
        {
            // Require both bar start and bar completion (half-open BarEndUtc <= endBeforeUtc) plus provider source timestamp
            // strictly before the exclusive cutoff so no bar straddling the boundary can leak post-cutoff trades.
            if (row.BarStartUtc < endBeforeUtc &&
                row.BarEndUtc <= endBeforeUtc &&
                row.SourceTimestampUtc < endBeforeUtc)
            {
                retained.Add(ReStampRow(row, derivedConfigHash));
            }
        }

        if (retained.Count == 0)
        {
            return null;
        }

        var partitionRunId = sourcePartition.Dimensions.GetValueOrDefault("run_id") ?? retained[0].RunId;
        var narrowedProvenance = NarrowProvenance(sourcePartition.Provenance, retained, endBeforeUtc);
        var partitionRequest = new EvidenceParquetPartitionRequest(
            PartitionId: $"{partitionPrefix}-{sourcePartition.PartitionId}",
            DatasetKind: source.Kind,
            SchemaVersion: source.SchemaVersion,
            Provenance: narrowedProvenance,
            SourceObservations: sourcePartition.SourceObservations,
            RunId: partitionRunId,
            ConfigHash: derivedConfigHash,
            NormalizerVersion: SliceNormalizerVersion,
            CodeVersion: SliceCodeVersion,
            Quality: sourcePartition.Quality,
            ObjectNamespace: sourcePartition.Artifact.ObjectNamespace,
            QuarantineLedger: null,
            Dimensions: FilterCustomDimensions(sourcePartition.Dimensions));

        return await publisher.PublishMarketBarsAsTradedAsync(partitionRequest, retained, cancellationToken);
    }

    // Builds the operator summary strictly from the authoritative committed dataset manifest.
    private static DevelopmentDatasetSliceResult BuildResultFromCommitted(
        EvidenceDatasetManifest source,
        EvidenceDatasetManifest committed,
        bool alreadyExisted,
        DateTimeOffset endBeforeUtc) =>
        new(
            source.DatasetId,
            committed.DatasetId,
            alreadyExisted,
            endBeforeUtc,
            source.Partitions.Count,
            committed.Partitions.Count,
            source.Partitions.Count - committed.Partitions.Count,
            committed.Partitions.Sum(partition => partition.RowCount),
            committed.Partitions.Min(partition => partition.MinimumSourceTimestampUtc),
            committed.Partitions.Max(partition => partition.MaximumSourceTimestampUtc));

    // Re-stamps only derived config/code metadata on a retained bar while preserving original RunId, market fields, and receipt lineage.
    private static MarketBarEvidenceRow ReStampRow(
        MarketBarEvidenceRow row,
        string derivedConfigHash) =>
        new(
            row.SchemaVersion,
            row.RunId,
            derivedConfigHash,
            SliceCodeVersion,
            row.DataFeed,
            row.SecurityId,
            row.Symbol,
            row.BarStartUtc,
            row.BarEndUtc,
            row.Timeframe,
            row.OpenPriceUnits,
            row.HighPriceUnits,
            row.LowPriceUnits,
            row.ClosePriceUnits,
            row.VwapPriceUnits,
            row.Volume,
            row.TradeCount,
            row.Adjustment,
            row.Currency,
            row.ProviderTimestampUtc,
            row.ReceivedAtUtc,
            row.Sources);

    // Bounds RequestedEndUtc and symbol/security/issuer sets strictly to the retained pre-cutoff rows.
    private static EvidencePartitionProvenance NarrowProvenance(
        EvidencePartitionProvenance source,
        IReadOnlyList<MarketBarEvidenceRow> retained,
        DateTimeOffset endBeforeUtc)
    {
        var narrowedEnd = source.RequestedEndUtc < endBeforeUtc ? source.RequestedEndUtc : endBeforeUtc;
        var symbols = retained.Select(row => row.Symbol).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        var securityIds = retained.Select(row => row.SecurityId).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        // Drop unmapped issuer IDs whenever post-cutoff securities were excluded so dropped issuers never leak into provenance.
        var issuerIds = securityIds.Length == source.SecurityIds.Count ? source.IssuerIds : Array.Empty<string>();
        return new EvidencePartitionProvenance(
            source.Provider,
            source.Endpoint,
            source.DataFeed,
            source.Adjustment,
            source.Currency,
            source.AsOfDate,
            securityIds,
            issuerIds,
            symbols,
            source.Timeframe,
            source.RequestedStartUtc,
            narrowedEnd);
    }

    // Removes publisher-managed provenance dimension keys so PublishAsync can attach the derived partition's values cleanly.
    private static IReadOnlyDictionary<string, string>? FilterCustomDimensions(IReadOnlyDictionary<string, string> dimensions)
    {
        var custom = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in dimensions)
        {
            if (pair.Key is "run_id" or "config_hash" or "code_version" or "normalizer_version" or "data_feed")
                continue;
            custom[pair.Key] = pair.Value;
        }

        return custom.Count == 0 ? null : custom;
    }

    // Computes a deterministic SHA-256 config hash so identical slice requests converge to the same LogicalDatasetKey.
    private static string ComputeDerivedConfigHash(string sourceDatasetId, DateTimeOffset endBeforeUtc, string partitionPrefix) =>
        EvidenceCanonicalJson.ComputeSha256(new
        {
            SourceDatasetId = sourceDatasetId,
            EndBeforeUtc = endBeforeUtc,
            PartitionPrefix = partitionPrefix,
            SliceCodeVersion,
            SliceNormalizerVersion
        });

    // Records explicit derivation metadata alongside any non-conflicting source dataset attributes.
    private static IReadOnlyDictionary<string, string> BuildDerivedAttributes(
        EvidenceDatasetManifest source,
        DateTimeOffset endBeforeUtc)
    {
        var attributes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in source.Attributes)
        {
            attributes[pair.Key] = pair.Value;
        }

        attributes["derived_from_dataset_id"] = source.DatasetId;
        attributes["development_end_before_utc"] = endBeforeUtc.ToString("O", CultureInfo.InvariantCulture);
        attributes["derivation_kind"] = "offline_development_slice";
        return attributes;
    }
}
