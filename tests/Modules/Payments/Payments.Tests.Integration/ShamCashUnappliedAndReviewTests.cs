using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Finance;
using FluentAssertions;
using Npgsql;
using Payments.Tests.Integration.Abstractions;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using Xunit;

namespace Payments.Tests.Integration;

[Collection("PaymentsApi")]
public sealed class ShamCashUnappliedAndReviewTests : IClassFixture<RealShamCashPaymentsApiFactory>, IAsyncLifetime
{
    private readonly RealShamCashPaymentsApiFactory _factory;
    private readonly PaymentsApiFactory _primaryFactory;
    private readonly List<Guid> _createdAccountIds = [];

    public ShamCashUnappliedAndReviewTests(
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
    public async Task Non_exact_categories_book_unapplied_receipt_and_closed_invoices_expire_session_to_unblock_retry()
    {
        var env = await ProvisionAcademyAndRoutesAsync("SYP", 50000m);
        var now = TruncateToMicroseconds(DateTime.UtcNow);
        using var studentClient = CreateClient(env.StudentId, env.TenantId);
        using var adminClient = CreateClient(env.AdminId, env.TenantId, authMethod: "Principal");
        using var anonClient = _factory.CreateClient();

        // Also enable USD route on the same ShamCash account so a USD transfer on a SYP CheckoutSession
        // is recorded as a valid currency-mismatched UnappliedReceipt in USD UnappliedFunds.
        (await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{env.AccountId}/routes", new
        {
            routeId = Guid.NewGuid(),
            integrationCurrency = "USD",
            settlementCurrency = "USD",
            presentmentMode = "Exact",
            enabled = true,
            shortHoldDays = 0,
            reserveRate = 0m,
            disputeHoldDays = 0,
            requiresDailyReconciliation = true
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        // 1. Create CheckoutSession -> closed partial payment (active=false) -> UnappliedReceipt + session Expired -> Student retry succeeds
        var partialInvoiceId = $"inv_partial_{Guid.NewGuid():N}";
        StubCreateInvoice(partialInvoiceId, env.ExternalAccountId, "50000", "SYP", now);

        var s1Res = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env.ProductId,
            priceId = env.PriceId,
            providerCurrencyRouteId = env.RouteId
        });
        s1Res.StatusCode.Should().Be(HttpStatusCode.OK);
        var s1 = await s1Res.Content.ReadFromJsonAsync<CheckoutDto>();

        var partialTxId = NextExternalTxId();
        await IngestAndWaitInvoiceWebhookAsync(anonClient, env.ExternalAccountId, new
        {
            invoice_id = partialInvoiceId,
            status = "completed",
            active = false,
            created_at = new DateTimeOffset(now, TimeSpan.Zero),
            expires_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero),
            amount = "50000",
            currency = "SYP",
            payment_result = "partial",
            order_id = s1!.SessionId.ToString("D"),
            payment = new
            {
                transaction_id = partialTxId,
                amount = "20000",
                currency = "SYP",
                occurred_at = new DateTimeOffset(now.AddMinutes(2), TimeSpan.Zero)
            }
        });

        (await ScalarSqlAsync<string>(
            "SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;",
            ("id", s1.SessionId))).Should().Be("Expired");

        // Student retry is now unblocked and creates a fresh Pending session!
        var retryInvoiceId = $"inv_retry_{Guid.NewGuid():N}";
        _factory.WireMock.Reset();
        StubCreateInvoice(retryInvoiceId, env.ExternalAccountId, "50000", "SYP", now);

        var s2Res = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env.ProductId,
            priceId = env.PriceId,
            providerCurrencyRouteId = env.RouteId
        });
        s2Res.StatusCode.Should().Be(HttpStatusCode.OK);
        var s2 = await s2Res.Content.ReadFromJsonAsync<CheckoutDto>();
        s2!.SessionId.Should().NotBe(s1.SessionId);
        s2.Status.Should().Be("Pending");

        // 2. Closed "received" (non-exact) on s2 -> UnappliedReceipt + s2 Expired -> unblock s3
        var receivedTxId = NextExternalTxId();
        await IngestAndWaitInvoiceWebhookAsync(anonClient, env.ExternalAccountId, new
        {
            invoice_id = retryInvoiceId,
            status = "completed",
            active = false,
            created_at = new DateTimeOffset(now, TimeSpan.Zero),
            expires_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero),
            amount = "50000",
            currency = "SYP",
            payment_result = "received",
            order_id = s2.SessionId.ToString("D"),
            payment = new
            {
                transaction_id = receivedTxId,
                amount = "50000",
                currency = "SYP",
                occurred_at = new DateTimeOffset(now.AddMinutes(3), TimeSpan.Zero)
            }
        });

        (await ScalarSqlAsync<string>(
            "SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;",
            ("id", s2.SessionId))).Should().Be("Expired");

        // 3. Currency mismatch (USD on SYP session) + After-window (occurred_at >= expires_at) + Overpaid + Duplicate-note + Wholly unmatched
        var mismatchInvoiceId = $"inv_mm_{Guid.NewGuid():N}";
        _factory.WireMock.Reset();
        StubCreateInvoice(mismatchInvoiceId, env.ExternalAccountId, "50000", "SYP", now);
        var s3 = await (await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env.ProductId,
            priceId = env.PriceId,
            providerCurrencyRouteId = env.RouteId
        })).Content.ReadFromJsonAsync<CheckoutDto>();

        var mismatchTxId = NextExternalTxId();
        await IngestAndWaitInvoiceWebhookAsync(anonClient, env.ExternalAccountId, new
        {
            invoice_id = mismatchInvoiceId,
            status = "completed",
            active = false,
            created_at = new DateTimeOffset(now, TimeSpan.Zero),
            expires_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero),
            amount = "50000",
            currency = "SYP",
            payment_result = "exact",
            order_id = s3!.SessionId.ToString("D"),
            payment = new
            {
                transaction_id = mismatchTxId,
                amount = "50000",
                currency = "USD",
                occurred_at = new DateTimeOffset(now.AddMinutes(4), TimeSpan.Zero)
            }
        });
        (await ScalarSqlAsync<string>(
            "SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;",
            ("id", s3.SessionId))).Should().Be("Expired");

        // After-window on s4
        var lateInvoiceId = $"inv_late_{Guid.NewGuid():N}";
        _factory.WireMock.Reset();
        StubCreateInvoice(lateInvoiceId, env.ExternalAccountId, "50000", "SYP", now);
        var s4 = await (await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env.ProductId,
            priceId = env.PriceId,
            providerCurrencyRouteId = env.RouteId
        })).Content.ReadFromJsonAsync<CheckoutDto>();

        var lateTxId = NextExternalTxId();
        await IngestAndWaitInvoiceWebhookAsync(anonClient, env.ExternalAccountId, new
        {
            invoice_id = lateInvoiceId,
            status = "completed",
            active = false,
            created_at = new DateTimeOffset(now, TimeSpan.Zero),
            expires_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero),
            amount = "50000",
            currency = "SYP",
            payment_result = "exact",
            order_id = s4!.SessionId.ToString("D"),
            payment = new
            {
                transaction_id = lateTxId,
                amount = "50000",
                currency = "SYP",
                occurred_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero) // == expires_at => after-window
            }
        });
        (await ScalarSqlAsync<string>(
            "SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;",
            ("id", s4.SessionId))).Should().Be("Expired");

        // Exact payment on s5 + duplicate-note second payment on s5 + wholly unmatched /transactions
        var exactInvoiceId = $"inv_exact_{Guid.NewGuid():N}";
        _factory.WireMock.Reset();
        StubCreateInvoice(exactInvoiceId, env.ExternalAccountId, "50000", "SYP", now);
        var s5 = await (await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env.ProductId,
            priceId = env.PriceId,
            providerCurrencyRouteId = env.RouteId
        })).Content.ReadFromJsonAsync<CheckoutDto>();

        var exactTxId = NextExternalTxId();
        await IngestAndWaitInvoiceWebhookAsync(anonClient, env.ExternalAccountId, new
        {
            invoice_id = exactInvoiceId,
            status = "completed",
            active = false,
            created_at = new DateTimeOffset(now, TimeSpan.Zero),
            expires_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero),
            amount = "50000",
            currency = "SYP",
            payment_result = "exact",
            order_id = s5!.SessionId.ToString("D"),
            payment = new
            {
                transaction_id = exactTxId,
                amount = "50000",
                currency = "SYP",
                occurred_at = new DateTimeOffset(now.AddMinutes(5), TimeSpan.Zero)
            }
        });

        // Duplicate-note payment on completed s5
        var dupTxId = NextExternalTxId();
        await IngestAndWaitInvoiceWebhookAsync(anonClient, env.ExternalAccountId, new
        {
            invoice_id = exactInvoiceId,
            status = "completed",
            active = false,
            created_at = new DateTimeOffset(now, TimeSpan.Zero),
            expires_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero),
            amount = "50000",
            currency = "SYP",
            payment_result = "exact",
            order_id = s5.SessionId.ToString("D"),
            payment = new
            {
                transaction_id = dupTxId,
                amount = "50000",
                currency = "SYP",
                occurred_at = new DateTimeOffset(now.AddMinutes(6), TimeSpan.Zero)
            }
        });

        // Wholly unmatched incoming transfer via /transactions
        var unmatchedTxId = NextExternalTxId();
        await IngestAndWaitTransactionsWebhookAsync(anonClient, env.ExternalAccountId, new object[]
        {
            new
            {
                transaction_id = unmatchedTxId,
                direction = "incoming",
                amount = "12500",
                currency = "SYP",
                payment_note = (string?)null,
                peer_address = "peer-unmatched",
                occurred_at = new DateTimeOffset(now.AddMinutes(7), TimeSpan.Zero)
            }
        });

        // Verify only 1 Purchase (from s5 exact) and 6 UnappliedReceipt ledger entries (partial, received, mismatch, late, dup, unmatched)
        (await ScalarSqlAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"Purchases\" WHERE \"TenantId\"=@t;",
            ("t", env.TenantId))).Should().Be(1);

        var unappliedEntries = await ScalarSqlAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"LedgerEntries\" WHERE \"ProviderAccountId\"=@a AND \"Type\"='UnappliedReceipt';",
            ("a", env.AccountId));
        unappliedEntries.Should().Be(6);

        // Every UnappliedReceipt has non-empty description, audit row, and reconciliation finding
        (await ScalarSqlAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"LedgerEntries\" WHERE \"ProviderAccountId\"=@a AND \"Type\"='UnappliedReceipt' AND COALESCE(trim(\"Description\"), '') <> '';",
            ("a", env.AccountId))).Should().Be(6);
        (await ScalarSqlAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"PaymentsAuditLogs\" l JOIN \"Payments\".\"ProviderTransactions\" t ON t.\"Id\"=l.\"AggregateId\" WHERE t.\"ProviderAccountId\"=@a AND l.\"Action\"='UnappliedReceiptRecorded';",
            ("a", env.AccountId))).Should().Be(6);
        (await ScalarSqlAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"ReconciliationFindings\" f JOIN \"Payments\".\"ProviderTransactions\" t ON t.\"Id\"=f.\"AggregateId\" WHERE t.\"ProviderAccountId\"=@a;",
            ("a", env.AccountId))).Should().Be(6);

        // Tenant-scoped query sees the 5 session-linked unapplied transactions; platform query sees all 6 (including wholly unmatched)
        var tenantList = await adminClient.GetFromJsonAsync<UnappliedTransactionsPage>(
            $"/payments/unapplied-transactions?tenantId={env.TenantId:D}&providerAccountId={env.AccountId:D}");
        tenantList!.Items.Should().HaveCount(5);

        using var platformClient = CreateClient(env.AdminId, null, authMethod: "Principal");
        var platformList = await platformClient.GetFromJsonAsync<UnappliedTransactionsPage>(
            $"/payments/unapplied-transactions?providerAccountId={env.AccountId:D}");
        platformList!.Items.Should().HaveCount(6);
        platformList.Items.Should().Contain(x => x.ExternalTransactionId == unmatchedTxId && x.RemainingUnappliedBalance == 12500m);
    }

    [Fact]
    public async Task Overpayment_apply_creates_purchase_and_excess_returns_cleanly_with_preobserved_outgoing_convergence()
    {
        var env = await ProvisionAcademyAndRoutesAsync("SYP", 50000m);
        var now = TruncateToMicroseconds(DateTime.UtcNow);
        var makerId = Guid.NewGuid();
        var checkerId = Guid.NewGuid();

        using var studentClient = CreateClient(env.StudentId, env.TenantId);
        using var makerClient = CreateClient(makerId, env.TenantId, authMethod: "Principal");
        using var checkerClient = CreateClient(checkerId, null, authMethod: "Principal");
        using var anonClient = _factory.CreateClient();

        var invoiceId = $"inv_overpay_{Guid.NewGuid():N}";
        StubCreateInvoice(invoiceId, env.ExternalAccountId, "50000", "SYP", now);

        var session = await (await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env.ProductId,
            priceId = env.PriceId,
            providerCurrencyRouteId = env.RouteId
        })).Content.ReadFromJsonAsync<CheckoutDto>();

        var incomingTxId = NextExternalTxId();
        await IngestAndWaitInvoiceWebhookAsync(anonClient, env.ExternalAccountId, new
        {
            invoice_id = invoiceId,
            status = "completed",
            active = false,
            created_at = new DateTimeOffset(now, TimeSpan.Zero),
            expires_at = new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero),
            amount = "50000",
            currency = "SYP",
            payment_result = "overpaid",
            order_id = session!.SessionId.ToString("D"),
            payment = new
            {
                transaction_id = incomingTxId,
                amount = "65000",
                currency = "SYP",
                occurred_at = new DateTimeOffset(now.AddMinutes(4), TimeSpan.Zero)
            }
        });

        var unappliedPage = await makerClient.GetFromJsonAsync<UnappliedTransactionsPage>(
            $"/payments/unapplied-transactions?tenantId={env.TenantId:D}&providerAccountId={env.AccountId:D}");
        var unapplied = unappliedPage!.Items.Should().ContainSingle().Subject;
        unapplied.RemainingUnappliedBalance.Should().Be(65000m);
        unapplied.LinkedCheckoutSessionId.Should().Be(session.SessionId);

        // Maker opens ApplyUnappliedFunds for exact Price amount (50000)
        var openApplyRes = await makerClient.PostAsJsonAsync("/payments/review-cases", new
        {
            tenantId = env.TenantId,
            type = "ApplyUnappliedFunds",
            providerAccountId = env.AccountId,
            providerTransactionId = unapplied.ProviderTransactionId,
            checkoutSessionId = session.SessionId,
            amount = 50000m,
            currency = "SYP",
            providerSupportReference = "sup-apply-1",
            evidenceReference = "receipt-65k-apply-50k"
        });
        openApplyRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var applyCase = await openApplyRes.Content.ReadFromJsonAsync<PaymentReviewCaseDto>();

        // Same-actor approval is rejected (403)
        var sameActorRes = await makerClient.PostAsJsonAsync($"/payments/review-cases/{applyCase!.Id}/decide", new
        {
            approve = true
        });
        sameActorRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Checker approves
        var approveRes = await checkerClient.PostAsJsonAsync($"/payments/review-cases/{applyCase.Id}/decide", new
        {
            approve = true
        });
        approveRes.StatusCode.Should().Be(HttpStatusCode.OK);
        (await approveRes.Content.ReadFromJsonAsync<PaymentReviewCaseDto>())!.Status.Should().Be("Approved");

        // Checker resolves apply -> Purchase + ApplyUnappliedFunds ledger + PurchaseActivatedIntegrationEvent
        var resolveApplyRes = await checkerClient.PostAsJsonAsync($"/payments/review-cases/{applyCase.Id}/resolve-apply", new
        {
            resolution = "Applied 50000 SYP to locked CheckoutSession"
        });
        resolveApplyRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var applyResult = await resolveApplyRes.Content.ReadFromJsonAsync<ApplyResultDto>();
        applyResult!.IsDuplicate.Should().BeFalse();

        // Idempotent replay succeeds with IsDuplicate = true
        var replayApplyRes = await checkerClient.PostAsJsonAsync($"/payments/review-cases/{applyCase.Id}/resolve-apply", new { });
        replayApplyRes.StatusCode.Should().Be(HttpStatusCode.OK);
        (await replayApplyRes.Content.ReadFromJsonAsync<ApplyResultDto>())!.IsDuplicate.Should().BeTrue();

        _factory.PublishedActivations.Should().Contain(e =>
            e.PurchaseId == applyResult.PurchaseId && e.AuditReference == applyResult.LedgerEntryId);

        (await ScalarSqlAsync<decimal>(
            "SELECT \"SettlementAmount\" FROM \"Payments\".\"Purchases\" WHERE \"Id\"=@id;",
            ("id", applyResult.PurchaseId))).Should().Be(50000m);

        // Excess 15000 remains unapplied!
        var afterApplyList = await makerClient.GetFromJsonAsync<UnappliedTransactionsPage>(
            $"/payments/unapplied-transactions?tenantId={env.TenantId:D}&providerAccountId={env.AccountId:D}");
        afterApplyList!.Items.Should().ContainSingle()
            .Which.RemainingUnappliedBalance.Should().Be(15000m);

        // Outgoing transfer observed via /transactions webhook BEFORE resolve-return -> Warning finding, Type=Transfer, Direction=Outgoing
        var outgoingTxExtId = NextExternalTxId();
        var outgoingOccurredAt = now.AddMinutes(10);
        await IngestAndWaitTransactionsWebhookAsync(anonClient, env.ExternalAccountId, new object[]
        {
            new
            {
                transaction_id = outgoingTxExtId,
                direction = "outgoing",
                amount = "15000",
                currency = "SYP",
                payment_note = (string?)null,
                peer_address = "student-wallet",
                occurred_at = new DateTimeOffset(outgoingOccurredAt, TimeSpan.Zero)
            }
        });

        var preObservedTxId = await ScalarSqlAsync<Guid>(
            "SELECT \"Id\" FROM \"Payments\".\"ProviderTransactions\" WHERE \"ProviderAccountId\"=@a AND \"ExternalTransactionId\"=@e;",
            ("a", env.AccountId), ("e", outgoingTxExtId));

        (await ScalarSqlAsync<string>(
            "SELECT \"Type\" FROM \"Payments\".\"ProviderTransactions\" WHERE \"Id\"=@id;",
            ("id", preObservedTxId))).Should().Be("Transfer");
        (await ScalarSqlAsync<string>(
            "SELECT \"Severity\" FROM \"Payments\".\"ReconciliationFindings\" WHERE \"AggregateId\"=@id;",
            ("id", preObservedTxId))).Should().Be("Warning");

        // Maker opens UnappliedReturn for the 15000 excess, checker approves, resolves reusing pre-observed outgoing movement!
        var openReturnRes = await makerClient.PostAsJsonAsync("/payments/review-cases", new
        {
            tenantId = env.TenantId,
            type = "UnappliedReturn",
            providerAccountId = env.AccountId,
            providerTransactionId = unapplied.ProviderTransactionId,
            amount = 15000m,
            currency = "SYP",
            providerSupportReference = "sup-ret-1",
            evidenceReference = "return-excess-15k"
        });
        openReturnRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var returnCase = await openReturnRes.Content.ReadFromJsonAsync<PaymentReviewCaseDto>();

        (await checkerClient.PostAsJsonAsync($"/payments/review-cases/{returnCase!.Id}/decide", new { approve = true }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var resolveReturnRes = await checkerClient.PostAsJsonAsync($"/payments/review-cases/{returnCase.Id}/resolve-return", new
        {
            externalTransactionId = outgoingTxExtId,
            occurredAt = outgoingOccurredAt,
            evidenceReference = "shamcash-receipt-out",
            resolution = "Returned 15000 SYP excess"
        });
        resolveReturnRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var returnResult = await resolveReturnRes.Content.ReadFromJsonAsync<ReturnResultDto>();
        returnResult!.OutgoingProviderTransactionId.Should().Be(preObservedTxId);

        // Incoming ProviderTransactionId preserved; ResolutionProviderTransactionId set to outgoingTx
        var fetchedReturnCase = await checkerClient.GetFromJsonAsync<PaymentReviewCaseDto>(
            $"/payments/review-cases/{returnCase.Id}");
        fetchedReturnCase!.ProviderTransactionId.Should().Be(unapplied.ProviderTransactionId);
        fetchedReturnCase.ResolutionProviderTransactionId.Should().Be(preObservedTxId);
        fetchedReturnCase.Status.Should().Be("Resolved");

        // Remaining unapplied balance is now 0
        var emptyList = await makerClient.GetFromJsonAsync<UnappliedTransactionsPage>(
            $"/payments/unapplied-transactions?tenantId={env.TenantId:D}&providerAccountId={env.AccountId:D}");
        emptyList!.Items.Should().BeEmpty();

        // List review cases by tenant and status
        var resolvedCases = await makerClient.GetFromJsonAsync<PaymentReviewCasesPage>(
            $"/payments/review-cases?tenantId={env.TenantId:D}&status=Resolved");
        resolvedCases!.Items.Should().HaveCount(2);
        resolvedCases.Items.Select(c => c.Type).Should().BeEquivalentTo(["ApplyUnappliedFunds", "UnappliedReturn"]);
    }

    [Fact]
    public async Task Wholly_unmatched_apply_creates_session_and_purchase_while_manual_return_converges_with_later_webhook()
    {
        var env = await ProvisionAcademyAndRoutesAsync("USD", 100m);
        var now = TruncateToMicroseconds(DateTime.UtcNow);
        var makerId = Guid.NewGuid();
        var checkerId = Guid.NewGuid();

        using var studentClient = CreateClient(env.StudentId, env.TenantId);
        using var platformMakerClient = CreateClient(makerId, null, authMethod: "Principal");
        using var platformCheckerClient = CreateClient(checkerId, null, authMethod: "Principal");
        using var anonClient = _factory.CreateClient();

        // Create an existing Pending session for (Student, Product) so we prove unmatched Apply expires it before inserting fresh session
        StubCreateInvoice($"inv_stale_{Guid.NewGuid():N}", env.ExternalAccountId, "100", "USD", now);
        (await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new
        {
            productId = env.ProductId,
            priceId = env.PriceId,
            providerCurrencyRouteId = env.RouteId
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        // Wholly unmatched incoming 120 USD transfer via /transactions
        var unmatchedTxExtId = NextExternalTxId();
        await IngestAndWaitTransactionsWebhookAsync(anonClient, env.ExternalAccountId, new object[]
        {
            new
            {
                transaction_id = unmatchedTxExtId,
                direction = "incoming",
                amount = "120",
                currency = "USD",
                payment_note = (string?)null,
                peer_address = "payer-xyz",
                occurred_at = new DateTimeOffset(now.AddMinutes(1), TimeSpan.Zero)
            }
        });

        var unappliedPage = await platformMakerClient.GetFromJsonAsync<UnappliedTransactionsPage>(
            $"/payments/unapplied-transactions?providerAccountId={env.AccountId:D}");
        var tx = unappliedPage!.Items.Should().ContainSingle().Subject;

        // Open ApplyUnappliedFunds WITHOUT CheckoutSessionId using locked target intent
        var openApply = await platformMakerClient.PostAsJsonAsync("/payments/review-cases", new
        {
            tenantId = env.TenantId,
            type = "ApplyUnappliedFunds",
            providerAccountId = env.AccountId,
            providerTransactionId = tx.ProviderTransactionId,
            targetUserId = env.StudentId,
            targetProductId = env.ProductId,
            targetPriceId = env.PriceId,
            targetProviderCurrencyRouteId = env.RouteId,
            amount = 100m,
            currency = "USD",
            evidenceReference = "support-match-unmatched"
        });
        openApply.StatusCode.Should().Be(HttpStatusCode.Created);
        var applyCase = await openApply.Content.ReadFromJsonAsync<PaymentReviewCaseDto>();
        applyCase!.CheckoutSessionId.Should().BeNull();
        applyCase.TargetUserId.Should().Be(env.StudentId);
        applyCase.TargetProductId.Should().Be(env.ProductId);

        (await platformCheckerClient.PostAsJsonAsync($"/payments/review-cases/{applyCase.Id}/decide", new { approve = true }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var resolveApply = await platformCheckerClient.PostAsJsonAsync(
            $"/payments/review-cases/{applyCase.Id}/resolve-apply", new { });
        resolveApply.StatusCode.Should().Be(HttpStatusCode.OK);
        var applyRes = await resolveApply.Content.ReadFromJsonAsync<ApplyResultDto>();

        (await ScalarSqlAsync<string>(
            "SELECT \"ExternalPaymentId\" FROM \"Payments\".\"Purchases\" WHERE \"Id\"=@id;",
            ("id", applyRes!.PurchaseId))).Should().Be(unmatchedTxExtId);

        // Return 20 USD excess via manual evidence BEFORE /transactions webhook observes it
        var openReturn = await platformMakerClient.PostAsJsonAsync("/payments/review-cases", new
        {
            type = "UnappliedReturn",
            providerAccountId = env.AccountId,
            providerTransactionId = tx.ProviderTransactionId,
            amount = 20m,
            currency = "USD",
            evidenceReference = "manual-return-20"
        });
        openReturn.StatusCode.Should().Be(HttpStatusCode.Created);
        var returnCase = await openReturn.Content.ReadFromJsonAsync<PaymentReviewCaseDto>();

        (await platformCheckerClient.PostAsJsonAsync($"/payments/review-cases/{returnCase!.Id}/decide", new { approve = true }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var manualOutExtId = NextExternalTxId();
        var manualOutAt = now.AddMinutes(8);
        var resolveReturn = await platformCheckerClient.PostAsJsonAsync($"/payments/review-cases/{returnCase.Id}/resolve-return", new
        {
            externalTransactionId = manualOutExtId,
            occurredAt = manualOutAt,
            evidenceReference = "bank-slip-20"
        });
        resolveReturn.StatusCode.Should().Be(HttpStatusCode.OK);
        var retRes = await resolveReturn.Content.ReadFromJsonAsync<ReturnResultDto>();

        (await ScalarSqlAsync<string>(
            "SELECT \"Type\" FROM \"Payments\".\"ProviderTransactions\" WHERE \"Id\"=@id;",
            ("id", retRes!.OutgoingProviderTransactionId))).Should().Be("Refund");

        // Later /transactions webhook delivers same outgoing movement -> converges cleanly as Duplicate without creating a second row or failing!
        await IngestAndWaitTransactionsWebhookAsync(anonClient, env.ExternalAccountId, new object[]
        {
            new
            {
                transaction_id = manualOutExtId,
                direction = "outgoing",
                amount = "20",
                currency = "USD",
                payment_note = (string?)null,
                peer_address = "student-wallet",
                occurred_at = new DateTimeOffset(manualOutAt, TimeSpan.Zero)
            }
        }, expectedOutcome: "Duplicate");

        (await ScalarSqlAsync<long>(
            "SELECT count(*) FROM \"Payments\".\"ProviderTransactions\" WHERE \"ProviderAccountId\"=@a AND \"ExternalTransactionId\"=@e;",
            ("a", env.AccountId), ("e", manualOutExtId))).Should().Be(1);
    }

    [Fact]
    public async Task Concurrent_approvals_and_resolutions_cannot_over_allocate_remaining_unapplied_balance()
    {
        var env = await ProvisionAcademyAndRoutesAsync("USD", 60m);
        var now = TruncateToMicroseconds(DateTime.UtcNow);
        var makerId = Guid.NewGuid();
        var checker1 = Guid.NewGuid();
        var checker2 = Guid.NewGuid();

        using var makerClient = CreateClient(makerId, null, authMethod: "Principal");
        using var checkerClient1 = CreateClient(checker1, null, authMethod: "Principal");
        using var checkerClient2 = CreateClient(checker2, null, authMethod: "Principal");
        using var anonClient = _factory.CreateClient();

        // Incoming 100 USD unapplied transfer
        var txExtId = NextExternalTxId();
        await IngestAndWaitTransactionsWebhookAsync(anonClient, env.ExternalAccountId, new object[]
        {
            new
            {
                transaction_id = txExtId,
                direction = "incoming",
                amount = "100",
                currency = "USD",
                payment_note = (string?)null,
                peer_address = "payer-conc",
                occurred_at = new DateTimeOffset(now.AddMinutes(1), TimeSpan.Zero)
            }
        });

        var unapplied = (await makerClient.GetFromJsonAsync<UnappliedTransactionsPage>(
            $"/payments/unapplied-transactions?providerAccountId={env.AccountId:D}"))!.Items.Single();

        // 1. Open caseA for 60 USD and race two concurrent Decide approvals -> exactly one wins!
        var caseARes = await makerClient.PostAsJsonAsync("/payments/review-cases", new
        {
            type = "UnappliedReturn",
            providerAccountId = env.AccountId,
            providerTransactionId = unapplied.ProviderTransactionId,
            amount = 60m,
            currency = "USD",
            evidenceReference = "conc-a"
        });
        caseARes.StatusCode.Should().Be(HttpStatusCode.Created);
        var caseA = await caseARes.Content.ReadFromJsonAsync<PaymentReviewCaseDto>();

        var decideRace = await Task.WhenAll(
            checkerClient1.PostAsJsonAsync($"/payments/review-cases/{caseA!.Id}/decide", new { approve = true }),
            checkerClient2.PostAsJsonAsync($"/payments/review-cases/{caseA.Id}/decide", new { approve = true }));

        decideRace.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
        decideRace.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(1);

        // 2. Open caseB for 60 USD (cannot exceed remaining 100 - 60 = 40!) -> rejected at open
        var overOpen = await makerClient.PostAsJsonAsync("/payments/review-cases", new
        {
            type = "UnappliedReturn",
            providerAccountId = env.AccountId,
            providerTransactionId = unapplied.ProviderTransactionId,
            amount = 60m,
            currency = "USD",
            evidenceReference = "conc-b-over"
        });
        overOpen.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // 3. Even if caseB is opened for 40 USD, resolve-return(caseA, 60) + decide(caseB, 40) race cleanly under FOR NO KEY UPDATE
        // and total Approved+Resolved never exceeds 100 USD!
        var caseBRes = await makerClient.PostAsJsonAsync("/payments/review-cases", new
        {
            type = "UnappliedReturn",
            providerAccountId = env.AccountId,
            providerTransactionId = unapplied.ProviderTransactionId,
            amount = 40m,
            currency = "USD",
            evidenceReference = "conc-b-40"
        });
        caseBRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var caseB = await caseBRes.Content.ReadFromJsonAsync<PaymentReviewCaseDto>();

        var mixedRace = await Task.WhenAll(
            checkerClient1.PostAsJsonAsync($"/payments/review-cases/{caseA.Id}/resolve-return", new
            {
                externalTransactionId = NextExternalTxId(),
                occurredAt = now.AddMinutes(5),
                evidenceReference = "out-a-60"
            }),
            checkerClient2.PostAsJsonAsync($"/payments/review-cases/{caseB!.Id}/decide", new { approve = true }));

        mixedRace.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK);

        var totalApprovedOrResolved = await ScalarSqlAsync<decimal>(
            "SELECT COALESCE(sum(\"Amount\"), 0) FROM \"Payments\".\"PaymentReviewCases\" WHERE \"ProviderTransactionId\"=@tx AND \"Status\" IN ('Approved','Resolved');",
            ("tx", unapplied.ProviderTransactionId));
        totalApprovedOrResolved.Should().Be(100m);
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

    private async Task IngestAndWaitInvoiceWebhookAsync(
        HttpClient anonClient,
        string externalAccountId,
        object invoiceDto,
        string expectedOutcome = "Processed")
    {
        var rawBody = JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            new
            {
                account_id = externalAccountId,
                invoices = new[] { invoiceDto }
            }
        });
        var eventId = $"evt-inv-{Guid.NewGuid():N}";
        var res = await PostSignedWebhookAsync(
            anonClient,
            "/payments/webhooks/sham-cash/invoice",
            eventId,
            rawBody,
            RealShamCashPaymentsApiFactory.WebhookSecretValue);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var ingest = await res.Content.ReadFromJsonAsync<IngestDto>();
        await WaitUntilWebhookAsync(ingest!.EventId, expectedOutcome, TimeSpan.FromSeconds(20));
    }

    private async Task IngestAndWaitTransactionsWebhookAsync(
        HttpClient anonClient,
        string externalAccountId,
        object[] transactions,
        string expectedOutcome = "Processed")
    {
        var rawBody = JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            new
            {
                account_id = externalAccountId,
                transactions
            }
        });
        var eventId = $"evt-tx-{Guid.NewGuid():N}";
        var res = await PostSignedWebhookAsync(
            anonClient,
            "/payments/webhooks/sham-cash/transactions",
            eventId,
            rawBody,
            RealShamCashPaymentsApiFactory.WebhookSecretValue);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var ingest = await res.Content.ReadFromJsonAsync<IngestDto>();
        await WaitUntilWebhookAsync(ingest!.EventId, expectedOutcome, TimeSpan.FromSeconds(20));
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
            VALUES (@id,@tenant,'CoursePlan',@plan,@course,@arn,'ShamCash Unapplied Plan','Available',1,@now);
            """,
            ("id", productId), ("tenant", tenantId), ("plan", planId), ("course", courseId),
            ("arn", $"az:course:{tenantId:D}:course/{courseId:D}/plan/{planId:D}"), ("now", now));

        using var adminClient = CreateClient(adminId, tenantId, authMethod: "Principal");

        var acctRes = await adminClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = accountId,
            providerName = "sham-cash",
            environment = "Test",
            externalAccountId,
            status = "Active",
            credentialSecretName = PaymentsApiFactory.ConfiguredShamCashSecretName,
            webhookSecretName = RealShamCashPaymentsApiFactory.WebhookSecretName
        });
        acctRes.StatusCode.Should().Be(HttpStatusCode.Created);
        _createdAccountIds.Add(accountId);

        var routeRes = await adminClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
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
        });
        routeRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var settingsRes = await adminClient.PutAsJsonAsync($"/payments/settings/{tenantId}", new
        {
            onlineSellingEnabled = true,
            commissionShare = 0.25m,
            refundWindowDays = (short)14
        });
        settingsRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var priceRes = await adminClient.PostAsJsonAsync("/payments/prices", new
        {
            productId,
            amount,
            currency
        });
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

    private static async Task<HttpResponseMessage> PostSignedWebhookAsync(
        HttpClient client,
        string path,
        string eventId,
        byte[] rawBody,
        string secret)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(rawBody)
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("X-ShamCash-Event-ID", eventId);
        request.Headers.TryAddWithoutValidation("X-ShamCash-Signature", Sign(DateTime.UtcNow, rawBody, secret));
        return await client.SendAsync(request);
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
            await Task.Delay(150);
        }

        var finalOutcome = await ScalarSqlAsync<string?>(
            "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
            ("id", eventId));
        finalOutcome.Should().Be(expectedOutcome);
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
        return result is null or DBNull ? default! : (T)result;
    }

    private static string NextExternalTxId() =>
        Random.Shared.NextInt64(100_000_000, 999_999_999).ToString();

    private static DateTime TruncateToMicroseconds(DateTime utc) =>
        new(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMicrosecond), DateTimeKind.Utc);

    private sealed record SeedEnv(
        Guid TenantId,
        Guid AdminId,
        Guid StudentId,
        Guid ProductId,
        Guid PriceId,
        Guid AccountId,
        Guid RouteId,
        string ExternalAccountId);

    private sealed record PriceDto(Guid PriceId, Guid ProductId, decimal Amount, string Currency);
    private sealed record CheckoutDto(Guid SessionId, string Status, string? ExternalCheckoutId);
    private sealed record IngestDto(Guid EventId, bool IsNew);
    private sealed record ApplyResultDto(Guid CaseId, Guid PurchaseId, Guid LedgerEntryId, bool IsDuplicate);
    private sealed record ReturnResultDto(Guid CaseId, Guid OutgoingProviderTransactionId, Guid LedgerEntryId, bool IsDuplicate);
}
