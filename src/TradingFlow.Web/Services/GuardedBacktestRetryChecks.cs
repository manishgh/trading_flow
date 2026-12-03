using System.Diagnostics;
using System.Globalization;
using TradingFlow.Application.Jobs;
using TradingFlow.Backtesting;
using TradingFlow.Data.Evidence;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Jobs;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Web.Services;

/// <summary>Verifies the old local worker is gone at launch and again before replacing its durable ownership.</summary>
public static class GuardedBacktestRetryChecks
{
    /// <summary>Refuses a live or unverifiable previous process before any change to the queue.</summary>
    public static int RequireExpiredJob(GuardedBacktestRetryAuthorization authorization, PersistedJob? job,
        DateTimeOffset now, Func<int, bool>? isAlive = null)
    {
        var prior = authorization.PriorLease;
        if (job is null || job.Id != authorization.JobId || job.JobType != "backtest" || job.Status != "running" ||
            job.CancellationRequestedAtUtc is not null || job.FinishedAt is not null || job.ResultReference is not null ||
            job.LeaseToken != prior.Token || job.AttemptCount != prior.AttemptCount ||
            job.LeaseOwner != prior.Owner || job.LeaseExpiresAtUtcTicks != prior.ExpiresAtUtcTicks ||
            job.LeaseExpiresAtUtc is not { } expiration || expiration > now || prior.ExpiresAtUtcTicks > now.UtcTicks ||
            !DurableFileJobRequest.Deserialize(job.RequestJson).GuardedWorkerRequired)
            throw new InvalidDataException("Only the reviewed expired guarded backtest lease with no terminal result can be retried.");

        var owner = prior.Owner.Split(':');
        if (owner.Length != 3 || !owner[0].Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ||
            !Int32.TryParse(owner[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
            pid <= 0 || owner[2] != "guarded-backtest")
            throw new InvalidDataException("The expired lease does not name a verifiable local guarded worker.");
        if ((isAlive ?? IsProcessAlive)(pid))
            throw new InvalidDataException("The previous guarded worker still exists. The same backtest cannot start twice.");
        return pid;
    }

    /// <summary>Proves the held captured inputs and runtime strategies agree with the exact originally selected book.</summary>
    internal static void RequirePreparedBook(PersistedJob job, DurableFileJobRequest files, ResearchWorkerAdmission admission,
        PreparedMarketDataRequest prepared, PreparedMarketDataBinding binding, SimpleYamlReader reader, StrategyArtifactCatalog artifacts)
    {
        var book = prepared.Books.SingleOrDefault(value => value.BookId == job.Id.ToString("N"))
            ?? throw new InvalidDataException("The selected candle request has no book for the original job.");
        var run = reader.ReadBacktestRun(job.ConfigPath);
        RequireFrozenInputs(run, admission, files);
        files.EnsureContains(BacktestRunInputFiles.Resolve(job.ConfigPath, run));
        var comparable = run with { RunName = job.RunName, Strategies = [] };
        if (EvidenceCanonicalJson.ComputeSha256(comparable) != EvidenceCanonicalJson.ComputeSha256(book.Run))
            throw new InvalidDataException("The original prepared book differs from the verified captured run configuration.");
        var validator = new StrategyRunArtifactValidator(reader, artifacts);
        var definitions = run.Strategies.Select(path => validator.ReadAndAuthorizeRuntimeArtifact(path, StrategySelectionMode.Backtest).Definition).ToArray();
        if (definitions.Length == 0 || book.Strategies is null ||
            EvidenceCanonicalJson.ComputeSha256(definitions) != EvidenceCanonicalJson.ComputeSha256(book.Strategies))
            throw new InvalidDataException("The prepared book differs from the original authorized strategy definitions.");
        if (definitions.Any(HistoricalNewsPresenceEvaluation.StrategyUsesNews))
            throw new InvalidDataException("This strategy reads historical news whose exact original selection is not part of this guarded retry.");
        if (admission.ObservationCutoffUtc is not { } cutoff || prepared.EvaluationCutoffUtc > cutoff || binding.Summary.EndUtc > cutoff)
            throw new InvalidDataException("The prepared book does not retain the original reviewed observation cutoff.");
    }

    /// <summary>Limits retry to ranked daily candle replays whose other market inputs are covered by the frozen catalog screen.</summary>
    internal static void RequireFrozenInputs(BacktestRunConfig run, ResearchWorkerAdmission admission, DurableFileJobRequest files)
    {
        if (!run.Mode.Equals("backtest", StringComparison.OrdinalIgnoreCase) || admission.RetrospectiveWishlist is not null ||
            !run.Provider.Equals(EvidenceCatalogMarketDataProvider.ProviderName, StringComparison.OrdinalIgnoreCase) ||
            run.Providers.EvidenceCatalog is null || run.Universe?.RankedMembership is null ||
            run.Screener.Enabled || run.News.Enabled || run.Discovery is { Enabled: true } ||
            run.Engine.ExecutionReplayPolicyId != ExecutionReplayPolicy.DailyRthFiveMinuteV1 ||
            run.Engine.ExecutionSourceManifestPath is not null || run.Engine.EvidenceManifestPath is not null ||
            files.Workflow?.EvidenceSummary is not null)
            throw new InvalidDataException("Guarded retry requires a frozen ranked daily candle book without news, discovery, decision-context data, or separate trade-print execution evidence.");
    }

    /// <summary>Accepts a missing PID; access errors propagate because the process might still exist.</summary>
    private static bool IsProcessAlive(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }

}
