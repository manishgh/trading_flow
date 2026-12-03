using System.Collections.Concurrent;
using System.Text.Json;
using TradingFlow.Application.Jobs;
using TradingFlow.Backtesting;
using TradingFlow.Domain.Backtesting;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Persistence;

namespace TradingFlow.Web.Services;

/// <summary>Anchors a comparison's selected input hash in the existing application journal before any portfolio consumes it.</summary>
public sealed class PreparedMarketDataEventBindingStore(IApplicationEventRepository events) : IPreparedMarketDataBindingStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);
    private (string ComparisonId, string SnapshotSha256)? retrySelection;

    /// <summary>Pins the journal's existing reviewed candle selection for the lifetime of a dedicated retry worker.</summary>
    internal async Task<(PreparedMarketDataRequest Request, PreparedMarketDataBinding Binding)> PinSelectionForRetryAsync(
        DurableFileJobRequest files, string snapshotSha256, CancellationToken token)
    {
        var reference = files.PreparedMarketData
            ?? throw new InvalidDataException("The original backtest has no admitted prepared candle request.");
        files.EnsureContains([reference.Path]);
        var request = await PreparedMarketDataService.ReadVerifiedRequestAsync(reference, token);
        retrySelection = (request.ComparisonId, snapshotSha256);
        var binding = (await GetAsync(request.ComparisonId, token))!;
        var committed = await PreparedMarketDataService.ReadCommittedBindingAsync(reference,
            binding.SnapshotPath, snapshotSha256, token);
        if (EvidenceCanonicalJson.ComputeSha256(committed) != EvidenceCanonicalJson.ComputeSha256(binding))
            throw new InvalidDataException("The retained candle selection differs from the original application journal.");
        return (request, binding);
    }

    /// <summary>Reads the authoritative selection and refuses a missing or changed binding during an explicit retry.</summary>
    public async Task<PreparedMarketDataBinding?> GetAsync(string comparisonId, CancellationToken cancellationToken)
    {
        var records = await events.ListAsync(Stream(comparisonId), 0, 2, cancellationToken);
        PreparedMarketDataBinding? binding = null;
        if (records.Count > 0)
        {
            var first = records[0];
            if (records.Any(record => record.EventType != "backtest.candles.selected" || record.PayloadJson != first.PayloadJson))
                throw new InvalidDataException("Comparison has conflicting prepared-data selections.");
            binding = JsonSerializer.Deserialize<PreparedMarketDataBinding>(first.PayloadJson, Json)
                ?? throw new InvalidDataException("Comparison data binding is empty.");
        }
        if (retrySelection is { } retry && (retry.ComparisonId != comparisonId || binding?.SnapshotSha256 != retry.SnapshotSha256))
            throw new InvalidDataException("Retry requires the exact original candle selection. The journal's reviewed binding is missing or changed.");
        return binding;
    }

    /// <summary>Persists the first verified selection once; current-host preparation also holds its comparison file lock.</summary>
    public async Task BindAsync(string comparisonId, PreparedMarketDataBinding binding, CancellationToken cancellationToken)
    {
        var gate = Gates.GetOrAdd(comparisonId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var serialized = JsonSerializer.Serialize(binding, Json);
            var prior = await GetAsync(comparisonId, cancellationToken);
            if (prior is not null)
            {
                if (JsonSerializer.Serialize(prior, Json) != serialized)
                    throw new InvalidDataException("This comparison already has a different immutable data selection.");
                return;
            }
            await events.AppendAsync(Stream(comparisonId), "backtest.candles.selected", binding.Summary.PreparedAtUtc,
                serialized, cancellationToken);
        }
        finally { gate.Release(); }
    }

    /// <summary>Uses a bounded server comparison identity, excluding arbitrary stream names.</summary>
    private static string Stream(string comparisonId)
    {
        if (String.IsNullOrWhiteSpace(comparisonId) || comparisonId.Length > 100 ||
            comparisonId.Any(character => !Char.IsAsciiLetterOrDigit(character) && character != '-'))
            throw new InvalidDataException("Prepared comparison identity contains unsupported characters.");
        return "backtest-candles:" + comparisonId;
    }
}
