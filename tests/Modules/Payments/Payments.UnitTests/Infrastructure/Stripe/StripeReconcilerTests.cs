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

    private static StripeReconciler CreateReconciler(
        IReadOnlyList<StripeAccountSnapshot> accounts,
        IReconciliationStore store,
        IPaymentSecretResolver secrets,
        HttpMessageHandler handler,
        DateTime utcNow)
    {
        var opts = new StripeOptions
        {
            SuccessUrl = "https://app.example.com/success?session_id={CHECKOUT_SESSION_ID}",
            CancelUrl = "https://app.example.com/cancel",
            MaxNetworkRetries = 0
        };
        var clientFactory = new StripeClientFactory(new StubHttpClientFactory(handler), opts);
        var lookup = new StubLookup(accounts);
        var clock = new FixedClock(utcNow);
        var normalizer = new StripeEventNormalizer(
            lookup, secrets, clientFactory, opts, clock, NullLogger<StripeEventNormalizer>.Instance);
        return new StripeReconciler(
            lookup, secrets, clientFactory, normalizer, store, opts, clock, NullLogger<StripeReconciler>.Instance);
    }

    private sealed class StubLookup(IReadOnlyList<StripeAccountSnapshot> accounts) : IStripeWebhookLookup
    {
        public Task<IReadOnlyList<StripeAccountSnapshot>> GetStripeAccountsAsync(CancellationToken ct) =>
            Task.FromResult(accounts);
        public Task<StripeSessionExpectation?> GetSessionExpectationAsync(Guid? checkoutSessionId, Guid providerAccountId, string? externalCheckoutId, CancellationToken ct) =>
            Task.FromResult<StripeSessionExpectation?>(null);
        public Task<StripePurchaseLookupResult?> FindPurchaseByPaymentIntentOrChargeAsync(Guid providerAccountId, string? paymentIntentId, string? chargeId, CancellationToken ct) =>
            Task.FromResult<StripePurchaseLookupResult?>(null);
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
