using System.Globalization;
using System.Text.Json;
using TradingFlow.Data.Evidence;
using TradingFlow.Data.Evidence.Collection;
using TradingFlow.Data.Evidence.Labeling;
using TradingFlow.Data.Evidence.Normalization;
using TradingFlow.Data.Evidence.Parquet;
using TradingFlow.Domain.Research;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Research;
using TradingFlow.Engine.Storage;
using TradingFlow.Research.Orchestration;
using TradingFlow.Research.Workflows;

namespace TradingFlow.Cli;

/// <summary>
/// Handles evidence-catalog inspection, collection, recovery, and catalyst ground-truth labeling CLI commands
/// extracted from <c>Program.cs</c>.
/// </summary>
internal static class EvidenceCatalogCommands
{
    /// <summary>Dispatches an evidence-catalog CLI subcommand when recognized, returning true if handled.</summary>
    public static async Task<bool> TryExecuteAsync(string[] args, JsonSerializerOptions serializerOptions)
    {
        if (args.Length == 0)
        {
            return false;
        }

        if (args[0].Equals("evidence-inventory", StringComparison.OrdinalIgnoreCase))
        {
            await RunInventoryAsync(args, serializerOptions);
            return true;
        }

        if (args[0].Equals("evidence-collection-status", StringComparison.OrdinalIgnoreCase))
        {
            await RunCollectionStatusAsync(args, serializerOptions);
            return true;
        }

        if (args[0].Equals("evidence-recover-normalization", StringComparison.OrdinalIgnoreCase))
        {
            await RunRecoverNormalizationAsync(args, serializerOptions);
            return true;
        }

        if (args[0].Equals("evidence-collect-normalize", StringComparison.OrdinalIgnoreCase))
        {
            await RunCollectAndNormalizeAsync(args, serializerOptions);
            return true;
        }

        if (args[0].Equals("evidence-export-catalyst-label-sample", StringComparison.OrdinalIgnoreCase))
        {
            await RunExportCatalystLabelSampleAsync(args, serializerOptions);
            return true;
        }

        if (args[0].Equals("evidence-import-catalyst-ground-truth", StringComparison.OrdinalIgnoreCase))
        {
            await RunImportCatalystGroundTruthAsync(args, serializerOptions);
            return true;
        }

        return false;
    }

    // Lists all committed datasets in the SQLite evidence catalog with row counts and UTC time spans.
    private static async Task RunInventoryAsync(string[] args, JsonSerializerOptions serializerOptions)
    {
        var catalogPath = Path.GetFullPath(RequireStringOption(args, "--catalog"));
        var artifactRoot = Path.GetFullPath(RequireStringOption(args, "--artifact-root"));
        var artifactStore = new FileSystemImmutableArtifactStore(
            new ImmutableArtifactStoreOptions(artifactRoot));
        var catalog = new SqliteEvidenceCatalog(
            new EvidenceCatalogOptions(catalogPath, EvidenceCatalogOpenMode.OpenExisting),
            artifactStore);
        var datasets = await catalog.FindDatasetsAsync(new EvidenceDatasetQuery());
        Console.WriteLine(JsonSerializer.Serialize(
            datasets
                .OrderBy(dataset => dataset.Kind)
                .ThenBy(dataset => dataset.CreatedAtUtc)
                .Select(dataset => new
                {
                    dataset.DatasetId,
                    dataset.Kind,
                    dataset.CreatedAtUtc,
                    dataset.DataFeed,
                    PartitionCount = dataset.Partitions.Count,
                    RowCount = dataset.Partitions.Sum(partition => partition.RowCount),
                    MinimumSourceTimestampUtc = dataset.Partitions.Min(
                        partition => partition.MinimumSourceTimestampUtc),
                    MaximumSourceTimestampUtc = dataset.Partitions.Max(
                        partition => partition.MaximumSourceTimestampUtc),
                    dataset.Attributes
                })
                .ToArray(),
            serializerOptions));
    }

    // Reports checkpoint and per-request cursor progress for a frozen evidence collection request.
    private static async Task RunCollectionStatusAsync(string[] args, JsonSerializerOptions serializerOptions)
    {
        var requestPath = Path.GetFullPath(RequireStringOption(args, "--request"));
        var catalogPath = Path.GetFullPath(RequireStringOption(args, "--catalog"));
        var artifactRoot = Path.GetFullPath(RequireStringOption(args, "--artifact-root"));
        var request = JsonSerializer.Deserialize<EvidenceDatasetCollectionRequest>(
                          await File.ReadAllTextAsync(requestPath),
                          serializerOptions)
                      ?? throw new InvalidDataException(
                          "The frozen evidence collection request is empty.");
        var artifactStore = new FileSystemImmutableArtifactStore(
            new ImmutableArtifactStoreOptions(artifactRoot));
        var catalog = new SqliteEvidenceCatalog(
            new EvidenceCatalogOptions(catalogPath, EvidenceCatalogOpenMode.OpenExisting),
            artifactStore);
        var plan = request.CreatePlan();
        var checkpoint = await catalog.GetCollectionCheckpointAsync(plan.JobId);
        var cursors = new List<EvidenceRequestCursorCheckpoint?>();
        foreach (var collectionRequest in plan.Requests)
        {
            cursors.Add(await catalog.GetRequestCursorCheckpointAsync(
                plan.JobId,
                collectionRequest.RequestId));
        }

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            plan.JobId,
            checkpoint,
            Requests = plan.Requests.Select((collectionRequest, index) => new
            {
                collectionRequest.RequestId,
                PageOrdinal = cursors[index]?.PageOrdinal,
                AttemptCount = cursors[index]?.AttemptCount,
                Exhausted = cursors[index]?.Exhausted,
                UpdatedAtUtc = cursors[index]?.UpdatedAtUtc
            })
        }, serializerOptions));
    }

    // Moves a quarantined normalization job back to Normalizing with explicit operator actor and reason audit fields.
    private static async Task RunRecoverNormalizationAsync(string[] args, JsonSerializerOptions serializerOptions)
    {
        var requestPath = Path.GetFullPath(RequireStringOption(args, "--request"));
        var catalogPath = Path.GetFullPath(RequireStringOption(args, "--catalog"));
        var artifactRoot = Path.GetFullPath(RequireStringOption(args, "--artifact-root"));
        var actor = RequireStringOption(args, "--actor");
        var reason = RequireStringOption(args, "--reason");
        var request = JsonSerializer.Deserialize<EvidenceDatasetCollectionRequest>(
                          await File.ReadAllTextAsync(requestPath),
                          serializerOptions)
                      ?? throw new InvalidDataException(
                          "The frozen evidence collection request is empty.");
        var artifactStore = new FileSystemImmutableArtifactStore(
            new ImmutableArtifactStoreOptions(artifactRoot));
        var catalog = new SqliteEvidenceCatalog(
            new EvidenceCatalogOptions(catalogPath, EvidenceCatalogOpenMode.OpenExisting),
            artifactStore);
        var plan = request.CreatePlan();
        await catalog.RecoverQuarantinedNormalizationAsync(
            plan.JobId,
            actor,
            reason,
            DateTimeOffset.UtcNow);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            plan.JobId,
            State = EvidenceCollectionState.Normalizing,
            actor,
            reason
        }, serializerOptions));
    }

    // Collects raw Alpaca provider pages and publishes immutable normalized Parquet partitions for a frozen request.
    private static async Task RunCollectAndNormalizeAsync(string[] args, JsonSerializerOptions serializerOptions)
    {
        var requestPath = Path.GetFullPath(RequireStringOption(args, "--request"));
        var catalogPath = Path.GetFullPath(RequireStringOption(args, "--catalog"));
        var artifactRoot = Path.GetFullPath(RequireStringOption(args, "--artifact-root"));
        if (!File.Exists(requestPath))
        {
            throw new FileNotFoundException(
                "The frozen evidence collection request was not found.",
                requestPath);
        }

        var request = JsonSerializer.Deserialize<EvidenceDatasetCollectionRequest>(
                          await File.ReadAllTextAsync(requestPath),
                          serializerOptions)
                      ?? throw new InvalidDataException(
                          "The frozen evidence collection request is empty.");
        var keyId = Environment.GetEnvironmentVariable("ALPACA_KEY_ID") ?? String.Empty;
        var secretKey = Environment.GetEnvironmentVariable("ALPACA_SECRET_KEY") ?? String.Empty;
        if (String.IsNullOrWhiteSpace(keyId) || String.IsNullOrWhiteSpace(secretKey))
        {
            throw new InvalidOperationException(
                "Alpaca credentials are not configured. Use ALPACA_KEY_ID and ALPACA_SECRET_KEY or the ignored local development secret store.");
        }

        var artifactStore = new FileSystemImmutableArtifactStore(
            new ImmutableArtifactStoreOptions(artifactRoot));
        var catalogMode = File.Exists(catalogPath)
            ? EvidenceCatalogOpenMode.OpenExisting
            : EvidenceCatalogOpenMode.BootstrapNew;
        var catalog = new SqliteEvidenceCatalog(
            new EvidenceCatalogOptions(catalogPath, catalogMode),
            artifactStore);
        var publicationCoordinator = new EvidencePublicationCoordinator(
            catalog,
            artifactStore);
        var endpoints = TradingFlow.Alpaca.AlpacaEndpointResolver.Resolve(
            ProductionProfile.Paper);
        using var httpClient = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        httpClient.DefaultRequestHeaders.Add("APCA-API-KEY-ID", keyId);
        httpClient.DefaultRequestHeaders.Add("APCA-API-SECRET-KEY", secretKey);
        var collector = new EvidenceHttpCollector(
            httpClient,
            catalog,
            publicationCoordinator,
            [
                new AlpacaBarsEvidenceRequestAdapter(endpoints.MarketDataRest),
                new AlpacaQuotesEvidenceRequestAdapter(endpoints.MarketDataRest),
                new AlpacaNewsEvidenceRequestAdapter(endpoints.MarketDataRest),
                new AlpacaExchangeCalendarEvidenceRequestAdapter(endpoints.TradingRest)
            ],
            new EvidenceHttpCollectionOptions(
                workerCount: ParseIntOption(args, "--workers") ?? 4,
                boundedCapacity: ParseIntOption(args, "--capacity") ?? 16,
                maximumAttempts: ParseIntOption(args, "--maximum-attempts") ?? 4,
                requestTimeout: TimeSpan.FromSeconds(
                    ParseIntOption(args, "--request-timeout-seconds") ?? 30)));
        var normalizer = new EvidenceNormalizationOrchestrator(
            catalog,
            artifactStore,
            new EvidenceParquetPartitionPublisher(
                new EvidenceParquetCodec(),
                artifactStore));
        var workflow = new EvidenceDatasetCollectionWorkflow(collector, normalizer);
        var plan = request.CreatePlan();
        using var commandCancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancellationHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            commandCancellation.Cancel();
        };
        Console.CancelKeyPress += cancellationHandler;
        try
        {
            var recovery = await publicationCoordinator.RecoverPendingPublicationsAsync(
                maximumPublications: 10_000,
                commandCancellation.Token);
            if (recovery.Quarantined > 0 || recovery.Failed > 0)
            {
                throw new InvalidDataException(
                    "Evidence publication recovery found quarantined or failed entries. " +
                    "Inspect the catalog before starting another collection.");
            }

            var result = await workflow.RunAsync(
                plan,
                request.CreateNormalizationJob(plan),
                commandCancellation.Token);

            Console.WriteLine(JsonSerializer.Serialize(new
            {
                result.JobId,
                result.DatasetId,
                result.AlreadyCommitted,
                result.PartitionCount,
                result.RowCount,
                PublicationRecovery = recovery,
                Catalog = catalogPath,
                ArtifactRoot = artifactRoot
            }, serializerOptions));
        }
        catch (OperationCanceledException) when (commandCancellation.IsCancellationRequested)
        {
            Environment.ExitCode = 130;
            Console.Error.WriteLine(
                $"Evidence collection '{plan.JobId}' was interrupted and checkpointed for resume.");
        }
        finally
        {
            Console.CancelKeyPress -= cancellationHandler;
        }
    }

    // Exports a stratified catalyst human-labeling package from a committed news dataset without overwriting differing files.
    private static async Task RunExportCatalystLabelSampleAsync(string[] args, JsonSerializerOptions serializerOptions)
    {
        var sourceDatasetId = RequireStringOption(args, "--dataset-id");
        var sampleSize = ParseIntOption(args, "--sample-size") ?? 500;
        var catalogPath = Path.GetFullPath(RequireStringOption(args, "--catalog"));
        var artifactRoot = Path.GetFullPath(RequireStringOption(args, "--artifact-root"));
        var outputDirectory = Path.GetFullPath(RequireStringOption(args, "--output-dir"));
        var artifactStore = new FileSystemImmutableArtifactStore(
            new ImmutableArtifactStoreOptions(artifactRoot));
        var catalog = new SqliteEvidenceCatalog(
            new EvidenceCatalogOptions(catalogPath, EvidenceCatalogOpenMode.OpenExisting),
            artifactStore);
        var source = await catalog.GetDatasetAsync(sourceDatasetId)
            ?? throw new InvalidOperationException(
                $"Committed news dataset '{sourceDatasetId}' was not found.");
        var partitionReader = new ParquetEvidencePartitionDataReader(
            new EvidenceParquetCodec(),
            artifactStore);
        var news = await partitionReader.ReadNewsRevisionsAsync(source);
        var sampling = CatalystLabelingSampleDefinition.Stratified(sampleSize);
        var workItems = CatalystLabelingWorkItemExporter.Export(source, news, sampling);
        var labelTemplate = CatalystHumanLabelTemplateExporter.Export(workItems);
        var packageId = $"{source.DatasetId[..12]}-{workItems.Sha256[..12]}";
        var packageDirectory = Path.Combine(outputDirectory, packageId);
        var workItemPath = Path.Combine(
            packageDirectory,
            $"catalyst-label-work-items.{workItems.Sha256}.ndjson");
        var labelPath = Path.Combine(
            packageDirectory,
            $"catalyst-human-labels.{workItems.Sha256}.json");
        var manifestPath = Path.Combine(packageDirectory, "labeling-package.json");
        var packageManifest = JsonSerializer.Serialize(new
        {
            FormatVersion = "tradingflow.catalyst-label-package.v1",
            PackageId = packageId,
            SourceNewsDatasetId = source.DatasetId,
            WorkItemFormatVersion = CatalystLabelingWorkItemExporter.FormatVersion,
            HumanLabelFormatVersion = CatalystHumanLabelImporter.FormatVersion,
            Sampling = workItems.Sampling,
            workItems.EligibleCandidateCount,
            SelectedWorkItemCount = workItems.WorkItems.Count,
            WorkItemExportSha256 = workItems.Sha256,
            HumanLabelTemplateSha256 = labelTemplate.Sha256,
            Files = new
            {
                WorkItems = Path.GetFileName(workItemPath),
                HumanLabels = Path.GetFileName(labelPath)
            },
            AllowedValues = new
            {
                Categories = Enum.GetNames<CatalystNewsCategory>(),
                Directions = Enum.GetNames<CatalystDirection>(),
                Materialities = Enum.GetNames<CatalystMateriality>()
            },
            RequiredHumanEvidence = new
            {
                MinimumValidLabels = 500,
                MinimumDoubleLabeledArticles = 100,
                EveryCategoryRequired = true,
                Instruction =
                    "Label exact exported revisions only. Do not infer labels automatically. " +
                    "Conflicting double labels require explicit adjudication."
            }
        }, serializerOptions);

        await WriteExactOrVerifyAsync(
            workItemPath,
            System.Text.Encoding.UTF8.GetString(workItems.Content.Span));
        await WriteExactOrVerifyAsync(
            labelPath,
            System.Text.Encoding.UTF8.GetString(labelTemplate.Content.Span));
        await WriteExactOrVerifyAsync(manifestPath, packageManifest);

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            PackageId = packageId,
            PackageDirectory = packageDirectory,
            WorkItems = workItemPath,
            HumanLabels = labelPath,
            Manifest = manifestPath,
            workItems.EligibleCandidateCount,
            SelectedWorkItemCount = workItems.WorkItems.Count,
            WorkItemExportSha256 = workItems.Sha256,
            HumanLabelTemplateSha256 = labelTemplate.Sha256
        }, serializerOptions));
    }

    // Imports and validates a completed human-labeled catalyst ground-truth dataset into the immutable evidence catalog.
    private static async Task RunImportCatalystGroundTruthAsync(string[] args, JsonSerializerOptions serializerOptions)
    {
        var sourceDatasetId = RequireStringOption(args, "--dataset-id");
        var sampleSize = ParseIntOption(args, "--sample-size") ?? 500;
        var labelDocumentPath = Path.GetFullPath(
            RequireStringOption(args, "--label-document"));
        var catalogPath = Path.GetFullPath(RequireStringOption(args, "--catalog"));
        var artifactRoot = Path.GetFullPath(RequireStringOption(args, "--artifact-root"));
        var runId = RequireStringOption(args, "--run-id");
        var configHash = RequireStringOption(args, "--config-hash");
        var codeVersion = RequireStringOption(args, "--code-version");
        var builderVersion = RequireStringOption(args, "--builder-version");
        var createdAtUtc = DateTimeOffset.Parse(
            RequireStringOption(args, "--created-at-utc"),
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);
        if (!File.Exists(labelDocumentPath))
        {
            throw new FileNotFoundException(
                "The completed human-label document was not found.",
                labelDocumentPath);
        }

        var artifactStore = new FileSystemImmutableArtifactStore(
            new ImmutableArtifactStoreOptions(artifactRoot));
        var catalog = new SqliteEvidenceCatalog(
            new EvidenceCatalogOptions(catalogPath, EvidenceCatalogOpenMode.OpenExisting),
            artifactStore);
        var codec = new EvidenceParquetCodec();
        var builder = new CatalystGroundTruthDatasetBuilder(
            catalog,
            new ParquetEvidencePartitionDataReader(codec, artifactStore),
            new EvidenceParquetPartitionPublisher(codec, artifactStore),
            artifactStore);
        var result = await builder.BuildAsync(new CatalystGroundTruthBuildRequest(
            sourceDatasetId,
            await File.ReadAllBytesAsync(labelDocumentPath),
            runId,
            configHash,
            codeVersion,
            builderVersion,
            createdAtUtc,
            new CatalystGroundTruthReadinessThresholds(),
            CatalystLabelingSampleDefinition.Stratified(sampleSize)));

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            result.DatasetId,
            result.AlreadyCommitted,
            result.RowCount,
            WorkItemExport = result.WorkItemExportArtifact,
            HumanLabelDocument = result.HumanLabelDocumentArtifact,
            result.Readiness.IsReady,
            result.Readiness.CatalystPromotionAllowed,
            result.Readiness.ValidLabelCount,
            result.Readiness.DoubleLabeledArticleCount,
            result.Readiness.AdjudicatedArticleCount,
            result.Readiness.UnresolvedConflictCount,
            result.Readiness.CategoryCounts,
            result.Readiness.Failures
        }, serializerOptions));
    }

    // Writes an immutable labeling artifact atomically, or verifies byte-for-byte identity when the destination exists.
    private static async Task WriteExactOrVerifyAsync(
        string path,
        string content,
        CancellationToken cancellationToken = default)
    {
        if (File.Exists(path))
        {
            var existing = await File.ReadAllTextAsync(path, cancellationToken);
            if (!existing.Equals(content, StringComparison.Ordinal))
            {
                throw new IOException(
                    $"Refusing to overwrite non-matching labeling artifact '{path}'.");
            }

            return;
        }

        await AtomicFileArtifactWriter.Instance.WriteTextExclusiveAsync(
            path,
            content,
            cancellationToken);
    }

    // Reads a named "--option value" or "--option=value" CLI argument, throwing when absent.
    private static string RequireStringOption(string[] args, string name) => CliArgumentParser.RequireString(args, name);

    // Parses an optional positive or signed integer CLI argument using invariant culture.
    private static int? ParseIntOption(string[] args, string name) => CliArgumentParser.ParseInt(args, name);
}
