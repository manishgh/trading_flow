using System.Globalization;
using System.Text.Json;
using TradingFlow.Alpaca;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Storage;

namespace TradingFlow.Web.Services.Desk;

/// <summary>Tells since when each position of the paper account is open. A position that is not in the answer has an unknown start.</summary>
public interface IPositionStartReader { Task<IReadOnlyDictionary<string, DateTimeOffset>> ReadAsync(IReadOnlyCollection<DeskHolding> holdings, CancellationToken cancellationToken); }

/// <summary>
/// Finds the start of each open position in the account's executions at Alpaca, newest first: going back, the position was zero right before it. It only reads. Answers are kept until a
/// quantity changes, because every read costs up to fifty requests.
/// </summary>
public sealed class PositionStartReader(AlpacaCredentialProvider credentials, IHttpClientFactory clients, IRawArchiveWriter archives, TimeProvider clock, ILogger<PositionStartReader> logger)
    : IPositionStartReader, IDisposable
{
    private const int PageSize = 100;
    private const int MostPages = 50;
    private static readonly TimeSpan TryAgainAfter = TimeSpan.FromMinutes(10);
    private readonly SemaphoreSlim gate = new(1, 1);
    private Dictionary<string, (decimal Quantity, DateTimeOffset? Start)> known = new(StringComparer.Ordinal);
    private DateTimeOffset nextTry;

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, DateTimeOffset>> ReadAsync(IReadOnlyCollection<DeskHolding> holdings, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var asked = holdings.Where(holding => holding.Quantity != 0m).DistinctBy(holding => holding.Symbol).ToArray();
            // A stock that was sold may be bought again in the same quantity.
            foreach (var closed in known.Keys.Except(asked.Select(holding => holding.Symbol)).ToArray()) known.Remove(closed);
            var isChanged = asked.Any(holding => !known.TryGetValue(holding.Symbol, out var entry) || entry.Quantity != holding.Quantity);
            var isIncomplete = known.Values.Any(entry => entry.Start is null);
            if (credentials.IsConfigured && (isChanged || isIncomplete) && clock.GetUtcNow() >= nextTry) await RefreshAsync(asked, cancellationToken);
            return asked.Where(holding => known.TryGetValue(holding.Symbol, out var entry) && entry.Start is not null && Math.Sign(entry.Quantity) == Math.Sign(holding.Quantity))
                .ToDictionary(holding => holding.Symbol, holding => known[holding.Symbol].Start!.Value, StringComparer.Ordinal);
        }
        finally
        {
            gate.Release();
        }
    }

    // Reads the executions anew; a failure keeps what was known and is tried again later.
    private async Task RefreshAsync(DeskHolding[] holdings, CancellationToken cancellationToken)
    {
        try
        {
            var search = new Search(holdings);
            using var client = new AlpacaTradingRestClient(clients.CreateClient(), AlpacaOptions.Create(ProductionProfile.Paper) with { KeyId = credentials.KeyId, SecretKey = credentials.SecretKey }, archives);
            string? after = null;
            for (var page = 0; page < MostPages && !search.IsDone; page++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"v2/account/activities?activity_types=FILL&direction=desc&page_size={PageSize}{(after is null ? "" : "&page_token=" + Uri.EscapeDataString(after))}");
                var response = await client.SendAsync(request, "desk_position_starts", cancellationToken: cancellationToken);
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException("The account's executions could not be read.");
                using var json = JsonDocument.Parse(response.Payload);
                after = search.Add(json.RootElement);
                if (json.RootElement.GetArrayLength() < PageSize) break;
            }

            known = holdings.ToDictionary(holding => holding.Symbol, holding => (holding.Quantity, search.StartOf(holding.Symbol)), StringComparer.Ordinal);
            nextTry = search.IsDone ? DateTimeOffset.MinValue : clock.GetUtcNow() + TryAgainAfter;
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            nextTry = clock.GetUtcNow() + TryAgainAfter;
            logger.LogWarning(error, "Since when the positions are open could not be read; the next attempt follows in ten minutes.");
        }
    }

    /// <summary>Releases the lock.</summary>
    public void Dispose() => gate.Dispose();

    /// <summary>Goes back through executions, newest first, until every position was zero.</summary>
    internal sealed class Search(IEnumerable<DeskHolding> holdings)
    {
        private readonly Dictionary<string, decimal> left = holdings.ToDictionary(holding => holding.Symbol, holding => holding.Quantity, StringComparer.Ordinal);
        private readonly Dictionary<string, DateTimeOffset> starts = new(StringComparer.Ordinal);

        /// <summary>Whether every start was found.</summary>
        public bool IsDone => left.Count == 0;

        public DateTimeOffset? StartOf(string symbol) => starts.TryGetValue(symbol, out var start) ? start : null;

        /// <summary>Takes one page of executions, newest first, and returns the id the next page starts after.</summary>
        public string? Add(JsonElement page)
        {
            string? last = null;
            foreach (var fill in page.EnumerateArray())
            {
                last = fill.GetProperty("id").GetString();
                var symbol = fill.GetProperty("symbol").GetString()!.ToUpperInvariant();
                if (!left.TryGetValue(symbol, out var held)) continue;
                var quantity = Decimal.Parse(fill.GetProperty("qty").ToString(), NumberStyles.Number, CultureInfo.InvariantCulture);
                var before = held - (fill.GetProperty("side").GetString() == "buy" ? quantity : -quantity);
                if (Math.Sign(before) == Math.Sign(held)) left[symbol] = before;
                else
                {
                    starts[symbol] = fill.GetProperty("transaction_time").GetDateTimeOffset().ToUniversalTime();
                    left.Remove(symbol);
                }
            }

            return last;
        }
    }
}
