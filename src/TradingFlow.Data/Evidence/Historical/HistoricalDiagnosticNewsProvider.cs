using System.Collections.Immutable;
using System.Text.Json;
using System.Security.Cryptography;
using TradingFlow.Data.Evidence.Sentiment;

namespace TradingFlow.Data.Evidence.Historical;

/// <summary>Opens a published package of captured news revisions and checks every file it names.</summary>
public sealed class HistoricalDiagnosticNewsProvider
{
    public HistoricalDiagnosticNewsManifest Manifest { get; }
    public string ManifestSha256 { get; }
    public string DependencyGraphSha256 { get; }
    public IReadOnlyList<HistoricalDiagnosticNewsDependency> Dependencies { get; }
    public CompanyNewsAssessmentManifest? CompanyAssessments { get; }

    /// <summary>Holds the checked package with the checksum of its files.</summary>
    private HistoricalDiagnosticNewsProvider(HistoricalDiagnosticNewsManifest manifest, string hash,
        IReadOnlyList<HistoricalDiagnosticNewsDependency> dependencies, string graphHash,
        CompanyNewsAssessmentManifest? assessments = null)
    {
        Manifest = manifest;
        ManifestSha256 = hash;
        Dependencies = dependencies;
        DependencyGraphSha256 = graphHash;
        CompanyAssessments = assessments;
    }

    /// <summary>Verifies the exact manifest and all raw/documentation dependencies under the explicitly selected research root.</summary>
    public static HistoricalDiagnosticNewsProvider LoadVerified(string researchRoot, string manifestPath, string? expectedSha256 = null)
    {
        if (!Path.IsPathFullyQualified(researchRoot)) throw new InvalidDataException("Diagnostic research root must be absolute.");
        var root = Path.GetFullPath(researchRoot);
        var dependencies = new Dictionary<string, HistoricalDiagnosticNewsDependency>(StringComparer.OrdinalIgnoreCase);
        // Bind declarations identically for parsed and hash-only sources without retaining whole source payloads.
        string Bound(string path)
        {
            var relative = Path.IsPathFullyQualified(path) ? Path.GetRelativePath(root, path) : path;
            return HistoricalEvidenceManifestStore.BoundPath(root, relative);
        }
        // Preserve every expected hash check and the exact canonical graph registration.
        void Register(string full, string hash, string? expected)
        {
            if (expected is not null && (!HistoricalEvidenceManifestStore.IsHash(expected) || !hash.Equals(expected, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Diagnostic dependency hash differs from its frozen identity: " + Path.GetRelativePath(root, full));
            dependencies[full] = new(full, hash);
        }
        // Only the small diagnostic manifest needs materialized bytes for schema parsing.
        byte[] ReadManifest(string path, string? expected)
        {
            var full = Bound(path);
            var bytes = File.ReadAllBytes(full);
            Register(full, HistoricalEvidenceManifestStore.Hash(bytes), expected);
            return bytes;
        }
        // Hash assessment packets and original receipts/payloads through bounded buffers; their own readers retain all semantic checks.
        void VerifyDependency(string path, string expected)
        {
            var full = Bound(path);
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.SequentialScan);
            Register(full, Convert.ToHexStringLower(SHA256.HashData(stream)), expected);
        }
        var manifestBytes = ReadManifest(manifestPath, expectedSha256);
        var manifest = JsonSerializer.Deserialize<HistoricalDiagnosticNewsManifest>(manifestBytes, HistoricalEvidenceManifestStore.JsonOptions)
            ?? throw new InvalidDataException("Diagnostic manifest is empty.");
        if (manifest.Archives.IsDefault) throw new InvalidDataException("Diagnostic archives are uninitialized.");
        var rebased = manifest.Archives.Select(archive => {
            var archiveRoot = archive.RootRelativePath == "." ? root : HistoricalEvidenceManifestStore.BoundPath(root, archive.RootRelativePath);
            var evidence = archive.Evidence with { CollectionRoot = archiveRoot };
            foreach (var source in evidence.Observations)
            {
                VerifyDependency(Path.Combine(archiveRoot, source.ReceiptRelativePath), source.ReceiptSha256);
                VerifyDependency(Path.Combine(archiveRoot, source.PayloadRelativePath), source.PayloadSha256);
            }
            return archive with { Evidence = evidence };
        }).ToImmutableArray();
        manifest = manifest with { Archives = rebased };
        if (manifest.QuerySemantics is { } semantics) VerifyDependency(semantics.EvidenceRelativePath, semantics.EvidenceSha256);
        HistoricalDiagnosticNewsManifestBuilder.VerifySemantics(root, manifest.QuerySemantics);
        HistoricalDiagnosticNewsManifestStore.Validate(manifest);
        CompanyNewsAssessmentManifest? assessments = null;
        if (manifest.CompanyAssessmentManifest is { } reference)
        {
            VerifyDependency(reference.ResearchRootRelativePath, reference.Sha256);
            assessments = CompanyNewsAssessmentManifestStore.ReadVerified(root, reference.ResearchRootRelativePath, reference.Sha256);
            foreach (var dependency in assessments.Dependencies) VerifyDependency(dependency.Path, dependency.Sha256);
            ValidateAssessmentArchiveBindings(manifest, assessments);
        }
        var ordered = dependencies.Values.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        var graph = HistoricalDiagnosticNewsManifestStore.ComputeDependencyGraphSha256(root, ordered);
        return new(manifest, HistoricalEvidenceManifestStore.Hash(manifestBytes), ordered, graph, assessments);
    }

    /// <summary>Proves every issuer measurement addresses exact retained raw text, identifiers and actual clocks.</summary>
    private static void ValidateAssessmentArchiveBindings(HistoricalDiagnosticNewsManifest manifest, CompanyNewsAssessmentManifest assessments)
    {
        var rawInputs = CompanyNewsAssessmentBuilder.ReadRawRevisions(manifest);
        var facts = manifest.Revisions.Select(revision => (revision,
            fact: manifest.Archives[revision.ArchiveIndex].Evidence.Facts.Single(item => item.FactId == revision.FactId)))
            .GroupBy(item => (item.revision.Provider, item.fact.SourceRecordId, item.fact.ContentSha256))
            .ToDictionary(group => group.Key, group => group.ToArray());
        foreach (var row in assessments.Rows)
        {
            var source = row.Source;
            if (!facts.TryGetValue((source.Revision.Provider, source.Revision.ProviderArticleId, source.RawRevisionContentSha256), out var matches))
                throw new InvalidDataException("Company assessment does not reference a frozen diagnostic news revision.");
            var match = matches.FirstOrDefault(item => item.fact.FactId == source.Revision.RevisionId);
            if (match.fact is null) throw new InvalidDataException("Company assessment revision ID differs from retained news.");
            var expected = rawInputs[(match.revision.ArchiveIndex, match.fact.FactId)];
            if (source.Revision != expected || row.Assessment.Revision != expected ||
                source.ActualReceivedAtUtc != match.fact.ActualReceivedAtUtc || source.PublishedAtUtc != match.fact.PublishedAtUtc ||
                source.ProviderUpdatedAtUtc != match.fact.UpdatedAtUtc || source.AssumedAvailableAtUtc != match.revision.AssumedAvailableAtUtc)
                throw new InvalidDataException("Company assessment text or source clocks differ from the exact archived revision.");
        }
    }
}
