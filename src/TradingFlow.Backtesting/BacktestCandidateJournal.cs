using System.Text;
using System.Text.Json;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Execution;
using TradingFlow.Data.Backtesting;
using Microsoft.Data.Sqlite;

namespace TradingFlow.Backtesting;

/// <summary>
/// Keeps candidate state for one isolated backtest worker, indexed on disk for durable runs.
/// Backtests need the same persisted transition contract as paper/live, but writing
/// every simulated bar to the operational database would couple parallel research
/// runs and add database latency to deterministic replay.
/// </summary>
internal sealed class BacktestCandidateJournal : ICandidateRepository, IDisposable
{
    private const int FlushBatchThreshold = 64;
    private const int FlushByteThreshold = 512 * 1024;
    private readonly object sync = new();
    private readonly Dictionary<Guid, CandidateRecord> candidates = [];
    private readonly Dictionary<Guid, List<CandidateTransitionRecord>> transitions = [];
    private readonly List<PendingDurableWrite> pendingWrites = [];
    private readonly Dictionary<Guid, CandidateRecord> pendingCandidates = [];
    private readonly Dictionary<Guid, List<CandidateTransitionRecord>> pendingTransitions = [];
    private readonly HashSet<Guid> knownCandidateIds = [];
    private int pendingEstimatedBytes;
    private AuditPersistenceException? persistenceFailure;
    private readonly string? stateStorePath;
    private bool disposed;
    private static readonly SemaphoreSlim stateConnections = new(4, 4);
    private static int activeStateConnections;
    private static int peakStateConnections;
    private int ownActiveStateConnections;
    private int openJournalStreams;
    private long journalFlushCount;
    internal int ActiveStateConnections => Volatile.Read(ref ownActiveStateConnections);
    internal static int PeakStateConnections => Volatile.Read(ref peakStateConnections);
    internal int OpenJournalStreamCount => Volatile.Read(ref openJournalStreams);
    internal long JournalFlushCount => Interlocked.Read(ref journalFlushCount);

    public BacktestCandidateJournal(string? durableJournalPath = null)
    {
        if (String.IsNullOrWhiteSpace(durableJournalPath))
        {
            return;
        }

        try
        {
            DurableJournalPath = Path.GetFullPath(durableJournalPath);
            Directory.CreateDirectory(Path.GetDirectoryName(DurableJournalPath)!);
            // Validate exclusive CreateNew ownership immediately, then release the OS file handle until a batch flush runs.
            using (new FileStream(DurableJournalPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
            stateStorePath = StatePath(DurableJournalPath);
            // Idle clock participants retain their durable files, but no SQLite handle, FileStream handle, or page cache.
            UseStateStore(readOnly: false, initialize: true, static _ => true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            throw new AuditPersistenceException("Candidate audit initialization failed.", exception);
        }
    }

    public string? DurableJournalPath { get; }
    internal static string StatePath(string journalPath) => journalPath + ".sqlite";
    internal int RetainedCandidateCount { get { lock (sync) return candidates.Count; } }

    public Task<CandidateRecord> UpsertDiscoveryAsync(
        ProductionRun run,
        CandidateRecord candidate,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (persistenceFailure is not null) throw persistenceFailure;
            var existing = Find(candidate.CandidateId);
            if (existing is not null)
            {
                RequireSameIdentity(existing, candidate, run);
                return Task.FromResult(Clone(existing));
            }

            if (candidate.RunId != run.RunId || candidate.State != StrategyCandidateState.Discovered)
            {
                throw new InvalidOperationException(
                    "Backtest discovery must be journaled in Discovered state under its owning run.");
            }

            var persisted = Clone(candidate);
            persisted.Version = 0;
            AppendDurable("discovered", persisted, []);
            if (stateStorePath is null)
            {
                candidates.Add(persisted.CandidateId, persisted);
                transitions.Add(persisted.CandidateId, []);
            }
            return Task.FromResult(Clone(persisted));
        }
    }

    public Task<CandidateRecord> ApplyDecisionAsync(
        ProductionRun run,
        Guid candidateId,
        int expectedVersion,
        string semanticDecisionSha256,
        DateTimeOffset expiresAtUtc,
        IReadOnlyList<CandidateTransitionAppendRequest> requestedTransitions,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (persistenceFailure is not null) throw persistenceFailure;
            if (requestedTransitions.Count == 0)
                throw new ArgumentException("A decision must include at least one transition.", nameof(requestedTransitions));
            var candidate = Find(candidateId);
            if (candidate is null)
            {
                throw new InvalidOperationException($"Candidate {candidateId} was not journaled before evaluation.");
            }

            if (candidate.RunId != run.RunId || candidate.Version != expectedVersion)
            {
                throw new InvalidOperationException(
                    $"Candidate {candidateId} expected run/version {run.RunId}/{expectedVersion}, " +
                    $"actual {candidate.RunId}/{candidate.Version}.");
            }

            var current = candidate.State;
            var sequence = candidate.Version;
            var appended = new List<CandidateTransitionRecord>(requestedTransitions.Count);
            foreach (var transition in requestedTransitions)
            {
                if (transition.PreviousState != current)
                {
                    throw new InvalidOperationException(
                        $"Candidate transition expected {current} but supplied {transition.PreviousState}.");
                }

                StrategyCandidateStateMachine.RequireTransition(current, transition.NewState);
                sequence++;
                var persistedTransition = new CandidateTransitionRecord
                {
                    CandidateId = candidateId,
                    Sequence = sequence,
                    PreviousState = current,
                    NewState = transition.NewState,
                    OccurredAtUtc = transition.OccurredAtUtc,
                    ReasonCode = transition.ReasonCode,
                    Source = transition.Source,
                    SemanticDecisionSha256 = semanticDecisionSha256,
                    EvidenceJson = transition.EvidenceJson,
                    RunId = run.RunId,
                    SchemaVersion = run.SchemaVersion,
                    ConfigHash = run.ConfigHash,
                    CodeVersion = run.CodeVersion
                };
                appended.Add(persistedTransition);
                current = transition.NewState;
            }

            // Validate the entire batch and stage/persist it before publishing any mutable state.
            var updated = Clone(candidate);
            updated.State = current;
            updated.Version = sequence;
            updated.ExpiresAtUtc = expiresAtUtc;
            updated.SemanticDecisionSha256 = semanticDecisionSha256;
            updated.RevalidatedAtUtc = requestedTransitions[^1].OccurredAtUtc;
            AppendDurable("decision", updated, appended);
            if (stateStorePath is null)
            {
                candidates[candidateId] = updated;
                transitions[candidateId].AddRange(appended);
            }
            return Task.FromResult(Clone(updated));
        }
    }

    public Task<CandidateRecord?> GetAsync(
        Guid candidateId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (persistenceFailure is not null) throw persistenceFailure;
            return Task.FromResult(Find(candidateId));
        }
    }

    // Returns committed SQLite transitions in sequence order followed by any uncommitted buffered transitions for candidateId.
    public Task<IReadOnlyList<CandidateTransitionRecord>> GetTransitionsAsync(
        Guid candidateId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (persistenceFailure is not null) throw persistenceFailure;
            if (stateStorePath is not null)
            {
                try
                {
                    var committed = UseStateStore(true, false, store => store.GetTransitions(candidateId));
                    if (!pendingTransitions.TryGetValue(candidateId, out var buffered) || buffered.Count == 0)
                    {
                        return Task.FromResult(committed);
                    }

                    var combined = new List<CandidateTransitionRecord>(committed.Count + buffered.Count);
                    combined.AddRange(committed);
                    foreach (var item in buffered) combined.Add(Clone(item));
                    return Task.FromResult<IReadOnlyList<CandidateTransitionRecord>>(combined);
                }
                catch (Exception exception) when (exception is SqliteException or InvalidDataException or JsonException)
                {
                    persistenceFailure = new AuditPersistenceException("Candidate transition index read failed.", exception);
                    throw persistenceFailure;
                }
            }
            return Task.FromResult<IReadOnlyList<CandidateTransitionRecord>>(
                transitions.TryGetValue(candidateId, out var items)
                    ? items.Select(Clone).ToArray()
                    : []);
        }
    }

    public IReadOnlyList<BacktestCandidateDecisionAudit> Snapshot()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (stateStorePath is not null)
                throw new InvalidOperationException("Durable audit history must be streamed from its index, not materialized.");
            return candidates.Values
                .OrderBy(candidate => candidate.DiscoveredAtUtc)
                .ThenBy(candidate => candidate.Symbol, StringComparer.OrdinalIgnoreCase)
                .ThenBy(candidate => candidate.CandidateId)
                .Select(candidate => new BacktestCandidateDecisionAudit(
                    Clone(candidate),
                    transitions[candidate.CandidateId]
                        .OrderBy(transition => transition.Sequence)
                        .Select(Clone)
                        .ToArray()))
                .ToArray();
        }
    }

    // Flushes all buffered SQLite state and NDJSON audit entries to disk, releasing file and SQLite handles immediately afterwards.
    public void Flush(bool flushToDisk = true)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (persistenceFailure is not null) throw persistenceFailure;
            FlushPendingLocked(flushToDisk);
        }
    }

    public static ProductionRun CreateRun(
        object effectiveConfiguration,
        string runKey,
        DateTimeOffset startedAtUtc)
    {
        var configHash = EvidenceCanonicalJson.ComputeSha256(effectiveConfiguration);
        var codeHash = EvidenceCanonicalJson.ComputeSha256(new
        {
            Assembly = typeof(BacktestCandidateJournal).Assembly.GetName().Name,
            Version = typeof(BacktestCandidateJournal).Assembly.GetName().Version?.ToString(),
            Module = typeof(BacktestCandidateJournal).Assembly.ManifestModule.ModuleVersionId
        });
        return new ProductionRun
        {
            RunId = StrategyDecisionRequestAssembler.CreateDeterministicId(new
            {
                Profile = "backtest",
                RunKey = runKey,
                ConfigHash = configHash,
                StartedAtUtc = startedAtUtc.ToUniversalTime()
            }),
            SchemaVersion = 1,
            ConfigHash = configHash,
            CodeVersion = codeHash,
            Profile = "backtest",
            Status = "running",
            StartedAtUtc = startedAtUtc.ToUniversalTime()
        };
    }

    // Flushes any remaining buffered candidate entries to disk with flushToDisk=true unless an earlier persistence failure already poisoned the run.
    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            if (persistenceFailure is null)
            {
                FlushPendingLocked(flushToDisk: true);
            }
        }
    }

    // Stages a durable audit entry into the bounded per-journal batch after validating record size limits,
    // flushing to SQLite + NDJSON when batch count or byte thresholds are met.
    private void AppendDurable(
        string recordType,
        CandidateRecord candidate,
        IReadOnlyList<CandidateTransitionRecord> appendedTransitions)
    {
        if (stateStorePath is null || DurableJournalPath is null)
        {
            return;
        }

        var candidateSerializedLength = JsonSerializer.Serialize(candidate).Length;
        if (candidateSerializedLength > SqliteBacktestCandidateStateStore.MaximumRecordCharacters)
        {
            persistenceFailure = new AuditPersistenceException(
                "Candidate audit append failed; the run cannot claim complete evidence.",
                new InvalidDataException("Candidate audit record exceeds the supported size; evidence was not truncated."));
            throw persistenceFailure;
        }

        var estimatedBytes = candidateSerializedLength + 256;
        foreach (var item in appendedTransitions)
        {
            if (item.EvidenceJson.Length > SqliteBacktestCandidateStateStore.MaximumRecordCharacters)
            {
                persistenceFailure = new AuditPersistenceException(
                    "Candidate audit append failed; the run cannot claim complete evidence.",
                    new InvalidDataException("Candidate audit record exceeds the supported size; evidence was not truncated."));
                throw persistenceFailure;
            }
            estimatedBytes += item.EvidenceJson.Length + 256;
        }

        var candidateClone = Clone(candidate);
        var transitionClones = appendedTransitions.Count == 0
            ? Array.Empty<CandidateTransitionRecord>()
            : appendedTransitions.Select(Clone).ToArray();
        pendingWrites.Add(new PendingDurableWrite(recordType, DateTimeOffset.UtcNow, candidateClone, transitionClones));
        pendingCandidates[candidateClone.CandidateId] = candidateClone;
        knownCandidateIds.Add(candidateClone.CandidateId);
        if (transitionClones.Length > 0)
        {
            if (!pendingTransitions.TryGetValue(candidateClone.CandidateId, out var list))
            {
                list = [];
                pendingTransitions.Add(candidateClone.CandidateId, list);
            }
            list.AddRange(transitionClones);
        }
        pendingEstimatedBytes += estimatedBytes;

        if (pendingWrites.Count >= FlushBatchThreshold || pendingEstimatedBytes >= FlushByteThreshold)
        {
            FlushPendingLocked(flushToDisk: false);
        }
    }

    // Persists staged entries in lockstep across one SQLite connection open and one sequential FileStream open so
    // SQLite and NDJSON stay aligned per committed entry while holding zero idle OS or SQLite handles.
    private void FlushPendingLocked(bool flushToDisk)
    {
        if (stateStorePath is null || DurableJournalPath is null || pendingWrites.Count == 0)
        {
            return;
        }

        var committedCount = 0;
        try
        {
            Interlocked.Increment(ref openJournalStreams);
            try
            {
                using var stream = new FileStream(DurableJournalPath, FileMode.Append, FileAccess.Write,
                    FileShare.Read, 16 * 1024, FileOptions.SequentialScan);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), 16 * 1024, leaveOpen: true);

                var encodedBatch = UseStateStore(false, false, store =>
                {
                    var batch = new (CandidateRecord Candidate, IReadOnlyList<CandidateTransitionRecord> Appended)[pendingWrites.Count];
                    for (var i = 0; i < pendingWrites.Count; i++)
                    {
                        batch[i] = (pendingWrites[i].Candidate, pendingWrites[i].Transitions);
                    }
                    return store.SaveBatch(batch);
                });

                for (var i = 0; i < pendingWrites.Count; i++)
                {
                    var entry = pendingWrites[i];
                    writer.WriteLine(JsonSerializer.Serialize(new BacktestCandidateJournalEntry(
                        entry.RecordType,
                        entry.PersistedAtUtc,
                        entry.Candidate,
                        encodedBatch[i])));
                }

                writer.Flush();
                if (flushToDisk)
                {
                    stream.Flush(flushToDisk: true);
                }
                // Advance committedCount only after both SQLite commit and NDJSON stream flush succeed.
                committedCount = pendingWrites.Count;
            }
            finally
            {
                Interlocked.Decrement(ref openJournalStreams);
            }

            Interlocked.Increment(ref journalFlushCount);
            pendingWrites.Clear();
            pendingCandidates.Clear();
            pendingTransitions.Clear();
            pendingEstimatedBytes = 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException or JsonException or InvalidDataException)
        {
            if (committedCount > 0 && committedCount <= pendingWrites.Count)
            {
                pendingWrites.RemoveRange(0, committedCount);
            }
            persistenceFailure = new AuditPersistenceException("Candidate audit append failed; the run cannot claim complete evidence.", exception);
            throw persistenceFailure;
        }
    }

    // Looks up candidateId in uncommitted staged writes first (read-your-own-writes), then in the durable SQLite index or in-memory map.
    private CandidateRecord? Find(Guid candidateId)
    {
        try
        {
            if (stateStorePath is not null)
            {
                if (pendingCandidates.TryGetValue(candidateId, out var pending))
                {
                    return Clone(pending);
                }
                if (!knownCandidateIds.Contains(candidateId))
                {
                    return null;
                }
                return UseStateStore(true, false, store => store.Get(candidateId));
            }
            return candidates.TryGetValue(candidateId, out var value) ? Clone(value) : null;
        }
        catch (Exception exception) when (exception is SqliteException or InvalidDataException or JsonException)
        {
            persistenceFailure = new AuditPersistenceException("Candidate audit index read failed.", exception);
            throw persistenceFailure;
        }
    }

    // One staged discovery or decision mutation awaiting a batched SQLite + NDJSON flush.
    private sealed record PendingDurableWrite(
        string RecordType,
        DateTimeOffset PersistedAtUtc,
        CandidateRecord Candidate,
        IReadOnlyList<CandidateTransitionRecord> Transitions);

    // Bound aggregate journal connections and page caches across every suspended book, preserving the original per-file audit indexes.
    private T UseStateStore<T>(bool readOnly, bool initialize, Func<SqliteBacktestCandidateStateStore, T> action)
    {
        stateConnections.Wait();
        Interlocked.Increment(ref ownActiveStateConnections);
        var active = Interlocked.Increment(ref activeStateConnections);
        int previous;
        do
        {
            previous = Volatile.Read(ref peakStateConnections);
            if (previous >= active) break;
        } while (Interlocked.CompareExchange(ref peakStateConnections, active, previous) != previous);
        try
        {
            using var store = new SqliteBacktestCandidateStateStore(stateStorePath!, readOnly, initialize, cacheKiB: 64);
            return action(store);
        }
        finally
        {
            Interlocked.Decrement(ref activeStateConnections);
            Interlocked.Decrement(ref ownActiveStateConnections);
            stateConnections.Release();
        }
    }

    private static void RequireSameIdentity(
        CandidateRecord existing,
        CandidateRecord incoming,
        ProductionRun run)
    {
        if (existing.RunId != run.RunId || incoming.RunId != run.RunId ||
            !existing.Symbol.Equals(incoming.Symbol, StringComparison.OrdinalIgnoreCase) ||
            !String.Equals(existing.SelectedStrategy, incoming.SelectedStrategy, StringComparison.Ordinal) ||
            !existing.StrategyContentSha256.Equals(incoming.StrategyContentSha256, StringComparison.Ordinal) ||
            !existing.AdmissionProfileId.Equals(incoming.AdmissionProfileId, StringComparison.Ordinal) ||
            !existing.AdmissionProfileVersion.Equals(incoming.AdmissionProfileVersion, StringComparison.Ordinal) ||
            !existing.SetupKey.Equals(incoming.SetupKey, StringComparison.Ordinal) ||
            existing.DiscoveryWindowStartUtc != incoming.DiscoveryWindowStartUtc ||
            existing.DiscoveryWindowEndUtc != incoming.DiscoveryWindowEndUtc ||
            !existing.DiscoverySource.Equals(incoming.DiscoverySource, StringComparison.Ordinal) ||
            !existing.SetupScoresJson.Equals(incoming.SetupScoresJson, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Backtest candidate replay cannot change immutable run, setup, or discovery evidence.");
        }
    }

    private static CandidateRecord Clone(CandidateRecord value) => new()
    {
        CandidateId = value.CandidateId,
        Symbol = value.Symbol,
        DiscoveredAtUtc = value.DiscoveredAtUtc,
        RevalidatedAtUtc = value.RevalidatedAtUtc,
        DiscoverySource = value.DiscoverySource,
        FinvizPreset = value.FinvizPreset,
        Horizon = value.Horizon,
        PreviousClose = value.PreviousClose,
        LastPrice = value.LastPrice,
        GapPct = value.GapPct,
        GapAtr = value.GapAtr,
        PremarketVolume = value.PremarketVolume,
        PremarketDollarVolume = value.PremarketDollarVolume,
        SameTimeRvol = value.SameTimeRvol,
        SpreadBps = value.SpreadBps,
        QuoteAgeMs = value.QuoteAgeMs,
        BenchmarkReturn = value.BenchmarkReturn,
        SectorReturn = value.SectorReturn,
        MarketExcessReturn = value.MarketExcessReturn,
        SectorExcessReturn = value.SectorExcessReturn,
        CatalystResultId = value.CatalystResultId,
        MarketConfirmationScore = value.MarketConfirmationScore,
        SetupScoresJson = value.SetupScoresJson,
        SelectedStrategy = value.SelectedStrategy,
        StrategySemanticVersion = value.StrategySemanticVersion,
        StrategyContentSha256 = value.StrategyContentSha256,
        AdmissionProfileId = value.AdmissionProfileId,
        AdmissionProfileVersion = value.AdmissionProfileVersion,
        SetupKey = value.SetupKey,
        DiscoveryWindowStartUtc = value.DiscoveryWindowStartUtc,
        DiscoveryWindowEndUtc = value.DiscoveryWindowEndUtc,
        State = value.State,
        Version = value.Version,
        ExpiresAtUtc = value.ExpiresAtUtc,
        SemanticDecisionSha256 = value.SemanticDecisionSha256,
        RejectReasonsJson = value.RejectReasonsJson,
        RunId = value.RunId,
        SchemaVersion = value.SchemaVersion,
        ConfigHash = value.ConfigHash,
        CodeVersion = value.CodeVersion
    };

    private static CandidateTransitionRecord Clone(CandidateTransitionRecord value) => new()
    {
        TransitionId = value.TransitionId,
        CandidateId = value.CandidateId,
        Sequence = value.Sequence,
        PreviousState = value.PreviousState,
        NewState = value.NewState,
        OccurredAtUtc = value.OccurredAtUtc,
        ReasonCode = value.ReasonCode,
        Source = value.Source,
        SemanticDecisionSha256 = value.SemanticDecisionSha256,
        EvidenceJson = value.EvidenceJson,
        RunId = value.RunId,
        SchemaVersion = value.SchemaVersion,
        ConfigHash = value.ConfigHash,
        CodeVersion = value.CodeVersion
    };
}

internal sealed record BacktestCandidateJournalEntry(
    string RecordType,
    DateTimeOffset PersistedAtUtc,
    CandidateRecord Candidate,
    IReadOnlyList<CandidateTransitionRecord> Transitions);
