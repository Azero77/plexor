using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AlphaZero.Modules.Payments.Application;
using AlphaZero.Modules.Payments.Application.Webhooks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Payments.Tests.Integration.Abstractions;
using Xunit;

namespace Payments.Tests.Integration;

[Collection("PaymentsApi")]
public sealed class StripeCheckoutAndCaptureTests : IClassFixture<StripePaymentsApiFactory>, IAsyncLifetime
{
    private readonly StripePaymentsApiFactory factory;
    private readonly PaymentsApiFactory _primaryFactory;
    private readonly List<Guid> _createdAccountIds = [];

    public StripeCheckoutAndCaptureTests(StripePaymentsApiFactory factory, PaymentsApiFactory primaryFactory)
    {
        this.factory = factory;
        _primaryFactory = primaryFactory;
        this.factory.UseSharedDatabase(primaryFactory);
    }

    public async Task InitializeAsync()
    {
        factory.StripeHttp.Reset();
        factory.Secrets.ResetToDefaults();
        factory.PublishedActivations.Clear();
        factory.PublishedRevocations.Clear();
        factory.ConsumeEvents.Clear();

        using var _ = factory.CreateClient();
        factory.EnsureObserverAttached();

        await ExecuteSqlAsync("""
            UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = false;
            UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = true WHERE "Name" = 'stripe';
            UPDATE "Payments"."ProviderAccounts" SET "Status" = 'Disabled' WHERE "ProviderName" = 'stripe';
            """);
    }

    public async Task DisposeAsync()
    {
        foreach (var accountId in _createdAccountIds)
        {
            await ExecuteSqlAsync(
                "UPDATE \"Payments\".\"ProviderAccounts\" SET \"Status\" = 'Disabled' WHERE \"Id\" = @id;",
                ("id", accountId));
        }
        _createdAccountIds.Clear();
    }

    [Fact]
    public async Task Stripe_Adaptive_Pricing_checkout_signed_webhook_capture_dedupe_and_Courses_activation_succeed()
    {
        var tenantId = Guid.NewGuid();
        var adminUserId = Guid.NewGuid();
        var studentId = Guid.NewGuid();

        using var adminClient = CreateClient(adminUserId, tenantId, "Principal");
        using var studentClient = CreateClient(studentId, tenantId);
        using var webhookClient = factory.CreateClient();

        // 1. Seed real Course + CoursePlan in Courses module and wait for Payments Product mirror
        var (courseId, planId, productId) = await CreateAndPublishCoursePlanAsync(adminClient, tenantId);

        // 2. Configure Academy settings, Stripe Test account, Adaptive USD route, and active Price
        (await adminClient.PutAsJsonAsync($"/payments/settings/{tenantId}", new
        {
            onlineSellingEnabled = true,
            commissionShare = 0.25m,
            refundWindowDays = (short)14
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var accountId = Guid.NewGuid();
        _createdAccountIds.Add(accountId);
        (await adminClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = accountId,
            providerName = "stripe",
            environment = "Test",
            externalAccountId = $"acct_stripe_test_{accountId:N}",
            status = "Active",
            credentialSecretName = StripePaymentsApiFactory.StripeTestApiKeySecretName,
            webhookSecretName = StripePaymentsApiFactory.StripeTestWebhookSecretName
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        var routeId = Guid.NewGuid();
        factory.StripeHttp.StubAccountProbe("usd");
        (await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId,
            integrationCurrency = "USD",
            settlementCurrency = "USD",
            presentmentMode = "Adaptive",
            enabled = true,
            shortHoldDays = (short)14,
            reserveRate = 0.10m,
            disputeHoldDays = (short)120,
            requiresDailyReconciliation = false
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var priceRes = await adminClient.PostAsJsonAsync("/payments/prices", new
        {
            productId,
            amount = 100.00m,
            currency = "USD"
        });
        priceRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var priceId = (await priceRes.Content.ReadFromJsonAsync<PriceDto>())!.PriceId;

        // 3. Create Stripe Checkout Session + idempotent retry
        var stripeSessionId = $"cs_test_{Guid.NewGuid():N}";
        factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/checkout/sessions")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {
                      "id": "{{stripeSessionId}}",
                      "object": "checkout.session",
                      "status": "open",
                      "url": "https://checkout.stripe.com/c/pay/{{stripeSessionId}}",
                      "expires_at": 1797600000
                    }
                    """);
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == $"/v1/checkout/sessions/{stripeSessionId}")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {
                      "id": "{{stripeSessionId}}",
                      "object": "checkout.session",
                      "status": "open",
                      "url": "https://checkout.stripe.com/c/pay/{{stripeSessionId}}",
                      "expires_at": 1797600000
                    }
                    """);
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.StartsWith("/v1/payment_intents/pi_adapt_"))
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """
                    {
                      "id": "pi_adapt_e2e_1",
                      "object": "payment_intent",
                      "latest_charge": {
                        "id": "ch_adapt_e2e_1",
                        "object": "charge",
                        "balance_transaction": {
                          "id": "txn_adapt_e2e_1",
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
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, """{"error":{"message":"unexpected"}}""");
        };

        var checkout1 = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId,
            priceId,
            providerCurrencyRouteId = routeId
        });
        checkout1.StatusCode.Should().Be(HttpStatusCode.OK);
        var sessionDto1 = await checkout1.Content.ReadFromJsonAsync<CheckoutSessionDto>();
        sessionDto1!.ExternalCheckoutId.Should().Be(stripeSessionId);
        sessionDto1.HostedUrl.Should().Contain(stripeSessionId);

        var checkout2 = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId,
            priceId,
            providerCurrencyRouteId = routeId
        });
        checkout2.StatusCode.Should().Be(HttpStatusCode.OK);
        var sessionDto2 = await checkout2.Content.ReadFromJsonAsync<CheckoutSessionDto>();
        sessionDto2!.SessionId.Should().Be(sessionDto1.SessionId);

        // 4. Reject missing / stale / malformed Stripe-Signature
        var unpaidBody = $$"""{"id":"evt_unpaid_{{Guid.NewGuid():N}}","object":"event","created":1797595200,"livemode":false,"type":"checkout.session.completed","data":{"object":{"id":"{{stripeSessionId}}","object":"checkout.session","client_reference_id":"{{sessionDto1.SessionId:D}}","payment_status":"unpaid"} } }""";
        var missingSigResp = await PostStripeWebhookAsync(webhookClient, unpaidBody, signatureHeader: null);
        missingSigResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var staleSigResp = await PostStripeWebhookAsync(webhookClient, unpaidBody,
            StripePaymentsApiFactory.SignStripePayload(unpaidBody, StripePaymentsApiFactory.StripeTestWebhookSecretValue, DateTime.UtcNow.AddMinutes(-15)));
        staleSigResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var invalidSigResp = await PostStripeWebhookAsync(webhookClient, unpaidBody,
            StripePaymentsApiFactory.SignStripePayload(unpaidBody, "whsec_wrong", DateTime.UtcNow));
        invalidSigResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // 5. Unpaid checkout.session.completed creates zero Purchase
        var unpaidOk = await PostStripeWebhookAsync(webhookClient, unpaidBody,
            StripePaymentsApiFactory.SignStripePayload(unpaidBody, StripePaymentsApiFactory.StripeTestWebhookSecretValue));
        unpaidOk.StatusCode.Should().Be(HttpStatusCode.OK);
        await WaitForWebhookTerminalAsync((await unpaidOk.Content.ReadFromJsonAsync<WebhookIngestDto>())!.EventId);
        (await ScalarSqlAsync<long>("SELECT count(*) FROM \"Payments\".\"Purchases\" WHERE \"CheckoutSessionId\"=@s;",
            ("s", sessionDto1.SessionId))).Should().Be(0);

        // 6. Adaptive Pricing CAD capture via signed webhook + rotated secret bypassCache verification
        var rotatedSecret = "whsec_rotated_test_secret_9999";
        factory.Secrets.Rotate(StripePaymentsApiFactory.StripeTestWebhookSecretName, rotatedSecret);

        var paidBody = $$"""
            {
              "id": "evt_paid_{{Guid.NewGuid():N}}",
              "object": "event",
              "api_version": "2020-08-27",
              "created": 1797595200,
              "livemode": false,
              "type": "checkout.session.completed",
              "data": {
                "object": {
                  "id": "{{stripeSessionId}}",
                  "object": "checkout.session",
                  "client_reference_id": "{{sessionDto1.SessionId:D}}",
                  "payment_status": "paid",
                  "payment_intent": "pi_adapt_e2e_1",
                  "amount_total": 10000,
                  "currency": "usd",
                  "presentment_details": {
                    "presentment_amount": 13950,
                    "presentment_currency": "cad"
                  }
                }
              }
            }
            """;

        var paidResp = await PostStripeWebhookAsync(webhookClient, paidBody,
            StripePaymentsApiFactory.SignStripePayload(paidBody, rotatedSecret));
        paidResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var paidEvent = await paidResp.Content.ReadFromJsonAsync<WebhookIngestDto>();
        paidEvent!.IsNew.Should().BeTrue();
        factory.Secrets.BypassCalls.Should().BeGreaterThan(0);

        await WaitForWebhookTerminalAsync(paidEvent.EventId);

        // Duplicate delivery & distinct Event ID sharing same BalanceTransaction
        var dupResp = await PostStripeWebhookAsync(webhookClient, paidBody,
            StripePaymentsApiFactory.SignStripePayload(paidBody, rotatedSecret));
        (await dupResp.Content.ReadFromJsonAsync<WebhookIngestDto>())!.IsNew.Should().BeFalse();

        var distinctEvtSameBt = paidBody.Replace("evt_paid_", "evt_paid_dup2_");
        var dup2Resp = await PostStripeWebhookAsync(webhookClient, distinctEvtSameBt,
            StripePaymentsApiFactory.SignStripePayload(distinctEvtSameBt, rotatedSecret));
        dup2Resp.StatusCode.Should().Be(HttpStatusCode.OK);
        await WaitForWebhookTerminalAsync((await dup2Resp.Content.ReadFromJsonAsync<WebhookIngestDto>())!.EventId);

        // Verify single Purchase with Adaptive Pricing CAD presentment + USD settlement + balanced Ledger
        (await ScalarSqlAsync<long>("SELECT count(*) FROM \"Payments\".\"Purchases\" WHERE \"CheckoutSessionId\"=@s;",
            ("s", sessionDto1.SessionId))).Should().Be(1);
        (await ScalarSqlAsync<string>("SELECT \"PresentmentCurrency\" FROM \"Payments\".\"Purchases\" WHERE \"CheckoutSessionId\"=@s;",
            ("s", sessionDto1.SessionId))).Should().Be("CAD");
        (await ScalarSqlAsync<decimal>("SELECT \"PresentmentAmount\" FROM \"Payments\".\"Purchases\" WHERE \"CheckoutSessionId\"=@s;",
            ("s", sessionDto1.SessionId))).Should().Be(139.50m);
        (await ScalarSqlAsync<decimal>("SELECT \"SettlementAmount\" FROM \"Payments\".\"Purchases\" WHERE \"CheckoutSessionId\"=@s;",
            ("s", sessionDto1.SessionId))).Should().Be(100.00m);
        (await ScalarSqlAsync<decimal>("SELECT \"FxRate\" FROM \"Payments\".\"Purchases\" WHERE \"CheckoutSessionId\"=@s;",
            ("s", sessionDto1.SessionId))).Should().Be(1.39500000m);

        // Verify Courses enrollment granted via EF outbox -> PurchaseActivatedIntegrationEvent -> Courses consumer
        var purchaseId = await ScalarSqlAsync<Guid>("SELECT \"Id\" FROM \"Payments\".\"Purchases\" WHERE \"CheckoutSessionId\"=@s;",
            ("s", sessionDto1.SessionId));
        var normalAudit = await ScalarSqlAsync<string>(
            "SELECT \"Payload\"::text FROM \"Payments\".\"PaymentsAuditLogs\" WHERE \"AggregateId\"=@p AND \"Action\"='PurchaseCaptured';",
            ("p", purchaseId));
        using (var normalDoc = JsonDocument.Parse(normalAudit))
            normalDoc.RootElement.GetProperty("verifiedLatePayment").GetBoolean().Should().BeFalse();
        await WaitForEnrollmentStatusAsync(adminClient, studentId, courseId, "Active");
        factory.PublishedActivations.Should().Contain(e => e.PurchaseId == purchaseId && e.UserId == studentId);
    }

    [Fact]
    public async Task Stripe_handles_late_async_capture_mismatch_unapplied_null_bt_redrive_and_Test_vs_Live_isolation()
    {
        var tenantId = Guid.NewGuid();
        var adminUserId = Guid.NewGuid();
        var student1Id = Guid.NewGuid();
        var student2Id = Guid.NewGuid();

        using var adminClient = CreateClient(adminUserId, tenantId, "Principal");
        using var student1Client = CreateClient(student1Id, tenantId);
        using var student2Client = CreateClient(student2Id, tenantId);
        using var webhookClient = factory.CreateClient();

        var (_, _, productId) = await CreateAndPublishCoursePlanAsync(adminClient, tenantId);
        await adminClient.PutAsJsonAsync($"/payments/settings/{tenantId}", new
        {
            onlineSellingEnabled = true,
            commissionShare = 0.20m,
            refundWindowDays = (short)14
        });

        var testAccountId = Guid.NewGuid();
        _createdAccountIds.Add(testAccountId);
        (await adminClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = testAccountId,
            providerName = "stripe",
            environment = "Test",
            externalAccountId = $"acct_test_iso_{testAccountId:N}",
            status = "Active",
            credentialSecretName = StripePaymentsApiFactory.StripeTestApiKeySecretName,
            webhookSecretName = StripePaymentsApiFactory.StripeTestWebhookSecretName
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        var liveAccountId = Guid.NewGuid();
        _createdAccountIds.Add(liveAccountId);
        (await adminClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = liveAccountId,
            providerName = "stripe",
            environment = "Live",
            externalAccountId = $"acct_live_iso_{liveAccountId:N}",
            status = "Active",
            credentialSecretName = StripePaymentsApiFactory.StripeLiveApiKeySecretName,
            webhookSecretName = StripePaymentsApiFactory.StripeLiveWebhookSecretName
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        var routeId = Guid.NewGuid();
        factory.StripeHttp.StubAccountProbe("usd");
        (await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{testAccountId}/routes", new
        {
            routeId,
            integrationCurrency = "USD",
            settlementCurrency = "USD",
            presentmentMode = "Adaptive",
            enabled = true,
            shortHoldDays = (short)14,
            reserveRate = 0.10m,
            disputeHoldDays = (short)120,
            requiresDailyReconciliation = false
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var priceId = (await (await adminClient.PostAsJsonAsync("/payments/prices", new
        {
            productId,
            amount = 50.00m,
            currency = "USD"
        })).Content.ReadFromJsonAsync<PriceDto>())!.PriceId;

        // 1. Checkout session 1 -> expire -> valid late async_payment_succeeded -> Expired -> Completed (retains ExpiredAt)
        var csLate = $"cs_late_{Guid.NewGuid():N}";
        var btNullOnce = true;
        factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/checkout/sessions")
            {
                var id = factory.StripeHttp.Requests.Count(r => r.Method == HttpMethod.Post && r.PathAndQuery == "/v1/checkout/sessions") == 1
                    ? csLate
                    : $"cs_mismatch_{Guid.NewGuid():N}";
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""{"id":"{{id}}","object":"checkout.session","status":"open","url":"https://checkout.stripe.com/c/pay/{{id}}","expires_at":1797600000}""");
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/payment_intents/pi_late_1")
            {
                if (btNullOnce)
                {
                    btNullOnce = false;
                    return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"id":"pi_late_1","object":"payment_intent","latest_charge":{"id":"ch_late_1","object":"charge","balance_transaction":null}}""");
                }
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"id":"pi_late_1","object":"payment_intent","latest_charge":{"id":"ch_late_1","object":"charge","balance_transaction":{"id":"txn_late_1","object":"balance_transaction","amount":5000,"currency":"usd","fee":175,"net":4825,"created":1797595200}}}""");
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/payment_intents/pi_bad_1")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"id":"pi_bad_1","object":"payment_intent","latest_charge":{"id":"ch_bad_1","object":"charge","balance_transaction":{"id":"txn_bad_1","object":"balance_transaction","amount":4000,"currency":"usd","fee":150,"net":3850,"created":1797595200}}}""");
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, """{"error":{"message":"unexpected"}}""");
        };

        var s1 = await (await student1Client.PostAsJsonAsync("/payments/checkout/sessions", new { productId, priceId, providerCurrencyRouteId = routeId }))
            .Content.ReadFromJsonAsync<CheckoutSessionDto>();

        var expiredJson = $$"""{"id":"evt_exp_{{Guid.NewGuid():N}}","object":"event","created":1797595100,"livemode":false,"type":"checkout.session.expired","data":{"object":{"id":"{{csLate}}","object":"checkout.session","client_reference_id":"{{s1!.SessionId:D}}"} } }""";
        var expResp = await PostStripeWebhookAsync(webhookClient, expiredJson,
            StripePaymentsApiFactory.SignStripePayload(expiredJson, StripePaymentsApiFactory.StripeTestWebhookSecretValue));
        await WaitForWebhookTerminalAsync((await expResp.Content.ReadFromJsonAsync<WebhookIngestDto>())!.EventId);
        (await ScalarSqlAsync<string>("SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;", ("id", s1.SessionId)))
            .Should().Be("Expired");

        // Null BT fails initially, then redrive completes Expired -> Completed preserving ExpiredAt
        var lateJson = $$"""{"id":"evt_late_{{Guid.NewGuid():N}}","object":"event","created":1797595200,"livemode":false,"type":"checkout.session.async_payment_succeeded","data":{"object":{"id":"{{csLate}}","object":"checkout.session","client_reference_id":"{{s1.SessionId:D}}","payment_status":"paid","payment_intent":"pi_late_1","amount_total":5000,"currency":"usd"} } }""";
        var lateResp = await PostStripeWebhookAsync(webhookClient, lateJson,
            StripePaymentsApiFactory.SignStripePayload(lateJson, StripePaymentsApiFactory.StripeTestWebhookSecretValue));
        var lateEvtId = (await lateResp.Content.ReadFromJsonAsync<WebhookIngestDto>())!.EventId;
        await WaitForWebhookOutcomeAsync(lateEvtId, "Failed");

        using (var scope = factory.Services.CreateAsyncScope())
        {
            var module = scope.ServiceProvider.GetRequiredService<IPaymentsModule>();
            var redrive = await module.Send(new RedriveWebhookEvent(lateEvtId));
            redrive.IsError.Should().BeFalse();
        }
        await WaitForWebhookOutcomeAsync(lateEvtId, "Processed");
        (await ScalarSqlAsync<string>("SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;", ("id", s1.SessionId)))
            .Should().Be("Completed");
        (await ScalarSqlAsync<DateTime?>("SELECT \"ExpiredAt\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;", ("id", s1.SessionId)))
            .Should().NotBeNull();
        var latePurchaseId = await ScalarSqlAsync<Guid>(
            "SELECT \"Id\" FROM \"Payments\".\"Purchases\" WHERE \"CheckoutSessionId\"=@s;",
            ("s", s1.SessionId));
        var lateAudit = await ScalarSqlAsync<string>(
            "SELECT \"Payload\"::text FROM \"Payments\".\"PaymentsAuditLogs\" WHERE \"AggregateId\"=@p AND \"Action\"='PurchaseCaptured';",
            ("p", latePurchaseId));
        using (var lateDoc = JsonDocument.Parse(lateAudit))
            lateDoc.RootElement.GetProperty("verifiedLatePayment").GetBoolean().Should().BeTrue();

        // 2. Confirmed gross mismatch -> expires session + UnappliedReceipt (Critical)
        var s2 = await (await student2Client.PostAsJsonAsync("/payments/checkout/sessions", new { productId, priceId, providerCurrencyRouteId = routeId }))
            .Content.ReadFromJsonAsync<CheckoutSessionDto>();
        var mismatchJson = $$"""{"id":"evt_mis_{{Guid.NewGuid():N}}","object":"event","created":1797595200,"livemode":false,"type":"checkout.session.completed","data":{"object":{"id":"{{s2!.ExternalCheckoutId}}","object":"checkout.session","client_reference_id":"{{s2.SessionId:D}}","payment_status":"paid","payment_intent":"pi_bad_1","amount_total":4000,"currency":"usd"} } }""";
        var misResp = await PostStripeWebhookAsync(webhookClient, mismatchJson,
            StripePaymentsApiFactory.SignStripePayload(mismatchJson, StripePaymentsApiFactory.StripeTestWebhookSecretValue));
        await WaitForWebhookTerminalAsync((await misResp.Content.ReadFromJsonAsync<WebhookIngestDto>())!.EventId);
        (await ScalarSqlAsync<string>("SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;", ("id", s2.SessionId)))
            .Should().Be("Expired");
        (await ScalarSqlAsync<long>("SELECT count(*) FROM \"Payments\".\"Purchases\" WHERE \"CheckoutSessionId\"=@id;", ("id", s2.SessionId)))
            .Should().Be(0);
        (await ScalarSqlAsync<long>("SELECT count(*) FROM \"Payments\".\"ReconciliationFindings\" WHERE \"Severity\"='Critical' AND \"Kind\"='StripeCaptureMismatch';"))
            .Should().BeGreaterThan(0);

        // Verify D9: UnappliedReceipt books fee matching Capture convention (40.00 gross, 1.50 fee -> net ProviderAsset 38.50)
        var unappliedEntryId = await ScalarSqlAsync<Guid>("""
            SELECT e."Id"
            FROM "Payments"."LedgerEntries" e
            JOIN "Payments"."ProviderTransactions" t ON t."Id" = e."ProviderTransactionId"
            WHERE t."ExternalTransactionId" = 'txn_bad_1' AND e."Type" = 'UnappliedReceipt';
            """);
        (await ScalarSqlAsync<decimal>("""
            SELECT COALESCE(SUM(CASE WHEN l."Direction" = 'Debit' THEN l."Amount" ELSE -l."Amount" END), 0)
            FROM "Payments"."LedgerLines" l
            JOIN "Payments"."LedgerAccounts" a ON a."Id" = l."AccountId"
            WHERE l."EntryId" = @e AND a."Role" = 'ProviderAsset';
            """, ("e", unappliedEntryId))).Should().Be(38.50m);
        (await ScalarSqlAsync<decimal>("""
            SELECT COALESCE(SUM(l."Amount"), 0)
            FROM "Payments"."LedgerLines" l
            JOIN "Payments"."LedgerAccounts" a ON a."Id" = l."AccountId"
            WHERE l."EntryId" = @e AND a."Role" = 'UnappliedFunds' AND l."Direction" = 'Credit';
            """, ("e", unappliedEntryId))).Should().Be(40.00m);
        (await ScalarSqlAsync<decimal>("""
            SELECT COALESCE(SUM(l."Amount"), 0)
            FROM "Payments"."LedgerLines" l
            JOIN "Payments"."LedgerAccounts" a ON a."Id" = l."AccountId"
            WHERE l."EntryId" = @e AND a."Role" = 'ProviderFees' AND l."Direction" = 'Debit';
            """, ("e", unappliedEntryId))).Should().Be(1.50m);

        // 3. Test-vs-Live isolation: Test event signed with Live secret (or livemode=false signed with Test secret targeting Live) cannot mutate Live
        var liveSignedTestEvent = $$"""{"id":"evt_iso_{{Guid.NewGuid():N}}","object":"event","created":1797595200,"livemode":false,"type":"checkout.session.completed","data":{"object":{"id":"cs_x","object":"checkout.session"} } }""";
        var isoResp = await PostStripeWebhookAsync(webhookClient, liveSignedTestEvent,
            StripePaymentsApiFactory.SignStripePayload(liveSignedTestEvent, StripePaymentsApiFactory.StripeLiveWebhookSecretValue));
        isoResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private async Task<(Guid CourseId, Guid PlanId, Guid ProductId)> CreateAndPublishCoursePlanAsync(HttpClient adminClient, Guid tenantId)
    {
        var principalResp = await adminClient.PostAsJsonAsync("/identity/principals", new
        {
            username = $"stripe-role-{Guid.NewGuid():N}",
            password = "StripePassword123!",
            principalType = "Role",
            name = "StripeCourseRole"
        });
        principalResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var principalId = (await principalResp.Content.ReadFromJsonAsync<IdDto>())!.Id;

        var subjectResp = await adminClient.PostAsJsonAsync("/courses/subjects", new { name = $"Stripe Subject {Guid.NewGuid():N}" });
        var subjectId = (await subjectResp.Content.ReadFromJsonAsync<IdDto>())!.Id;

        var courseResp = await adminClient.PostAsJsonAsync("/courses", new
        {
            title = "Stripe E2E Course",
            description = "Stripe checkout parity",
            subjectId
        });
        var courseId = (await courseResp.Content.ReadFromJsonAsync<IdDto>())!.Id;

        var planResp = await adminClient.PostAsJsonAsync($"/courses/{courseId}/plans", new
        {
            courseId,
            name = "Stripe Plan",
            principalId
        });
        var planId = (await planResp.Content.ReadFromJsonAsync<PlanIdDto>())!.PlanId;

        await adminClient.PostAsJsonAsync($"/courses/{courseId}/sections", new { title = "Section 1" });
        var sectionId = await ScalarSqlAsync<Guid>("SELECT \"Id\" FROM \"Courses\".\"CourseSections\" WHERE \"CourseId\"=@c LIMIT 1;", ("c", courseId));
        var content = JsonDocument.Parse(@"[{""type"":""inline"",""tiptap"":{""type"":""doc""}}]").RootElement;
        await adminClient.PostAsJsonAsync($"/courses/{courseId}/sections/{sectionId}/items", new
        {
            courseId,
            sectionId,
            title = "Lesson 1",
            mainType = "Article",
            content
        });

        await ExecuteSqlAsync("""
            UPDATE "Courses"."CourseOverviews"
            SET "CoverImageDocumentId" = @coverId,
                "DescriptionContent" = '{"type":"doc","content":[]}'::jsonb
            WHERE "CourseId" = @courseId;
            """, ("coverId", Guid.NewGuid()), ("courseId", courseId));

        (await adminClient.PatchAsJsonAsync($"/courses/{courseId}/publish", new { })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var id = await ScalarSqlAsync<Guid?>(
                "SELECT \"Id\" FROM \"Payments\".\"Products\" WHERE \"TenantId\"=@t AND \"ItemId\"=@p AND \"SourceAvailability\"='Available';",
                ("t", tenantId), ("p", planId));
            if (id is { } pid && pid != Guid.Empty)
                return (courseId, planId, pid);
            await Task.Delay(150);
        }
        throw new TimeoutException("Timed out waiting for Payments Product mirror.");
    }

    private async Task WaitForWebhookTerminalAsync(Guid eventId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var outcome = await ScalarSqlAsync<string?>(
                "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
                ("id", eventId));
            if (outcome is "Processed" or "Duplicate" or "Skipped")
                return;
            await Task.Delay(150);
        }
        var finalOutcome = await ScalarSqlAsync<string?>(
            "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
            ("id", eventId));
        var outboxMsgs = await ScalarSqlAsync<long>("SELECT count(*) FROM \"Payments\".\"OutboxMessage\";");
        throw new TimeoutException(
            $"Timed out waiting for webhook {eventId} to reach terminal outcome. FinalOutcome={finalOutcome ?? "<null>"}, OutboxMessages={outboxMsgs}, ConsumeEvents=[{string.Join(" | ", factory.ConsumeEvents)}]");
    }

    private async Task WaitForWebhookOutcomeAsync(Guid eventId, string expectedOutcome)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var outcome = await ScalarSqlAsync<string?>(
                "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
                ("id", eventId));
            if (outcome == expectedOutcome)
                return;
            await Task.Delay(150);
        }
        throw new TimeoutException($"Timed out waiting for webhook {eventId} outcome '{expectedOutcome}'.");
    }

    private static async Task WaitForEnrollmentStatusAsync(HttpClient adminClient, Guid studentId, Guid courseId, string expectedStatus)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var page = await adminClient.GetFromJsonAsync<EnrollmentPageDto>(
                $"/courses/enrollments?StudentId={studentId}&Page=1&PerPage=20");
            var match = page?.Items.FirstOrDefault(e => e.CourseId == courseId);
            if (match is not null && string.Equals(match.Status, expectedStatus, StringComparison.OrdinalIgnoreCase))
                return;
            await Task.Delay(150);
        }
        throw new TimeoutException($"Timed out waiting for Courses enrollment status '{expectedStatus}'.");
    }

    private static Task<HttpResponseMessage> PostStripeWebhookAsync(HttpClient client, string body, string? signatureHeader)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/payments/webhooks/stripe")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("X-Test-Anonymous", "true");
        if (signatureHeader is not null)
            req.Headers.Add("Stripe-Signature", signatureHeader);
        return client.SendAsync(req);
    }

    private HttpClient CreateClient(Guid userId, Guid tenantId, string authMethod = "TenantUser")
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Auth-Method", authMethod);
        return client;
    }

    private async Task ExecuteSqlAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarSqlAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        var result = await cmd.ExecuteScalarAsync();
        return result is DBNull or null ? default! : (T)result;
    }

    [Fact]
    public async Task Stripe_route_policy_enforces_Adaptive_only_currency_match_account_probe_fail_closed_and_duplicate_conflict()
    {
        var tenantId = Guid.NewGuid();
        var adminUserId = Guid.NewGuid();
        using var adminClient = CreateClient(adminUserId, tenantId, "Principal");

        var accountId = Guid.NewGuid();
        _createdAccountIds.Add(accountId);
        (await adminClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = accountId,
            providerName = "stripe",
            environment = "Test",
            externalAccountId = $"acct_stripe_d5_{accountId:N}",
            status = "Active",
            credentialSecretName = StripePaymentsApiFactory.StripeTestApiKeySecretName,
            webhookSecretName = StripePaymentsApiFactory.StripeTestWebhookSecretName
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        // 1. Exact rejected on create (disabled) and enable (enabled)
        foreach (var enabled in new[] { false, true })
        {
            var exactResp = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
            {
                routeId = Guid.NewGuid(),
                integrationCurrency = "USD",
                settlementCurrency = "USD",
                presentmentMode = "Exact",
                enabled,
                shortHoldDays = (short)14,
                reserveRate = 0.10m,
                disputeHoldDays = (short)120,
                requiresDailyReconciliation = false
            });
            exactResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await exactResp.Content.ReadAsStringAsync()).Should().Contain("ProviderCurrencyRoute.PresentmentModeUnsupported");
        }

        // 2. IntegrationCurrency != SettlementCurrency rejected
        var mismatchResp = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId = Guid.NewGuid(),
            integrationCurrency = "USD",
            settlementCurrency = "EUR",
            presentmentMode = "Adaptive",
            enabled = true,
            shortHoldDays = (short)14,
            reserveRate = 0.10m,
            disputeHoldDays = (short)120,
            requiresDailyReconciliation = false
        });
        mismatchResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await mismatchResp.Content.ReadAsStringAsync()).Should().Contain("ProviderCurrencyRoute.SettlementCurrency");

        // 3. Unsupported settlement currency on connected account -> 409 SettlementCurrencyUnsupportedByAccount (not persisted)
        factory.StripeHttp.StubAccountProbe("usd");
        var unsupportedRouteId = Guid.NewGuid();
        var unsupportedResp = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId = unsupportedRouteId,
            integrationCurrency = "GBP",
            settlementCurrency = "GBP",
            presentmentMode = "Adaptive",
            enabled = true,
            shortHoldDays = (short)14,
            reserveRate = 0.10m,
            disputeHoldDays = (short)120,
            requiresDailyReconciliation = false
        });
        unsupportedResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await unsupportedResp.Content.ReadAsStringAsync()).Should().Contain("ProviderCurrencyRoute.SettlementCurrencyUnsupportedByAccount");
        (await ScalarSqlAsync<long>("SELECT count(*) FROM \"Payments\".\"ProviderCurrencyRoutes\" WHERE \"Id\"=@id;", ("id", unsupportedRouteId)))
            .Should().Be(0);

        // 4. Transient Stripe API error fails closed (route not persisted)
        factory.StripeHttp.Handler = (_, _) => StripeTestHttpHandler.Json(
            HttpStatusCode.ServiceUnavailable,
            """{"error":{"type":"api_error","message":"Stripe temporarily unavailable"}}""");
        var transientRouteId = Guid.NewGuid();
        var transientResp = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId = transientRouteId,
            integrationCurrency = "USD",
            settlementCurrency = "USD",
            presentmentMode = "Adaptive",
            enabled = true,
            shortHoldDays = (short)14,
            reserveRate = 0.10m,
            disputeHoldDays = (short)120,
            requiresDailyReconciliation = false
        });
        transientResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await transientResp.Content.ReadAsStringAsync()).Should().Contain("ProviderCurrencyRoute.AccountValidationUnavailable");
        (await ScalarSqlAsync<long>("SELECT count(*) FROM \"Payments\".\"ProviderCurrencyRoutes\" WHERE \"Id\"=@id;", ("id", transientRouteId)))
            .Should().Be(0);

        // 5. Supported USD Adaptive succeeds; duplicate route still returns 409 AlreadyExists
        factory.StripeHttp.StubAccountProbe("usd");
        var validRouteId = Guid.NewGuid();
        var validResp = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId = validRouteId,
            integrationCurrency = "USD",
            settlementCurrency = "USD",
            presentmentMode = "Adaptive",
            enabled = true,
            shortHoldDays = (short)14,
            reserveRate = 0.10m,
            disputeHoldDays = (short)120,
            requiresDailyReconciliation = false
        });
        validResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var dupResp = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId = Guid.NewGuid(),
            integrationCurrency = "USD",
            settlementCurrency = "USD",
            presentmentMode = "Adaptive",
            enabled = true,
            shortHoldDays = (short)14,
            reserveRate = 0.10m,
            disputeHoldDays = (short)120,
            requiresDailyReconciliation = false
        });
        dupResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await dupResp.Content.ReadAsStringAsync()).Should().Contain("ProviderCurrencyRoute.AlreadyExists");
    }

    [Fact]
    public async Task Disabling_existing_stripe_route_succeeds_during_transient_stripe_outage_while_enable_fails_closed()
    {
        var tenantId = Guid.NewGuid();
        var adminUserId = Guid.NewGuid();
        using var adminClient = CreateClient(adminUserId, tenantId, "Principal");

        await ExecuteSqlAsync("""
            UPDATE "Payments"."ProviderAccounts" SET "Status" = 'Disabled' WHERE "ProviderName" = 'stripe' AND "Status" = 'Active';
            """);

        var accountId = Guid.NewGuid();
        _createdAccountIds.Add(accountId);
        (await adminClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = accountId,
            providerName = "stripe",
            environment = "Test",
            externalAccountId = $"acct_stripe_t4_{accountId:N}",
            status = "Active",
            credentialSecretName = StripePaymentsApiFactory.StripeTestApiKeySecretName,
            webhookSecretName = StripePaymentsApiFactory.StripeTestWebhookSecretName
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        factory.StripeHttp.StubAccountProbe("usd");
        var routeId = Guid.NewGuid();
        (await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId,
            integrationCurrency = "USD",
            settlementCurrency = "USD",
            presentmentMode = "Adaptive",
            enabled = true,
            shortHoldDays = (short)14,
            reserveRate = 0.10m,
            disputeHoldDays = (short)120,
            requiresDailyReconciliation = false
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        // Simulate transient Stripe outage.
        factory.StripeHttp.Handler = (_, _) => StripeTestHttpHandler.Json(
            HttpStatusCode.ServiceUnavailable,
            """{"error":{"type":"api_error","message":"Stripe temporarily unavailable"}}""");

        // Re-enabling / updating with enabled=true must still fail closed with 409.
        var enableResp = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId,
            integrationCurrency = "USD",
            settlementCurrency = "USD",
            presentmentMode = "Adaptive",
            enabled = true,
            shortHoldDays = (short)14,
            reserveRate = 0.10m,
            disputeHoldDays = (short)120,
            requiresDailyReconciliation = false
        });
        enableResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await enableResp.Content.ReadAsStringAsync()).Should().Contain("ProviderCurrencyRoute.AccountValidationUnavailable");

        // Disabling (Tier 1 emergency rollback) must succeed without probing Stripe.
        factory.StripeHttp.Requests.Clear();
        var disableResp = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId,
            integrationCurrency = "USD",
            settlementCurrency = "USD",
            presentmentMode = "Adaptive",
            enabled = false,
            shortHoldDays = (short)14,
            reserveRate = 0.10m,
            disputeHoldDays = (short)120,
            requiresDailyReconciliation = false
        });
        disableResp.StatusCode.Should().Be(HttpStatusCode.OK);
        factory.StripeHttp.Requests.Should().BeEmpty();
        (await ScalarSqlAsync<bool>("SELECT \"IsEnabled\" FROM \"Payments\".\"ProviderCurrencyRoutes\" WHERE \"Id\"=@id;", ("id", routeId)))
            .Should().BeFalse();
    }

    private sealed record IdDto(Guid Id);
    private sealed record PlanIdDto(Guid PlanId);
    private sealed record PriceDto(Guid PriceId);
    private sealed record WebhookIngestDto(Guid EventId, bool IsNew);
    private sealed record CheckoutSessionDto(Guid SessionId, string? ExternalCheckoutId, string HostedUrl);
    private sealed record EnrollmentDto(Guid Id, Guid CourseId, string Status);
    private sealed record EnrollmentPageDto(IReadOnlyList<EnrollmentDto> Items);
}
