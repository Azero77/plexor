using System.Net;
using System.Net.Http.Json;
using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;
using FluentAssertions;
using Npgsql;
using Payments.Tests.Integration.Abstractions;
using Xunit;

namespace Payments.Tests.Integration;

[Collection("PaymentsApi")]
public sealed class ManualCorrectionIntegrationTests(PaymentsApiFactory factory) : IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        using var _ = factory.CreateClient();
        await ExecuteSqlAsync("""
            UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = false;
            UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = true WHERE "Name" = 'sham-cash';
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ManualCorrection_full_maker_checker_resolve_and_immutable_trigger_and_idempotent_replay()
    {
        var tenantId = Guid.NewGuid();
        var makerId = Guid.NewGuid();
        var checkerId = Guid.NewGuid();
        var resolverId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var now = TruncateToMicroseconds(DateTime.UtcNow);

        using var makerClient = CreateClient(makerId, tenantId, authMethod: "Principal");
        using var checkerClient = CreateClient(checkerId, tenantId, authMethod: "Principal");
        using var resolverClient = CreateClient(resolverId, tenantId, authMethod: "Principal");

        // 1. Provision ProviderAccount and USD route (creates structural LedgerAccounts)
        (await makerClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = accountId,
            providerName = "sham-cash",
            environment = "Test",
            externalAccountId = $"sc-mc-{accountId:N}",
            status = "Active",
            credentialSecretName = PaymentsApiFactory.ConfiguredShamCashSecretName,
            webhookSecretName = "shamcash/test/webhook-key"
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        (await makerClient.PostAsJsonAsync($"/payments/provider-accounts/{accountId}/routes", new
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

        // Seed an AcademyPayable account and reuse the seeded provider-neutral Bank account for USD
        var payableId = Guid.NewGuid();
        var revenueId = await ScalarSqlAsync<Guid>(
            """SELECT "Id" FROM "Payments"."LedgerAccounts" WHERE "ProviderAccountId" = @pa AND "Currency" = 'USD' AND "Role" = 'PlatformRevenue' AND "TenantId" IS NULL""",
            ("pa", accountId));
        var bankId = await ScalarSqlAsync<Guid>(
            """SELECT "Id" FROM "Payments"."LedgerAccounts" WHERE "ProviderAccountId" IS NULL AND "Currency" = 'USD' AND "Role" = 'Bank' LIMIT 1""");

        await ExecuteSqlAsync("""
            INSERT INTO "Payments"."LedgerAccounts" ("Id","Name","Role","Type","TenantId","ProviderAccountId","Currency","IsActive","CreatedAt")
            VALUES (@payable,'AcademyPayable USD','AcademyPayable','Liability',@tenant,@pa,'USD',true,@now);
            """,
            ("payable", payableId), ("tenant", tenantId), ("pa", accountId), ("now", now));

        // 2. Reject unbalanced lines
        var unbalancedRes = await makerClient.PostAsJsonAsync("/payments/review-cases", new
        {
            tenantId,
            type = "ManualCorrection",
            providerAccountId = accountId,
            amount = 12.50m,
            currency = "USD",
            evidenceReference = "ev-unbalanced",
            adjustmentLines = new[]
            {
                new { accountId = payableId, direction = "Debit", amount = 12.50m, currency = "USD" },
                new { accountId = revenueId, direction = "Credit", amount = 12.00m, currency = "USD" }
            }
        });
        unbalancedRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 3. Reject provider-neutral Bank account
        var bankRes = await makerClient.PostAsJsonAsync("/payments/review-cases", new
        {
            tenantId,
            type = "ManualCorrection",
            providerAccountId = accountId,
            amount = 12.50m,
            currency = "USD",
            evidenceReference = "ev-bank-rejected",
            adjustmentLines = new[]
            {
                new { accountId = bankId, direction = "Debit", amount = 12.50m, currency = "USD" },
                new { accountId = revenueId, direction = "Credit", amount = 12.50m, currency = "USD" }
            }
        });
        bankRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 4. Open valid ManualCorrection case
        var openRes = await makerClient.PostAsJsonAsync("/payments/review-cases", new
        {
            tenantId,
            type = "ManualCorrection",
            providerAccountId = accountId,
            amount = 12.50m,
            currency = "USD",
            evidenceReference = "ev-valid-mc",
            adjustmentLines = new[]
            {
                new { accountId = payableId, direction = "Debit", amount = 12.50m, currency = "USD" },
                new { accountId = revenueId, direction = "Credit", amount = 12.50m, currency = "USD" }
            }
        });
        openRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var opened = await openRes.Content.ReadFromJsonAsync<PaymentReviewCaseDto>();
        opened.Should().NotBeNull();
        opened!.Type.Should().Be("ManualCorrection");
        opened.Status.Should().Be("Open");
        opened.AdjustmentLines.Should().HaveCount(2);

        // 5. Same-actor approval rejected (403 Forbidden)
        var sameActorRes = await makerClient.PostAsJsonAsync($"/payments/review-cases/{opened.Id}/decide", new
        {
            approve = true,
            notes = "self-approve attempt"
        });
        sameActorRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 6. Checker approves -> zero Ledger write
        var approveRes = await checkerClient.PostAsJsonAsync($"/payments/review-cases/{opened.Id}/decide", new
        {
            approve = true
        });
        approveRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var approved = await approveRes.Content.ReadFromJsonAsync<PaymentReviewCaseDto>();
        approved!.Status.Should().Be("Approved");

        (await ScalarSqlAsync<long>(
            """SELECT count(*) FROM "Payments"."LedgerEntries" WHERE "PaymentReviewCaseId" = @cid""",
            ("cid", opened.Id))).Should().Be(0);

        // 7. PostgreSQL trigger denies mutating immutable AdjustmentLines
        await using (var conn = new NpgsqlConnection(factory.DbConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                UPDATE "Payments"."PaymentReviewCases"
                   SET "AdjustmentLines" = '[]'::jsonb
                 WHERE "Id" = @cid
                """, conn);
            cmd.Parameters.AddWithValue("cid", opened.Id);
            var ex = await FluentActions.Invoking(() => cmd.ExecuteNonQueryAsync())
                .Should().ThrowAsync<PostgresException>();
            ex.Which.SqlState.Should().Be("55000");
        }

        // 8. Resolve via POST /payments/reviews/{caseId}/resolve-adjustment
        var resolveRes = await resolverClient.PostAsJsonAsync($"/payments/reviews/{opened.Id}/resolve-adjustment", new
        {
            resolution = "Reclassify fee adjustment"
        });
        resolveRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var resolved = await resolveRes.Content.ReadFromJsonAsync<ResolveManualCorrectionResponse>();
        resolved.Should().NotBeNull();
        resolved!.CaseId.Should().Be(opened.Id);
        resolved.IsDuplicate.Should().BeFalse();

        // Verify LedgerEntry, LedgerLines, Case Status, and AuditLog
        (await ScalarSqlAsync<string>(
            """SELECT "Type" FROM "Payments"."LedgerEntries" WHERE "Id" = @eid""",
            ("eid", resolved.LedgerEntryId))).Should().Be("ManualAdjustment");
        (await ScalarSqlAsync<Guid>(
            """SELECT "CreatedByUserId" FROM "Payments"."LedgerEntries" WHERE "Id" = @eid""",
            ("eid", resolved.LedgerEntryId))).Should().Be(resolverId);
        (await ScalarSqlAsync<long>(
            """SELECT count(*) FROM "Payments"."LedgerLines" WHERE "EntryId" = @eid""",
            ("eid", resolved.LedgerEntryId))).Should().Be(2);
        (await ScalarSqlAsync<string>(
            """SELECT "Status" FROM "Payments"."PaymentReviewCases" WHERE "Id" = @cid""",
            ("cid", opened.Id))).Should().Be("Resolved");
        (await ScalarSqlAsync<long>(
            """SELECT count(*) FROM "Payments"."PaymentsAuditLogs" WHERE "AggregateId" = @cid AND "Action" = 'ManualCorrectionResolved'""",
            ("cid", opened.Id))).Should().Be(1);

        // 9. Idempotent replay returns same LedgerEntryId with IsDuplicate = true and no duplicate entry
        var replayRes = await resolverClient.PostAsJsonAsync($"/payments/reviews/{opened.Id}/resolve-adjustment", new
        {
            resolution = "Reclassify fee adjustment"
        });
        replayRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var replayed = await replayRes.Content.ReadFromJsonAsync<ResolveManualCorrectionResponse>();
        replayed!.IsDuplicate.Should().BeTrue();
        replayed.LedgerEntryId.Should().Be(resolved.LedgerEntryId);
        (await ScalarSqlAsync<long>(
            """SELECT count(*) FROM "Payments"."LedgerEntries" WHERE "PaymentReviewCaseId" = @cid""",
            ("cid", opened.Id))).Should().Be(1);
    }

    private HttpClient CreateClient(Guid userId, Guid tenantId, string authMethod)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", userId.ToString());
        client.DefaultRequestHeaders.Add("X-TenantId", tenantId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Auth-Method", authMethod);
        return client;
    }

    private async Task ExecuteSqlAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(factory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarSqlAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(factory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        var result = await cmd.ExecuteScalarAsync();
        return result is DBNull or null ? default! : (T)result;
    }

    private static DateTime TruncateToMicroseconds(DateTime value) =>
        value.AddTicks(-(value.Ticks % TimeSpan.TicksPerMicrosecond));
}
