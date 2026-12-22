using System.Net;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Payments.UnitTests.Infrastructure.Stripe;

public sealed class StripeEventNormalizerTests
{
    private const string WebhookSecret = "whsec_test_secret_123456";
    private const string RotatedSecret = "whsec_rotated_secret_7890";

    [Fact]
    public async Task VerifyAsync_distinguishes_missing_stale_invalid_rotated_and_valid_signatures()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var accountId = Guid.NewGuid();
        var account = new StripeAccountSnapshot(
            accountId, ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active,
            "stripe/test/webhook-secret", "stripe/test/api-key");

        var payload = """
            {
              "id": "evt_test_1",
              "object": "event",
              "api_version": "2020-08-27",
              "created": 1797595200,
              "livemode": false,
              "type": "checkout.session.completed",
              "data": { "object": { "id": "cs_test_1", "object": "checkout.session" } }
            }
            """;
        var rawBody = System.Text.Encoding.UTF8.GetBytes(payload);

        var normalizer = CreateNormalizer([account], null, new StubSecretResolver(WebhookSecret, WebhookSecret),
            new StubHttpMessageHandler((_, _) => throw new InvalidOperationException()), now);

        // Missing header
        var missing = await normalizer.VerifyAsync(new Dictionary<string, string>(), rawBody, null, CancellationToken.None);
        missing.FirstError.Code.Should().Be("Webhook.MissingSignature");

        // Stale signature (older than 300s tolerance)
        var staleSig = StripeTestSignatures.Sign(payload, WebhookSecret, now.AddSeconds(-400));
        var stale = await normalizer.VerifyAsync(
            new Dictionary<string, string> { ["Stripe-Signature"] = staleSig }, rawBody, null, CancellationToken.None);
        stale.FirstError.Code.Should().Be("Webhook.StaleSignature");

        // Invalid signature (forged, even with stale timestamp!)
        var forgedStaleSig = StripeTestSignatures.Sign(payload, "whsec_wrong", now.AddSeconds(-400));
        var invalid = await normalizer.VerifyAsync(
            new Dictionary<string, string> { ["Stripe-Signature"] = forgedStaleSig }, rawBody, null, CancellationToken.None);
        invalid.FirstError.Code.Should().Be("Webhook.InvalidSignature");

        // Valid signature (also verifies throwOnApiVersionMismatch: false with 2020-08-27 api_version)
        var validSig = StripeTestSignatures.Sign(payload, WebhookSecret, now.AddSeconds(-10));
        var valid = await normalizer.VerifyAsync(
            new Dictionary<string, string> { ["Stripe-Signature"] = validSig }, rawBody, null, CancellationToken.None);
        valid.IsError.Should().BeFalse();
        valid.Value.ProviderAccountId.Should().Be(accountId);
        valid.Value.ExternalEventId.Should().Be("evt_test_1");
        valid.Value.EventType.Should().Be("checkout.session.completed");
        valid.Value.ExternalObjectId.Should().Be("cs_test_1");
        valid.Value.Environment.Should().Be(ProviderEnvironment.Test);
        valid.Value.Livemode.Should().BeFalse();

        // Secret rotation: cached secret fails, bypassCache: true resolves rotated secret
        var rotatedNormalizer = CreateNormalizer([account], null,
            new StubSecretResolver(WebhookSecret, RotatedSecret),
            new StubHttpMessageHandler((_, _) => throw new InvalidOperationException()), now);
        var rotatedSig = StripeTestSignatures.Sign(payload, RotatedSecret, now);
        var rotated = await rotatedNormalizer.VerifyAsync(
            new Dictionary<string, string> { ["Stripe-Signature"] = rotatedSig }, rawBody, null, CancellationToken.None);
        rotated.IsError.Should().BeFalse();
        rotated.Value.ProviderAccountId.Should().Be(accountId);
    }

    [Fact]
    public async Task VerifyAsync_rejects_test_event_when_only_live_account_is_configured()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var liveAccount = new StripeAccountSnapshot(
            Guid.NewGuid(), ProviderEnvironment.Live, "acct_live", ProviderAccountStatus.Active,
            "stripe/live/webhook-secret", "stripe/live/api-key");

        var payload = """
            {
              "id": "evt_test_only",
              "object": "event",
              "created": 1797595200,
              "livemode": false,
              "type": "checkout.session.completed",
              "data": { "object": { "id": "cs_test_only", "object": "checkout.session" } }
            }
            """;
        var rawBody = System.Text.Encoding.UTF8.GetBytes(payload);
        var sig = StripeTestSignatures.Sign(payload, WebhookSecret, now);

        var normalizer = CreateNormalizer([liveAccount], null, new StubSecretResolver(WebhookSecret, WebhookSecret),
            new StubHttpMessageHandler((_, _) => throw new InvalidOperationException()), now);

        var result = await normalizer.VerifyAsync(
            new Dictionary<string, string> { ["Stripe-Signature"] = sig }, rawBody, null, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Webhook.InvalidSignature");
    }

    [Fact]
    public async Task NormalizeAsync_extracts_Adaptive_Pricing_presentment_details_and_computes_FxRate()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var accountId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var account = new StripeAccountSnapshot(
            accountId, ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active,
            "stripe/test/webhook-secret", "stripe/test/api-key");
        var expectation = new StripeSessionExpectation(
            sessionId, 100.00m, "USD", "USD", PresentmentMode.Adaptive, CheckoutSessionStatus.Pending);

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            req.RequestUri!.PathAndQuery.Should().Contain("/v1/payment_intents/pi_adapt_1");
            req.RequestUri.PathAndQuery.Should().Contain("expand");
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "pi_adapt_1",
                  "object": "payment_intent",
                  "latest_charge": {
                    "id": "ch_adapt_1",
                    "object": "charge",
                    "balance_transaction": {
                      "id": "txn_adapt_1",
                      "object": "balance_transaction",
                      "amount": 10000,
                      "currency": "usd",
                      "fee": 320,
                      "net": 9680,
                      "created": 1797595200
                    }
                  }
                }
                """);
        });

        var payload = $$"""
            {
              "id": "evt_adapt_1",
              "object": "event",
              "created": 1797595200,
              "livemode": false,
              "type": "checkout.session.completed",
              "data": {
                "object": {
                  "id": "cs_adapt_1",
                  "object": "checkout.session",
                  "client_reference_id": "{{sessionId:D}}",
                  "payment_status": "paid",
                  "payment_intent": "pi_adapt_1",
                  "amount_total": 10000,
                  "currency": "usd",
                  "presentment_details": {
                    "presentment_amount": 15200,
                    "presentment_currency": "jpy"
                  }
                }
              }
            }
            """;

        var normalizer = CreateNormalizer([account], expectation, new StubSecretResolver("sk_test", "sk_test"), handler, now);
        var result = await normalizer.NormalizeAsync(
            new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_adapt_1",
                "checkout.session.completed", "cs_adapt_1", ProviderEnvironment.Test, false, 1, now, null, null, payload),
            CancellationToken.None);

        result.IsError.Should().BeFalse();
        var capture = result.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.ExactCapture>().Subject;
        capture.CheckoutSessionId.Should().Be(sessionId);
        capture.ExternalTransactionId.Should().Be("txn_adapt_1");
        capture.ExternalPaymentId.Should().Be("pi_adapt_1");
        capture.SettlementGross.Should().Be(100.00m);
        capture.SettlementCurrency.Should().Be("USD");
        capture.ProviderFee.Should().Be(3.20m);
        capture.PresentmentAmount.Should().Be(15200m);
        capture.PresentmentCurrency.Should().Be("JPY");
        capture.FxRate.Should().Be(152.00000000m);
        capture.VerifiedLatePayment.Should().BeFalse();
    }

    [Fact]
    public async Task NormalizeAsync_routes_confirmed_gross_or_currency_mismatch_to_Critical_UnappliedReceipt_and_fails_on_null_BalanceTransaction()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var accountId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var account = new StripeAccountSnapshot(
            accountId, ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active,
            "stripe/test/webhook-secret", "stripe/test/api-key");
        var expectation = new StripeSessionExpectation(
            sessionId, 100.00m, "USD", "USD", PresentmentMode.Exact, CheckoutSessionStatus.Pending);

        var payload = $$"""
            {
              "id": "evt_mismatch_1",
              "object": "event",
              "created": 1797595200,
              "livemode": false,
              "type": "checkout.session.completed",
              "data": {
                "object": {
                  "id": "cs_mismatch_1",
                  "object": "checkout.session",
                  "client_reference_id": "{{sessionId:D}}",
                  "payment_status": "paid",
                  "payment_intent": "pi_mismatch_1",
                  "amount_total": 8000,
                  "currency": "usd"
                }
              }
            }
            """;

        // 1. Confirmed gross mismatch -> Critical UnappliedReceipt with ExpireLinkedSession = true
        var mismatchHandler = new StubHttpMessageHandler((_, _) => StubHttpMessageHandler.JsonResponse(
            HttpStatusCode.OK, """
            {
              "id": "pi_mismatch_1",
              "object": "payment_intent",
              "latest_charge": {
                "id": "ch_mismatch_1",
                "object": "charge",
                "balance_transaction": {
                  "id": "txn_mismatch_1",
                  "object": "balance_transaction",
                  "amount": 8000,
                  "currency": "usd",
                  "fee": 250,
                  "net": 7750,
                  "created": 1797595200
                }
              }
            }
            """));

        var mismatchResult = await CreateNormalizer([account], expectation, new StubSecretResolver("sk_test", "sk_test"), mismatchHandler, now)
            .NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_mismatch_1",
                "checkout.session.completed", "cs_mismatch_1", ProviderEnvironment.Test, false, 1, now, null, null, payload),
                CancellationToken.None);

        mismatchResult.IsError.Should().BeFalse();
        var unapplied = mismatchResult.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.UnappliedReceipt>().Subject;
        unapplied.Severity.Should().Be("Critical");
        unapplied.ExpireLinkedSession.Should().BeTrue();
        unapplied.CheckoutSessionId.Should().Be(sessionId);
        unapplied.Amount.Should().Be(80.00m);

        // 2. Null BalanceTransaction -> returns error for outbox/sweeper retry
        var nullBtHandler = new StubHttpMessageHandler((_, _) => StubHttpMessageHandler.JsonResponse(
            HttpStatusCode.OK, """
            {
              "id": "pi_mismatch_1",
              "object": "payment_intent",
              "latest_charge": {
                "id": "ch_mismatch_1",
                "object": "charge",
                "balance_transaction": null
              }
            }
            """));

        var nullBtResult = await CreateNormalizer([account], expectation, new StubSecretResolver("sk_test", "sk_test"), nullBtHandler, now)
            .NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_mismatch_1",
                "checkout.session.completed", "cs_mismatch_1", ProviderEnvironment.Test, false, 1, now, null, null, payload),
                CancellationToken.None);

        nullBtResult.IsError.Should().BeTrue();
        nullBtResult.FirstError.Code.Should().Be("Stripe.BalanceTransactionPending");
    }

    [Fact]
    public async Task NormalizeAsync_ignores_unpaid_and_unsubscribed_events_and_handles_expiry_and_async_success()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var accountId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var account = new StripeAccountSnapshot(
            accountId, ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active,
            "stripe/test/webhook-secret", "stripe/test/api-key");
        var expectation = new StripeSessionExpectation(
            sessionId, 50.00m, "USD", "USD", PresentmentMode.Exact, CheckoutSessionStatus.Pending);

        var normalizer = CreateNormalizer([account], expectation, new StubSecretResolver("sk_test", "sk_test"),
            new StubHttpMessageHandler((_, _) => StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "pi_async_1",
                  "object": "payment_intent",
                  "latest_charge": {
                    "id": "ch_async_1",
                    "object": "charge",
                    "balance_transaction": {
                      "id": "txn_async_1",
                      "object": "balance_transaction",
                      "amount": 5000,
                      "currency": "usd",
                      "fee": 175,
                      "net": 4825,
                      "created": 1797595200
                    }
                  }
                }
                """)), now);

        // unpaid -> Ignored
        var unpaidJson = $$"""{"id":"evt_u","object":"event","created":1797595200,"livemode":false,"type":"checkout.session.completed","data":{"object":{"id":"cs_u","object":"checkout.session","client_reference_id":"{{sessionId:D}}","payment_status":"unpaid"} } }""";
        var unpaid = await normalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_u",
            "checkout.session.completed", "cs_u", ProviderEnvironment.Test, false, 1, now, null, null, unpaidJson), CancellationToken.None);
        unpaid.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.Ignored>();

        // unsubscribed -> Ignored
        var unsubJson = """{"id":"evt_pi","object":"event","created":1797595200,"livemode":false,"type":"payment_intent.succeeded","data":{"object":{"id":"pi_1","object":"payment_intent"}}}""";
        var unsub = await normalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_pi",
            "payment_intent.succeeded", "pi_1", ProviderEnvironment.Test, false, 1, now, null, null, unsubJson), CancellationToken.None);
        unsub.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.Ignored>();

        // async_payment_failed -> CheckoutExpired
        var failedJson = $$"""{"id":"evt_f","object":"event","created":1797595200,"livemode":false,"type":"checkout.session.async_payment_failed","data":{"object":{"id":"cs_f","object":"checkout.session","client_reference_id":"{{sessionId:D}}"} } }""";
        var failed = await normalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_f",
            "checkout.session.async_payment_failed", "cs_f", ProviderEnvironment.Test, false, 1, now, null, null, failedJson), CancellationToken.None);
        var expired = failed.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.CheckoutExpired>().Subject;
        expired.CheckoutSessionId.Should().Be(sessionId);
        expired.FailureReason.Should().Be("async_payment_failed");

        // async_payment_succeeded -> ExactCapture with VerifiedLatePayment = true
        var asyncOkJson = $$"""{"id":"evt_a","object":"event","created":1797595200,"livemode":false,"type":"checkout.session.async_payment_succeeded","data":{"object":{"id":"cs_a","object":"checkout.session","client_reference_id":"{{sessionId:D}}","payment_status":"paid","payment_intent":"pi_async_1","amount_total":5000,"currency":"usd"} } }""";
        var asyncOk = await normalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_a",
            "checkout.session.async_payment_succeeded", "cs_a", ProviderEnvironment.Test, false, 1, now, null, null, asyncOkJson), CancellationToken.None);
        var cap = asyncOk.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.ExactCapture>().Subject;
        cap.VerifiedLatePayment.Should().BeTrue();
    }

    [Fact]
    public async Task NormalizeAsync_normalizes_refund_succeeded_failed_legacy_charge_refunded_and_unapplied_fallback()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var accountId = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();
        var refundId = Guid.NewGuid();
        var account = new StripeAccountSnapshot(
            accountId, ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active,
            "stripe/test/webhook-secret", "stripe/test/api-key");

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/refunds/re_ok_1")
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {
                      "id": "re_ok_1",
                      "object": "refund",
                      "amount": 4000,
                      "currency": "usd",
                      "payment_intent": "pi_refund_1",
                      "status": "succeeded",
                      "reason": "requested_by_customer",
                      "balance_transaction": {
                        "id": "txn_re_1",
                        "object": "balance_transaction",
                        "amount": -4000,
                        "currency": "usd",
                        "fee": -120,
                        "net": -3880,
                        "created": 1797595300
                      }
                    }
                    """);
            }
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var options = new StripeOptions { MaxNetworkRetries = 0 };
        var normalizer = new StripeEventNormalizer(
            new StubWebhookLookup([account], null, new StripePurchaseLookupResult(purchaseId, "USD")),
            new StubSecretResolver("sk_test", "sk_test"),
            new StripeClientFactory(new StubHttpClientFactory(handler), options),
            options,
            new FixedClock(now),
            NullLogger<StripeEventNormalizer>.Instance);

        // 1. refund.updated (succeeded) with returned fee (-120 -> +1.20)
        var refundUpdatedJson = $$"""{"id":"evt_ru_1","object":"event","created":1797595300,"livemode":false,"type":"refund.updated","data":{"object":{"id":"re_ok_1","object":"refund","amount":4000,"currency":"usd","payment_intent":"pi_refund_1","status":"succeeded","reason":"requested_by_customer","metadata":{"refund_id":"{{refundId:D}}"} } } }""";
        var ruRes = await normalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_ru_1",
            "refund.updated", "re_ok_1", ProviderEnvironment.Test, false, 1, now, null, null, refundUpdatedJson), CancellationToken.None);
        var notice = ruRes.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.RefundNotice>().Subject;
        notice.PurchaseId.Should().Be(purchaseId);
        notice.RefundId.Should().Be(refundId);
        notice.Status.Should().Be(NormalizedRefundNoticeStatus.Succeeded);
        notice.Amount.Should().Be(40.00m);
        notice.ProviderFeeRefunded.Should().Be(1.20m);
        notice.ExternalTransactionId.Should().Be("txn_re_1");

        // 2. refund.failed
        var refundFailedJson = $$"""{"id":"evt_rf_1","object":"event","created":1797595310,"livemode":false,"type":"refund.failed","data":{"object":{"id":"re_fail_1","object":"refund","amount":4000,"currency":"usd","payment_intent":"pi_refund_1","status":"failed","failure_reason":"expired_or_canceled_card","metadata":{"refund_id":"{{refundId:D}}"} } } }""";
        var rfRes = await normalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_rf_1",
            "refund.failed", "re_fail_1", ProviderEnvironment.Test, false, 1, now, null, null, refundFailedJson), CancellationToken.None);
        var failedNotice = rfRes.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.RefundNotice>().Subject;
        failedNotice.Status.Should().Be(NormalizedRefundNoticeStatus.Failed);
        failedNotice.FailureReason.Should().Be("expired_or_canceled_card");

        // 3. legacy charge.refunded
        var chargeRefundedJson = """{"id":"evt_cr_1","object":"event","created":1797595320,"livemode":false,"type":"charge.refunded","data":{"object":{"id":"ch_1","object":"charge","payment_intent":"pi_refund_1","refunds":{"object":"list","data":[{"id":"re_ok_1","object":"refund","amount":4000,"currency":"usd","payment_intent":"pi_refund_1","status":"succeeded","reason":"duplicate"}]}}}}""";
        var crRes = await normalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_cr_1",
            "charge.refunded", "ch_1", ProviderEnvironment.Test, false, 1, now, null, null, chargeRefundedJson), CancellationToken.None);
        crRes.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.RefundNotice>()
            .Which.ExternalRefundId.Should().Be("re_ok_1");

        // 4. unapplied-capture refund (no Purchase row) -> ProviderAnomaly Critical (no infinite sweeper loop)
        var unappliedNormalizer = new StripeEventNormalizer(
            new StubWebhookLookup([account], null, purchase: null),
            new StubSecretResolver("sk_test", "sk_test"),
            new StripeClientFactory(new StubHttpClientFactory(handler), options),
            options,
            new FixedClock(now),
            NullLogger<StripeEventNormalizer>.Instance);
        var unappliedRes = await unappliedNormalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_ru_2",
            "refund.updated", "re_ok_1", ProviderEnvironment.Test, false, 1, now, null, null, refundUpdatedJson), CancellationToken.None);
        unappliedRes.IsError.Should().BeFalse();
        unappliedRes.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.ProviderAnomaly>()
            .Which.Severity.Should().Be("Critical");
    }

    [Fact]
    public async Task NormalizeAsync_normalizes_dispute_lifecycle_events_and_unapplied_or_currency_mismatch_anomalies()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var accountId = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();
        var account = new StripeAccountSnapshot(
            accountId, ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active,
            "stripe/test/webhook-secret", "stripe/test/api-key");

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/disputes/dp_api_1")
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {
                      "id": "dp_api_1",
                      "object": "dispute",
                      "amount": 10000,
                      "currency": "usd",
                      "payment_intent": "pi_disp_1",
                      "reason": "fraudulent",
                      "status": "needs_response",
                      "created": 1797595200,
                      "balance_transactions": [
                        {
                          "id": "txn_dw_api_1",
                          "object": "balance_transaction",
                          "amount": -10000,
                          "currency": "usd",
                          "fee": 1500,
                          "net": -11500,
                          "reporting_category": "dispute",
                          "created": 1797595210
                        }
                      ]
                    }
                    """);
            }
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var options = new StripeOptions { MaxNetworkRetries = 0 };
        var normalizer = new StripeEventNormalizer(
            new StubWebhookLookup([account], null, new StripePurchaseLookupResult(purchaseId, "USD")),
            new StubSecretResolver("sk_test", "sk_test"),
            new StripeClientFactory(new StubHttpClientFactory(handler), options),
            options,
            new FixedClock(now),
            NullLogger<StripeEventNormalizer>.Instance);

        // 1. charge.dispute.created -> DisputeOpened
        var createdJson = """{"id":"evt_dc_1","object":"event","created":1797595200,"livemode":false,"type":"charge.dispute.created","data":{"object":{"id":"dp_1","object":"dispute","amount":10000,"currency":"usd","payment_intent":"pi_disp_1","charge":"ch_disp_1","reason":"fraudulent","status":"needs_response","created":1797595200}}}""";
        var dcRes = await normalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_dc_1",
            "charge.dispute.created", "dp_1", ProviderEnvironment.Test, false, 1, now, null, null, createdJson), CancellationToken.None);
        var opened = dcRes.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.DisputeOpened>().Subject;
        opened.PurchaseId.Should().Be(purchaseId);
        opened.ExternalDisputeId.Should().Be("dp_1");
        opened.Amount.Should().Be(100.00m);
        opened.Currency.Should().Be("USD");
        opened.Reason.Should().Be("fraudulent");

        // 2. charge.dispute.funds_withdrawn with embedded BalanceTransactions
        var withdrawnJson = """{"id":"evt_dw_1","object":"event","created":1797595210,"livemode":false,"type":"charge.dispute.funds_withdrawn","data":{"object":{"id":"dp_1","object":"dispute","amount":10000,"currency":"usd","payment_intent":"pi_disp_1","reason":"fraudulent","status":"needs_response","created":1797595200,"balance_transactions":[{"id":"txn_dw_1","object":"balance_transaction","amount":-10000,"currency":"usd","fee":1500,"net":-11500,"reporting_category":"dispute","created":1797595210}]}}}""";
        var dwRes = await normalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_dw_1",
            "charge.dispute.funds_withdrawn", "dp_1", ProviderEnvironment.Test, false, 1, now, null, null, withdrawnJson), CancellationToken.None);
        var withdrawn = dwRes.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.DisputeFundsWithdrawn>().Subject;
        withdrawn.ExternalTransactionId.Should().Be("txn_dw_1");
        withdrawn.Amount.Should().Be(100.00m);
        withdrawn.ProviderDisputeFee.Should().Be(15.00m);

        // 3. charge.dispute.funds_withdrawn hydrating via DisputeService.GetAsync when payload omits BalanceTransactions
        var withdrawnApiJson = """{"id":"evt_dw_api","object":"event","created":1797595210,"livemode":false,"type":"charge.dispute.funds_withdrawn","data":{"object":{"id":"dp_api_1","object":"dispute","amount":10000,"currency":"usd","payment_intent":"pi_disp_1","reason":"fraudulent","status":"needs_response","created":1797595200}}}""";
        var dwApiRes = await normalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_dw_api",
            "charge.dispute.funds_withdrawn", "dp_api_1", ProviderEnvironment.Test, false, 1, now, null, null, withdrawnApiJson), CancellationToken.None);
        var withdrawnApi = dwApiRes.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.DisputeFundsWithdrawn>().Subject;
        withdrawnApi.ExternalTransactionId.Should().Be("txn_dw_api_1");
        withdrawnApi.ProviderDisputeFee.Should().Be(15.00m);

        // 4. charge.dispute.funds_reinstated with fee refund (fee = -1500 -> +15.00)
        var reinstatedJson = """{"id":"evt_dr_1","object":"event","created":1797595220,"livemode":false,"type":"charge.dispute.funds_reinstated","data":{"object":{"id":"dp_1","object":"dispute","amount":10000,"currency":"usd","payment_intent":"pi_disp_1","reason":"fraudulent","status":"won","created":1797595200,"balance_transactions":[{"id":"txn_dw_1","object":"balance_transaction","amount":-10000,"currency":"usd","fee":1500,"reporting_category":"dispute","created":1797595210},{"id":"txn_dr_1","object":"balance_transaction","amount":10000,"currency":"usd","fee":-1500,"reporting_category":"dispute_reversal","created":1797595220}]}}}""";
        var drRes = await normalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_dr_1",
            "charge.dispute.funds_reinstated", "dp_1", ProviderEnvironment.Test, false, 1, now, null, null, reinstatedJson), CancellationToken.None);
        var reinstated = drRes.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.DisputeFundsReinstated>().Subject;
        reinstated.ExternalTransactionId.Should().Be("txn_dr_1");
        reinstated.Amount.Should().Be(100.00m);
        reinstated.ProviderFeeRefunded.Should().Be(15.00m);

        // 5. charge.dispute.closed -> Won / Lost / Ignored
        var closedWonJson = """{"id":"evt_dwon_1","object":"event","created":1797595230,"livemode":false,"type":"charge.dispute.closed","data":{"object":{"id":"dp_1","object":"dispute","amount":10000,"currency":"usd","payment_intent":"pi_disp_1","reason":"fraudulent","status":"warning_closed","created":1797595200}}}""";
        var dwonRes = await normalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_dwon_1",
            "charge.dispute.closed", "dp_1", ProviderEnvironment.Test, false, 1, now, null, null, closedWonJson), CancellationToken.None);
        dwonRes.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.DisputeClosed>()
            .Which.Outcome.Should().Be(DisputeStatus.Won);

        var closedLostJson = """{"id":"evt_dlost_1","object":"event","created":1797595240,"livemode":false,"type":"charge.dispute.closed","data":{"object":{"id":"dp_1","object":"dispute","amount":10000,"currency":"usd","payment_intent":"pi_disp_1","reason":"fraudulent","status":"lost","created":1797595200}}}""";
        var dlostRes = await normalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_dlost_1",
            "charge.dispute.closed", "dp_1", ProviderEnvironment.Test, false, 1, now, null, null, closedLostJson), CancellationToken.None);
        dlostRes.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.DisputeClosed>()
            .Which.Outcome.Should().Be(DisputeStatus.Lost);

        // 6. Currency mismatch -> Critical ProviderAnomaly
        var mismatchCurrencyJson = """{"id":"evt_dcur_1","object":"event","created":1797595245,"livemode":false,"type":"charge.dispute.created","data":{"object":{"id":"dp_cur","object":"dispute","amount":10000,"currency":"eur","payment_intent":"pi_disp_1","reason":"fraudulent","status":"needs_response","created":1797595200}}}""";
        var dcurRes = await normalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_dcur_1",
            "charge.dispute.created", "dp_cur", ProviderEnvironment.Test, false, 1, now, null, null, mismatchCurrencyJson), CancellationToken.None);
        dcurRes.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.ProviderAnomaly>()
            .Which.FindingKind.Should().Be("DisputeCurrencyMismatch");

        // 7. Unapplied capture dispute -> Warning ProviderAnomaly with structured disputeId (prevents sweeper infinite loop)
        var unappliedNormalizer = new StripeEventNormalizer(
            new StubWebhookLookup([account], null, purchase: null),
            new StubSecretResolver("sk_test", "sk_test"),
            new StripeClientFactory(new StubHttpClientFactory(handler), options),
            options,
            new FixedClock(now),
            NullLogger<StripeEventNormalizer>.Instance);
        var unappliedRes = await unappliedNormalizer.NormalizeAsync(new StoredProviderWebhook(Guid.NewGuid(), "stripe", accountId, "evt_dc_unapp",
            "charge.dispute.created", "dp_1", ProviderEnvironment.Test, false, 1, now, null, null, createdJson), CancellationToken.None);
        var anomaly = unappliedRes.Value.Should().ContainSingle().Which.Should().BeOfType<NormalizedWebhookAction.ProviderAnomaly>().Subject;
        anomaly.Severity.Should().Be("Warning");
        anomaly.FindingKind.Should().Be("UnappliedCaptureDispute");
        anomaly.Detail.Should().StartWith("[disputeId=dp_1]");
    }

    private static StripeEventNormalizer CreateNormalizer(
        IReadOnlyList<StripeAccountSnapshot> accounts,
        StripeSessionExpectation? expectation,
        IPaymentSecretResolver secretResolver,
        StubHttpMessageHandler handler,
        DateTime now)
    {
        var options = new StripeOptions { MaxNetworkRetries = 0 };
        return new StripeEventNormalizer(
            new StubWebhookLookup(accounts, expectation),
            secretResolver,
            new StripeClientFactory(new StubHttpClientFactory(handler), options),
            options,
            new FixedClock(now),
            NullLogger<StripeEventNormalizer>.Instance);
    }

    private sealed class StubWebhookLookup(
        IReadOnlyList<StripeAccountSnapshot> accounts,
        StripeSessionExpectation? expectation,
        StripePurchaseLookupResult? purchase = null) : IStripeWebhookLookup
    {
        public Task<IReadOnlyList<StripeAccountSnapshot>> GetStripeAccountsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(accounts);

        public Task<StripeSessionExpectation?> GetSessionExpectationAsync(
            Guid? checkoutSessionId, Guid providerAccountId, string? externalCheckoutId, CancellationToken cancellationToken) =>
            Task.FromResult(expectation);

        public Task<StripePurchaseLookupResult?> FindPurchaseByPaymentIntentOrChargeAsync(
            Guid providerAccountId, string? paymentIntentId, string? chargeId, CancellationToken cancellationToken) =>
            Task.FromResult(purchase);
    }

    [Fact]
    public async Task NormalizeAsync_maps_payout_paid_failed_canceled_and_in_transit_events()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var accountId = Guid.NewGuid();
        var account = new StripeAccountSnapshot(
            accountId, ProviderEnvironment.Test, "acct_test", ProviderAccountStatus.Active,
            "stripe/test/webhook-secret", "stripe/test/api-key");

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/balance_transactions/txn_po_1")
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {"id":"txn_po_1","object":"balance_transaction","amount":-25000,"currency":"usd","fee":250,"net":-25250,"created":1797595300}
                    """);
            }
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var normalizer = CreateNormalizer([account], null, new StubSecretResolver("sk_test", "sk_test"), handler, now);

        var paidWebhook = new StoredProviderWebhook(
            Guid.NewGuid(), "stripe", accountId, "evt_po_paid_1", "payout.paid", "po_1",
            ProviderEnvironment.Test, false, 1, now, null, null,
            """
            {"id":"evt_po_paid_1","object":"event","created":1797595300,"livemode":false,"type":"payout.paid","data":{"object":{"id":"po_1","object":"payout","status":"paid","amount":25000,"currency":"usd","balance_transaction":"txn_po_1","arrival_date":1797595300}}}
            """);

        var paidActions = (await normalizer.NormalizeAsync(paidWebhook, CancellationToken.None)).Value;
        var paid = paidActions.Should().ContainSingle().Subject.Should().BeOfType<NormalizedWebhookAction.ProviderPayoutPaid>().Subject;
        paid.ExternalPayoutId.Should().Be("po_1");
        paid.ExternalTransactionId.Should().Be("txn_po_1");
        paid.Amount.Should().Be(250.00m);
        paid.ProviderFee.Should().Be(2.50m);
        paid.Currency.Should().Be("USD");

        foreach (var (type, status, expectedSeverity, expectedKind) in new[]
        {
            ("payout.failed", "failed", "Critical", "ProviderPayoutFailed"),
            ("payout.canceled", "canceled", "Warning", "ProviderPayoutCanceled")
        })
        {
            var anomalyHook = new StoredProviderWebhook(
                Guid.NewGuid(), "stripe", accountId, $"evt_{status}", type, "po_fail_1",
                ProviderEnvironment.Test, false, 1, now, null, null,
                $$"""
                {"id":"evt_{{status}}","object":"event","created":1797595300,"livemode":false,"type":"{{type}}","data":{"object":{"id":"po_fail_1","object":"payout","status":"{{status}}","amount":10000,"currency":"usd","failure_code":"account_closed","failure_message":"Bank closed"} } }
                """);
            var anomaly = (await normalizer.NormalizeAsync(anomalyHook, CancellationToken.None)).Value
                .Should().ContainSingle().Subject.Should().BeOfType<NormalizedWebhookAction.ProviderPayoutAnomaly>().Subject;
            anomaly.Severity.Should().Be(expectedSeverity);
            anomaly.FindingKind.Should().Be(expectedKind);
            anomaly.Detail.Should().Contain("account_closed");
        }

        foreach (var type in new[] { "payout.created", "payout.updated" })
        {
            var inTransitHook = new StoredProviderWebhook(
                Guid.NewGuid(), "stripe", accountId, $"evt_{type}", type, "po_tr_1",
                ProviderEnvironment.Test, false, 1, now, null, null,
                $$"""
                {"id":"evt_{{type}}","object":"event","created":1797595300,"livemode":false,"type":"{{type}}","data":{"object":{"id":"po_tr_1","object":"payout","status":"in_transit","amount":10000,"currency":"usd"} } }
                """);
            (await normalizer.NormalizeAsync(inTransitHook, CancellationToken.None)).Value
                .Should().ContainSingle().Subject.Should().BeOfType<NormalizedWebhookAction.Ignored>();
        }
    }

    private sealed class StubSecretResolver(string cached, string rotated) : IPaymentSecretResolver
    {
        public Task<ErrorOr<string>> ResolveAsync(string secretName, bool bypassCache = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<ErrorOr<string>>(bypassCache ? rotated : cached);
    }

    private sealed class FixedClock(DateTime now) : IClock
    {
        public DateTime Now => now;
    }
}
