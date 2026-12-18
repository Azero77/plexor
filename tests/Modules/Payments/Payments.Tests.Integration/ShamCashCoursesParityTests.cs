using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Queries;
using FluentAssertions;
using Npgsql;
using Payments.Tests.Integration.Abstractions;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using Xunit;
using Response = WireMock.ResponseBuilders.Response;

namespace Payments.Tests.Integration;

/// <summary>
/// Cross-module ShamCash &lt;-&gt; Courses parity integration tests (issue #80 AC2, sham_cash_payments_transaction_flows.md §11).
/// Proves Courses CoursePlanAvailabilityChanged mirror, real EF Outbox + PurchaseActivatedConsumer enrollment grant,
/// partial unflagged reversal preservation, partial flagged reversal revocation, full reversal revocation even with RevokeAccess=false,
/// transaction-history overlap idempotency, unsupported ordinary RefundRequest rejection, and zero Disputes rows.
/// </summary>
[Collection("PaymentsApi")]
public sealed class ShamCashCoursesParityTests : IClassFixture<RealShamCashPaymentsApiFactory>, IAsyncLifetime
{
    private static long _nextTxnId = 900_000_000L;
    private readonly RealShamCashPaymentsApiFactory _factory;
    private readonly PaymentsApiFactory _primaryFactory;
    private readonly List<Guid> _createdAccountIds = [];

    public ShamCashCoursesParityTests(
        RealShamCashPaymentsApiFactory factory,
        PaymentsApiFactory primaryFactory)
    {
        _factory = factory;
        _primaryFactory = primaryFactory;
        _factory.UseSharedDatabase(primaryFactory);
    }

    public async Task InitializeAsync()
    {
        _factory.WireMock.Reset();
        _factory.Secrets.ResetToDefaults();
        _factory.PublishedActivations.Clear();
        _factory.PublishedRevocations.Clear();
        _factory.ConsumeEvents.Clear();
        using var _ = _factory.CreateClient();
        _factory.EnsureActivationObserverAttached();

        await ExecuteSqlAsync("""
            UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = false;
            UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = true WHERE "Name" = 'sham-cash';
            """);
    }

    public async Task DisposeAsync()
    {
        foreach (var accountId in _createdAccountIds)
        {
            await ExecuteSqlAsync("""
                UPDATE "Payments"."ProviderAccounts"
                SET "Status" = 'Disabled', "UpdatedAt" = now()
                WHERE "Id" = @id;
                """, ("id", accountId));
        }

        _createdAccountIds.Clear();
    }

    [Fact]
    public async Task ShamCash_purchase_grants_Courses_enrollment_and_only_flagged_or_full_reversal_revokes_it_with_zero_disputes()
    {
        var tenantId = Guid.NewGuid();
        var adminUserId = Guid.NewGuid();
        var checkerUserId = Guid.NewGuid();
        var student1Id = Guid.NewGuid();
        var student2Id = Guid.NewGuid();

        // 1. Create Identity Principal for CoursePlan and publish a real Course + CoursePlan in Courses module.
        using var adminClient = CreateClient(adminUserId, tenantId, authMethod: "Principal");
        using var checkerClient = CreateClient(checkerUserId, tenantId, authMethod: "Principal");

        var principalResp = await adminClient.PostAsJsonAsync("/identity/principals", new
        {
            username = $"plan-role-{Guid.NewGuid():N}",
            password = "ParityPassword123!",
            principalType = "Role",
            name = "ShamCashParityRole"
        });
        principalResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var principalId = (await principalResp.Content.ReadFromJsonAsync<IdDto>())!.Id;

        var subjectResp = await adminClient.PostAsJsonAsync("/courses/subjects", new
        {
            name = $"Payments Parity Subject {Guid.NewGuid():N}"
        });
        subjectResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var subjectId = (await subjectResp.Content.ReadFromJsonAsync<IdDto>())!.Id;

        var courseResp = await adminClient.PostAsJsonAsync("/courses", new
        {
            title = "ShamCash Parity Course",
            description = "Cross-module grant and revoke parity",
            subjectId
        });
        courseResp.IsSuccessStatusCode.Should().BeTrue();
        var courseId = (await courseResp.Content.ReadFromJsonAsync<IdDto>())!.Id;

        var planResp = await adminClient.PostAsJsonAsync($"/courses/{courseId}/plans", new
        {
            courseId,
            name = "Full Access Plan",
            principalId
        });
        planResp.IsSuccessStatusCode.Should().BeTrue();
        var planId = (await planResp.Content.ReadFromJsonAsync<PlanIdDto>())!.PlanId;

        var sectionResp = await adminClient.PostAsJsonAsync($"/courses/{courseId}/sections", new { title = "Unit 1" });
        sectionResp.IsSuccessStatusCode.Should().BeTrue();
        var sectionId = await ScalarSqlAsync<Guid>("""
            SELECT "Id" FROM "Courses"."CourseSections" WHERE "CourseId" = @courseId LIMIT 1;
            """, ("courseId", courseId));

        var itemContent = JsonDocument.Parse(@"[{""type"":""inline"",""tiptap"":{""type"":""doc""}}]").RootElement;
        var itemResp = await adminClient.PostAsJsonAsync($"/courses/{courseId}/sections/{sectionId}/items", new
        {
            courseId,
            sectionId,
            title = "Lesson 1",
            mainType = "Article",
            content = itemContent
        });
        itemResp.IsSuccessStatusCode.Should().BeTrue();

        // Satisfy CourseOverview cover readiness before publishing
        await ExecuteSqlAsync("""
            UPDATE "Courses"."CourseOverviews"
            SET "CoverImageDocumentId" = @coverId,
                "DescriptionContent" = '{"type":"doc","content":[]}'::jsonb
            WHERE "CourseId" = @courseId;
            """, ("coverId", Guid.NewGuid()), ("courseId", courseId));

        var publishResp = await adminClient.PatchAsJsonAsync($"/courses/{courseId}/publish", new { });
        publishResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // 2. Wait for CoursePlanAvailabilityChangedIntegrationEvent -> Payments Product mirror
        var productId = await WaitForMirroredProductIdAsync(adminClient, planId);

        // 3. Configure Academy payment settings, ShamCash account + SYP route, and Product price
        (await adminClient.PutAsJsonAsync($"/payments/settings/{tenantId}", new
        {
            onlineSellingEnabled = true,
            commissionShare = 0.20m,
            refundWindowDays = (short?)7
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var accountId = Guid.NewGuid();
        var extAccountId = $"sc-parity-{Guid.NewGuid():N}";
        var accountResp = await adminClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = accountId,
            providerName = "sham-cash",
            environment = "Test",
            externalAccountId = extAccountId,
            status = "Active",
            credentialSecretName = PaymentsApiFactory.ConfiguredShamCashSecretName,
            webhookSecretName = RealShamCashPaymentsApiFactory.WebhookSecretName
        });
        accountResp.StatusCode.Should().Be(HttpStatusCode.Created);
        _createdAccountIds.Add(accountId);

        var routeId = Guid.NewGuid();
        (await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId,
            integrationCurrency = "SYP",
            settlementCurrency = "SYP",
            presentmentMode = "Exact",
            enabled = true,
            shortHoldDays = (short)0,
            reserveRate = 0m,
            disputeHoldDays = (short)0,
            requiresDailyReconciliation = true
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var priceResp = await adminClient.PostAsJsonAsync("/payments/prices", new
        {
            productId,
            amount = 100m,
            currency = "SYP"
        });
        priceResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var priceId = (await priceResp.Content.ReadFromJsonAsync<PriceIdDto>())!.PriceId;

        // 4. Student 1 completes ShamCash checkout + signed /transactions webhook -> Courses grants Active enrollment
        var (purchase1Id, txn1Id, paid1At) = await CompleteShamCashPurchaseAsync(
            student1Id, tenantId, productId, priceId, routeId, extAccountId, 100m, "SYP", checkMalformedSig: true);

        var active1 = await WaitForEnrollmentStatusAsync(adminClient, student1Id, courseId, "Active");
        (await ScalarSqlAsync<Guid?>(
            """SELECT "CoursePlanId" FROM "Courses"."Enrollements" WHERE "Id" = @id;""",
            ("id", active1.Id))).Should().Be(planId);

        // 4b. Verify transaction-history overlap during reconciliation converges cleanly (no duplicate Purchase/LedgerEntry)
        StubReconciliationReads(extAccountId, txn1Id, 100m, "SYP", paid1At, balanceAvailable: 100m);
        var reconResp = await adminClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = accountId,
            kind = "LedgerVsProvider"
        });
        reconResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ScalarSqlAsync<long>("""
            SELECT COUNT(*) FROM "Payments"."Purchases" WHERE "Id" = @purchaseId;
            """, ("purchaseId", purchase1Id))).Should().Be(1);
        (await ScalarSqlAsync<long>("""
            SELECT COUNT(*) FROM "Payments"."LedgerEntries" WHERE "PurchaseId" = @purchaseId AND "Type" = 'Capture';
            """, ("purchaseId", purchase1Id))).Should().Be(1);

        // 4c. Ordinary student RefundRequest is rejected for ShamCash with support instruction
        using var student1Client = CreateClient(student1Id, tenantId);
        var refundReqResp = await student1Client.PostAsJsonAsync($"/payments/purchases/{purchase1Id}/refund-requests", new
        {
            reason = "Want refund"
        });
        refundReqResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refundReqResp.Content.ReadAsStringAsync()).Should().Contain("sham-cash").And.Contain("support");

        // 5. Unflagged partial reversal (30 SYP, RevokeAccess = false) -> Enrollment MUST remain Active
        var partialCaseResp = await adminClient.PostAsJsonAsync("/payments/review-cases", new
        {
            tenantId,
            type = "ProviderReversal",
            providerAccountId = accountId,
            purchaseId = purchase1Id,
            amount = 30m,
            currency = "SYP",
            reasonCode = "RequestedByCustomer",
            revokeAccess = false,
            evidenceReference = "ev-parity-partial-unflagged"
        });
        partialCaseResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var partialCaseId = (await partialCaseResp.Content.ReadFromJsonAsync<ReviewCaseDto>())!.Id;

        (await checkerClient.PostAsJsonAsync($"/payments/review-cases/{partialCaseId}/decide", new
        {
            approve = true,
            notes = "Approve partial unflagged reversal"
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var partialResolveResp = await checkerClient.PostAsJsonAsync($"/payments/review-cases/{partialCaseId}/resolve-reversal", new
        {
            externalTransactionId = $"sc-rev-partial-{Guid.NewGuid():N}",
            occurredAt = DateTime.UtcNow,
            evidenceReference = "support-partial-unflagged",
            resolution = "Partial reversal without access revocation"
        });
        partialResolveResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var partialResolved = await partialResolveResp.Content.ReadFromJsonAsync<ResolveReversalDto>();
        partialResolved!.PurchaseStatus.Should().Be("PartiallyRefunded");
        partialResolved.AccessRevocationRequested.Should().BeFalse();

        // Give outbox a brief window and assert enrollment is STILL Active
        await Task.Delay(1000);
        var afterPartial = await WaitForEnrollmentStatusAsync(adminClient, student1Id, courseId, "Active");
        afterPartial.Status.Should().Be("Active");

        // 6. Flagged partial reversal (20 SYP, RevokeAccess = true) -> Courses MUST revoke enrollment
        var flaggedCaseResp = await adminClient.PostAsJsonAsync("/payments/review-cases", new
        {
            tenantId,
            type = "ProviderReversal",
            providerAccountId = accountId,
            purchaseId = purchase1Id,
            amount = 20m,
            currency = "SYP",
            reasonCode = "Fraudulent",
            revokeAccess = true,
            evidenceReference = "ev-parity-partial-flagged"
        });
        flaggedCaseResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var flaggedCaseId = (await flaggedCaseResp.Content.ReadFromJsonAsync<ReviewCaseDto>())!.Id;

        (await checkerClient.PostAsJsonAsync($"/payments/review-cases/{flaggedCaseId}/decide", new
        {
            approve = true,
            notes = "Approve flagged reversal"
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var flaggedResolveResp = await checkerClient.PostAsJsonAsync($"/payments/review-cases/{flaggedCaseId}/resolve-reversal", new
        {
            externalTransactionId = $"sc-rev-flagged-{Guid.NewGuid():N}",
            occurredAt = DateTime.UtcNow,
            evidenceReference = "support-flagged-revoke",
            resolution = "Flagged reversal with access revocation"
        });
        flaggedResolveResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await flaggedResolveResp.Content.ReadFromJsonAsync<ResolveReversalDto>())!
            .AccessRevocationRequested.Should().BeTrue();

        var revoked1 = await WaitForEnrollmentStatusAsync(adminClient, student1Id, courseId, "Inactive");
        revoked1.Status.Should().Be("Inactive");

        // 7. Full reversal parity (Student 2, 100 SYP, RevokeAccess = false) -> full reversal MUST ALWAYS revoke Courses enrollment
        var (purchase2Id, _, _) = await CompleteShamCashPurchaseAsync(
            student2Id, tenantId, productId, priceId, routeId, extAccountId, 100m, "SYP", checkMalformedSig: false);

        var active2 = await WaitForEnrollmentStatusAsync(adminClient, student2Id, courseId, "Active");
        (await ScalarSqlAsync<Guid?>(
            """SELECT "CoursePlanId" FROM "Courses"."Enrollements" WHERE "Id" = @id;""",
            ("id", active2.Id))).Should().Be(planId);

        var fullCaseResp = await adminClient.PostAsJsonAsync("/payments/review-cases", new
        {
            tenantId,
            type = "ProviderReversal",
            providerAccountId = accountId,
            purchaseId = purchase2Id,
            amount = 100m,
            currency = "SYP",
            reasonCode = "RequestedByCustomer",
            revokeAccess = false,
            evidenceReference = "ev-parity-full-reversal"
        });
        fullCaseResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var fullCaseId = (await fullCaseResp.Content.ReadFromJsonAsync<ReviewCaseDto>())!.Id;

        (await checkerClient.PostAsJsonAsync($"/payments/review-cases/{fullCaseId}/decide", new
        {
            approve = true,
            notes = "Approve full reversal"
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var fullResolveResp = await checkerClient.PostAsJsonAsync($"/payments/review-cases/{fullCaseId}/resolve-reversal", new
        {
            externalTransactionId = $"sc-rev-full-{Guid.NewGuid():N}",
            occurredAt = DateTime.UtcNow,
            evidenceReference = "support-full-reversal",
            resolution = "Full reversal always revokes access"
        });
        fullResolveResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var fullResolved = await fullResolveResp.Content.ReadFromJsonAsync<ResolveReversalDto>();
        fullResolved!.PurchaseStatus.Should().Be("Refunded");
        fullResolved.AccessRevocationRequested.Should().BeTrue();

        var revoked2 = await WaitForEnrollmentStatusAsync(adminClient, student2Id, courseId, "Inactive");
        revoked2.Status.Should().Be("Inactive");

        // 8. Verify zero Disputes rows were created for either ShamCash purchase
        var disputeCount = await ScalarSqlAsync<long>("""
            SELECT COUNT(*) FROM "Payments"."Disputes" WHERE "PurchaseId" = ANY(@purchaseIds);
            """, ("purchaseIds", new[] { purchase1Id, purchase2Id }));
        disputeCount.Should().Be(0);
    }

    private async Task<(Guid PurchaseId, long TxnId, DateTime PaidAt)> CompleteShamCashPurchaseAsync(
        Guid studentId,
        Guid tenantId,
        Guid productId,
        Guid priceId,
        Guid routeId,
        string extAccountId,
        decimal amount,
        string currency,
        bool checkMalformedSig)
    {
        _factory.WireMock.Reset();
        var now = TruncateToMicroseconds(DateTime.UtcNow);
        var invoiceId = $"inv_parity_{Guid.NewGuid():N}";
        var txnId = Interlocked.Increment(ref _nextTxnId);

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/invoices").UsingPost())
            .RespondWith(Response.Create().WithCallback(req =>
            {
                using var doc = JsonDocument.Parse(req.Body!);
                var paymentNote = doc.RootElement.GetProperty("payment_note").GetString();
                var orderId = doc.RootElement.GetProperty("order_id").GetString();
                return new WireMock.ResponseMessage
                {
                    StatusCode = 201,
                    Headers = new Dictionary<string, WireMock.Types.WireMockList<string>> { ["Content-Type"] = new("application/json") },
                    BodyData = new WireMock.Util.BodyData
                    {
                        DetectedBodyType = WireMock.Types.BodyType.String,
                        BodyAsString = JsonSerializer.Serialize(new
                        {
                            status = "success",
                            code = "SUCCESS",
                            message = "ok",
                            data = new
                            {
                                invoice_id = invoiceId,
                                status = "pending",
                                active = true,
                                created_at = new DateTimeOffset(now, TimeSpan.Zero),
                                expires_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero),
                                amount = amount.ToString("0.##"),
                                currency,
                                payment_note = paymentNote,
                                receiver_address = "0123456789abcdef0123456789abcdef",
                                receiver_name = "AlphaZero Store",
                                account_id = extAccountId,
                                order_id = orderId,
                                payment_url = $"https://shamcash-api.com/pay/{invoiceId}"
                            }
                        })
                    }
                };
            }));

        using var studentClient = CreateClient(studentId, tenantId);
        var checkoutResp = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId,
            priceId,
            providerCurrencyRouteId = routeId
        });
        checkoutResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var checkout = await checkoutResp.Content.ReadFromJsonAsync<CheckoutDto>();

        var paidAt = now.AddMinutes(1);
        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/invoices/{invoiceId}").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    status = "success",
                    code = "SUCCESS",
                    message = "ok",
                    data = new
                    {
                        invoice_id = invoiceId,
                        status = "completed",
                        active = false,
                        created_at = new DateTimeOffset(now, TimeSpan.Zero),
                        expires_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero),
                        amount,
                        currency,
                        payment_result = "exact",
                        account_id = extAccountId,
                        order_id = checkout!.SessionId.ToString("D"),
                        payment = new
                        {
                            transaction_id = txnId,
                            amount,
                            currency,
                            occurred_at = new DateTimeOffset(paidAt, TimeSpan.Zero)
                        }
                    }
                })));

        var webhookBody = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[]
        {
            new
            {
                account_id = extAccountId,
                transactions = new[]
                {
                    new
                    {
                        transaction_id = txnId,
                        direction = "incoming",
                        amount,
                        currency,
                        payment_note = checkout.Metadata.PaymentNote,
                        peer_address = "a123456789abcdef0123456789abcdef",
                        occurred_at = new DateTimeOffset(paidAt, TimeSpan.Zero)
                    }
                }
            }
        }));

        if (checkMalformedSig)
        {
            var beforeCount = await ScalarSqlAsync<long>("SELECT COUNT(*) FROM \"Payments\".\"WebhookEvents\";");
            using var anon = _factory.CreateClient();
            anon.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
            using var malformedReq = new HttpRequestMessage(HttpMethod.Post, "/payments/webhooks/sham-cash/transactions")
            {
                Content = new ByteArrayContent(webhookBody)
            };
            malformedReq.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            malformedReq.Headers.TryAddWithoutValidation("X-ShamCash-Signature", "malformed-header");
            malformedReq.Headers.TryAddWithoutValidation("X-ShamCash-Event-ID", $"wh-malformed-{Guid.NewGuid():N}");
            (await anon.SendAsync(malformedReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await ScalarSqlAsync<long>("SELECT COUNT(*) FROM \"Payments\".\"WebhookEvents\";")).Should().Be(beforeCount);
        }

        var webhookRes = await PostSignedShamCashWebhookAsync(
            "/payments/webhooks/sham-cash/transactions",
            webhookBody,
            $"wh-{Guid.NewGuid():N}");
        webhookRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var ingest = await webhookRes.Content.ReadFromJsonAsync<IngestDto>();
        await WaitUntilWebhookAsync(ingest!.EventId, "Processed", TimeSpan.FromSeconds(15));

        var purchasesPage = await studentClient.GetFromJsonAsync<PurchasePage>("/payments/purchases");
        var purchaseId = purchasesPage!.Items.Single().PurchaseId;
        return (purchaseId, txnId, paidAt);
    }

    private void StubReconciliationReads(
        string extAccountId,
        long txnId,
        decimal amount,
        string currency,
        DateTime occurredAt,
        decimal balanceAvailable)
    {
        _factory.WireMock.ResetMappings();
        _factory.WireMock
            .Given(Request.Create().WithPath($"/v1/accounts/{extAccountId}").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    status = "success",
                    code = "SUCCESS",
                    message = "ok",
                    data = new
                    {
                        id = extAccountId,
                        name = "Parity Store",
                        address = "addr-parity",
                        status = "active",
                        subscription_type = "paid",
                        provider_session_status = "valid",
                        subscription_expires_at = DateTimeOffset.UtcNow.AddDays(30).ToString("O")
                    }
                })));

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/transactions").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    status = "success",
                    code = "SUCCESS",
                    message = "ok",
                    data = new
                    {
                        account_id = extAccountId,
                        transactions = new[]
                        {
                            new
                            {
                                transaction_id = txnId,
                                amount,
                                currency = new { id = 2, code = currency },
                                occurred_at = new DateTimeOffset(occurredAt, TimeSpan.Zero).ToString("O"),
                                note = "overlap-check"
                            }
                        }
                    }
                })));

        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/balances").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    status = "success",
                    code = "SUCCESS",
                    message = "ok",
                    data = new
                    {
                        account_id = extAccountId,
                        balances = new[]
                        {
                            new { currency = new { id = 2, code = currency }, available = balanceAvailable, blocked = 0m }
                        }
                    }
                })));
    }

    private static async Task<Guid> WaitForMirroredProductIdAsync(HttpClient adminClient, Guid planId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var page = await adminClient.GetFromJsonAsync<ProductCatalogPage>("/payments/products?page=1&pageSize=100");
            var match = page?.Items.FirstOrDefault(p => p.ItemId == planId && p.SourceAvailability == "Available");
            if (match is not null)
                return match.ProductId;

            await Task.Delay(100);
        }

        throw new TimeoutException($"Timed out waiting for CoursePlan {planId} to mirror into Payments.Products.");
    }

    private static async Task<EnrollmentListItemDto> WaitForEnrollmentStatusAsync(
        HttpClient adminClient,
        Guid studentId,
        Guid courseId,
        string expectedStatus)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        EnrollmentListItemDto? lastMatch = null;
        while (DateTime.UtcNow < deadline)
        {
            var page = await adminClient.GetFromJsonAsync<EnrollmentPageDto>(
                $"/courses/enrollments?StudentId={studentId}&Page=1&PerPage=20");
            lastMatch = page?.Items.FirstOrDefault(e => e.CourseId == courseId);
            if (lastMatch is not null && string.Equals(lastMatch.Status, expectedStatus, StringComparison.OrdinalIgnoreCase))
                return lastMatch;

            await Task.Delay(100);
        }

        throw new TimeoutException(
            $"Timed out waiting for enrollment status '{expectedStatus}' for Student={studentId}, Course={courseId}. Last observed: {lastMatch?.Status ?? "<none>"}");
    }

    private HttpClient CreateClient(Guid userId, Guid tenantId, string authMethod = "TenantUser")
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString("D"));
        client.DefaultRequestHeaders.Add("X-Test-Auth-Method", authMethod);
        client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString("D"));
        return client;
    }

    private async Task<HttpResponseMessage> PostSignedShamCashWebhookAsync(
        string path,
        byte[] rawBody,
        string eventId,
        DateTime? timestampUtc = null)
    {
        var unix = new DateTimeOffset(timestampUtc ?? DateTime.UtcNow, TimeSpan.Zero).ToUnixTimeSeconds();
        var signature = ComputeSignatureHeader(RealShamCashPaymentsApiFactory.WebhookSecretValue, unix, rawBody);

        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(rawBody)
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("X-ShamCash-Signature", signature);
        request.Headers.TryAddWithoutValidation("X-ShamCash-Event-ID", eventId);

        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
        return await client.SendAsync(request);
    }

    private static string ComputeSignatureHeader(string secret, long unixSeconds, byte[] rawBody)
    {
        var prefix = Encoding.UTF8.GetBytes($"{unixSeconds}.");
        var payload = new byte[prefix.Length + rawBody.Length];
        Buffer.BlockCopy(prefix, 0, payload, 0, prefix.Length);
        Buffer.BlockCopy(rawBody, 0, payload, prefix.Length, rawBody.Length);
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload);
        return $"t={unixSeconds},v1={Convert.ToHexStringLower(hash)}";
    }

    private async Task WaitUntilWebhookAsync(Guid eventId, string expectedOutcome, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline)
        {
            var outcome = await ScalarSqlAsync<string?>(
                "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
                ("id", eventId));
            if (outcome == expectedOutcome)
                return;
            await Task.Delay(100);
        }

        var finalOutcome = await ScalarSqlAsync<string?>(
            "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
            ("id", eventId));
        finalOutcome.Should().Be(expectedOutcome);
    }

    private async Task ExecuteSqlAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarSqlAsync<T>(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var result = await cmd.ExecuteScalarAsync();
        return result is null or DBNull ? default! : (T)result;
    }

    private static DateTime TruncateToMicroseconds(DateTime ts) =>
        new(ts.Ticks - (ts.Ticks % TimeSpan.TicksPerMicrosecond), DateTimeKind.Utc);

    private sealed record IdDto(Guid Id);
    private sealed record PlanIdDto(Guid PlanId);
    private sealed record PriceIdDto(Guid PriceId);
    private sealed record IngestDto(Guid EventId, bool IsNew);
    private sealed record CheckoutMetadataDto(string? PaymentNote);
    private sealed record CheckoutDto(Guid SessionId, string ExternalCheckoutId, string HostedUrl, CheckoutMetadataDto Metadata);
    private sealed record ReviewCaseDto(Guid Id, string Status);
    private sealed record ResolveReversalDto(Guid CaseId, Guid RefundId, Guid PurchaseId, Guid OutgoingProviderTransactionId, Guid LedgerEntryId, string PurchaseStatus, bool AccessRevocationRequested, bool IsDuplicate);
    private sealed record EnrollmentPageDto(List<EnrollmentListItemDto> Items);
    private sealed record EnrollmentListItemDto(Guid Id, Guid CourseId, string Status);
}
