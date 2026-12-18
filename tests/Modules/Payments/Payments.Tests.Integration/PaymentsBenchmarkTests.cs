using System.Diagnostics;
using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Purchases;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Providers;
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
using Xunit.Abstractions;

namespace Payments.Tests.Integration;

/// <summary>
/// database.md §16.6 30-day 10x data-shaped PostgreSQL benchmark gate (issue #80 AC3).
/// </summary>
[Trait("Category", "Benchmark")]
public sealed class PaymentsBenchmarkTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:16.1-alpine3.19")
        .WithDatabase("payments_benchmark_test")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private string ConnectionString => _postgres.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
    }

    public async Task DisposeAsync()
    {
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task Thirty_day_10x_data_shaped_benchmark_meets_section_16_6_p95_thresholds()
    {
        var seed = await Seed10xDatasetAsync();
        await using var services = BuildServices();

        const int warmupIterations = 5;
        const int measuredIterations = 30;

        // 1. Verified webhook ingest including event/payload/outbox commit (p95 <= 100 ms)
        var ingestSamples = new List<double>(measuredIterations);
        var expectedNewEvents = 0;
        for (var i = 0; i < warmupIterations + measuredIterations; i++)
        {
            var isDuplicate = i % 6 == 0;
            if (!isDuplicate) expectedNewEvents++;

            var externalEventId = isDuplicate
                ? seed.DuplicateWebhookExternalEventId
                : $"bench_evt_{i}_{Guid.NewGuid():N}";

            var verified = new VerifiedProviderWebhook(
                seed.HotProviderAccountId,
                externalEventId,
                "transaction.incoming",
                $"tx_{i}",
                ProviderEnvironment.Test,
                false);

            var sw = Stopwatch.StartNew();
            using (var scope = services.CreateScope())
            {
                var sender = scope.ServiceProvider.GetRequiredService<ISender>();
                var res = await sender.Send(new IngestVerifiedProviderWebhook(
                    Guid.CreateVersion7(),
                    "sham-cash",
                    verified,
                    seed.WidePayloadJson,
                    DateTime.UtcNow));
                res.IsError.Should().BeFalse();
            }
            sw.Stop();

            if (i >= warmupIterations)
                ingestSamples.Add(sw.Elapsed.TotalMilliseconds);
        }

        // Verify OutboxMessage rows were actually committed atomically for non-duplicate webhooks
        await using (var verifyConn = new NpgsqlConnection(ConnectionString))
        {
            await verifyConn.OpenAsync();
            await using var outboxCmd = new NpgsqlCommand(
                "SELECT COUNT(*) FROM \"Payments\".\"OutboxMessage\";", verifyConn);
            var outboxCount = (long)(await outboxCmd.ExecuteScalarAsync())!;
            outboxCount.Should().Be(expectedNewEvents);
        }

        // 2. Event claim/dedupe and stale-event re-drive query (p95 <= 250 ms)
        var redriveSamples = new List<double>(measuredIterations);
        for (var i = 0; i < warmupIterations + measuredIterations; i++)
        {
            var sw = Stopwatch.StartNew();
            using (var scope = services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var store = scope.ServiceProvider.GetRequiredService<IWebhookStore>();
                await using var tx = await db.Database.BeginTransactionAsync();
                var candidates = await store.FindRedriveCandidatesAsync(
                    DateTime.UtcNow.AddMinutes(-5),
                    limit: 50,
                    CancellationToken.None);
                if (candidates.Count > 0)
                    _ = await store.LockForProcessingAsync(candidates[0], CancellationToken.None);
                await tx.RollbackAsync();
            }
            sw.Stop();

            if (i >= warmupIterations)
                redriveSamples.Add(sw.Elapsed.TotalMilliseconds);
        }

        // 3. Provider movement dedupe under duplicate contention (p95 <= 150 ms)
        var dedupeSamples = new List<double>(measuredIterations);
        for (var i = 0; i < warmupIterations + measuredIterations; i++)
        {
            var extTxId = seed.HotExternalTransactionIds[i % seed.HotExternalTransactionIds.Length];
            var sw = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
            {
                using var scope = services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var repo = scope.ServiceProvider.GetRequiredService<IPurchaseCaptureRepository>();
                await using var tx = await db.Database.BeginTransactionAsync();
                await repo.LockMovementIdentityAsync(seed.HotProviderAccountId, extTxId, CancellationToken.None);
                var existing = await repo.FindMovementAsync(seed.HotProviderAccountId, extTxId, CancellationToken.None);
                existing.Should().NotBeNull();
                await tx.CommitAsync();
            }));
            sw.Stop();

            if (i >= warmupIterations)
                dedupeSamples.Add(sw.Elapsed.TotalMilliseconds);
        }

        // 4. Derived payable balance / Settleable Balance for hottest account (p95 <= 200 ms)
        var balanceSamples = new List<double>(measuredIterations);
        await using (var queryConn = new NpgsqlConnection(ConnectionString))
        {
            await queryConn.OpenAsync();
            for (var i = 0; i < warmupIterations + measuredIterations; i++)
            {
                var sw = Stopwatch.StartNew();
                await using var cmd = new NpgsqlCommand("""
                    WITH ledger_payable AS (
                        SELECT COALESCE(SUM(
                            CASE WHEN ll."Direction" = 'Credit' THEN ll."Amount" ELSE -ll."Amount" END
                        ), 0) AS balance_owed
                        FROM "Payments"."LedgerLines" ll
                        WHERE ll."AccountId" = @payableAccountId
                          AND ll."TenantId" = @tenantId
                    ),
                    pending_refunds AS (
                        SELECT COALESCE(SUM(r."Amount"), 0) AS pending_total
                        FROM "Payments"."Refunds" r
                        WHERE r."TenantId" = @tenantId
                          AND r."ProviderAccountId" = @providerAccountId
                          AND r."Currency" = 'SYP'
                          AND r."Status" = 'Pending'
                    ),
                    open_requests AS (
                        SELECT COALESCE(SUM(p."SettlementAmount"), 0) AS open_request_hold
                        FROM "Payments"."RefundRequests" rr
                        JOIN "Payments"."Purchases" p ON p."Id" = rr."PurchaseId"
                        WHERE rr."TenantId" = @tenantId
                          AND p."ProviderAccountId" = @providerAccountId
                          AND rr."Currency" = 'SYP'
                          AND rr."Status" = 'Requested'
                    )
                    SELECT lp.balance_owed - pr.pending_total - oq.open_request_hold AS settleable_balance
                    FROM ledger_payable lp, pending_refunds pr, open_requests oq;
                    """, queryConn);
                cmd.Parameters.AddWithValue("payableAccountId", seed.HotAcademyPayableAccountId);
                cmd.Parameters.AddWithValue("tenantId", seed.HotTenantId);
                cmd.Parameters.AddWithValue("providerAccountId", seed.HotProviderAccountId);
                var result = Convert.ToDecimal(await cmd.ExecuteScalarAsync());
                result.Should().BeGreaterThan(0m);
                sw.Stop();

                if (i >= warmupIterations)
                    balanceSamples.Add(sw.Elapsed.TotalMilliseconds);
            }

            await using var statsCmd = new NpgsqlCommand("""
                SELECT version(),
                       pg_total_relation_size('"Payments"."WebhookEvents"'),
                       pg_total_relation_size('"Payments"."WebhookEventPayloads"'),
                       pg_total_relation_size('"Payments"."ProviderTransactions"'),
                       pg_total_relation_size('"Payments"."Purchases"'),
                       pg_total_relation_size('"Payments"."LedgerLines"');
                """, queryConn);
            await using var reader = await statsCmd.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                output.WriteLine($"PostgreSQL: {reader.GetString(0)}");
                output.WriteLine(
                    $"Table+Index bytes: WebhookEvents={reader.GetInt64(1)}, WebhookEventPayloads={reader.GetInt64(2)}, ProviderTransactions={reader.GetInt64(3)}, Purchases={reader.GetInt64(4)}, LedgerLines={reader.GetInt64(5)}");
            }
        }

        var (ingestP50, ingestP95) = ComputePercentiles(ingestSamples);
        var (redriveP50, redriveP95) = ComputePercentiles(redriveSamples);
        var (dedupeP50, dedupeP95) = ComputePercentiles(dedupeSamples);
        var (balanceP50, balanceP95) = ComputePercentiles(balanceSamples);

        output.WriteLine($"Benchmark 10x Seed (N={measuredIterations}, warmup={warmupIterations}, 30d): WebhookEvents={seed.WebhookEventCount}, ProviderTransactions={seed.ProviderTransactionCount}, Purchases={seed.PurchaseCount}, LedgerLines={seed.LedgerLineCount}");
        output.WriteLine($"1. Verified webhook ingest+outbox: p50={ingestP50:F2} ms, p95={ingestP95:F2} ms (limit <= 100 ms)");
        output.WriteLine($"2. Stale-event re-drive query:     p50={redriveP50:F2} ms, p95={redriveP95:F2} ms (limit <= 250 ms)");
        output.WriteLine($"3. Movement dedupe contention:     p50={dedupeP50:F2} ms, p95={dedupeP95:F2} ms (limit <= 150 ms)");
        output.WriteLine($"4. Derived payable balance (hot):  p50={balanceP50:F2} ms, p95={balanceP95:F2} ms (limit <= 200 ms)");

        ingestP95.Should().BeLessThanOrEqualTo(100d, "database.md §16.6 verified webhook ingest p95 <= 100 ms");
        redriveP95.Should().BeLessThanOrEqualTo(250d, "database.md §16.6 stale-event re-drive p95 <= 250 ms");
        dedupeP95.Should().BeLessThanOrEqualTo(150d, "database.md §16.6 provider movement dedupe p95 <= 150 ms");
        balanceP95.Should().BeLessThanOrEqualTo(200d, "database.md §16.6 derived payable balance p95 <= 200 ms");
    }

    private static (double P50, double P95) ComputePercentiles(List<double> samples)
    {
        var sorted = samples.OrderBy(x => x).ToArray();
        var p50Index = (int)Math.Ceiling(0.50 * sorted.Length) - 1;
        var p95Index = (int)Math.Ceiling(0.95 * sorted.Length) - 1;
        return (sorted[Math.Max(0, p50Index)], sorted[Math.Max(0, p95Index)]);
    }

    private async Task<BenchmarkSeed> Seed10xDatasetAsync()
    {
        var hotProviderAccountId = Guid.NewGuid();
        var secondaryProviderAccountId = Guid.NewGuid();
        var hotTenantId = Guid.NewGuid();
        var hotRouteId = Guid.NewGuid();
        var hotProductId = Guid.NewGuid();
        var hotPriceId = Guid.NewGuid();
        var hotPayableAccountId = Guid.NewGuid();
        var providerAssetAccountId = Guid.NewGuid();
        var platformRevenueAccountId = Guid.NewGuid();
        var providerFeesAccountId = Guid.NewGuid();
        var duplicateExternalEventId = $"bench_dup_{Guid.NewGuid():N}";
        var widePayloadJson = JsonSerializer.Serialize(new
        {
            event_id = "wide-payload",
            event_type = "transaction.incoming",
            padding = new string('x', 1800)
        });

        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await using (var setupCmd = new NpgsqlCommand("""
            UPDATE "Payments"."PaymentProviders" SET "IsEnabled" = true WHERE "Name" = 'sham-cash';

            INSERT INTO "Payments"."ProviderAccounts"
                ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
            VALUES
                (@hotAcct, 'sham-cash', 'Test', 'sc-bench-hot', 'Active', 'shamcash/bench/api', 'shamcash/bench/wh', now() - interval '31 days'),
                (@secAcct, 'sham-cash', 'Test', 'sc-bench-sec', 'Active', 'shamcash/bench/api2', 'shamcash/bench/wh2', now() - interval '31 days');

            INSERT INTO "Payments"."ProviderCurrencyRoutes"
                ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
            VALUES
                (@hotRoute, @hotAcct, 'SYP', 'SYP', 'Exact', true, 0, 0, 0, false);

            INSERT INTO "Payments"."AcademyPaymentSettings"
                ("Id","TenantId","OnlineSellingEnabled","CommissionShare","RefundWindowDays","CreatedAt")
            VALUES
                (gen_random_uuid(), @hotTenant, true, 0.20, 7, now() - interval '31 days');

            INSERT INTO "Payments"."Products"
                ("Id","TenantId","ItemType","ItemId","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt")
            VALUES
                (@hotProd, @hotTenant, 'CoursePlan', gen_random_uuid(), gen_random_uuid(), 'az:courses:' || @hotTenant::text || ':plan/bench', 'Benchmark Course', 'Available', 1, now() - interval '31 days');

            INSERT INTO "Payments"."Prices"
                ("Id","TenantId","ProductId","Amount","Currency","IsActive","CreatedByUserId","CreatedAt")
            VALUES
                (@hotPrice, @hotTenant, @hotProd, 100.00, 'SYP', true, gen_random_uuid(), now() - interval '31 days');

            INSERT INTO "Payments"."LedgerAccounts"
                ("Id","Name","Role","Type","Currency","TenantId","ProviderAccountId","IsActive","CreatedAt")
            VALUES
                (@assetAcct, 'ShamCash Asset', 'ProviderAsset', 'Asset', 'SYP', NULL, @hotAcct, true, now() - interval '31 days'),
                (@revAcct, 'Platform Revenue', 'PlatformRevenue', 'Income', 'SYP', NULL, @hotAcct, true, now() - interval '31 days'),
                (@feeAcct, 'Provider Fees', 'ProviderFees', 'Expense', 'SYP', NULL, @hotAcct, true, now() - interval '31 days'),
                (@payableAcct, 'Hot Academy Payable', 'AcademyPayable', 'Liability', 'SYP', @hotTenant, @hotAcct, true, now() - interval '31 days');
            """, conn, tx))
        {
            setupCmd.Parameters.AddWithValue("hotAcct", hotProviderAccountId);
            setupCmd.Parameters.AddWithValue("secAcct", secondaryProviderAccountId);
            setupCmd.Parameters.AddWithValue("hotRoute", hotRouteId);
            setupCmd.Parameters.AddWithValue("hotTenant", hotTenantId);
            setupCmd.Parameters.AddWithValue("hotProd", hotProductId);
            setupCmd.Parameters.AddWithValue("hotPrice", hotPriceId);
            setupCmd.Parameters.AddWithValue("assetAcct", providerAssetAccountId);
            setupCmd.Parameters.AddWithValue("revAcct", platformRevenueAccountId);
            setupCmd.Parameters.AddWithValue("feeAcct", providerFeesAccountId);
            setupCmd.Parameters.AddWithValue("payableAcct", hotPayableAccountId);
            await setupCmd.ExecuteNonQueryAsync();
        }

        // Seed 15,000 WebhookEvents + WebhookEventPayloads (mix of Processed, Failed, and 200 stale NULL outcomes)
        await using (var whCmd = new NpgsqlCommand("""
            WITH gen AS (
                SELECT g,
                       gen_random_uuid() AS id,
                       CASE WHEN g = 1 THEN @dupEvt ELSE 'wh_seed_' || g::text END AS ext_id,
                       CASE
                           WHEN g <= 200 THEN NULL
                           WHEN g <= 400 THEN 'Failed'
                           ELSE 'Processed'
                       END AS outcome,
                       now() - ((g % 30) || ' days')::interval - interval '10 minutes' AS rec_at
                FROM generate_series(1, 15000) AS g
            ),
            ins_evt AS (
                INSERT INTO "Payments"."WebhookEvents"
                    ("Id","ProviderName","ProviderAccountId","ExternalEventId","EventType","ExternalObjectId","SignatureVerified","Environment","Livemode","DeliveryCount","ReceivedAt","ProcessedAt","ProcessingOutcome")
                SELECT id, 'sham-cash',
                       CASE WHEN g % 5 = 0 THEN @secAcct ELSE @hotAcct END,
                       ext_id, 'transaction.incoming', 'tx_' || g::text, true, 'Test', false, 1, rec_at,
                       CASE WHEN outcome IS NULL THEN NULL ELSE rec_at + interval '1 second' END,
                       outcome
                FROM gen
                RETURNING "Id"
            )
            INSERT INTO "Payments"."WebhookEventPayloads" ("EventId","Payload","ArchiveState")
            SELECT "Id", @widePayload::jsonb, 'Hot' FROM ins_evt;
            """, conn, tx))
        {
            whCmd.Parameters.AddWithValue("dupEvt", duplicateExternalEventId);
            whCmd.Parameters.AddWithValue("hotAcct", hotProviderAccountId);
            whCmd.Parameters.AddWithValue("secAcct", secondaryProviderAccountId);
            whCmd.Parameters.AddWithValue("widePayload", widePayloadJson);
            await whCmd.ExecuteNonQueryAsync();
        }

        // Seed 10,000 CheckoutSessions, ProviderTransactions, Purchases, LedgerEntries, and 40,000 LedgerLines
        await using (var txCmd = new NpgsqlCommand("""
            CREATE TEMP TABLE tmp_bench_rows ON COMMIT DROP AS
            SELECT
                g,
                gen_random_uuid() AS session_id,
                gen_random_uuid() AS tx_id,
                gen_random_uuid() AS purchase_id,
                gen_random_uuid() AS entry_id,
                gen_random_uuid() AS user_id,
                'inv_bench_' || g::text AS ext_payment_id,
                'sc_tx_' || g::text AS ext_tx_id,
                now() - ((g % 30) || ' days')::interval - interval '5 minutes' AS occ_at
            FROM generate_series(1, 10000) AS g;

            INSERT INTO "Payments"."CheckoutSessions"
                ("Id","TenantId","UserId","ProductId","PriceId","ProviderCurrencyRouteId","ExternalCheckoutId","Status","CreatedAt")
            SELECT session_id, @hotTenant, user_id, @hotProd, @hotPrice, @hotRoute, ext_payment_id, 'Pending', occ_at - interval '1 minute'
            FROM tmp_bench_rows;

            UPDATE "Payments"."CheckoutSessions" cs
            SET "Status" = 'Completed',
                "CompletedAt" = t.occ_at
            FROM tmp_bench_rows t
            WHERE cs."Id" = t.session_id;

            INSERT INTO "Payments"."ProviderTransactions"
                ("Id","ProviderAccountId","ExternalTransactionId","ExternalPaymentId","Type","Direction","Amount","Currency","FeeAmount","OccurredAt","RecordedAt")
            SELECT tx_id, @hotAcct, ext_tx_id, ext_payment_id, 'Capture', 'Incoming', 100.00, 'SYP', 1.00, occ_at, occ_at
            FROM tmp_bench_rows;

            INSERT INTO "Payments"."Purchases"
                ("Id","TenantId","UserId","ProductId","PriceId","CheckoutSessionId","ProviderAccountId","ProviderTransactionId","ItemTitle","PresentmentAmount","PresentmentCurrency","SettlementAmount","SettlementCurrency","ProviderFee","CommissionShare","ExternalPaymentId","Status","PaidAt")
            SELECT purchase_id, @hotTenant, user_id, @hotProd, @hotPrice, session_id, @hotAcct, tx_id, 'Benchmark Course', 100.00, 'SYP', 100.00, 'SYP', 1.00, 0.20, ext_payment_id, 'Paid', occ_at
            FROM tmp_bench_rows;

            INSERT INTO "Payments"."LedgerEntries"
                ("Id","PostedAt","EffectiveAt","Type","TenantId","ProviderAccountId","ProviderTransactionId","PurchaseId")
            SELECT entry_id, occ_at, occ_at, 'Capture', @hotTenant, @hotAcct, tx_id, purchase_id
            FROM tmp_bench_rows;

            INSERT INTO "Payments"."LedgerLines" ("Id","EntryId","AccountId","Direction","Amount","Currency","TenantId")
            SELECT gen_random_uuid(), entry_id, @assetAcct, 'Debit', 99.00, 'SYP', @hotTenant FROM tmp_bench_rows
            UNION ALL
            SELECT gen_random_uuid(), entry_id, @feeAcct, 'Debit', 1.00, 'SYP', @hotTenant FROM tmp_bench_rows
            UNION ALL
            SELECT gen_random_uuid(), entry_id, @revAcct, 'Credit', 20.00, 'SYP', @hotTenant FROM tmp_bench_rows
            UNION ALL
            SELECT gen_random_uuid(), entry_id, @payableAcct, 'Credit', 80.00, 'SYP', @hotTenant FROM tmp_bench_rows;

            INSERT INTO "Payments"."Refunds"
                ("Id","PurchaseId","TenantId","ProviderAccountId","Source","RequestedByUserId","ReasonCode","RevokeAccess","Amount","Currency","Status","CreatedAt")
            SELECT gen_random_uuid(), purchase_id, @hotTenant, @hotAcct, 'Platform', user_id, 'RequestedByCustomer', false, 20.00, 'SYP', 'Pending', occ_at
            FROM tmp_bench_rows
            WHERE g <= 100;

            INSERT INTO "Payments"."RefundRequests"
                ("Id","PurchaseId","TenantId","RequestedByUserId","Status","Currency","CreatedAt")
            SELECT gen_random_uuid(), purchase_id, @hotTenant, user_id, 'Requested', 'SYP', occ_at
            FROM tmp_bench_rows
            WHERE g BETWEEN 101 AND 125;
            """, conn, tx))
        {
            txCmd.Parameters.AddWithValue("hotTenant", hotTenantId);
            txCmd.Parameters.AddWithValue("hotProd", hotProductId);
            txCmd.Parameters.AddWithValue("hotPrice", hotPriceId);
            txCmd.Parameters.AddWithValue("hotRoute", hotRouteId);
            txCmd.Parameters.AddWithValue("hotAcct", hotProviderAccountId);
            txCmd.Parameters.AddWithValue("assetAcct", providerAssetAccountId);
            txCmd.Parameters.AddWithValue("feeAcct", providerFeesAccountId);
            txCmd.Parameters.AddWithValue("revAcct", platformRevenueAccountId);
            txCmd.Parameters.AddWithValue("payableAcct", hotPayableAccountId);
            await txCmd.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();

        await using (var analyzeCmd = new NpgsqlCommand("""
            ANALYZE "Payments"."WebhookEvents";
            ANALYZE "Payments"."WebhookEventPayloads";
            ANALYZE "Payments"."ProviderTransactions";
            ANALYZE "Payments"."CheckoutSessions";
            ANALYZE "Payments"."Purchases";
            ANALYZE "Payments"."LedgerEntries";
            ANALYZE "Payments"."LedgerLines";
            ANALYZE "Payments"."Refunds";
            ANALYZE "Payments"."RefundRequests";
            """, conn))
        {
            await analyzeCmd.ExecuteNonQueryAsync();
        }

        var hotExtTxIds = Enumerable.Range(1, 50).Select(i => $"sc_tx_{i}").ToArray();
        return new BenchmarkSeed(
            hotProviderAccountId,
            hotTenantId,
            hotPayableAccountId,
            duplicateExternalEventId,
            widePayloadJson,
            hotExtTxIds,
            15_000,
            10_000,
            10_000,
            40_000);
    }

    private ServiceProvider BuildServices()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DatabaseSettings:ConnectionString"] = ConnectionString,
                ["DatabaseSettings:Host"] = "localhost",
                ["DatabaseSettings:Port"] = "5432",
                ["DatabaseSettings:Database"] = "payments_benchmark_test",
                ["DatabaseSettings:Username"] = "postgres",
                ["DatabaseSettings:Password"] = "postgres"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IClock, Clock>();
        services.AddDbContext<AppDbContext>(options => options.UseNpgsql(ConnectionString));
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

    private sealed record BenchmarkSeed(
        Guid HotProviderAccountId,
        Guid HotTenantId,
        Guid HotAcademyPayableAccountId,
        string DuplicateWebhookExternalEventId,
        string WidePayloadJson,
        string[] HotExternalTransactionIds,
        int WebhookEventCount,
        int ProviderTransactionCount,
        int PurchaseCount,
        int LedgerLineCount);
}
