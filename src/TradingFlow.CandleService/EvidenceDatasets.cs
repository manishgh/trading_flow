using TradingFlow.Data.Evidence;
using TradingFlow.Data.Evidence.Parquet;
using TradingFlow.Domain.Research;

namespace TradingFlow.CandleService;

/// <summary>Finds the files of TradingFlow's stored research datasets. The research catalogue is opened for reading only.</summary>
public class EvidenceDatasets(CandleServiceSettings settings)
{
    /// <summary>One file of a dataset, as its unchangeable list describes it.</summary>
    public sealed record DatasetFile(string Path, string Sha256, DateTimeOffset FirstUtc, DateTimeOffset LastUtc, DateTimeOffset ReceivedUntilUtc);

    /// <summary>Lists a dataset's files with the period each one covers.</summary>
    public virtual async Task<IReadOnlyList<DatasetFile>> ListFilesAsync(string datasetId, CancellationToken cancellationToken)
    {
        var (store, manifest) = await OpenAsync(datasetId, cancellationToken);
        return manifest.Partitions.Select(partition => new DatasetFile(
            store.GetContentPath(partition.Artifact), partition.Artifact.Content.Sha256, partition.MinimumSourceTimestampUtc,
            partition.MaximumSourceTimestampUtc, partition.SourceObservations.Max(received => received.ReceivedAtUtc))).ToArray();
    }

    /// <summary>Reads the stored exchange calendar.</summary>
    public async Task<ExchangeDays> ReadCalendarAsync(CancellationToken cancellationToken)
    {
        var (store, manifest) = await OpenAsync(settings.CalendarDataset, cancellationToken);
        var days = await new ParquetEvidencePartitionDataReader(new EvidenceParquetCodec(), store).ReadExchangeSessionsAsync(manifest, cancellationToken);
        return new(days.ToDictionary(day => day.TradeDate, day => day.RegularCloseUtc));
    }

    // Opens the catalogue and one dataset's list.
    private async Task<(FileSystemImmutableArtifactStore Store, EvidenceDatasetManifest Manifest)> OpenAsync(string datasetId, CancellationToken cancellationToken)
    {
        var store = new FileSystemImmutableArtifactStore(new(Path.Combine(settings.EvidenceRoot, "objects")));
        var catalogue = new SqliteEvidenceCatalog(new(Path.Combine(settings.EvidenceRoot, "catalog.db"), EvidenceCatalogOpenMode.ReadOnly), store);
        return (store, await catalogue.GetDatasetAsync(datasetId, cancellationToken)
            ?? throw new InvalidDataException($"The research dataset {datasetId[..10]} does not exist."));
    }
}
