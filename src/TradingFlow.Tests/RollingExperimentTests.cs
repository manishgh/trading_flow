using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingFlow.PaperExperiment;

namespace TradingFlow.Tests;

public sealed class RollingExperimentTests
{
    [Fact]
    public async Task Losses_and_turnover_reserve_reduce_next_cohort_without_a_deposit()
    {
        using var fixture = new Fixture();
        await fixture.Cycle();
        fixture.Publish();
        fixture.Broker.SellPrice = 90m;
        fixture.Clock.UtcNow = fixture.Initial.Exit;
        await fixture.Cycle();
        var state = fixture.ReadState();
        Assert.Equal(8981m, state.CashUsd); // 10,000 - 10,000 + 9,000 - 19 modeled turnover reserve
        Assert.Equal("completed", state.Cycles[0].Status);
        Assert.Equal(19m, state.Cycles[0].CostReserveUsd);
        Assert.All(fixture.Broker.Submitted.Skip(10), order => Assert.Equal(1794.40m, order.Notional));
        Assert.Equal(15, fixture.Broker.Submitted.Count);
        Assert.Equal(fixture.Initial.StateDirectory, state.Cycles[0].Spec!.StateDirectory);
        Assert.NotEqual(state.Cycles[0].Spec!.StateDirectory, state.Cycles[1].Spec!.StateDirectory);
        await fixture.Cycle(); // restart, with account cash much greater than the $10k sleeve
        Assert.Equal(15, fixture.Broker.Submitted.Count);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("rule_changed")]
    [InlineData("invalid_horizon")]
    [InlineData("ambiguous")]
    [InlineData("late_publication")]
    [InlineData("wrong_decision_session")]
    [InlineData("corrupt_payload")]
    public async Task Bad_or_missing_next_publication_never_blocks_prior_exit(string failure)
    {
        using var fixture = new Fixture();
        await fixture.Cycle();
        if (failure != "missing") fixture.Publish(failure: failure);
        fixture.Clock.UtcNow = fixture.Initial.Exit;
        if (failure == "missing") Assert.Equal("awaiting_publication", (await fixture.Cycle()).Status);
        else await Assert.ThrowsAnyAsync<Exception>(() => fixture.Cycle());
        Assert.Empty(fixture.Broker.Positions);
        Assert.Equal(5, fixture.Broker.Submitted.Count(o => o.Side == "sell"));
        Assert.Equal(5, fixture.Broker.Submitted.Count(o => o.Side == "buy"));
        Assert.Equal("completed", fixture.ReadState().Cycles[0].Status);
    }

    [Fact]
    public async Task An_adopted_cohort_can_exit_after_its_upstream_receipts_disappear()
    {
        using var fixture = new Fixture();
        await fixture.Cycle(); fixture.Publish(); fixture.Clock.UtcNow = fixture.Initial.Exit;
        await fixture.Cycle();
        var active = fixture.ReadState().Cycles.Last().Spec!;
        File.Delete(Path.Combine(fixture.Run.Mandate.DecisionsDirectory, "2026-12-11.json"));
        fixture.Clock.UtcNow = active.Exit;
        var result = await fixture.Cycle();
        Assert.Equal("awaiting_publication", result.Status);
        Assert.Empty(fixture.Broker.Positions);
        Assert.Equal(10, fixture.Broker.Submitted.Count(o => o.Side == "sell"));
    }

    [Fact]
    public async Task Startup_and_owned_exits_work_without_future_directory_or_canonical_interpreter()
    {
        using var fixture = new Fixture();
        var run = fixture.LoadWithoutFutureInfrastructure();
        using (var oldRunner = new PaperExperimentRunner(fixture.Broker, fixture.Clock))
            await oldRunner.RunOnceAsync(run.InitialRun.Spec, true); // ownership saved by the pre-rolling worker
        fixture.Clock.UtcNow = run.InitialRun.Spec.Exit;
        using var runner = new PaperExperimentRunner(fixture.Broker, fixture.Clock);
        var result = await new RollingExperimentRunner(runner).RunOnceAsync(run, true);
        Assert.Equal("awaiting_publication", result.Status);
        Assert.Empty(fixture.Broker.Positions);
        Assert.Equal(5, fixture.Broker.Submitted.Count(o => o.Side == "sell"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Flat_restart_binds_real_transport_calendar_evidence_before_its_first_read(bool staleBinding)
    {
        using var fixture = new Fixture();
        await fixture.Cycle();
        fixture.Clock.UtcNow = fixture.Initial.Exit;
        await fixture.Cycle(); // durably completed and flat, with no future receipt
        fixture.Clock.UtcNow = fixture.Initial.Exit.AddMinutes(5);
        using var handler = new CalendarTransport();
        using var broker = new AlpacaPaperBroker("fake", "fake", handler);
        if (staleBinding) broker.EvidenceDirectory = Path.Combine(fixture.Initial.StateDirectory, "stale-receipts");
        using var runner = new PaperExperimentRunner(broker, fixture.Clock);
        var result = await new RollingExperimentRunner(runner).RunOnceAsync(fixture.Run, true);
        Assert.Equal("awaiting_publication", result.Status);
        var evidence = Path.Combine(fixture.Run.Mandate.StateDirectory, "coordinator-receipts");
        Assert.Equal(evidence, broker.EvidenceDirectory);
        Assert.NotEmpty(handler.Requests);
        Assert.Equal(handler.Requests.Count * 2, Directory.GetFiles(evidence, "*.json").Length);
        Assert.All(handler.Requests, uri => Assert.Equal("paper-api.alpaca.markets", uri.Host));
    }

    [Theory]
    [InlineData("symbols")]
    [InlineData("hash")]
    [InlineData("exit")]
    public async Task Adopted_manifest_changes_cannot_authorize_different_buys(string mutation)
    {
        using var fixture = new Fixture();
        await fixture.Cycle(); fixture.Publish();
        // Leave a valid adopted cohort durably saved before its first accepted buy.
        fixture.Clock.UtcNow = fixture.Initial.Exit;
        fixture.Broker.FailNextBuyBeforeAcceptance = true;
        await Assert.ThrowsAsync<TimeoutException>(() => fixture.Cycle());
        var state = fixture.ReadState();
        var active = state.Cycles.Last();
        var spec = active.Spec!;
        state.Cycles[^1] = Clone(active, mutation switch
        {
            "symbols" => spec with { Symbols = ["ZZZ", "BBB", "CCC", "DDD", "EEE"] },
            "hash" => spec with { DecisionHash = new string('e', 64) },
            _ => spec with { Exit = spec.Exit.AddDays(1) }
        });
        File.WriteAllBytes(fixture.Manifest, JsonSerializer.SerializeToUtf8Bytes(state));
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Cycle());
        Assert.Equal(5, fixture.Broker.Submitted.Count(o => o.Side == "buy"));
    }

    private static RollingCycle Clone(RollingCycle original, RunSpec spec) => new()
    {
        Entry = original.Entry, Exit = spec.Exit, Spec = spec, DecisionPath = original.DecisionPath,
        DecisionFileSha256 = original.DecisionFileSha256, PublicationPath = original.PublicationPath,
        PublicationFileSha256 = original.PublicationFileSha256, ObservedAtUtc = original.ObservedAtUtc, Status = original.Status
    };

    [Fact]
    public async Task Pending_exits_hold_the_single_sleeve_and_do_not_inspect_or_buy_the_next_receipt()
    {
        using var fixture = new Fixture();
        await fixture.Cycle(); fixture.Publish(failure: "corrupt_payload");
        fixture.Broker.HoldSells = true;
        fixture.Clock.UtcNow = fixture.Initial.Exit;
        Assert.Equal("exiting", (await fixture.Cycle()).Status);
        Assert.Equal("exiting", (await fixture.Cycle()).Status);
        Assert.Equal(5, fixture.Broker.Submitted.Count(o => o.Side == "buy"));
        Assert.Equal(5, fixture.Broker.Submitted.Count(o => o.Side == "sell"));
        Assert.Equal("active", Assert.Single(fixture.ReadState().Cycles).Status);
    }

    [Fact]
    public async Task Fewer_than_five_selections_leave_cash_idle_and_keep_the_per_name_cap()
    {
        using var fixture = new Fixture();
        await fixture.Cycle(); fixture.Publish(count: 2); fixture.Clock.UtcNow = fixture.Initial.Exit;
        await fixture.Cycle();
        var next = fixture.ReadState().Cycles.Last().Spec!;
        Assert.Equal(2, next.Symbols.Count);
        Assert.Equal(2000m, next.PerSymbolUsd);
        Assert.Equal(9980m, fixture.ReadState().CashUsd);
    }

    [Fact]
    public async Task Missed_window_is_a_durable_gap_and_does_not_catch_up_buy()
    {
        using var fixture = new Fixture();
        await fixture.Cycle(); fixture.Publish();
        fixture.Clock.UtcNow = fixture.Initial.Exit.AddMinutes(5);
        await fixture.Cycle();
        var gap = fixture.ReadState().Cycles.Last();
        Assert.Equal("missed_entry", gap.Status);
        Assert.Equal(fixture.Initial.Exit, gap.Entry);
        Assert.Equal(DateTimeOffset.Parse("2026-12-29T14:30:00Z"), gap.Exit); // Christmas is an exchange holiday
        Assert.Equal(5, fixture.Broker.Submitted.Count(o => o.Side == "buy"));
        await fixture.Cycle();
        Assert.Equal(2, fixture.ReadState().Cycles.Count);
    }

    [Fact]
    public async Task Empty_sector_list_records_cash_interval_and_keeps_the_cadence()
    {
        using var fixture = new Fixture();
        await fixture.Cycle(); fixture.Publish(count: 0); fixture.Clock.UtcNow = fixture.Initial.Exit;
        Assert.Equal("no_signal", (await fixture.Cycle()).Status);
        var state = fixture.ReadState();
        Assert.Equal("no_signal", state.Cycles.Last().Status);
        Assert.Null(state.Cycles.Last().Spec);
        Assert.Equal(state.Cycles[0].CashAfterUsd, state.CashUsd);
        Assert.Equal(5, fixture.Broker.Submitted.Count(o => o.Side == "buy"));
        Assert.Equal("awaiting_publication", (await fixture.Cycle()).Status);
    }

    [Fact]
    public async Task Preview_has_no_order_or_manifest_mutations()
    {
        using var fixture = new Fixture();
        var result = await fixture.Cycle(false);
        Assert.Equal("preview", result.Status);
        Assert.Empty(fixture.Broker.Submitted);
        Assert.False(File.Exists(fixture.Manifest));
        Assert.False(Directory.Exists(fixture.Initial.StateDirectory) && Directory.GetFiles(fixture.Initial.StateDirectory, "state-*.json").Any());
    }

    [Fact]
    public async Task Missing_manifest_cannot_reset_a_previously_started_sleeve()
    {
        using var fixture = new Fixture();
        await fixture.Cycle();
        File.Delete(fixture.Manifest);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Cycle());
        Assert.Equal(5, fixture.Broker.Submitted.Count);
    }

    [Fact]
    public void Canonical_verifier_matches_Python_unicode_float_and_sorted_key_semantics()
    {
        using var fixture = new Fixture();
        var bytes = Encoding.UTF8.GetBytes("{\"decision\":{\"z\":0.1,\"label\":\"é😀\",\"rule\":{\"b\":2,\"a\":1}}}");
        var result = RollingReview.CanonicalHashes(fixture.Run.Mandate, bytes, "decision");
        var expected = Encoding.UTF8.GetBytes("{\"label\":\"\\u00e9\\ud83d\\ude00\",\"rule\":{\"a\":1,\"b\":2},\"z\":0.1}");
        Assert.Equal(Hash(expected), result.Payload);
        Assert.Throws<InvalidDataException>(() => RollingReview.CanonicalHashes(fixture.Run.Mandate,
            Encoding.UTF8.GetBytes("{\"decision\":{\"a\":1,\"a\":2}}"), "decision"));
    }

    [Theory]
    [InlineData(10000, 5, 1998.00)]
    [InlineData(5000, 2, 2000)]
    [InlineData(0, 5, 0)]
    [InlineData(-10, 5, 0)]
    public void Allocation_covers_reserve_and_leaves_excess_idle(decimal cash, int count, decimal expected) =>
        Assert.Equal(expected, RollingExperimentRunner.Allocation(cash, count, 10m));

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("TradingFlow.Rolling.Tests-");
        internal readonly Clock Clock = new();
        internal readonly Broker Broker;
        internal readonly PreparedRollingRun Run;
        internal RunSpec Initial => Run.InitialRun.Spec;
        internal string Manifest => Path.Combine(Run.Mandate.StateDirectory, "rolling-manifest.json");
        private static readonly SortedDictionary<string, object> Rule = new()
        {
            ["holding_sessions"] = 10, ["max_names"] = 5, ["model_manifest_sha256"] = new string('b', 64),
            ["selection"] = "fixed", ["version"] = "sector-five-v1"
        };

        internal Fixture()
        {
            var initial = new RunSpec(new string('a', 64), DateTimeOffset.Parse("2026-11-30T14:30:00Z"),
                DateTimeOffset.Parse("2026-12-14T14:30:00Z"), ["AAA", "BBB", "CCC", "DDD", "EEE"],
                2000m, Guid.NewGuid().ToString("D"), Path.Combine(directory.FullName, "initial-state"));
            Clock.UtcNow = initial.Entry;
            Broker = new Broker(Clock, initial.ExpectedAccountId);
            var decisions = Path.Combine(directory.FullName, "decisions"); Directory.CreateDirectory(decisions);
            var python = PythonExecutable();
            Run = new PreparedRollingRun(new RollingMandate("sector-five-rolling-v1", "unused", "unused", decisions,
                Path.Combine(directory.FullName, "rolling-state"), python, Hash(File.ReadAllBytes(python))),
                new string('c', 64), new PreparedRun(initial, "fake", "fake"), Hash(JsonSerializer.SerializeToUtf8Bytes(Rule)));
        }

        internal async Task<CycleResult> Cycle(bool execute = true)
        {
            using var runner = new PaperExperimentRunner(Broker, Clock);
            return await new RollingExperimentRunner(runner).RunOnceAsync(Run, execute);
        }

        internal RollingState ReadState() => JsonSerializer.Deserialize<RollingState>(File.ReadAllBytes(Manifest))!;

        internal PreparedRollingRun LoadWithoutFutureInfrastructure()
        {
            var profile = Path.Combine(directory.FullName, "profile.json");
            File.WriteAllBytes(profile, JsonSerializer.SerializeToUtf8Bytes(new { Alpaca = new
                { ExpectedAccountId = Initial.ExpectedAccountId, KeyId = "fake", SecretKey = "fake" } }));
            var names = Initial.Symbols;
            var original = JsonSerializer.SerializeToUtf8Bytes(new { sha256 = Initial.DecisionHash, decision = new
            {
                rule = Rule, entry = Initial.Entry, exit = Initial.Exit, published_at_utc = "2026-11-29T18:00:00Z",
                lists = new { sector = names }, picks = names.ToDictionary(x => x, x => new { ticker = x })
            } });
            File.WriteAllBytes(Path.Combine(directory.FullName, "initial-decision.json"), original);
            var reviewPath = Path.Combine(directory.FullName, "review.json");
            var review = new ReviewFile(Path.Combine(Run.Mandate.DecisionsDirectory, "2026-11-27.json"), Hash(original), Initial.DecisionHash,
                Hash(Encoding.UTF8.GetBytes(Initial.ExpectedAccountId)), profile, 2000m, 10000m);
            File.WriteAllBytes(reviewPath, JsonSerializer.SerializeToUtf8Bytes(review));
            Directory.Delete(Run.Mandate.DecisionsDirectory);
            var mandate = Run.Mandate with { InitialReviewPath = reviewPath,
                InitialReviewSha256 = Hash(File.ReadAllBytes(reviewPath)), PythonExecutable = Path.Combine(directory.FullName, "unavailable-python.exe") };
            var path = Path.Combine(directory.FullName, "mandate.json");
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(mandate));
            return RollingReview.Load(path, Hash(File.ReadAllBytes(path)));
        }

        // Sorted dictionaries, simple ASCII strings and integer numeric fixture values form an independent canonical writer.
        internal void Publish(int count = 5, string? failure = null)
        {
            var session = failure == "wrong_decision_session" ? "2026-12-10" : "2026-12-11";
            var names = new[] { "AAA", "BBB", "CCC", "DDD", "EEE" }.Take(count).ToArray();
            var rule = new SortedDictionary<string, object>(Rule);
            if (failure == "rule_changed") rule["model_manifest_sha256"] = new string('d', 64);
            var decision = new SortedDictionary<string, object>
            {
                ["cutoff"] = "2026-12-11T21:00:00Z", ["decision_session"] = session,
                ["entry"] = "2026-12-14T14:30:00Z", ["exit"] = failure == "invalid_horizon" ? "2026-12-28T14:30:00Z" : "2026-12-29T14:30:00Z",
                ["lists"] = new SortedDictionary<string, object> { ["sector"] = names },
                ["picks"] = names.ToDictionary(x => x, x => new SortedDictionary<string, object> { ["sector_excess"] = 1, ["ticker"] = x }),
                ["published_at_utc"] = "2026-12-11T22:00:00Z", ["rule"] = rule,
                ["source_manifest_sha256"] = new string('f', 64)
            };
            var decisionHash = Hash(JsonSerializer.SerializeToUtf8Bytes(decision));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { decision, sha256 = decisionHash });
            var path = Path.Combine(Run.Mandate.DecisionsDirectory, session + ".json"); File.WriteAllBytes(path, bytes);
            var publication = new SortedDictionary<string, object>
            {
                ["decision_file_sha256"] = Hash(bytes), ["decision_path"] = $"decisions/{session}.json",
                ["decision_session"] = session, ["decision_sha256"] = decisionHash, ["entry"] = "2026-12-14T14:30:00Z",
                ["published_at_utc"] = failure == "late_publication" ? "2026-12-14T14:30:00Z" : "2026-12-11T22:00:01Z",
                ["rule_sha256"] = Run.FrozenRuleSha256, ["schema"] = "market_predictor.research_lane.shortlist_publication.v1",
                ["source_manifest_sha256"] = new string('f', 64)
            };
            var publications = Path.Combine(directory.FullName, "publications"); Directory.CreateDirectory(publications);
            File.WriteAllBytes(Path.Combine(publications, session + ".json"), JsonSerializer.SerializeToUtf8Bytes(new
                { publication, sha256 = Hash(JsonSerializer.SerializeToUtf8Bytes(publication)) }));
            if (failure == "ambiguous") File.Copy(path, Path.Combine(Run.Mandate.DecisionsDirectory, "2026-12-10.json"));
            if (failure == "corrupt_payload") File.WriteAllText(path, Encoding.UTF8.GetString(bytes).Replace("\"ticker\":\"AAA\"", "\"ticker\":\"ZZZ\""));
        }

        // Use the configured interpreter or one on PATH; no workstation-specific path is embedded in tracked tests.
        private static string PythonExecutable()
        {
            var configured = Environment.GetEnvironmentVariable("TRADINGFLOW_TEST_PYTHON");
            if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
            foreach (var command in new[] { "python", "python3" })
            {
                try
                {
                    var info = new ProcessStartInfo(command) { RedirectStandardOutput = true, RedirectStandardError = true,
                        UseShellExecute = false, CreateNoWindow = true };
                    info.ArgumentList.Add("-I"); info.ArgumentList.Add("-S"); info.ArgumentList.Add("-c"); info.ArgumentList.Add("import sys; print(sys.executable)");
                    using var process = Process.Start(info)!;
                    var output = process.StandardOutput.ReadToEnd(); process.WaitForExit(5000);
                    if (process.HasExited && process.ExitCode == 0 && File.Exists(output.Trim())) return output.Trim();
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { }
            }
            throw new InvalidOperationException("Python canonical JSON tests require python on PATH or TRADINGFLOW_TEST_PYTHON.");
        }

        public void Dispose() => directory.Delete(true);
    }

    private sealed class Clock : IExperimentClock { public DateTimeOffset UtcNow { get; set; } }

    private sealed class CalendarTransport : HttpMessageHandler
    {
        internal readonly List<Uri> Requests = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = request.RequestUri!; Requests.Add(uri);
            Assert.Equal("/v2/calendar", uri.AbsolutePath);
            var date = DateOnly.ParseExact(uri.Query.Split("start=")[1][..10], "yyyy-MM-dd");
            var closed = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || date == new DateOnly(2026, 12, 25);
            var payload = closed ? "[]" : JsonSerializer.Serialize(new[] { new { date = date.ToString("yyyy-MM-dd"), open = "09:30", close = "16:00" } });
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new StringContent(payload, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Broker(Clock clock, string accountId) : IPaperBroker
    {
        private readonly Dictionary<string, OrderObservation> orders = [];
        internal readonly Dictionary<string, decimal> Positions = [];
        internal readonly List<OrderIntent> Submitted = [];
        internal decimal SellPrice = 100m;
        internal bool HoldSells;
        internal bool FailNextBuyBeforeAcceptance;
        private decimal cash = 100000m;
        public Task<AccountSnapshot> GetAccountAsync(CancellationToken ct) => Task.FromResult(new AccountSnapshot(accountId, "ACTIVE", cash, cash, cash, false, false, false));
        public Task<BrokerClock> GetClockAsync(CancellationToken ct) => Task.FromResult(new BrokerClock(clock.UtcNow, true));
        public Task<MarketSession?> GetSessionAsync(DateOnly date, CancellationToken ct)
        {
            MarketSession? session = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || date == new DateOnly(2026, 12, 25) ? null :
                new MarketSession(date, new DateTimeOffset(date.ToDateTime(new TimeOnly(14, 30)), TimeSpan.Zero),
                    new DateTimeOffset(date.ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero));
            return Task.FromResult(session);
        }
        public Task<AssetSnapshot> GetAssetAsync(string symbol, CancellationToken ct) => Task.FromResult(new AssetSnapshot(symbol, true, true, "active", "us_equity"));
        public Task<IReadOnlyList<PositionSnapshot>> GetPositionsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PositionSnapshot>>(Positions.Select(x => new PositionSnapshot(x.Key, x.Value)).ToArray());
        public Task<IReadOnlyList<OrderObservation>> GetOpenOrdersAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OrderObservation>>(orders.Values.Where(o => o.Status == "new").ToArray());
        public Task<OrderObservation?> FindOrderAsync(string clientOrderId, CancellationToken ct) => Task.FromResult(orders.GetValueOrDefault(clientOrderId));
        public Task<OrderObservation> SubmitOrderAsync(OrderIntent intent, CancellationToken ct)
        {
            Assert.DoesNotContain(intent.ClientOrderId, orders.Keys);
            if (intent.Side == "buy" && FailNextBuyBeforeAcceptance)
            {
                FailNextBuyBeforeAcceptance = false;
                throw new TimeoutException("Synthetic pre-acceptance failure leaves an adopted cohort awaiting its first buy.");
            }
            if (HoldSells && intent.Side == "sell")
            {
                Submitted.Add(intent);
                var pending = new OrderObservation($"test-{Submitted.Count}", intent.ClientOrderId, intent.Symbol, intent.Side,
                    "new", 0m, null, intent.Notional, intent.Quantity);
                orders.Add(intent.ClientOrderId, pending);
                return Task.FromResult(pending);
            }
            var price = intent.Side == "buy" ? 100m : SellPrice;
            var quantity = intent.Side == "buy" ? intent.Notional!.Value / price : intent.Quantity!.Value;
            var signed = intent.Side == "buy" ? quantity : -quantity;
            Positions[intent.Symbol] = Positions.GetValueOrDefault(intent.Symbol) + signed;
            if (Positions[intent.Symbol] == 0) Positions.Remove(intent.Symbol);
            cash -= signed * price;
            Submitted.Add(intent);
            var order = new OrderObservation($"test-{Submitted.Count}", intent.ClientOrderId, intent.Symbol, intent.Side,
                "filled", quantity, price, intent.Notional, intent.Quantity);
            orders.Add(intent.ClientOrderId, order);
            return Task.FromResult(order);
        }
        public Task CancelOrderAsync(string orderId, CancellationToken ct) => throw new InvalidOperationException("No pending fake orders.");
    }
}
