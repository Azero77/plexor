using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Modules.Payments.Application.Ledger;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Application.Settlements;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Infrastructure;
using AlphaZero.Modules.Payments.Infrastructure.Persistence;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Migrations;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using MassTransit;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Payments.Tests.Integration.Abstractions;
using Testcontainers.PostgreSql;
using Xunit;

namespace Payments.Tests.Integration;

[Collection("PaymentsApi")]
public sealed class SettlementHttpEndToEndTests(PaymentsApiFactory factory)
{
    private readonly string _connectionString = factory.DbConnectionString;

    [Fact]
    public async Task Bank_settlement_maker_checker_workflow_works_end_to_end_over_http()
    {
        var maker = Guid.NewGuid();
        var checker = Guid.NewGuid();
        var thirdUser = Guid.NewGuid();

        using var makerClient = CreateClient(maker);
        using var checkerClient = CreateClient(checker);
        using var thirdClient = CreateClient(thirdUser);

        var seed = await SettlementTestSeed.SeedBankScenarioAsync(_connectionString);

        // Open settlement review for $90.00 (capture $100 - 10% commission, aged past dispute hold)
        var openRes = await makerClient.PostAsJsonAsync("/payments/settlements/review-cases", new
        {
            tenantId = seed.TenantId,
            providerAccountId = seed.ProviderAccountId,
            payableAccountId = seed.PayableAccountId,
            sourceAccountId = seed.BankAccountId,
            destinationSnapshot = """{"iban":"DE89370400440532013000"}""",
            amount = 90.00m,
            currency = "USD",
            evidenceReference = "EVID-BANK-OPEN-1"
        });
        openRes.StatusCode.Should().Be(HttpStatusCode.Created, await openRes.Content.ReadAsStringAsync());
        var opened = await openRes.Content.ReadFromJsonAsync<PaymentReviewCaseDto>();
        opened.Should().NotBeNull();
        opened!.Type.Should().Be("Settlement");
        opened.Status.Should().Be("Open");

        // Duplicate in-flight settlement case for the same payable is rejected
        var dupRes = await makerClient.PostAsJsonAsync("/payments/settlements/review-cases", new
        {
            tenantId = seed.TenantId,
            providerAccountId = seed.ProviderAccountId,
            payableAccountId = seed.PayableAccountId,
            sourceAccountId = seed.BankAccountId,
            destinationSnapshot = """{"iban":"DE89370400440532013000"}""",
            amount = 10.00m,
            currency = "USD",
            evidenceReference = "EVID-BANK-DUP"
        });
        dupRes.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // Same actor approve -> 403 Forbidden
        var selfApproveRes = await makerClient.PostAsJsonAsync($"/payments/review-cases/{opened.Id}/decide", new
        {
            approve = true
        });
        selfApproveRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Checker approves -> 200 OK with zero Ledger write
        var approveRes = await checkerClient.PostAsJsonAsync($"/payments/review-cases/{opened.Id}/decide", new
        {
            approve = true
        });
        approveRes.StatusCode.Should().Be(HttpStatusCode.OK, await approveRes.Content.ReadAsStringAsync());
        (await SettlementTestSeed.CountSettlementEntriesAsync(_connectionString, seed.TenantId)).Should().Be(0);

        // Revalidate before transfer -> IsValid = true
        var revalRes = await makerClient.PostAsync($"/payments/settlements/review-cases/{opened.Id}/revalidate", null);
        revalRes.StatusCode.Should().Be(HttpStatusCode.OK, await revalRes.Content.ReadAsStringAsync());
        var reval = await revalRes.Content.ReadFromJsonAsync<SettlementRevalidationDto>();
        reval.Should().NotBeNull();
        reval!.IsValid.Should().BeTrue();
        reval.Position!.SettleableBalance.Should().Be(90.00m);

        // Bank settlement with ProviderTransactionId -> 400 BadRequest
        var badBankRes = await makerClient.PostAsJsonAsync($"/payments/settlements/review-cases/{opened.Id}/record", new
        {
            providerTransactionId = Guid.NewGuid(),
            externalReference = "WIRE-BAD-1",
            evidenceReference = "EVID-WIRE-BAD-1"
        });
        badBankRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Checker trying to record -> 403 Forbidden
        var checkerRecordRes = await checkerClient.PostAsJsonAsync($"/payments/settlements/review-cases/{opened.Id}/record", new
        {
            externalReference = "WIRE-CHECKER-1",
            evidenceReference = "EVID-WIRE-CHECKER-1"
        });
        checkerRecordRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Third user trying to record -> 403 Forbidden
        var thirdRecordRes = await thirdClient.PostAsJsonAsync($"/payments/settlements/review-cases/{opened.Id}/record", new
        {
            externalReference = "WIRE-THIRD-1",
            evidenceReference = "EVID-WIRE-THIRD-1"
        });
        thirdRecordRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Maker records Bank settlement -> 201 Created
        var recordRes = await makerClient.PostAsJsonAsync($"/payments/settlements/review-cases/{opened.Id}/record", new
        {
            externalReference = "WIRE-OK-1",
            evidenceReference = "EVID-WIRE-OK-1",
            notes = "Bank wire confirmed"
        });
        recordRes.StatusCode.Should().Be(HttpStatusCode.Created, await recordRes.Content.ReadAsStringAsync());
        var recorded = await recordRes.Content.ReadFromJsonAsync<SettlementDto>();
        recorded.Should().NotBeNull();
        recorded!.Amount.Should().Be(90.00m);
        recorded.ProviderTransactionId.Should().BeNull();
        recorded.LedgerEntryId.Should().NotBeNull();
        recorded.IsStaleSettlement.Should().BeFalse();
        recorded.StaleSettlementFindingId.Should().BeNull();

        (await SettlementTestSeed.CountSettlementEntriesAsync(_connectionString, seed.TenantId)).Should().Be(1);
        (await SettlementTestSeed.GetPayableBalanceAsync(_connectionString, seed.PayableAccountId)).Should().Be(0m);
    }

    private HttpClient CreateClient(Guid userId)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString("D"));
        client.DefaultRequestHeaders.Add("X-Test-Auth-Method", "Principal");
        return client;
    }
}

public sealed class SettlementWorkflowTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer? _postgres = BuildContainerIfNeeded();
    private string ConnectionString => Environment.GetEnvironmentVariable("PAYMENTS_TEST_CONNECTION_STRING")
                                       ?? _postgres!.GetConnectionString();

    public async Task InitializeAsync()
    {
        if (_postgres is not null)
            await _postgres.StartAsync();
        else
        {
            await using var conn = new NpgsqlConnection(ConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP SCHEMA IF EXISTS \"Payments\" CASCADE;";
            await cmd.ExecuteNonQueryAsync();
        }

        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
    }

    public async Task DisposeAsync()
    {
        if (_postgres is not null) await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task ShamCash_uncovered_capture_hold_vs_48h_sla_block_and_revalidate_work_correctly()
    {
        var now = TruncateToMicroseconds(DateTime.UtcNow);
        var seed = await SettlementTestSeed.SeedShamCashScenarioAsync(ConnectionString, now.AddHours(-12), now);
        var maker = Guid.NewGuid();
        var checker = Guid.NewGuid();

        await using var sp = BuildServices(ConnectionString);

        // Reconciled capture ($90) is settleable; uncovered capture ($90) is held 100%.
        // Trying to open & approve $100 should fail approval.
        var tooLarge = await SendAsync(sp, new OpenSettlementReview(
            seed.TenantId, seed.ProviderAccountId, seed.PayableAccountId, seed.ProviderAssetAccountId,
            """{"wallet":"SY-ACADEMY-1"}""", 100.00m, "USD", maker, null, "EVID-SC-1"));
        tooLarge.IsError.Should().BeFalse();

        var rejectTooLarge = await SendAsync(sp, new DecidePaymentReview(tooLarge.Value.Id, true, checker));
        rejectTooLarge.IsError.Should().BeTrue();
        rejectTooLarge.FirstError.Code.Should().Be("Settlement.InsufficientSettleableBalance");

        // Reject the oversized case so we can open a valid $90 case.
        (await SendAsync(sp, new DecidePaymentReview(tooLarge.Value.Id, false, checker, "Too large"))).IsError.Should().BeFalse();

        var validCase = await SendAsync(sp, new OpenSettlementReview(
            seed.TenantId, seed.ProviderAccountId, seed.PayableAccountId, seed.ProviderAssetAccountId,
            """{"wallet":"SY-ACADEMY-1"}""", 90.00m, "USD", maker, null, "EVID-SC-2"));
        validCase.IsError.Should().BeFalse();

        (await SendAsync(sp, new DecidePaymentReview(validCase.Value.Id, true, checker))).IsError.Should().BeFalse();

        var freshReval = await SendAsync(sp, new RevalidateSettlementIntent(validCase.Value.Id));
        freshReval.IsError.Should().BeFalse();
        freshReval.Value.IsValid.Should().BeTrue();
        freshReval.Value.Position!.UncoveredCaptureHoldAmount.Should().Be(90.00m);
        freshReval.Value.Position.SettleableBalance.Should().Be(90.00m);

        // Simulate daily reconciliation aging beyond 48h -> revalidate blocks with DailyReconciliationStale.
        await SettlementTestSeed.SetLastSyncedUntilAsync(ConnectionString, seed.ProviderAccountId, now.AddHours(-50));
        var staleReval = await SendAsync(sp, new RevalidateSettlementIntent(validCase.Value.Id));
        staleReval.IsError.Should().BeFalse();
        staleReval.Value.IsValid.Should().BeFalse();
        staleReval.Value.BlockedReason.Should().Be("DailyReconciliationStale");
        staleReval.Value.Position!.SettleableBalance.Should().Be(0m);
    }

    [Fact]
    public async Task Wallet_tx_race_allows_only_one_settlement_to_link_outgoing_provider_transaction()
    {
        var now = TruncateToMicroseconds(DateTime.UtcNow);
        var seedA = await SettlementTestSeed.SeedShamCashScenarioAsync(ConnectionString, now.AddHours(-6), now, sharedProviderAccount: null);
        var seedB = await SettlementTestSeed.SeedShamCashSecondTenantAsync(ConnectionString, seedA.ProviderAccountId, seedA.ProviderAssetAccountId, now);
        var outgoingTxId = await SettlementTestSeed.InsertOutgoingPayoutTxAsync(ConnectionString, seedA.ProviderAccountId, 90.00m, "USD", now);

        var maker = Guid.NewGuid();
        var checker = Guid.NewGuid();

        await using var sp = BuildServices(ConnectionString);

        var caseA = await SendAsync(sp, new OpenSettlementReview(
            seedA.TenantId, seedA.ProviderAccountId, seedA.PayableAccountId, seedA.ProviderAssetAccountId,
            """{"wallet":"SY-A"}""", 90.00m, "USD", maker, null, "EVID-RACE-A"));
        var caseB = await SendAsync(sp, new OpenSettlementReview(
            seedB.TenantId, seedA.ProviderAccountId, seedB.PayableAccountId, seedA.ProviderAssetAccountId,
            """{"wallet":"SY-B"}""", 90.00m, "USD", maker, null, "EVID-RACE-B"));
        caseA.IsError.Should().BeFalse();
        caseB.IsError.Should().BeFalse();

        (await SendAsync(sp, new DecidePaymentReview(caseA.Value.Id, true, checker))).IsError.Should().BeFalse();
        (await SendAsync(sp, new DecidePaymentReview(caseB.Value.Id, true, checker))).IsError.Should().BeFalse();

        // Race both RecordSettlement calls concurrently with the exact same outgoing ProviderTransactionId.
        var results = await Task.WhenAll(
            Task.Run(() => SendAsync(sp, new RecordSettlement(caseA.Value.Id, maker, outgoingTxId, "TX-RACE-1", "EVID-1"))),
            Task.Run(() => SendAsync(sp, new RecordSettlement(caseB.Value.Id, maker, outgoingTxId, "TX-RACE-2", "EVID-2"))));

        results.Count(r => !r.IsError).Should().Be(1);
        results.Count(r => r.IsError).Should().Be(1);
        results.Single(r => r.IsError).FirstError.Code.Should().Be("Settlement.ProviderTransactionAlreadyLinked");
    }

    [Fact]
    public async Task Post_approval_stale_settlement_still_books_confirmed_cash_and_emits_critical_finding()
    {
        var seed = await SettlementTestSeed.SeedBankScenarioAsync(ConnectionString);
        var maker = Guid.NewGuid();
        var checker = Guid.NewGuid();

        await using var sp = BuildServices(ConnectionString);

        var opened = await SendAsync(sp, new OpenSettlementReview(
            seed.TenantId, seed.ProviderAccountId, seed.PayableAccountId, seed.BankAccountId,
            """{"iban":"DE001"}""", 90.00m, "USD", maker, null, "EVID-STALE-1"));
        opened.IsError.Should().BeFalse();

        (await SendAsync(sp, new DecidePaymentReview(opened.Value.Id, true, checker))).IsError.Should().BeFalse();

        // After approval, a $50.00 succeeded refund reduces the payable balance to $45.00 (40? 90 - 45 = 45).
        await SettlementTestSeed.InsertPostApprovalRefundAsync(
            ConnectionString, seed.TenantId, seed.ProviderAccountId, seed.PurchaseId,
            seed.PayableAccountId, seed.ProviderAssetAccountId, 50.00m, "USD");

        // Revalidate reports stale.
        var reval = await SendAsync(sp, new RevalidateSettlementIntent(opened.Value.Id));
        reval.IsError.Should().BeFalse();
        reval.Value.IsValid.Should().BeFalse();
        reval.Value.BlockedReason.Should().Be("InsufficientSettleableBalance");

        // Confirmed wire already left -> still books once (allowing negative payable) + Critical StaleSettlement finding.
        var recorded = await SendAsync(sp, new RecordSettlement(
            opened.Value.Id, maker, null, "WIRE-STALE-1", "EVID-WIRE-STALE-1", "Wire left before clawback"));
        recorded.IsError.Should().BeFalse();
        recorded.Value.IsStaleSettlement.Should().BeTrue();
        recorded.Value.StaleSettlementFindingId.Should().NotBeNull();

        (await SettlementTestSeed.GetPayableBalanceAsync(ConnectionString, seed.PayableAccountId)).Should().Be(-45.00m);

        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM "Payments"."ReconciliationFindings"
            WHERE "Id" = @id AND "Severity" = 'Critical' AND "Kind" = 'StaleSettlement' AND "ResolvedAt" IS NULL;
            """;
        cmd.Parameters.AddWithValue("id", recorded.Value.StaleSettlementFindingId!.Value);
        ((long)(await cmd.ExecuteScalarAsync())!).Should().Be(1);
    }

    private static DateTime TruncateToMicroseconds(DateTime dt)
    {
        var utc = dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
        return new DateTime(utc.Ticks - (utc.Ticks % 10), DateTimeKind.Utc);
    }

    private ServiceProvider BuildServices(string connectionString)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:alphazerodb"] = connectionString,
                ["DatabaseSettings:ConnectionString"] = connectionString,
                ["Payments:Settlement:DailyReconciliationStalenessHours"] = "48"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(config);
        services.AddDbContext<AppDbContext>(opts => opts.UseNpgsql(connectionString));
        services.AddPaymentsPrivateInfrastructure(config);
        services.AddSingleton<IClock, Clock>();
        services.AddMassTransit(x => x.UsingInMemory());
        return services.BuildServiceProvider();
    }

    private static async Task<ErrorOr<TResponse>> SendAsync<TResponse>(ServiceProvider sp, IRequest<ErrorOr<TResponse>> request)
    {
        await using var scope = sp.CreateAsyncScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        return await sender.Send(request);
    }

    private static PostgreSqlContainer? BuildContainerIfNeeded() =>
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PAYMENTS_TEST_CONNECTION_STRING"))
            ? new PostgreSqlBuilder()
                .WithImage("postgres:16.1-alpine3.19")
                .WithDatabase("alphazero_settlements_test")
                .WithUsername("postgres")
                .WithPassword("postgres")
                .Build()
            : null;
}

internal sealed record SeededSettlementScenario(
    Guid TenantId,
    Guid ProviderAccountId,
    Guid PayableAccountId,
    Guid BankAccountId,
    Guid ProviderAssetAccountId,
    Guid PurchaseId);

internal static class SettlementTestSeed
{
    public static async Task<SeededSettlementScenario> SeedBankScenarioAsync(string connectionString)
    {
        var now = TruncateToMicroseconds(DateTime.UtcNow);
        var tenantId = Guid.NewGuid();
        var providerAccountId = Guid.NewGuid();
        var routeId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var priceId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var payableAccountId = Guid.NewGuid();
        var revenueAccountId = Guid.NewGuid();
        var providerAssetAccountId = Guid.NewGuid();
        var bankAccountId = Guid.NewGuid();
        var entryId = Guid.NewGuid();
        var paidAt = now.AddDays(-100);

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO "Payments"."ProviderAccounts" ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
            VALUES (@pa,'stripe','Test',@extPa,'Active','kv/stripe','kv/hook',@now);
            INSERT INTO "Payments"."ProviderCurrencyRoutes" ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
            VALUES (@route,@pa,'USD','USD','Adaptive',true,7,0.20,90,false);
            INSERT INTO "Payments"."LedgerAccounts" ("Id","TenantId","ProviderAccountId","Role","Type","Currency","Name","IsActive","CreatedAt")
            VALUES
              (@payable,@tenant,@pa,'AcademyPayable','Liability','USD','Academy Payable USD',true,@now),
              (@revenue,NULL,@pa,'PlatformRevenue','Income','USD','Platform Revenue USD',true,@now),
              (@asset,NULL,@pa,'ProviderAsset','Asset','USD','Provider Asset USD',true,@now)
            ON CONFLICT DO NOTHING;
            INSERT INTO "Payments"."LedgerAccounts" ("Id","TenantId","ProviderAccountId","Role","Type","Currency","Name","IsActive","CreatedAt")
            VALUES (@bank,NULL,NULL,'Bank','Asset','USD','Platform Bank USD',true,@now)
            ON CONFLICT DO NOTHING;
            INSERT INTO "Payments"."Products" ("Id","TenantId","ItemId","ItemType","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt","UpdatedAt")
            VALUES (@prod,@tenant,@item,'CoursePlan',@parent,'arn:az:course:1','Course 1','Available',1,@now,@now);
            INSERT INTO "Payments"."Prices" ("Id","TenantId","ProductId","Amount","Currency","IsActive","CreatedByUserId","CreatedAt")
            VALUES (@price,@tenant,@prod,100.00,'USD',true,@item,@now);
            INSERT INTO "Payments"."CheckoutSessions" ("Id","TenantId","UserId","ProductId","PriceId","ProviderCurrencyRouteId","Status","CreatedAt")
            VALUES (@session,@tenant,@user,@prod,@price,@route,'Pending',@paidAt);
            UPDATE "Payments"."CheckoutSessions" SET "Status" = 'Completed', "CompletedAt" = @paidAt WHERE "Id" = @session;
            INSERT INTO "Payments"."ProviderTransactions" ("Id","ProviderAccountId","ExternalTransactionId","Type","Direction","Amount","FeeAmount","Currency","OccurredAt")
            VALUES (@tx,@pa,@extTx,'Capture','Incoming',100.00,0.00,'USD',@paidAt);
            INSERT INTO "Payments"."Purchases" ("Id","TenantId","UserId","ProductId","PriceId","CheckoutSessionId","ProviderAccountId","ProviderTransactionId","ItemTitle","PresentmentAmount","PresentmentCurrency","SettlementAmount","SettlementCurrency","ProviderFee","CommissionShare","ExternalPaymentId","Status","PaidAt")
            VALUES (@purchase,@tenant,@user,@prod,@price,@session,@pa,@tx,'Course 1',100.00,'USD',100.00,'USD',0.00,0.10,@extTx,'Paid',@paidAt);
            """;
        cmd.Parameters.AddWithValue("pa", providerAccountId);
        cmd.Parameters.AddWithValue("extPa", $"acct_{providerAccountId:N}");
        cmd.Parameters.AddWithValue("route", routeId);
        cmd.Parameters.AddWithValue("payable", payableAccountId);
        cmd.Parameters.AddWithValue("revenue", revenueAccountId);
        cmd.Parameters.AddWithValue("asset", providerAssetAccountId);
        cmd.Parameters.AddWithValue("bank", bankAccountId);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("prod", productId);
        cmd.Parameters.AddWithValue("item", Guid.NewGuid());
        cmd.Parameters.AddWithValue("parent", Guid.NewGuid());
        cmd.Parameters.AddWithValue("price", priceId);
        cmd.Parameters.AddWithValue("session", sessionId);
        cmd.Parameters.AddWithValue("user", Guid.NewGuid());
        cmd.Parameters.AddWithValue("tx", txId);
        cmd.Parameters.AddWithValue("extTx", $"ch_{txId:N}");
        cmd.Parameters.AddWithValue("purchase", purchaseId);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("paidAt", paidAt);
        await cmd.ExecuteNonQueryAsync();

        var actualBankId = await GetBankAccountIdAsync(conn, "USD");
        await PostCaptureAsync(conn, entryId, tenantId, providerAccountId, txId, purchaseId, paidAt, assetAccountId: providerAssetAccountId, payableAccountId, revenueAccountId, 100.00m, 90.00m, 10.00m, "USD");

        return new SeededSettlementScenario(tenantId, providerAccountId, payableAccountId, actualBankId, providerAssetAccountId, purchaseId);
    }

    public static async Task<SeededSettlementScenario> SeedShamCashScenarioAsync(
        string connectionString,
        DateTime syncedUntilUtc,
        DateTime nowUtc,
        object? sharedProviderAccount = null)
    {
        var tenantId = Guid.NewGuid();
        var providerAccountId = Guid.NewGuid();
        var routeId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var priceId = Guid.NewGuid();
        var session1 = Guid.NewGuid();
        var session2 = Guid.NewGuid();
        var purchase1 = Guid.NewGuid();
        var purchase2 = Guid.NewGuid();
        var tx1 = Guid.NewGuid();
        var tx2 = Guid.NewGuid();
        var payableAccountId = Guid.NewGuid();
        var revenueAccountId = Guid.NewGuid();
        var providerAssetAccountId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var paid1 = nowUtc.AddDays(-60); // Reconciled & past dispute hold
        var paid2 = nowUtc.AddHours(-1); // Uncovered (after syncedUntilUtc)

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO "Payments"."ProviderAccounts" ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
            VALUES (@pa,'sham-cash','Test',@extPa,'Active','kv/sc','kv/sc-hook',@now);
            INSERT INTO "Payments"."ProviderCurrencyRoutes" ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
            VALUES (@route,@pa,'USD','USD','Exact',true,7,0.20,30,true);
            INSERT INTO "Payments"."LedgerAccounts" ("Id","TenantId","ProviderAccountId","Role","Type","Currency","Name","IsActive","CreatedAt")
            VALUES
              (@payable,@tenant,@pa,'AcademyPayable','Liability','USD','SC Academy Payable USD',true,@now),
              (@revenue,NULL,@pa,'PlatformRevenue','Income','USD','SC Platform Revenue USD',true,@now),
              (@asset,NULL,@pa,'ProviderAsset','Asset','USD','SC Provider Asset USD',true,@now);
            INSERT INTO "Payments"."Products" ("Id","TenantId","ItemId","ItemType","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt","UpdatedAt")
            VALUES (@prod,@tenant,@item,'CoursePlan',@parent,'arn:az:course:sc','SC Course','Available',1,@now,@now);
            INSERT INTO "Payments"."Prices" ("Id","TenantId","ProductId","Amount","Currency","IsActive","CreatedByUserId","CreatedAt")
            VALUES (@price,@tenant,@prod,100.00,'USD',true,@item,@now);
            INSERT INTO "Payments"."CheckoutSessions" ("Id","TenantId","UserId","ProductId","PriceId","ProviderCurrencyRouteId","Status","CreatedAt")
            VALUES
              (@s1,@tenant,@u1,@prod,@price,@route,'Pending',@paid1),
              (@s2,@tenant,@u2,@prod,@price,@route,'Pending',@paid2);
            UPDATE "Payments"."CheckoutSessions" SET "Status" = 'Completed', "CompletedAt" = @paid1 WHERE "Id" = @s1;
            UPDATE "Payments"."CheckoutSessions" SET "Status" = 'Completed', "CompletedAt" = @paid2 WHERE "Id" = @s2;
            INSERT INTO "Payments"."ProviderTransactions" ("Id","ProviderAccountId","ExternalTransactionId","Type","Direction","Amount","FeeAmount","Currency","OccurredAt")
            VALUES
              (@tx1,@pa,@etx1,'Capture','Incoming',100.00,0.00,'USD',@paid1),
              (@tx2,@pa,@etx2,'Capture','Incoming',100.00,0.00,'USD',@paid2);
            INSERT INTO "Payments"."Purchases" ("Id","TenantId","UserId","ProductId","PriceId","CheckoutSessionId","ProviderAccountId","ProviderTransactionId","ItemTitle","PresentmentAmount","PresentmentCurrency","SettlementAmount","SettlementCurrency","ProviderFee","CommissionShare","ExternalPaymentId","Status","PaidAt")
            VALUES
              (@p1,@tenant,@u1,@prod,@price,@s1,@pa,@tx1,'SC Course',100.00,'USD',100.00,'USD',0.00,0.10,@etx1,'Paid',@paid1),
              (@p2,@tenant,@u2,@prod,@price,@s2,@pa,@tx2,'SC Course',100.00,'USD',100.00,'USD',0.00,0.10,@etx2,'Paid',@paid2);
            INSERT INTO "Payments"."ReconciliationRuns" ("Id","ProviderAccountId","Kind","StartedAt","FinishedAt","Status","Counts","TriggeredBy")
            VALUES (@run,@pa,'LedgerVsProvider',@now,@now,'Completed',jsonb_build_object('syncedUntil', @syncedStr),'Test');
            """;
        cmd.Parameters.AddWithValue("pa", providerAccountId);
        cmd.Parameters.AddWithValue("extPa", $"sc_{providerAccountId:N}");
        cmd.Parameters.AddWithValue("route", routeId);
        cmd.Parameters.AddWithValue("payable", payableAccountId);
        cmd.Parameters.AddWithValue("revenue", revenueAccountId);
        cmd.Parameters.AddWithValue("asset", providerAssetAccountId);
        cmd.Parameters.AddWithValue("tenant", tenantId);
        cmd.Parameters.AddWithValue("prod", productId);
        cmd.Parameters.AddWithValue("item", Guid.NewGuid());
        cmd.Parameters.AddWithValue("parent", Guid.NewGuid());
        cmd.Parameters.AddWithValue("price", priceId);
        cmd.Parameters.AddWithValue("s1", session1);
        cmd.Parameters.AddWithValue("s2", session2);
        cmd.Parameters.AddWithValue("u1", Guid.NewGuid());
        cmd.Parameters.AddWithValue("u2", Guid.NewGuid());
        cmd.Parameters.AddWithValue("tx1", tx1);
        cmd.Parameters.AddWithValue("tx2", tx2);
        cmd.Parameters.AddWithValue("etx1", $"sc_tx_{tx1:N}");
        cmd.Parameters.AddWithValue("etx2", $"sc_tx_{tx2:N}");
        cmd.Parameters.AddWithValue("p1", purchase1);
        cmd.Parameters.AddWithValue("p2", purchase2);
        cmd.Parameters.AddWithValue("run", runId);
        cmd.Parameters.AddWithValue("syncedStr", syncedUntilUtc.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("now", nowUtc);
        cmd.Parameters.AddWithValue("paid1", paid1);
        cmd.Parameters.AddWithValue("paid2", paid2);
        await cmd.ExecuteNonQueryAsync();

        await PostCaptureAsync(conn, Guid.NewGuid(), tenantId, providerAccountId, tx1, purchase1, paid1, providerAssetAccountId, payableAccountId, revenueAccountId, 100.00m, 90.00m, 10.00m, "USD");
        await PostCaptureAsync(conn, Guid.NewGuid(), tenantId, providerAccountId, tx2, purchase2, paid2, providerAssetAccountId, payableAccountId, revenueAccountId, 100.00m, 90.00m, 10.00m, "USD");

        return new SeededSettlementScenario(tenantId, providerAccountId, payableAccountId, Guid.Empty, providerAssetAccountId, purchase1);
    }

    public static async Task<SeededSettlementScenario> SeedShamCashSecondTenantAsync(
        string connectionString,
        Guid providerAccountId,
        Guid providerAssetAccountId,
        DateTime nowUtc)
    {
        var tenantId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var priceId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var payableAccountId = Guid.NewGuid();
        var paidAt = nowUtc.AddDays(-60);

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT "Id" FROM "Payments"."ProviderCurrencyRoutes" WHERE "ProviderAccountId" = @pa AND "SettlementCurrency" = 'USD' LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("pa", providerAccountId);
        var routeId = (Guid)(await cmd.ExecuteScalarAsync())!;

        await using var revCmd = conn.CreateCommand();
        revCmd.CommandText = """SELECT "Id" FROM "Payments"."LedgerAccounts" WHERE "ProviderAccountId" = @pa AND "Role" = 'PlatformRevenue' AND "Currency" = 'USD' AND "TenantId" IS NULL LIMIT 1;""";
        revCmd.Parameters.AddWithValue("pa", providerAccountId);
        var revenueAccountId = (Guid)(await revCmd.ExecuteScalarAsync())!;

        await using var insert = conn.CreateCommand();
        insert.CommandText = """
            INSERT INTO "Payments"."LedgerAccounts" ("Id","TenantId","ProviderAccountId","Role","Type","Currency","Name","IsActive","CreatedAt")
            VALUES (@payable,@tenant,@pa,'AcademyPayable','Liability','USD','SC2 Academy Payable USD',true,@now);
            INSERT INTO "Payments"."Products" ("Id","TenantId","ItemId","ItemType","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt","UpdatedAt")
            VALUES (@prod,@tenant,@item,'CoursePlan',@parent,'arn:az:course:sc2','SC Course 2','Available',1,@now,@now);
            INSERT INTO "Payments"."Prices" ("Id","TenantId","ProductId","Amount","Currency","IsActive","CreatedByUserId","CreatedAt")
            VALUES (@price,@tenant,@prod,100.00,'USD',true,@item,@now);
            INSERT INTO "Payments"."CheckoutSessions" ("Id","TenantId","UserId","ProductId","PriceId","ProviderCurrencyRouteId","Status","CreatedAt")
            VALUES (@session,@tenant,@user,@prod,@price,@route,'Pending',@paidAt);
            UPDATE "Payments"."CheckoutSessions" SET "Status" = 'Completed', "CompletedAt" = @paidAt WHERE "Id" = @session;
            INSERT INTO "Payments"."ProviderTransactions" ("Id","ProviderAccountId","ExternalTransactionId","Type","Direction","Amount","FeeAmount","Currency","OccurredAt")
            VALUES (@tx,@pa,@etx,'Capture','Incoming',100.00,0.00,'USD',@paidAt);
            INSERT INTO "Payments"."Purchases" ("Id","TenantId","UserId","ProductId","PriceId","CheckoutSessionId","ProviderAccountId","ProviderTransactionId","ItemTitle","PresentmentAmount","PresentmentCurrency","SettlementAmount","SettlementCurrency","ProviderFee","CommissionShare","ExternalPaymentId","Status","PaidAt")
            VALUES (@purchase,@tenant,@user,@prod,@price,@session,@pa,@tx,'SC Course 2',100.00,'USD',100.00,'USD',0.00,0.10,@etx,'Paid',@paidAt);
            """;
        insert.Parameters.AddWithValue("pa", providerAccountId);
        insert.Parameters.AddWithValue("route", routeId);
        insert.Parameters.AddWithValue("payable", payableAccountId);
        insert.Parameters.AddWithValue("tenant", tenantId);
        insert.Parameters.AddWithValue("prod", productId);
        insert.Parameters.AddWithValue("item", Guid.NewGuid());
        insert.Parameters.AddWithValue("parent", Guid.NewGuid());
        insert.Parameters.AddWithValue("price", priceId);
        insert.Parameters.AddWithValue("session", sessionId);
        insert.Parameters.AddWithValue("user", Guid.NewGuid());
        insert.Parameters.AddWithValue("tx", txId);
        insert.Parameters.AddWithValue("etx", $"sc_tx_{txId:N}");
        insert.Parameters.AddWithValue("purchase", purchaseId);
        insert.Parameters.AddWithValue("now", nowUtc);
        insert.Parameters.AddWithValue("paidAt", paidAt);
        await insert.ExecuteNonQueryAsync();

        await PostCaptureAsync(conn, Guid.NewGuid(), tenantId, providerAccountId, txId, purchaseId, paidAt, providerAssetAccountId, payableAccountId, revenueAccountId, 100.00m, 90.00m, 10.00m, "USD");

        return new SeededSettlementScenario(tenantId, providerAccountId, payableAccountId, Guid.Empty, providerAssetAccountId, purchaseId);
    }

    public static async Task<Guid> InsertOutgoingPayoutTxAsync(
        string connectionString,
        Guid providerAccountId,
        decimal amount,
        string currency,
        DateTime occurredAtUtc)
    {
        var txId = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO "Payments"."ProviderTransactions" ("Id","ProviderAccountId","ExternalTransactionId","Type","Direction","Amount","FeeAmount","Currency","OccurredAt")
            VALUES (@tx,@pa,@etx,'Transfer','Outgoing',@amount,0.00,@currency,@now);
            """;
        cmd.Parameters.AddWithValue("tx", txId);
        cmd.Parameters.AddWithValue("pa", providerAccountId);
        cmd.Parameters.AddWithValue("etx", $"out_{txId:N}");
        cmd.Parameters.AddWithValue("amount", amount);
        cmd.Parameters.AddWithValue("currency", currency);
        cmd.Parameters.AddWithValue("now", occurredAtUtc);
        await cmd.ExecuteNonQueryAsync();
        return txId;
    }

    public static async Task SetLastSyncedUntilAsync(string connectionString, Guid providerAccountId, DateTime syncedUntilUtc)
    {
        var finishedAt = TruncateToMicroseconds(DateTime.UtcNow).AddMinutes(1);
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO "Payments"."ReconciliationRuns" ("Id","ProviderAccountId","Kind","StartedAt","FinishedAt","Status","Counts","TriggeredBy")
            VALUES (@run,@pa,'LedgerVsProvider',@finishedAt,@finishedAt,'Completed',jsonb_build_object('syncedUntil', @syncedStr),'Test');
            """;
        cmd.Parameters.AddWithValue("run", Guid.NewGuid());
        cmd.Parameters.AddWithValue("pa", providerAccountId);
        cmd.Parameters.AddWithValue("finishedAt", finishedAt);
        cmd.Parameters.AddWithValue("syncedStr", syncedUntilUtc.ToUniversalTime().ToString("O"));
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task InsertPostApprovalRefundAsync(
        string connectionString,
        Guid tenantId,
        Guid providerAccountId,
        Guid purchaseId,
        Guid payableAccountId,
        Guid providerAssetAccountId,
        decimal grossRefund,
        string currency)
    {
        var revenueAccountId = await GetAccountIdAsync(connectionString, tenantId, providerAccountId, "PlatformRevenue", currency);
        var now = TruncateToMicroseconds(DateTime.UtcNow);
        var refundId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var academyLeg = grossRefund * 0.90m;
        var commissionLeg = grossRefund * 0.10m;

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO "Payments"."ProviderTransactions" ("Id","ProviderAccountId","ExternalTransactionId","Type","Direction","Amount","FeeAmount","Currency","OccurredAt")
                VALUES (@tx,@pa,@etx,'Refund','Outgoing',@gross,0.00,@currency,@now);
                INSERT INTO "Payments"."Refunds" ("Id","PurchaseId","TenantId","ProviderAccountId","ProviderTransactionId","Source","RequestedByUserId","Amount","Currency","ReasonCode","RevokeAccess","Status","CreatedAt")
                VALUES (@refund,@purchase,@tenant,@pa,@tx,'Provider',NULL,@gross,@currency,'RequestedByCustomer',false,'Pending',@now);
                UPDATE "Payments"."Refunds"
                SET "Status" = 'Succeeded', "ExternalRefundId" = @etx, "CompletedAt" = @now
                WHERE "Id" = @refund;
                """;
            cmd.Parameters.AddWithValue("tx", txId);
            cmd.Parameters.AddWithValue("pa", providerAccountId);
            cmd.Parameters.AddWithValue("etx", $"re_{txId:N}");
            cmd.Parameters.AddWithValue("gross", grossRefund);
            cmd.Parameters.AddWithValue("currency", currency);
            cmd.Parameters.AddWithValue("refund", refundId);
            cmd.Parameters.AddWithValue("purchase", purchaseId);
            cmd.Parameters.AddWithValue("tenant", tenantId);
            cmd.Parameters.AddWithValue("actor", Guid.NewGuid());
            cmd.Parameters.AddWithValue("now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        var payload = JsonSerializer.Serialize(new
        {
            entry = new
            {
                id = Guid.NewGuid(),
                type = "RefundReversal",
                tenantId,
                providerAccountId,
                providerTransactionId = txId,
                purchaseId,
                refundId,
                effectiveAt = now,
                description = "Post-approval refund reversal"
            },
            lines = new[]
            {
                new { id = Guid.NewGuid(), accountId = payableAccountId, direction = "Debit", amount = academyLeg, currency, tenantId },
                new { id = Guid.NewGuid(), accountId = revenueAccountId, direction = "Debit", amount = commissionLeg, currency, tenantId },
                new { id = Guid.NewGuid(), accountId = providerAssetAccountId, direction = "Credit", amount = grossRefund, currency, tenantId }
            }
        });

        await using (var post = conn.CreateCommand())
        {
            post.Transaction = tx;
            post.CommandText = """SELECT "Payments".post_ledger_entry(@p::jsonb);""";
            post.Parameters.AddWithValue("p", payload);
            await post.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
    }

    private static DateTime TruncateToMicroseconds(DateTime dt)
    {
        var utc = dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
        return new DateTime(utc.Ticks - (utc.Ticks % 10), DateTimeKind.Utc);
    }

    public static async Task<long> CountSettlementEntriesAsync(string connectionString, Guid tenantId)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """SELECT COUNT(*) FROM "Payments"."LedgerEntries" WHERE "TenantId" = @t AND "Type" = 'Settlement';""";
        cmd.Parameters.AddWithValue("t", tenantId);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    public static async Task<decimal> GetPayableBalanceAsync(string connectionString, Guid payableAccountId)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(SUM(CASE WHEN "Direction" = 'Credit' THEN "Amount" ELSE -"Amount" END), 0)
            FROM "Payments"."LedgerLines"
            WHERE "AccountId" = @a;
            """;
        cmd.Parameters.AddWithValue("a", payableAccountId);
        return (decimal)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task PostCaptureAsync(
        NpgsqlConnection conn,
        Guid entryId,
        Guid tenantId,
        Guid providerAccountId,
        Guid txId,
        Guid purchaseId,
        DateTime effectiveAt,
        Guid assetAccountId,
        Guid payableAccountId,
        Guid revenueAccountId,
        decimal gross,
        decimal academy,
        decimal commission,
        string currency)
    {
        var payload = JsonSerializer.Serialize(new
        {
            entry = new
            {
                id = entryId,
                type = "Capture",
                tenantId,
                providerAccountId,
                providerTransactionId = txId,
                purchaseId,
                effectiveAt,
                description = "Purchase capture"
            },
            lines = new[]
            {
                new { id = Guid.NewGuid(), accountId = assetAccountId, direction = "Debit", amount = gross, currency, tenantId },
                new { id = Guid.NewGuid(), accountId = payableAccountId, direction = "Credit", amount = academy, currency, tenantId },
                new { id = Guid.NewGuid(), accountId = revenueAccountId, direction = "Credit", amount = commission, currency, tenantId }
            }
        });
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """SELECT "Payments".post_ledger_entry(@p::jsonb);""";
        cmd.Parameters.AddWithValue("p", payload);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<Guid> GetBankAccountIdAsync(NpgsqlConnection conn, string currency)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """SELECT "Id" FROM "Payments"."LedgerAccounts" WHERE "Role" = 'Bank' AND "Currency" = @c AND "TenantId" IS NULL AND "ProviderAccountId" IS NULL LIMIT 1;""";
        cmd.Parameters.AddWithValue("c", currency);
        return (Guid)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<Guid> GetAccountIdAsync(string connectionString, Guid tenantId, Guid providerAccountId, string role, string currency)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """SELECT "Id" FROM "Payments"."LedgerAccounts" WHERE "ProviderAccountId" = @p AND "Role" = @r AND "Currency" = @c AND "TenantId" IS NULL LIMIT 1;""";
        cmd.Parameters.AddWithValue("p", providerAccountId);
        cmd.Parameters.AddWithValue("r", role);
        cmd.Parameters.AddWithValue("c", currency);
        return (Guid)(await cmd.ExecuteScalarAsync())!;
    }
}
