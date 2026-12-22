using System.Diagnostics;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Modules.Payments.Infrastructure;
using AlphaZero.Modules.Payments.Infrastructure.Persistence;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Migrations;
using AlphaZero.Shared.Domain;
using FluentAssertions;
using MassTransit;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Payments.Tests.Integration;

/// <summary>
/// Automated PITR/backup restore rehearsal test:
/// pg_dump source DB -> pg_restore into fresh target DB -> LedgerInternal reconciliation pass
/// + WebhookEventPayloads manifest verification.
/// </summary>
public sealed class PaymentsRestoreRehearsalTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _sourcePg = new PostgreSqlBuilder()
        .WithImage("postgres:16.1-alpine3.19")
        .WithDatabase("payments_source")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private readonly PostgreSqlContainer _targetPg = new PostgreSqlBuilder()
        .WithImage("postgres:16.1-alpine3.19")
        .WithDatabase("payments_restored")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_sourcePg.StartAsync(), _targetPg.StartAsync());
        await PaymentsSqlMigrationRunner.ApplyAsync(_sourcePg.GetConnectionString());
    }

    public async Task DisposeAsync()
    {
        await Task.WhenAll(_sourcePg.DisposeAsync().AsTask(), _targetPg.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task PgDump_and_restore_preserves_LedgerInternal_pass_and_WebhookEventPayloads_manifest()
    {
        var archivedEventId = Guid.NewGuid();
        var hotEventId = Guid.NewGuid();
        var rawHash = new string('a', 64);
        var contentHash = new string('b', 64);
        const string objectKey = "payments/webhooks/sham-cash/2026/11/01/archived-test.json";

        await SeedSourceDatabaseAsync(archivedEventId, hotEventId, rawHash, contentHash, objectKey);

        // Run pg_dump / pg_restore inside the matching PostgreSQL container version to avoid
        // host-client (e.g., PG17 `SET transaction_timeout = 0`) vs PG16 server incompatibility.
        const string containerDumpPath = "/tmp/payments-restore-rehearsal.dump";
        var dumpExec = await _sourcePg.ExecAsync([
            "pg_dump", "--format=custom", "--no-owner", "--no-privileges",
            "--username=postgres", "--dbname=payments_source",
            $"--file={containerDumpPath}"
        ]);
        dumpExec.ExitCode.Should().Be(0, $"pg_dump failed: {dumpExec.Stderr}");

        var dumpBytes = await _sourcePg.ReadFileAsync(containerDumpPath);
        await _targetPg.CopyAsync(dumpBytes, containerDumpPath);

        var restoreExec = await _targetPg.ExecAsync([
            "pg_restore", "--no-owner", "--no-privileges",
            "--username=postgres", "--dbname=payments_restored",
            containerDumpPath
        ]);
        restoreExec.ExitCode.Should().Be(0, $"pg_restore failed: {restoreExec.Stderr}");

        // Verify LedgerInternal reconciliation passes with 0 findings on the RESTORED database
        await using var services = BuildServices(_targetPg.GetConnectionString());
        using (var scope = services.CreateScope())
        {
            var sender = scope.ServiceProvider.GetRequiredService<ISender>();
            var reconResult = await sender.Send(new RunNonProviderReconciliation(
                ReconciliationRunKind.LedgerInternal,
                "RestoreRehearsalTest"));

            reconResult.IsError.Should().BeFalse();
            reconResult.Value.Status.Should().Be("Completed");
            reconResult.Value.FindingsCount.Should().Be(0);
        }

        // Verify WebhookEventPayloads manifest rows on the RESTORED database
        await using var conn = new NpgsqlConnection(_targetPg.GetConnectionString());
        await conn.OpenAsync();

        await using (var archivedCmd = new NpgsqlCommand("""
            SELECT "ArchiveState", "Payload", "ArchiveObjectKey", "ContentHash", "RawContentHash", "ArchivedAt"
            FROM "Payments"."WebhookEventPayloads"
            WHERE "EventId" = @eventId;
            """, conn))
        {
            archivedCmd.Parameters.AddWithValue("eventId", archivedEventId);
            await using var reader = await archivedCmd.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetString(0).Should().Be("Archived");
            reader.IsDBNull(1).Should().BeTrue();
            reader.GetString(2).Should().Be(objectKey);
            reader.GetString(3).Should().Be(contentHash);
            reader.GetString(4).Should().Be(rawHash);
            reader.IsDBNull(5).Should().BeFalse();
        }

        await using (var hotCmd = new NpgsqlCommand("""
            SELECT "ArchiveState", "Payload"::text
            FROM "Payments"."WebhookEventPayloads"
            WHERE "EventId" = @eventId;
            """, conn))
        {
            hotCmd.Parameters.AddWithValue("eventId", hotEventId);
            await using var reader = await hotCmd.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetString(0).Should().Be("Hot");
            reader.GetString(1).Should().Contain("restore-hot");
        }
    }

    private async Task SeedSourceDatabaseAsync(
        Guid archivedEventId,
        Guid hotEventId,
        string rawHash,
        string contentHash,
        string objectKey)
    {
        await using var conn = new NpgsqlConnection(_sourcePg.GetConnectionString());
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var providerAccountId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var routeId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var priceId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var ptxId = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var feeId = Guid.NewGuid();
        var revId = Guid.NewGuid();
        var payableId = Guid.NewGuid();
        var entryId = Guid.NewGuid();

        await using (var setupCmd = new NpgsqlCommand("""
            INSERT INTO "Payments"."ProviderAccounts"
                ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
            VALUES
                (@acctId, 'sham-cash', 'Test', 'sc-restore', 'Active', 'sec/api', 'sec/wh', now() - interval '60 days');

            INSERT INTO "Payments"."ProviderCurrencyRoutes"
                ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
            VALUES
                (@routeId, @acctId, 'SYP', 'SYP', 'Exact', true, 0, 0, 0, false);

            INSERT INTO "Payments"."AcademyPaymentSettings"
                ("Id","TenantId","OnlineSellingEnabled","CommissionShare","RefundWindowDays","CreatedAt")
            VALUES
                (gen_random_uuid(), @tenantId, true, 0.20, 7, now() - interval '60 days');

            INSERT INTO "Payments"."Products"
                ("Id","TenantId","ItemType","ItemId","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt")
            VALUES
                (@prodId, @tenantId, 'CoursePlan', gen_random_uuid(), gen_random_uuid(), 'az:courses:' || @tenantId::text || ':plan/restore', 'Restore Course', 'Available', 1, now() - interval '60 days');

            INSERT INTO "Payments"."Prices"
                ("Id","TenantId","ProductId","Amount","Currency","IsActive","CreatedByUserId","CreatedAt")
            VALUES
                (@priceId, @tenantId, @prodId, 100.00, 'SYP', true, gen_random_uuid(), now() - interval '60 days');

            INSERT INTO "Payments"."LedgerAccounts"
                ("Id","Name","Role","Type","Currency","TenantId","ProviderAccountId","IsActive","CreatedAt")
            VALUES
                (@assetId, 'Asset', 'ProviderAsset', 'Asset', 'SYP', NULL, @acctId, true, now() - interval '60 days'),
                (@feeId, 'Fees', 'ProviderFees', 'Expense', 'SYP', NULL, @acctId, true, now() - interval '60 days'),
                (@revId, 'Rev', 'PlatformRevenue', 'Income', 'SYP', NULL, @acctId, true, now() - interval '60 days'),
                (@payableId, 'Payable', 'AcademyPayable', 'Liability', 'SYP', @tenantId, @acctId, true, now() - interval '60 days');

            INSERT INTO "Payments"."CheckoutSessions"
                ("Id","TenantId","UserId","ProductId","PriceId","ProviderCurrencyRouteId","ExternalCheckoutId","Status","CreatedAt")
            VALUES
                (@sessionId, @tenantId, @userId, @prodId, @priceId, @routeId, 'ext-restore-1', 'Pending', now() - interval '10 days');

            UPDATE "Payments"."CheckoutSessions"
            SET "Status" = 'Completed', "CompletedAt" = now() - interval '10 days'
            WHERE "Id" = @sessionId;

            INSERT INTO "Payments"."ProviderTransactions"
                ("Id","ProviderAccountId","ExternalTransactionId","ExternalPaymentId","Type","Direction","Amount","Currency","FeeAmount","OccurredAt","RecordedAt")
            VALUES
                (@ptxId, @acctId, 'tx-restore-1', 'ext-restore-1', 'Capture', 'Incoming', 100.00, 'SYP', 1.00, now() - interval '10 days', now() - interval '10 days');

            INSERT INTO "Payments"."Purchases"
                ("Id","TenantId","UserId","ProductId","PriceId","CheckoutSessionId","ProviderAccountId","ProviderTransactionId","ItemTitle","PresentmentAmount","PresentmentCurrency","SettlementAmount","SettlementCurrency","ProviderFee","CommissionShare","ExternalPaymentId","Status","PaidAt")
            VALUES
                (@purchaseId, @tenantId, @userId, @prodId, @priceId, @sessionId, @acctId, @ptxId, 'Restore Course', 100.00, 'SYP', 100.00, 'SYP', 1.00, 0.20, 'ext-restore-1', 'Paid', now() - interval '10 days');

            INSERT INTO "Payments"."LedgerEntries"
                ("Id","PostedAt","EffectiveAt","Type","TenantId","ProviderAccountId","ProviderTransactionId","PurchaseId")
            VALUES
                (@entryId, now() - interval '10 days', now() - interval '10 days', 'Capture', @tenantId, @acctId, @ptxId, @purchaseId);

            INSERT INTO "Payments"."LedgerLines" ("Id","EntryId","AccountId","Direction","Amount","Currency","TenantId")
            VALUES
                (gen_random_uuid(), @entryId, @assetId, 'Debit', 99.00, 'SYP', @tenantId),
                (gen_random_uuid(), @entryId, @feeId, 'Debit', 1.00, 'SYP', @tenantId),
                (gen_random_uuid(), @entryId, @revId, 'Credit', 20.00, 'SYP', @tenantId),
                (gen_random_uuid(), @entryId, @payableId, 'Credit', 80.00, 'SYP', @tenantId);

            INSERT INTO "Payments"."WebhookEvents"
                ("Id","ProviderName","ProviderAccountId","ExternalEventId","EventType","ExternalObjectId","SignatureVerified","Environment","Livemode","DeliveryCount","ReceivedAt","ProcessedAt","ProcessingOutcome")
            VALUES
                (@archId, 'sham-cash', @acctId, 'evt-restore-arch', 'transaction.incoming', 'tx-restore-1', true, 'Test', false, 1, now() - interval '45 days', now() - interval '45 days', 'Processed'),
                (@hotId, 'sham-cash', @acctId, 'evt-restore-hot', 'transaction.incoming', 'tx-restore-1', true, 'Test', false, 1, now() - interval '1 day', now() - interval '1 day', 'Processed');

            INSERT INTO "Payments"."WebhookEventPayloads"
                ("EventId","Payload","ArchiveState","ArchiveObjectKey","ContentHash","RawContentHash","ArchivedAt")
            VALUES
                (@archId, NULL, 'Archived', @objectKey, @contentHash, @rawHash, now() - interval '10 days'),
                (@hotId, '{"source":"restore-hot"}'::jsonb, 'Hot', NULL, NULL, NULL, NULL);
            """, conn, tx))
        {
            setupCmd.Parameters.AddWithValue("acctId", providerAccountId);
            setupCmd.Parameters.AddWithValue("tenantId", tenantId);
            setupCmd.Parameters.AddWithValue("routeId", routeId);
            setupCmd.Parameters.AddWithValue("prodId", productId);
            setupCmd.Parameters.AddWithValue("priceId", priceId);
            setupCmd.Parameters.AddWithValue("sessionId", sessionId);
            setupCmd.Parameters.AddWithValue("ptxId", ptxId);
            setupCmd.Parameters.AddWithValue("purchaseId", purchaseId);
            setupCmd.Parameters.AddWithValue("userId", userId);
            setupCmd.Parameters.AddWithValue("assetId", assetId);
            setupCmd.Parameters.AddWithValue("feeId", feeId);
            setupCmd.Parameters.AddWithValue("revId", revId);
            setupCmd.Parameters.AddWithValue("payableId", payableId);
            setupCmd.Parameters.AddWithValue("entryId", entryId);
            setupCmd.Parameters.AddWithValue("archId", archivedEventId);
            setupCmd.Parameters.AddWithValue("hotId", hotEventId);
            setupCmd.Parameters.AddWithValue("objectKey", objectKey);
            setupCmd.Parameters.AddWithValue("contentHash", contentHash);
            setupCmd.Parameters.AddWithValue("rawHash", rawHash);
            await setupCmd.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
    }

    private static string BuildPostgresUri(PostgreSqlContainer container)
    {
        var csb = new NpgsqlConnectionStringBuilder(container.GetConnectionString());
        return $"postgresql://{csb.Username}:{csb.Password}@{csb.Host}:{csb.Port}/{csb.Database}";
    }

    private static async Task RunProcessAsync(string fileName, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"{fileName} exited with code {process.ExitCode}.\nSTDOUT: {stdout}\nSTDERR: {stderr}");
        }
    }

    private static ServiceProvider BuildServices(string connectionString)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DatabaseSettings:ConnectionString"] = connectionString,
                ["DatabaseSettings:Host"] = "localhost",
                ["DatabaseSettings:Port"] = "5432",
                ["DatabaseSettings:Database"] = "payments_restored",
                ["DatabaseSettings:Username"] = "postgres",
                ["DatabaseSettings:Password"] = "postgres"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IClock, Clock>();
        services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));
        services.AddMassTransit(x =>
        {
            x.AddEntityFrameworkOutbox<AppDbContext>(o =>
            {
                o.UsePostgres(false);
                o.UseBusOutbox();
            });
            x.UsingInMemory((ctx, cfg) => cfg.ConfigureEndpoints(ctx));
        });
        services.AddPaymentsPrivateInfrastructure(configuration);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
