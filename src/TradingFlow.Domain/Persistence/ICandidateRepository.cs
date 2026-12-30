using TradingFlow.Domain.Strategies;

namespace TradingFlow.Domain.Persistence;

public interface ICandidateRepository
{
    Task<CandidateRecord> UpsertDiscoveryAsync(
        ProductionRun run,
        CandidateRecord candidate,
        CancellationToken cancellationToken = default);

    Task<CandidateRecord> ApplyDecisionAsync(
        ProductionRun run,
        Guid candidateId,
        int expectedVersion,
        string semanticDecisionSha256,
        DateTimeOffset expiresAtUtc,
        IReadOnlyList<CandidateTransitionAppendRequest> transitions,
        CancellationToken cancellationToken = default);

    Task<CandidateRecord?> GetAsync(
        Guid candidateId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CandidateRecord>> ListByRunAsync(
        Guid runId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CandidateRecord>>([]);

    Task<IReadOnlyList<CandidateTransitionRecord>> GetLatestDecisionsAsync(
        Guid runId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CandidateTransitionRecord>>([]);

    Task<IReadOnlyList<CandidateTransitionRecord>> GetTransitionsAsync(
        Guid candidateId,
        CancellationToken cancellationToken = default);

    /// <summary>Ends a run that is still marked as running. A run without any saved candidate has no record and is left alone.</summary>
    /// <param name="status">"completed", "failed", "cancelled" or "interrupted".</param>
    Task CloseRunAsync(Guid runId, string status, DateTimeOffset finishedAtUtc, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public sealed record CandidateTransitionAppendRequest(
    StrategyCandidateState PreviousState,
    StrategyCandidateState NewState,
    DateTimeOffset OccurredAtUtc,
    string ReasonCode,
    string Source,
    string EvidenceJson);
