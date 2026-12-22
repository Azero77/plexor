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
public sealed class StripePayoutsAndReconciliationTests : IClassFixture<StripePaymentsApiFactory>, IAsyncLifetime
{
    private readonly StripePaymentsApiFactory _factory;
    private readonly PaymentsApiFactory _primaryFactory;
    private readonly List<Guid> _createdAccountIds = [];

    public StripePayoutsAndReconciliationTests(StripePaymentsApiFactory factory, PaymentsApiFactory primaryFactory)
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
    public async Task Payout_paid_provisions_Bank_account_and_posts_balanced_entry_while_failed_canceled_and_created_write_zero_Bank_ledger()
    {
        var env = await SetupStripePurchaseAsync(priceAmount: 100.00m);
        using var webhookClient = _factory.CreateClient();

        // ProviderAsset after $100 capture with $3.20 fee = 96.80 USD
        (await ScalarSqlAsync<decimal>(
            """
            SELECT COALESCE(sum(CASE WHEN l."Direction"='Debit' THEN l."Amount" ELSE -l."Amount" END), 0)
            FROM "Payments"."LedgerLines" l
            JOIN "Payments"."LedgerAccounts" a ON a."Id" = l."AccountId"
            WHERE a."ProviderAccountId" = @pa AND a."Role" = 'ProviderAsset' AND a."Currency" = 'USD';
            """, ("pa", env.AccountId))).Should().Be(96.80m);

        // 1. payout.created & payout.updated -> Ignored (zero Bank write, zero findings)
        var createdOutcome = await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_po_c_{{Guid.NewGuid():N}}","object":"event","created":1797595300,"livemode":false,"type":"payout.created","data":{"object":{"id":"po_transit_1","object":"payout","status":"pending","amount":6000,"currency":"usd"} } }
            """);
        createdOutcome.Should().Be("Skipped");

        var updatedOutcome = await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_po_u_{{Guid.NewGuid():N}}","object":"event","created":1797595310,"livemode":false,"type":"payout.updated","data":{"object":{"id":"po_transit_1","object":"payout","status":"in_transit","amount":6000,"currency":"usd"} } }
            """);
        updatedOutcome.Should().Be("Skipped");

        // 2. payout.failed & payout.canceled -> emits findings, zero Bank Ledger write
        var failedOutcome = await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_po_f_{{Guid.NewGuid():N}}","object":"event","created":1797595320,"livemode":false,"type":"payout.failed","data":{"object":{"id":"po_fail_1","object":"payout","status":"failed","amount":1500,"currency":"usd","failure_code":"account_closed","failure_message":"Closed"} } }
            """);
        failedOutcome.Should().Be("Processed");

        var canceledOutcome = await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_po_x_{{Guid.NewGuid():N}}","object":"event","created":1797595330,"livemode":false,"type":"payout.canceled","data":{"object":{"id":"po_cancel_1","object":"payout","status":"canceled","amount":1500,"currency":"usd"} } }
            """);
        canceledOutcome.Should().Be("Processed");

        (await ScalarSqlAsync<long>(
            """SELECT count(*) FROM "Payments"."LedgerEntries" WHERE "ProviderAccountId"=@pa AND "Type"='ProviderPayout';""",
            ("pa", env.AccountId))).Should().Be(0);
        (await ScalarSqlAsync<long>(
            """
            SELECT count(*) FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa AND f."Kind" IN ('ProviderPayoutFailed','ProviderPayoutCanceled');
            """, ("pa", env.AccountId))).Should().Be(2);

        // 3. payout.paid (with fee $1.50) -> idempotent Bank LedgerAccount + balanced ProviderPayout (Dr Bank 60, Dr Fees 1.50, Cr ProviderAsset 61.50)
        var poId = $"po_paid_{Guid.NewGuid():N}";
        var btPoId = $"txn_po_{Guid.NewGuid():N}";
        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == $"/v1/balance_transactions/{btPoId}")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {"id":"{{btPoId}}","object":"balance_transaction","amount":-6000,"currency":"usd","fee":150,"net":-6150,"created":1797595400}
                    """);
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var bankBefore = await ScalarSqlAsync<decimal>("""
            SELECT COALESCE(sum(CASE WHEN l."Direction"='Debit' THEN l."Amount" ELSE -l."Amount" END), 0)
            FROM "Payments"."LedgerLines" l
            JOIN "Payments"."LedgerAccounts" a ON a."Id" = l."AccountId"
            WHERE a."Role" = 'Bank' AND a."Currency" = 'USD';
            """);

        var paidPayload = $$"""
            {"id":"evt_po_paid_{{Guid.NewGuid():N}}","object":"event","created":1797595400,"livemode":false,"type":"payout.paid","data":{"object":{"id":"{{poId}}","object":"payout","status":"paid","amount":6000,"currency":"usd","balance_transaction":"{{btPoId}}","arrival_date":1797595400} } }
            """;
        var paidOutcome = await SendAndAwaitWebhookAsync(webhookClient, paidPayload);
        paidOutcome.Should().Be("Processed");

        var bankAfter = await ScalarSqlAsync<decimal>("""
            SELECT COALESCE(sum(CASE WHEN l."Direction"='Debit' THEN l."Amount" ELSE -l."Amount" END), 0)
            FROM "Payments"."LedgerLines" l
            JOIN "Payments"."LedgerAccounts" a ON a."Id" = l."AccountId"
            WHERE a."Role" = 'Bank' AND a."Currency" = 'USD';
            """);
        (bankAfter - bankBefore).Should().Be(60.00m);

        (await ScalarSqlAsync<decimal>(
            """
            SELECT COALESCE(sum(CASE WHEN l."Direction"='Debit' THEN l."Amount" ELSE -l."Amount" END), 0)
            FROM "Payments"."LedgerLines" l
            JOIN "Payments"."LedgerAccounts" a ON a."Id" = l."AccountId"
            WHERE a."ProviderAccountId" = @pa AND a."Role" = 'ProviderAsset' AND a."Currency" = 'USD';
            """, ("pa", env.AccountId))).Should().Be(35.30m);

        // Duplicate payout.paid with distinct Event ID -> Duplicate, zero extra Bank entry
        var dupPayload = $$"""
            {"id":"evt_po_dup_{{Guid.NewGuid():N}}","object":"event","created":1797595405,"livemode":false,"type":"payout.paid","data":{"object":{"id":"{{poId}}","object":"payout","status":"paid","amount":6000,"currency":"usd","balance_transaction":"{{btPoId}}","arrival_date":1797595400} } }
            """;
        (await SendAndAwaitWebhookAsync(webhookClient, dupPayload)).Should().Be("Duplicate");
        (await ScalarSqlAsync<long>(
            """SELECT count(*) FROM "Payments"."LedgerEntries" WHERE "ProviderAccountId"=@pa AND "Type"='ProviderPayout';""",
            ("pa", env.AccountId))).Should().Be(1);
    }

    [Fact]
    public async Task StripeReconciler_reconciles_with_in_transit_payouts_discovers_missed_payout_flags_disagreement_and_auto_degrades_recovers()
    {
        var env = await SetupStripePurchaseAsync(priceAmount: 100.00m);
        using var adminClient = CreateClient(env.AdminUserId, env.TenantId, "Principal");

        // State after setup: Capture 100.00 USD, fee 3.20 -> ProviderAsset = 96.80 USD.
        // 1. Healthy run WITH active $60 in_transit payout AND missed $10 paid payout -> discovered $10 payout applied (ProviderAsset becomes 86.80),
        //    86.80 - 60.00 in_transit == 26.80 == Stripe Balance(20.00 available + 6.80 pending) -> zero BalanceDrift findings!
        var missedPoId = $"po_rec_missed_{Guid.NewGuid():N}";
        var missedBtId = $"txn_rec_missed_{Guid.NewGuid():N}";

        _factory.StripeHttp.Handler = (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;

            if (path == "/v1/balance")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"balance","livemode":false,"available":[{"amount":2000,"currency":"usd"}],"pending":[{"amount":680,"currency":"usd"}]}""");
            if (path == "/v1/payouts" && query.Contains("status=pending", StringComparison.Ordinal))
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"list","data":[]}""");
            if (path == "/v1/payouts" && query.Contains("status=in_transit", StringComparison.Ordinal))
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"list","data":[{"id":"po_transit_rec","object":"payout","status":"in_transit","amount":6000,"currency":"usd"}]}""");
            if (path == "/v1/payouts")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""{"object":"list","data":[{"id":"{{missedPoId}}","object":"payout","status":"paid","amount":1000,"currency":"usd","arrival_date":1797595400,"balance_transaction":{"id":"{{missedBtId}}","object":"balance_transaction","amount":-1000,"currency":"usd","fee":0,"created":1797595400} }]}""");
            if (path == "/v1/balance_transactions")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""{"object":"list","data":[{"id":"{{env.CaptureBtId}}","object":"balance_transaction","amount":10000,"currency":"usd","fee":320,"type":"charge","created":1797595200},{"id":"{{missedBtId}}","object":"balance_transaction","amount":-1000,"currency":"usd","fee":0,"type":"payout","created":1797595400}]}""");
            if (path == "/v1/checkout/sessions" || path == "/v1/refunds" || path == "/v1/disputes")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"list","data":[]}""");
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var run1Resp = await adminClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.AccountId,
            kind = "LedgerVsProvider"
        });
        run1Resp.StatusCode.Should().Be(HttpStatusCode.OK);

        (await ScalarSqlAsync<long>(
            """SELECT count(*) FROM "Payments"."LedgerEntries" WHERE "ProviderAccountId"=@pa AND "Type"='ProviderPayout';""",
            ("pa", env.AccountId))).Should().Be(1);
        (await ScalarSqlAsync<decimal>(
            """
            SELECT COALESCE(sum(CASE WHEN l."Direction"='Debit' THEN l."Amount" ELSE -l."Amount" END), 0)
            FROM "Payments"."LedgerLines" l
            JOIN "Payments"."LedgerAccounts" a ON a."Id" = l."AccountId"
            WHERE a."ProviderAccountId" = @pa AND a."Role" = 'ProviderAsset' AND a."Currency" = 'USD';
            """, ("pa", env.AccountId))).Should().Be(86.80m);
        (await ScalarSqlAsync<long>(
            """
            SELECT count(*) FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa;
            """, ("pa", env.AccountId))).Should().Be(0);

        // 2. Immutable field disagreement -> Critical finding + AutoDegrade to Degraded
        _factory.StripeHttp.Handler = (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;
            if (path == "/v1/balance")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"balance","livemode":false,"available":[{"amount":2000,"currency":"usd"}],"pending":[{"amount":680,"currency":"usd"}]}""");
            if (path == "/v1/payouts" && query.Contains("status=pending", StringComparison.Ordinal))
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"list","data":[]}""");
            if (path == "/v1/payouts" && query.Contains("status=in_transit", StringComparison.Ordinal))
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"list","data":[{"id":"po_transit_rec","object":"payout","status":"in_transit","amount":6000,"currency":"usd"}]}""");
            if (path == "/v1/balance_transactions")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""{"object":"list","data":[{"id":"{{env.CaptureBtId}}","object":"balance_transaction","amount":9500,"currency":"usd","fee":320,"type":"charge","created":1797595200}]}""");
            return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"list","data":[]}""");
        };

        var run2Resp = await adminClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.AccountId,
            kind = "LedgerVsProvider"
        });
        run2Resp.StatusCode.Should().Be(HttpStatusCode.OK);

        (await ScalarSqlAsync<string>(
            """SELECT "Status" FROM "Payments"."ProviderAccounts" WHERE "Id"=@pa;""",
            ("pa", env.AccountId))).Should().Be("Degraded");
        var disagreementFindingId = await ScalarSqlAsync<Guid>(
            """
            SELECT f."Id" FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa AND f."Severity"='Critical' AND f."Kind"='ImmutableFieldDisagreement'
            LIMIT 1;
            """, ("pa", env.AccountId));
        disagreementFindingId.Should().NotBeEmpty();

        // Original ProviderTransaction stays immutable
        (await ScalarSqlAsync<decimal>(
            """SELECT "Amount" FROM "Payments"."ProviderTransactions" WHERE "ProviderAccountId"=@pa AND "ExternalTransactionId"=@tx;""",
            ("pa", env.AccountId), ("tx", env.CaptureBtId))).Should().Be(100.00m);

        // 3. Resolve all unresolved critical findings and run healthy ProviderHealth -> TryRecover restores Active!
        var unresolvedIds = await QueryScalarsAsync<Guid>(
            """
            SELECT f."Id" FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId"=@pa AND f."ResolvedAt" IS NULL;
            """, ("pa", env.AccountId));
        foreach (var fid in unresolvedIds)
        {
            (await adminClient.PostAsJsonAsync($"/payments/reconciliation/findings/{fid}/resolve", new { }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }

        _factory.StripeHttp.Handler = (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;
            if (path == "/v1/balance")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"balance","livemode":false,"available":[{"amount":2000,"currency":"usd"}],"pending":[{"amount":680,"currency":"usd"}]}""");
            if (path == "/v1/payouts" && query.Contains("status=pending", StringComparison.Ordinal))
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"list","data":[]}""");
            if (path == "/v1/payouts" && query.Contains("status=in_transit", StringComparison.Ordinal))
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"list","data":[{"id":"po_transit_rec","object":"payout","status":"in_transit","amount":6000,"currency":"usd"}]}""");
            return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"list","data":[]}""");
        };

        var recoverResp = await adminClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.AccountId,
            kind = "ProviderHealth"
        });
        recoverResp.StatusCode.Should().Be(HttpStatusCode.OK);

        (await ScalarSqlAsync<string>(
            """SELECT "Status" FROM "Payments"."ProviderAccounts" WHERE "Id"=@pa;""",
            ("pa", env.AccountId))).Should().Be("Active");
    }

    [Fact]
    public async Task Payout_paid_with_disagreeing_immutable_fields_commits_ProviderPayoutFieldDisagreement_finding_and_audit()
    {
        var env = await SetupStripePurchaseAsync(priceAmount: 100.00m);
        using var webhookClient = _factory.CreateClient();

        var poId = $"po_disagree_{Guid.NewGuid():N}";
        var btPoId = $"txn_po_disagree_{Guid.NewGuid():N}";

        // First payout.paid: 60.00 USD, fee 1.50 USD
        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == $"/v1/balance_transactions/{btPoId}")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {"id":"{{btPoId}}","object":"balance_transaction","amount":-6000,"currency":"usd","fee":150,"net":-6150,"created":1797595400}
                    """);
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var initialPayload = $$"""
            {"id":"evt_po_ok_{{Guid.NewGuid():N}}","object":"event","created":1797595400,"livemode":false,"type":"payout.paid","data":{"object":{"id":"{{poId}}","object":"payout","status":"paid","amount":6000,"currency":"usd","balance_transaction":"{{btPoId}}","arrival_date":1797595400} } }
            """;
        (await SendAndAwaitWebhookAsync(webhookClient, initialPayload)).Should().Be("Processed");

        // Second payout.paid with the SAME BalanceTransaction ID but disagreeing immutable amount (55.00 USD vs stored 60.00 USD)
        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == $"/v1/balance_transactions/{btPoId}")
            {
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""
                    {"id":"{{btPoId}}","object":"balance_transaction","amount":-5500,"currency":"usd","fee":150,"net":-5650,"created":1797595400}
                    """);
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var disagreePayload = $$"""
            {"id":"evt_po_bad_{{Guid.NewGuid():N}}","object":"event","created":1797595410,"livemode":false,"type":"payout.paid","data":{"object":{"id":"{{poId}}","object":"payout","status":"paid","amount":5500,"currency":"usd","balance_transaction":"{{btPoId}}","arrival_date":1797595400} } }
            """;
        (await SendAndAwaitWebhookAsync(webhookClient, disagreePayload)).Should().Be("Processed");

        // Verify the Critical ProviderPayoutFieldDisagreement finding persisted (was NOT rolled back by TransactionalBehavior)
        (await ScalarSqlAsync<long>(
            """
            SELECT count(*) FROM "Payments"."ReconciliationFindings" f
            JOIN "Payments"."ReconciliationRuns" r ON r."Id" = f."RunId"
            WHERE r."ProviderAccountId" = @pa
              AND f."Severity" = 'Critical'
              AND f."Kind" = 'ProviderPayoutFieldDisagreement';
            """, ("pa", env.AccountId))).Should().Be(1);

        // Verify original ProviderTransaction remained immutable at 60.00 USD and only one LedgerEntry exists
        (await ScalarSqlAsync<decimal>(
            """SELECT "Amount" FROM "Payments"."ProviderTransactions" WHERE "ProviderAccountId" = @pa AND "ExternalTransactionId" = @tx;""",
            ("pa", env.AccountId), ("tx", btPoId))).Should().Be(60.00m);

        (await ScalarSqlAsync<long>(
            """SELECT count(*) FROM "Payments"."LedgerEntries" WHERE "ProviderAccountId" = @pa AND "Type" = 'ProviderPayout';""",
            ("pa", env.AccountId))).Should().Be(1);
    }

    [Fact]
    public async Task GetLastSyncedUntilAsync_ignores_anomaly_burst_and_returns_null_when_no_syncedUntil_exists_even_with_provider_transactions()
    {
        var env = await SetupStripePurchaseAsync(priceAmount: 100.00m);

        // Sanity: Purchase setup created a ProviderTransaction row, yet no Completed LedgerVsProvider run with syncedUntil exists.
        (await ScalarSqlAsync<long>(
            """SELECT count(*) FROM "Payments"."ProviderTransactions" WHERE "ProviderAccountId" = @pa;""",
            ("pa", env.AccountId))).Should().BeGreaterThanOrEqualTo(1);

        // Insert a newer webhook anomaly run (no syncedUntil) AND a failed run to prove neither produces a watermark.
        await ExecuteSqlAsync("""
            INSERT INTO "Payments"."ReconciliationRuns" ("Id","ProviderAccountId","Kind","StartedAt","FinishedAt","Status","Counts","TriggeredBy")
            VALUES
              (@id1, @pa, 'LedgerVsProvider', @t1, @t1, 'Completed', '{"findings": 1}'::jsonb, 'webhook'),
              (@id2, @pa, 'LedgerVsProvider', @t2, @t2, 'Failed', '{"upstreamFailed": true}'::jsonb, 'manual');
            """,
            ("id1", Guid.CreateVersion7()),
            ("id2", Guid.CreateVersion7()),
            ("pa", env.AccountId),
            ("t1", DateTime.UtcNow.AddMinutes(-2)),
            ("t2", DateTime.UtcNow.AddMinutes(-1)));

        // Resolve via the actual HTTP reconciliation endpoint so we test the real public seam & store together.
        long? observedBtGte = null;
        _factory.StripeHttp.Handler = (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = WebUtility.UrlDecode(req.RequestUri.Query);
            if (path == "/v1/balance")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"balance","livemode":false,"available":[{"amount":9680,"currency":"usd"}],"pending":[]}""");
            if (path == "/v1/balance_transactions")
            {
                var marker = "created[gte]=";
                var idx = query.IndexOf(marker, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    var s = idx + marker.Length;
                    var e = query.IndexOf('&', s);
                    observedBtGte = long.Parse(e >= 0 ? query[s..e] : query[s..]);
                }
            }
            return StripeTestHttpHandler.Json(HttpStatusCode.OK, """{"object":"list","has_more":false,"data":[]}""");
        };

        using var adminClient = CreateClient(env.AdminUserId, env.TenantId, "Principal");
        var beforeRunUtc = DateTime.UtcNow;
        var run1Resp = await adminClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.AccountId,
            kind = "LedgerVsProvider"
        });
        run1Resp.StatusCode.Should().Be(HttpStatusCode.OK);

        // No syncedUntil existed -> must query from utcNow - 24h - 15m (NOT from ProviderTransactions.OccurredAt!)
        var expectedInitialGte = new DateTimeOffset(beforeRunUtc.AddHours(-24).AddMinutes(-15)).ToUnixTimeSeconds();
        observedBtGte.Should().NotBeNull();
        Math.Abs(observedBtGte!.Value - expectedInitialGte).Should().BeLessThanOrEqualTo(60);

        // Capture the syncedUntil persisted by run1.
        var syncedUntilStr = await ScalarSqlAsync<string>("""
            SELECT "Counts"->>'syncedUntil'
            FROM "Payments"."ReconciliationRuns"
            WHERE "ProviderAccountId" = @pa AND "Kind" = 'LedgerVsProvider' AND "Status" = 'Completed' AND "Counts" ? 'syncedUntil'
            ORDER BY "FinishedAt" DESC
            LIMIT 1;
            """, ("pa", env.AccountId));
        var expectedWatermark = DateTimeOffset.Parse(syncedUntilStr).UtcDateTime;

        // Now write an anomaly burst of 60 completed LedgerVsProvider anomaly-only runs AFTER the watermark.
        for (var i = 0; i < 60; i++)
        {
            var ts = expectedWatermark.AddSeconds(i + 1);
            await ExecuteSqlAsync("""
                INSERT INTO "Payments"."ReconciliationRuns" ("Id","ProviderAccountId","Kind","StartedAt","FinishedAt","Status","Counts","TriggeredBy")
                VALUES (@id, @pa, 'LedgerVsProvider', @t, @t, 'Completed', '{"findingsCount": 1, "anomalyOnly": true}'::jsonb, 'webhook');
                """,
                ("id", Guid.CreateVersion7()),
                ("pa", env.AccountId),
                ("t", ts));
        }

        observedBtGte = null;
        var run2Resp = await adminClient.PostAsJsonAsync("/payments/reconciliation/run", new
        {
            providerAccountId = env.AccountId,
            kind = "LedgerVsProvider"
        });
        run2Resp.StatusCode.Should().Be(HttpStatusCode.OK);

        // Anomaly burst must NOT hide the watermark: query anchor must be expectedWatermark - 15m overlap.
        var expectedRun2Gte = new DateTimeOffset(expectedWatermark.AddMinutes(-15)).ToUnixTimeSeconds();
        observedBtGte.Should().NotBeNull();
        Math.Abs(observedBtGte!.Value - expectedRun2Gte).Should().BeLessThanOrEqualTo(5);
    }

    private async Task<StripeEnv> SetupStripePurchaseAsync(decimal priceAmount)
    {
        var tenantId = Guid.NewGuid();
        var adminUserId = Guid.NewGuid();
        var studentId = Guid.NewGuid();

        using var adminClient = CreateClient(adminUserId, tenantId, "Principal");
        using var studentClient = CreateClient(studentId, tenantId);
        using var webhookClient = _factory.CreateClient();

        var (_, _, productId) = await CreateAndPublishCoursePlanAsync(adminClient, tenantId);

        (await adminClient.PutAsJsonAsync($"/payments/settings/{tenantId}", new
        {
            onlineSellingEnabled = true,
            commissionShare = 0.25m,
            refundWindowDays = (short)14
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        await ExecuteSqlAsync("""UPDATE "Payments"."ProviderAccounts" SET "Status" = 'Disabled' WHERE "ProviderName" = 'stripe' AND "Status" = 'Active';""");

        var accountId = Guid.NewGuid();
        _createdAccountIds.Add(accountId);
        (await adminClient.PostAsJsonAsync("/payments/provider-accounts", new
        {
            id = accountId,
            providerName = "stripe",
            environment = "Test",
            externalAccountId = $"acct_stripe_po_{accountId:N}",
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

        var priceRes = await adminClient.PostAsJsonAsync("/payments/prices", new { productId, amount = priceAmount, currency = "USD" });
        priceRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var priceId = (await priceRes.Content.ReadFromJsonAsync<PriceDto>())!.PriceId;

        var stripeSessionId = $"cs_po_{Guid.NewGuid():N}";
        var piId = $"pi_po_{Guid.NewGuid():N}";
        var chId = $"ch_po_{Guid.NewGuid():N}";
        var btId = $"txn_pocap_{Guid.NewGuid():N}";
        var minorAmount = (long)(priceAmount * 100m);

        _factory.StripeHttp.Handler = (req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/checkout/sessions")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""{"id":"{{stripeSessionId}}","object":"checkout.session","status":"open","url":"https://checkout.stripe.com/c/pay/{{stripeSessionId}}","expires_at":1797600000}""");
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == $"/v1/payment_intents/{piId}")
                return StripeTestHttpHandler.Json(HttpStatusCode.OK, $$"""{"id":"{{piId}}","object":"payment_intent","latest_charge":{"id":"{{chId}}","object":"charge","balance_transaction":{"id":"{{btId}}","object":"balance_transaction","amount":{{minorAmount}},"currency":"usd","fee":320,"net":{{minorAmount - 320}},"created":1797595200} } }""");
            return StripeTestHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        };

        var checkoutResp = await studentClient.PostAsJsonAsync("/payments/checkout/sessions", new { productId, priceId, providerCurrencyRouteId = routeId });
        checkoutResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var sessionDto = await checkoutResp.Content.ReadFromJsonAsync<CheckoutSessionDto>();

        await SendAndAwaitWebhookAsync(webhookClient, $$"""
            {"id":"evt_cap_{{Guid.NewGuid():N}}","object":"event","created":1797595200,"livemode":false,"type":"checkout.session.completed","data":{"object":{"id":"{{stripeSessionId}}","object":"checkout.session","client_reference_id":"{{sessionDto!.SessionId:D}}","payment_status":"paid","payment_intent":"{{piId}}","amount_total":{{minorAmount}},"currency":"usd"} } }
            """);

        return new StripeEnv(tenantId, adminUserId, accountId, btId);
    }

    private async Task<(Guid CourseId, Guid PlanId, Guid ProductId)> CreateAndPublishCoursePlanAsync(HttpClient adminClient, Guid tenantId)
    {
        var principalResp = await adminClient.PostAsJsonAsync("/identity/principals", new
        {
            username = $"stripe-po-role-{Guid.NewGuid():N}",
            password = "StripePassword123!",
            principalType = "Role",
            name = "StripePayoutRole"
        });
        principalResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var principalId = (await principalResp.Content.ReadFromJsonAsync<IdDto>())!.Id;

        var subjectResp = await adminClient.PostAsJsonAsync("/courses/subjects", new { name = $"Stripe Payout Subject {Guid.NewGuid():N}" });
        var subjectId = (await subjectResp.Content.ReadFromJsonAsync<IdDto>())!.Id;

        var courseResp = await adminClient.PostAsJsonAsync("/courses", new { title = "Stripe Payout Course", description = "Stripe payout test course", subjectId });
        var courseId = (await courseResp.Content.ReadFromJsonAsync<IdDto>())!.Id;

        var planResp = await adminClient.PostAsJsonAsync($"/courses/{courseId}/plans", new { courseId, name = "Stripe Payout Plan", principalId });
        var planId = (await planResp.Content.ReadFromJsonAsync<PlanIdDto>())!.PlanId;

        await adminClient.PostAsJsonAsync($"/courses/{courseId}/sections", new { title = "Section 1" });
        var sectionId = await ScalarSqlAsync<Guid>("""SELECT "Id" FROM "Courses"."CourseSections" WHERE "CourseId"=@c LIMIT 1;""", ("c", courseId));
        var content = JsonDocument.Parse(@"[{""type"":""inline"",""tiptap"":{""type"":""doc""}}]").RootElement;
        await adminClient.PostAsJsonAsync($"/courses/{courseId}/sections/{sectionId}/items", new { courseId, sectionId, title = "Lesson 1", mainType = "Article", content });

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

    private async Task<string> SendAndAwaitWebhookAsync(HttpClient webhookClient, string payload)
    {
        var sig = StripePaymentsApiFactory.SignStripePayload(payload, StripePaymentsApiFactory.StripeTestWebhookSecretValue);
        var req = new HttpRequestMessage(HttpMethod.Post, "/payments/webhooks/stripe")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("X-Test-Anonymous", "true");
        req.Headers.Add("Stripe-Signature", sig);

        var resp = await webhookClient.SendAsync(req);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var eventId = (await resp.Content.ReadFromJsonAsync<WebhookIngestDto>())!.EventId;

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var outcome = await ScalarSqlAsync<string?>(
                """SELECT "ProcessingOutcome" FROM "Payments"."WebhookEvents" WHERE "Id"=@id;""",
                ("id", eventId));
            if (outcome is "Processed" or "Duplicate" or "Skipped")
                return outcome;
            await Task.Delay(150);
        }

        throw new TimeoutException($"Timed out waiting for webhook {eventId}.");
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

    private async Task<List<T>> QueryScalarsAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new NpgsqlConnection(_primaryFactory.DbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        var results = new List<T>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            results.Add((T)reader.GetValue(0));
        return results;
    }

    private sealed record StripeEnv(Guid TenantId, Guid AdminUserId, Guid AccountId, string CaptureBtId);
    private sealed record IdDto(Guid Id);
    private sealed record PlanIdDto(Guid PlanId);
    private sealed record PriceDto(Guid PriceId);
    private sealed record WebhookIngestDto(Guid EventId, bool IsNew);
    private sealed record CheckoutSessionDto(Guid SessionId, string? ExternalCheckoutId, string HostedUrl);
}
