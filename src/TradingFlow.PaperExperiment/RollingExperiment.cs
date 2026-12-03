using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TradingFlow.PaperExperiment;

// A pinned mandate extends the already-reviewed cohort; it cannot replace its receipt, account or state.
internal sealed record RollingMandate(string Version, string InitialReviewPath, string InitialReviewSha256,
    string DecisionsDirectory, string StateDirectory, string PythonExecutable, string PythonExecutableSha256,
    decimal CostReserveBps = 10m);

internal sealed record PreparedRollingRun(RollingMandate Mandate, string MandateSha256, PreparedRun InitialRun,
    string FrozenRuleSha256, string? FrozenRuleJson = null, byte[]? InitialDecisionBytes = null)
{
    internal string KeyId => InitialRun.KeyId;
    internal string SecretKey => InitialRun.SecretKey;
}

internal static class RollingReview
{
    internal static PreparedRollingRun Load(string path, string expectedSha)
    {
        var bytes = RunReview.ReadPinned(path, expectedSha);
        var mandate = JsonSerializer.Deserialize<RollingMandate>(bytes)
            ?? throw new InvalidDataException("Empty rolling mandate.");
        if (mandate.Version != "sector-five-rolling-v1" || mandate.CostReserveBps != 10m ||
            !Path.IsPathFullyQualified(mandate.DecisionsDirectory) ||
            !Path.IsPathFullyQualified(mandate.StateDirectory) ||
            !Path.IsPathFullyQualified(mandate.PythonExecutable) ||
            !Regex.IsMatch(mandate.PythonExecutableSha256, "^[a-fA-F0-9]{64}$"))
            throw new InvalidDataException("Rolling mandate paths, version, cost reserve or pinned Python are invalid.");
        var reviewBytes = RunReview.ReadPinned(mandate.InitialReviewPath, mandate.InitialReviewSha256);
        var initialReview = JsonSerializer.Deserialize<ReviewFile>(reviewBytes)
            ?? throw new InvalidDataException("Empty initial review.");
        if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(initialReview.DecisionPath)),
                Path.GetFullPath(mandate.DecisionsDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Rolling decisions directory must be anchored to the original reviewed publication.");
        byte[] initialBytes;
        var localInitial = Path.Combine(Path.GetDirectoryName(path)!, "initial-decision.json");
        try { initialBytes = RunReview.ReadPinned(localInitial, initialReview.DecisionFileSha256); }
        catch (IOException)
        {
            // This immutable local copy is authenticated by the unchanged original review, not by a new trust root.
            initialBytes = RunReview.ReadPinned(initialReview.DecisionPath, initialReview.DecisionFileSha256);
        }
        using var document = JsonDocument.Parse(initialBytes);
        if (initialReview.DecisionHash != document.RootElement.GetProperty("sha256").GetString())
            throw new InvalidDataException("Initial decision identity differs from its pinned review.");
        var decision = document.RootElement.GetProperty("decision");
        var rule = decision.GetProperty("rule");
        if (rule.GetProperty("version").GetString() != "sector-five-v1" ||
            rule.GetProperty("holding_sessions").GetInt32() != 10 || rule.GetProperty("max_names").GetInt32() != 5)
            throw new InvalidDataException("Initial model is not the frozen ten-session sector-five rule.");
        var run = RunReview.Load(mandate.InitialReviewPath, mandate.InitialReviewSha256, initialBytes);
        if (Path.GetFullPath(mandate.StateDirectory).Equals(Path.GetFullPath(run.Spec.StateDirectory), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Rolling coordination must use its own directory, preserving initial state.");
        return new PreparedRollingRun(mandate, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), run, "", rule.GetRawText(), initialBytes);
    }

    // Use Python's own JSON number/unicode semantics, not a superficially similar .NET serializer.
    // -I isolates user modules/environment, -S disables site startup; neither script nor source paths are executable input.
    internal static (string Payload, string? Rule) CanonicalHashes(RollingMandate mandate, byte[] envelope, string member)
    {
        if (member is not ("decision" or "publication")) throw new ArgumentOutOfRangeException(nameof(member));
        if (!RunReview.ShaMatches(File.ReadAllBytes(mandate.PythonExecutable), mandate.PythonExecutableSha256))
            throw new InvalidDataException("Pinned canonical verifier executable changed.");
        const string script = "import sys,json,hashlib\ndef pairs(p):\n d={}\n for k,v in p:\n  if k in d: raise ValueError('duplicate JSON key')\n  d[k]=v\n return d\ndef bad(x): raise ValueError('nonfinite JSON')\nv=json.load(sys.stdin,object_pairs_hook=pairs,parse_constant=bad)[sys.argv[1]]\ndef h(x): return hashlib.sha256(json.dumps(x,sort_keys=True,separators=(',',':'),allow_nan=False).encode('utf-8')).hexdigest()\nprint(h(v))\nprint(h(v['rule']) if 'rule' in v else '-')";
        var info = new ProcessStartInfo(mandate.PythonExecutable)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, StandardInputEncoding = new UTF8Encoding(false)
        };
        // Redirected input on Windows otherwise inherits the ANSI code page, corrupting non-ASCII headline evidence.
        info.ArgumentList.Add("-I"); info.ArgumentList.Add("-S"); info.ArgumentList.Add("-X"); info.ArgumentList.Add("utf8");
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(script); info.ArgumentList.Add(member);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Canonical verifier could not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(Encoding.UTF8.GetString(envelope));
        process.StandardInput.Close();
        if (!process.WaitForExit(15000)) { process.Kill(true); throw new InvalidDataException("Canonical verifier timed out."); }
        var lines = output.GetAwaiter().GetResult().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        _ = error.GetAwaiter().GetResult();
        if (process.ExitCode != 0 || lines.Length != 2 || !Regex.IsMatch(lines[0], "^[0-9a-f]{64}$") ||
            (lines[1] != "-" && !Regex.IsMatch(lines[1], "^[0-9a-f]{64}$")))
            throw new InvalidDataException("Canonical JSON verification failed.");
        return (lines[0], lines[1] == "-" ? null : lines[1]);
    }
}

internal sealed class RollingCycle
{
    public required DateTimeOffset Entry { get; init; }
    public required DateTimeOffset Exit { get; init; }
    public RunSpec? Spec { get; init; }
    public string? StateFilePath => Spec is null ? null : Path.Combine(Spec.StateDirectory, $"state-{PaperStateStore.Digest(Spec.DecisionHash)}.json");
    public string? CompletionFilePath => Spec is null ? null : Path.Combine(Spec.StateDirectory, $"completed-{Spec.DecisionHash.ToLowerInvariant()}.json");
    public string? DecisionPath { get; init; }
    public string? DecisionFileSha256 { get; init; }
    public string? PublicationPath { get; init; }
    public string? PublicationFileSha256 { get; init; }
    public DateTimeOffset? ObservedAtUtc { get; init; }
    public string Status { get; set; } = "active";
    public decimal? EntryFillUsd { get; set; }
    public decimal? ExitFillUsd { get; set; }
    public decimal? CostReserveUsd { get; set; }
    public decimal? CashAfterUsd { get; set; }
}

internal sealed class RollingState
{
    public required string MandateSha256 { get; init; }
    public decimal InitialSleeveUsd { get; init; } = 10000m;
    public decimal CashUsd { get; set; } = 10000m;
    public List<RollingCycle> Cycles { get; init; } = [];
}

internal sealed class RollingStateStore
{
    private readonly string path;
    internal RollingStateStore(string directory) { Directory.CreateDirectory(directory); path = Path.Combine(directory, "rolling-manifest.json"); }
    internal FileStream AcquireLock() => new(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    internal RollingState Load(PreparedRollingRun run)
    {
        if (!File.Exists(path))
        {
            if (File.Exists(path + ".new") || Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "rolling-manifest.json.*.checkpoint").Any() ||
                Directory.Exists(Path.Combine(run.Mandate.StateDirectory, "cycles")) ||
                Directory.Exists(Path.Combine(run.Mandate.StateDirectory, "adopted-receipts")))
                throw new InvalidDataException("Rolling history is missing while durable evidence exists; the sleeve may not be reset.");
            return new RollingState { MandateSha256 = run.MandateSha256, Cycles = [new RollingCycle
                { Entry = run.InitialRun.Spec.Entry, Exit = run.InitialRun.Spec.Exit, Spec = run.InitialRun.Spec }] };
        }
        return JsonSerializer.Deserialize<RollingState>(File.ReadAllBytes(path), PaperStateStore.JsonOptions)
            ?? throw new InvalidDataException("Empty rolling state.");
    }

    internal void Save(RollingState state)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, PaperStateStore.JsonOptions);
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return;
        Write(path + $".{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfffffffZ}-{Guid.NewGuid():N}.checkpoint", bytes, FileMode.CreateNew);
        Write(path + ".new", bytes, FileMode.Create);
        File.Move(path + ".new", path, true);
    }

    internal static void Write(string path, byte[] bytes, FileMode mode)
    {
        using var stream = new FileStream(path, mode, FileAccess.Write, FileShare.Read);
        stream.Write(bytes); stream.Flush(true);
    }
}

internal sealed class RollingExperimentRunner(PaperExperimentRunner runner)
{
    internal RunSpec? ActiveSpec { get; private set; }

    internal async Task<CycleResult> RunOnceAsync(PreparedRollingRun run, bool execute, CancellationToken ct = default)
    {
        var store = new RollingStateStore(run.Mandate.StateDirectory);
        using var lease = store.AcquireLock();
        runner.BindCoordinationEvidence(Path.Combine(run.Mandate.StateDirectory, "coordinator-receipts"));
        var state = store.Load(run);
        ValidateState(run, state);
        if (execute) store.Save(state);

        // Always reconcile the owned cohort first. New publication failure, missing input and missed windows cannot gate exits.
        var current = state.Cycles.Last();
        ActiveSpec = current.Status == "active" ? current.Spec : null;
        if (current.Status == "active")
        {
            var mayEnter = runner.UtcNow >= current.Entry && runner.UtcNow < current.Entry.AddMinutes(5);
            if (state.Cycles.Count > 1) ValidateAdoptedBinding(run, current, mayEnter);
            else if (mayEnter && execute && run.InitialDecisionBytes is not null) _ = ExpectedRuleSha256(run);
            var result = await runner.RunOnceAsync(current.Spec!, execute, ct);
            if (!execute || result.Status != "completed") return Decorate(result, state, current);
            AccountCompletion(current, state, run.Mandate.CostReserveBps);
            store.Save(state);
            ActiveSpec = null;
            runner.BindCoordinationEvidence(Path.Combine(run.Mandate.StateDirectory, "coordinator-receipts"));
        }
        if (!execute) return Result("rolling_preview", "Read-only rolling history is flat; no future receipt was adopted.", state);

        // Advance absent/missed/no-signal intervals on the same calendar lattice. Never buy stale cohorts to catch up.
        for (var skipped = 0; skipped < 100; skipped++)
        {
            ct.ThrowIfCancellationRequested();
            current = state.Cycles.Last();
            var entry = current.Exit;
            if (runner.UtcNow >= entry.AddMinutes(5))
            {
                var exit = await runner.SessionOffsetAsync(entry, 10, ct);
                state.Cycles.Add(new RollingCycle { Entry = entry, Exit = exit, Status = "missed_entry", CashAfterUsd = state.CashUsd });
                store.Save(state);
                continue;
            }
            var receipt = FindReceipt(run, entry);
            if (receipt is null) return Result("awaiting_publication", $"No completed frozen receipt for next entry {entry:O}; sleeve stays in cash.", state);
            var expectedExit = await runner.SessionOffsetAsync(entry, 10, ct);
            if (receipt.Exit != expectedExit) throw new InvalidDataException("Future receipt exit is not exactly ten contiguous exchange sessions after entry.");
            var preceding = await runner.PreviousSessionAsync(entry, ct);
            if (receipt.DecisionSession != preceding.Date || receipt.Cutoff != preceding.CloseUtc)
                throw new InvalidDataException("Future receipt decision and cutoff are not the session immediately preceding entry.");
            // Initial and preceding boundaries are independently anchored to the real exchange calendar.
            if (await runner.SessionOffsetAsync(current.Entry, 10, ct) != entry)
                throw new InvalidDataException("Previous entry and exit do not form the frozen ten-session cadence.");
            if (receipt.Symbols.Length == 0)
            {
                if (runner.UtcNow < entry) return Result("awaiting_cash_cycle", $"Frozen no-signal receipt for {entry:O}; cash interval begins at its scheduled open.", state);
                var empty = Adopt(run, receipt, entry, expectedExit, null);
                empty.Status = "no_signal"; empty.CashAfterUsd = state.CashUsd;
                state.Cycles.Add(empty); store.Save(state);
                return Result("no_signal", $"Frozen sector list is empty; sleeve remains cash until {expectedExit:O}.", state);
            }
            var account = await runner.ReadAccountAsync(ct);
            if (!string.Equals(account.Id, run.InitialRun.Spec.ExpectedAccountId, StringComparison.OrdinalIgnoreCase) ||
                account.Status != "ACTIVE" || account.AccountBlocked || account.TradingBlocked || account.TradeSuspended)
                throw new InvalidOperationException("Rolling paper account binding or restrictions failed.");
            var available = Math.Min(state.CashUsd, Math.Min(account.Cash, Math.Min(account.BuyingPower, account.NonMarginableBuyingPower)));
            var perName = Allocation(available, receipt.Symbols.Length, run.Mandate.CostReserveBps);
            if (perName < 1m) return Result("insufficient_sleeve_cash", "Conservative sleeve cash cannot fund the selected names; no deposit or budget reset is allowed.", state);
            var cycleDirectory = Path.Combine(run.Mandate.StateDirectory, "cycles", $"{entry:yyyyMMdd}-{receipt.Hash[..12]}");
            var spec = new RunSpec(receipt.Hash, entry, expectedExit, receipt.Symbols, perName,
                run.InitialRun.Spec.ExpectedAccountId, cycleDirectory);
            var next = Adopt(run, receipt, entry, expectedExit, spec);
            state.Cycles.Add(next); store.Save(state); // durable identity and budget before any broker submission
            ActiveSpec = spec;
            return Decorate(await runner.RunOnceAsync(spec, true, ct), state, next);
        }
        return Result("advancing_missed_intervals", "Missed calendar intervals recorded; next invocation continues without catch-up buys.", state);
    }

    internal static decimal Allocation(decimal cash, int count, decimal reserveBps) => count <= 0 ? 0 :
        Math.Max(0, Math.Min(2000m, decimal.Floor(cash / (count * (1m + reserveBps / 10000m)) * 100m) / 100m));

    // Each completed cohort is debited exactly once. Unfilled allocations stay cash; losses reduce the next cohort.
    // The 10bp turnover reserve is a conservative model charge, not a claim that the broker reported fees.
    private static void AccountCompletion(RollingCycle cycle, RollingState state, decimal reserveBps)
    {
        var spec = cycle.Spec!;
        var saved = new PaperStateStore(spec).Load(spec);
        if (!saved.Completed) throw new InvalidDataException("Cannot fund a new cohort before prior durable completion.");
        var buy = saved.Orders.Where(o => o.Intent.Side == "buy").Sum(FillUsd);
        var sell = saved.Orders.Where(o => o.Intent.Side == "sell").Sum(FillUsd);
        if (saved.Orders.Any(o => o.SubmissionAttempted && (o.Observation is null || o.Observation.Status is not ("filled" or "canceled" or "expired" or "rejected"))) ||
            spec.Symbols.Any(s => saved.Orders.Where(o => o.Intent.Symbol == s).Sum(o => (o.Intent.Side == "buy" ? 1 : -1) * (o.Observation?.FilledQuantity ?? 0)) != 0))
            throw new InvalidDataException("Prior sleeve orders are not terminal and flat.");
        var reserve = (buy + sell) * reserveBps / 10000m;
        cycle.EntryFillUsd = buy; cycle.ExitFillUsd = sell; cycle.CostReserveUsd = reserve;
        state.CashUsd += sell - buy - reserve;
        cycle.CashAfterUsd = state.CashUsd; cycle.Status = "completed";
    }

    private static decimal FillUsd(OrderState order)
    {
        var observed = order.Observation;
        if (observed is null || observed.FilledQuantity == 0) return 0;
        if (observed.FilledQuantity < 0 || observed.FilledAveragePrice is not > 0) throw new InvalidDataException("Actual fill cost is unavailable.");
        return observed.FilledQuantity * observed.FilledAveragePrice.Value;
    }

    private sealed record FrozenReceipt(string Path, byte[] Bytes, string FileSha, string Hash, DateTimeOffset Exit,
        DateOnly DecisionSession, DateTimeOffset Cutoff,
        string[] Symbols, string PublicationPath, byte[] PublicationBytes, string PublicationFileSha);

    private FrozenReceipt? FindReceipt(PreparedRollingRun run, DateTimeOffset expectedEntry)
    {
        if (!Directory.Exists(run.Mandate.DecisionsDirectory)) return null;
        var candidates = new List<(string Path, byte[] Bytes)>();
        foreach (var path in Directory.EnumerateFiles(run.Mandate.DecisionsDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            // Ignore staged names, but malformed completed dated receipts fail closed for new buys.
            if (!Regex.IsMatch(Path.GetFileName(path), "^\\d{4}-\\d{2}-\\d{2}\\.json$")) continue;
            var bytes = File.ReadAllBytes(path);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.GetProperty("decision").GetProperty("entry").GetDateTimeOffset() == expectedEntry)
                candidates.Add((path, bytes));
        }
        if (candidates.Count > 1) throw new InvalidDataException("Multiple frozen receipts target one rolling entry; no choice is permitted.");
        if (candidates.Count == 0) return null;
        var candidate = candidates.Single();
        using var document = JsonDocument.Parse(candidate.Bytes);
        var root = document.RootElement;
        var decision = root.GetProperty("decision");
        var expectedRuleSha = ExpectedRuleSha256(run);
        var hashes = RollingReview.CanonicalHashes(run.Mandate, candidate.Bytes, "decision");
        var hash = root.GetProperty("sha256").GetString() ?? "";
        if (hashes.Payload != hash || hashes.Rule != expectedRuleSha)
            throw new InvalidDataException("Future receipt payload, frozen model or selection rule changed.");
        var entry = decision.GetProperty("entry").GetDateTimeOffset();
        var published = decision.GetProperty("published_at_utc").GetDateTimeOffset();
        var cutoff = decision.GetProperty("cutoff").GetDateTimeOffset();
        var session = decision.GetProperty("decision_session").GetString();
        if (session != Path.GetFileNameWithoutExtension(candidate.Path) || cutoff >= published || published >= entry || published > runner.UtcNow || entry != expectedEntry ||
            !DateOnly.TryParseExact(session, "yyyy-MM-dd", out var decisionDay) ||
            !Regex.IsMatch(decision.GetProperty("source_manifest_sha256").GetString() ?? "", "^[0-9a-f]{64}$"))
            throw new InvalidDataException("Future receipt was not frozen after its cutoff and before its intended entry.");
        var publicationPath = Path.Combine(Directory.GetParent(run.Mandate.DecisionsDirectory)!.FullName, "publications", Path.GetFileName(candidate.Path));
        if (!File.Exists(publicationPath)) return null; // incomplete two-file publication is retryable
        var publicationBytes = File.ReadAllBytes(publicationPath);
        using var publicationDoc = JsonDocument.Parse(publicationBytes);
        var publication = publicationDoc.RootElement.GetProperty("publication");
        var publicationHash = RollingReview.CanonicalHashes(run.Mandate, publicationBytes, "publication").Payload;
        var fileSha = Convert.ToHexString(SHA256.HashData(candidate.Bytes)).ToLowerInvariant();
        var committed = publication.GetProperty("published_at_utc").GetDateTimeOffset();
        if (publicationHash != publicationDoc.RootElement.GetProperty("sha256").GetString() ||
            publication.GetProperty("schema").GetString() != "market_predictor.research_lane.shortlist_publication.v1" ||
            publication.GetProperty("decision_session").GetString() != session ||
            publication.GetProperty("decision_path").GetString() != $"decisions/{session}.json" ||
            publication.GetProperty("decision_sha256").GetString() != hash ||
            publication.GetProperty("decision_file_sha256").GetString() != fileSha ||
            publication.GetProperty("rule_sha256").GetString() != expectedRuleSha ||
            publication.GetProperty("source_manifest_sha256").GetString() != decision.GetProperty("source_manifest_sha256").GetString() ||
            publication.GetProperty("entry").GetDateTimeOffset() != entry || committed < published || committed >= entry || committed > runner.UtcNow)
            throw new InvalidDataException("Future publication journal does not attest the exact frozen decision before entry.");
        var picks = decision.GetProperty("picks");
        var identities = decision.GetProperty("lists").GetProperty("sector").EnumerateArray().Select(x => x.GetString()!).ToArray();
        var symbols = identities.Select(id => picks.GetProperty(id).GetProperty("ticker").GetString() ?? "").ToArray();
        if (identities.Length > 5 || identities.Distinct(StringComparer.Ordinal).Count() != identities.Length ||
            symbols.Distinct(StringComparer.Ordinal).Count() != symbols.Length ||
            symbols.Any(s => !Regex.IsMatch(s, "^[A-Z][A-Z0-9.-]{0,9}$")) ||
            identities.Any(id => picks.GetProperty(id).GetProperty("sector_excess").GetDecimal() <= 0))
            throw new InvalidDataException("Future sector list is malformed or contains a nonleading sector.");
        return new FrozenReceipt(candidate.Path, candidate.Bytes, fileSha, hash, decision.GetProperty("exit").GetDateTimeOffset(), decisionDay, cutoff,
            symbols, publicationPath, publicationBytes, Convert.ToHexString(SHA256.HashData(publicationBytes)).ToLowerInvariant());
    }

    private static string ExpectedRuleSha256(PreparedRollingRun run)
    {
        if (run.InitialDecisionBytes is null) return run.FrozenRuleSha256; // synthetic isolated test fixtures
        var initial = RollingReview.CanonicalHashes(run.Mandate, run.InitialDecisionBytes, "decision");
        if (initial.Payload != run.InitialRun.Spec.DecisionHash || initial.Rule is null)
            throw new InvalidDataException("Initial canonical decision differs from its independently pinned original bytes.");
        return initial.Rule;
    }

    // Local immutable snapshots bind every saved intent to the receipt even across restarts. These byte/shape
    // checks need no Python or upstream files, so an unavailable future verifier cannot strand held shares.
    // Canonical verification is additionally mandatory whenever the cohort could still submit a buy.
    private static void ValidateAdoptedBinding(PreparedRollingRun run, RollingCycle cycle, bool canonical)
    {
        var spec = cycle.Spec!;
        var snapshots = Path.Combine(run.Mandate.StateDirectory, "adopted-receipts");
        var expectedDecisionPath = Path.Combine(snapshots, spec.DecisionHash + ".decision.json");
        var expectedPublicationPath = Path.Combine(snapshots, spec.DecisionHash + ".publication.json");
        if (!string.Equals(cycle.DecisionPath, expectedDecisionPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(cycle.PublicationPath, expectedPublicationPath, StringComparison.OrdinalIgnoreCase) ||
            cycle.DecisionFileSha256 is null || cycle.PublicationFileSha256 is null)
            throw new InvalidDataException("Saved cohort is detached from its immutable adopted receipt.");
        var bytes = RunReview.ReadPinned(expectedDecisionPath, cycle.DecisionFileSha256);
        var publicationBytes = RunReview.ReadPinned(expectedPublicationPath, cycle.PublicationFileSha256);
        using var document = JsonDocument.Parse(bytes);
        using var publicationDocument = JsonDocument.Parse(publicationBytes);
        var root = document.RootElement;
        var decision = root.GetProperty("decision");
        var publication = publicationDocument.RootElement.GetProperty("publication");
        using var frozenRule = run.FrozenRuleJson is null ? null : JsonDocument.Parse(run.FrozenRuleJson);
        var picks = decision.GetProperty("picks");
        var symbols = decision.GetProperty("lists").GetProperty("sector").EnumerateArray()
            .Select(id => picks.GetProperty(id.GetString()!).GetProperty("ticker").GetString()!).ToArray();
        var session = decision.GetProperty("decision_session").GetString();
        if (root.GetProperty("sha256").GetString() != spec.DecisionHash ||
            decision.GetProperty("entry").GetDateTimeOffset() != spec.Entry || decision.GetProperty("exit").GetDateTimeOffset() != spec.Exit ||
            !symbols.SequenceEqual(spec.Symbols, StringComparer.Ordinal) ||
            publication.GetProperty("decision_sha256").GetString() != spec.DecisionHash ||
            publication.GetProperty("decision_file_sha256").GetString() != cycle.DecisionFileSha256 ||
            publication.GetProperty("decision_path").GetString() != $"decisions/{session}.json" ||
            publication.GetProperty("entry").GetDateTimeOffset() != spec.Entry ||
            publication.GetProperty("published_at_utc").GetDateTimeOffset() >= spec.Entry ||
            (frozenRule is not null && !JsonElement.DeepEquals(decision.GetProperty("rule"), frozenRule.RootElement)))
            throw new InvalidDataException("Saved symbols, receipt hash, rule or dates differ from the adopted frozen cohort.");
        if (!canonical) return;
        var expectedRuleSha = ExpectedRuleSha256(run);
        var hashes = RollingReview.CanonicalHashes(run.Mandate, bytes, "decision");
        var publicationHash = RollingReview.CanonicalHashes(run.Mandate, publicationBytes, "publication").Payload;
        if (hashes.Payload != spec.DecisionHash || hashes.Rule != expectedRuleSha ||
            publicationHash != publicationDocument.RootElement.GetProperty("sha256").GetString() ||
            publication.GetProperty("rule_sha256").GetString() != expectedRuleSha)
            throw new InvalidDataException("Saved cohort canonical decision/publication authentication failed before entry.");
    }

    private RollingCycle Adopt(PreparedRollingRun run, FrozenReceipt receipt, DateTimeOffset entry, DateTimeOffset exit, RunSpec? spec)
    {
        var snapshots = Path.Combine(run.Mandate.StateDirectory, "adopted-receipts");
        Directory.CreateDirectory(snapshots);
        var decision = Path.Combine(snapshots, receipt.Hash + ".decision.json");
        var publication = Path.Combine(snapshots, receipt.Hash + ".publication.json");
        WriteImmutable(decision, receipt.Bytes, receipt.FileSha);
        WriteImmutable(publication, receipt.PublicationBytes, receipt.PublicationFileSha);
        return new RollingCycle { Entry = entry, Exit = exit, Spec = spec, DecisionPath = decision,
            DecisionFileSha256 = receipt.FileSha, PublicationPath = publication,
            PublicationFileSha256 = receipt.PublicationFileSha, ObservedAtUtc = runner.UtcNow };
    }

    private static void WriteImmutable(string path, byte[] bytes, string sha)
    {
        if (File.Exists(path)) { _ = RunReview.ReadPinned(path, sha); return; }
        var temporary = path + ".new";
        RollingStateStore.Write(temporary, bytes, FileMode.Create);
        File.Move(temporary, path, false);
    }

    private static void ValidateState(PreparedRollingRun run, RollingState state)
    {
        if (state.MandateSha256 != run.MandateSha256 || state.InitialSleeveUsd != 10000m || state.Cycles.Count == 0 ||
            JsonSerializer.Serialize(state.Cycles[0].Spec) != JsonSerializer.Serialize(run.InitialRun.Spec))
            throw new InvalidDataException("Rolling history does not match the pinned original run and single $10,000 sleeve.");
        var cash = 10000m;
        for (var i = 0; i < state.Cycles.Count; i++)
        {
            var cycle = state.Cycles[i];
            if (cycle.Entry >= cycle.Exit || (i > 0 && cycle.Entry != state.Cycles[i - 1].Exit) ||
                (cycle.Status == "active" && (cycle.Spec is null || i != state.Cycles.Count - 1)))
                throw new InvalidDataException("Rolling cycle chain or active ownership is corrupt.");
            if (cycle.Spec is { } spec && (spec.Entry != cycle.Entry || spec.Exit != cycle.Exit ||
                spec.ExpectedAccountId != run.InitialRun.Spec.ExpectedAccountId || spec.PerSymbolUsd <= 0 || spec.PerSymbolUsd > 2000m ||
                (i > 0 && (!Path.GetFullPath(spec.StateDirectory).StartsWith(Path.GetFullPath(Path.Combine(run.Mandate.StateDirectory, "cycles")) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    spec.PerSymbolUsd * spec.Symbols.Count * (1m + run.Mandate.CostReserveBps / 10000m) > cash))))
                throw new InvalidDataException("Saved cohort widens its bound account, state location or available sleeve cash.");
            switch (cycle.Status)
            {
                case "completed":
                    if (cycle.Spec is null || cycle.EntryFillUsd is not >= 0 || cycle.ExitFillUsd is not >= 0 ||
                        cycle.CostReserveUsd != (cycle.EntryFillUsd + cycle.ExitFillUsd) * run.Mandate.CostReserveBps / 10000m)
                        throw new InvalidDataException("Rolling fill ledger is incomplete.");
                    cash += cycle.ExitFillUsd!.Value - cycle.EntryFillUsd!.Value - cycle.CostReserveUsd!.Value;
                    if (cycle.CashAfterUsd != cash) throw new InvalidDataException("Rolling sleeve cash history was reset or changed.");
                    break;
                case "missed_entry": case "no_signal":
                    if (cycle.Spec is not null || cycle.CashAfterUsd != cash) throw new InvalidDataException("Cash-only cycle changed the sleeve.");
                    break;
                case "active": break;
                default: throw new InvalidDataException("Unknown rolling cycle status.");
            }
        }
        if (cash != state.CashUsd) throw new InvalidDataException("Rolling cash total differs from actual fill ledger and cost reserves.");
    }

    private CycleResult Result(string status, string message, RollingState state) =>
        Decorate(new CycleResult(status, message, runner.UtcNow, []), state, state.Cycles.Last());
    private static CycleResult Decorate(CycleResult result, RollingState state, RollingCycle cycle) => result with
    {
        Message = result.Message + $" Rolling sleeve: ${state.CashUsd:0.00} cash at last completed cohort; ${((cycle.Status == "active" ? cycle.Spec?.PerSymbolUsd * cycle.Spec?.Symbols.Count : 0) ?? 0):0.00} active allocation reserved; initial $10,000 once; cycle {state.Cycles.Count}; entry {cycle.Entry:O}, exit {cycle.Exit:O}; max $2,000/name. 10bp turnover reserve is modeled, broker fees/operating costs are not supplied by order API. External deposits never increase sleeve ledger."
    };
}
