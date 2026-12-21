using System.Globalization;
using System.Text;
using System.Text.Json;
using TradingFlow.Backtesting;
using TradingFlow.Backtesting.Artifacts;
using TradingFlow.Cli;
using TradingFlow.Data.Evidence;
using TradingFlow.Data.Evidence.Governance;
using TradingFlow.Data.Evidence.Parquet;
using TradingFlow.Domain.Research;
using TradingFlow.Domain.Strategies;
using TradingFlow.Engine.Configuration;
using TradingFlow.Engine.Strategies;

namespace TradingFlow.Tests;

/// <summary>
/// Unit and end-to-end tests for <see cref="CliDiagnosticPolicy"/>, <see cref="ReviewedCliDiagnostic"/>,
/// <see cref="CliDiagnosticStandingPolicy"/>, and <see cref="ResearchBacktestCommand"/> preview/direct diagnostic execution.
/// </summary>
public sealed class CliDiagnosticAdmissionTests
{
    private static readonly DateTimeOffset From = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Cutoff = new(2024, 1, 1, 5, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private static readonly string Code = ResearchStartIdentity.HashText("cli diagnostic test binaries");
    private static readonly string RequestHash = ResearchStartIdentity.HashText("exact frozen cli diagnostic request");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    /// <summary>Standing policy admits frozen cli-backtest and saved-plan starts, registers real diagnostic trials, and enforces MaxDevelopmentDate.</summary>
    [Theory]
    [InlineData("cli-backtest", true, false)]
    [InlineData("saved-plan", false, true)]
    public async Task StandingPolicy_AdmitsAllowedRouteAndEnforcesMaxDevelopmentDate(string route, bool allowCli, bool allowSaved)
    {
        using var owner = new TemporaryFolder();
        var maxDate = new DateOnly(2023, 12, 31);
        var exactNyBoundaryUtc = CliDiagnosticPolicy.NewYorkMidnightNextDayUtc(maxDate);
        Assert.Equal(new DateTimeOffset(2024, 1, 1, 5, 0, 0, TimeSpan.Zero), exactNyBoundaryUtc);

        var policy = new CliDiagnosticStandingPolicy(allowCli, allowSaved, "Operator standing diagnostic approval", maxDate);
        var registry = Registry(owner, new([], [], StandingDiagnosticPolicy: policy));

        var admittedRequest = Request(route, "standing-ok", endUtc: exactNyBoundaryUtc);
        var admitted = await registry.ReserveStartAsync(admittedRequest, default);
        Assert.Equal(ResearchStartState.Pending, admitted.State);
        Assert.True(admitted.Binding.SavedPlanDiagnostic);
        Assert.False(admitted.Binding.RetrospectiveWishlist);
        Assert.False(admitted.Binding.DiagnosticReplay);
        Assert.Equal(exactNyBoundaryUtc, admitted.Binding.ProtectedObservationStartUtc);
        Assert.Equal([1], admitted.Binding.Trials.Select(trial => trial.FamilyOrdinal));

        var ledger = await registry.ReadLedgerAsync(default);
        var trial = Assert.Single(ledger.Trials).Trial;
        Assert.Equal("true", trial.Formulas["research_only_diagnostic"]);
        Assert.Equal("Operator standing diagnostic approval", trial.Formulas["diagnostic_review_reference"]);
        Assert.Equal(exactNyBoundaryUtc.ToString("O", CultureInfo.InvariantCulture), trial.Formulas["diagnostic_observation_cutoff_utc"]);
        Assert.Equal(ResearchHoldoutState.Unopened, trial.HoldoutState);

        var pastMaxDateRequest = Request(route, "standing-past-max", endUtc: exactNyBoundaryUtc.AddTicks(1));
        var refused = await registry.ReserveStartAsync(pastMaxDateRequest, default);
        Assert.Equal(ResearchStartState.Refused, refused.State);
        Assert.False(refused.Binding.SavedPlanDiagnostic);
        Assert.Empty(refused.Binding.Trials);
        Assert.Single((await registry.ReadLedgerAsync(default)).Trials);
    }

    /// <summary>Standing policy refuses unfrozen datasets, retrospective subsets, holdout/embargo, future windows, disabled routes, and blank review references.</summary>
    [Theory]
    [InlineData("unfrozen-dataset")]
    [InlineData("empty-datasets")]
    [InlineData("retrospective-subset")]
    [InlineData("holdout-partition")]
    [InlineData("embargo-partition")]
    [InlineData("multiple-partitions")]
    [InlineData("future-end")]
    [InlineData("cli-disabled")]
    [InlineData("saved-plan-disabled")]
    [InlineData("blank-review-reference")]
    [InlineData("optimization-kind")]
    [InlineData("unknown-route")]
    public async Task StandingPolicy_RejectsDisallowedRequestsWithoutRegisteringTrials(string scenario)
    {
        using var owner = new TemporaryFolder();
        var route = scenario switch
        {
            "saved-plan-disabled" => "saved-plan",
            "unknown-route" => "web-backtest",
            _ => "cli-backtest"
        };
        var policy = new CliDiagnosticStandingPolicy(
            AllowCliBacktests: scenario != "cli-disabled",
            AllowSavedPlans: scenario != "saved-plan-disabled",
            ReviewReference: scenario == "blank-review-reference" ? "   " : "Standing diagnostic policy");
        var request = Request(route, "reject-" + scenario);
        var variant = request.Variants[0];
        request = scenario switch
        {
            "unfrozen-dataset" => request with { Variants = [variant with { DatasetEvidenceFrozen = false }] },
            "empty-datasets" => request with { Variants = [variant with { DatasetIds = [] }] },
            "retrospective-subset" => request with
            {
                Variants = [variant with { Formulas = new Dictionary<string, string>(variant.Formulas) { ["retrospective_subset"] = "true" } }]
            },
            "holdout-partition" => request with { Variants = [variant with { Partitions = [new("holdout", From, Cutoff, TimeSpan.Zero)] }] },
            "embargo-partition" => request with { Variants = [variant with { Partitions = [new("embargo", From, Cutoff, TimeSpan.Zero)] }] },
            "multiple-partitions" => request with
            {
                Variants = [variant with { Partitions = [new("development", From, Cutoff, TimeSpan.Zero), new("holdout", Cutoff, Cutoff.AddDays(30), TimeSpan.Zero)] }]
            },
            "future-end" => request with { Variants = [variant with { Partitions = [new("development", From, FixedNow.AddMinutes(1), TimeSpan.Zero)] }] },
            "optimization-kind" => request with { Kind = ResearchStartKind.Optimization },
            _ => request
        };

        var directRefusal = CliDiagnosticPolicy.Refusal(request, policy, FixedNow, out var cutoff);
        Assert.NotNull(directRefusal);
        Assert.Equal(default, cutoff);

        var registry = Registry(owner, new([], [], StandingDiagnosticPolicy: policy), new FixedTimeProvider(FixedNow));
        var start = await registry.ReserveStartAsync(request, default);
        Assert.Equal(ResearchStartState.Refused, start.State);
        Assert.False(start.Binding.SavedPlanDiagnostic);
        Assert.Empty(start.Binding.Trials);
        Assert.Null(start.Binding.ProtectedObservationStartUtc);
        Assert.Empty((await registry.ReadLedgerAsync(default)).Trials);
    }

    /// <summary>Exact-hash CliDiagnostics admits matching cli-backtest starts and labels immutable trial formulas.</summary>
    [Fact]
    public async Task ExactCliDiagnostic_AdmitsMatchingRequestAndRegistersDiagnosticTrial()
    {
        using var owner = new TemporaryFolder();
        var review = new ReviewedCliDiagnostic(RequestHash, "Exact CLI review #42", Cutoff);
        var registry = Registry(owner, new([], [], CliDiagnostics: [review]), new FixedTimeProvider(FixedNow));
        var request = Request("cli-backtest", "exact-cli");

        var start = await registry.ReserveStartAsync(request, default);

        Assert.Equal(ResearchStartState.Pending, start.State);
        Assert.True(start.Binding.SavedPlanDiagnostic);
        Assert.False(start.Binding.RetrospectiveWishlist);
        Assert.False(start.Binding.DiagnosticReplay);
        Assert.Equal(Cutoff, start.Binding.ProtectedObservationStartUtc);
        var trial = Assert.Single((await registry.ReadLedgerAsync(default)).Trials).Trial;
        Assert.Equal("true", trial.Formulas["research_only_diagnostic"]);
        Assert.Equal("Exact CLI review #42", trial.Formulas["diagnostic_review_reference"]);
        Assert.Equal(Cutoff.ToString("O", CultureInfo.InvariantCulture), trial.Formulas["diagnostic_observation_cutoff_utc"]);
        Assert.Equal(ResearchHoldoutState.Unopened, trial.HoldoutState);
    }

    /// <summary>Exact-hash CliDiagnostics rejects altered hash, wrong StartId prefix, holdout, non-frozen datasets, and invalid cutoffs.</summary>
    [Theory]
    [InlineData("changed-hash")]
    [InlineData("wrong-prefix")]
    [InlineData("holdout")]
    [InlineData("embargo")]
    [InlineData("unfrozen-dataset")]
    [InlineData("retrospective-subset")]
    [InlineData("past-cutoff")]
    [InlineData("future-cutoff")]
    [InlineData("non-utc-cutoff")]
    [InlineData("blank-review")]
    [InlineData("optimization")]
    public async Task ExactCliDiagnostic_RejectsChangedOrInvalidScope(string change)
    {
        using var owner = new TemporaryFolder();
        var review = new ReviewedCliDiagnostic(RequestHash, "Exact CLI review #42", Cutoff);
        var request = Request("cli-backtest", "exact-reject-" + change);
        var variant = request.Variants[0];
        request = change switch
        {
            "changed-hash" => request with { RequestSha256 = ResearchStartIdentity.HashText("different request") },
            "wrong-prefix" => request with { StartId = ResearchStartIdentity.StartId("saved-plan", "wrong-prefix") },
            "holdout" => request with { Variants = [variant with { Partitions = [new("holdout", From, Cutoff, TimeSpan.Zero)] }] },
            "embargo" => request with { Variants = [variant with { Partitions = [new("embargo", From, Cutoff, TimeSpan.Zero)] }] },
            "unfrozen-dataset" => request with { Variants = [variant with { DatasetEvidenceFrozen = false }] },
            "retrospective-subset" => request with
            {
                Variants = [variant with { Formulas = new Dictionary<string, string>(variant.Formulas) { ["retrospective_subset"] = "true" } }]
            },
            "past-cutoff" => request with { Variants = [variant with { Partitions = [new("development", From, Cutoff.AddTicks(1), TimeSpan.Zero)] }] },
            "optimization" => request with { Kind = ResearchStartKind.Optimization },
            _ => request
        };
        review = change switch
        {
            "future-cutoff" => review with { ObservationCutoffUtc = FixedNow.AddHours(1) },
            "non-utc-cutoff" => review with { ObservationCutoffUtc = Cutoff.ToOffset(TimeSpan.FromHours(-5)) },
            "blank-review" => review with { ReviewReference = "" },
            _ => review
        };

        Assert.NotNull(CliDiagnosticPolicy.Refusal(request, review, FixedNow));

        var registry = Registry(owner, new([], [], CliDiagnostics: [review]), new FixedTimeProvider(FixedNow));
        var start = await registry.ReserveStartAsync(request, default);
        Assert.Equal(ResearchStartState.Refused, start.State);
        Assert.False(start.Binding.SavedPlanDiagnostic);
        Assert.Empty(start.Binding.Trials);
        Assert.Empty((await registry.ReadLedgerAsync(default)).Trials);
    }

    /// <summary>Legacy ResearchAdmissionReviews JSON without new optional fields deserializes identically and keeps its exact canonical SHA-256.</summary>
    [Fact]
    public async Task ResearchAdmissionReviews_LegacyJsonPreservesExactCanonicalBytesAndSha256()
    {
        const string legacyEmpty = "{\"signalStudies\":[],\"diagnosticReplays\":[]}";
        var deserializedEmpty = EvidenceCanonicalJson.Deserialize<ResearchAdmissionReviews>(Encoding.UTF8.GetBytes(legacyEmpty));
        Assert.Null(deserializedEmpty.SavedPlanDiagnostics);
        Assert.Null(deserializedEmpty.CliDiagnostics);
        Assert.Null(deserializedEmpty.StandingDiagnosticPolicy);
        Assert.Equal(legacyEmpty, Encoding.UTF8.GetString(EvidenceCanonicalJson.SerializeToUtf8Bytes(deserializedEmpty)));
        Assert.Equal(ResearchStartIdentity.HashText(legacyEmpty), EvidenceCanonicalJson.ComputeSha256(deserializedEmpty));
        Assert.Equal(EvidenceCanonicalJson.ComputeSha256(new ResearchAdmissionReviews([], [])), EvidenceCanonicalJson.ComputeSha256(deserializedEmpty));

        var savedPlan = new ReviewedSavedPlanDiagnostic(RequestHash, "Legacy saved-plan approval", Cutoff);
        var legacyWithSavedPlan = EvidenceCanonicalJson.SerializeToUtf8Bytes(new
        {
            SignalStudies = Array.Empty<ReviewedSignalStudy>(),
            DiagnosticReplays = Array.Empty<ReviewedResearchReplay>(),
            SavedPlanDiagnostics = new[] { savedPlan }
        });
        var deserializedSavedPlan = EvidenceCanonicalJson.Deserialize<ResearchAdmissionReviews>(legacyWithSavedPlan);
        Assert.Equal(legacyWithSavedPlan, EvidenceCanonicalJson.SerializeToUtf8Bytes(deserializedSavedPlan));
        Assert.Equal(EvidenceCanonicalJson.ComputeSha256(new ResearchAdmissionReviews([], [], [savedPlan])),
            EvidenceCanonicalJson.ComputeSha256(deserializedSavedPlan));

        var policyWithoutMaxDate = new CliDiagnosticStandingPolicy(true, false, "Standing ref");
        Assert.DoesNotContain("maxDevelopmentDate", Encoding.UTF8.GetString(EvidenceCanonicalJson.SerializeToUtf8Bytes(policyWithoutMaxDate)), StringComparison.Ordinal);

        using var owner = new TemporaryFolder();
        var reviewsPath = Path.Combine(owner.Path, "standing-reviews.json");
        await File.WriteAllBytesAsync(reviewsPath, EvidenceCanonicalJson.SerializeToUtf8Bytes(
            new ResearchAdmissionReviews([], [], [], [], policyWithoutMaxDate)));
        var loaded = SqliteResearchTrialRegistry.OpenLocal(owner.Path, Path.Combine(owner.Path, "registry.db"), reviewsPath);
        var admitted = await loaded.ReserveStartAsync(Request("cli-backtest", "loaded-from-file"), default);
        Assert.Equal(ResearchStartState.Pending, admitted.State);
        Assert.True(admitted.Binding.SavedPlanDiagnostic);
    }

    /// <summary>PreviewRequestAsync leaves the trial DB untouched while matching the exact BacktestAsync start that completes end-to-end under StandingDiagnosticPolicy.</summary>
    [Fact]
    public async Task ResearchBacktestCommand_PreviewAndBacktestAsync_CompleteEndToEndUnderStandingPolicy()
    {
        using var owner = new TemporaryFolder();
        try
        {
            var repoRoot = TestRepository.FindRoot();
            var reader = new SimpleYamlReader();
            using var catalogDir = new TemporaryFolder();
            var artifacts = RetiredStrategyFixtures.SetAsideEnabledCatalog(catalogDir.Path, reader);
            var configPath = await CreateFrozenEvidenceCatalogConfigAsync(owner.Path, repoRoot);

            var registryPath = Path.Combine(owner.Path, "research", "research-trials.db");
            const string retryKey = "cli-e2e-standing-key";

            // (a) Preview computes exact request identity without creating or mutating research-trials.db.
            var preview = await ResearchBacktestCommand.PreviewRequestAsync(configPath, retryKey, reader, artifacts, default);
            Assert.False(File.Exists(registryPath));
            Assert.StartsWith("cli-backtest-", preview.StartId, StringComparison.Ordinal);
            Assert.Equal(ResearchStartKind.Portfolio, preview.Kind);
            var previewVariant = Assert.Single(preview.Variants);
            Assert.Equal("etf.buy-and-hold-control", previewVariant.StrategyId);
            Assert.True(previewVariant.DatasetEvidenceFrozen);
            Assert.NotEmpty(previewVariant.DatasetIds);
            Assert.Equal("development", Assert.Single(previewVariant.Partitions).Name);

            var previewJson = ResearchBacktestCommand.SerializePreview(preview);
            using (var doc = JsonDocument.Parse(previewJson))
            {
                var root = doc.RootElement;
                Assert.Equal(preview.StartId, root.GetProperty("startId").GetString());
                Assert.Equal(preview.RequestSha256, root.GetProperty("requestSha256").GetString());
                Assert.Equal("Portfolio", root.GetProperty("kind").GetString());
                Assert.Equal(preview.CodeSha256, root.GetProperty("codeSha256").GetString());
                var jsonVariant = Assert.Single(root.GetProperty("variants").EnumerateArray());
                Assert.Equal("etf.buy-and-hold-control", jsonVariant.GetProperty("strategyId").GetString());
                Assert.Equal(previewVariant.RuleSha256, jsonVariant.GetProperty("ruleSha256").GetString());
                Assert.True(jsonVariant.GetProperty("datasetEvidenceFrozen").GetBoolean());
                Assert.True(jsonVariant.GetProperty("datasetIds").GetArrayLength() > 0);
                Assert.Equal(1, jsonVariant.GetProperty("partitions").GetArrayLength());
            }

            // Unreviewed CLI backtest is refused when standing policy is absent.
            var emptyRegistry = new SqliteResearchTrialRegistry(new(registryPath, ResearchTrialRegistryOpenMode.OpenOrCreate));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ResearchBacktestCommand.BacktestAsync(configPath, "unreviewed-key", reader, artifacts, emptyRegistry, default));

            // (b) Standing policy admits the CLI backtest end-to-end, verifies publication, and commits diagnostic canonical result.
            var standingReviews = new ResearchAdmissionReviews([], [], StandingDiagnosticPolicy: new(
                AllowCliBacktests: true,
                AllowSavedPlans: false,
                ReviewReference: "Operator approval: end-to-end CLI diagnostic test",
                MaxDevelopmentDate: new DateOnly(2026, 6, 30)));
            var standingRegistry = new SqliteResearchTrialRegistry(
                new(registryPath, ResearchTrialRegistryOpenMode.OpenOrCreate), standingReviews);

            var result = await ResearchBacktestCommand.BacktestAsync(configPath, retryKey, reader, artifacts, standingRegistry, default);

            Assert.True(File.Exists(result.ResultPath));
            Assert.True(File.Exists(result.ArtifactManifestPath));
            await BacktestResearchPublication.VerifyAsync(result.ResultPath, default, result.ArtifactManifestPath);

            var ledger = await standingRegistry.ReadLedgerAsync(default);
            var startEntry = ledger.Starts.Single(entry => entry.Start.Binding.Request.StartId == preview.StartId);
            Assert.Equal(ResearchStartState.Admitted, startEntry.Start.State);
            Assert.Equal(preview.RequestSha256, startEntry.Start.Binding.Request.RequestSha256);
            Assert.True(startEntry.Start.Binding.SavedPlanDiagnostic);
            Assert.False(startEntry.Start.Binding.RetrospectiveWishlist);
            Assert.False(startEntry.Start.Binding.DiagnosticReplay);

            var execution = Assert.Single(startEntry.Executions);
            Assert.Equal("completed", execution.State);
            Assert.True(execution.SavedPlanDiagnostic);
            Assert.Equal(result.ResultPath, execution.ArtifactReference);

            var ledgerTrial = Assert.Single(ledger.Trials);
            Assert.Equal(1, ledgerTrial.Trial.FamilyTrialCount);
            Assert.Equal("true", ledgerTrial.Trial.Formulas["research_only_diagnostic"]);
            Assert.Equal("Operator approval: end-to-end CLI diagnostic test", ledgerTrial.Trial.Formulas["diagnostic_review_reference"]);
            Assert.Equal(ResearchHoldoutState.Unopened, ledgerTrial.Trial.HoldoutState);

            var canonical = Assert.Single(ledgerTrial.Results);
            Assert.Equal("development", canonical.Partition);
            Assert.Equal(1m, canonical.Metrics["completed_executions"]);
            Assert.Equal(1m, canonical.Metrics["research_only_diagnostic"]);
            Assert.False(canonical.Metrics.ContainsKey("passed"));

            // Identical retry replays the verified result without registering a second trial.
            var replayed = await ResearchBacktestCommand.BacktestAsync(configPath, retryKey, reader, artifacts, standingRegistry, default);
            Assert.Equal(result.ResultPath, replayed.ResultPath);
            Assert.Single((await standingRegistry.ReadLedgerAsync(default)).Trials);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }

    /// <summary>CLI YAML with universe.retrospective_subset propagates subset metadata through ResearchFileStart.Portfolio and is strictly rejected by CLI and standing policies.</summary>
    [Fact]
    public async Task ResearchFileStart_PropagatesRetrospectiveSubsetAndRejectsCliAndStandingPolicies()
    {
        using var owner = new TemporaryFolder();
        var repoRoot = TestRepository.FindRoot();
        var reader = new SimpleYamlReader();
        using var catalogDir = new TemporaryFolder();
        var artifacts = RetiredStrategyFixtures.SetAsideEnabledCatalog(catalogDir.Path, reader);
        var strategyPath = RetiredStrategyFixtures.Strategy("etf-buy-and-hold-control.bt-v1.yaml");

        var symbolsSha = ResearchStartIdentity.HashText("retrospective-symbols");
        var sourceSha = ResearchStartIdentity.HashText("retrospective-source");
        var originalPlanSha = ResearchStartIdentity.HashText("original-plan");
        var observedAtUtc = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var screenDir = Path.Combine(owner.Path, "screen");
        Directory.CreateDirectory(screenDir);
        var manifestPath = Path.Combine(screenDir, "screen-manifest.json");
        var eligiblePath = Path.Combine(screenDir, "eligible.csv");
        await File.WriteAllTextAsync(eligiblePath, "session_date,ticker\n2023-01-03,ABC\n");
        var eligibleSha = ResearchStartIdentity.HashFile(eligiblePath);
        var manifestJson = JsonSerializer.Serialize(new
        {
            schemaVersion = TradingFlow.Engine.Universe.ResearchScreenManifest.CurrentSchemaVersion,
            codeVersion = TradingFlow.Engine.Universe.ResearchScreenManifest.CodeVersionName,
            from = "2023-01-01",
            to = "2024-01-02",
            inputs = new
            {
                dailyBarsDatasetId = "daily-ds-1",
                exchangeSessionsDatasetId = "sessions-ds-1",
                corporateActionsDatasetId = "actions-ds-1"
            },
            screenRules = new
            {
                minPrice = 5m,
                priceBasis = "prior_close",
                averageSessions = 20,
                minHistorySessions = 20
            },
            outputs = new Dictionary<string, string>
            {
                [TradingFlow.Engine.Universe.ResearchScreenManifest.EligibleListFileName] = eligibleSha
            }
        });
        await File.WriteAllTextAsync(manifestPath, manifestJson);
        var manifestSha = ResearchStartIdentity.HashFile(manifestPath);
        var symbolsPath = Path.Combine(owner.Path, "subset", "symbols.txt");
        var sourcePath = Path.Combine(owner.Path, "subset", "source.json");
        var configPath = Path.Combine(owner.Path, "cli-retrospective-subset.yaml");

        var yaml = $"""
            run_name: cli-retrospective-subset
            mode: backtest
            tickers:
              - ABC

            engine:
              pipeline: tpl
              worker_count: 1
              bounded_capacity: 512
              indicator_warmup_bars: 20
              ticker_timeout_seconds: 60
              fail_fast: false

            time_window:
              type: fixed
              lookback_days: 5
              warmup_lookback_days: 35
              start: 2023-01-03T00:00:00Z
              end: 2024-01-01T05:00:00Z

            market_data:
              provider: evidence_catalog
              download_timeframes:
                - 5m
              derive_from: 5m
              raw_root: {Path.Combine(owner.Path, "raw")}
              normalized_root: {Path.Combine(owner.Path, "norm")}
              results_root: {Path.Combine(owner.Path, "results")}
              cache_policy: use_cache

            providers:
              alpaca:
                data_feed: sip
              evidence_catalog:
                catalog_path: {Path.Combine(owner.Path, "catalog.db")}
                artifact_root: {Path.Combine(owner.Path, "objects")}
                ranked_list_sha256: {eligibleSha}
                daily_dataset: daily-ds-1
                exchange_sessions_dataset: sessions-ds-1
                corporate_actions_dataset: actions-ds-1
                five_minute_datasets:
                  - five-ds-1
                one_minute_datasets:
                  - one-ds-1

            portfolio:
              starting_capital: 10000
              account_risk_budget_pct: 1.0
              max_position_notional_pct: 25
              max_concurrent_positions: 2
              fixed_buy_fee: 1.0
              fixed_sell_fee: 1.0
              max_execution_order_history: 10000
              prevent_overlapping_ticker_positions: true

            signal_source:
              type: internal_candles
              require_signature: false
              secret_env:
              dedupe_window_seconds: 300
              reject_stale_after_seconds: 0

            validation:
              out_of_sample:
                enabled: false
                percent: 0
              walk_forward:
                enabled: false
                window_days: 30
                step_days: 15
              benchmark:
                enabled: false
                ticker: SPY
              data_quality:
                enabled: true
                max_duplicate_bars: 0
                max_invalid_ohlc_bars: 0
                max_zero_volume_pct: 15.0
              bias_risk:
                universe_source: research_screen
                universe_as_of_date:
                price_adjustment_policy: raw

            execution:
              router: simulated
              broker: none
              dry_run: true
              allow_live_orders: false
              order_type: bracket
              allow_extended_hours_trading: false

            news:
              enabled: false
              provider:
                name: none
              veto:
                ttl_minutes: 1440
                negative_threshold: -0.55
              max_articles_per_ticker: 10
              sentiment_timeout_seconds: 3

            artifacts:
              retention_mode: full

            universe:
              mode: resolved_snapshot
              source: research_screen
              resolved_at_utc: 2026-06-15T00:00:00Z
              ranked_membership:
                manifest_path: {manifestPath}
                manifest_sha256: {manifestSha}
              retrospective_subset:
                symbols_path: {symbolsPath}
                symbols_sha256: {symbolsSha}
                source_path: {sourcePath}
                source_sha256: {sourceSha}
                observed_at_utc: {observedAtUtc:O}
                selection_rule: top_liquidity_post_hoc
                original_plan_sha256: {originalPlanSha}

            strategies:
              - {strategyPath}
            """;

        await File.WriteAllTextAsync(configPath, yaml);
        var run = reader.ReadBacktestRun(configPath);
        var strategy = new StrategyRunArtifactValidator(reader, artifacts)
            .ReadAndAuthorizeRuntimeArtifact(strategyPath, StrategySelectionMode.Backtest);

        var start = ResearchFileStart.Portfolio("cli-backtest", "retro-subset-cli", "backtest", RequestHash, Code, run, [strategy]);
        var variant = Assert.Single(start.Variants);
        Assert.Equal("true", variant.Formulas["retrospective_subset"]);
        Assert.Equal(symbolsSha, variant.Formulas["retrospective_subset_sha256"]);
        Assert.Equal(sourceSha, variant.Formulas["retrospective_subset_source_sha256"]);
        Assert.Equal(originalPlanSha, variant.Formulas["retrospective_subset_original_plan_sha256"]);
        Assert.Equal("top_liquidity_post_hoc", variant.Formulas["retrospective_subset_selection_rule"]);
        Assert.Equal(observedAtUtc.ToString("O", CultureInfo.InvariantCulture), variant.Formulas["retrospective_subset_observed_at_utc"]);
        Assert.Contains("retrospective-subset:" + symbolsSha, variant.DatasetIds);
        Assert.Contains("retrospective-subset-source:" + sourceSha, variant.DatasetIds);

        var standing = new CliDiagnosticStandingPolicy(true, true, "Standing policy");
        Assert.NotNull(CliDiagnosticPolicy.Refusal(start, standing, FixedNow, out _));
        Assert.NotNull(CliDiagnosticPolicy.Refusal(start, new ReviewedCliDiagnostic(start.RequestSha256, "Exact CLI", Cutoff), FixedNow));

        var standingRegistry = Registry(owner, new([], [], StandingDiagnosticPolicy: standing), new FixedTimeProvider(FixedNow));
        var standingResult = await standingRegistry.ReserveStartAsync(start, default);
        Assert.Equal(ResearchStartState.Refused, standingResult.State);
        Assert.Empty((await standingRegistry.ReadLedgerAsync(default)).Trials);

        var exactStart = ResearchFileStart.Portfolio("cli-backtest", "retro-subset-cli-exact", "backtest", RequestHash, Code, run, [strategy]);
        var exactRegistry = Registry(owner, new([], [], CliDiagnostics: [new(exactStart.RequestSha256, "Exact CLI", Cutoff)]), new FixedTimeProvider(FixedNow));
        var exactResult = await exactRegistry.ReserveStartAsync(exactStart, default);
        Assert.Equal(ResearchStartState.Refused, exactResult.State);
        Assert.Empty((await exactRegistry.ReadLedgerAsync(default)).Trials);
    }

    /// <summary>Uppercase hex SHA-256 in CliDiagnostics or SavedPlanDiagnostics matches the exact review instead of falling through to StandingDiagnosticPolicy.</summary>
    [Theory]
    [InlineData("cli-backtest")]
    [InlineData("saved-plan")]
    public async Task UppercaseSha256Review_MatchesExactGrantInsteadOfStandingFallback(string route)
    {
        using var owner = new TemporaryFolder();
        var upperHash = RequestHash.ToUpperInvariant();
        var standing = new CliDiagnosticStandingPolicy(true, true, "Standing fallback that must not win");
        var exactCutoff = new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero);

        var reviews = route == "cli-backtest"
            ? new ResearchAdmissionReviews([], [],
                CliDiagnostics: [new(upperHash, "Exact uppercase CLI review", exactCutoff)],
                StandingDiagnosticPolicy: standing)
            : new ResearchAdmissionReviews([], [],
                SavedPlanDiagnostics: [new(upperHash, "Exact uppercase saved-plan review", exactCutoff)],
                StandingDiagnosticPolicy: standing);

        var registry = Registry(owner, reviews, new FixedTimeProvider(FixedNow));
        var admitted = await registry.ReserveStartAsync(Request(route, "upper-match-" + route), default);
        Assert.Equal(ResearchStartState.Pending, admitted.State);
        Assert.True(admitted.Binding.SavedPlanDiagnostic);
        Assert.Equal(exactCutoff, admitted.Binding.ProtectedObservationStartUtc);

        var trial = Assert.Single((await registry.ReadLedgerAsync(default)).Trials).Trial;
        var expectedRef = route == "cli-backtest" ? "Exact uppercase CLI review" : "Exact uppercase saved-plan review";
        Assert.Equal(expectedRef, trial.Formulas["diagnostic_review_reference"]);

        // An invalid uppercase exact review must refuse instead of silently falling through to StandingDiagnosticPolicy.
        using var invalidOwner = new TemporaryFolder();
        var invalidExactReviews = route == "cli-backtest"
            ? new ResearchAdmissionReviews([], [],
                CliDiagnostics: [new(upperHash, "   ", exactCutoff)],
                StandingDiagnosticPolicy: standing)
            : new ResearchAdmissionReviews([], [],
                SavedPlanDiagnostics: [new(upperHash, "   ", exactCutoff)],
                StandingDiagnosticPolicy: standing);
        var invalidRegistry = Registry(invalidOwner, invalidExactReviews, new FixedTimeProvider(FixedNow));
        var refused = await invalidRegistry.ReserveStartAsync(Request(route, "upper-invalid-" + route), default);
        Assert.Equal(ResearchStartState.Refused, refused.State);
        Assert.Empty((await invalidRegistry.ReadLedgerAsync(default)).Trials);
    }

    /// <summary>Duplicate entries within a collection and cross-collection hash conflicts return concrete refusals naming the hash without crashing or falling through.</summary>
    [Theory]
    [InlineData("duplicate-cli")]
    [InlineData("duplicate-saved-plan")]
    [InlineData("conflict-cli-and-replay")]
    [InlineData("conflict-cli-and-saved-plan")]
    [InlineData("conflict-cli-and-study")]
    public async Task DuplicateOrConflictingReviews_ReturnCleanRefusalWithoutCrash(string scenario)
    {
        using var owner = new TemporaryFolder();
        var standing = new CliDiagnosticStandingPolicy(true, true, "Standing policy must not bypass conflicts");
        var artifactHash = ResearchStartIdentity.HashText("artifact");
        var dummyStudy = new ReviewedSignalStudy(RequestHash.ToUpperInvariant(), "synthetic-cli-family",
            ResearchStartIdentity.HashText("cli-rule-0"), "exp-1", ResearchStartIdentity.HashText("trial-def"),
            "res-1", ResearchStartIdentity.HashText("result"), ResearchStartIdentity.HashText("manifest"), "Study ref");

        var reviews = scenario switch
        {
            "duplicate-cli" => new ResearchAdmissionReviews([], [],
                CliDiagnostics: [new(RequestHash, "CLI #1", Cutoff), new(RequestHash.ToUpperInvariant(), "CLI #2", Cutoff)],
                StandingDiagnosticPolicy: standing),
            "duplicate-saved-plan" => new ResearchAdmissionReviews([], [],
                SavedPlanDiagnostics: [new(RequestHash, "Plan #1", Cutoff), new(RequestHash.ToUpperInvariant(), "Plan #2", Cutoff)],
                StandingDiagnosticPolicy: standing),
            "conflict-cli-and-replay" => new ResearchAdmissionReviews([],
                [new(RequestHash.ToUpperInvariant(), artifactHash, "Replay ref", Path.Combine(owner.Path, "orig.json"), Cutoff)],
                CliDiagnostics: [new(RequestHash, "CLI ref", Cutoff)],
                StandingDiagnosticPolicy: standing),
            "conflict-cli-and-saved-plan" => new ResearchAdmissionReviews([], [],
                SavedPlanDiagnostics: [new(RequestHash.ToUpperInvariant(), "Plan ref", Cutoff)],
                CliDiagnostics: [new(RequestHash, "CLI ref", Cutoff)],
                StandingDiagnosticPolicy: standing),
            "conflict-cli-and-study" => new ResearchAdmissionReviews([dummyStudy], [],
                CliDiagnostics: [new(RequestHash, "CLI ref", Cutoff)],
                StandingDiagnosticPolicy: standing),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

        var route = scenario == "duplicate-saved-plan" ? "saved-plan" : "cli-backtest";
        var registry = Registry(owner, reviews, new FixedTimeProvider(FixedNow));
        var start = await registry.ReserveStartAsync(Request(route, "conflict-" + scenario), default);

        Assert.Equal(ResearchStartState.Refused, start.State);
        Assert.NotNull(start.Reason);
        Assert.Contains(RequestHash, start.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(start.Binding.Trials);
        Assert.Empty((await registry.ReadLedgerAsync(default)).Trials);
    }

    /// <summary>RequireReviewedReplay rejects CliDiagnostics grants (regardless of hex case) and duplicate DiagnosticReplays.</summary>
    [Theory]
    [InlineData("cli-lower")]
    [InlineData("cli-upper")]
    [InlineData("duplicate-replay")]
    public void RequireReviewedReplay_RejectsCliDiagnosticGrantAndDuplicateReplays(string scenario)
    {
        using var owner = new TemporaryFolder();
        var artifactPath = Path.Combine(owner.Path, "original-result.json");
        File.WriteAllText(artifactPath, """{"synthetic":true}""");
        var artifactSha = ResearchStartIdentity.HashFile(artifactPath);
        var request = Request("cli-backtest", "replay-reject-" + scenario);

        var reviews = scenario switch
        {
            "cli-lower" => new ResearchAdmissionReviews([], [], CliDiagnostics: [new(RequestHash, "CLI only", Cutoff)]),
            "cli-upper" => new ResearchAdmissionReviews([], [], CliDiagnostics: [new(RequestHash.ToUpperInvariant(), "CLI upper only", Cutoff)]),
            "duplicate-replay" => new ResearchAdmissionReviews([], [
                new(RequestHash, artifactSha, "Replay #1", artifactPath, Cutoff),
                new(RequestHash.ToUpperInvariant(), artifactSha, "Replay #2", artifactPath, Cutoff)
            ]),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

        var registry = Registry(owner, reviews, new FixedTimeProvider(FixedNow));
        Assert.Throws<InvalidDataException>(() => registry.RequireReviewedReplay(request));
    }

    /// <summary>ParseBacktestArgs accepts valid command forms and rejects unknown flags, missing/flag retry values, duplicates, and misplaced flags.</summary>
    [Fact]
    public void ParseBacktestArgs_ValidatesStrictCliGrammar()
    {
        Assert.Equal(new BacktestCliArguments("config.yaml", null, false),
            ResearchBacktestCommand.ParseBacktestArgs(["backtest", "config.yaml"]));
        Assert.Equal(new BacktestCliArguments("config.yaml", null, true),
            ResearchBacktestCommand.ParseBacktestArgs(["backtest", "config.yaml", "--preview-request"]));
        Assert.Equal(new BacktestCliArguments("config.yaml", "retry-1", true),
            ResearchBacktestCommand.ParseBacktestArgs(["backtest", "config.yaml", "--retry-key", "retry-1", "--preview-request"]));
        Assert.Equal(new BacktestCliArguments("config.yaml", "retry-2", true),
            ResearchBacktestCommand.ParseBacktestArgs(["run", "config.yaml", "--preview-request", "--retry-key", "retry-2"]));
        Assert.Equal(new BacktestCliArguments("config.yaml", "retry-3", false),
            ResearchBacktestCommand.ParseBacktestArgs(["config.yaml", "--retry-key", "retry-3"]));

        string[][] invalidCases =
        [
            [],
            ["backtest"],
            ["run"],
            ["--preview-request", "config.yaml"],
            ["backtest", "--preview-request", "config.yaml"],
            ["backtest", "config.yaml", "--preview"],
            ["backtest", "config.yaml", "--dry-run"],
            ["backtest", "config.yaml", "--help"],
            ["backtest", "config.yaml", "extra.yaml"],
            ["backtest", "config.yaml", "--retry-key"],
            ["backtest", "config.yaml", "--retry-key", "   "],
            ["backtest", "config.yaml", "--retry-key", "--preview-request"],
            ["backtest", "config.yaml", "--retry-key", "a", "--retry-key", "b"],
            ["backtest", "config.yaml", "--preview-request", "--preview-request"]
        ];

        foreach (var invalid in invalidCases)
        {
            Assert.Throws<ArgumentException>(() => ResearchBacktestCommand.ParseBacktestArgs(invalid));
        }
    }

    /// <summary>ParseOptimizeArgs accepts valid optimize invocations and rejects --preview-request and unknown options.</summary>
    [Fact]
    public void ParseOptimizeArgs_RejectsPreviewRequestAndUnknownOptions()
    {
        Assert.Equal(new OptimizeCliArguments("opt.yaml", null),
            ResearchBacktestCommand.ParseOptimizeArgs(["optimize", "opt.yaml"]));
        Assert.Equal(new OptimizeCliArguments("opt.yaml", "opt-retry-1"),
            ResearchBacktestCommand.ParseOptimizeArgs(["optimize", "opt.yaml", "--retry-key", "opt-retry-1"]));

        string[][] invalidCases =
        [
            ["optimize"],
            ["optimize", "--preview-request"],
            ["optimize", "opt.yaml", "--preview-request"],
            ["optimize", "opt.yaml", "--preview"],
            ["optimize", "opt.yaml", "--retry-key"],
            ["optimize", "opt.yaml", "--retry-key", "--unknown"],
            ["optimize", "opt.yaml", "--retry-key", "a", "--retry-key", "b"]
        ];

        foreach (var invalid in invalidCases)
        {
            Assert.Throws<ArgumentException>(() => ResearchBacktestCommand.ParseOptimizeArgs(invalid));
        }
    }

    /// <summary>CliDiagnosticPolicy rejects pre-2016 starts, inverted/empty windows, empty variants, and MaxValue dates, and handles EDT vs EST boundaries.</summary>
    [Fact]
    public void CliDiagnosticPolicy_EnforcesFloorWindowBoundsAndNewYorkDstBoundaries()
    {
        // Summer EDT (UTC-4): 2023-07-04 -> exclusive next-day New York midnight is 2023-07-05T04:00:00Z.
        Assert.Equal(new DateTimeOffset(2023, 7, 5, 4, 0, 0, TimeSpan.Zero),
            CliDiagnosticPolicy.NewYorkMidnightNextDayUtc(new DateOnly(2023, 7, 4)));
        // Winter EST (UTC-5): 2023-12-31 -> exclusive next-day New York midnight is 2024-01-01T05:00:00Z.
        Assert.Equal(new DateTimeOffset(2024, 1, 1, 5, 0, 0, TimeSpan.Zero),
            CliDiagnosticPolicy.NewYorkMidnightNextDayUtc(new DateOnly(2023, 12, 31)));
        // Overflow guard on DateOnly.MaxValue.
        Assert.Throws<ArgumentOutOfRangeException>(() => CliDiagnosticPolicy.NewYorkMidnightNextDayUtc(DateOnly.MaxValue));

        var baseRequest = Request("cli-backtest", "policy-edges");
        var baseVariant = baseRequest.Variants[0];
        var standing = new CliDiagnosticStandingPolicy(true, false, "Standing ref");
        var exact = new ReviewedCliDiagnostic(RequestHash, "Exact ref", Cutoff);

        var pre2016 = baseRequest with
        {
            Variants = [baseVariant with { Partitions = [new("development", new DateTimeOffset(2015, 12, 31, 23, 59, 59, TimeSpan.Zero), Cutoff, TimeSpan.Zero)] }]
        };
        Assert.NotNull(CliDiagnosticPolicy.Refusal(pre2016, standing, FixedNow, out _));
        Assert.NotNull(CliDiagnosticPolicy.Refusal(pre2016, exact, FixedNow));

        Assert.Throws<ArgumentException>(() => new ResearchPartitionDefinition("development", Cutoff, Cutoff, TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => new ResearchPartitionDefinition("development", Cutoff, From, TimeSpan.Zero));

        var emptyVariants = baseRequest with { Variants = [] };
        Assert.NotNull(CliDiagnosticPolicy.Refusal(emptyVariants, standing, FixedNow, out _));
        Assert.NotNull(CliDiagnosticPolicy.Refusal(emptyVariants, exact, FixedNow));

        var maxDatePolicy = new CliDiagnosticStandingPolicy(true, false, "Standing ref", DateOnly.MaxValue);
        Assert.NotNull(CliDiagnosticPolicy.Refusal(baseRequest, maxDatePolicy, FixedNow, out _));
    }

    /// <summary>Builds a small frozen SQLite evidence catalog with 30 weekday sessions and writes a matching backtest YAML config.</summary>
    private static async Task<string> CreateFrozenEvidenceCatalogConfigAsync(string root, string repoRoot)
    {
        var catalogPath = Path.Combine(root, "evidence", "catalog.db");
        var artifactRoot = Path.Combine(root, "evidence", "objects");
        Directory.CreateDirectory(Path.GetDirectoryName(catalogPath)!);
        var store = new FileSystemImmutableArtifactStore(new ImmutableArtifactStoreOptions(artifactRoot));
        var catalog = new SqliteEvidenceCatalog(new EvidenceCatalogOptions(catalogPath, EvidenceCatalogOpenMode.BootstrapNew), store);
        var codec = new EvidenceParquetCodec();
        var publisher = new EvidenceParquetPartitionPublisher(codec, store);

        var catalogStamp = new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero);
        var plan = new EvidenceCollectionPlan(catalogStamp, "cli-e2e", RequestHash, Code, "synthetic-collector-v1", "cli-e2e-v1",
        [
            new EvidenceCollectionRequest("bars", "alpaca", "/v2/stocks/bars", ["ABC"],
                new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero), catalogStamp, "sip", "raw", "USD", new DateOnly(2026, 6, 15))
        ]);
        await catalog.RegisterCollectionPlanAsync(plan);
        var rawBytes = Encoding.UTF8.GetBytes("""{"synthetic":"cli-e2e"}""");
        var rawArtifact = new EvidenceArtifactReference(
            new EvidenceContentAddress(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(rawBytes)), rawBytes.Length, "application/json"),
            new EvidenceObjectNamespace("raw/synthetic-cli-e2e"));
        await store.PutIfAbsentAsync(new(rawArtifact), rawBytes);
        var observation = new EvidenceSourceObservation("synthetic-cli-e2e-obs", plan.JobId, plan.LogicalPlanHash, plan.CollectionAttemptHash,
            "bars", "page-1", "alpaca", "/v2/stocks/bars", EvidenceTransportKind.Http, 200, ["ABC"],
            new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero), catalogStamp, "sip", "raw", "USD", new DateOnly(2026, 6, 15),
            null, null, null, catalogStamp, rawArtifact, plan.RunId, plan.ConfigHash, plan.CodeVersion,
            new Dictionary<string, string> { ["content-type"] = "application/json" });
        await catalog.RegisterSourceObservationAsync(observation);
        var source = observation.ToReference();
        var rankedListSha = ResearchStartIdentity.HashText("ABC");

        var startDay = new DateOnly(2026, 4, 20);
        var sessions = new List<DateOnly>();
        for (var day = startDay; sessions.Count < 30; day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                sessions.Add(day);
        }

        var evalStartDay = sessions[28];
        var evalEndExclusiveDay = sessions[29].AddDays(1);
        var evalStartUtc = NyUtc(evalStartDay, 0, 0);
        var evalEndUtc = NyUtc(evalEndExclusiveDay, 0, 0);

        var dailyRows = new List<MarketBarEvidenceRow>();
        var fiveMinuteRows = new List<MarketBarEvidenceRow>();
        var minuteRows = new List<MarketBarEvidenceRow>();
        var sessionRows = new List<ExchangeSessionEvidenceRow>();

        foreach (var day in sessions)
        {
            sessionRows.Add(new(1, "cli-e2e", RequestHash, Code, "alpaca-trading", "alpaca", "XNYS", day,
                NyUtc(day, 4, 0), NyUtc(day, 9, 30), NyUtc(day, 16, 0), NyUtc(day, 20, 0), false,
                "alpaca_official_market_calendar", NyUtc(day, 0, 0),
                [new EvidenceRowSourceAddress(source.ObservationId, source.Artifact.Content.Sha256)]));
            dailyRows.Add(BarRow(source, "ABC", "1d", NyUtc(day, 0, 0), 100m, high: 102m, low: 98m, close: 101m, volume: 1_000_000));

            var openUtc = NyUtc(day, 9, 30);
            for (var slot = 0; slot < 78; slot++)
            {
                var barTime = openUtc.AddMinutes(slot * 5);
                var openPrice = 100m + (slot == 0 ? 0m : 0.2m);
                var closePrice = openPrice + (slot == 0 ? 0.5m : 0.1m);
                fiveMinuteRows.Add(BarRow(source, "ABC", "5m", barTime, openPrice,
                    high: closePrice + 0.5m, low: openPrice - 0.3m, close: closePrice, volume: 20_000));
            }
            minuteRows.Add(BarRow(source, "ABC", "1m", openUtc, 100m, high: 100.5m, low: 99.8m, close: 100.2m, volume: 5_000));
        }

        var dailyDataset = await CommitBarsAsync(catalog, publisher, plan, source, "1d", null, dailyRows);
        var fiveDataset = await CommitBarsAsync(catalog, publisher, plan, source, "5m", rankedListSha, fiveMinuteRows);
        var minuteDataset = await CommitBarsAsync(catalog, publisher, plan, source, "1m", rankedListSha, minuteRows);
        var sessionsDataset = await CommitSessionsAsync(catalog, publisher, plan, source, startDay, evalEndExclusiveDay, sessionRows);

        var strategyPath = RetiredStrategyFixtures.Strategy("etf-buy-and-hold-control.bt-v1.yaml");
        var rawRoot = Path.Combine(root, "run", "raw");
        var normalizedRoot = Path.Combine(root, "run", "normalized");
        var resultsRoot = Path.Combine(root, "run", "results");
        var configPath = Path.Combine(root, "cli-diagnostic-e2e.yaml");

        var yaml = $"""
            run_name: cli-diagnostic-e2e
            mode: backtest
            tickers:
              - ABC

            engine:
              pipeline: tpl
              worker_count: 1
              bounded_capacity: 512
              indicator_warmup_bars: 20
              allow_late_warmup: false
              ticker_timeout_seconds: 120
              max_retained_replay_bars: 50000
              max_strategy_work_items: 1000
              max_retained_candidates: 10000
              fail_fast: true

            time_window:
              type: fixed
              lookback_days: 5
              warmup_lookback_days: 35
              start: {evalStartUtc:O}
              end: {evalEndUtc:O}

            market_data:
              provider: evidence_catalog
              download_timeframes:
                - 1d
              derive_from: 1d
              raw_root: {rawRoot}
              normalized_root: {normalizedRoot}
              results_root: {resultsRoot}
              cache_policy: use_cache

            providers:
              alpaca:
                data_feed: sip
              evidence_catalog:
                catalog_path: {catalogPath}
                artifact_root: {artifactRoot}
                ranked_list_sha256: {rankedListSha}
                daily_dataset: {dailyDataset.DatasetId}
                exchange_sessions_dataset: {sessionsDataset.DatasetId}
                five_minute_datasets:
                  - {fiveDataset.DatasetId}
                one_minute_datasets:
                  - {minuteDataset.DatasetId}

            portfolio:
              starting_capital: 10000
              account_risk_budget_pct: 1.0
              max_position_notional_pct: 25
              max_concurrent_positions: 2
              fixed_buy_fee: 1.0
              fixed_sell_fee: 1.0
              max_execution_order_history: 10000
              prevent_overlapping_ticker_positions: true
              max_bar_participation_pct: 5.0
              sec_fee_rate: 0.0000278
              finra_taf_per_share: 0.000166
              finra_taf_cap: 8.30

            signal_source:
              type: internal_candles
              require_signature: false
              secret_env:
              dedupe_window_seconds: 300
              reject_stale_after_seconds: 0

            validation:
              out_of_sample:
                enabled: false
                percent: 0
              walk_forward:
                enabled: false
                window_days: 30
                step_days: 15
              benchmark:
                enabled: false
                ticker: SPY
              data_quality:
                enabled: true
                max_duplicate_bars: 0
                max_invalid_ohlc_bars: 0
                max_zero_volume_pct: 15.0
              bias_risk:
                universe_source: research_screen
                universe_as_of_date:
                price_adjustment_policy: raw

            execution:
              router: simulated
              broker: none
              dry_run: true
              allow_live_orders: false
              order_type: bracket
              allow_extended_hours_trading: false

            news:
              enabled: false
              provider:
                name: none
              veto:
                ttl_minutes: 1440
                negative_threshold: -0.55
              max_articles_per_ticker: 10
              sentiment_timeout_seconds: 3

            artifacts:
              retention_mode: full

            universe:
              mode: resolved_snapshot
              source: research_screen
              resolved_at_utc: 2026-06-15T00:00:00Z
              daily_eligibility:
                min_price: 1
                price_basis: prior_close
                average_sessions: 1
                min_history_sessions: 1

            strategies:
              - {strategyPath}
            """;

        await File.WriteAllTextAsync(configPath, yaml);
        return configPath;
    }

    /// <summary>Creates one as-traded SIP bar row matching the test catalog's run, config, and code metadata.</summary>
    private static MarketBarEvidenceRow BarRow(EvidenceSourceReference source, string symbol, string timeframe, DateTimeOffset start,
        decimal open, decimal high, decimal low, decimal close, long volume)
    {
        var length = timeframe switch { "1d" => TimeSpan.FromDays(1), "1m" => TimeSpan.FromMinutes(1), _ => TimeSpan.FromMinutes(5) };
        return new(1, "cli-e2e", RequestHash, Code, "sip", "sec-" + symbol.ToLowerInvariant(), symbol, start, start + length, timeframe,
            EvidenceFixedDecimal.ToPriceUnits(open), EvidenceFixedDecimal.ToPriceUnits(high), EvidenceFixedDecimal.ToPriceUnits(low),
            EvidenceFixedDecimal.ToPriceUnits(close), null, volume, null, "raw", "USD", start, start + length,
            [new EvidenceRowSourceAddress(source.ObservationId, source.Artifact.Content.Sha256)]);
    }

    /// <summary>Publishes and commits a synthetic bar dataset into the test SQLite evidence catalog.</summary>
    private static async Task<EvidenceDatasetManifest> CommitBarsAsync(SqliteEvidenceCatalog catalog,
        EvidenceParquetPartitionPublisher publisher, EvidenceCollectionPlan plan, EvidenceSourceReference source, string timeframe,
        string? rankedListSha256, IReadOnlyList<MarketBarEvidenceRow> rows)
    {
        var first = rows.Min(row => row.BarStartUtc);
        var last = rows.Max(row => row.BarEndUtc);
        var provenance = new EvidencePartitionProvenance("alpaca", "/v2/stocks/bars", "sip", "raw", "USD",
            DateOnly.FromDateTime(first.UtcDateTime), ["sec-abc"], [], ["ABC"], timeframe, first, last);
        var partition = await publisher.PublishMarketBarsAsTradedAsync(new EvidenceParquetPartitionRequest(
            $"bars-{timeframe}-{Guid.NewGuid():N}", EvidenceDatasetKind.MarketBarsAsTraded, 1, provenance, [source],
            plan.RunId, plan.ConfigHash, "synthetic-normalizer-v1", plan.CodeVersion, new EvidenceQualityReport(),
            new EvidenceObjectNamespace("normalized/synthetic-cli-e2e")), rows);
        var attributes = rankedListSha256 is null ? null : new Dictionary<string, string> { ["ranked_list_sha256"] = rankedListSha256 };
        var dataset = EvidenceParquetPartitionPublisher.BuildDatasetManifest(EvidenceDatasetKind.MarketBarsAsTraded, 1,
            plan.CreatedAtUtc.AddMinutes(1), plan.JobId, plan.LogicalPlanHash, plan.ConfigHash, plan.CodeVersion,
            "synthetic-normalizer-v1", "sip", [partition], new EvidenceQualityReport(), attributes);
        await catalog.CommitDatasetAsync(dataset);
        return dataset;
    }

    /// <summary>Publishes and commits a synthetic XNYS exchange-session dataset into the test SQLite evidence catalog.</summary>
    private static async Task<EvidenceDatasetManifest> CommitSessionsAsync(SqliteEvidenceCatalog catalog,
        EvidenceParquetPartitionPublisher publisher, EvidenceCollectionPlan plan, EvidenceSourceReference source, DateOnly from,
        DateOnly toExclusive, IReadOnlyList<ExchangeSessionEvidenceRow> rows)
    {
        var provenance = new EvidencePartitionProvenance("alpaca", "/v2/calendar", "alpaca-trading", "raw", "USD", from,
            [], [], ["US_EQUITIES"], "session",
            new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            new DateTimeOffset(toExclusive.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        var partition = await publisher.PublishExchangeSessionsAsync(new EvidenceParquetPartitionRequest(
            $"sessions-{Guid.NewGuid():N}", EvidenceDatasetKind.ExchangeSessions, 1, provenance, [source],
            plan.RunId, plan.ConfigHash, "synthetic-normalizer-v1", plan.CodeVersion, new EvidenceQualityReport(),
            new EvidenceObjectNamespace("normalized/synthetic-cli-e2e-sessions")), rows);
        var dataset = EvidenceParquetPartitionPublisher.BuildDatasetManifest(EvidenceDatasetKind.ExchangeSessions, 1,
            plan.CreatedAtUtc.AddMinutes(1), plan.JobId, plan.LogicalPlanHash, plan.ConfigHash, plan.CodeVersion,
            "synthetic-normalizer-v1", "alpaca-trading", [partition], new EvidenceQualityReport());
        await catalog.CommitDatasetAsync(dataset);
        return dataset;
    }

    /// <summary>Converts a New York market wall-clock timestamp to UTC.</summary>
    private static DateTimeOffset NyUtc(DateOnly day, int hour, int minute) =>
        new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(new TimeOnly(hour, minute), DateTimeKind.Unspecified), NewYork), TimeSpan.Zero);

    /// <summary>Opens a temporary test registry with explicit deployment reviews and optional deterministic UTC clock.</summary>
    private static SqliteResearchTrialRegistry Registry(TemporaryFolder owner, ResearchAdmissionReviews? reviews = null, TimeProvider? clock = null) =>
        new(new(Path.Combine(owner.Path, "registry.db"), ResearchTrialRegistryOpenMode.OpenOrCreate), reviews, clock);

    /// <summary>Builds a deterministic frozen portfolio research start for policy and registry tests.</summary>
    private static FrozenResearchStart Request(string route, string key, DateTimeOffset? endUtc = null)
    {
        var variant = new FrozenResearchVariant(
            "v0",
            "synthetic-cli-family",
            "Synthetic CLI diagnostic hypothesis",
            ResearchStartIdentity.HashText("cli-rule-0"),
            ["frozen-synthetic-dataset"],
            new Dictionary<string, string> { ["market_clock"] = "America/New_York", ["stored_clock"] = "UTC" },
            new Dictionary<string, string> { ["basis"] = "frozen" },
            new Dictionary<string, decimal> { ["threshold"] = 1m },
            new Dictionary<string, string> { ["cost"] = "synthetic 5 bps" },
            [new("development", From, endUtc ?? Cutoff, TimeSpan.Zero)],
            "completed_executions",
            ["missing required evidence"]);
        return new(ResearchStartIdentity.StartId(route, key), ResearchStartKind.Portfolio, RequestHash, Code, [variant],
            new Dictionary<string, string[]> { ["backtest"] = [variant.VariantKey] });
    }

    /// <summary>Provides a deterministic UTC clock so future-boundary tests do not depend on wall-clock timing.</summary>
    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
