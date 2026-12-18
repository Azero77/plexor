using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Npgsql;
using Payments.Tests.Integration.Abstractions;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using Xunit;
using Response = WireMock.ResponseBuilders.Response;

namespace Payments.Tests.Integration;

[Collection("PaymentsApi")]
public sealed class ShamCashRefundAndReversalTests : IClassFixture<RealShamCashPaymentsApiFactory>, IAsyncLifetime
{
    private static long _nextTxId = 800_000_000L;
    private readonly RealShamCashPaymentsApiFactory _factory;
    private readonly PaymentsApiFactory _primaryFactory;
    private readonly List<Guid> _createdAccountIds = [];

    public ShamCashRefundAndReversalTests(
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
            await ExecuteSqlAsync(
                "UPDATE \"Payments\".\"ProviderAccounts\" SET \"Status\" = 'Disabled' WHERE \"Id\" = @id;",
                ("id", accountId));
        }

        _createdAccountIds.Clear();
    }

    [Fact]
    public async Task ShamCash_ordinary_refund_request_rejects_with_support_instruction_before_writing_rows()
    {
        var (env, purchaseId) = await CreatePaidShamCashPurchaseAsync("SYP", 100m);

        using var studentClient = CreateClient(env.StudentId, env.TenantId);
        using var otherStudentClient = CreateClient(Guid.NewGuid(), env.TenantId);
        using var otherTenantClient = CreateClient(env.StudentId, Guid.NewGuid());

        var ledgerBefore = await ScalarAsync<long>("SELECT count(*) FROM \"Payments\".\"LedgerEntries\";");
        var requestsBefore = await ScalarAsync<long>("SELECT count(*) FROM \"Payments\".\"RefundRequests\";");

        var res = await studentClient.PostAsJsonAsync($"/payments/purchases/{purchaseId}/refund-requests", new
        {
            reason = "Course not as expected"
        });

        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().Contain("sham-cash").And.Contain("support");

        // Ownership & tenant isolation
        (await otherStudentClient.PostAsJsonAsync($"/payments/purchases/{purchaseId}/refund-requests", new { reason = "x" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await otherTenantClient.PostAsJsonAsync($"/payments/purchases/{purchaseId}/refund-requests", new { reason = "x" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Zero RefundRequests or LedgerEntries written
        (await ScalarAsync<long>("SELECT count(*) FROM \"Payments\".\"LedgerEntries\";")).Should().Be(ledgerBefore);
        (await ScalarAsync<long>("SELECT count(*) FROM \"Payments\".\"RefundRequests\";")).Should().Be(requestsBefore);
    }

    [Fact]
    public async Task Concurrent_provider_reversal_approvals_serialize_under_purchase_lock_and_enforce_Q41()
    {
        var (env, purchaseId) = await CreatePaidShamCashPurchaseAsync("SYP", 100m);
        var makerId = Guid.NewGuid();
        var checker1Id = Guid.NewGuid();
        var checker2Id = Guid.NewGuid();

        using var makerClient = CreateClient(makerId, env.TenantId, authMethod: "Principal");
        using var checker1Client = CreateClient(checker1Id, env.TenantId, authMethod: "Principal");
        using var checker2Client = CreateClient(checker2Id, env.TenantId, authMethod: "Principal");

        var case1 = await OpenProviderReversalAsync(makerClient, env.TenantId, env.AccountId, purchaseId, 60m, "SYP", "RequestedByCustomer", false, "ev-conc-1");
        var case2 = await OpenProviderReversalAsync(makerClient, env.TenantId, env.AccountId, purchaseId, 60m, "SYP", "RequestedByCustomer", false, "ev-conc-2");

        var ledgerBefore = await ScalarAsync<long>("SELECT count(*) FROM \"Payments\".\"LedgerEntries\";");

        var approve1Task = checker1Client.PostAsJsonAsync($"/payments/review-cases/{case1.Id}/decide", new { approve = true });
        var approve2Task = checker2Client.PostAsJsonAsync($"/payments/review-cases/{case2.Id}/decide", new { approve = true });
        var results = await Task.WhenAll(approve1Task, approve2Task);

        results.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
        results.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(1);

        // Exactly 1 Pending Refund(Source=ProviderSupport) reserved; zero Ledger writes on approval
        (await ScalarAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"Refunds\" WHERE \"PurchaseId\" = @p AND \"Status\" = 'Pending' AND \"Source\" = 'ProviderSupport';",
            ("p", purchaseId))).Should().Be(1);
        (await ScalarAsync<decimal>(
            "SELECT COALESCE(SUM(\"Amount\"), 0) FROM \"Payments\".\"Refunds\" WHERE \"PurchaseId\" = @p AND \"Status\" = 'Pending';",
            ("p", purchaseId))).Should().Be(60m);
        (await ScalarAsync<long>("SELECT count(*) FROM \"Payments\".\"LedgerEntries\";")).Should().Be(ledgerBefore);
    }

    [Fact]
    public async Task Provider_reversal_resolution_handles_unflagged_partial_flagged_partial_and_full_with_exact_revocation()
    {
        var (env, purchaseId) = await CreatePaidShamCashPurchaseAsync("SYP", 100m);
        var makerId = Guid.NewGuid();
        var checkerId = Guid.NewGuid();
        var now = TruncateToMicroseconds(DateTime.UtcNow);

        using var makerClient = CreateClient(makerId, env.TenantId, authMethod: "Principal");
        using var checkerClient = CreateClient(checkerId, env.TenantId, authMethod: "Principal");

        // 1. Unflagged partial reversal (40 SYP, RevokeAccess = false) -> PartiallyRefunded, NO revocation event
        var case1 = await OpenProviderReversalAsync(makerClient, env.TenantId, env.AccountId, purchaseId, 40m, "SYP", "RequestedByCustomer", false, "ev-part-1");
        (await checkerClient.PostAsJsonAsync($"/payments/review-cases/{case1.Id}/decide", new { approve = true }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var occurred1 = now.AddMinutes(1);
        var extTx1 = $"out-rev-1-{Guid.NewGuid():N}";
        var res1 = await checkerClient.PostAsJsonAsync($"/payments/review-cases/{case1.Id}/resolve-reversal", new
        {
            externalTransactionId = extTx1,
            occurredAt = occurred1,
            evidenceReference = "ev-resolve-1"
        });
        res1.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto1 = await res1.Content.ReadFromJsonAsync<ResolveReversalDto>();
        dto1!.PurchaseStatus.Should().Be("PartiallyRefunded");
        dto1.AccessRevocationRequested.Should().BeFalse();
        dto1.IsDuplicate.Should().BeFalse();

        // EffectiveAt == movement.OccurredAt
        var effectiveAt1 = await ScalarAsync<DateTime>(
            "SELECT \"EffectiveAt\" FROM \"Payments\".\"LedgerEntries\" WHERE \"Id\" = @id;",
            ("id", dto1.LedgerEntryId));
        effectiveAt1.ToUniversalTime().Should().Be(occurred1);

        // Audit log written
        (await ScalarAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"PaymentsAuditLogs\" WHERE \"AggregateId\" = @r AND \"Action\" = 'PurchaseReversedFromSupport';",
            ("r", dto1.RefundId))).Should().Be(1);

        // Idempotent replay
        var replay1 = await checkerClient.PostAsJsonAsync($"/payments/review-cases/{case1.Id}/resolve-reversal", new
        {
            externalTransactionId = extTx1,
            occurredAt = occurred1,
            evidenceReference = "ev-resolve-1"
        });
        replay1.StatusCode.Should().Be(HttpStatusCode.OK);
        (await replay1.Content.ReadFromJsonAsync<ResolveReversalDto>())!.IsDuplicate.Should().BeTrue();

        // Confirm no revocation event published for unflagged partial reversal
        await Task.Delay(500);
        _factory.PublishedRevocations.Should().NotContain(e => e.PurchaseId == purchaseId);

        // 2. Flagged partial reversal (20 SYP, RevokeAccess = true) reusing pre-observed outgoing ProviderTransaction
        var case2 = await OpenProviderReversalAsync(makerClient, env.TenantId, env.AccountId, purchaseId, 20m, "SYP", "Fraudulent", true, "ev-part-2");
        (await checkerClient.PostAsJsonAsync($"/payments/review-cases/{case2.Id}/decide", new { approve = true }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var preObservedTxId = Guid.CreateVersion7();
        var preObservedExtId = $"out-pre-{Guid.NewGuid():N}";
        var occurred2 = now.AddMinutes(2);
        await ExecuteSqlAsync("""
            INSERT INTO "Payments"."ProviderTransactions"
                ("Id","ProviderAccountId","ExternalTransactionId","Type","Direction","Amount","Currency","FeeAmount","OccurredAt","RecordedAt")
            VALUES (@id,@acct,@ext,'Refund','Outgoing',20,'SYP',0,@occ,@rec);
            """,
            ("id", preObservedTxId), ("acct", env.AccountId), ("ext", preObservedExtId), ("occ", occurred2), ("rec", now));

        var res2 = await checkerClient.PostAsJsonAsync($"/payments/review-cases/{case2.Id}/resolve-reversal", new
        {
            externalTransactionId = preObservedExtId,
            occurredAt = occurred2,
            evidenceReference = "ev-resolve-2"
        });
        res2.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto2 = await res2.Content.ReadFromJsonAsync<ResolveReversalDto>();
        dto2!.OutgoingProviderTransactionId.Should().Be(preObservedTxId);
        dto2.PurchaseStatus.Should().Be("PartiallyRefunded");
        dto2.AccessRevocationRequested.Should().BeTrue();

        await WaitUntilAsync(
            () => Task.FromResult(_factory.PublishedRevocations.Any(e => e.CauseId == dto2.RefundId)),
            TimeSpan.FromSeconds(15));
        var rev2 = _factory.PublishedRevocations.Single(e => e.CauseId == dto2.RefundId);
        rev2.CauseType.Should().Be("Refund");
        rev2.PurchaseId.Should().Be(purchaseId);
        rev2.AuditReference.Should().NotBeEmpty();

        // 3. Final remaining reversal (40 SYP, RevokeAccess = false) -> Purchase becomes Refunded -> MUST emit revocation!
        var case3 = await OpenProviderReversalAsync(makerClient, env.TenantId, env.AccountId, purchaseId, 40m, "SYP", "Other", false, "ev-full-3");
        (await checkerClient.PostAsJsonAsync($"/payments/review-cases/{case3.Id}/decide", new { approve = true }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var res3 = await checkerClient.PostAsJsonAsync($"/payments/review-cases/{case3.Id}/resolve-reversal", new
        {
            externalTransactionId = $"out-rev-3-{Guid.NewGuid():N}",
            occurredAt = now.AddMinutes(3),
            evidenceReference = "ev-resolve-3"
        });
        res3.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto3 = await res3.Content.ReadFromJsonAsync<ResolveReversalDto>();
        dto3!.PurchaseStatus.Should().Be("Refunded");
        dto3.AccessRevocationRequested.Should().BeTrue();

        await WaitUntilAsync(
            () => Task.FromResult(_factory.PublishedRevocations.Any(e => e.CauseId == dto3.RefundId)),
            TimeSpan.FromSeconds(15));

        (await ScalarAsync<DateTime?>(
            "SELECT \"RefundedAt\" FROM \"Payments\".\"Purchases\" WHERE \"Id\" = @p;",
            ("p", purchaseId))).Should().NotBeNull();
    }

    [Fact]
    public async Task Q41_withdrawn_unreinstated_dispute_exposure_reduces_remaining_refundable_on_approval()
    {
        var (env, purchaseId) = await CreatePaidShamCashPurchaseAsync("SYP", 100m);
        var now = TruncateToMicroseconds(DateTime.UtcNow);

        // Seed a withdrawn (DisputeLoss) and unreinstated Dispute of 30 SYP
        var disputeId = Guid.CreateVersion7();
        var lossTxId = Guid.CreateVersion7();
        var providerAssetId = await ScalarAsync<Guid>(
            "SELECT \"Id\" FROM \"Payments\".\"LedgerAccounts\" WHERE \"ProviderAccountId\" = @a AND \"Role\" = 'ProviderAsset' AND \"Currency\" = 'SYP';",
            ("a", env.AccountId));
        var payableId = await ScalarAsync<Guid>(
            "SELECT \"Id\" FROM \"Payments\".\"LedgerAccounts\" WHERE \"ProviderAccountId\" = @a AND \"TenantId\" = @t AND \"Role\" = 'AcademyPayable' AND \"Currency\" = 'SYP';",
            ("a", env.AccountId), ("t", env.TenantId));

        await ExecuteSqlAsync("""
            INSERT INTO "Payments"."ProviderTransactions"
                ("Id","ProviderAccountId","ExternalTransactionId","Type","Direction","Amount","Currency","FeeAmount","OccurredAt","RecordedAt")
            VALUES (@txId,@acct,@ext,'DisputeWithdrawal','Outgoing',30,'SYP',0,@occ,@rec);

            INSERT INTO "Payments"."Disputes"
                ("Id","PurchaseId","TenantId","ProviderAccountId","ExternalDisputeId","Status","Reason","Amount","Currency","ProviderDisputeFee","OpenedAt")
            VALUES (@dId,@pId,@tId,@acct,@dExt,'Open','fraudulent',30,'SYP',0,@occ);
            """,
            ("txId", lossTxId), ("acct", env.AccountId), ("ext", $"dp-loss-{Guid.NewGuid():N}"),
            ("dId", disputeId), ("pId", purchaseId), ("tId", env.TenantId), ("dExt", $"dp-{Guid.NewGuid():N}"),
            ("occ", now), ("rec", now));

        var postingJson = $$"""
            {
              "entry":{"id":"{{Guid.CreateVersion7()}}","type":"DisputeLoss","tenantId":"{{env.TenantId}}","providerAccountId":"{{env.AccountId}}","providerTransactionId":"{{lossTxId}}","purchaseId":"{{purchaseId}}","disputeId":"{{disputeId}}","effectiveAt":"{{now:O}}"},
              "lines":[
                {"id":"{{Guid.CreateVersion7()}}","accountId":"{{payableId}}","direction":"Debit","amount":30,"currency":"SYP","tenantId":"{{env.TenantId}}"},
                {"id":"{{Guid.CreateVersion7()}}","accountId":"{{providerAssetId}}","direction":"Credit","amount":30,"currency":"SYP","tenantId":"{{env.TenantId}}"}
              ]
            }
            """;
        await ExecuteSqlAsync("SELECT \"Payments\".post_ledger_entry(@p::jsonb);", ("p", postingJson));

        using var makerClient = CreateClient(Guid.NewGuid(), env.TenantId, authMethod: "Principal");
        using var checkerClient = CreateClient(Guid.NewGuid(), env.TenantId, authMethod: "Principal");

        var overCapCase = await OpenProviderReversalAsync(makerClient, env.TenantId, env.AccountId, purchaseId, 75m, "SYP", "RequestedByCustomer", false, "ev-dp-over");
        var overRes = await checkerClient.PostAsJsonAsync($"/payments/review-cases/{overCapCase.Id}/decide", new { approve = true });
        overRes.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var exactCapCase = await OpenProviderReversalAsync(makerClient, env.TenantId, env.AccountId, purchaseId, 70m, "SYP", "RequestedByCustomer", false, "ev-dp-ok");
        var okRes = await checkerClient.PostAsJsonAsync($"/payments/review-cases/{exactCapCase.Id}/decide", new { approve = true });
        okRes.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<(SeedEnv Env, Guid PurchaseId)> CreatePaidShamCashPurchaseAsync(string currency, decimal amount)
    {
        var env = await ProvisionAcademyAndRoutesAsync(currency, amount);
        var now = TruncateToMicroseconds(DateTime.UtcNow);
        using var studentClient = CreateClient(env.StudentId, env.TenantId);
        using var anonClient = _factory.CreateClient();

        var invoiceId = $"inv_{Guid.NewGuid():N}";
        StubCreateInvoice(invoiceId, env.ExternalAccountId, amount.ToString("0.##"), currency, now);

        var sessionRes = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env.ProductId,
            priceId = env.PriceId,
            providerCurrencyRouteId = env.RouteId
        });
        sessionRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var session = await sessionRes.Content.ReadFromJsonAsync<CheckoutDto>();

        var txnId = Interlocked.Increment(ref _nextTxId);
        await IngestAndWaitInvoiceWebhookAsync(anonClient, env.ExternalAccountId, new
        {
            invoice_id = invoiceId,
            status = "completed",
            active = false,
            created_at = new DateTimeOffset(now, TimeSpan.Zero),
            expires_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero),
            amount = amount.ToString("0.##"),
            currency,
            payment_result = "exact",
            account_id = env.ExternalAccountId,
            order_id = session!.SessionId.ToString("D"),
            payment_note = session.PaymentNote,
            payment = new
            {
                transaction_id = txnId,
                amount,
                currency,
                occurred_at = new DateTimeOffset(now, TimeSpan.Zero)
            }
        });

        var purchaseId = await ScalarAsync<Guid>(
            "SELECT \"Id\" FROM \"Payments\".\"Purchases\" WHERE \"CheckoutSessionId\" = @s;",
            ("s", session.SessionId));
        return (env, purchaseId);
    }

    private async Task<ReviewCaseDto> OpenProviderReversalAsync(
        HttpClient client,
        Guid tenantId,
        Guid providerAccountId,
        Guid purchaseId,
        decimal amount,
        string currency,
        string reasonCode,
        bool revokeAccess,
        string evidenceReference)
    {
        var res = await client.PostAsJsonAsync("/payments/review-cases", new
        {
            tenantId,
            type = "ProviderReversal",
            providerAccountId,
            purchaseId,
            amount,
            currency,
            reasonCode,
            revokeAccess,
            evidenceReference
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await res.Content.ReadFromJsonAsync<ReviewCaseDto>())!;
    }

    private void StubCreateInvoice(string invoiceId, string externalAccountId, string amount, string currency, DateTime now)
    {
        _factory.WireMock
            .Given(Request.Create().WithPath("/v1/invoices").UsingPost())
            .RespondWith(Response.Create().WithCallback(req =>
            {
                using var doc = JsonDocument.Parse(req.Body!);
                var note = doc.RootElement.GetProperty("payment_note").GetString();
                var orderId = doc.RootElement.GetProperty("order_id").GetString();
                return new WireMock.ResponseMessage
                {
                    StatusCode = 201,
                    Headers = new Dictionary<string, WireMock.Types.WireMockList<string>>
                    {
                        ["Content-Type"] = new("application/json")
                    },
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
                                amount,
                                currency,
                                payment_note = note,
                                receiver_address = "0123456789abcdef0123456789abcdef",
                                receiver_name = "AlphaZero Store",
                                account_id = externalAccountId,
                                order_id = orderId,
                                payment_url = $"https://shamcash-api.com/pay/{invoiceId}"
                            }
                        })
                    }
                };
            }));
    }

    private async Task IngestAndWaitInvoiceWebhookAsync(HttpClient anonClient, string externalAccountId, object invoiceDto)
    {
        var rawBody = JsonSerializer.SerializeToUtf8Bytes(new[] { new { account_id = externalAccountId, invoices = new[] { invoiceDto } } });
        var request = new HttpRequestMessage(HttpMethod.Post, "/payments/webhooks/sham-cash/invoice")
        {
            Content = new ByteArrayContent(rawBody)
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("X-ShamCash-Event-ID", $"evt-{Guid.NewGuid():N}");
        request.Headers.TryAddWithoutValidation("X-ShamCash-Signature", Sign(DateTime.UtcNow, rawBody, RealShamCashPaymentsApiFactory.WebhookSecretValue));

        var res = await anonClient.SendAsync(request);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var ingest = await res.Content.ReadFromJsonAsync<IngestDto>();

        var deadline = DateTime.UtcNow.Add(TimeSpan.FromSeconds(20));
        while (DateTime.UtcNow < deadline)
        {
            var outcome = await ScalarAsync<string?>(
                "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\" = @id;",
                ("id", ingest!.EventId));
            if (outcome == "Processed")
                return;
            await Task.Delay(100);
        }

        var finalOutcome = await ScalarAsync<string?>(
            "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\" = @id;",
            ("id", ingest!.EventId));
        finalOutcome.Should().Be("Processed");
    }

    private async Task<SeedEnv> ProvisionAcademyAndRoutesAsync(string currency, decimal amount)
    {
        var tenantId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var courseId = Guid.NewGuid();
        var planId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var routeId = Guid.NewGuid();
        var externalAccountId = $"acc_{accountId:N}";
        var now = TruncateToMicroseconds(DateTime.UtcNow);

        await ExecuteSqlAsync("""
            INSERT INTO "Payments"."Products"
                ("Id","TenantId","ItemType","ItemId","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt")
            VALUES (@id,@tenant,'CoursePlan',@plan,@course,@arn,'ShamCash Refundable Plan','Available',1,@now);
            """,
            ("id", productId), ("tenant", tenantId), ("plan", planId), ("course", courseId),
            ("arn", $"az:course:{tenantId:D}:course/{courseId:D}/plan/{planId:D}"), ("now", now));

        using var adminClient = CreateClient(adminId, tenantId, authMethod: "Principal");

        (await adminClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = accountId,
            providerName = "sham-cash",
            environment = "Test",
            externalAccountId,
            status = "Active",
            credentialSecretName = PaymentsApiFactory.ConfiguredShamCashSecretName,
            webhookSecretName = RealShamCashPaymentsApiFactory.WebhookSecretName
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        _createdAccountIds.Add(accountId);

        (await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
        {
            routeId,
            integrationCurrency = currency,
            settlementCurrency = currency,
            presentmentMode = "Exact",
            enabled = true,
            shortHoldDays = 0,
            reserveRate = 0m,
            disputeHoldDays = 0,
            requiresDailyReconciliation = true
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        (await adminClient.PutAsJsonAsync($"/payments/settings/{tenantId}", new
        {
            onlineSellingEnabled = true,
            commissionShare = 0.25m,
            refundWindowDays = (short)14
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var priceRes = await adminClient.PostAsJsonAsync("/payments/prices", new { productId, amount, currency });
        priceRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var price = await priceRes.Content.ReadFromJsonAsync<PriceDto>();

        return new SeedEnv(tenantId, adminId, studentId, productId, price!.PriceId, accountId, routeId, externalAccountId);
    }

    private HttpClient CreateClient(Guid userId, Guid? tenantId, string authMethod = "TenantUser")
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString("D"));
        client.DefaultRequestHeaders.Add("X-Test-Auth-Method", authMethod);
        if (tenantId is { } tid)
            client.DefaultRequestHeaders.Add("X-TenantId", tid.ToString("D"));
        return client;
    }

    private static string Sign(DateTime timestampUtc, byte[] rawBody, string secret)
    {
        var unix = new DateTimeOffset(timestampUtc, TimeSpan.Zero).ToUnixTimeSeconds();
        var prefix = Encoding.UTF8.GetBytes($"{unix}.");
        var payload = new byte[prefix.Length + rawBody.Length];
        Buffer.BlockCopy(prefix, 0, payload, 0, prefix.Length);
        Buffer.BlockCopy(rawBody, 0, payload, prefix.Length, rawBody.Length);
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload);
        return $"t={unix},v1={Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Condition was not satisfied within the expected timeout.");
    }

    private async Task ExecuteSqlAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var result = await cmd.ExecuteScalarAsync();
        return result is null or DBNull ? default! : (T)result;
    }

    private static DateTime TruncateToMicroseconds(DateTime ts) =>
        new(ts.Ticks - (ts.Ticks % TimeSpan.TicksPerMicrosecond), DateTimeKind.Utc);

    private sealed record SeedEnv(Guid TenantId, Guid AdminId, Guid StudentId, Guid ProductId, Guid PriceId, Guid AccountId, Guid RouteId, string ExternalAccountId);
    private sealed record PriceDto(Guid PriceId);
    private sealed record CheckoutDto(Guid SessionId, string? PaymentNote);
    private sealed record IngestDto(Guid EventId, bool IsNew);
    private sealed record ReviewCaseDto(Guid Id, string Status);
    private sealed record ResolveReversalDto(Guid CaseId, Guid RefundId, Guid PurchaseId, Guid OutgoingProviderTransactionId, Guid LedgerEntryId, string PurchaseStatus, bool AccessRevocationRequested, bool IsDuplicate);
}
