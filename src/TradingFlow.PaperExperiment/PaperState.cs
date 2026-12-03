using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TradingFlow.PaperExperiment;

internal sealed class PaperState
{
    public required string SpecFingerprint { get; init; }
    public bool EntryClosed { get; set; }
    public bool Completed { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public List<OrderState> Orders { get; init; } = [];
}

internal sealed class OrderState
{
    public required OrderIntent Intent { get; init; }
    public OrderObservation? Observation { get; set; }
    public bool SubmissionAttempted { get; set; }
}

internal sealed class PaperStateStore
{
    private readonly string path;
    private string? lastSaved;
    internal static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    // Bind durable state to the complete run identity and use a single writer lock for each account/root.
    public PaperStateStore(RunSpec spec)
    {
        Directory.CreateDirectory(spec.StateDirectory);
        path = Path.Combine(spec.StateDirectory, $"state-{Digest(spec.DecisionHash)}.json");
    }

    // Hold this handle across reads, submissions and saves to fence overlapping Windows invocations.
    public static FileStream AcquireLock(RunSpec spec)
    {
        var lockDirectory = Path.Combine(Path.GetTempPath(), "TradingFlow.PaperExperiment");
        Directory.CreateDirectory(lockDirectory);
        return new FileStream(Path.Combine(lockDirectory, $"account-{Digest(spec.ExpectedAccountId.ToLowerInvariant())}.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    // A changed receipt, budget, schedule, symbol order or bound account may never reuse existing state.
    public PaperState Load(RunSpec spec)
    {
        var fingerprint = Digest(JsonSerializer.Serialize(new { spec.DecisionHash, spec.Entry, spec.Exit,
            spec.Symbols, spec.PerSymbolUsd, spec.ExpectedAccountId }));
        if (!File.Exists(path))
        {
            if (File.Exists(path + ".new") || Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.checkpoint").Any())
                throw new InvalidDataException("Orphaned paper checkpoints exist without current state; reconcile before continuing.");
            return new PaperState { SpecFingerprint = fingerprint };
        }
        lastSaved = File.ReadAllText(path);
        var state = JsonSerializer.Deserialize<PaperState>(lastSaved, JsonOptions)
            ?? throw new InvalidDataException("Paper state is empty.");
        if (state.SpecFingerprint != fingerprint) throw new InvalidDataException("Frozen run identity changed; refusing account writes.");
        return state;
    }

    // Flush a new state snapshot before atomically replacing the previous file; keep immutable checkpoints.
    public void Save(PaperState state)
    {
        var json = JsonSerializer.Serialize(state, JsonOptions);
        if (json == lastSaved) return;
        var checkpoint = path + $".{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfffffffZ}-{Guid.NewGuid():N}.checkpoint";
        using (var stream = new FileStream(checkpoint, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            stream.Write(bytes);
            stream.Flush(true);
        }
        var temporary = path + ".new";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            stream.Write(bytes);
            stream.Flush(true);
        }
        File.Move(temporary, path, true);
        lastSaved = json;
    }

    // Hash identities into safe filenames and broker client IDs without exposing account identifiers there.
    internal static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
