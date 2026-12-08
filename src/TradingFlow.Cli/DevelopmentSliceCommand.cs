using System.Globalization;
using System.Text.Json;
using TradingFlow.Data.Evidence;
using TradingFlow.Domain.Research;

namespace TradingFlow.Cli;

/// <summary>
/// Thin CLI adapter for <see cref="DevelopmentMarketBarsDatasetSlicer"/> deriving an immutable development-only
/// <c>MarketBarsAsTraded</c> dataset offline from an existing catalog dataset strictly before a UTC boundary.
/// </summary>
public static class DevelopmentSliceCommand
{
    public const string Name = "evidence-slice-development";

    private static readonly JsonSerializerOptions OutputJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    /// <summary>Parses CLI arguments, verifies existing catalog/store paths before opening them, executes the slice, and writes a JSON summary.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, CancellationToken cancellationToken)
    {
        var options = Parse(args);
        var catalogPath = Path.GetFullPath(Require(options, "--catalog"));
        var artifactRoot = Path.GetFullPath(Require(options, "--artifact-root"));
        var sourceDatasetId = ResearchStartIdentity.RequireSha256(Require(options, "--source-dataset"));
        var endBeforeUtc = ParseUtcTimestamp(Require(options, "--end-before-utc"));
        var partitionPrefix = options.GetValueOrDefault("--partition-prefix");

        // Validate existing paths before constructing FileSystemImmutableArtifactStore so typos never create empty directories.
        if (!File.Exists(catalogPath))
        {
            throw new FileNotFoundException($"Evidence catalog database was not found at '{catalogPath}'.", catalogPath);
        }

        if (!Directory.Exists(artifactRoot))
        {
            throw new DirectoryNotFoundException($"Immutable artifact store root directory was not found at '{artifactRoot}'.");
        }

        var store = new FileSystemImmutableArtifactStore(new ImmutableArtifactStoreOptions(artifactRoot));
        var catalog = new SqliteEvidenceCatalog(
            new EvidenceCatalogOptions(catalogPath, EvidenceCatalogOpenMode.OpenExisting),
            store);
        var slicer = new DevelopmentMarketBarsDatasetSlicer(catalog, store);
        var result = await slicer.SliceAsync(
            new DevelopmentDatasetSliceRequest(sourceDatasetId, endBeforeUtc, partitionPrefix),
            cancellationToken);

        await output.WriteLineAsync(JsonSerializer.Serialize(result, OutputJsonOptions));
        return 0;
    }

    // Parses strictly paired --option value CLI arguments and rejects unknown, duplicate, or empty flags.
    private static Dictionary<string, string> Parse(string[] args)
    {
        if (args.Length == 0 || args.Length % 2 != 0)
        {
            throw new ArgumentException(
                $"Usage: TradingFlow.Cli {Name} --catalog <catalog.db> --artifact-root <objects-dir> --source-dataset <sha256> --end-before-utc <utc-iso8601> [--partition-prefix <prefix>].");
        }

        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "--catalog",
            "--artifact-root",
            "--source-dataset",
            "--end-before-utc",
            "--partition-prefix"
        };
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i += 2)
        {
            var key = args[i];
            var value = args[i + 1];
            if (!allowed.Contains(key))
            {
                throw new ArgumentException($"Unrecognized option '{key}' for '{Name}'.");
            }

            if (String.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Option '{key}' requires a non-empty value.");
            }

            if (!options.TryAdd(key, value))
            {
                throw new ArgumentException($"Option '{key}' was specified more than once.");
            }
        }

        return options;
    }

    // Requires a non-empty value for one mandatory CLI option.
    private static string Require(IReadOnlyDictionary<string, string> options, string name) =>
        options.TryGetValue(name, out var value) && !String.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException($"{name} is required.");

    // Parses an explicit UTC ISO-8601 timestamp, refusing ambiguous local or non-zero-offset inputs.
    private static DateTimeOffset ParseUtcTimestamp(string value)
    {
        if (!DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed) ||
            parsed.Offset != TimeSpan.Zero ||
            (!value.EndsWith("Z", StringComparison.OrdinalIgnoreCase) &&
             !value.EndsWith("+00:00", StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                $"--end-before-utc must be an explicit UTC ISO-8601 timestamp (e.g. '2023-01-01T05:00:00Z'); got '{value}'.");
        }

        return parsed;
    }
}
