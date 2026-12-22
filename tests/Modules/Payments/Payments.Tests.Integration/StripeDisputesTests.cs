using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Npgsql;
using Payments.Tests.Integration.Abstractions;
using Xunit;

namespace Payments.Tests.Integration;

[Collection("PaymentsApi")]
public sealed class StripeDisputesTests : IClassFixture<StripePaymentsApiFactory>, IAsyncLifetime
{
    private readonly StripePaymentsApiFactory _factory;
    private readonly PaymentsApiFactory _primaryFactory;
    private readonly List<Guid> _createdAccountIds = [];

    public StripeDisputesTests(StripePaymentsApiFactory factory, PaymentsApiFactory primaryFactory)
    {
        _factory = factory;
        _primaryFactory = primaryFactory;
        _factory.UseSharedDatabase(primaryFactory);
    }

    public async Task InitializeAsync()
    {
        _factory.StripeHttp.Reset();
        _factory.Secrets.ResetToDefaults();
        _factory.PublishedActivations.Clear();
        _factory.PublishedRevocations.Clear();
        _factory.ConsumeEvents.Clear();

        using var _ = _factory.CreateClient();
        _factory.EnsureObserverAttached();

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
                """UPDATE "Payments"."ProviderAccounts" SET "Status" = 'Disabled', "UpdatedAt" = now() WHERE "Id" = @id;""",
                ("id", accountId));
        }

        _createdAccountIds.Clear();
    }

    [Fact]
    public async Task Dispute_open_withdrawn_reinstated_won_restores_Q41_and_preserves_Courses_access()
    {
        var env = await SetupStripeCourseAndPurchaseAsync(refundWindowDays: 14, priceAmount: 100m);
        using var adminClient = CreateClient(env.AdminUserId, env.TenantId, "Principal");
        using var financeClient = CreateClient(env.FinanceUserId, env.TenantId, "Principal");
        using var studentClient = CreateClient(env.StudentId, env.TenantId);
        using var webhookClient = _factory.CreateClient();

        await WaitForEnrollmentStatusAsync(adminClient, env.StudentId, env.CourseId, "Active");

        var disputeId = $"dp_won_{Guid.NewGuid():N}";
        var btWithdrawId = $"txn_dw_{Guid.NewGuid():N}";
        var btReinstateId = $"txn_dr_{Guid.NewGuid():N}";

        // 1. charge.dispute.created -> Dispute(Open), zero Ledger, Purchase stays Paid
        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {
              "id": "evt_dc_{{Guid.NewGuid():N}}",
              "object": "event",
              "created": 1797595300,
              "livemode": false,
              "type": "charge.dispute.created",
              "data": {
                "object": {
                  "id": "{{disputeId}}",
                  "object": "dispute",
                  "amount": 10000,
                  "currency": "usd",
                  "payment_intent": "{{env.ExternalPaymentId}}",
                  "reason": "fraudulent",
                  "status": "needs_response",
                  "created": 1797595300
                }
              }
            }
            """);

        (await ScalarSqlAsync<long>(
            """SELECT count(*) FROM "Payments"."LedgerEntries" WHERE "PurchaseId"=@p AND "Type" IN ('DisputeLoss','DisputeWon');""",
            ("p", env.PurchaseId))).Should().Be(0);
        (await ScalarSqlAsync<string>(
            """SELECT "Status" FROM "Payments"."Purchases" WHERE "Id"=@p;""", ("p", env.PurchaseId))).Should().Be("Paid");

        // Open dispute blocks self-service RefundRequest
        var blockedReq = await studentClient.PostAsJsonAsync($"/payments/purchases/{env.PurchaseId}/refund-requests", new
        {
            reason = "Blocked while disputed"
        });
        blockedReq.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await blockedReq.Content.ReadAsStringAsync()).Should().Contain("RefundRequest.OpenDisputeExists");

        // 2. charge.dispute.funds_withdrawn -> stamps ProviderDisputeFee=15, posts DisputeLoss, reduces Q41 Remaining
        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {
              "id": "evt_dw_{{Guid.NewGuid():N}}",
              "object": "event",
              "created": 1797595310,
              "livemode": false,
              "type": "charge.dispute.funds_withdrawn",
              "data": {
                "object": {
                  "id": "{{disputeId}}",
                  "object": "dispute",
                  "amount": 10000,
                  "currency": "usd",
                  "payment_intent": "{{env.ExternalPaymentId}}",
                  "reason": "fraudulent",
                  "status": "needs_response",
                  "created": 1797595300,
                  "balance_transactions": [
                    {
                      "id": "{{btWithdrawId}}",
                      "object": "balance_transaction",
                      "amount": -10000,
                      "currency": "usd",
                      "fee": 1500,
                      "net": -11500,
                      "reporting_category": "dispute",
                      "created": 1797595310
                    }
                  ]
                }
              }
            }
            """);

        (await ScalarSqlAsync<decimal>(
            """SELECT "ProviderDisputeFee" FROM "Payments"."Disputes" WHERE "ExternalDisputeId"=@d;""",
            ("d", disputeId))).Should().Be(15.00m);
        (await ScalarSqlAsync<long>(
            """SELECT count(*) FROM "Payments"."LedgerEntries" WHERE "PurchaseId"=@p AND "Type"='DisputeLoss';""",
            ("p", env.PurchaseId))).Should().Be(1);
        (await ScalarSqlAsync<string>(
            """SELECT "Status" FROM "Payments"."Purchases" WHERE "Id"=@p;""", ("p", env.PurchaseId))).Should().Be("Paid");

        // 3. charge.dispute.funds_reinstated -> posts DisputeWon, restores Q41 (fee kept expensed when fee=0)
        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {
              "id": "evt_dr_{{Guid.NewGuid():N}}",
              "object": "event",
              "created": 1797595320,
              "livemode": false,
              "type": "charge.dispute.funds_reinstated",
              "data": {
                "object": {
                  "id": "{{disputeId}}",
                  "object": "dispute",
                  "amount": 10000,
                  "currency": "usd",
                  "payment_intent": "{{env.ExternalPaymentId}}",
                  "reason": "fraudulent",
                  "status": "won",
                  "created": 1797595300,
                  "balance_transactions": [
                    {
                      "id": "{{btWithdrawId}}",
                      "object": "balance_transaction",
                      "amount": -10000,
                      "currency": "usd",
                      "fee": 1500,
                      "reporting_category": "dispute",
                      "created": 1797595310
                    },
                    {
                      "id": "{{btReinstateId}}",
                      "object": "balance_transaction",
                      "amount": 10000,
                      "currency": "usd",
                      "fee": 0,
                      "reporting_category": "dispute_reversal",
                      "created": 1797595320
                    }
                  ]
                }
              }
            }
            """);

        (await ScalarSqlAsync<long>(
            """SELECT count(*) FROM "Payments"."LedgerEntries" WHERE "PurchaseId"=@p AND "Type"='DisputeWon';""",
            ("p", env.PurchaseId))).Should().Be(1);

        // 4. charge.dispute.closed (won) -> Dispute.Status = Won, zero extra Ledger, Courses stays Active
        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {
              "id": "evt_dcl_{{Guid.NewGuid():N}}",
              "object": "event",
              "created": 1797595330,
              "livemode": false,
              "type": "charge.dispute.closed",
              "data": {
                "object": {
                  "id": "{{disputeId}}",
                  "object": "dispute",
                  "amount": 10000,
                  "currency": "usd",
                  "payment_intent": "{{env.ExternalPaymentId}}",
                  "reason": "fraudulent",
                  "status": "won",
                  "created": 1797595300
                }
              }
            }
            """);

        (await ScalarSqlAsync<string>(
            """SELECT "Status" FROM "Payments"."Disputes" WHERE "ExternalDisputeId"=@d;""",
            ("d", disputeId))).Should().Be("Won");
        (await ScalarSqlAsync<string>(
            """SELECT "Status" FROM "Payments"."Purchases" WHERE "Id"=@p;""", ("p", env.PurchaseId))).Should().Be("Paid");
        _factory.PublishedRevocations.Should().NotContain(r => r.PurchaseId == env.PurchaseId);
        await WaitForEnrollmentStatusAsync(adminClient, env.StudentId, env.CourseId, "Active");

        // Now that dispute is Won & reinstated, Q41 Remaining Refundable is back to $100 -> Student can submit RefundRequest!
        var reqAfterWon = await studentClient.PostAsJsonAsync($"/payments/purchases/{env.PurchaseId}/refund-requests", new
        {
            reason = "Dispute won, requesting refund"
        });
        reqAfterWon.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Dispute_open_withdrawn_lost_transitions_purchase_refunded_and_revokes_Courses_once()
    {
        var env = await SetupStripeCourseAndPurchaseAsync(refundWindowDays: 14, priceAmount: 100m);
        using var adminClient = CreateClient(env.AdminUserId, env.TenantId, "Principal");
        using var webhookClient = _factory.CreateClient();

        await WaitForEnrollmentStatusAsync(adminClient, env.StudentId, env.CourseId, "Active");

        var disputeId = $"dp_lost_{Guid.NewGuid():N}";
        var btWithdrawId = $"txn_dwl_{Guid.NewGuid():N}";

        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_dlc1_{{Guid.NewGuid():N}}","object":"event","created":1797595400,"livemode":false,"type":"charge.dispute.created","data":{"object":{"id":"{{disputeId}}","object":"dispute","amount":10000,"currency":"usd","payment_intent":"{{env.ExternalPaymentId}}","reason":"fraudulent","status":"needs_response","created":1797595400} } }
            """);

        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_dlw1_{{Guid.NewGuid():N}}","object":"event","created":1797595410,"livemode":false,"type":"charge.dispute.funds_withdrawn","data":{"object":{"id":"{{disputeId}}","object":"dispute","amount":10000,"currency":"usd","payment_intent":"{{env.ExternalPaymentId}}","reason":"fraudulent","status":"needs_response","created":1797595400,"balance_transactions":[{"id":"{{btWithdrawId}}","object":"balance_transaction","amount":-10000,"currency":"usd","fee":1500,"reporting_category":"dispute","created":1797595410}]} } }
            """);

        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_dll1_{{Guid.NewGuid():N}}","object":"event","created":1797595420,"livemode":false,"type":"charge.dispute.closed","data":{"object":{"id":"{{disputeId}}","object":"dispute","amount":10000,"currency":"usd","payment_intent":"{{env.ExternalPaymentId}}","reason":"fraudulent","status":"lost","created":1797595400} } }
            """);

        (await ScalarSqlAsync<string>(
            """SELECT "Status" FROM "Payments"."Disputes" WHERE "ExternalDisputeId"=@d;""",
            ("d", disputeId))).Should().Be("Lost");
        (await ScalarSqlAsync<string>(
            """SELECT "Status" FROM "Payments"."Purchases" WHERE "Id"=@p;""",
            ("p", env.PurchaseId))).Should().Be("Refunded");

        await WaitForEnrollmentStatusAsync(adminClient, env.StudentId, env.CourseId, "Inactive");
        _factory.PublishedRevocations.Count(r => r.PurchaseId == env.PurchaseId && r.CauseType == "Dispute").Should().Be(1);

        // Duplicate closed(Lost) with distinct Event ID must NOT publish a second revocation
        var dupOutcome = await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_dll_dup_{{Guid.NewGuid():N}}","object":"event","created":1797595425,"livemode":false,"type":"charge.dispute.closed","data":{"object":{"id":"{{disputeId}}","object":"dispute","amount":10000,"currency":"usd","payment_intent":"{{env.ExternalPaymentId}}","reason":"fraudulent","status":"lost","created":1797595400} } }
            """);
        dupOutcome.Should().Be("Duplicate");
        _factory.PublishedRevocations.Count(r => r.PurchaseId == env.PurchaseId && r.CauseType == "Dispute").Should().Be(1);
    }

    [Fact]
    public async Task Out_of_order_dispute_events_converge_across_close_before_withdrawn_and_reinstated_before_withdrawn()
    {
        var env1 = await SetupStripeCourseAndPurchaseAsync(refundWindowDays: 14, priceAmount: 100m);
        using var adminClient1 = CreateClient(env1.AdminUserId, env1.TenantId, "Principal");
        using var webhookClient = _factory.CreateClient();

        await WaitForEnrollmentStatusAsync(adminClient1, env1.StudentId, env1.CourseId, "Active");

        // A. closed(Lost) arrives BEFORE created & BEFORE funds_withdrawn
        var dpCloseFirst = $"dp_cf_{Guid.NewGuid():N}";
        var btWithdrawLate = $"txn_dwlate_{Guid.NewGuid():N}";

        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_cf_1_{{Guid.NewGuid():N}}","object":"event","created":1797595500,"livemode":false,"type":"charge.dispute.closed","data":{"object":{"id":"{{dpCloseFirst}}","object":"dispute","amount":10000,"currency":"usd","payment_intent":"{{env1.ExternalPaymentId}}","reason":"fraudulent","status":"lost","created":1797595490} } }
            """);

        // Revoked immediately, but Purchase stays Paid until confirmed DisputeLoss arrives
        await WaitForEnrollmentStatusAsync(adminClient1, env1.StudentId, env1.CourseId, "Inactive");
        (await ScalarSqlAsync<string>(
            """SELECT "Status" FROM "Payments"."Disputes" WHERE "ExternalDisputeId"=@d;""",
            ("d", dpCloseFirst))).Should().Be("Lost");
        (await ScalarSqlAsync<string>(
            """SELECT "Status" FROM "Payments"."Purchases" WHERE "Id"=@p;""",
            ("p", env1.PurchaseId))).Should().Be("Paid");

        // Now delayed funds_withdrawn arrives -> stamps fee on Lost dispute, posts DisputeLoss, advances Purchase -> Refunded
        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_cf_2_{{Guid.NewGuid():N}}","object":"event","created":1797595510,"livemode":false,"type":"charge.dispute.funds_withdrawn","data":{"object":{"id":"{{dpCloseFirst}}","object":"dispute","amount":10000,"currency":"usd","payment_intent":"{{env1.ExternalPaymentId}}","reason":"fraudulent","status":"lost","created":1797595490,"balance_transactions":[{"id":"{{btWithdrawLate}}","object":"balance_transaction","amount":-10000,"currency":"usd","fee":1500,"reporting_category":"dispute","created":1797595510}]} } }
            """);

        (await ScalarSqlAsync<decimal>(
            """SELECT "ProviderDisputeFee" FROM "Payments"."Disputes" WHERE "ExternalDisputeId"=@d;""",
            ("d", dpCloseFirst))).Should().Be(15.00m);
        (await ScalarSqlAsync<string>(
            """SELECT "Status" FROM "Payments"."Purchases" WHERE "Id"=@p;""",
            ("p", env1.PurchaseId))).Should().Be("Refunded");

        // B. funds_reinstated BEFORE funds_withdrawn fails cleanly, then succeeds on redrive once funds_withdrawn lands
        var env2 = await SetupStripeCourseAndPurchaseAsync(refundWindowDays: 14, priceAmount: 100m);
        var dpReinstateFirst = $"dp_rf_{Guid.NewGuid():N}";
        var btW2 = $"txn_dw2_{Guid.NewGuid():N}";
        var btR2 = $"txn_dr2_{Guid.NewGuid():N}";

        var reinstateBody = $$"""
            {"id":"evt_rf_1_{{Guid.NewGuid():N}}","object":"event","created":1797595600,"livemode":false,"type":"charge.dispute.funds_reinstated","data":{"object":{"id":"{{dpReinstateFirst}}","object":"dispute","amount":10000,"currency":"usd","payment_intent":"{{env2.ExternalPaymentId}}","reason":"general","status":"won","created":1797595590,"balance_transactions":[{"id":"{{btR2}}","object":"balance_transaction","amount":10000,"currency":"usd","fee":-1500,"reporting_category":"dispute_reversal","created":1797595600}]} } }
            """;
        var rIngest = await PostStripeWebhookAsync(webhookClient, reinstateBody,
            StripePaymentsApiFactory.SignStripePayload(reinstateBody, StripePaymentsApiFactory.StripeTestWebhookSecretValue));
        rIngest.StatusCode.Should().Be(HttpStatusCode.OK);
        var rEventId = (await rIngest.Content.ReadFromJsonAsync<WebhookIngestDto>())!.EventId;
        await WaitForWebhookFailedAsync(rEventId);

        // Now funds_withdrawn arrives BEFORE created -> upserts Open + stamps fee + posts DisputeLoss
        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_dw_b_{{Guid.NewGuid():N}}","object":"event","created":1797595595,"livemode":false,"type":"charge.dispute.funds_withdrawn","data":{"object":{"id":"{{dpReinstateFirst}}","object":"dispute","amount":10000,"currency":"usd","payment_intent":"{{env2.ExternalPaymentId}}","reason":"general","status":"needs_response","created":1797595590,"balance_transactions":[{"id":"{{btW2}}","object":"balance_transaction","amount":-10000,"currency":"usd","fee":1500,"reporting_category":"dispute","created":1797595595}]} } }
            """);

        // Redrive failed funds_reinstated -> succeeds and posts DisputeWon (including refunded fee $15)
        using var opsClient = CreateClient(env2.AdminUserId, env2.TenantId, "Principal");
        var redriveResp = await opsClient.PostAsJsonAsync($"/payments/webhooks/{rEventId}/redrive", new { });
        redriveResp.StatusCode.Should().Be(HttpStatusCode.OK);
        await WaitForWebhookTerminalAsync(rEventId);

        (await ScalarSqlAsync<long>(
            """SELECT count(*) FROM "Payments"."LedgerEntries" WHERE "PurchaseId"=@p AND "Type"='DisputeWon';""",
            ("p", env2.PurchaseId))).Should().Be(1);

        // Late charge.dispute.created deduplicates cleanly
        var lateCreatedOutcome = await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_dc_late_{{Guid.NewGuid():N}}","object":"event","created":1797595591,"livemode":false,"type":"charge.dispute.created","data":{"object":{"id":"{{dpReinstateFirst}}","object":"dispute","amount":10000,"currency":"usd","payment_intent":"{{env2.ExternalPaymentId}}","reason":"general","status":"needs_response","created":1797595590} } }
            """);
        lateCreatedOutcome.Should().Be("Duplicate");
    }

    [Fact]
    public async Task Partial_dispute_lost_sets_PartiallyRefunded_revokes_Courses_and_caps_remaining_refundable()
    {
        var env = await SetupStripeCourseAndPurchaseAsync(refundWindowDays: 14, priceAmount: 100m);
        using var adminClient = CreateClient(env.AdminUserId, env.TenantId, "Principal");
        using var financeClient = CreateClient(env.FinanceUserId, env.TenantId, "Principal");
        using var webhookClient = _factory.CreateClient();

        await WaitForEnrollmentStatusAsync(adminClient, env.StudentId, env.CourseId, "Active");

        var dpPartial = $"dp_part_{Guid.NewGuid():N}";
        var btPartial = $"txn_dwp_{Guid.NewGuid():N}";

        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_dp_1_{{Guid.NewGuid():N}}","object":"event","created":1797595700,"livemode":false,"type":"charge.dispute.funds_withdrawn","data":{"object":{"id":"{{dpPartial}}","object":"dispute","amount":4000,"currency":"usd","payment_intent":"{{env.ExternalPaymentId}}","reason":"product_unacceptable","status":"needs_response","created":1797595700,"balance_transactions":[{"id":"{{btPartial}}","object":"balance_transaction","amount":-4000,"currency":"usd","fee":1500,"reporting_category":"dispute","created":1797595700}]} } }
            """);

        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_dp_2_{{Guid.NewGuid():N}}","object":"event","created":1797595710,"livemode":false,"type":"charge.dispute.closed","data":{"object":{"id":"{{dpPartial}}","object":"dispute","amount":4000,"currency":"usd","payment_intent":"{{env.ExternalPaymentId}}","reason":"product_unacceptable","status":"lost","created":1797595700} } }
            """);

        // Partial lost dispute sets Purchase.Status = PartiallyRefunded (NOT Refunded), and revokes Courses access
        (await ScalarSqlAsync<string>(
            """SELECT "Status" FROM "Payments"."Purchases" WHERE "Id"=@p;""",
            ("p", env.PurchaseId))).Should().Be("PartiallyRefunded");
        await WaitForEnrollmentStatusAsync(adminClient, env.StudentId, env.CourseId, "Inactive");

        // Attempting $70 refund exceeds remaining $60
        var tooHighResp = await financeClient.PostAsJsonAsync($"/payments/purchases/{env.PurchaseId}/refunds", new
        {
            amount = 70m,
            reasonCode = "RequestedByCustomer",
            revokeAccess = false
        });
        tooHighResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await tooHighResp.Content.ReadAsStringAsync()).Should().Contain("Refundability.ExceedsRemaining");

        // Remaining $60 succeeds
        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/refunds")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {"id":"re_part_rem_{{Guid.NewGuid():N}}","object":"refund","status":"pending","amount":6000,"currency":"usd","payment_intent":"{{env.ExternalPaymentId}}"}
                    """);
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var validResp = await financeClient.PostAsJsonAsync($"/payments/purchases/{env.PurchaseId}/refunds", new
        {
            amount = 60m,
            reasonCode = "RequestedByCustomer",
            revokeAccess = false
        });
        validResp.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Dispute_on_already_refunded_purchase_and_unapplied_capture_dispute_emit_Critical_findings()
    {
        // 1. Already-refunded Purchase + Dispute withdrawal -> negative AcademyPayable + Critical finding
        var env = await SetupStripeCourseAndPurchaseAsync(refundWindowDays: 14, priceAmount: 100m);
        using var webhookClient = _factory.CreateClient();

        var extRefId = $"re_full_{Guid.NewGuid():N}";
        var btRefId = $"txn_fullref_{Guid.NewGuid():N}";
        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {
              "id": "evt_ref_full_{{Guid.NewGuid():N}}",
              "object": "event",
              "created": 1797595800,
              "livemode": false,
              "type": "refund.updated",
              "data": {
                "object": {
                  "id": "{{extRefId}}",
                  "object": "refund",
                  "amount": 10000,
                  "currency": "usd",
                  "payment_intent": "{{env.ExternalPaymentId}}",
                  "status": "succeeded",
                  "reason": "requested_by_customer",
                  "balance_transaction": {
                    "id": "{{btRefId}}",
                    "object": "balance_transaction",
                    "amount": -10000,
                    "currency": "usd",
                    "fee": 0,
                    "created": 1797595800
                  }
                }
              }
            }
            """);

        (await ScalarSqlAsync<string>(
            """SELECT "Status" FROM "Payments"."Purchases" WHERE "Id"=@p;""",
            ("p", env.PurchaseId))).Should().Be("Refunded");

        var dpOver = $"dp_over_{Guid.NewGuid():N}";
        var btOver = $"txn_dwo_{Guid.NewGuid():N}";
        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_dwo_{{Guid.NewGuid():N}}","object":"event","created":1797595810,"livemode":false,"type":"charge.dispute.funds_withdrawn","data":{"object":{"id":"{{dpOver}}","object":"dispute","amount":10000,"currency":"usd","payment_intent":"{{env.ExternalPaymentId}}","reason":"fraudulent","status":"needs_response","created":1797595810,"balance_transactions":[{"id":"{{btOver}}","object":"balance_transaction","amount":-10000,"currency":"usd","fee":1500,"reporting_category":"dispute","created":1797595810}]} } }
            """);

        // AcademyPayable net balance is now negative (-75.00 USD)
        var payableBalance = await ScalarSqlAsync<decimal>("""
            SELECT COALESCE(SUM(CASE WHEN l."Direction"='Credit' THEN l."Amount" ELSE -l."Amount" END), 0)
            FROM "Payments"."LedgerLines" l
            JOIN "Payments"."LedgerAccounts" a ON a."Id" = l."AccountId"
            WHERE a."TenantId" = @t AND a."ProviderAccountId" = @pa AND a."Role" = 'AcademyPayable' AND a."Currency" = 'USD';
            """, ("t", env.TenantId), ("pa", env.AccountId));
        payableBalance.Should().Be(-75.00m);

        (await ScalarSqlAsync<long>("""
            SELECT count(*) FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."Disputes" d ON d."Id" = f."AggregateId"
            WHERE d."ExternalDisputeId"=@d AND f."Severity"='Critical' AND f."Kind"='DisputeOverCapacity';
            """, ("d", dpOver))).Should().Be(1);

        // 2. Unapplied capture dispute (no Purchase row) -> Warning finding with structured disputeId, webhook Processed (no sweeper loop)
        var dpUnapp = $"dp_unapp_{Guid.NewGuid():N}";
        var unappOutcome = await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_du_{{Guid.NewGuid():N}}","object":"event","created":1797595820,"livemode":false,"type":"charge.dispute.created","data":{"object":{"id":"{{dpUnapp}}","object":"dispute","amount":5000,"currency":"usd","payment_intent":"pi_missing_purchase_1","reason":"fraudulent","status":"needs_response","created":1797595820} } }
            """);
        unappOutcome.Should().Be("Processed");

        var unappDetail = await ScalarSqlAsync<string>("""
            SELECT f."Detail" FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa AND f."Severity"='Warning' AND f."Kind"='UnappliedCaptureDispute'
            LIMIT 1;
            """, ("pa", env.AccountId));
        unappDetail.Should().StartWith($"[disputeId={dpUnapp}]");
    }

    [Fact]
    public async Task UnappliedCaptureDispute_does_not_escalate_on_overlapping_failed_or_health_cycle_and_escalates_on_subsequent_completed_cycle()
    {
        var env = await SetupStripeCourseAndPurchaseAsync(refundWindowDays: 14, priceAmount: 100m);
        using var adminClient = CreateClient(env.AdminUserId, env.TenantId, "Principal");

        var dpStuck = $"dp_stuck_{Guid.NewGuid():N}";
        var insertedDuringOverlap = false;

        // 1. Overlapping LedgerVsProvider cycle: finding arrives AFTER cycle StartedAt, BEFORE cycle FinishedAt.
        _factory.StripeHttp.Handler = (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/v1/balance")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"balance","livemode":false,"available":[{"amount":9680,"currency":"usd"}],"pending":[]}""");

            if (path == "/v1/disputes" && !insertedDuringOverlap)
            {
                insertedDuringOverlap = true;
                var findingNow = DateTime.UtcNow;
                var runId = Guid.CreateVersion7();
                ExecuteSqlAsync("""
                    INSERT INTO "Payments"."ReconciliationRuns" ("Id","ProviderAccountId","Kind","StartedAt","FinishedAt","Status","Counts","TriggeredBy")
                    VALUES (@rid, @pa, 'LedgerVsProvider', @ts, @ts, 'Completed', '{"findings": 1}'::jsonb, 'webhook');
                    INSERT INTO "Payments"."ReconciliationFindings" ("Id","RunId","Severity","Kind","AggregateId","Detail")
                    VALUES (@fid, @rid, 'Warning', 'UnappliedCaptureDispute', NULL, @detail);
                    """,
                    ("rid", runId),
                    ("pa", env.AccountId),
                    ("ts", findingNow),
                    ("fid", Guid.CreateVersion7()),
                    ("detail", $"[disputeId={dpStuck}] Stripe dispute '{dpStuck}' references payment 'pi_never_captured' with no matching Purchase row."))
                    .GetAwaiter().GetResult();
            }

            return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"list","has_more":false,"data":[]}""");
        };

        var overlapResp = await adminClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.AccountId,
            kind = "LedgerVsProvider"
        });
        overlapResp.StatusCode.Should().Be(HttpStatusCode.OK);
        insertedDuringOverlap.Should().BeTrue();

        (await ScalarSqlAsync<string>("""
            SELECT f."Severity" FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa AND f."Kind"='UnappliedCaptureDispute'
            LIMIT 1;
            """, ("pa", env.AccountId))).Should().Be("Warning");

        // 2. Failed LedgerVsProvider cycle started AFTER the finding must NOT escalate.
        await Task.Delay(25);
        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/balance")
                return StripeTestHttpHandler.Json(HttpStatusCode.InternalServerError, """{"error":{"message":"upstream boom"}}""");
            return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"list","has_more":false,"data":[]}""");
        };

        var failedResp = await adminClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.AccountId,
            kind = "LedgerVsProvider"
        });
        failedResp.StatusCode.Should().Be(HttpStatusCode.OK);

        (await ScalarSqlAsync<string>("""
            SELECT f."Severity" FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa AND f."Kind"='UnappliedCaptureDispute'
            LIMIT 1;
            """, ("pa", env.AccountId))).Should().Be("Warning");

        // 3. Completed ProviderHealth cycle started AFTER the finding must NOT escalate.
        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/balance")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"balance","livemode":false,"available":[{"amount":9680,"currency":"usd"}],"pending":[]}""");
            return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"list","has_more":false,"data":[]}""");
        };

        var healthResp = await adminClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.AccountId,
            kind = "ProviderHealth"
        });
        healthResp.StatusCode.Should().Be(HttpStatusCode.OK);

        (await ScalarSqlAsync<string>("""
            SELECT f."Severity" FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa AND f."Kind"='UnappliedCaptureDispute'
            LIMIT 1;
            """, ("pa", env.AccountId))).Should().Be("Warning");

        // 4. Completed LedgerVsProvider cycle started STRICTLY AFTER the finding MUST escalate Warning -> Critical.
        var coverResp = await adminClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.AccountId,
            kind = "LedgerVsProvider"
        });
        coverResp.StatusCode.Should().Be(HttpStatusCode.OK, await coverResp.Content.ReadAsStringAsync());

        (await ScalarSqlAsync<string>("""
            SELECT f."Severity" FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa AND f."Kind"='UnappliedCaptureDispute' AND f."ResolvedAt" IS NULL
            LIMIT 1;
            """, ("pa", env.AccountId))).Should().Be("Critical");

        // Prior Warning finding was cleanly stamped resolved (append-only audit trail), and repeat cycle is idempotent.
        (await ScalarSqlAsync<long>("""
            SELECT count(*) FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa AND f."Kind"='UnappliedCaptureDispute' AND f."Severity"='Warning' AND f."ResolvedAt" IS NOT NULL;
            """, ("pa", env.AccountId))).Should().Be(1);

        var repeatResp = await adminClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.AccountId,
            kind = "LedgerVsProvider"
        });
        repeatResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ScalarSqlAsync<long>("""
            SELECT count(*) FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa AND f."Kind"='UnappliedCaptureDispute' AND f."ResolvedAt" IS NULL;
            """, ("pa", env.AccountId))).Should().Be(1);
    }

    [Fact]
    public async Task UnappliedCaptureDispute_does_not_escalate_when_earlier_run_overlaps_cycle_and_escalates_after_it_finishes()
    {
        var env = await SetupStripeCourseAndPurchaseAsync(refundWindowDays: 14, priceAmount: 100m);
        using var adminClient = CreateClient(env.AdminUserId, env.TenantId, "Principal");

        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/balance")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"balance","livemode":false,"available":[{"amount":9680,"currency":"usd"}],"pending":[]}""");
            return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"list","has_more":false,"data":[]}""");
        };

        var dpOverlap = $"dp_overlap_{Guid.NewGuid():N}";
        var dpInProgress = $"dp_inprog_{Guid.NewGuid():N}";
        var r1Id = Guid.CreateVersion7();
        var r0Id = Guid.CreateVersion7();
        var now = DateTime.UtcNow;

        // R1 overlaps R2 (R1.StartedAt < R2.StartedAt < R1.FinishedAt).
        // R0 is still running (R0.FinishedAt IS NULL).
        await ExecuteSqlAsync("""
            INSERT INTO "Payments"."ReconciliationRuns" ("Id","ProviderAccountId","Kind","StartedAt","FinishedAt","Status","Counts","TriggeredBy")
            VALUES
              (@r1, @pa, 'LedgerVsProvider', @started, @futureFinished, 'Completed', '{"findings": 1}'::jsonb, 'webhook'),
              (@r0, @pa, 'LedgerVsProvider', @started, NULL, 'Running', NULL, 'webhook');
            INSERT INTO "Payments"."ReconciliationFindings" ("Id","RunId","Severity","Kind","AggregateId","Detail")
            VALUES
              (@f1, @r1, 'Warning', 'UnappliedCaptureDispute', NULL, @d1),
              (@f0, @r0, 'Warning', 'UnappliedCaptureDispute', NULL, @d0);
            """,
            ("r1", r1Id),
            ("r0", r0Id),
            ("pa", env.AccountId),
            ("started", now.AddSeconds(-60)),
            ("futureFinished", now.AddSeconds(60)),
            ("f1", Guid.CreateVersion7()),
            ("f0", Guid.CreateVersion7()),
            ("d1", $"[disputeId={dpOverlap}] Stripe dispute '{dpOverlap}' references payment 'pi_overlap' with no matching Purchase row."),
            ("d0", $"[disputeId={dpInProgress}] Stripe dispute '{dpInProgress}' references payment 'pi_inprog' with no matching Purchase row."));

        // R2 starts while R1 overlaps and R0 has FinishedAt = NULL -> neither must escalate.
        var r2Resp = await adminClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.AccountId,
            kind = "LedgerVsProvider"
        });
        r2Resp.StatusCode.Should().Be(HttpStatusCode.OK);

        (await ScalarSqlAsync<string>("""
            SELECT f."Severity" FROM "Payments"."ReconciliationFindings" f
            WHERE f."RunId" = @rid AND f."ResolvedAt" IS NULL;
            """, ("rid", r1Id))).Should().Be("Warning");
        (await ScalarSqlAsync<string>("""
            SELECT f."Severity" FROM "Payments"."ReconciliationFindings" f
            WHERE f."RunId" = @rid AND f."ResolvedAt" IS NULL;
            """, ("rid", r0Id))).Should().Be("Warning");

        // Transition R0 (Running -> Completed) with FinishedAt strictly before R3 starts; R1 still has FinishedAt in the future.
        await Task.Delay(25);
        await ExecuteSqlAsync(
            """UPDATE "Payments"."ReconciliationRuns" SET "Status" = 'Completed', "FinishedAt" = @finished, "Counts" = '{"findings": 1}'::jsonb WHERE "Id" = @r0;""",
            ("finished", DateTime.UtcNow.AddMilliseconds(-10)),
            ("r0", r0Id));

        var r3Resp = await adminClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.AccountId,
            kind = "LedgerVsProvider"
        });
        r3Resp.StatusCode.Should().Be(HttpStatusCode.OK);

        // R0's finding MUST escalate Warning -> Critical; overlapping R1's finding MUST remain Warning.
        (await ScalarSqlAsync<long>("""
            SELECT count(*) FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId" = @pa AND f."Kind" = 'UnappliedCaptureDispute'
              AND f."Severity" = 'Critical' AND f."Detail" LIKE @prefix AND f."ResolvedAt" IS NULL;
            """, ("pa", env.AccountId), ("prefix", $"[disputeId={dpInProgress}]%"))).Should().Be(1);
        (await ScalarSqlAsync<string>("""
            SELECT f."Severity" FROM "Payments"."ReconciliationFindings" f
            WHERE f."RunId" = @rid AND f."ResolvedAt" IS NULL;
            """, ("rid", r1Id))).Should().Be("Warning");
    }

    [Fact]
    public async Task Out_of_order_dispute_before_capture_converges_via_reconciler_autoresolves_findings_and_is_idempotent()
    {
        var tenantId = Guid.NewGuid();
        var adminUserId = Guid.NewGuid();
        var financeUserId = Guid.NewGuid();
        var studentId = Guid.NewGuid();

        using var adminClient = CreateClient(adminUserId, tenantId, "Principal");
        using var financeClient = CreateClient(financeUserId, tenantId, "Principal");
        using var studentClient = CreateClient(studentId, tenantId);
        using var webhookClient = _factory.CreateClient();

        var (courseId, _, productId) = await CreateAndPublishCoursePlanAsync(adminClient, tenantId);

        (await adminClient.PutAsJsonAsync($"/payments/settings/{tenantId}", new
        {
            onlineSellingEnabled = true,
            commissionShare = 0.25m,
            refundWindowDays = (short)14
        })).StatusCode.Should().Be(HttpStatusCode.OK);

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
            externalAccountId = $"acct_stripe_ooo_{accountId:N}",
            status = "Active",
            credentialSecretName = StripePaymentsApiFactory.StripeTestApiKeySecretName,
            webhookSecretName = StripePaymentsApiFactory.StripeTestWebhookSecretName
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        var routeId = Guid.NewGuid();
        _factory.StripeHttp.StubAccountProbe("usd");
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

        var priceRes = await adminClient.PostAsJsonAsync("/payments/prices", new { productId, amount = 100.00m, currency = "USD" });
        priceRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var priceId = (await priceRes.Content.ReadFromJsonAsync<PriceDto>())!.PriceId;

        var stripeSessionId = $"cs_ooo_{Guid.NewGuid():N}";
        var piId = $"pi_ooo_{Guid.NewGuid():N}";
        var chId = $"ch_ooo_{Guid.NewGuid():N}";
        var btCapId = $"txn_ooocap_{Guid.NewGuid():N}";
        var disputeId = $"du_ooo_{Guid.NewGuid():N}";
        var btWithdrawId = $"txn_ooodw_{Guid.NewGuid():N}";
        var createdUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/checkout/sessions")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""{"id":"{{stripeSessionId}}","object":"checkout.session","status":"open","url":"https://checkout.stripe.com/c/pay/{{stripeSessionId}}","expires_at":1797600000}""");
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == $"/v1/payment_intents/{piId}")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""{"id":"{{piId}}","object":"payment_intent","latest_charge":{"id":"{{chId}}","object":"charge","balance_transaction":{"id":"{{btCapId}}","object":"balance_transaction","amount":10000,"currency":"usd","fee":320,"net":9680,"created":{{createdUnix}}} } }""");
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var checkoutResp = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new { productId, priceId, providerCurrencyRouteId = routeId });
        checkoutResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var sessionDto = await checkoutResp.Content.ReadFromJsonAsync<CheckoutSessionDto>();

        // 1. Out-of-order charge.dispute.created + charge.dispute.funds_withdrawn arrive BEFORE checkout.session.completed.
        (await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_ooo_dc_{{Guid.NewGuid():N}}","object":"event","created":{{createdUnix}},"livemode":false,"type":"charge.dispute.created","data":{"object":{"id":"{{disputeId}}","object":"dispute","amount":10000,"currency":"usd","payment_intent":"{{piId}}","reason":"fraudulent","status":"under_review","created":{{createdUnix}}} } }
            """)).Should().Be("Processed");

        (await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_ooo_dw_{{Guid.NewGuid():N}}","object":"event","created":{{createdUnix + 1}},"livemode":false,"type":"charge.dispute.funds_withdrawn","data":{"object":{"id":"{{disputeId}}","object":"dispute","amount":10000,"currency":"usd","payment_intent":"{{piId}}","reason":"fraudulent","status":"under_review","created":{{createdUnix}},"balance_transactions":[{"id":"{{btWithdrawId}}","object":"balance_transaction","amount":-10000,"currency":"usd","fee":1500,"reporting_category":"dispute","created":{{createdUnix + 1}}}]} } }
            """)).Should().Be("Processed");

        // Both emitted Warning UnappliedCaptureDispute findings with structured [disputeId=...]; zero Dispute rows yet.
        (await ScalarSqlAsync<long>("""
            SELECT count(*) FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa AND f."Kind"='UnappliedCaptureDispute' AND f."Severity"='Warning' AND f."ResolvedAt" IS NULL;
            """, ("pa", accountId))).Should().Be(2);
        (await ScalarSqlAsync<long>(
            """SELECT count(*) FROM "Payments"."Disputes" WHERE "ProviderAccountId"=@pa AND "ExternalDisputeId"=@d;""",
            ("pa", accountId), ("d", disputeId))).Should().Be(0);

        // 2. Also insert an unrelated finding whose dispute ID is a prefix-neighbor to prove deterministic matching.
        var neighborDisputeId = $"{disputeId}_other";
        await ExecuteSqlAsync("""
            INSERT INTO "Payments"."ReconciliationRuns" ("Id","ProviderAccountId","Kind","StartedAt","FinishedAt","Status","Counts","TriggeredBy")
            VALUES (@rid, @pa, 'LedgerVsProvider', @ts, @ts, 'Completed', '{"findings": 1}'::jsonb, 'webhook');
            INSERT INTO "Payments"."ReconciliationFindings" ("Id","RunId","Severity","Kind","AggregateId","Detail")
            VALUES (@fid, @rid, 'Warning', 'UnappliedCaptureDispute', NULL, @detail);
            """,
            ("rid", Guid.CreateVersion7()),
            ("pa", accountId),
            ("ts", DateTime.UtcNow.AddSeconds(1)),
            ("fid", Guid.CreateVersion7()),
            ("detail", $"[disputeId={neighborDisputeId}] Stripe dispute '{neighborDisputeId}' references payment 'pi_other' with no matching Purchase row."));

        // 3. Delayed checkout.session.completed arrives -> creates Purchase (Paid, $100 USD).
        (await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_ooo_cap_{{Guid.NewGuid():N}}","object":"event","created":{{createdUnix + 2}},"livemode":false,"type":"checkout.session.completed","data":{"object":{"id":"{{stripeSessionId}}","object":"checkout.session","client_reference_id":"{{sessionDto!.SessionId:D}}","payment_status":"paid","payment_intent":"{{piId}}","amount_total":10000,"currency":"usd"} } }
            """)).Should().Be("Processed");

        var purchaseId = await ScalarSqlAsync<Guid>(
            """SELECT "Id" FROM "Payments"."Purchases" WHERE "CheckoutSessionId"=@s;""",
            ("s", sessionDto.SessionId));
        purchaseId.Should().NotBeEmpty();

        // 4. StripeReconciler runs -> converges Dispute + ProviderTransaction + balanced DisputeLoss, auto-resolves findings for disputeId only.
        _factory.StripeHttp.Handler = (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/v1/balance")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"balance","livemode":false,"available":[{"amount":-1820,"currency":"usd"}],"pending":[]}""");
            if (path == "/v1/disputes")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {"object":"list","has_more":false,"data":[
                      {"id":"{{disputeId}}","object":"dispute","amount":10000,"currency":"usd","payment_intent":"{{piId}}","reason":"fraudulent","status":"under_review","created":{{createdUnix}},
                       "balance_transactions":[{"id":"{{btWithdrawId}}","object":"balance_transaction","amount":-10000,"currency":"usd","fee":1500,"reporting_category":"dispute","created":{{createdUnix + 1}}}]}
                    ]}
                    """);
            }
            if (path == "/v1/balance_transactions")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {"object":"list","has_more":false,"data":[
                      {"id":"{{btCapId}}","object":"balance_transaction","amount":10000,"currency":"usd","fee":320,"type":"charge","created":{{createdUnix}}},
                      {"id":"{{btWithdrawId}}","object":"balance_transaction","amount":-10000,"currency":"usd","fee":1500,"type":"adjustment","reporting_category":"dispute","created":{{createdUnix + 1}}}
                    ]}
                    """);
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"list","has_more":false,"data":[]}""");
        };

        var run1Resp = await adminClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = accountId,
            kind = "LedgerVsProvider"
        });
        run1Resp.StatusCode.Should().Be(HttpStatusCode.OK);

        // Purchase remains Paid (open/under_review dispute), Dispute Open with $100 / $15 fee.
        (await ScalarSqlAsync<string>("""SELECT "Status" FROM "Payments"."Purchases" WHERE "Id"=@p;""", ("p", purchaseId))).Should().Be("Paid");
        (await ScalarSqlAsync<string>("""SELECT "Status" FROM "Payments"."Disputes" WHERE "ExternalDisputeId"=@d;""", ("d", disputeId))).Should().Be("Open");
        (await ScalarSqlAsync<decimal>("""SELECT "Amount" FROM "Payments"."Disputes" WHERE "ExternalDisputeId"=@d;""", ("d", disputeId))).Should().Be(100.00m);
        (await ScalarSqlAsync<decimal>("""SELECT "ProviderDisputeFee" FROM "Payments"."Disputes" WHERE "ExternalDisputeId"=@d;""", ("d", disputeId))).Should().Be(15.00m);
        (await ScalarSqlAsync<long>("""SELECT count(*) FROM "Payments"."ProviderTransactions" WHERE "ProviderAccountId"=@pa AND "ExternalTransactionId"=@tx;""", ("pa", accountId), ("tx", btWithdrawId))).Should().Be(1);
        (await ScalarSqlAsync<long>("""SELECT count(*) FROM "Payments"."LedgerEntries" WHERE "PurchaseId"=@p AND "Type"='DisputeLoss';""", ("p", purchaseId))).Should().Be(1);

        // Balanced DisputeLoss entry check (Dr AcademyPayable 75 / Dr PlatformRevenue 25 / Dr ProviderFees 15 / Cr ProviderAsset 115).
        var lossEntryId = await ScalarSqlAsync<Guid>("""SELECT "Id" FROM "Payments"."LedgerEntries" WHERE "PurchaseId"=@p AND "Type"='DisputeLoss';""", ("p", purchaseId));
        var drTotal = await ScalarSqlAsync<decimal>("""SELECT sum("Amount") FROM "Payments"."LedgerLines" WHERE "EntryId"=@e AND "Direction"='Debit';""", ("e", lossEntryId));
        var crTotal = await ScalarSqlAsync<decimal>("""SELECT sum("Amount") FROM "Payments"."LedgerLines" WHERE "EntryId"=@e AND "Direction"='Credit';""", ("e", lossEntryId));
        drTotal.Should().Be(115.00m);
        crTotal.Should().Be(115.00m);

        // Both findings for disputeId were auto-resolved; neighbor finding was NOT touched.
        (await ScalarSqlAsync<long>("""
            SELECT count(*) FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa AND f."Kind"='UnappliedCaptureDispute' AND f."Detail" LIKE @prefix AND f."ResolvedAt" IS NULL;
            """, ("pa", accountId), ("prefix", $"[disputeId={disputeId}]%"))).Should().Be(0);
        (await ScalarSqlAsync<long>("""
            SELECT count(*) FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa AND f."Kind"='UnappliedCaptureDispute' AND f."Detail" LIKE @prefix AND f."ResolvedAt" IS NOT NULL AND f."ResolvedByUserId" IS NOT NULL;
            """, ("pa", accountId), ("prefix", $"[disputeId={disputeId}]%"))).Should().Be(2);
        (await ScalarSqlAsync<long>("""
            SELECT count(*) FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa AND f."Kind"='UnappliedCaptureDispute' AND f."Detail" LIKE @prefix AND f."ResolvedAt" IS NULL;
            """, ("pa", accountId), ("prefix", $"[disputeId={neighborDisputeId}]%"))).Should().Be(1);

        // Open dispute blocks refunds, and Q41 exposure reflects the single $100 DisputeLoss withdrawal.
        var refundResp = await financeClient.PostAsJsonAsync($"/payments/purchases/{purchaseId}/refunds", new
        {
            amount = 1.00m,
            reasonCode = "RequestedByCustomer",
            revokeAccess = false
        });
        refundResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refundResp.Content.ReadAsStringAsync()).Should().Contain("Refund.OpenDisputeExists");

        var disputeLossExposureAfterRun1 = await ScalarSqlAsync<decimal>("""
            SELECT COALESCE(SUM(l."Amount"), 0)
            FROM "Payments"."LedgerLines" l
            JOIN "Payments"."LedgerEntries" e ON e."Id" = l."EntryId"
            JOIN "Payments"."LedgerAccounts" a ON a."Id" = l."AccountId"
            WHERE e."PurchaseId" = @p AND e."Type" = 'DisputeLoss'
              AND l."Direction" = 'Debit' AND a."Role" IN ('AcademyPayable', 'PlatformRevenue');
            """, ("p", purchaseId));
        disputeLossExposureAfterRun1.Should().Be(100.00m);

        // 5. Repeat StripeReconciler run is 100% idempotent (no duplicate Dispute, ProviderTransaction, LedgerEntry, or extra Q41 deduction).
        var run2Resp = await adminClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = accountId,
            kind = "LedgerVsProvider"
        });
        run2Resp.StatusCode.Should().Be(HttpStatusCode.OK);

        (await ScalarSqlAsync<long>("""SELECT count(*) FROM "Payments"."Disputes" WHERE "ProviderAccountId"=@pa AND "ExternalDisputeId"=@d;""", ("pa", accountId), ("d", disputeId))).Should().Be(1);
        (await ScalarSqlAsync<long>("""SELECT count(*) FROM "Payments"."ProviderTransactions" WHERE "ProviderAccountId"=@pa AND "ExternalTransactionId"=@tx;""", ("pa", accountId), ("tx", btWithdrawId))).Should().Be(1);
        (await ScalarSqlAsync<long>("""SELECT count(*) FROM "Payments"."LedgerEntries" WHERE "PurchaseId"=@p AND "Type"='DisputeLoss';""", ("p", purchaseId))).Should().Be(1);
        var disputeLossExposureAfterRun2 = await ScalarSqlAsync<decimal>("""
            SELECT COALESCE(SUM(l."Amount"), 0)
            FROM "Payments"."LedgerLines" l
            JOIN "Payments"."LedgerEntries" e ON e."Id" = l."EntryId"
            JOIN "Payments"."LedgerAccounts" a ON a."Id" = l."AccountId"
            WHERE e."PurchaseId" = @p AND e."Type" = 'DisputeLoss'
              AND l."Direction" = 'Debit' AND a."Role" IN ('AcademyPayable', 'PlatformRevenue');
            """, ("p", purchaseId));
        disputeLossExposureAfterRun2.Should().Be(100.00m);
        (await ScalarSqlAsync<long>("""
            SELECT count(*) FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa AND f."Kind"='UnappliedCaptureDispute' AND f."Detail" LIKE @prefix AND f."ResolvedAt" IS NULL;
            """, ("pa", accountId), ("prefix", $"[disputeId={disputeId}]%"))).Should().Be(0);
    }

    private async Task<string> SendAndAwaitWebhookAsync(HttpClient webhookClient, string payload)
    {
        var sig = StripePaymentsApiFactory.SignStripePayload(payload, StripePaymentsApiFactory.StripeTestWebhookSecretValue);
        var resp = await PostStripeWebhookAsync(webhookClient, payload, sig);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var eventId = (await resp.Content.ReadFromJsonAsync<WebhookIngestDto>())!.EventId;
        return await WaitForWebhookTerminalAsync(eventId);
    }

    private async Task<StripeTestEnv> SetupStripeCourseAndPurchaseAsync(short? refundWindowDays, decimal priceAmount)
    {
        var tenantId = Guid.NewGuid();
        var adminUserId = Guid.NewGuid();
        var financeUserId = Guid.NewGuid();
        var studentId = Guid.NewGuid();

        using var adminClient = CreateClient(adminUserId, tenantId, "Principal");
        using var studentClient = CreateClient(studentId, tenantId);
        using var webhookClient = _factory.CreateClient();

        var (courseId, planId, productId) = await CreateAndPublishCoursePlanAsync(adminClient, tenantId);

        (await adminClient.PutAsJsonAsync($"/payments/settings/{tenantId}", new
        {
            onlineSellingEnabled = true,
            commissionShare = 0.25m,
            refundWindowDays
        })).StatusCode.Should().Be(HttpStatusCode.OK);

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
            externalAccountId = $"acct_stripe_disp_{accountId:N}",
            status = "Active",
            credentialSecretName = StripePaymentsApiFactory.StripeTestApiKeySecretName,
            webhookSecretName = StripePaymentsApiFactory.StripeTestWebhookSecretName
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        var routeId = Guid.NewGuid();
        _factory.StripeHttp.StubAccountProbe("usd");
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
            amount = priceAmount,
            currency = "USD"
        });
        priceRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var priceId = (await priceRes.Content.ReadFromJsonAsync<PriceDto>())!.PriceId;

        var stripeSessionId = $"cs_disp_{Guid.NewGuid():N}";
        var piId = $"pi_disp_{Guid.NewGuid():N}";
        var chId = $"ch_disp_{Guid.NewGuid():N}";
        var btId = $"txn_dispcap_{Guid.NewGuid():N}";
        var minorAmount = (long)(priceAmount * 100m);
        var createdUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/checkout/sessions")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {"id":"{{stripeSessionId}}","object":"checkout.session","status":"open","url":"https://checkout.stripe.com/c/pay/{{stripeSessionId}}","expires_at":1797600000}
                    """);
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == $"/v1/payment_intents/{piId}")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {
                      "id": "{{piId}}",
                      "object": "payment_intent",
                      "latest_charge": {
                        "id": "{{chId}}",
                        "object": "charge",
                        "balance_transaction": {
                          "id": "{{btId}}",
                          "object": "balance_transaction",
                          "amount": {{minorAmount}},
                          "currency": "usd",
                          "fee": 320,
                          "net": {{minorAmount - 320}},
                          "created": {{createdUnix}}
                        }
                      }
                    }
                    """);
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var checkoutResp = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId,
            priceId,
            providerCurrencyRouteId = routeId
        });
        checkoutResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var sessionDto = await checkoutResp.Content.ReadFromJsonAsync<CheckoutSessionDto>();

        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {
              "id": "evt_cap_{{Guid.NewGuid():N}}",
              "object": "event",
              "created": 1797595200,
              "livemode": false,
              "type": "checkout.session.completed",
              "data": {
                "object": {
                  "id": "{{stripeSessionId}}",
                  "object": "checkout.session",
                  "client_reference_id": "{{sessionDto!.SessionId:D}}",
                  "payment_status": "paid",
                  "payment_intent": "{{piId}}",
                  "amount_total": {{minorAmount}},
                  "currency": "usd"
                }
              }
            }
            """);

        var purchaseId = await ScalarSqlAsync<Guid>(
            """SELECT "Id" FROM "Payments"."Purchases" WHERE "CheckoutSessionId" = @s;""",
            ("s", sessionDto.SessionId));
        purchaseId.Should().NotBeEmpty();

        return new StripeTestEnv(tenantId, adminUserId, financeUserId, studentId, courseId, planId, productId, accountId, purchaseId, piId);
    }

    private async Task<(Guid CourseId, Guid PlanId, Guid ProductId)> CreateAndPublishCoursePlanAsync(HttpClient adminClient, Guid tenantId)
    {
        var principalResp = await adminClient.PostAsJsonAsync("/identity/principals", new
        {
            username = $"stripe-disp-role-{Guid.NewGuid():N}",
            password = "StripePassword123!",
            principalType = "Role",
            name = "StripeDisputeRole"
        });
        principalResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var principalId = (await principalResp.Content.ReadFromJsonAsync<IdDto>())!.Id;

        var subjectResp = await adminClient.PostAsJsonAsync("/courses/subjects", new { name = $"Stripe Dispute Subject {Guid.NewGuid():N}" });
        var subjectId = (await subjectResp.Content.ReadFromJsonAsync<IdDto>())!.Id;

        var courseResp = await adminClient.PostAsJsonAsync("/courses", new
        {
            title = "Stripe Dispute Course",
            description = "Stripe dispute integration test course",
            subjectId
        });
        var courseId = (await courseResp.Content.ReadFromJsonAsync<IdDto>())!.Id;

        var planResp = await adminClient.PostAsJsonAsync($"/courses/{courseId}/plans", new
        {
            courseId,
            name = "Stripe Dispute Plan",
            principalId
        });
        var planId = (await planResp.Content.ReadFromJsonAsync<PlanIdDto>())!.PlanId;

        await adminClient.PostAsJsonAsync($"/courses/{courseId}/sections", new { title = "Section 1" });
        var sectionId = await ScalarSqlAsync<Guid>("""SELECT "Id" FROM "Courses"."CourseSections" WHERE "CourseId"=@c LIMIT 1;""", ("c", courseId));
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
                """SELECT "Id" FROM "Payments"."Products" WHERE "TenantId"=@t AND "ItemId"=@p AND "SourceAvailability"='Available';""",
                ("t", tenantId), ("p", planId));
            if (id is { } pid && pid != Guid.Empty)
                return (courseId, planId, pid);
            await Task.Delay(150);
        }

        throw new TimeoutException("Timed out waiting for Payments Product mirror.");
    }

    private async Task<string> WaitForWebhookTerminalAsync(Guid eventId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var outcome = await ScalarSqlAsync<string?>(
                """SELECT "ProcessingOutcome" FROM "Payments"."WebhookEvents" WHERE "Id"=@id;""",
                ("id", eventId));
            if (outcome is "Processed" or "Duplicate" or "Skipped")
                return outcome;
            await Task.Delay(150);
        }

        var finalOutcome = await ScalarSqlAsync<string?>(
            """SELECT "ProcessingOutcome" FROM "Payments"."WebhookEvents" WHERE "Id"=@id;""",
            ("id", eventId));
        throw new TimeoutException($"Timed out waiting for webhook {eventId}. FinalOutcome={finalOutcome ?? "<null>"}");
    }

    private async Task WaitForWebhookFailedAsync(Guid eventId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var outcome = await ScalarSqlAsync<string?>(
                """SELECT "ProcessingOutcome" FROM "Payments"."WebhookEvents" WHERE "Id"=@id;""",
                ("id", eventId));
            if (outcome == "Failed")
                return;
            await Task.Delay(150);
        }

        throw new TimeoutException($"Timed out waiting for webhook {eventId} to reach Failed.");
    }

    private static async Task<EnrollmentDto> WaitForEnrollmentStatusAsync(HttpClient adminClient, Guid studentId, Guid courseId, string expectedStatus)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var page = await adminClient.GetFromJsonAsync<EnrollmentPageDto>(
                $"/courses/enrollments?StudentId={studentId}&Page=1&PerPage=20");
            var match = page?.Items.FirstOrDefault(e => e.CourseId == courseId);
            if (match is not null && string.Equals(match.Status, expectedStatus, StringComparison.OrdinalIgnoreCase))
                return match;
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
        var client = _factory.CreateClient();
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

    private sealed record StripeTestEnv(
        Guid TenantId,
        Guid AdminUserId,
        Guid FinanceUserId,
        Guid StudentId,
        Guid CourseId,
        Guid PlanId,
        Guid ProductId,
        Guid AccountId,
        Guid PurchaseId,
        string ExternalPaymentId);

    private sealed record IdDto(Guid Id);
    private sealed record PlanIdDto(Guid PlanId);
    private sealed record PriceDto(Guid PriceId);
    private sealed record WebhookIngestDto(Guid EventId, bool IsNew);
    private sealed record CheckoutSessionDto(Guid SessionId, string? ExternalCheckoutId, string HostedUrl);
    private sealed record EnrollmentDto(Guid Id, Guid CourseId, string Status);
    private sealed record EnrollmentPageDto(IReadOnlyList<EnrollmentDto> Items);
}
