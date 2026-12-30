using System.Collections.Immutable;
using System.Text.Json;
using TradingFlow.Data.Evidence.Sentiment;

namespace TradingFlow.Data.Evidence.Historical;

public sealed record HistoricalDiagnosticNewsPublication(string Id, string Path, string Sha256);

/// <summary>Content-addressed immutable package publication; original archives are never written or expired.</summary>
public static class HistoricalDiagnosticNewsManifestStore
{
    /// <summary>Writes a new package only; identical existing bytes are reusable and changed bytes never overwrite them.</summary>
    public static HistoricalDiagnosticNewsPublication PublishExclusive(string publicationRoot, HistoricalDiagnosticNewsManifest manifest)
    {
        Validate(manifest);
        HistoricalDiagnosticNewsManifestBuilder.VerifySemantics(manifest.ResearchRoot, manifest.QuerySemantics);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, HistoricalEvidenceManifestStore.JsonOptions);
        var hash = HistoricalEvidenceManifestStore.Hash(bytes);
        var directory = Path.Combine(publicationRoot, hash);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "manifest.json");
        if (File.Exists(path))
        {
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) throw new InvalidDataException("Published diagnostic identity has different bytes.");
            return new(hash, path, hash);
        }
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        stream.Write(bytes);
        stream.Flush(true);
        return new(hash, path, hash);
    }

    /// <summary>Hashes the dependencies in one fixed order of their paths.</summary>
    internal static string ComputeDependencyGraphSha256(string root, IEnumerable<HistoricalDiagnosticNewsDependency> dependencies) =>
        HistoricalEvidenceManifestStore.Hash(JsonSerializer.SerializeToUtf8Bytes(dependencies.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .Select(item => new { Path = Path.GetRelativePath(root, item.Path).Replace('\\', '/'), item.Sha256 })));

    /// <summary>Validates policy, actual receipts, complete query derivation, and derived assumed clocks before admission.</summary>
    internal static void Validate(HistoricalDiagnosticNewsManifest manifest)
    {
        if (manifest.SchemaVersion != HistoricalDiagnosticNewsManifest.CurrentSchema || !Path.IsPathFullyQualified(manifest.ResearchRoot) || manifest.Archives.IsDefaultOrEmpty ||
            manifest.QueryCoverage.IsDefault || manifest.Revisions.IsDefault || manifest.SelectedSymbols.IsDefault ||
            manifest.PolicyId != HistoricalReconstructionPolicy.ConservativeV1.ContractId ||
            manifest.PolicySha256 != HistoricalEvidenceResolver.PolicySha256(HistoricalReconstructionPolicy.ConservativeV1))
            throw new InvalidDataException("Diagnostic package requires its exact schema, frozen policy and initialized evidence.");
        HistoricalEvidenceManifestStore.RequireUtc(manifest.BuiltAtUtc);
        ValidateSourceCompleteness(manifest);
        foreach (var archive in manifest.Archives)
        {
            HistoricalEvidenceManifestStore.Validate(archive.Evidence);
            if (archive.Evidence.BuiltAtUtc > manifest.BuiltAtUtc) throw new InvalidDataException("Diagnostic package precedes a bound archive.");
        }
        RequireSame(manifest.Revisions, HistoricalDiagnosticNewsManifestBuilder.BuildRevisions(manifest.Archives), "revision availability");
        RequireSame(manifest.QueryCoverage, HistoricalDiagnosticNewsManifestBuilder.BuildCoverage(manifest.Archives, manifest.QuerySemantics), "query coverage");
    }

    /// <summary>Rederives complete scoped articles and captured sessions from retained receipts, so omissions or edited calendar opens cannot certify no news.</summary>
    private static void ValidateSourceCompleteness(HistoricalDiagnosticNewsManifest manifest)
    {
        var originals = manifest.Archives.Select(archive => HistoricalEvidenceManifestBuilder.BuildFromReceiptPaths(
            archive.Evidence.CollectionRoot, archive.Evidence.Observations.Select(source => source.ReceiptRelativePath),
            archive.Evidence.BuiltAtUtc)).ToArray();
        var scoped = HistoricalDiagnosticNewsManifestBuilder.ScopeArticles(originals, manifest.SelectedSymbols).ToArray();
        for (var index = 0; index < scoped.Length; index++)
        {
            var supplied = manifest.Archives[index].Evidence;
            var expected = scoped[index];
            RequireSame(supplied.Observations, expected.Observations, "complete raw observation set");
            RequireSame(supplied.Facts, expected.Facts, "complete selected revision set");
            RequireSame(supplied.Sessions, expected.Sessions, "captured exchange sessions");
            if (supplied.CalendarObservationId != expected.CalendarObservationId)
                throw new InvalidDataException("Diagnostic calendar observation differs from its captured source.");
        }
    }

    /// <summary>Compares exact serialized derived values so a hand-edited passed flag cannot certify evidence.</summary>
    private static void RequireSame<T>(ImmutableArray<T> supplied, ImmutableArray<T> derived, string description)
    {
        if (!JsonSerializer.SerializeToUtf8Bytes(supplied, HistoricalEvidenceManifestStore.JsonOptions).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(derived, HistoricalEvidenceManifestStore.JsonOptions)))
            throw new InvalidDataException("Diagnostic " + description + " differs from its retained source derivation.");
    }
}
