using System.Net;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Payments.UnitTests.Infrastructure.Stripe;

public sealed class StripeReconcilerTests
{
    [Fact]
    public async Task ReconcileAsync_discovers_missed_payout_checks_immutable_fields_and_tracks_in_transit_payouts()
    {
        var now = new DateTime(2026, 12, 18, 15, 0, 0, DateTimeKind.Utc);
        var accountId = Guid.NewGuid();
        var account = new StripeAccountSnapshot(
            accountId, ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active,
            "stripe/test/webhook-secret", "stripe/test/api-key");

        var existingCaptureId = Guid.NewGuid();
        var store = new StubReconciliationStore
        {
            LastSyncedUntil = now.AddMinutes(-30),
            RouteCurrencies = ["USD"],
            ExistingMovements = new Dictionary<string, StoredMovementSnapshot>(StringComparer.Ordinal)
            {
                ["txn_existing_cap"] = new(
                    existingCaptureId,
                    "txn_existing_cap",
                    ProviderTransactionType.Capture,
                    ProviderTransactionDirection.Incoming,
                    100.00m,
                    "USD",
                    3.20m,
                    "cs_existing",
                    "pi_existing")
            },
            StalePendingSessions =
            [
                new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "cs_expired_stale", now.AddHours(-2))
            ]
        };

        var httpHandler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;

            if (path == "/v1/balance")
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {"object":"balance","livemode":false,"available":[{"amount":3000,"currency":"usd"}],"pending":[{"amount":680,"currency":"usd"}]}
                    """);
            }
            if (path == "/v1/payouts" && query.Contains("status=pending", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"list","data":[]}""");
            }
            if (path == "/v1/payouts" && query.Contains("status=in_transit", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {"object":"list","data":[{"id":"po_transit_1","object":"payout","status":"in_transit","amount":6000,"currency":"usd"}]}
                    """);
            }
            if (path == "/v1/balance_transactions")
            {
                // Deliberately report 9500 (disagrees with stored 100.00 USD capture) to trigger Critical ImmutableFieldDisagreement!
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {"object":"list","data":[{"id":"txn_existing_cap","object":"balance_transaction","amount":9500,"currency":"usd","fee":320,"type":"charge","created":1797595200}]}
                    """);
            }
            if (path == "/v1/checkout/sessions/cs_expired_stale")
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"id":"cs_expired_stale","object":"checkout.session","status":"expired"}""");
            }
            if (path == "/v1/checkout/sessions")
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"list","data":[]}""");
            if (path == "/v1/refunds")
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"list","data":[]}""");
            if (path == "/v1/disputes")
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"list","data":[]}""");
            if (path == "/v1/payouts")
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {"object":"list","data":[{"id":"po_paid_missed","object":"payout","status":"paid","amount":2000,"currency":"usd","arrival_date":1797595250,"balance_transaction":{"id":"txn_po_missed","object":"balance_transaction","amount":-2000,"currency":"usd","fee":0,"created":1797595250} }]}
                    """);
            }

            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var reconciler = CreateReconciler([account], store, new StubSecretResolver("sk_test_123"), httpHandler, now);
        var outcomeResult = await reconciler.ReconcileAsync(accountId, ReconciliationRunKind.LedgerVsProvider, CancellationToken.None);

        outcomeResult.IsError.Should().BeFalse();
        var outcome = outcomeResult.Value;
        outcome.Status.Should().Be(ReconciliationRunStatus.Completed);
        outcome.SyncedUntilUtc.Should().Be(now);
        outcome.StaleExpiredSessionIds.Should().ContainSingle().Which.Should().Be(Guid.Parse("11111111-1111-1111-1111-111111111111"));

        var discoveredPayout = outcome.DiscoveredActions.Should().ContainSingle().Subject
            .Should().BeOfType<NormalizedWebhookAction.ProviderPayoutPaid>().Subject;
        discoveredPayout.ExternalPayoutId.Should().Be("po_paid_missed");
        discoveredPayout.ExternalTransactionId.Should().Be("txn_po_missed");
        discoveredPayout.Amount.Should().Be(20.00m);

        outcome.Findings.Should().ContainSingle(f =>
            f.Severity == ReconciliationFindingSeverity.Critical
            && f.Kind == "ImmutableFieldDisagreement"
            && f.AggregateId == existingCaptureId);

        var usdBalance = outcome.ObservedBalances!.Should().ContainSingle(b => b.Currency == "USD").Subject;
        usdBalance.Available.Should().Be(30.00m);
        usdBalance.Blocked.Should().Be(6.80m);
        usdBalance.InTransitOutbound.Should().Be(60.00m);

        // Balance drift evaluation matches when Ledger ProviderAsset == 96.80 (96.80 - 60.00 in_transit == 36.80 available+pending)
        ReconciliationBalanceDriftHelper.Evaluate(
            accountId,
            "stripe",
            new Dictionary<string, decimal> { ["USD"] = 96.80m },
            outcome.ObservedBalances!).Should().BeEmpty();

        // Balance drift flags Critical when unexpected delta exists
        ReconciliationBalanceDriftHelper.Evaluate(
            accountId,
            "stripe",
            new Dictionary<string, decimal> { ["USD"] = 110.00m },
            outcome.ObservedBalances!)
            .Should().ContainSingle(f => f.Severity == ReconciliationFindingSeverity.Critical && f.Kind == "BalanceDrift");
    }

    [Fact]
    public async Task ReconcileAsync_auto_degrades_on_livemode_mismatch_or_401_handles_429_without_degrade_and_recovers_when_healthy()
    {
        var now = new DateTime(2026, 12, 18, 15, 0, 0, DateTimeKind.Utc);
        var accountId = Guid.NewGuid();
        var liveAccount = new StripeAccountSnapshot(
            accountId, ProviderEnvironment.Live, "acct_live", ProviderAccountStatus.Active,
            "stripe/live/webhook-secret", "stripe/live/api-key");

        // 1. Live account with livemode=false probe response -> AutoDegrade + EnvironmentMismatch
        var mismatchHandler = new StubHttpMessageHandler((_, _) =>
            StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"balance","livemode":false,"available":[],"pending":[]}"""));
        var mismatchOutcome = (await CreateReconciler([liveAccount], new StubReconciliationStore(), new StubSecretResolver("sk_live"), mismatchHandler, now)
            .ReconcileAsync(accountId, ReconciliationRunKind.ProviderHealth, CancellationToken.None)).Value;
        mismatchOutcome.HealthAction.Should().Be(ProviderAccountHealthAction.AutoDegrade);
        mismatchOutcome.Findings.Should().ContainSingle(f => f.Kind == "EnvironmentMismatch" && f.Severity == ReconciliationFindingSeverity.Critical);

        // 2. 401 Unauthorized -> AutoDegrade + ProviderAuthenticationFailed
        var unauthHandler = new StubHttpMessageHandler((_, _) =>
            StubHttpMessageHandler.JsonResponse(HttpStatusCode.Unauthorized, """{"error":{"message":"Invalid API Key"}}"""));
        var unauthOutcome = (await CreateReconciler([liveAccount], new StubReconciliationStore(), new StubSecretResolver("sk_bad"), unauthHandler, now)
            .ReconcileAsync(accountId, ReconciliationRunKind.ProviderHealth, CancellationToken.None)).Value;
        unauthOutcome.HealthAction.Should().Be(ProviderAccountHealthAction.AutoDegrade);
        unauthOutcome.Findings.Should().ContainSingle(f => f.Kind == "ProviderAuthenticationFailed");

        // 3. 429 TooManyRequests -> RateLimited=true, HealthAction=None
        var rlHandler = new StubHttpMessageHandler((_, _) =>
            StubHttpMessageHandler.JsonResponse(HttpStatusCode.TooManyRequests, """{"error":{"message":"Rate limit"}}"""));
        var rlOutcome = (await CreateReconciler([liveAccount], new StubReconciliationStore(), new StubSecretResolver("sk_live"), rlHandler, now)
            .ReconcileAsync(accountId, ReconciliationRunKind.ProviderHealth, CancellationToken.None)).Value;
        rlOutcome.RateLimited.Should().BeTrue();
        rlOutcome.HealthAction.Should().Be(ProviderAccountHealthAction.None);

        // 4. Degraded account with healthy livemode=true probe -> TryRecover
        var degradedAccount = liveAccount with { Status = ProviderAccountStatus.Degraded };
        var healthyHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/balance")
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"balance","livemode":true,"available":[],"pending":[]}""");
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"list","data":[]}""");
        });
        var recoverOutcome = (await CreateReconciler([degradedAccount], new StubReconciliationStore(), new StubSecretResolver("sk_live"), healthyHandler, now)
            .ReconcileAsync(accountId, ReconciliationRunKind.ProviderHealth, CancellationToken.None)).Value;
        recoverOutcome.Status.Should().Be(ReconciliationRunStatus.Completed);
        recoverOutcome.HealthAction.Should().Be(ProviderAccountHealthAction.TryRecover);
    }

    [Fact]
    public async Task ReconcileAsync_refund_and_dispute_reinstatement_with_returned_fee_produce_zero_immutable_field_disagreements()
    {
        var now = new DateTime(2026, 12, 18, 15, 0, 0, DateTimeKind.Utc);
        var accountId = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();
        var account = new StripeAccountSnapshot(
            accountId, ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active,
            "stripe/test/webhook-secret", "stripe/test/api-key");

        var store = new StubReconciliationStore
        {
            LastSyncedUntil = now.AddMinutes(-30),
            RouteCurrencies = ["USD"],
            ExistingMovements = new Dictionary<string, StoredMovementSnapshot>(StringComparer.Ordinal)
            {
                ["txn_ref_fee"] = new(
                    Guid.NewGuid(),
                    "txn_ref_fee",
                    ProviderTransactionType.Refund,
                    ProviderTransactionDirection.Outgoing,
                    25.00m,
                    "USD",
                    0.75m,
                    "re_fee_1",
                    "pi_fee_1"),
                ["txn_dp_reinstate_fee"] = new(
                    Guid.NewGuid(),
                    "txn_dp_reinstate_fee",
                    ProviderTransactionType.DisputeReinstatement,
                    ProviderTransactionDirection.Incoming,
                    40.00m,
                    "USD",
                    15.00m,
                    "dp_fee_1",
                    "pi_fee_1")
            }
        };

        var httpHandler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;

            if (path == "/v1/balance")
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"balance","livemode":false,"available":[],"pending":[]}""");
            if (path == "/v1/payouts")
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"list","data":[]}""");
            if (path == "/v1/balance_transactions")
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {"object":"list","data":[
                        {"id":"txn_ref_fee","object":"balance_transaction","amount":-2500,"currency":"usd","fee":-75,"type":"refund","created":1797595200},
                        {"id":"txn_dp_reinstate_fee","object":"balance_transaction","amount":4000,"currency":"usd","fee":-1500,"type":"adjustment","reporting_category":"dispute_reversal","created":1797595210}
                    ]}
                    """);
            }
            if (path == "/v1/refunds")
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {"object":"list","data":[
                        {"id":"re_fee_1","object":"refund","status":"succeeded","amount":2500,"currency":"usd","payment_intent":"pi_fee_1","charge":"ch_fee_1","created":1797595200,
                         "balance_transaction":{"id":"txn_ref_fee","object":"balance_transaction","amount":-2500,"currency":"usd","fee":-75,"created":1797595200}}
                    ]}
                    """);
            }
            if (path == "/v1/disputes")
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {"object":"list","data":[
                        {"id":"dp_fee_1","object":"dispute","status":"won","amount":4000,"currency":"usd","reason":"fraudulent","payment_intent":"pi_fee_1","charge":"ch_fee_1","created":1797595100,
                         "balance_transactions":[
                            {"id":"txn_dp_reinstate_fee","object":"balance_transaction","amount":4000,"currency":"usd","fee":-1500,"reporting_category":"dispute_reversal","created":1797595210}
                         ]}
                    ]}
                    """);
            }
            if (path == "/v1/checkout/sessions")
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"list","data":[]}""");

            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var reconciler = CreateReconciler(
            [account],
            store,
            new StubSecretResolver("sk_test_123"),
            httpHandler,
            now,
            (_, pi, ch) => pi == "pi_fee_1" || ch == "ch_fee_1"
                ? new StripePurchaseLookupResult(purchaseId, "USD")
                : null);

        var outcomeResult = await reconciler.ReconcileAsync(accountId, ReconciliationRunKind.LedgerVsProvider, CancellationToken.None);

        outcomeResult.IsError.Should().BeFalse();
        var outcome = outcomeResult.Value;
        outcome.Status.Should().Be(ReconciliationRunStatus.Completed);
        outcome.Findings.Should().NotContain(f => f.Kind == "ImmutableFieldDisagreement");
        outcome.HealthAction.Should().NotBe(ProviderAccountHealthAction.AutoDegrade);
        outcome.AccountHealthy.Should().BeTrue();
    }

    [Fact]
    public async Task ReconcileAsync_paginates_across_multiple_pages_using_starting_after()
    {
        var now = new DateTime(2026, 12, 18, 15, 0, 0, DateTimeKind.Utc);
        var accountId = Guid.NewGuid();
        var account = new StripeAccountSnapshot(
            accountId, ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active,
            "stripe/test/webhook-secret", "stripe/test/api-key");

        var seenBtCursors = new List<string?>();
        var httpHandler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;

            if (path == "/v1/balance")
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"balance","livemode":false,"available":[],"pending":[]}""");
            if (path == "/v1/balance_transactions")
            {
                if (!query.Contains("starting_after=", StringComparison.Ordinal))
                {
                    seenBtCursors.Add(null);
                    return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                        {"object":"list","has_more":true,"data":[{"id":"txn_page_1","object":"balance_transaction","amount":1000,"currency":"usd","fee":30,"type":"charge","created":1797595200}]}
                        """);
                }

                if (query.Contains("starting_after=txn_page_1", StringComparison.Ordinal))
                {
                    seenBtCursors.Add("txn_page_1");
                    return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                        {"object":"list","has_more":false,"data":[{"id":"txn_page_2","object":"balance_transaction","amount":2000,"currency":"usd","fee":60,"type":"charge","created":1797595210}]}
                        """);
                }
            }
            if (path == "/v1/payouts" || path == "/v1/checkout/sessions" || path == "/v1/refunds" || path == "/v1/disputes")
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"list","has_more":false,"data":[]}""");

            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var reconciler = CreateReconciler([account], new StubReconciliationStore { LastSyncedUntil = now.AddMinutes(-30) }, new StubSecretResolver("sk_test_123"), httpHandler, now);
        var outcomeResult = await reconciler.ReconcileAsync(accountId, ReconciliationRunKind.LedgerVsProvider, CancellationToken.None);

        outcomeResult.IsError.Should().BeFalse();
        seenBtCursors.Should().Equal([null, "txn_page_1"]);
        outcomeResult.Value.TransactionsChecked.Should().Be(2);
    }

    [Fact]
    public async Task ReconcileAsync_propagates_caller_cancellation_token_without_swallowing_into_provider_unavailable()
    {
        var now = new DateTime(2026, 12, 18, 15, 0, 0, DateTimeKind.Utc);
        var accountId = Guid.NewGuid();
        var account = new StripeAccountSnapshot(
            accountId, ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active,
            "stripe/test/webhook-secret", "stripe/test/api-key");

        using var cts = new CancellationTokenSource();
        var httpHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/balance")
            {
                cts.Cancel();
                throw new TaskCanceledException("Caller canceled.", null, cts.Token);
            }
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"list","data":[]}""");
        });

        var reconciler = CreateReconciler([account], new StubReconciliationStore(), new StubSecretResolver("sk_test_123"), httpHandler, now);

        var act = async () => await reconciler.ReconcileAsync(accountId, ReconciliationRunKind.ProviderHealth, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ReconcileAsync_with_null_watermark_queries_from_utcNow_minus_24h_minus_15m()
    {
        var now = new DateTime(2026, 12, 18, 15, 0, 0, DateTimeKind.Utc);
        var expectedStartUnix = new DateTimeOffset(now.AddHours(-24).AddMinutes(-15)).ToUnixTimeSeconds();
        var accountId = Guid.NewGuid();
        var account = new StripeAccountSnapshot(
            accountId, ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active,
            "stripe/test/webhook-secret", "stripe/test/api-key");

        var observedGteByPath = new Dictionary<string, string>(StringComparer.Ordinal);
        var httpHandler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = WebUtility.UrlDecode(req.RequestUri.Query);

            if (path == "/v1/balance")
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"balance","livemode":false,"available":[],"pending":[]}""");

            if (path is "/v1/balance_transactions" or "/v1/checkout/sessions" or "/v1/refunds" or "/v1/disputes"
                || (path == "/v1/payouts" && !query.Contains("status=", StringComparison.Ordinal)))
            {
                var marker = "created[gte]=";
                var idx = query.IndexOf(marker, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    var valStart = idx + marker.Length;
                    var valEnd = query.IndexOf('&', valStart);
                    observedGteByPath[path] = valEnd >= 0 ? query[valStart..valEnd] : query[valStart..];
                }
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"list","has_more":false,"data":[]}""");
            }

            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"object":"list","has_more":false,"data":[]}""");
        });

        var store = new StubReconciliationStore { LastSyncedUntil = null };
        var reconciler = CreateReconciler([account], store, new StubSecretResolver("sk_test_123"), httpHandler, now);

        var outcome = await reconciler.ReconcileAsync(accountId, ReconciliationRunKind.LedgerVsProvider, CancellationToken.None);

        outcome.IsError.Should().BeFalse();
        var expected = expectedStartUnix.ToString();
        observedGteByPath.Should().ContainKeys(
            "/v1/balance_transactions",
            "/v1/checkout/sessions",
            "/v1/refunds",
            "/v1/disputes",
            "/v1/payouts");
        observedGteByPath.Values.Should().AllBeEquivalentTo(expected);
    }

    private static StripeReconciler CreateReconciler(
        IReadOnlyList<StripeAccountSnapshot> accounts,
        IReconciliationStore store,
        IPaymentSecretResolver secrets,
        HttpMessageHandler handler,
        DateTime utcNow,
        Func<Guid, string?, string?, StripePurchaseLookupResult?>? findPurchase = null)
    {
        var opts = new StripeOptions
        {
            SuccessUrl = "https://app.example.com/success?session_id={CHECKOUT_SESSION_ID}",
            CancelUrl = "https://app.example.com/cancel",
            MaxNetworkRetries = 0
        };
        var clientFactory = new StripeClientFactory(new StubHttpClientFactory(handler), opts);
        var lookup = new StubLookup(accounts, findPurchase);
        var clock = new FixedClock(utcNow);
        var normalizer = new StripeEventNormalizer(
            lookup, secrets, clientFactory, opts, clock, NullLogger<StripeEventNormalizer>.Instance);
        return new StripeReconciler(
            lookup, secrets, clientFactory, normalizer, store, opts, clock, NullLogger<StripeReconciler>.Instance);
    }

    private sealed class StubLookup(
        IReadOnlyList<StripeAccountSnapshot> accounts,
        Func<Guid, string?, string?, StripePurchaseLookupResult?>? findPurchase = null) : IStripeWebhookLookup
    {
        public Task<IReadOnlyList<StripeAccountSnapshot>> GetStripeAccountsAsync(CancellationToken ct) =>
            Task.FromResult(accounts);
        public Task<StripeSessionExpectation?> GetSessionExpectationAsync(Guid? checkoutSessionId, Guid providerAccountId, string? externalCheckoutId, CancellationToken ct) =>
            Task.FromResult<StripeSessionExpectation?>(null);
        public Task<StripePurchaseLookupResult?> FindPurchaseByPaymentIntentOrChargeAsync(Guid providerAccountId, string? paymentIntentId, string? chargeId, CancellationToken ct) =>
            Task.FromResult(findPurchase?.Invoke(providerAccountId, paymentIntentId, chargeId));
    }

    private sealed class StubReconciliationStore : IReconciliationStore
    {
        public DateTime? LastSyncedUntil { get; init; }
        public IReadOnlyList<string> RouteCurrencies { get; init; } = [];
        public IReadOnlyDictionary<string, StoredMovementSnapshot> ExistingMovements { get; init; } =
            new Dictionary<string, StoredMovementSnapshot>(StringComparer.Ordinal);
        public IReadOnlyList<StalePendingCheckoutSnapshot> StalePendingSessions { get; init; } = [];

        public Task<DateTime?> GetLastSyncedUntilAsync(Guid providerAccountId, CancellationToken ct) =>
            Task.FromResult(LastSyncedUntil);
        public Task<IReadOnlyDictionary<string, StoredMovementSnapshot>> FindMovementsByExternalIdsAsync(Guid providerAccountId, IReadOnlyCollection<string> externalTransactionIds, CancellationToken ct) =>
            Task.FromResult(ExistingMovements);
        public Task<IReadOnlyList<StalePendingCheckoutSnapshot>> ListPendingCheckoutSessionsForProviderAsync(Guid providerAccountId, DateTime createdBeforeUtc, int limit, CancellationToken ct) =>
            Task.FromResult(StalePendingSessions);
        public Task<IReadOnlyList<string>> ListEnabledRouteCurrenciesAsync(Guid providerAccountId, CancellationToken ct) =>
            Task.FromResult(RouteCurrencies);
        public Task<IReadOnlySet<string>> ListUnresolvedUnappliedCaptureDisputeIdsAsync(Guid providerAccountId, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));
        public Task<int> AutoResolveUnappliedCaptureDisputeFindingsAsync(Guid providerAccountId, IReadOnlyCollection<string> disputeIds, DateTime resolvedAt, CancellationToken ct) =>
            Task.FromResult(0);
        public Task<int> EscalateStaleUnappliedCaptureDisputeFindingsAsync(Guid providerAccountId, Guid currentRunId, DateTime cycleStartedAtUtc, DateTime escalatedAtUtc, CancellationToken ct) =>
            Task.FromResult(0);

        public Task<IReadOnlyList<ReconciliationAccountTarget>> ListActiveOrDegradedAccountsAsync(string? providerName, Guid? providerAccountId, CancellationToken ct) => throw new NotImplementedException();
        public Task CreateRunAsync(Guid runId, Guid? providerAccountId, ReconciliationRunKind kind, DateTime startedAt, string triggeredBy, CancellationToken ct) => throw new NotImplementedException();
        public Task CompleteRunAsync(Guid runId, ReconciliationRunStatus status, DateTime finishedAt, string? countsJson, CancellationToken ct) => throw new NotImplementedException();
        public Task AddFindingsAsync(Guid runId, IReadOnlyList<NewReconciliationFinding> findings, CancellationToken ct) => throw new NotImplementedException();
        public Task<Guid> RecordAnomalyRunAsync(Guid providerAccountId, ReconciliationRunKind kind, string triggeredBy, IReadOnlyList<NewReconciliationFinding> findings, DateTime now, CancellationToken ct) => throw new NotImplementedException();
        public Task<bool> HasUnresolvedCriticalHealthOrDriftFindingsAsync(Guid providerAccountId, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyDictionary<string, decimal>> GetLedgerProviderAssetBalancesAsync(Guid providerAccountId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ReconciliationRunDto?> GetRunAsync(Guid runId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ReconciliationRunPage> ListRunsAsync(Guid? providerAccountId, ReconciliationRunKind? kind, int page, int pageSize, CancellationToken ct) => throw new NotImplementedException();
        public Task<ReconciliationFindingPage> ListFindingsAsync(Guid? runId, Guid? providerAccountId, ReconciliationFindingSeverity? severity, bool? unresolvedOnly, int page, int pageSize, CancellationToken ct) => throw new NotImplementedException();
        public Task<ReconciliationFindingDto?> ResolveFindingAsync(Guid findingId, Guid resolvedByUserId, DateTime resolvedAt, CancellationToken ct) => throw new NotImplementedException();
    }

    private sealed class StubSecretResolver(string key) : IPaymentSecretResolver
    {
        public Task<ErrorOr<string>> ResolveAsync(string secretName, bool bypassCache = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<ErrorOr<string>>(key);
    }

    private sealed class FixedClock(DateTime now) : IClock
    {
        public DateTime Now => now;
    }
}
