using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingFlow.Contracts.Preparation;
using TradingFlow.Contracts.V1;
using TradingFlow.Domain.Discovery;
using TradingFlow.Domain.Persistence;
using TradingFlow.Domain.Strategies;

namespace TradingFlow.Application.Candidates;

public sealed record UniverseSourceCapture(
    string SourceKind,
    string SourceKey,
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    IReadOnlyList<DiscoverySymbolObservation> Symbols,
    bool IsDiagnostic = false,
    DateTimeOffset? ProviderTimestampUtc = null,
    string? ProviderReference = null);

public interface IUniverseSourceResolver
{
    Task<UniverseSourceCapture> ResolveAsync(
        UniverseSourceSelectionRequest source,
        string horizon,
        CancellationToken cancellationToken = default);

    /// <summary>Requires a resolver with strict receipt validation before authorizing a refreshable screen.</summary>
    Task<UniverseSourceCapture> ResolvePaperAsync(
        UniverseSourceSelectionRequest source, string membershipMode, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Reviewed paper stock sources are not available in this host.");
}

public interface IStrategyIdentityResolver
{
    /// <summary>Checks research selection separately from the daily-only operational candidate path.</summary>
    Task RequireBacktestStrategyAsync(StrategyReference strategy, CancellationToken cancellationToken = default) =>
        RequireSwingStrategyAsync(strategy, "backtest", cancellationToken);
    Task RequireSwingStrategyAsync(
        StrategyReference strategy,
        string mode,
        CancellationToken cancellationToken = default);
}

public interface IUniverseDiscoveryService
{
    Task<UniversePreviewResponse> PreviewAsync(
        UniversePreviewRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Reviews a retained handoff already looked up for the signed-in owner.</summary>
    Task<UniversePreviewResponse> PreviewAcceptedPreparationAsync(
        UniversePreviewRequest request, PreparationHandoff handoff, string requestSha256,
        CancellationToken cancellationToken = default);
}

/// <summary>Resolves the session-bound screen for the exact strategy selected in a paper review.</summary>
public interface IPaperScreenReviewProvider
{
    Task<PaperStrategyScreenReview> ReviewAsync(
        StrategyReference strategy, IReadOnlyList<string> permittedSymbols, CancellationToken cancellationToken);
}

public interface ICandidateWorkflow
{
    Task<CandidateRunResponse> StartAsync(
        CreateCandidateRunRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Captures immutable discovery evidence without backdating current membership.</summary>
public sealed class UniverseDiscoveryService(
    IUniverseSourceResolver sources,
    IDiscoveryRepository repository,
    IUniversePreviewRepository previews,
    IApplicationEventRepository events,
    TimeProvider timeProvider,
    IPaperScreenReviewProvider? paperScreens = null) : IUniverseDiscoveryService
{
    /// <summary>Freezes current evidence and each paper selection before any start can review the union.</summary>
    public async Task<UniversePreviewResponse> PreviewAsync(UniversePreviewRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.PaperPreparationKey is not null)
            throw new InvalidOperationException("Accepted preparation requires its original owner-verified handoff.");
        if (request.ContractVersion != ContractVersions.VersionOne ||
            request.Horizon?.ToLowerInvariant() is not ("swing" or "day") ||
            request.Sources is null || request.Sources.Count == 0 || request.Sources.Any(source => source is null))
            throw new InvalidOperationException("A supported day or swing universe contract and at least one source are required.");

        var horizon = request.Horizon.ToLowerInvariant();
        var paperMode = request.PaperMembershipMode;
        if (paperMode is not null)
            ValidatePaperSelection(request, horizon, paperMode);

        var startedAt = timeProvider.GetUtcNow().ToUniversalTime();
        if (request.AsOfUtc is { } requested && (requested == default || requested > startedAt))
            throw new InvalidOperationException("Universe as-of time cannot be default or in the future.");

        // A null cutoff is an operational capture. An explicit cutoff never admits
        // newer observations, including a current wishlist read after that cutoff.
        var captures = new List<UniverseSourceCapture>();
        foreach (var selection in request.Sources.OrderBy(item => item.SourceKind, StringComparer.Ordinal)
                     .ThenBy(item => item.SourceKey, StringComparer.Ordinal))
        {
            captures.Add(paperMode is null
                ? await sources.ResolveAsync(selection, horizon, cancellationToken)
                : await sources.ResolvePaperAsync(selection, paperMode, cancellationToken));
        }
        var resolvedAt = timeProvider.GetUtcNow().ToUniversalTime();
        var cutoff = request.AsOfUtc?.ToUniversalTime() ?? resolvedAt;
        foreach (var capture in captures)
            ValidateCapture(capture, cutoff, resolvedAt, paperMode is not null);
        if (captures.Select(item => (item.SourceKind, item.SourceKey)).Distinct().Count() != captures.Count)
            throw new InvalidOperationException("A universe source may only be selected once.");

        var snapshotId = Guid.NewGuid();
        var paperSources = new List<PaperMembershipSource>();
        foreach (var capture in captures)
        {
            var commit = await repository.CommitSnapshotAsync(new DiscoverySnapshotRequest(
                snapshotId,
                DeterministicGuid($"{snapshotId:N}\u001f{capture.SourceKind}\u001f{capture.SourceKey}"),
                capture.SourceKind, capture.SourceKey, horizon, capture.ObservedAtUtc, capture.ExpiresAtUtc,
                0, capture.Symbols, capture.IsDiagnostic, capture.ProviderTimestampUtc, capture.ProviderReference), cancellationToken);
            if (paperMode is not null)
            {
                var query = capture.SourceKind == DiscoverySourceKinds.Finviz ? capture.SourceKey : null;
                paperSources.Add(new(commit.SnapshotId, capture.SourceKind, capture.SourceKey,
                    capture.SourceKind == DiscoverySourceKinds.Wishlist ? Guid.Parse(capture.SourceKey) : null,
                    query, query is null ? null : Sha256(query), capture.ObservedAtUtc, capture.ExpiresAtUtc,
                    capture.Symbols.Select(member => member.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                    capture.ProviderReference, IsBoundedObservation: query is not null));
            }
        }
        var members = await repository.GetActiveAsync(snapshotId, cutoff, cancellationToken);
        if (members.Count == 0)
            throw new InvalidOperationException("The selected sources produced no unexpired stocks.");
        var response = ToResponse(snapshotId, resolvedAt, members, cutoff, horizon);
        if (paperMode is not null)
            response = await AttachPaperReviewAsync(request, response, paperSources, cancellationToken);
        return await SavePreviewAsync(request, response, cancellationToken);
    }

    /// <summary>Freezes a screened paper review with the accepted membership and its original source clocks and expiry.</summary>
    public async Task<UniversePreviewResponse> PreviewAcceptedPreparationAsync(
        UniversePreviewRequest request, PreparationHandoff handoff, string requestSha256,
        CancellationToken cancellationToken = default)
    {
        if (request.ContractVersion != ContractVersions.VersionOne || request.Horizon != "swing" || request.AsOfUtc is not null ||
            request.PaperMembershipMode != PaperMembershipModes.FixedAtLaunch || request.Sources is not { Count: 0 } ||
            String.IsNullOrWhiteSpace(request.PaperPreparationKey))
            throw new InvalidOperationException("Accepted preparation requires fixed swing membership and cannot be combined with other stock sources.");

        var stored = await previews.GetAsync(handoff.UniverseSnapshotId, cancellationToken)
            ?? throw new InvalidOperationException("The accepted preparation snapshot is missing.");
        var preparation = ReadPreview(stored, handoff.UniverseSnapshotId);
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        if (stored.RequestSha256 != requestSha256 || preparation.Horizon != "swing" || preparation.PaperMembership is not null ||
            preparation.ResolvedAtUtc > now || preparation.ExpiresAtUtc != handoff.ExpiresAtUtc ||
            !preparation.Members.Select(member => member.Symbol).SequenceEqual(handoff.Symbols, StringComparer.Ordinal) ||
            preparation.Members.Any(member => member.Sources is not { Count: > 0 } || member.Sources.Any(source =>
                source.IsDiagnostic || source.ObservedAtUtc > preparation.DecisionCutoffUtc || source.ExpiresAtUtc < preparation.ExpiresAtUtc)))
            throw new InvalidOperationException("The stored preview does not match the accepted preparation's retained stock and source evidence.");
        if (preparation.ExpiresAtUtc <= now)
            throw new InvalidOperationException("The accepted preparation expired. Review a new preparation or select a current stock group.");

        PaperMembershipSource[] selections = [new(handoff.UniverseSnapshotId, DiscoverySourceKinds.Wishlist,
            handoff.WishlistId.ToString("D"), handoff.WishlistId, null, null, preparation.ResolvedAtUtc,
            preparation.ExpiresAtUtc, preparation.Members.Count, $"preparation:{handoff.ReviewId:D}", false)];
        var response = await AttachPaperReviewAsync(request, preparation with { UniverseSnapshotId = Guid.NewGuid(), ResolvedAtUtc = now },
            selections, cancellationToken);
        if (response.ExpiresAtUtc <= timeProvider.GetUtcNow())
            throw new InvalidOperationException("The accepted preparation expired while reviewing the nightly screen. Review a new preparation or select a current stock group.");
        return await SavePreviewAsync(request, response, cancellationToken);
    }

    // Adds strategy-specific screening to the frozen original stock selection without removing its source evidence.
    private async Task<UniversePreviewResponse> AttachPaperReviewAsync(
        UniversePreviewRequest request, UniversePreviewResponse response, IReadOnlyList<PaperMembershipSource> paperSources,
        CancellationToken cancellationToken)
    {
        var strategyScreen = paperScreens is null ? null : await paperScreens.ReviewAsync(
            request.PaperStrategy ?? throw new InvalidOperationException("Select the exact paper strategy before reviewing its nightly screen."),
            response.Members.Select(member => member.Symbol).ToArray(), cancellationToken);
        response = response with
        {
            ExpiresAtUtc = paperSources.Min(source => source.ExpiresAtUtc),
            PaperMembership = new(request.PaperMembershipMode!, paperSources, strategyScreen)
        };
        return response with { ContentSha256 = ContentHash(response) };
    }

    // Persists and audits the exact review sent to the client without retaining the preparation lookup key in the preview.
    private async Task<UniversePreviewResponse> SavePreviewAsync(
        UniversePreviewRequest request, UniversePreviewResponse response, CancellationToken cancellationToken)
    {
        var snapshotId = response.UniverseSnapshotId;
        var resolvedAt = response.ResolvedAtUtc;
        var horizon = response.Horizon;
        await previews.SaveAsync(new UniversePreviewRecord
        {
            UniverseSnapshotId = snapshotId,
            Horizon = response.Horizon,
            RequestSha256 = response.PaperMembership is { } reviewed
                ? Sha256(JsonSerializer.Serialize(new { horizon, asOfUtc = request.AsOfUtc?.ToUniversalTime(), reviewed }))
                : Sha256(JsonSerializer.Serialize(new
                {
                    horizon, asOfUtc = request.AsOfUtc?.ToUniversalTime(),
                    sources = request.Sources.OrderBy(item => item.SourceKind, StringComparer.Ordinal).ThenBy(item => item.SourceKey, StringComparer.Ordinal)
                })),
            ContentSha256 = response.ContentSha256,
            ResolvedAtUtc = response.ResolvedAtUtc,
            ExpiresAtUtc = response.ExpiresAtUtc,
            PreviewJson = JsonSerializer.Serialize(response)
        }, cancellationToken);
        await events.AppendAsync($"universes/{snapshotId:N}", "universe.preview.created", resolvedAt,
            JsonSerializer.Serialize(response), cancellationToken);
        return response;
    }

    /// <summary>Preserves the source horizon in the immutable preview while retaining the existing swing default.</summary>
    public static UniversePreviewResponse ToResponse(Guid snapshotId, DateTimeOffset resolvedAtUtc,
        IReadOnlyList<ActiveDiscoveryAggregate> aggregates, DateTimeOffset? decisionCutoffUtc = null, string horizon = "swing")
    {
        var members = aggregates.OrderBy(item => item.Symbol, StringComparer.Ordinal)
            .Select(item => new UniverseMemberResponse(item.Symbol, "discovered",
                item.Sources.OrderBy(source => source.SourceKind, StringComparer.Ordinal).ThenBy(source => source.SourceKey, StringComparer.Ordinal)
                    .Select(source => new UniverseSourceEvidenceResponse(source.SourceKind, source.SourceKey,
                        source.ObservedAtUtc, source.ExpiresAtUtc, source.ContentSha256, source.IsDiagnostic, source.RawReference)).ToArray())).ToArray();
        var expiresAt = members.SelectMany(member => member.Sources).Select(source => source.ExpiresAtUtc).DefaultIfEmpty(resolvedAtUtc).Min();
        var response = new UniversePreviewResponse(ContractVersions.VersionOne, snapshotId, horizon, resolvedAtUtc,
            expiresAt, String.Empty, members, [], decisionCutoffUtc ?? resolvedAtUtc);
        return response with { ContentSha256 = ContentHash(response) };
    }

    /// <summary>Includes review selections in the fingerprint while preserving older preview fingerprints.</summary>
    public static string ContentHash(UniversePreviewResponse response) =>
        response.ComputeContentSha256();

    /// <summary>Rejects changed membership, clocks or horizon when restoring retained source evidence.</summary>
    public static UniversePreviewResponse ReadPreview(UniversePreviewRecord record, Guid snapshotId)
    {
        UniversePreviewResponse preview;
        try
        {
            preview = JsonSerializer.Deserialize<UniversePreviewResponse>(record.PreviewJson)
                ?? throw new InvalidOperationException("Universe snapshot payload is invalid.");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("Universe snapshot payload is invalid.", exception);
        }
        if (record.UniverseSnapshotId != snapshotId || preview.UniverseSnapshotId != snapshotId ||
            preview.ContractVersion != ContractVersions.VersionOne || record.Horizon is not ("swing" or "day") || preview.Horizon != record.Horizon ||
            preview.ResolvedAtUtc != record.ResolvedAtUtc || preview.ExpiresAtUtc != record.ExpiresAtUtc ||
            preview.DecisionCutoffUtc == default || preview.DecisionCutoffUtc > preview.ResolvedAtUtc ||
            preview.Members is null || preview.Members.Count == 0 || preview.Exclusions is null ||
            preview.ContentSha256 != record.ContentSha256 || ContentHash(preview) != record.ContentSha256)
            throw new InvalidOperationException("Universe snapshot identity or immutable content failed validation.");
        return preview;
    }

    /// <summary>Accepts only one explicitly selected editable group and one Finviz query for operational review.</summary>
    private static void ValidatePaperSelection(UniversePreviewRequest request, string horizon, string paperMode)
    {
        var kinds = request.Sources.Select(source => source.SourceKind?.Trim().ToLowerInvariant()).ToArray();
        if (horizon != "swing" || request.AsOfUtc is not null ||
            paperMode is not (PaperMembershipModes.FixedAtLaunch or PaperMembershipModes.RefreshSelectedSources) ||
            kinds.Any(kind => kind is not (DiscoverySourceKinds.Wishlist or DiscoverySourceKinds.Finviz)) ||
            kinds.Distinct(StringComparer.Ordinal).Count() != kinds.Length)
            throw new InvalidOperationException("Paper stock review requires an explicit membership mode and one selected stock group, Finviz screen or both.");
    }

    /// <summary>Rejects missing, future or stale evidence before it can be written into the launch receipt.</summary>
    private static void ValidateCapture(UniverseSourceCapture capture, DateTimeOffset cutoff, DateTimeOffset now, bool paperReview)
    {
        if (!DiscoverySourceKinds.All.Contains(capture.SourceKind) || String.IsNullOrWhiteSpace(capture.SourceKey) ||
            capture.Symbols is null || !paperReview && capture.Symbols.Count == 0 ||
            paperReview && capture.IsDiagnostic)
            throw new InvalidOperationException("Universe source identity and symbols are required.");
        if (capture.ObservedAtUtc == default || capture.ObservedAtUtc.Offset != TimeSpan.Zero ||
            capture.ExpiresAtUtc.Offset != TimeSpan.Zero || capture.ProviderTimestampUtc is { Offset: var offset } && offset != TimeSpan.Zero)
            throw new InvalidOperationException("Universe source timestamps must be UTC.");
        if (capture.ObservedAtUtc > cutoff || capture.ProviderTimestampUtc > cutoff)
            throw new InvalidOperationException("Universe source contains future observations relative to the decision cutoff.");
        if (capture.ExpiresAtUtc <= now || capture.ExpiresAtUtc <= capture.ObservedAtUtc)
            throw new InvalidOperationException("Universe source evidence is expired.");
    }
    internal static string Sha256(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static Guid DeterministicGuid(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
}

/// <summary>Atomically creates a discovered candidate run; retries only read the durable outcome.</summary>
public sealed class CandidateWorkflowService(
    IUniversePreviewRepository previews,
    ICandidateQueryService queries,
    IStrategyIdentityResolver strategies,
    TimeProvider timeProvider) : ICandidateWorkflow
{
    private static readonly JsonSerializerOptions EvidenceJson = new(JsonSerializerDefaults.Web);

    public async Task<CandidateRunResponse> StartAsync(CreateCandidateRunRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ContractVersion != ContractVersions.VersionOne || request.UniverseSnapshotId == Guid.Empty ||
            request.Strategies is null || request.Strategies.Count == 0 || String.IsNullOrWhiteSpace(request.IdempotencyKey) ||
            request.IdempotencyKey.Trim().Length > 160 || String.IsNullOrWhiteSpace(request.Mode) || request.AsOfUtc == default)
            throw new InvalidOperationException("A supported contract, idempotency key, snapshot, cutoff and exact strategies are required.");
        var mode = request.Mode.Trim().ToLowerInvariant();
        if (mode is not ("backtest" or "paper_experiment" or "paper_shadow" or "live" or "diagnostic_replay"))
            throw new InvalidOperationException("Candidate mode is invalid.");
        var selected = request.Strategies.Select(NormalizeStrategy).OrderBy(item => item.StrategyId, StringComparer.Ordinal).ToArray();
        if (selected.Select(item => item.StrategyId).Distinct(StringComparer.Ordinal).Count() != selected.Length)
            throw new InvalidOperationException("Each strategy may occur only once in a candidate run.");
        var key = request.IdempotencyKey.Trim();
        var asOf = request.AsOfUtc.ToUniversalTime();
        var hash = UniverseDiscoveryService.Sha256(JsonSerializer.Serialize(new { mode, request.UniverseSnapshotId, asOf, strategies = selected }));
        var existing = await previews.FindCandidateRunAsync(key, cancellationToken);
        if (existing is not null)
        {
            if (existing.RequestSha256 != hash) throw new IdempotencyKeyConflictException(key);
            var prior = await queries.GetRunAsync(existing.CandidateRunId, cancellationToken)
                ?? throw new InvalidOperationException("Persisted candidate start is incomplete; no new candidates were created.");
            var stored = await previews.GetAsync(request.UniverseSnapshotId, cancellationToken)
                ?? throw new InvalidOperationException("Persisted candidate start has no immutable universe evidence.");
            var previous = UniverseDiscoveryService.ReadPreview(stored, request.UniverseSnapshotId);
            var expectedIds = previous.Members.Where(member => member.Sources.Any(source => !source.IsDiagnostic))
                .SelectMany(member => selected.Select(strategy => CandidateId(existing.CandidateRunId, request.UniverseSnapshotId, member.Symbol, strategy)))
                .Order().ToArray();
            if (!expectedIds.SequenceEqual(prior.Candidates.Select(item => item.CandidateId).Order()) ||
                prior.Provenance.UniverseSnapshotId != request.UniverseSnapshotId)
                throw new InvalidOperationException("Persisted candidate start is incomplete or has inconsistent provenance.");
            return prior;
        }

        var now = timeProvider.GetUtcNow().ToUniversalTime();
        if (asOf > now) throw new InvalidOperationException("Candidate run as-of time cannot be in the future.");
        foreach (var strategy in selected)
            await strategies.RequireSwingStrategyAsync(strategy, mode, cancellationToken);
        var record = await previews.GetAsync(request.UniverseSnapshotId, cancellationToken)
            ?? throw new InvalidOperationException("Universe snapshot is missing or expired.");
        var preview = UniverseDiscoveryService.ReadPreview(record, request.UniverseSnapshotId);
        if (preview.Horizon != "swing")
            throw new InvalidOperationException("Day research sources cannot start operational candidate runs.");
        if (preview.Members.Any(member => member.Sources?.Any(source => source.SourceKind == DiscoverySourceKinds.ResearchScreen) == true))
            throw new InvalidOperationException("A research screen is backtest-only historical membership and cannot start operational candidate runs.");
        now = timeProvider.GetUtcNow().ToUniversalTime();
        if (preview.ExpiresAtUtc <= now || preview.ResolvedAtUtc > now || preview.DecisionCutoffUtc > asOf ||
            preview.Members.Any(member => member.Sources is null || member.Sources.Count == 0 ||
                member.Sources.Any(source => source.ObservedAtUtc > asOf || source.ExpiresAtUtc <= now)))
            throw new InvalidOperationException("Universe snapshot contains future or expired source evidence.");
        var members = preview.Members.Where(member => member.Sources.Any(source => !source.IsDiagnostic)).ToArray();
        if (members.Length == 0) throw new InvalidOperationException("Diagnostic-only evidence cannot start a trading candidate run.");
        var runId = UniverseDiscoveryService.DeterministicGuid($"candidate-run\u001f{key}");
        var run = new ProductionRun
        {
            RunId = runId, UniverseSnapshotId = request.UniverseSnapshotId, DecisionRunId = runId,
            Profile = mode, Status = "running", StartedAtUtc = now, SchemaVersion = 1, ConfigHash = hash,
            CodeVersion = ResolveCodeIdentity()
        };
        var records = new List<CandidateRecord>();
        foreach (var member in members.OrderBy(item => item.Symbol, StringComparer.Ordinal))
        foreach (var strategy in selected)
        {
            var sources = member.Sources.Where(source => !source.IsDiagnostic).ToArray();
            records.Add(new CandidateRecord
            {
                CandidateId = CandidateId(runId, request.UniverseSnapshotId, member.Symbol, strategy), RunId = runId,
                SchemaVersion = run.SchemaVersion, ConfigHash = hash, CodeVersion = run.CodeVersion,
                Symbol = member.Symbol, DiscoveredAtUtc = sources.Min(source => source.ObservedAtUtc), RevalidatedAtUtc = now,
                DiscoverySource = String.Join('+', sources.Select(source => source.SourceKind).Distinct(StringComparer.Ordinal)),
                FinvizPreset = sources.FirstOrDefault(source => source.SourceKind == DiscoverySourceKinds.Finviz)?.SourceKey ?? String.Empty,
                Horizon = "swing", SelectedStrategy = strategy.StrategyId, StrategySemanticVersion = strategy.SemanticVersion,
                StrategyContentSha256 = strategy.ContentSha256, AdmissionProfileId = strategy.StrategyId,
                AdmissionProfileVersion = strategy.SemanticVersion, SetupKey = SetupKey(request.UniverseSnapshotId, member.Symbol, strategy),
                DiscoveryWindowStartUtc = sources.Min(source => source.ObservedAtUtc), DiscoveryWindowEndUtc = asOf,
                State = StrategyCandidateState.Discovered, ExpiresAtUtc = sources.Min(source => source.ExpiresAtUtc),
                SemanticDecisionSha256 = new string('0', 64),
                SetupScoresJson = JsonSerializer.Serialize(new { universeSnapshotId = request.UniverseSnapshotId, sources }, EvidenceJson),
                RejectReasonsJson = "[]"
            });
        }
        var created = await previews.CreateCandidateRunAsync(new CandidateRunRequestRecord
        {
            IdempotencyKey = key, RequestSha256 = hash, CandidateRunId = runId, UniverseSnapshotId = request.UniverseSnapshotId,
            Mode = mode, StrategyIdentitiesJson = JsonSerializer.Serialize(selected), CreatedAtUtc = now
        }, run, records, cancellationToken);
        return await queries.GetRunAsync(created.CandidateRunId, cancellationToken)
            ?? throw new InvalidOperationException("Candidate run was not visible after atomic creation.");
    }
    /// <summary>Returns the compiled source identity shared by durable observational candidate runs.</summary>
    public static string ResolveCodeIdentity()
    {
        var version = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(CandidateWorkflowService).Assembly)?.InformationalVersion;
        var hash = version?.Split('+').LastOrDefault();
        return hash is { Length: 40 or 64 } && hash.All(Uri.IsHexDigit) ? hash.ToLowerInvariant()
            : throw new InvalidOperationException("Candidate run requires a build with exact source identity.");
    }
    private static StrategyReference NormalizeStrategy(StrategyReference strategy)
    {
        if (strategy is null || String.IsNullOrWhiteSpace(strategy.StrategyId) || String.IsNullOrWhiteSpace(strategy.SemanticVersion) ||
            strategy.ContentSha256 is null || strategy.ContentSha256.Length != 64 || !strategy.ContentSha256.All(Uri.IsHexDigit))
            throw new InvalidOperationException("Every strategy requires exact ID, semantic identity and SHA-256.");
        return strategy with { ContentSha256 = strategy.ContentSha256.ToLowerInvariant() };
    }
    private static string SetupKey(Guid snapshot, string symbol, StrategyReference strategy) =>
        $"{snapshot:N}:{symbol}:{strategy.StrategyId}:{strategy.SemanticVersion}:{strategy.ContentSha256}";
    private static Guid CandidateId(Guid run, Guid snapshot, string symbol, StrategyReference strategy) =>
        UniverseDiscoveryService.DeterministicGuid($"candidate\u001f{run:N}\u001f{SetupKey(snapshot, symbol, strategy)}");
}
