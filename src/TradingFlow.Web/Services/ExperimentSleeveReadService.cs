using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TradingFlow.Engine.Configuration;

namespace TradingFlow.Web.Services;

/// <summary>Summary of one CLI <c>TradingFlow.PaperExperiment</c> sleeve discovered from read-only state files on disk.</summary>
public sealed record ExternalExperimentSleeve(
    string SleeveName,
    string StateDirectory,
    string StatusText,
    bool IsCompleted,
    bool HasError,
    DateTimeOffset? LastUpdatedUtc,
    IReadOnlyList<string> TrackedSymbols,
    int OrderCount);

/// <summary>Read-only summary of external <c>TradingFlow.PaperExperiment</c> sleeves and symbol attribution.</summary>
public sealed record ExperimentSleeveOverview(
    IReadOnlyList<ExternalExperimentSleeve> Sleeves,
    IReadOnlyDictionary<string, string> SymbolToSleeve)
{
    /// <summary>Returns the attributed external sleeve name for <paramref name="symbol"/>, or null when unattributed.</summary>
    public string? FindSleeveForSymbol(string symbol) =>
        !String.IsNullOrWhiteSpace(symbol) && SymbolToSleeve.TryGetValue(symbol.Trim(), out var sleeve)
            ? sleeve
            : null;
}

/// <summary>
/// Read-only projection inspecting <c>TradingFlow.PaperExperiment</c> state files (<c>state-*.json</c>,
/// <c>worker-status.json</c>) without locking or mutating them, so <c>/Orders</c> and <c>/Paper</c> can clearly
/// attribute active CLI experiment holdings separately from manual account positions.
/// </summary>
public sealed class ExperimentSleeveReadService(
    ProjectPaths paths,
    IConfiguration configuration,
    ILogger<ExperimentSleeveReadService>? logger = null)
{
    private const int MaxStateFileBytes = 256 * 1024;
    private readonly ILogger<ExperimentSleeveReadService> log = logger ?? NullLogger<ExperimentSleeveReadService>.Instance;

    /// <summary>Discovers active or recent external paper-experiment sleeves and maps their open symbols newest-first.</summary>
    public ExperimentSleeveOverview ReadOverview()
    {
        var sleeves = new List<ExternalExperimentSleeve>();

        foreach (var candidateRoot in ResolveCandidateRoots())
        {
            if (!Directory.Exists(candidateRoot))
            {
                continue;
            }

            foreach (var directory in EnumerateExperimentDirectories(candidateRoot))
            {
                if (TryReadSleeve(directory) is { } sleeve)
                {
                    sleeves.Add(sleeve);
                }
            }
        }

        // Order active sleeves newest-first before attributing symbols so the newest active sleeve always wins deterministically.
        var ordered = sleeves
            .OrderBy(sleeve => sleeve.IsCompleted ? 1 : 0)
            .ThenByDescending(sleeve => sleeve.LastUpdatedUtc ?? DateTimeOffset.MinValue)
            .ThenBy(sleeve => sleeve.SleeveName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var symbolMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sleeve in ordered.Where(item => !item.IsCompleted))
        {
            foreach (var symbol in sleeve.TrackedSymbols)
            {
                symbolMap.TryAdd(symbol, sleeve.SleeveName);
            }
        }

        return new ExperimentSleeveOverview(ordered, symbolMap);
    }

    // Resolves configured and conventional read-only state roots relative to RepositoryRoot without scanning broad archives.
    private IEnumerable<string> ResolveCandidateRoots()
    {
        var configured = configuration.GetSection("PaperExperiment:StateDirectories").Get<string[]>() ?? [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in configured)
        {
            if (TryResolveFullPath(raw, paths.RepositoryRoot) is { } full && seen.Add(full))
            {
                yield return full;
            }
        }

        var defaultRoots = new[]
        {
            Path.Combine(paths.DataRoot, "paper-experiments"),
            Path.Combine(paths.DataRoot, "paper", "experiments"),
            Path.Combine(paths.RepositoryRoot, "outputs", "paper-experiments")
        };

        foreach (var root in defaultRoots)
        {
            if (TryResolveFullPath(root, paths.RepositoryRoot) is { } full && seen.Add(full))
            {
                yield return full;
            }
        }
    }

    // Normalizes an absolute or repo-relative path safely, returning null when the configured string is invalid.
    private static string? TryResolveFullPath(string? raw, string baseRoot)
    {
        if (String.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            var trimmed = raw.Trim();
            return Path.IsPathFullyQualified(trimmed)
                ? Path.GetFullPath(trimmed)
                : Path.GetFullPath(Path.Combine(baseRoot, trimmed));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    // Yields directories directly under a root (depth <= 1) that contain a PaperExperiment state or worker-status file.
    private static IEnumerable<string> EnumerateExperimentDirectories(string root)
    {
        if (HasStateFile(root))
        {
            yield return root;
        }

        IEnumerable<string> children;
        try
        {
            children = Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly);
        }
        catch (IOException)
        {
            yield break;
        }
        catch (UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var child in children)
        {
            if (HasStateFile(child))
            {
                yield return child;
            }
        }
    }

    // Checks whether a directory holds TradingFlow.PaperExperiment state or worker status artifacts.
    private static bool HasStateFile(string directory)
    {
        try
        {
            return File.Exists(Path.Combine(directory, "worker-status.json")) ||
                Directory.EnumerateFiles(directory, "state-*.json", SearchOption.TopDirectoryOnly).Any();
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Reads one sleeve's latest state-*.json and worker-status.json with FileShare.ReadWrite so live workers are never blocked.
    private ExternalExperimentSleeve? TryReadSleeve(string directory)
    {
        try
        {
            var stateFiles = Directory.EnumerateFiles(directory, "state-*.json", SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .ToArray();
            var statusFile = Path.Combine(directory, "worker-status.json");
            if (stateFiles.Length == 0 && !File.Exists(statusFile))
            {
                return null;
            }

            var sleeveName = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var orderCount = 0;
            var completed = false;
            var hasError = false;
            DateTimeOffset? lastUpdated = null;

            if (stateFiles.Length > 0)
            {
                var latest = stateFiles[0];
                lastUpdated = new DateTimeOffset(latest.LastWriteTimeUtc, TimeSpan.Zero);
                var json = ReadBoundedTextShared(latest.FullName);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("Completed", out var completedProp) && completedProp.ValueKind == JsonValueKind.True)
                {
                    completed = true;
                }

                if (root.TryGetProperty("Orders", out var ordersProp) && ordersProp.ValueKind == JsonValueKind.Array)
                {
                    orderCount = ordersProp.GetArrayLength();
                    foreach (var order in ordersProp.EnumerateArray())
                    {
                        if (order.TryGetProperty("Intent", out var intent) &&
                            intent.TryGetProperty("Symbol", out var symbolProp) &&
                            symbolProp.GetString() is { Length: > 0 } sym)
                        {
                            symbols.Add(sym.Trim().ToUpperInvariant());
                        }
                    }
                }
            }

            var statusText = completed ? "Completed" : "Active worker";
            if (File.Exists(statusFile))
            {
                var statusInfo = new FileInfo(statusFile);
                var statusWriteUtc = new DateTimeOffset(statusInfo.LastWriteTimeUtc, TimeSpan.Zero);
                if (lastUpdated is null || statusWriteUtc > lastUpdated)
                {
                    lastUpdated = statusWriteUtc;
                }

                var (parsedText, parsedError) = ParseWorkerStatus(ReadBoundedTextShared(statusFile), statusText);
                statusText = parsedText;
                hasError = parsedError;
            }

            return new ExternalExperimentSleeve(
                sleeveName,
                directory,
                statusText,
                completed,
                hasError,
                lastUpdated,
                symbols.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray(),
                orderCount);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            log.LogDebug(ex, "Skipping unreadable PaperExperiment state directory {Directory}.", directory);
            return null;
        }
    }

    // Parses TradingFlow.PaperExperiment worker-status.json ({ Mode, Cycle: { Status } } or { Status: "error", Error, Detail }).
    private static (string StatusText, bool HasError) ParseWorkerStatus(string rawJson, string fallback)
    {
        if (String.IsNullOrWhiteSpace(rawJson))
        {
            return (fallback, false);
        }

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.String)
        {
            var text = root.GetString()?.Trim();
            return (String.IsNullOrWhiteSpace(text) ? fallback : Truncate(text, 120), false);
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return (fallback, false);
        }

        var topStatus = TryGetStringProperty(root, "Status");
        var error = TryGetStringProperty(root, "Error");
        var detail = TryGetStringProperty(root, "Detail");
        if (String.Equals(topStatus, "error", StringComparison.OrdinalIgnoreCase) || !String.IsNullOrWhiteSpace(error))
        {
            var summary = !String.IsNullOrWhiteSpace(error) && !String.IsNullOrWhiteSpace(detail)
                ? $"Error ({error}): {detail}"
                : !String.IsNullOrWhiteSpace(detail)
                    ? $"Error: {detail}"
                    : !String.IsNullOrWhiteSpace(error)
                        ? $"Error: {error}"
                        : "Worker error";
            return (Truncate(summary, 120), true);
        }

        if (root.TryGetProperty("Cycle", out var cycle) &&
            cycle.ValueKind == JsonValueKind.Object &&
            TryGetStringProperty(cycle, "Status") is { Length: > 0 } cycleStatus)
        {
            return (Truncate(cycleStatus, 120), false);
        }

        if (!String.IsNullOrWhiteSpace(topStatus))
        {
            return (Truncate(topStatus, 120), false);
        }

        return (fallback, false);
    }

    // Reads a string property case-insensitively from a JSON object without throwing on non-string values.
    private static string? TryGetStringProperty(JsonElement obj, string name)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString()?.Trim();
            }
        }

        return null;
    }

    // Trims long worker status details so table badges remain compact and readable.
    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..(maxLength - 1)] + "…";

    // Opens a state file with ReadWrite/Delete sharing and enforces a 256 KB upper bound so corrupt files cannot exhaust RAM.
    private static string ReadBoundedTextShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > MaxStateFileBytes)
        {
            throw new InvalidDataException($"PaperExperiment state file exceeds {MaxStateFileBytes} bytes.");
        }

        var buffer = new byte[(int)stream.Length];
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read == 0)
            {
                break;
            }

            offset += read;
        }

        return Encoding.UTF8.GetString(buffer, 0, offset);
    }
}
