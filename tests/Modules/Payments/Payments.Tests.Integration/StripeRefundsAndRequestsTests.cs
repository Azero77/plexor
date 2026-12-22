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
public sealed class StripeRefundsAndRequestsTests : IClassFixture<StripePaymentsApiFactory>, IAsyncLifetime
{
    private readonly StripePaymentsApiFactory _factory;
    private readonly PaymentsApiFactory _primaryFactory;
    private readonly List<Guid> _createdAccountIds = [];

    public StripeRefundsAndRequestsTests(StripePaymentsApiFactory factory, PaymentsApiFactory primaryFactory)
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
    public async Task Student_refund_request_lifecycle_enforces_window_blocking_states_cancel_race_and_lists()
    {
        var expiredPurchaseEnv = await SetupStripeCourseAndPurchaseAsync(
            refundWindowDays: 7,
            priceAmount: 100m,
            paidAtUnix: DateTimeOffset.UtcNow.AddDays(-10).ToUnixTimeSeconds());
        using (var expiredStudentClient = CreateClient(expiredPurchaseEnv.StudentId, expiredPurchaseEnv.TenantId))
        {
            var expiredResp = await expiredStudentClient.PostAsJsonAsync(
                $"/payments/purchases/{expiredPurchaseEnv.PurchaseId}/refund-requests",
                new { reason = "Too late" });
            expiredResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await expiredResp.Content.ReadAsStringAsync()).Should().Contain("RefundRequest.WindowExpired");
        }

        await ExecuteSqlAsync(
            """UPDATE "Payments"."ProviderAccounts" SET "Status" = 'Disabled', "UpdatedAt" = now() WHERE "Id" = @id;""",
            ("id", expiredPurchaseEnv.AccountId));

        var env = await SetupStripeCourseAndPurchaseAsync(
            refundWindowDays: null,
            priceAmount: 100m,
            paidAtUnix: DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds());
        using var adminClient = CreateClient(env.AdminUserId, env.TenantId, "Principal");
        using var financeClient = CreateClient(env.FinanceUserId, env.TenantId, "Principal");
        using var studentClient = CreateClient(env.StudentId, env.TenantId);
        using var otherStudentClient = CreateClient(Guid.NewGuid(), env.TenantId);

        // 1. RefundWindowDays = null -> SelfServiceDisabled
        var disabledResp = await studentClient.PostAsJsonAsync($"/payments/purchases/{env.PurchaseId}/refund-requests", new
        {
            reason = "Window is null"
        });
        disabledResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await disabledResp.Content.ReadAsStringAsync()).Should().Contain("RefundRequest.SelfServiceDisabled");

        // 2. RefundWindowDays = 0 -> SelfServiceDisabled
        (await adminClient.PutAsJsonAsync($"/payments/settings/{env.TenantId}", new
        {
            onlineSellingEnabled = true,
            commissionShare = 0.25m,
            refundWindowDays = (short)0
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var zeroResp = await studentClient.PostAsJsonAsync($"/payments/purchases/{env.PurchaseId}/refund-requests", new
        {
            reason = "Window is zero"
        });
        zeroResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await zeroResp.Content.ReadAsStringAsync()).Should().Contain("RefundRequest.SelfServiceDisabled");

        // 3. Enable 7-day window (PaidAt is 1 day ago -> inside window)
        (await adminClient.PutAsJsonAsync($"/payments/settings/{env.TenantId}", new
        {
            onlineSellingEnabled = true,
            commissionShare = 0.25m,
            refundWindowDays = (short)7
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        // 4. Open dispute blocks request
        var openDisputeId = Guid.CreateVersion7();
        await ExecuteSqlAsync("""
            INSERT INTO "Payments"."Disputes"
                ("Id","PurchaseId","TenantId","ProviderAccountId","ExternalDisputeId","Status","Reason","Amount","Currency","ProviderDisputeFee","OpenedAt")
            VALUES (@id,@p,@t,@pa,@ext,'Open','fraudulent',50,'USD',15,now());
            """,
            ("id", openDisputeId), ("p", env.PurchaseId), ("t", env.TenantId), ("pa", env.AccountId), ("ext", $"dp_open_{Guid.NewGuid():N}"));

        var openDisputeResp = await studentClient.PostAsJsonAsync($"/payments/purchases/{env.PurchaseId}/refund-requests", new
        {
            reason = "Open dispute"
        });
        openDisputeResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await openDisputeResp.Content.ReadAsStringAsync()).Should().Contain("RefundRequest.OpenDisputeExists");

        // Mark dispute Won so request can proceed
        await ExecuteSqlAsync(
            """UPDATE "Payments"."Disputes" SET "Status" = 'Won', "ResolvedAt" = now() WHERE "Id" = @id;""",
            ("id", openDisputeId));

        // 5. Submit valid refund request + duplicate open request rejected
        var createResp = await studentClient.PostAsJsonAsync($"/payments/purchases/{env.PurchaseId}/refund-requests", new
        {
            reason = "Course not needed"
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var created = await createResp.Content.ReadFromJsonAsync<RequestRefundDto>();
        created!.Status.Should().Be("Requested");

        var dupResp = await studentClient.PostAsJsonAsync($"/payments/purchases/{env.PurchaseId}/refund-requests", new
        {
            reason = "Duplicate"
        });
        dupResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await dupResp.Content.ReadAsStringAsync()).Should().Contain("RefundRequest.AlreadyOpen");

        // 6. Ownership + lists (student me, student per-purchase, platform)
        (await otherStudentClient.PostAsJsonAsync($"/payments/refund-requests/{created.RefundRequestId}/cancel", new { }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var myRequests = await studentClient.GetFromJsonAsync<List<RefundRequestItemDto>>("/payments/refund-requests/me");
        myRequests.Should().ContainSingle(r => r.Id == created.RefundRequestId && r.Status == "Requested");

        var purchaseRequests = await studentClient.GetFromJsonAsync<List<RefundRequestItemDto>>(
            $"/payments/purchases/{env.PurchaseId}/refund-requests");
        purchaseRequests.Should().ContainSingle(r => r.Id == created.RefundRequestId);

        (await otherStudentClient.GetFromJsonAsync<List<RefundRequestItemDto>>(
            $"/payments/purchases/{env.PurchaseId}/refund-requests")).Should().BeEmpty();

        var platformList = await financeClient.GetFromJsonAsync<List<RefundRequestItemDto>>(
            $"/payments/refund-requests?tenantId={env.TenantId:D}&status=Requested");
        platformList.Should().ContainSingle(r => r.Id == created.RefundRequestId);

        // 7. Race Cancel vs Decide -> exactly 1 succeeds, 1 conflicts
        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/refunds")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {"id":"re_race_{{Guid.NewGuid():N}}","object":"refund","status":"pending","amount":10000,"currency":"usd"}
                    """);
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var cancelTask = studentClient.PostAsJsonAsync($"/payments/refund-requests/{created.RefundRequestId}/cancel", new { });
        var decideTask = financeClient.PostAsJsonAsync($"/payments/refund-requests/{created.RefundRequestId}/decide", new
        {
            approve = true,
            amount = 100m,
            reasonCode = "RequestedByCustomer",
            revokeAccess = false,
            decisionNotes = "Approve race"
        });

        var raceResults = await Task.WhenAll(cancelTask, decideTask);
        raceResults.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
        raceResults.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(1);
    }

    [Fact]
    public async Task DecideRefundRequest_handles_maker_checker_timeout_retry_returned_fee_ledger_and_Courses_revocation()
    {
        var env = await SetupStripeCourseAndPurchaseAsync(refundWindowDays: 14, priceAmount: 100m);
        using var adminClient = CreateClient(env.AdminUserId, env.TenantId, "Principal");
        using var financeClient = CreateClient(env.FinanceUserId, env.TenantId, "Principal");
        using var studentClient = CreateClient(env.StudentId, env.TenantId);
        using var studentAsFinanceClient = CreateClient(env.StudentId, env.TenantId, "Principal");
        using var webhookClient = _factory.CreateClient();

        // Wait for initial Courses enrollment to be Active
        await WaitForEnrollmentStatusAsync(adminClient, env.StudentId, env.CourseId, "Active");

        // 1. Student submits RefundRequest
        var reqResp = await studentClient.PostAsJsonAsync($"/payments/purchases/{env.PurchaseId}/refund-requests", new
        {
            reason = "Please refund full amount"
        });
        reqResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var refundRequestId = (await reqResp.Content.ReadFromJsonAsync<RequestRefundDto>())!.RefundRequestId;

        // 2. Maker == Checker rejected (403 Forbidden)
        var selfApprove = await studentAsFinanceClient.PostAsJsonAsync($"/payments/refund-requests/{refundRequestId}/decide", new
        {
            approve = true,
            amount = 100m
        });
        selfApprove.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 3. Approve when Stripe times out (504) -> HTTP 200 with Approved + Pending (no ExternalRefundId)
        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/refunds")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.GatewayTimeout,
                    """{"error":{"type":"api_error","message":"Gateway timeout"}}""");
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var timeoutDecide = await financeClient.PostAsJsonAsync($"/payments/refund-requests/{refundRequestId}/decide", new
        {
            approve = true,
            amount = 100m,
            reasonCode = "RequestedByCustomer",
            revokeAccess = false,
            decisionNotes = "Approved after review"
        });
        timeoutDecide.StatusCode.Should().Be(HttpStatusCode.OK);
        var decidedDto = await timeoutDecide.Content.ReadFromJsonAsync<DecideRefundRequestDto>();
        decidedDto!.RefundRequestStatus.Should().Be("Approved");
        decidedDto.RefundStatus.Should().Be("Pending");
        decidedDto.ExternalRefundId.Should().BeNull();
        decidedDto.FailureCode.Should().Be("Refund.ProviderAmbiguous");
        var refundId = decidedDto.RefundId!.Value;

        // 4. Retry pending refund -> sends Idempotency-Key = RefundId, stamps ExternalRefundId while staying Pending
        var extRefundId = $"re_retry_{Guid.NewGuid():N}";
        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/refunds")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {
                      "id": "{{extRefundId}}",
                      "object": "refund",
                      "status": "pending",
                      "amount": 10000,
                      "currency": "usd",
                      "payment_intent": "{{env.ExternalPaymentId}}",
                      "reason": "requested_by_customer",
                      "metadata": {
                        "refund_id": "{{refundId:D}}",
                        "purchase_id": "{{env.PurchaseId:D}}",
                        "tenant_id": "{{env.TenantId:D}}"
                      }
                    }
                    """);
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == $"/v1/refunds/{extRefundId}")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {
                      "id": "{{extRefundId}}",
                      "object": "refund",
                      "status": "succeeded",
                      "amount": 10000,
                      "currency": "usd",
                      "payment_intent": "{{env.ExternalPaymentId}}",
                      "balance_transaction": {
                        "id": "txn_ref_fee_1",
                        "object": "balance_transaction",
                        "amount": -10000,
                        "currency": "usd",
                        "fee": -150,
                        "net": -9850,
                        "created": 1797596000
                      }
                    }
                    """);
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var retryResp = await financeClient.PostAsJsonAsync($"/payments/refunds/{refundId}/retry", new { });
        retryResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var retryDto = await retryResp.Content.ReadFromJsonAsync<IssueRefundDto>();
        retryDto!.Status.Should().Be("Pending");
        retryDto.ExternalRefundId.Should().Be(extRefundId);

        _factory.StripeHttp.Requests
            .Where(r => r.PathAndQuery == "/v1/refunds")
            .Should().OnlyContain(r => r.Headers["Idempotency-Key"] == refundId.ToString("D"));

        // 5. Deliver signed refund.updated (succeeded with returned fee 1.50 USD)
        var refundUpdatedJson = $$"""
            {
              "id": "evt_ref_upd_{{Guid.NewGuid():N}}",
              "object": "event",
              "created": 1797596000,
              "livemode": false,
              "type": "refund.updated",
              "data": {
                "object": {
                  "id": "{{extRefundId}}",
                  "object": "refund",
                  "status": "succeeded",
                  "amount": 10000,
                  "currency": "usd",
                  "payment_intent": "{{env.ExternalPaymentId}}",
                  "reason": "requested_by_customer",
                  "metadata": {
                    "refund_id": "{{refundId:D}}",
                    "purchase_id": "{{env.PurchaseId:D}}",
                    "tenant_id": "{{env.TenantId:D}}"
                  }
                }
              }
            }
            """;

        var hookResp = await PostStripeWebhookAsync(webhookClient, refundUpdatedJson,
            StripePaymentsApiFactory.SignStripePayload(refundUpdatedJson, StripePaymentsApiFactory.StripeTestWebhookSecretValue));
        hookResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var hookEvt = await hookResp.Content.ReadFromJsonAsync<WebhookIngestDto>();
        await WaitForWebhookTerminalAsync(hookEvt!.EventId);

        // Verify Refund, Purchase, LedgerEntry (including returned fee), and Courses enrollment revocation
        (await ScalarSqlAsync<string>("""SELECT "Status" FROM "Payments"."Refunds" WHERE "Id" = @id;""", ("id", refundId)))
            .Should().Be("Succeeded");
        (await ScalarSqlAsync<decimal>("""SELECT "ProviderFeeRefunded" FROM "Payments"."Refunds" WHERE "Id" = @id;""", ("id", refundId)))
            .Should().Be(1.50m);
        (await ScalarSqlAsync<string>("""SELECT "Status" FROM "Payments"."Purchases" WHERE "Id" = @id;""", ("id", env.PurchaseId)))
            .Should().Be("Refunded");
        (await ScalarSqlAsync<DateTime?>("""SELECT "RefundedAt" FROM "Payments"."Purchases" WHERE "Id" = @id;""", ("id", env.PurchaseId)))
            .Should().NotBeNull();

        var entryId = await ScalarSqlAsync<Guid>(
            """SELECT "Id" FROM "Payments"."LedgerEntries" WHERE "RefundId" = @r AND "Type" = 'RefundReversal';""",
            ("r", refundId));
        entryId.Should().NotBeEmpty();

        // Returned fee leg: Credit ProviderFees 1.50
        (await ScalarSqlAsync<decimal>("""
            SELECT l."Amount"
            FROM "Payments"."LedgerLines" l
            JOIN "Payments"."LedgerAccounts" a ON a."Id" = l."AccountId"
            WHERE l."EntryId" = @e AND a."Role" = 'ProviderFees' AND l."Direction" = 'Credit';
            """, ("e", entryId))).Should().Be(1.50m);

        var revoked = await WaitForEnrollmentStatusAsync(adminClient, env.StudentId, env.CourseId, "Inactive");
        revoked.Status.Should().Be("Inactive");
    }

    [Fact]
    public async Task IssuePlatformRefund_supports_partial_without_revoke_then_flagged_partial_revocation_and_async_failure_release()
    {
        var env = await SetupStripeCourseAndPurchaseAsync(refundWindowDays: 14, priceAmount: 100m);
        using var adminClient = CreateClient(env.AdminUserId, env.TenantId, "Principal");
        using var financeClient = CreateClient(env.FinanceUserId, env.TenantId, "Principal");
        using var webhookClient = _factory.CreateClient();

        await WaitForEnrollmentStatusAsync(adminClient, env.StudentId, env.CourseId, "Active");

        // 0. Open Dispute with DisputeLoss (20 USD) must reduce Q41 capacity WITHOUT flipping Purchase to Refunded
        var openDisputeId = Guid.CreateVersion7();
        var disputeTxId = Guid.CreateVersion7();
        var now = DateTime.UtcNow;
        await ExecuteSqlAsync("""
            INSERT INTO "Payments"."Disputes"
                ("Id","PurchaseId","TenantId","ProviderAccountId","ExternalDisputeId","Status","Reason","Amount","Currency","ProviderDisputeFee","OpenedAt")
            VALUES (@did,@p,@t,@pa,@ext,'Open','general',20,'USD',15,@now);

            INSERT INTO "Payments"."ProviderTransactions"
                ("Id","ProviderAccountId","ExternalTransactionId","Type","Direction","Amount","Currency","FeeAmount","OccurredAt","RecordedAt")
            VALUES (@txid,@pa,@extTx,'DisputeWithdrawal','Outgoing',20,'USD',15,@now,@now);
            """,
            ("did", openDisputeId), ("p", env.PurchaseId), ("t", env.TenantId), ("pa", env.AccountId),
            ("ext", $"dp_part_{Guid.NewGuid():N}"), ("now", now),
            ("txid", disputeTxId), ("extTx", $"txn_dp_w_{Guid.NewGuid():N}"));

        // Insert DisputeLoss ledger entry via post_ledger_entry so WithdrawnUnreinstatedDisputeExposure = 20, LostDisputeWithdrawnTotal = 0
        await ExecuteSqlAsync("""
            SELECT "Payments".post_ledger_entry(jsonb_build_object(
                'entry', jsonb_build_object(
                    'id', @eid,
                    'type', 'DisputeLoss',
                    'tenantId', @t,
                    'providerAccountId', @pa,
                    'providerTransactionId', @txid,
                    'purchaseId', @p,
                    'disputeId', @did,
                    'effectiveAt', @now,
                    'description', 'Open dispute withdrawal'
                ),
                'lines', jsonb_build_array(
                    jsonb_build_object('id', gen_random_uuid(), 'accountId', (SELECT "Id" FROM "Payments"."LedgerAccounts" WHERE "Role"='AcademyPayable' AND "TenantId"=@t AND "ProviderAccountId"=@pa AND "Currency"='USD'), 'direction', 'Debit', 'amount', 15, 'currency', 'USD', 'tenantId', @t),
                    jsonb_build_object('id', gen_random_uuid(), 'accountId', (SELECT "Id" FROM "Payments"."LedgerAccounts" WHERE "Role"='PlatformRevenue' AND "ProviderAccountId"=@pa AND "Currency"='USD'), 'direction', 'Debit', 'amount', 5, 'currency', 'USD', 'tenantId', @t),
                    jsonb_build_object('id', gen_random_uuid(), 'accountId', (SELECT "Id" FROM "Payments"."LedgerAccounts" WHERE "Role"='ProviderAsset' AND "ProviderAccountId"=@pa AND "Currency"='USD'), 'direction', 'Credit', 'amount', 20, 'currency', 'USD', 'tenantId', @t)
                )
            ));
            """,
            ("eid", Guid.CreateVersion7()), ("t", env.TenantId), ("pa", env.AccountId),
            ("txid", disputeTxId), ("p", env.PurchaseId), ("did", openDisputeId), ("now", now));

        // Open dispute blocks IssuePlatformRefund
        var openDisputeBlocked = await financeClient.PostAsJsonAsync($"/payments/purchases/{env.PurchaseId}/refunds", new
        {
            amount = 40m,
            reasonCode = "RequestedByCustomer",
            revokeAccess = false
        });
        openDisputeBlocked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await openDisputeBlocked.Content.ReadAsStringAsync()).Should().Contain("Refund.OpenDisputeExists");

        // Resolve dispute Won and reinstate funds
        var winTxId = Guid.CreateVersion7();
        await ExecuteSqlAsync("""
            UPDATE "Payments"."Disputes" SET "Status" = 'Won', "ResolvedAt" = @now WHERE "Id" = @did;
            INSERT INTO "Payments"."ProviderTransactions"
                ("Id","ProviderAccountId","ExternalTransactionId","Type","Direction","Amount","Currency","FeeAmount","OccurredAt","RecordedAt")
            VALUES (@txid,@pa,@extTx,'DisputeReinstatement','Incoming',20,'USD',0,@now,@now);
            SELECT "Payments".post_ledger_entry(jsonb_build_object(
                'entry', jsonb_build_object(
                    'id', @eid,
                    'type', 'DisputeWon',
                    'tenantId', @t,
                    'providerAccountId', @pa,
                    'providerTransactionId', @txid,
                    'purchaseId', @p,
                    'disputeId', @did,
                    'effectiveAt', @now,
                    'description', 'Dispute reinstated'
                ),
                'lines', jsonb_build_array(
                    jsonb_build_object('id', gen_random_uuid(), 'accountId', (SELECT "Id" FROM "Payments"."LedgerAccounts" WHERE "Role"='ProviderAsset' AND "ProviderAccountId"=@pa AND "Currency"='USD'), 'direction', 'Debit', 'amount', 20, 'currency', 'USD', 'tenantId', @t),
                    jsonb_build_object('id', gen_random_uuid(), 'accountId', (SELECT "Id" FROM "Payments"."LedgerAccounts" WHERE "Role"='AcademyPayable' AND "TenantId"=@t AND "ProviderAccountId"=@pa AND "Currency"='USD'), 'direction', 'Credit', 'amount', 15, 'currency', 'USD', 'tenantId', @t),
                    jsonb_build_object('id', gen_random_uuid(), 'accountId', (SELECT "Id" FROM "Payments"."LedgerAccounts" WHERE "Role"='PlatformRevenue' AND "ProviderAccountId"=@pa AND "Currency"='USD'), 'direction', 'Credit', 'amount', 5, 'currency', 'USD', 'tenantId', @t)
                )
            ));
            """,
            ("did", openDisputeId), ("now", now.AddMinutes(1)), ("txid", winTxId), ("pa", env.AccountId),
            ("extTx", $"txn_dp_win_{Guid.NewGuid():N}"), ("eid", Guid.CreateVersion7()), ("t", env.TenantId), ("p", env.PurchaseId));

        // 1. Direct platform partial refund (30 USD) that fails asynchronously via refund.failed webhook
        var reFailId = $"re_async_fail_{Guid.NewGuid():N}";
        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/refunds")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {"id":"{{reFailId}}","object":"refund","status":"pending","amount":3000,"currency":"usd"}
                    """);
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var failIssueResp = await financeClient.PostAsJsonAsync($"/payments/purchases/{env.PurchaseId}/refunds", new
        {
            amount = 30m,
            reasonCode = "RequestedByCustomer",
            revokeAccess = false,
            reason = "Will fail async"
        });
        failIssueResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var failedRefundId = (await failIssueResp.Content.ReadFromJsonAsync<IssueRefundDto>())!.RefundId;

        var refundFailedJson = $$"""
            {
              "id": "evt_ref_fail_{{Guid.NewGuid():N}}",
              "object": "event",
              "created": 1797596100,
              "livemode": false,
              "type": "refund.failed",
              "data": {
                "object": {
                  "id": "{{reFailId}}",
                  "object": "refund",
                  "status": "failed",
                  "amount": 3000,
                  "currency": "usd",
                  "failure_reason": "expired_or_canceled_card",
                  "payment_intent": "{{env.ExternalPaymentId}}",
                  "metadata": { "refund_id": "{{failedRefundId:D}}" }
                }
              }
            }
            """;
        var failHookResp = await PostStripeWebhookAsync(webhookClient, refundFailedJson,
            StripePaymentsApiFactory.SignStripePayload(refundFailedJson, StripePaymentsApiFactory.StripeTestWebhookSecretValue));
        await WaitForWebhookTerminalAsync((await failHookResp.Content.ReadFromJsonAsync<WebhookIngestDto>())!.EventId);

        (await ScalarSqlAsync<string>("""SELECT "Status" FROM "Payments"."Refunds" WHERE "Id" = @id;""", ("id", failedRefundId)))
            .Should().Be("Failed");
        var failAuditPayload = await ScalarSqlAsync<string>(
            """SELECT "Payload"::text FROM "Payments"."PaymentsAuditLogs" WHERE "AggregateId" = @id AND "Action" = 'RefundFailed';""",
            ("id", failedRefundId));
        using (var failDoc = JsonDocument.Parse(failAuditPayload))
            failDoc.RootElement.GetProperty("failureReason").GetString().Should().Be("expired_or_canceled_card");
        (await ScalarSqlAsync<long>("""SELECT count(*) FROM "Payments"."LedgerEntries" WHERE "RefundId" = @r;""", ("r", failedRefundId)))
            .Should().Be(0);

        // 2. Partial refund (40 USD, RevokeAccess = false) -> PartiallyRefunded, enrollment STAYS Active
        var rePart1 = $"re_part1_{Guid.NewGuid():N}";
        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/refunds")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""{"id":"{{rePart1}}","object":"refund","status":"pending","amount":4000,"currency":"usd"}""");
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == $"/v1/refunds/{rePart1}")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {"id":"{{rePart1}}","object":"refund","status":"succeeded","amount":4000,"currency":"usd","balance_transaction":{"id":"txn_part1_{{Guid.NewGuid():N}}","object":"balance_transaction","amount":-4000,"currency":"usd","fee":0,"net":-4000,"created":1797596200} }
                    """);
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var part1Resp = await financeClient.PostAsJsonAsync($"/payments/purchases/{env.PurchaseId}/refunds", new
        {
            amount = 40m,
            reasonCode = "RequestedByCustomer",
            revokeAccess = false,
            reason = "Partial 1"
        });
        part1Resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var part1Id = (await part1Resp.Content.ReadFromJsonAsync<IssueRefundDto>())!.RefundId;

        var part1HookJson = $$"""
            {"id":"evt_p1_{{Guid.NewGuid():N}}","object":"event","created":1797596200,"livemode":false,"type":"refund.updated","data":{"object":{"id":"{{rePart1}}","object":"refund","status":"succeeded","amount":4000,"currency":"usd","payment_intent":"{{env.ExternalPaymentId}}","metadata":{"refund_id":"{{part1Id:D}}"} } } }
            """;
        var p1Hook = await PostStripeWebhookAsync(webhookClient, part1HookJson,
            StripePaymentsApiFactory.SignStripePayload(part1HookJson, StripePaymentsApiFactory.StripeTestWebhookSecretValue));
        await WaitForWebhookTerminalAsync((await p1Hook.Content.ReadFromJsonAsync<WebhookIngestDto>())!.EventId);

        (await ScalarSqlAsync<string>("""SELECT "Status" FROM "Payments"."Purchases" WHERE "Id" = @p;""", ("p", env.PurchaseId)))
            .Should().Be("PartiallyRefunded");
        await Task.Delay(700);
        (await WaitForEnrollmentStatusAsync(adminClient, env.StudentId, env.CourseId, "Active")).Status.Should().Be("Active");

        // 3. Partial refund (20 USD, RevokeAccess = true) -> PartiallyRefunded, Courses enrollment MUST become Inactive
        var rePart2 = $"re_part2_{Guid.NewGuid():N}";
        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/refunds")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""{"id":"{{rePart2}}","object":"refund","status":"pending","amount":2000,"currency":"usd"}""");
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == $"/v1/refunds/{rePart2}")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {"id":"{{rePart2}}","object":"refund","status":"succeeded","amount":2000,"currency":"usd","balance_transaction":{"id":"txn_part2_{{Guid.NewGuid():N}}","object":"balance_transaction","amount":-2000,"currency":"usd","fee":0,"net":-2000,"created":1797596300} }
                    """);
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var part2Resp = await financeClient.PostAsJsonAsync($"/payments/purchases/{env.PurchaseId}/refunds", new
        {
            amount = 20m,
            reasonCode = "Fraudulent",
            revokeAccess = true,
            reason = "Partial 2 flagged"
        });
        part2Resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var part2Id = (await part2Resp.Content.ReadFromJsonAsync<IssueRefundDto>())!.RefundId;

        var part2HookJson = $$"""
            {"id":"evt_p2_{{Guid.NewGuid():N}}","object":"event","created":1797596300,"livemode":false,"type":"refund.updated","data":{"object":{"id":"{{rePart2}}","object":"refund","status":"succeeded","amount":2000,"currency":"usd","payment_intent":"{{env.ExternalPaymentId}}","metadata":{"refund_id":"{{part2Id:D}}"} } } }
            """;
        var p2Hook = await PostStripeWebhookAsync(webhookClient, part2HookJson,
            StripePaymentsApiFactory.SignStripePayload(part2HookJson, StripePaymentsApiFactory.StripeTestWebhookSecretValue));
        await WaitForWebhookTerminalAsync((await p2Hook.Content.ReadFromJsonAsync<WebhookIngestDto>())!.EventId);

        (await WaitForEnrollmentStatusAsync(adminClient, env.StudentId, env.CourseId, "Inactive")).Status.Should().Be("Inactive");
    }

    [Fact]
    public async Task Provider_originated_refund_two_step_flush_over_capacity_race_and_concurrent_local_reservation_race()
    {
        // Part A: Simultaneous local refund reservation race on Purchase 1
        var env1 = await SetupStripeCourseAndPurchaseAsync(refundWindowDays: 14, priceAmount: 100m);
        using var finance1Client = CreateClient(env1.FinanceUserId, env1.TenantId, "Principal");
        using var finance2Client = CreateClient(Guid.NewGuid(), env1.TenantId, "Principal");

        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/refunds")
            {
                var idKey = req.Headers.TryGetValues("Idempotency-Key", out var vals) ? vals.First() : Guid.NewGuid().ToString("D");
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""{"id":"re_conc_{{idKey[..8]}}","object":"refund","status":"pending","amount":6000,"currency":"usd"}""");
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var t1 = finance1Client.PostAsJsonAsync($"/payments/purchases/{env1.PurchaseId}/refunds", new { amount = 60m, reasonCode = "RequestedByCustomer" });
        var t2 = finance2Client.PostAsJsonAsync($"/payments/purchases/{env1.PurchaseId}/refunds", new { amount = 60m, reasonCode = "RequestedByCustomer" });
        var concResults = await Task.WhenAll(t1, t2);
        concResults.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
        concResults.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(1);

        (await ScalarSqlAsync<long>("""SELECT count(*) FROM "Payments"."Refunds" WHERE "PurchaseId" = @p AND "Status" = 'Pending';""", ("p", env1.PurchaseId)))
            .Should().Be(1);

        // Part B: Provider-originated (Stripe Dashboard) refund arrives ALREADY Succeeded while 60 USD local Pending Refund exists ->
        // TR_Refunds_InitialState two-step insert/flush/update succeeds, Critical finding raised, Purchase transitions cleanly even when total > 100!
        using var webhookClient = _factory.CreateClient();
        var reDashId = $"re_dash_{Guid.NewGuid():N}";
        var btDashId = $"txn_dash_{Guid.NewGuid():N}";
        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == $"/v1/refunds/{reDashId}")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {"id":"{{reDashId}}","object":"refund","status":"succeeded","amount":6000,"currency":"usd","balance_transaction":{"id":"{{btDashId}}","object":"balance_transaction","amount":-6000,"currency":"usd","fee":0,"net":-6000,"created":1797596500} }
                    """);
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var dashJson = $$"""
            {
              "id": "evt_dash_{{Guid.NewGuid():N}}",
              "object": "event",
              "created": 1797596500,
              "livemode": false,
              "type": "refund.updated",
              "data": {
                "object": {
                  "id": "{{reDashId}}",
                  "object": "refund",
                  "status": "succeeded",
                  "amount": 6000,
                  "currency": "usd",
                  "payment_intent": "{{env1.ExternalPaymentId}}"
                }
              }
            }
            """;
        var dashHook = await PostStripeWebhookAsync(webhookClient, dashJson,
            StripePaymentsApiFactory.SignStripePayload(dashJson, StripePaymentsApiFactory.StripeTestWebhookSecretValue));
        dashHook.StatusCode.Should().Be(HttpStatusCode.OK);
        await WaitForWebhookTerminalAsync((await dashHook.Content.ReadFromJsonAsync<WebhookIngestDto>())!.EventId);

        (await ScalarSqlAsync<string>("""SELECT "Source" FROM "Payments"."Refunds" WHERE "ExternalRefundId" = @ext;""", ("ext", reDashId)))
            .Should().Be("Provider");
        (await ScalarSqlAsync<string>("""SELECT "Status" FROM "Payments"."Refunds" WHERE "ExternalRefundId" = @ext;""", ("ext", reDashId)))
            .Should().Be("Succeeded");
        (await ScalarSqlAsync<long>("""
            SELECT count(*) FROM "Payments"."ReconciliationFindings"
            WHERE "Severity" = 'Critical' AND "Kind" = 'ProviderRefundOverCapacity';
            """)).Should().BeGreaterThan(0);

        // Unapplied-capture refund webhook resolves cleanly with Critical finding rather than infinite retry loop
        var unappliedRefundJson = $$"""
            {
              "id": "evt_unapplied_ref_{{Guid.NewGuid():N}}",
              "object": "event",
              "created": 1797596600,
              "livemode": false,
              "type": "refund.created",
              "data": {
                "object": {
                  "id": "re_missing_{{Guid.NewGuid():N}}",
                  "object": "refund",
                  "status": "pending",
                  "amount": 2500,
                  "currency": "usd",
                  "payment_intent": "pi_does_not_exist_{{Guid.NewGuid():N}}"
                }
              }
            }
            """;
        var unappliedResp = await PostStripeWebhookAsync(webhookClient, unappliedRefundJson,
            StripePaymentsApiFactory.SignStripePayload(unappliedRefundJson, StripePaymentsApiFactory.StripeTestWebhookSecretValue));
        unappliedResp.StatusCode.Should().Be(HttpStatusCode.OK);
        await WaitForWebhookTerminalAsync((await unappliedResp.Content.ReadFromJsonAsync<WebhookIngestDto>())!.EventId);

        (await ScalarSqlAsync<long>("""
            SELECT count(*) FROM "Payments"."ReconciliationFindings"
            WHERE "Severity" = 'Critical' AND "Kind" = 'UnappliedCaptureRefund';
            """)).Should().BeGreaterThan(0);
    }

    private async Task<StripeTestEnv> SetupStripeCourseAndPurchaseAsync(short? refundWindowDays, decimal priceAmount, long? paidAtUnix = null)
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

        var accountId = Guid.NewGuid();
        _createdAccountIds.Add(accountId);
        (await adminClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = accountId,
            providerName = "stripe",
            environment = "Test",
            externalAccountId = $"acct_stripe_ref_{accountId:N}",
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

        var stripeSessionId = $"cs_ref_{Guid.NewGuid():N}";
        var piId = $"pi_ref_{Guid.NewGuid():N}";
        var chId = $"ch_ref_{Guid.NewGuid():N}";
        var btId = $"txn_refcap_{Guid.NewGuid():N}";
        var minorAmount = (long)(priceAmount * 100m);
        var createdUnix = paidAtUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();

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

        var paidBody = $$"""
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
            """;

        var paidResp = await PostStripeWebhookAsync(webhookClient, paidBody,
            StripePaymentsApiFactory.SignStripePayload(paidBody, StripePaymentsApiFactory.StripeTestWebhookSecretValue));
        paidResp.StatusCode.Should().Be(HttpStatusCode.OK);
        await WaitForWebhookTerminalAsync((await paidResp.Content.ReadFromJsonAsync<WebhookIngestDto>())!.EventId);

        var purchaseId = await ScalarSqlAsync<Guid>(
            """SELECT "Id" FROM "Payments"."Purchases" WHERE "CheckoutSessionId" = @s;""",
            ("s", sessionDto.SessionId));
        purchaseId.Should().NotBeEmpty("Purchase must be captured before refund tests run");

        return new StripeTestEnv(tenantId, adminUserId, financeUserId, studentId, courseId, planId, productId, accountId, purchaseId, piId);
    }

    private async Task<(Guid CourseId, Guid PlanId, Guid ProductId)> CreateAndPublishCoursePlanAsync(HttpClient adminClient, Guid tenantId)
    {
        var principalResp = await adminClient.PostAsJsonAsync("/identity/principals", new
        {
            username = $"stripe-ref-role-{Guid.NewGuid():N}",
            password = "StripePassword123!",
            principalType = "Role",
            name = "StripeRefundRole"
        });
        principalResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var principalId = (await principalResp.Content.ReadFromJsonAsync<IdDto>())!.Id;

        var subjectResp = await adminClient.PostAsJsonAsync("/courses/subjects", new { name = $"Stripe Refund Subject {Guid.NewGuid():N}" });
        var subjectId = (await subjectResp.Content.ReadFromJsonAsync<IdDto>())!.Id;

        var courseResp = await adminClient.PostAsJsonAsync("/courses", new
        {
            title = "Stripe Refund Course",
            description = "Stripe refund integration test course",
            subjectId
        });
        var courseId = (await courseResp.Content.ReadFromJsonAsync<IdDto>())!.Id;

        var planResp = await adminClient.PostAsJsonAsync($"/courses/{courseId}/plans", new
        {
            courseId,
            name = "Stripe Refund Plan",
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

    private async Task WaitForWebhookTerminalAsync(Guid eventId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var outcome = await ScalarSqlAsync<string?>(
                """SELECT "ProcessingOutcome" FROM "Payments"."WebhookEvents" WHERE "Id"=@id;""",
                ("id", eventId));
            if (outcome is "Processed" or "Duplicate" or "Skipped")
                return;
            await Task.Delay(150);
        }

        var finalOutcome = await ScalarSqlAsync<string?>(
            """SELECT "ProcessingOutcome" FROM "Payments"."WebhookEvents" WHERE "Id"=@id;""",
            ("id", eventId));
        throw new TimeoutException(
            $"Timed out waiting for webhook {eventId} to reach terminal outcome. FinalOutcome={finalOutcome ?? "<null>"}, ConsumeEvents=[{string.Join(" | ", _factory.ConsumeEvents)}]");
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
    private sealed record RequestRefundDto(Guid RefundRequestId, Guid PurchaseId, string Status);
    private sealed record RefundRequestItemDto(Guid Id, Guid PurchaseId, Guid TenantId, Guid RequestedByUserId, string Status);
    private sealed record DecideRefundRequestDto(Guid RefundRequestId, Guid PurchaseId, string RefundRequestStatus, Guid? RefundId, string? RefundStatus, string? ExternalRefundId, string? FailureCode);
    private sealed record IssueRefundDto(Guid RefundId, Guid PurchaseId, string Status, string? ExternalRefundId, string? FailureCode);
    private sealed record EnrollmentDto(Guid Id, Guid CourseId, string Status);
    private sealed record EnrollmentPageDto(IReadOnlyList<EnrollmentDto> Items);
}
