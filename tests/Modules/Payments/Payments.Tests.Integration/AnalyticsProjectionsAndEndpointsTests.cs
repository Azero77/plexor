using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Payments.Application.Analytics;
using AlphaZero.Shared.Authorization;
using ErrorOr;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Payments.Tests.Integration.Abstractions;
using Xunit;

namespace Payments.Tests.Integration;

[Collection("PaymentsApi")]
public sealed class AnalyticsApiSecurityFactory : PaymentsApiFactory
{
    public ScopedPolicyEvaluator Evaluator { get; } = new();

    protected override bool OwnsDatabase => false;

    public void UseSharedDatabase(PaymentsApiFactory primary)
    {
        var connectionString = primary.DbConnectionString;
        Environment.SetEnvironmentVariable("ConnectionStrings__alphazerodb", connectionString);
        Environment.SetEnvironmentVariable("DatabaseSettings__ConnectionString", connectionString);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Testing:BypassIAM", "false");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPolicyEvaluatorService>();
            services.AddSingleton<IPolicyEvaluatorService>(Evaluator);
        });
    }
}

public sealed class ScopedPolicyEvaluator : IPolicyEvaluatorService
{
    public Func<AuthorizationContext, ErrorOr<Success>> Decide { get; set; } = _ => Result.Success;

    public Task<ErrorOr<Success>> Authorize(AuthorizationContext context) =>
        Task.FromResult(Decide(context));
}

[Collection("PaymentsApi")]
public sealed class AnalyticsProjectionsAndEndpointsTests : IClassFixture<AnalyticsApiSecurityFactory>, IDisposable
{
    private readonly PaymentsApiFactory _primaryFactory;
    private readonly AnalyticsApiSecurityFactory _securityFactory;
    private readonly HttpClient _client;
    private readonly HttpClient _securityClient;

    public AnalyticsProjectionsAndEndpointsTests(PaymentsApiFactory primaryFactory, AnalyticsApiSecurityFactory securityFactory)
    {
        _primaryFactory = primaryFactory;
        _securityFactory = securityFactory;
        _securityFactory.UseSharedDatabase(primaryFactory);
        _client = primaryFactory.CreateClient();
        _securityClient = securityFactory.CreateClient();
    }

    public void Dispose()
    {
        _securityFactory.Evaluator.Decide = _ => Result.Success;
    }

    [Fact]
    public async Task Capture_DisputeLoss_DisputeWon_across_3_UTC_days_produces_negative_day3_refunded_and_reconciles_to_ledger()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var providerAccountId = Guid.NewGuid();
        var routeId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var priceId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();
        var disputeId = Guid.NewGuid();

        var assetAcctId = Guid.NewGuid();
        var payableAcctId = Guid.NewGuid();
        var revenueAcctId = Guid.NewGuid();
        var feeAcctId = Guid.NewGuid();

        var captureTxId = Guid.NewGuid();
        var lossTxId = Guid.NewGuid();
        var wonTxId = Guid.NewGuid();
        var webhookId = Guid.NewGuid();

        var day1 = new DateTime(2026, 12, 10, 14, 0, 0, DateTimeKind.Utc);
        var day2 = new DateTime(2026, 12, 11, 16, 0, 0, DateTimeKind.Utc);
        var day3 = new DateTime(2026, 12, 12, 18, 0, 0, DateTimeKind.Utc);

        await using (var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO "Payments"."ProviderAccounts"
                    ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
                VALUES
                    (@provider,'stripe','Test',@extAcct,'Active','kv/stripe','kv/hook',@day1);

                INSERT INTO "Payments"."ProviderCurrencyRoutes"
                    ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
                VALUES
                    (@route,@provider,'USD','USD','Adaptive',true,7,0.10,90,false);

                INSERT INTO "Payments"."Products"
                    ("Id","TenantId","ItemType","ItemId","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt")
                VALUES
                    (@product,@tenant,'CoursePlan',@itemId,@courseId,@arn,'Dispute Test Course','Available',1,@day1);

                INSERT INTO "Payments"."Prices"
                    ("Id","TenantId","ProductId","Currency","Amount","IsActive","CreatedByUserId","CreatedAt")
                VALUES
                    (@price,@tenant,@product,'USD',100.00,true,@actor,@day1);

                INSERT INTO "Payments"."CheckoutSessions"
                    ("Id","TenantId","UserId","ProductId","PriceId","ProviderCurrencyRouteId","ExternalCheckoutId","Status","CreatedAt")
                VALUES
                    (@session,@tenant,@user,@product,@price,@route,@extSession,'Pending',@day1);

                UPDATE "Payments"."CheckoutSessions"
                SET "Status" = 'Completed', "CompletedAt" = @day1
                WHERE "Id" = @session;

                INSERT INTO "Payments"."WebhookEvents"
                    ("Id","ProviderName","ProviderAccountId","ExternalEventId","EventType","ExternalObjectId","SignatureVerified","Environment","DeliveryCount","ReceivedAt","ProcessedAt","ProcessingOutcome")
                VALUES
                    (@webhook,'stripe',@provider,@extEvt,'charge.succeeded',@extPay,true,'Test',1,@day1,@day1,'Processed');

                INSERT INTO "Payments"."WebhookEventPayloads"
                    ("EventId","Payload","ArchiveState")
                VALUES
                    (@webhook,'{"id":"evt_test"}'::jsonb,'Hot');

                INSERT INTO "Payments"."ProviderTransactions"
                    ("Id","ProviderAccountId","ExternalTransactionId","ExternalPaymentId","Type","Direction","Amount","Currency","FeeAmount","WebhookEventId","OccurredAt","RecordedAt")
                VALUES
                    (@capTx,@provider,@extCapTx,@extPay,'Capture','Incoming',100.00,'USD',3.00,@webhook,@day1,@day1),
                    (@lossTx,@provider,@extLossTx,@extPay,'DisputeWithdrawal','Outgoing',100.00,'USD',15.00,NULL,@day2,@day2),
                    (@wonTx,@provider,@extWonTx,@extPay,'DisputeReinstatement','Incoming',100.00,'USD',0.00,NULL,@day3,@day3);

                INSERT INTO "Payments"."Purchases"
                    ("Id","TenantId","UserId","ProductId","PriceId","CheckoutSessionId","ProviderAccountId","ProviderTransactionId","ItemTitle",
                     "PresentmentAmount","PresentmentCurrency","SettlementAmount","SettlementCurrency","FxRate","ProviderFee","CommissionShare",
                     "ExternalPaymentId","Status","PaidAt")
                VALUES
                    (@purchase,@tenant,@user,@product,@price,@session,@provider,@capTx,'Dispute Test Course',
                     100.00,'USD',100.00,'USD',NULL,3.00,0.10,@extPay,'Paid',@day1);

                INSERT INTO "Payments"."Disputes"
                    ("Id","PurchaseId","TenantId","ProviderAccountId","ExternalDisputeId",
                     "Amount","Currency","ProviderDisputeFee","Reason","Status","OpenedAt")
                VALUES
                    (@dispute,@purchase,@tenant,@provider,@extDisp,
                     100.00,'USD',15.00,'fraudulent','Open',@day2);

                UPDATE "Payments"."Disputes"
                SET "Status" = 'Won', "ResolvedAt" = @day3
                WHERE "Id" = @dispute;

                INSERT INTO "Payments"."LedgerAccounts"
                    ("Id","Name","Role","Type","Currency","TenantId","ProviderAccountId","IsActive","CreatedAt")
                VALUES
                    (@assetAcct,'Stripe USD Asset','ProviderAsset','Asset','USD',NULL,@provider,true,@day1),
                    (@payableAcct,'Tenant Payable USD','AcademyPayable','Liability','USD',@tenant,@provider,true,@day1),
                    (@revenueAcct,'Platform Revenue USD','PlatformRevenue','Income','USD',NULL,@provider,true,@day1),
                    (@feeAcct,'Provider Fees USD','ProviderFees','Expense','USD',NULL,@provider,true,@day1);

                -- Day 1: Capture ($100 gross: $10 commission, $90 academy payable, $3 provider fee)
                INSERT INTO "Payments"."LedgerEntries"
                    ("Id","PostedAt","EffectiveAt","Type","TenantId","ProviderAccountId","ProviderTransactionId","PurchaseId","Description")
                VALUES
                    (@capEntry,@day1,@day1,'Capture',@tenant,@provider,@capTx,@purchase,'Day 1 capture');

                INSERT INTO "Payments"."LedgerLines"
                    ("Id","EntryId","AccountId","Direction","Amount","Currency","TenantId")
                VALUES
                    (@l1,@capEntry,@assetAcct,'Debit',97.00,'USD',@tenant),
                    (@l2,@capEntry,@feeAcct,'Debit',3.00,'USD',@tenant),
                    (@l3,@capEntry,@payableAcct,'Credit',90.00,'USD',@tenant),
                    (@l4,@capEntry,@revenueAcct,'Credit',10.00,'USD',@tenant);

                -- Day 2: DisputeLoss ($100 loss + $15 dispute fee -> fee MUST be excluded from ProductDailyPurchases!)
                INSERT INTO "Payments"."LedgerEntries"
                    ("Id","PostedAt","EffectiveAt","Type","TenantId","ProviderAccountId","ProviderTransactionId","PurchaseId","DisputeId","Description")
                VALUES
                    (@lossEntry,@day2,@day2,'DisputeLoss',@tenant,@provider,@lossTx,@purchase,@dispute,'Day 2 dispute loss');

                INSERT INTO "Payments"."LedgerLines"
                    ("Id","EntryId","AccountId","Direction","Amount","Currency","TenantId")
                VALUES
                    (@l5,@lossEntry,@payableAcct,'Debit',90.00,'USD',@tenant),
                    (@l6,@lossEntry,@revenueAcct,'Debit',10.00,'USD',@tenant),
                    (@l7,@lossEntry,@assetAcct,'Credit',100.00,'USD',@tenant),
                    (@l8,@lossEntry,@feeAcct,'Debit',15.00,'USD',@tenant),
                    (@l9,@lossEntry,@assetAcct,'Credit',15.00,'USD',@tenant);

                -- Day 3: DisputeWon ($100 reinstated + $15 fee refunded -> fee MUST be excluded from ProductDailyPurchases!)
                INSERT INTO "Payments"."LedgerEntries"
                    ("Id","PostedAt","EffectiveAt","Type","TenantId","ProviderAccountId","ProviderTransactionId","PurchaseId","DisputeId","Description")
                VALUES
                    (@wonEntry,@day3,@day3,'DisputeWon',@tenant,@provider,@wonTx,@purchase,@dispute,'Day 3 dispute won');

                INSERT INTO "Payments"."LedgerLines"
                    ("Id","EntryId","AccountId","Direction","Amount","Currency","TenantId")
                VALUES
                    (@l10,@wonEntry,@assetAcct,'Debit',100.00,'USD',@tenant),
                    (@l11,@wonEntry,@payableAcct,'Credit',90.00,'USD',@tenant),
                    (@l12,@wonEntry,@revenueAcct,'Credit',10.00,'USD',@tenant),
                    (@l13,@wonEntry,@assetAcct,'Debit',15.00,'USD',@tenant),
                    (@l14,@wonEntry,@feeAcct,'Credit',15.00,'USD',@tenant);
                """, conn);

            cmd.Parameters.AddWithValue("provider", providerAccountId);
            cmd.Parameters.AddWithValue("extAcct", $"acct_{providerAccountId:N}");
            cmd.Parameters.AddWithValue("route", routeId);
            cmd.Parameters.AddWithValue("product", productId);
            cmd.Parameters.AddWithValue("tenant", tenantId);
            cmd.Parameters.AddWithValue("itemId", Guid.NewGuid());
            cmd.Parameters.AddWithValue("courseId", Guid.NewGuid());
            cmd.Parameters.AddWithValue("arn", $"arn:az:course:{tenantId:D}:plan:{Guid.NewGuid():D}");
            cmd.Parameters.AddWithValue("price", priceId);
            cmd.Parameters.AddWithValue("actor", actorId);
            cmd.Parameters.AddWithValue("session", sessionId);
            cmd.Parameters.AddWithValue("user", userId);
            cmd.Parameters.AddWithValue("extSession", $"cs_{sessionId:N}");
            cmd.Parameters.AddWithValue("webhook", webhookId);
            cmd.Parameters.AddWithValue("extEvt", $"evt_{webhookId:N}");
            cmd.Parameters.AddWithValue("extPay", $"pi_{purchaseId:N}");
            cmd.Parameters.AddWithValue("capTx", captureTxId);
            cmd.Parameters.AddWithValue("extCapTx", $"ch_{captureTxId:N}");
            cmd.Parameters.AddWithValue("lossTx", lossTxId);
            cmd.Parameters.AddWithValue("extLossTx", $"du_{lossTxId:N}");
            cmd.Parameters.AddWithValue("wonTx", wonTxId);
            cmd.Parameters.AddWithValue("extWonTx", $"dw_{wonTxId:N}");
            cmd.Parameters.AddWithValue("purchase", purchaseId);
            cmd.Parameters.AddWithValue("dispute", disputeId);
            cmd.Parameters.AddWithValue("extDisp", $"dp_{disputeId:N}");
            cmd.Parameters.AddWithValue("assetAcct", assetAcctId);
            cmd.Parameters.AddWithValue("payableAcct", payableAcctId);
            cmd.Parameters.AddWithValue("revenueAcct", revenueAcctId);
            cmd.Parameters.AddWithValue("feeAcct", feeAcctId);
            cmd.Parameters.AddWithValue("capEntry", Guid.NewGuid());
            cmd.Parameters.AddWithValue("lossEntry", Guid.NewGuid());
            cmd.Parameters.AddWithValue("wonEntry", Guid.NewGuid());
            cmd.Parameters.AddWithValue("day1", day1);
            cmd.Parameters.AddWithValue("day2", day2);
            cmd.Parameters.AddWithValue("day3", day3);
            for (var i = 1; i <= 14; i++)
                cmd.Parameters.AddWithValue($"l{i}", Guid.NewGuid());
            await cmd.ExecuteNonQueryAsync();
        }

        // Rebuild all 3 days via POST /payments/analytics/rebuild
        var rebuildResp = await _client.PostAsJsonAsync("/payments/analytics/rebuild", new
        {
            tenantId,
            providerAccountId,
            fromDay = "2026-12-10",
            toDay = "2026-12-12"
        });
        rebuildResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var rebuildBody = await rebuildResp.Content.ReadFromJsonAsync<RebuildProductDailyPurchasesResult>();
        rebuildBody!.SlicesRebuilt.Should().Be(3);
        rebuildBody.RowsWritten.Should().Be(3);

        // Query GET /payments/analytics/revenue across the 3 days
        var revenueResp = await _client.GetAsync(
            $"/payments/analytics/revenue?providerAccountId={providerAccountId:D}&settlementCurrency=USD&tenantId={tenantId:D}&fromDay=2026-12-10&toDay=2026-12-12");
        revenueResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var revenue = await revenueResp.Content.ReadFromJsonAsync<RevenueAnalyticsResponseDto>();
        revenue!.Rows.Should().HaveCount(3);

        var row1 = revenue.Rows[0];
        row1.Day.Should().Be(new DateOnly(2026, 12, 10));
        row1.PurchaseCount.Should().Be(1);
        row1.GrossAmount.Should().Be(100m);
        row1.CommissionAmount.Should().Be(10m);
        row1.NetAcademyAmount.Should().Be(90m);
        row1.RefundCount.Should().Be(0);
        row1.RefundedGrossAmount.Should().Be(0m);

        var row2 = revenue.Rows[1];
        row2.Day.Should().Be(new DateOnly(2026, 12, 11));
        row2.PurchaseCount.Should().Be(0);
        row2.RefundCount.Should().Be(1);
        row2.RefundedGrossAmount.Should().Be(100m);
        row2.RefundedCommissionAmount.Should().Be(10m);
        row2.RefundedNetAcademyAmount.Should().Be(90m);

        // Day 3 DisputeWon: NEGATIVE Refunded*Amount, RefundCount unchanged (0 on day 3 -> total 1)
        var row3 = revenue.Rows[2];
        row3.Day.Should().Be(new DateOnly(2026, 12, 12));
        row3.PurchaseCount.Should().Be(0);
        row3.RefundCount.Should().Be(0);
        row3.RefundedGrossAmount.Should().Be(-100m);
        row3.RefundedCommissionAmount.Should().Be(-10m);
        row3.RefundedNetAcademyAmount.Should().Be(-90m);

        // Cumulative Gross - Refunded* == exact Ledger net ($100 gross, $10 commission, $90 academy payable)
        revenue.Totals.PurchaseCount.Should().Be(1);
        revenue.Totals.RefundCount.Should().Be(1);
        revenue.Totals.RefundedGrossAmount.Should().Be(0m);
        revenue.Totals.NetGrossAmount.Should().Be(100m);
        revenue.Totals.NetCommissionAmount.Should().Be(10m);
        revenue.Totals.NetAcademyAfterRefundsAmount.Should().Be(90m);

        // Verify drill-down detail endpoint joins ProviderTransaction, LedgerEntries, WebhookEvents manifest, Disputes
        var detailResp = await _client.GetAsync($"/payments/analytics/transactions/{purchaseId:D}");
        detailResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await detailResp.Content.ReadFromJsonAsync<AnalyticsTransactionDetailDto>();
        detail!.PurchaseId.Should().Be(purchaseId);
        detail.LedgerEntries.Should().HaveCount(3);
        detail.WebhookEvents.Should().ContainSingle(w => w.EventId == webhookId && w.ArchiveState == "Hot");
        detail.Disputes.Should().ContainSingle(d => d.Id == disputeId && d.Status == "Won");

        // Verify refund-rate endpoint reports provider capability and cohort semantics
        var rrResp = await _client.GetAsync(
            $"/payments/analytics/refund-rate?providerAccountId={providerAccountId:D}&settlementCurrency=USD&tenantId={tenantId:D}&fromDay=2026-12-10&toDay=2026-12-12");
        rrResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var rr = await rrResp.Content.ReadFromJsonAsync<RefundRateAnalyticsResponseDto>();
        rr!.ProviderName.Should().Be("stripe");
        rr.SupportsProviderRefunds.Should().BeTrue();
        rr.ExcludesUnappliedReturns.Should().BeTrue();
        rr.TotalRefundEventCount.Should().Be(1);
        rr.TotalRefundedGrossAmount.Should().Be(0m);

        // Verify top-products endpoint
        var topResp = await _client.GetAsync(
            $"/payments/analytics/top-products?providerAccountId={providerAccountId:D}&settlementCurrency=USD&tenantId={tenantId:D}&fromDay=2026-12-10&toDay=2026-12-12&limit=5");
        topResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var top = await topResp.Content.ReadFromJsonAsync<TopProductsAnalyticsResponseDto>();
        top!.Items.Should().ContainSingle(x => x.ProductId == productId && x.NetGrossAmount == 100m && x.Rank == 1);

        // Verify settlement-position endpoint backed live by SettlementPolicy
        var posResp = await _client.GetAsync(
            $"/payments/analytics/settlement-position?tenantId={tenantId:D}&providerAccountId={providerAccountId:D}&settlementCurrency=USD");
        posResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var pos = await posResp.Content.ReadFromJsonAsync<SettlementPositionAnalyticsDto>();
        pos!.PayableAccountId.Should().Be(payableAcctId);
        pos.LedgerBalance.Should().Be(90m);
        pos.Currency.Should().Be("USD");
    }

    [Fact]
    public async Task Analytics_endpoints_enforce_strict_provider_currency_partitioning_and_tenant_isolation()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var provider1 = Guid.NewGuid();
        var provider2 = Guid.NewGuid();
        var day = new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

        await SeedSimplePurchaseAsync(tenantA, provider1, "USD", 100m, userId, actorId, day);
        await SeedSimplePurchaseAsync(tenantA, provider1, "EUR", 200m, userId, actorId, day);
        await SeedSimplePurchaseAsync(tenantB, provider2, "USD", 500m, userId, actorId, day);

        var rebuild = await _client.PostAsJsonAsync("/payments/analytics/rebuild", new
        {
            fromDay = "2026-12-15",
            toDay = "2026-12-15"
        });
        rebuild.StatusCode.Should().Be(HttpStatusCode.OK);

        // Provider1 + USD must ONLY include TenantA's $100 USD purchase — never EUR or Provider2!
        var p1UsdResp = await _client.GetAsync(
            $"/payments/analytics/revenue?providerAccountId={provider1:D}&settlementCurrency=USD&fromDay=2026-12-15&toDay=2026-12-15");
        p1UsdResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var p1Usd = await p1UsdResp.Content.ReadFromJsonAsync<RevenueAnalyticsResponseDto>();
        p1Usd!.Totals.GrossAmount.Should().Be(100m);
        p1Usd.Totals.PurchaseCount.Should().Be(1);

        // Provider1 + EUR must ONLY include TenantA's 200 EUR purchase!
        var p1EurResp = await _client.GetAsync(
            $"/payments/analytics/revenue?providerAccountId={provider1:D}&settlementCurrency=EUR&fromDay=2026-12-15&toDay=2026-12-15");
        p1EurResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var p1Eur = await p1EurResp.Content.ReadFromJsonAsync<RevenueAnalyticsResponseDto>();
        p1Eur!.Totals.GrossAmount.Should().Be(200m);

        // Transactions list respects strict partitioning too
        var txResp = await _client.GetAsync(
            $"/payments/analytics/transactions?providerAccountId={provider1:D}&settlementCurrency=USD");
        txResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var tx = await txResp.Content.ReadFromJsonAsync<AnalyticsTransactionsResponseDto>();
        tx!.TotalCount.Should().Be(1);
        tx.Items[0].SettlementAmount.Should().Be(100m);

        // Security: TenantA-bound caller with ONLY payments:ViewAnalytics can read TenantA, cannot read TenantB or omit tenantId
        _securityFactory.Evaluator.Decide = ctx =>
            ctx.RequiredPermission == "payments:ViewAnalytics" && ctx.TenantId == tenantA
                ? Result.Success
                : Error.Forbidden("Access.Denied", "Denied");

        using var tenantAClient = _securityFactory.CreateClient();
        tenantAClient.DefaultRequestHeaders.Add("X-Test-Tenant-Id", tenantA.ToString("D"));
        tenantAClient.DefaultRequestHeaders.Add("X-TenantId", tenantA.ToString("D"));

        var ownOk = await tenantAClient.GetAsync(
            $"/payments/analytics/revenue?providerAccountId={provider1:D}&settlementCurrency=USD&tenantId={tenantA:D}&fromDay=2026-12-15&toDay=2026-12-15");
        ownOk.StatusCode.Should().Be(HttpStatusCode.OK);

        var otherForbidden = await tenantAClient.GetAsync(
            $"/payments/analytics/revenue?providerAccountId={provider2:D}&settlementCurrency=USD&tenantId={tenantB:D}&fromDay=2026-12-15&toDay=2026-12-15");
        otherForbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var unscopedForbidden = await tenantAClient.GetAsync(
            $"/payments/analytics/revenue?providerAccountId={provider1:D}&settlementCurrency=USD&fromDay=2026-12-15&toDay=2026-12-15");
        unscopedForbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Security: Platform caller with payments:ViewPlatformAnalytics can read provider2 partition
        _securityFactory.Evaluator.Decide = ctx =>
            ctx.RequiredPermission == "payments:ViewPlatformAnalytics"
                ? Result.Success
                : Error.Forbidden("Access.Denied", "Denied");

        var platformOk = await _securityClient.GetAsync(
            $"/payments/analytics/revenue?providerAccountId={provider2:D}&settlementCurrency=USD&fromDay=2026-12-15&toDay=2026-12-15");
        platformOk.StatusCode.Should().Be(HttpStatusCode.OK);
        var p2 = await platformOk.Content.ReadFromJsonAsync<RevenueAnalyticsResponseDto>();
        p2!.Totals.GrossAmount.Should().Be(500m);
    }

    private async Task SeedSimplePurchaseAsync(
        Guid tenantId,
        Guid providerAccountId,
        string currency,
        decimal amount,
        Guid userId,
        Guid actorId,
        DateTime paidAt)
    {
        var routeId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var priceId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();
        var assetAcct = Guid.NewGuid();
        var payableAcct = Guid.NewGuid();
        var revenueAcct = Guid.NewGuid();
        var entryId = Guid.NewGuid();

        var commission = Math.Round(amount * 0.10m, 2);
        var academy = amount - commission;

        await using var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO "Payments"."ProviderAccounts"
                ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
            VALUES
                (@provider,'stripe','Test',@extAcct,'Active','kv/stripe','kv/hook',@now)
            ON CONFLICT ("Id") DO NOTHING;

            INSERT INTO "Payments"."ProviderCurrencyRoutes"
                ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
            VALUES
                (@route,@provider,@curr,@curr,'Adaptive',true,7,0.10,90,false);

            INSERT INTO "Payments"."Products"
                ("Id","TenantId","ItemType","ItemId","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt")
            VALUES
                (@product,@tenant,'CoursePlan',@itemId,@courseId,@arn,@title,'Available',1,@now);

            INSERT INTO "Payments"."Prices"
                ("Id","TenantId","ProductId","Currency","Amount","IsActive","CreatedByUserId","CreatedAt")
            VALUES
                (@price,@tenant,@product,@curr,@amount,true,@actor,@now);

            INSERT INTO "Payments"."CheckoutSessions"
                ("Id","TenantId","UserId","ProductId","PriceId","ProviderCurrencyRouteId","ExternalCheckoutId","Status","CreatedAt")
            VALUES
                (@session,@tenant,@user,@product,@price,@route,@extSession,'Pending',@now);

            UPDATE "Payments"."CheckoutSessions"
            SET "Status" = 'Completed', "CompletedAt" = @now
            WHERE "Id" = @session;

            INSERT INTO "Payments"."ProviderTransactions"
                ("Id","ProviderAccountId","ExternalTransactionId","ExternalPaymentId","Type","Direction","Amount","Currency","FeeAmount","OccurredAt","RecordedAt")
            VALUES
                (@tx,@provider,@extTx,@extPay,'Capture','Incoming',@amount,@curr,0.00,@now,@now);

            INSERT INTO "Payments"."Purchases"
                ("Id","TenantId","UserId","ProductId","PriceId","CheckoutSessionId","ProviderAccountId","ProviderTransactionId","ItemTitle",
                 "PresentmentAmount","PresentmentCurrency","SettlementAmount","SettlementCurrency","FxRate","ProviderFee","CommissionShare",
                 "ExternalPaymentId","Status","PaidAt")
            VALUES
                (@purchase,@tenant,@user,@product,@price,@session,@provider,@tx,@title,
                 @amount,@curr,@amount,@curr,NULL,0.00,0.10,@extPay,'Paid',@now);

            INSERT INTO "Payments"."LedgerAccounts"
                ("Id","Name","Role","Type","Currency","TenantId","ProviderAccountId","IsActive","CreatedAt")
            VALUES
                (@assetAcct,@assetName,'ProviderAsset','Asset',@curr,NULL,@provider,true,@now),
                (@payableAcct,@payableName,'AcademyPayable','Liability',@curr,@tenant,@provider,true,@now),
                (@revenueAcct,@revenueName,'PlatformRevenue','Income',@curr,NULL,@provider,true,@now)
            ON CONFLICT DO NOTHING;

            INSERT INTO "Payments"."LedgerEntries"
                ("Id","PostedAt","EffectiveAt","Type","TenantId","ProviderAccountId","ProviderTransactionId","PurchaseId","Description")
            VALUES
                (@entry,@now,@now,'Capture',@tenant,@provider,@tx,@purchase,'Seed capture');

            INSERT INTO "Payments"."LedgerLines"
                ("Id","EntryId","AccountId","Direction","Amount","Currency","TenantId")
            VALUES
                (@l1,@entry,
                    (SELECT "Id" FROM "Payments"."LedgerAccounts" WHERE "ProviderAccountId" = @provider AND "Role" = 'ProviderAsset' AND "Currency" = @curr AND "TenantId" IS NULL),
                    'Debit',@amount,@curr,@tenant),
                (@l2,@entry,
                    (SELECT "Id" FROM "Payments"."LedgerAccounts" WHERE "ProviderAccountId" = @provider AND "Role" = 'AcademyPayable' AND "Currency" = @curr AND "TenantId" = @tenant),
                    'Credit',@academy,@curr,@tenant),
                (@l3,@entry,
                    (SELECT "Id" FROM "Payments"."LedgerAccounts" WHERE "ProviderAccountId" = @provider AND "Role" = 'PlatformRevenue' AND "Currency" = @curr AND "TenantId" IS NULL),
                    'Credit',@commission,@curr,@tenant);
            """, conn);

        cmd.Parameters.AddWithValue("provider", providerAccountId);
        cmd.Parameters.AddWithValue("extAcct", $"acct_{providerAccountId:N}");
        cmd.Parameters.AddWithValue("route", routeId);
        cmd.Parameters.AddWithValue("product", productId);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("itemId", Guid.NewGuid());
        cmd.Parameters.AddWithValue("courseId", Guid.NewGuid());
        cmd.Parameters.AddWithValue("arn", $"arn:az:course:{tenantId:D}:plan:{Guid.NewGuid():D}");
        cmd.Parameters.AddWithValue("title", $"Product {currency} {amount}");
        cmd.Parameters.AddWithValue("price", priceId);
        cmd.Parameters.AddWithValue("curr", currency);
        cmd.Parameters.AddWithValue("amount", amount);
        cmd.Parameters.AddWithValue("academy", academy);
        cmd.Parameters.AddWithValue("commission", commission);
        cmd.Parameters.AddWithValue("actor", actorId);
        cmd.Parameters.AddWithValue("session", sessionId);
        cmd.Parameters.AddWithValue("user", userId);
        cmd.Parameters.AddWithValue("extSession", $"cs_{sessionId:N}");
        cmd.Parameters.AddWithValue("tx", txId);
        cmd.Parameters.AddWithValue("extTx", $"ch_{txId:N}");
        cmd.Parameters.AddWithValue("purchase", purchaseId);
        cmd.Parameters.AddWithValue("extPay", $"pi_{purchaseId:N}");
        cmd.Parameters.AddWithValue("assetAcct", assetAcct);
        cmd.Parameters.AddWithValue("assetName", $"Asset {currency} {providerAccountId:N}"[..24]);
        cmd.Parameters.AddWithValue("payableAcct", payableAcct);
        cmd.Parameters.AddWithValue("payableName", $"Payable {currency} {tenantId:N}"[..24]);
        cmd.Parameters.AddWithValue("revenueAcct", revenueAcct);
        cmd.Parameters.AddWithValue("revenueName", $"Rev {currency} {providerAccountId:N}"[..24]);
        cmd.Parameters.AddWithValue("entry", entryId);
        cmd.Parameters.AddWithValue("l1", Guid.NewGuid());
        cmd.Parameters.AddWithValue("l2", Guid.NewGuid());
        cmd.Parameters.AddWithValue("l3", Guid.NewGuid());
        cmd.Parameters.AddWithValue("now", paidAt);
        await cmd.ExecuteNonQueryAsync();
    }
}
