using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Modules.Payments.Infrastructure;
using AlphaZero.Modules.Payments.Infrastructure.Persistence;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Migrations;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using MassTransit;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Payments.Tests.Integration;

public sealed class NonProviderReconciliationAndSummaryTests : IAsyncLifetime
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
            await using var connection = await OpenAsync();
            await ExecuteAsync(connection, "DROP SCHEMA IF EXISTS \"Payments\" CASCADE;");
        }

        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
    }

    public async Task DisposeAsync()
    {
        if (_postgres is not null)
            await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task All_five_non_provider_checks_persist_runs_emit_findings_and_populate_summary()
    {
        var now = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        var providerAccountId = Guid.NewGuid();
        var routeId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var actorId = Guid.NewGuid();

        var sellableMismatchPlanId = Guid.NewGuid();
        var sellableMismatchProductId = Guid.NewGuid();
        var matchingPlanId = Guid.NewGuid();
        var matchingProductId = Guid.NewGuid();
        var unmirroredPlanId = Guid.NewGuid();
        var priceId = Guid.NewGuid();

        var providerAssetAccountId = Guid.NewGuid();
        var payableAccountId = Guid.NewGuid();
        var revenueAccountId = Guid.NewGuid();
        var unappliedAccountId = Guid.NewGuid();

        var staleSessionId = Guid.NewGuid();
        var missingExtSessionId = Guid.NewGuid();
        var freshSessionId = Guid.NewGuid();

        var captureTxId = Guid.NewGuid();
        var unappliedTxId = Guid.NewGuid();
        var negativeCaseId = Guid.NewGuid();
        var unappliedCaseId = Guid.NewGuid();
        var unappliedEntryId = Guid.NewGuid();
        var negativeEntryId = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();
        var purchaseSessionId = Guid.NewGuid();

        await using (var conn = await OpenAsync())
        {
            await ExecuteAsync(conn, """
                INSERT INTO "Payments"."ProviderAccounts"
                    ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
                VALUES
                    (@provider,'stripe','Test','acct_nonprov','Active','kv/stripe','kv/hook',@now);

                INSERT INTO "Payments"."ProviderCurrencyRoutes"
                    ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
                VALUES
                    (@route,@provider,'USD','USD','Adaptive',true,14,0.10,120,false);

                INSERT INTO "Payments"."Products"
                    ("Id","TenantId","ItemType","ItemId","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt")
                VALUES
                    (@prodMatch,@tenant,'CoursePlan',@planMatch,@courseMatch,@arnMatch,'Matching Plan','Available',2,@now),
                    (@prodMismatch,@tenant,'CoursePlan',@planMismatch,@courseMismatch,@arnMismatch,'Mismatch Plan','Available',1,@now);

                INSERT INTO "Payments"."Prices"
                    ("Id","TenantId","ProductId","Currency","Amount","IsActive","CreatedByUserId","CreatedAt")
                VALUES
                    (@price,@tenant,@prodMatch,'USD',100.00,true,@actor,@now);

                INSERT INTO "Payments"."CheckoutSessions"
                    ("Id","TenantId","UserId","ProductId","PriceId","ProviderCurrencyRouteId","ExternalCheckoutId","Status","CreatedAt")
                VALUES
                    (@staleSess,@tenant,@user1,@prodMatch,@price,@route,'cs_stale','Pending',@staleTime),
                    (@missingExtSess,@tenant,@user2,@prodMatch,@price,@route,NULL,'Pending',@missingExtTime),
                    (@freshSess,@tenant,@user3,@prodMatch,@price,@route,'cs_fresh','Pending',@freshTime);

                INSERT INTO "Payments"."LedgerAccounts"
                    ("Id","Name","Role","Type","Currency","TenantId","ProviderAccountId","IsActive","CreatedAt")
                VALUES
                    (@assetAcct,'Stripe USD Asset','ProviderAsset','Asset','USD',NULL,@provider,true,@now),
                    (@payableAcct,'Tenant Payable USD','AcademyPayable','Liability','USD',@tenant,@provider,true,@now),
                    (@revenueAcct,'Platform Revenue USD','PlatformRevenue','Income','USD',NULL,@provider,true,@now),
                    (@unappliedAcct,'Unapplied Funds USD','UnappliedFunds','Liability','USD',NULL,@provider,true,@now);

                INSERT INTO "Payments"."ProviderTransactions"
                    ("Id","ProviderAccountId","ExternalTransactionId","Type","Direction","Amount","Currency","FeeAmount","OccurredAt","RecordedAt")
                VALUES
                    (@captureTx,@provider,'tx_missing_entry','Capture','Incoming',100.00,'USD',0.00,@now,@now),
                    (@unappliedTx,@provider,'tx_unapplied_old','Capture','Incoming',40.00,'USD',0.00,@oldTime,@oldTime);

                INSERT INTO "Payments"."PaymentReviewCases"
                    ("Id","TenantId","ProviderAccountId","ProviderTransactionId","Amount","Currency","Type","Status","OpenedByUserId","EvidenceReference","CreatedAt")
                VALUES
                    (@unappliedCase,NULL,@provider,@unappliedTx,40.00,'USD','UnappliedReturn','Open',@actor,'evidence://unapplied',@oldTime);

                INSERT INTO "Payments"."PaymentReviewCases"
                    ("Id","TenantId","ProviderAccountId","Amount","Currency","Type","Status","OpenedByUserId","EvidenceReference","AdjustmentLines","CreatedAt")
                VALUES
                    (@negCase,@tenant,@provider,25.00,'USD','ManualCorrection','Open',@actor,'evidence://neg','[{"accountId":"00000000-0000-0000-0000-000000000001","direction":"Debit","amount":25.00},{"accountId":"00000000-0000-0000-0000-000000000002","direction":"Credit","amount":25.00}]'::jsonb,@now);

                -- Balanced UnappliedReceipt entry (matches tx_unapplied_old)
                INSERT INTO "Payments"."LedgerEntries"
                    ("Id","PostedAt","EffectiveAt","Type","TenantId","ProviderAccountId","ProviderTransactionId","Description")
                VALUES
                    (@unappliedEntry,@oldTime,@oldTime,'UnappliedReceipt',NULL,@provider,@unappliedTx,'Unmatched receipt');

                INSERT INTO "Payments"."LedgerLines"
                    ("Id","EntryId","AccountId","Direction","Amount","Currency","TenantId")
                VALUES
                    (@ul1,@unappliedEntry,@assetAcct,'Debit',40.00,'USD',NULL),
                    (@ul2,@unappliedEntry,@unappliedAcct,'Credit',40.00,'USD',NULL);

                -- ManualAdjustment creating negative AcademyPayable (-25.00 USD)
                INSERT INTO "Payments"."LedgerEntries"
                    ("Id","PostedAt","EffectiveAt","Type","TenantId","ProviderAccountId","PaymentReviewCaseId","CreatedByUserId","Description")
                VALUES
                    (@negEntry,@now,@now,'ManualAdjustment',@tenant,@provider,@negCase,@actor,'Clawback test');

                INSERT INTO "Payments"."LedgerLines"
                    ("Id","EntryId","AccountId","Direction","Amount","Currency","TenantId")
                VALUES
                    (@nl1,@negEntry,@payableAcct,'Debit',25.00,'USD',@tenant),
                    (@nl2,@negEntry,@revenueAcct,'Credit',25.00,'USD',@tenant);
                """,
                ("provider", providerAccountId),
                ("route", routeId),
                ("tenant", tenantId),
                ("user1", userId),
                ("user2", Guid.NewGuid()),
                ("user3", Guid.NewGuid()),
                ("actor", actorId),
                ("now", now),
                ("oldTime", now.AddHours(-72)),
                ("staleTime", now.AddHours(-30)),
                ("missingExtTime", now.AddMinutes(-20)),
                ("freshTime", now.AddMinutes(-5)),
                ("prodMatch", matchingProductId),
                ("planMatch", matchingPlanId),
                ("courseMatch", Guid.NewGuid()),
                ("arnMatch", $"arn:az:courses:{tenantId}:course:{Guid.NewGuid()}/plan/{matchingPlanId}"),
                ("prodMismatch", sellableMismatchProductId),
                ("planMismatch", sellableMismatchPlanId),
                ("courseMismatch", Guid.NewGuid()),
                ("arnMismatch", $"arn:az:courses:{tenantId}:course:{Guid.NewGuid()}/plan/{sellableMismatchPlanId}"),
                ("price", priceId),
                ("staleSess", staleSessionId),
                ("missingExtSess", missingExtSessionId),
                ("freshSess", freshSessionId),
                ("assetAcct", providerAssetAccountId),
                ("payableAcct", payableAccountId),
                ("revenueAcct", revenueAccountId),
                ("unappliedAcct", unappliedAccountId),
                ("captureTx", captureTxId),
                ("unappliedTx", unappliedTxId),
                ("unappliedCase", unappliedCaseId),
                ("negCase", negativeCaseId),
                ("unappliedEntry", unappliedEntryId),
                ("negEntry", negativeEntryId),
                ("ul1", Guid.NewGuid()),
                ("ul2", Guid.NewGuid()),
                ("nl1", Guid.NewGuid()),
                ("nl2", Guid.NewGuid()));
        }

        var sourceSnapshots = new[]
        {
            new SourceCoursePlanSnapshot(
                tenantId,
                Guid.NewGuid(),
                matchingPlanId,
                await ReadArnAsync(matchingProductId),
                "Available",
                2),
            new SourceCoursePlanSnapshot(
                tenantId,
                Guid.NewGuid(),
                sellableMismatchPlanId,
                await ReadArnAsync(sellableMismatchProductId),
                "Unavailable",
                3),
            new SourceCoursePlanSnapshot(
                tenantId,
                Guid.NewGuid(),
                unmirroredPlanId,
                $"arn:az:courses:{tenantId}:course:{Guid.NewGuid()}/plan/{unmirroredPlanId}",
                "Available",
                1)
        };

        await using var services = BuildServices(new FixedClock(now), sourceSnapshots);

        // 1. LedgerInternal -> flags captureTx missing its LedgerEntry
        var ledgerRun = await SendAsync(services, new RunNonProviderReconciliation(
            ReconciliationRunKind.LedgerInternal, "test", providerAccountId));
        ledgerRun.IsError.Should().BeFalse();
        ledgerRun.Value.Status.Should().Be(nameof(ReconciliationRunStatus.Completed));
        var ledgerFindings = await SendAsync(services, new ListReconciliationFindings(RunId: ledgerRun.Value.Id));
        ledgerFindings.Value.Items.Should().Contain(f =>
            f.Kind == "MissingLedgerEntryForTransaction"
            && f.Severity == nameof(ReconciliationFindingSeverity.Critical)
            && f.AggregateId == captureTxId);

        // 2. MirrorVsCourses -> flags SellableMirrorUnavailableInSource (Critical) & SourcePlanNotMirrored (Info)
        var mirrorRun = await SendAsync(services, new RunNonProviderReconciliation(
            ReconciliationRunKind.MirrorVsCourses, "test"));
        mirrorRun.IsError.Should().BeFalse();
        var mirrorFindings = await SendAsync(services, new ListReconciliationFindings(RunId: mirrorRun.Value.Id));
        mirrorFindings.Value.Items.Should().Contain(f =>
            f.Kind == "SellableMirrorUnavailableInSource"
            && f.Severity == nameof(ReconciliationFindingSeverity.Critical)
            && f.AggregateId == sellableMismatchProductId);
        mirrorFindings.Value.Items.Should().Contain(f =>
            f.Kind == "SourcePlanNotMirrored"
            && f.Severity == nameof(ReconciliationFindingSeverity.Info)
            && f.AggregateId == unmirroredPlanId);

        // 3. StaleSessions -> flags stale & missing external id sessions, ignores fresh
        var staleRun = await SendAsync(services, new RunNonProviderReconciliation(
            ReconciliationRunKind.StaleSessions, "test", providerAccountId));
        staleRun.IsError.Should().BeFalse();
        var staleFindings = await SendAsync(services, new ListReconciliationFindings(RunId: staleRun.Value.Id));
        staleFindings.Value.Items.Should().Contain(f =>
            f.Kind == "StalePendingCheckoutSession" && f.AggregateId == staleSessionId);
        staleFindings.Value.Items.Should().Contain(f =>
            f.Kind == "StaleCheckoutSessionMissingExternalId" && f.AggregateId == missingExtSessionId);
        staleFindings.Value.Items.Should().NotContain(f => f.AggregateId == freshSessionId);

        // 4. UnappliedReceipts -> flags aging movement + aging case; no balance mismatch
        var unappliedRun = await SendAsync(services, new RunNonProviderReconciliation(
            ReconciliationRunKind.UnappliedReceipts, "test", providerAccountId));
        unappliedRun.IsError.Should().BeFalse();
        var unappliedFindings = await SendAsync(services, new ListReconciliationFindings(RunId: unappliedRun.Value.Id));
        unappliedFindings.Value.Items.Should().Contain(f =>
            f.Kind == "AgingUnappliedMovement" && f.AggregateId == unappliedTxId);
        unappliedFindings.Value.Items.Should().Contain(f =>
            f.Kind == "AgingUnappliedReviewCase" && f.AggregateId == unappliedCaseId);
        unappliedFindings.Value.Items.Should().NotContain(f => f.Kind == "UnappliedFundsBalanceMismatch");

        // 5. NegativePayables -> flags AcademyPayable < 0 as Critical
        var negRun = await SendAsync(services, new RunNonProviderReconciliation(
            ReconciliationRunKind.NegativePayables, "test", providerAccountId));
        negRun.IsError.Should().BeFalse();
        var negFindings = await SendAsync(services, new ListReconciliationFindings(RunId: negRun.Value.Id));
        negFindings.Value.Items.Should().ContainSingle(f =>
            f.Kind == "NegativePayable"
            && f.Severity == nameof(ReconciliationFindingSeverity.Critical)
            && f.AggregateId == payableAccountId);

        // 6. Summary returns all kinds, watermarks, ages, and open finding counts
        var summary = await SendAsync(services, new GetReconciliationSummary());
        summary.IsError.Should().BeFalse();
        summary.Value.Kinds.Select(k => k.Kind).Should().Contain(Enum.GetNames<ReconciliationRunKind>());
        summary.Value.Kinds.Should().Contain(k =>
            k.Kind == nameof(ReconciliationRunKind.LedgerInternal)
            && k.LastRunStatus == nameof(ReconciliationRunStatus.Completed)
            && k.SyncedUntilUtc == now
            && k.LastRunAgeSeconds == 0);
        summary.Value.OpenFindingsTotal.Should().Be(8);
        summary.Value.OpenFindingsBySeverity["Critical"].Should().Be(3);
        summary.Value.OpenFindingsBySeverity["Warning"].Should().Be(4);
        summary.Value.OpenFindingsBySeverity["Info"].Should().Be(1);
        summary.Value.OpenFindingsByKind["NegativePayable"].Should().Be(1);
        summary.Value.OpenFindingsByKind["SellableMirrorUnavailableInSource"].Should().Be(1);
    }

    private async Task<string> ReadArnAsync(Guid productId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """SELECT "TargetResourceArn" FROM "Payments"."Products" WHERE "Id" = @id;""", conn);
        cmd.Parameters.AddWithValue("id", productId);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    private ServiceProvider BuildServices(IClock clock, IReadOnlyList<SourceCoursePlanSnapshot> sourceSnapshots)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Database"] = ConnectionString
            })
            .Build();

        services.AddLogging();
        services.AddDbContext<AppDbContext>(options => options.UseNpgsql(ConnectionString));
        services.AddPaymentsPrivateInfrastructure(config);
        services.RemoveAll<IClock>();
        services.AddSingleton(clock);
        services.RemoveAll<ICourseCatalogSnapshotProvider>();
        services.AddSingleton<ICourseCatalogSnapshotProvider>(new StubCourseCatalogSnapshotProvider(sourceSnapshots));
        services.AddMassTransit(x => x.UsingInMemory());
        return services.BuildServiceProvider();
    }

    private static async Task<T> SendAsync<T>(ServiceProvider services, IRequest<T> request)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISender>().Send(request);
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static PostgreSqlContainer? BuildContainerIfNeeded() =>
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PAYMENTS_TEST_CONNECTION_STRING"))
            ? new PostgreSqlBuilder()
                .WithImage("postgres:16.1-alpine3.19")
                .WithDatabase("payments_nonprovider_recon_test")
                .WithUsername("postgres")
                .WithPassword("postgres")
                .Build()
            : null;

    private sealed class FixedClock(DateTime utcNow) : IClock
    {
        public DateTime Now => utcNow;
    }

    private sealed class StubCourseCatalogSnapshotProvider(IReadOnlyList<SourceCoursePlanSnapshot> items)
        : ICourseCatalogSnapshotProvider
    {
        public Task<ErrorOr<IReadOnlyList<SourceCoursePlanSnapshot>>> GetCoursePlanSnapshotsAsync(
            IReadOnlyCollection<Guid>? tenantIds,
            IReadOnlyCollection<Guid>? coursePlanIds,
            CancellationToken cancellationToken) =>
            Task.FromResult(ErrorOrFactory.From(items));
    }
}
