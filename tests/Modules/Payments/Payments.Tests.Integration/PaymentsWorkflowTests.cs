using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Catalog;
using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Catalog;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Infrastructure;
using AlphaZero.Modules.Payments.Infrastructure.Persistence;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Migrations;
using ErrorOr;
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

public sealed class PaymentsWorkflowTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer? _postgres = BuildContainerIfNeeded();
    private readonly WorkflowSeed _seed = new();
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
        if (_postgres is not null) await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task Webhook_ingest_verifies_before_write_and_commits_one_durable_processing_message()
    {
        await SeedCaptureAsync(includeLedgerAccounts: true);
        await using var services = BuildServices();

        var invalid = await SendAsync(services, new ReceiveProviderWebhook("stripe",
            new Dictionary<string, string> { ["signature"] = "invalid" }, Payload("event-invalid")));
        invalid.IsError.Should().BeTrue();

        var first = await SendAsync(services, new ReceiveProviderWebhook("stripe",
            ValidHeaders(), Payload("event-1")));
        var duplicate = await SendAsync(services, new ReceiveProviderWebhook("stripe",
            ValidHeaders(), Payload("event-1")));

        first.IsError.Should().BeFalse();
        first.Value.IsNew.Should().BeTrue();
        duplicate.IsError.Should().BeFalse();
        duplicate.Value.Should().Be(new WebhookIngestResult(first.Value.EventId, false));

        await using var connection = await OpenAsync();
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"WebhookEvents\";"))
            .Should().Be(1);
        (await ScalarAsync<int>(connection,
            "SELECT \"DeliveryCount\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
            ("id", first.Value.EventId))).Should().Be(2);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"WebhookEventPayloads\";"))
            .Should().Be(1);
        (await OutboxCountAsync(connection, nameof(ProcessWebhookEventRequested))).Should().Be(1);
    }

    [Fact]
    public async Task Processing_after_restart_commits_capture_activation_and_replays_as_no_op()
    {
        await SeedCaptureAsync(includeLedgerAccounts: true);
        Guid eventId;
        await using (var ingestServices = BuildServices())
        {
            var ingested = await SendAsync(ingestServices, new ReceiveProviderWebhook("stripe", ValidHeaders(),
                Payload("event-1")));
            eventId = ingested.Value.EventId;
        }

        await using var processingServices = BuildServices();
        var processed = await SendAsync(processingServices, new ProcessWebhookEvent(eventId));
        var replay = await SendAsync(processingServices, new ProcessWebhookEvent(eventId));
        processed.IsError.Should().BeFalse();
        processed.Value.Outcome.Should().Be(WebhookProcessingOutcome.Processed);
        replay.IsError.Should().BeFalse();
        replay.Value.Outcome.Should().Be(WebhookProcessingOutcome.Processed);

        var secondDelivery = await SendAsync(processingServices, new ReceiveProviderWebhook("stripe", ValidHeaders(),
            Payload("event-2")));
        var duplicateMovement = await SendAsync(processingServices,
            new ProcessWebhookEvent(secondDelivery.Value.EventId));
        duplicateMovement.IsError.Should().BeFalse();
        duplicateMovement.Value.Outcome.Should().Be(WebhookProcessingOutcome.Duplicate);

        var purchases = await SendAsync(processingServices,
            new ListStudentPurchases(_seed.TenantId, _seed.UserId));
        purchases.Value.Items.Should().ContainSingle().Which.ItemTitle.Should().Be("Stored Course Title");

        await using var connection = await OpenAsync();
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"ProviderTransactions\";"))
            .Should().Be(1);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"Purchases\";"))
            .Should().Be(1);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"LedgerEntries\" WHERE \"Type\"='Capture';"))
            .Should().Be(1);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"LedgerLines\";"))
            .Should().Be(5);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"PaymentsAuditLogs\";"))
            .Should().Be(1);
        (await ScalarAsync<string>(connection,
            "SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;",
            ("id", _seed.CheckoutSessionId))).Should().Be("Completed");
        (await ScalarAsync<string>(connection,
            "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
            ("id", secondDelivery.Value.EventId))).Should().Be("Duplicate");
        (await OutboxCountAsync(connection, nameof(AlphaZero.Modules.Payments.IntegrationEvents.PurchaseActivatedIntegrationEvent)))
            .Should().Be(1);

        var ledgerEntryId = await ScalarAsync<Guid>(connection,
            "SELECT \"Id\" FROM \"Payments\".\"LedgerEntries\" WHERE \"Type\"='Capture' LIMIT 1;");
        var activationBody = await ScalarAsync<string>(connection,
            "SELECT \"Body\" FROM \"Payments\".\"OutboxMessage\" WHERE \"MessageType\" LIKE @type LIMIT 1;",
            ("type", $"%{nameof(AlphaZero.Modules.Payments.IntegrationEvents.PurchaseActivatedIntegrationEvent)}%"));
        activationBody.Should().Contain(ledgerEntryId.ToString());
        activationBody.Should().Contain(_seed.PlanId.ToString());
        activationBody.Should().Contain("itemId");
        activationBody.Should().Contain("itemType");
    }

    [Fact]
    public async Task Replayed_movement_with_different_money_facts_is_rejected_without_second_purchase()
    {
        await SeedCaptureAsync(includeLedgerAccounts: true);
        await using var services = BuildServices();
        var first = await SendAsync(services, new ReceiveProviderWebhook("stripe", ValidHeaders(), Payload("event-1")));
        (await SendAsync(services, new ProcessWebhookEvent(first.Value.EventId))).IsError.Should().BeFalse();

        var conflicting = await SendAsync(services,
            new ReceiveProviderWebhook("stripe", ValidHeaders(), Payload("event-2", 101m)));
        var result = await SendAsync(services, new ProcessWebhookEvent(conflicting.Value.EventId));

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Capture.MovementDisagrees");

        await using var connection = await OpenAsync();
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"Purchases\";"))
            .Should().Be(1);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"ProviderTransactions\";"))
            .Should().Be(1);
        (await ScalarAsync<string>(connection,
            "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
            ("id", conflicting.Value.EventId))).Should().Be("Failed");
    }

    [Fact]
    public async Task Concurrent_processing_of_one_delivery_creates_exactly_one_purchase()
    {
        await SeedCaptureAsync(includeLedgerAccounts: true);
        Guid eventId;
        await using (var ingestServices = BuildServices())
        {
            var ingested = await SendAsync(ingestServices, new ReceiveProviderWebhook("stripe", ValidHeaders(),
                Payload("event-1")));
            eventId = ingested.Value.EventId;
        }

        await using var processingServices = BuildServices();
        var attempts = await Task.WhenAll(
            SendAsync(processingServices, new ProcessWebhookEvent(eventId)),
            SendAsync(processingServices, new ProcessWebhookEvent(eventId)));

        attempts.Should().OnlyContain(result => !result.IsError);
        attempts.Select(result => result.Value.Outcome).Should()
            .BeEquivalentTo(new[] { WebhookProcessingOutcome.Processed, WebhookProcessingOutcome.Duplicate });

        await using var connection = await OpenAsync();
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"ProviderTransactions\";"))
            .Should().Be(1);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"Purchases\";"))
            .Should().Be(1);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"LedgerEntries\" WHERE \"Type\"='Capture';"))
            .Should().Be(1);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"PaymentsAuditLogs\";"))
            .Should().Be(1);
        (await OutboxCountAsync(connection, nameof(AlphaZero.Modules.Payments.IntegrationEvents.PurchaseActivatedIntegrationEvent)))
            .Should().Be(1);
    }

    [Fact]
    public async Task Capture_error_rolls_back_money_and_marks_webhook_failed()
    {
        await SeedCaptureAsync(includeLedgerAccounts: false);
        await using var services = BuildServices();
        var ingested = await SendAsync(services, new ReceiveProviderWebhook("stripe", ValidHeaders(),
            Payload("event-1")));

        var result = await SendAsync(services, new ProcessWebhookEvent(ingested.Value.EventId));
        result.IsError.Should().BeTrue();
        result.Errors.Should().Contain(error => error.Code == "Capture.StructuralAccountsMissing");

        await using var connection = await OpenAsync();
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"ProviderTransactions\";"))
            .Should().Be(0);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"Purchases\";"))
            .Should().Be(0);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"LedgerEntries\";"))
            .Should().Be(0);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"PaymentsAuditLogs\";"))
            .Should().Be(0);
        (await ScalarAsync<string>(connection,
            "SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;",
            ("id", _seed.CheckoutSessionId))).Should().Be("Pending");
        (await ScalarAsync<string>(connection,
            "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
            ("id", ingested.Value.EventId))).Should().Be("Failed");
        (await OutboxCountAsync(connection, nameof(AlphaZero.Modules.Payments.IntegrationEvents.PurchaseActivatedIntegrationEvent)))
            .Should().Be(0);
    }

    [Fact]
    public async Task Distinct_movement_for_already_completed_session_is_rejected()
    {
        await SeedCaptureAsync(includeLedgerAccounts: true);
        await using var services = BuildServices();
        var first = await SendAsync(services, new ReceiveProviderWebhook("stripe", ValidHeaders(), Payload("event-1")));
        (await SendAsync(services, new ProcessWebhookEvent(first.Value.EventId))).IsError.Should().BeFalse();

        var distinctCapture = new AlphaZero.Modules.Payments.Application.Purchases.CapturePurchase(
            _seed.CheckoutSessionId, _seed.ProviderAccountId, "distinct-txn", "distinct-pmt", null,
            100m, "USD", 1m, 100m, "USD", null, DateTime.UtcNow, false);
        var result = await SendAsync(services, distinctCapture);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Capture.SessionAlreadyCompleted");
    }

    [Fact]
    public async Task Catalog_reconciliation_applies_only_newer_snapshots()
    {
        await using var services = BuildServices();
        var occurredAt = _seed.OccurredAt;
        CatalogProductSnapshot Snapshot(long version, SourceAvailability availability, string title) => new(
            _seed.TenantId, _seed.CourseId, _seed.PlanId, _seed.TargetResourceArn, title, availability,
            version, occurredAt.AddMinutes(version));

        (await SendAsync(services, new ReconcileProductCatalog([Snapshot(2, SourceAvailability.Available, "v2")])))
            .Value.Should().Be(1);
        (await SendAsync(services, new ReconcileProductCatalog([Snapshot(1, SourceAvailability.Unavailable, "stale")])))
            .Value.Should().Be(0);
        (await SendAsync(services, new ReconcileProductCatalog([Snapshot(2, SourceAvailability.Available, "replay")])))
            .Value.Should().Be(0);
        (await SendAsync(services, new ReconcileProductCatalog([Snapshot(3, SourceAvailability.Unavailable, "v3")])))
            .Value.Should().Be(1);

        await using var connection = await OpenAsync();
        (await ScalarAsync<long>(connection,
            "SELECT \"SourceVersion\" FROM \"Payments\".\"Products\" WHERE \"ItemId\"=@id;",
            ("id", _seed.PlanId))).Should().Be(3);
        (await ScalarAsync<string>(connection,
            "SELECT \"SourceAvailability\" FROM \"Payments\".\"Products\" WHERE \"ItemId\"=@id;",
            ("id", _seed.PlanId))).Should().Be("Unavailable");
    }

    [Fact]
    public async Task Batch_webhook_ingest_validates_account_groups_and_allows_null_account_on_multi_account_batches()
    {
        await SeedCaptureAsync(includeLedgerAccounts: true);
        var secondAccountId = Guid.NewGuid();
        var otherProviderAccountId = Guid.NewGuid();
        var wrongEnvAccountId = Guid.NewGuid();
        await using (var conn = await OpenAsync())
        {
            await ExecuteAsync(conn, """
                INSERT INTO "Payments"."ProviderAccounts" ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
                VALUES
                    (@acct2,'stripe','Test','acct-2','Active','kv/stripe2','kv/hook2',@now),
                    (@other,'sham-cash','Test','acct-sc','Active','kv/sc','kv/sc-hook',@now),
                    (@live,'stripe','Live','acct-live','Active','kv/live','kv/live-hook',@now);
                """, ("acct2", secondAccountId), ("other", otherProviderAccountId), ("live", wrongEnvAccountId), ("now", _seed.OccurredAt));
        }

        await using var services = BuildServices();

        var batchWithObjectId = JsonSerializer.SerializeToUtf8Bytes(new
        {
            eventId = "batch-bad-obj",
            isBatch = true,
            externalObjectId = "should-be-null",
            accountIds = new[] { _seed.ProviderAccountId, secondAccountId }
        });
        (await SendAsync(services, new ReceiveProviderWebhook("stripe", ValidHeaders(), batchWithObjectId, "transactions")))
            .IsError.Should().BeTrue();

        var batchWithMismatchedProvider = JsonSerializer.SerializeToUtf8Bytes(new
        {
            eventId = "batch-bad-provider",
            isBatch = true,
            accountIds = new[] { _seed.ProviderAccountId, otherProviderAccountId }
        });
        (await SendAsync(services, new ReceiveProviderWebhook("stripe", ValidHeaders(), batchWithMismatchedProvider, "transactions")))
            .IsError.Should().BeTrue();

        var batchWithMismatchedEnv = JsonSerializer.SerializeToUtf8Bytes(new
        {
            eventId = "batch-bad-env",
            isBatch = true,
            accountIds = new[] { _seed.ProviderAccountId, wrongEnvAccountId }
        });
        (await SendAsync(services, new ReceiveProviderWebhook("stripe", ValidHeaders(), batchWithMismatchedEnv, "transactions")))
            .IsError.Should().BeTrue();

        var singleAccountBatch = JsonSerializer.SerializeToUtf8Bytes(new
        {
            eventId = "batch-single-acct",
            isBatch = true,
            accountIds = new[] { _seed.ProviderAccountId, _seed.ProviderAccountId }
        });
        var singleResult = await SendAsync(services, new ReceiveProviderWebhook("stripe", ValidHeaders(), singleAccountBatch, "transactions"));
        singleResult.IsError.Should().BeFalse();

        var multiAccountBatch = JsonSerializer.SerializeToUtf8Bytes(new
        {
            eventId = "batch-multi-acct",
            isBatch = true,
            accountIds = new[] { _seed.ProviderAccountId, secondAccountId }
        });
        var multiResult = await SendAsync(services, new ReceiveProviderWebhook("stripe", ValidHeaders(), multiAccountBatch, "transactions"));
        multiResult.IsError.Should().BeFalse();

        await using var connection = await OpenAsync();
        (await NullableScalarAsync<Guid>(connection,
            "SELECT \"ProviderAccountId\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
            ("id", singleResult.Value.EventId))).Should().Be(_seed.ProviderAccountId);
        (await NullableScalarAsync<Guid>(connection,
            "SELECT \"ProviderAccountId\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
            ("id", multiResult.Value.EventId))).Should().BeNull();
        (await NullableStringAsync(connection,
            "SELECT \"ExternalObjectId\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
            ("id", multiResult.Value.EventId))).Should().BeNull();
        (await ScalarAsync<string>(connection,
            "SELECT \"EventType\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;",
            ("id", multiResult.Value.EventId))).Should().Be("transactions");
    }

    [Fact]
    public async Task Pre_recorded_outgoing_transfer_linked_to_review_case_converges_without_warning_finding()
    {
        await SeedCaptureAsync(includeLedgerAccounts: true);
        var incomingTxId = Guid.NewGuid();
        var outgoingTxId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        var unappliedEntryId = Guid.NewGuid();
        var returnEntryId = Guid.NewGuid();
        var now = _seed.OccurredAt;
        var effectiveAt = now.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ");

        await using (var conn = await OpenAsync())
        {
            var providerAssetId = await ScalarAsync<Guid>(conn,
                "SELECT \"Id\" FROM \"Payments\".\"LedgerAccounts\" WHERE \"ProviderAccountId\"=@p AND \"Role\"='ProviderAsset';",
                ("p", _seed.ProviderAccountId));
            var unappliedFundsId = await ScalarAsync<Guid>(conn,
                "SELECT \"Id\" FROM \"Payments\".\"LedgerAccounts\" WHERE \"ProviderAccountId\"=@p AND \"Role\"='UnappliedFunds';",
                ("p", _seed.ProviderAccountId));

            await ExecuteAsync(conn, """
                INSERT INTO "Payments"."ProviderTransactions" ("Id","ProviderAccountId","ExternalTransactionId","Type","Direction","Amount","Currency","OccurredAt")
                VALUES
                    (@inId,@p,'pre-in-1','Transfer','Incoming',40.00,'USD',@now),
                    (@outId,@p,'pre-out-1','Transfer','Outgoing',40.00,'USD',@now);
                INSERT INTO "Payments"."PaymentReviewCases" ("Id","ProviderAccountId","ProviderTransactionId","Amount","Currency","Type","Status","OpenedByUserId","EvidenceReference","CreatedAt")
                VALUES (@caseId,@p,@inId,40.00,'USD','UnappliedReturn','Open',@maker,'ev-ret',@now);
                UPDATE "Payments"."PaymentReviewCases" SET "Status"='Approved', "ApprovedByUserId"=@checker WHERE "Id"=@caseId;
                """, ("inId", incomingTxId), ("outId", outgoingTxId), ("p", _seed.ProviderAccountId),
                ("caseId", caseId), ("maker", Guid.NewGuid()), ("checker", Guid.NewGuid()), ("now", now));

            var unappliedPosting = $$"""
                {"entry":{"id":"{{unappliedEntryId}}","type":"UnappliedReceipt","providerAccountId":"{{_seed.ProviderAccountId}}","providerTransactionId":"{{incomingTxId}}","effectiveAt":"{{effectiveAt}}","description":"Pre-existing unapplied"},"lines":[{"id":"{{Guid.NewGuid()}}","accountId":"{{providerAssetId}}","direction":"Debit","amount":40.00,"currency":"USD"},{"id":"{{Guid.NewGuid()}}","accountId":"{{unappliedFundsId}}","direction":"Credit","amount":40.00,"currency":"USD"}]}
                """;
            var returnPosting = $$"""
                {"entry":{"id":"{{returnEntryId}}","type":"ReturnUnappliedFunds","providerAccountId":"{{_seed.ProviderAccountId}}","providerTransactionId":"{{outgoingTxId}}","paymentReviewCaseId":"{{caseId}}","effectiveAt":"{{effectiveAt}}"},"lines":[{"id":"{{Guid.NewGuid()}}","accountId":"{{unappliedFundsId}}","direction":"Debit","amount":40.00,"currency":"USD"},{"id":"{{Guid.NewGuid()}}","accountId":"{{providerAssetId}}","direction":"Credit","amount":40.00,"currency":"USD"}]}
                """;
            await ExecuteAsync(conn, "SELECT \"Payments\".post_ledger_entry(@p::jsonb);", ("p", unappliedPosting));
            await using var resolveTx = await conn.BeginTransactionAsync();
            await using (var resolveCmd = CreateCommand(conn,
                "UPDATE \"Payments\".\"PaymentReviewCases\" SET \"Status\"='Resolved', \"ResolutionProviderTransactionId\"=@outId, \"ResolvedAt\"=@now, \"Resolution\"='returned' WHERE \"Id\"=@caseId;",
                ("outId", outgoingTxId), ("now", now), ("caseId", caseId)))
            {
                resolveCmd.Transaction = resolveTx;
                await resolveCmd.ExecuteNonQueryAsync();
            }
            await using (var postCmd = CreateCommand(conn, "SELECT \"Payments\".post_ledger_entry(@p::jsonb);", ("p", returnPosting)))
            {
                postCmd.Transaction = resolveTx;
                await postCmd.ExecuteNonQueryAsync();
            }
            await resolveTx.CommitAsync();
        }

        await using var services = BuildServices();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            eventId = "batch-pre-linked-out",
            isBatch = true,
            accountIds = new[] { _seed.ProviderAccountId },
            actions = new object[]
            {
                new { kind = "OutgoingTransfer", providerAccountId = _seed.ProviderAccountId, transactionId = "pre-out-1", amount = 40m, description = "Observed return transfer" }
            }
        });

        var ingest = await SendAsync(services, new ReceiveProviderWebhook("stripe", ValidHeaders(), payload, "transactions"));
        ingest.IsError.Should().BeFalse();

        var processed = await SendAsync(services, new ProcessWebhookEvent(ingest.Value.EventId));
        processed.IsError.Should().BeFalse();
        processed.Value.Outcome.Should().Be(WebhookProcessingOutcome.Duplicate);

        await using var connection = await OpenAsync();
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"ProviderTransactions\";")).Should().Be(2);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"ReconciliationFindings\";")).Should().Be(0);
    }

    [Fact]
    public async Task Multi_action_batch_applies_all_outcomes_atomically_and_converges_duplicate_movements()
    {
        await SeedCaptureAsync(includeLedgerAccounts: true);
        var secondAccountId = Guid.NewGuid();
        var secondRouteId = Guid.NewGuid();
        var unappliedSessionId = Guid.NewGuid();
        var expiredSessionId = Guid.NewGuid();
        await using (var conn = await OpenAsync())
        {
            await ExecuteAsync(conn, """
                INSERT INTO "Payments"."ProviderAccounts" ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
                VALUES (@acct2,'stripe','Test','acct-2','Active','kv/stripe2','kv/hook2',@now);
                INSERT INTO "Payments"."ProviderCurrencyRoutes" ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
                VALUES (@route2,@acct2,'USD','USD','Exact',true,0,0,0,false);
                INSERT INTO "Payments"."LedgerAccounts" ("Id","Name","Role","Type","Currency","TenantId","ProviderAccountId","IsActive","CreatedAt")
                VALUES
                    (@a2,'Provider Clearing 2','ProviderAsset','Asset','USD',NULL,@acct2,true,@now),
                    (@u2,'Unapplied Funds 2','UnappliedFunds','Liability','USD',NULL,@acct2,true,@now);
                INSERT INTO "Payments"."CheckoutSessions" ("Id","TenantId","UserId","ProductId","PriceId","ProviderCurrencyRouteId","Status","CreatedAt")
                VALUES
                    (@unappliedSession,@tenant,@user2,@product,@price,@route2,'Pending',@now),
                    (@expiredSession,@tenant,@user3,@product,@price,@route,'Pending',@now);
                """, ("acct2", secondAccountId), ("route2", secondRouteId),
                ("a2", Guid.NewGuid()), ("u2", Guid.NewGuid()),
                ("unappliedSession", unappliedSessionId), ("expiredSession", expiredSessionId),
                ("tenant", _seed.TenantId), ("user2", Guid.NewGuid()), ("user3", Guid.NewGuid()),
                ("product", _seed.ProductId), ("price", _seed.PriceId), ("route", _seed.RouteId),
                ("now", _seed.OccurredAt));
        }

        await using var services = BuildServices();
        var batchPayload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            eventId = "batch-mixed-1",
            isBatch = true,
            accountIds = new[] { _seed.ProviderAccountId, secondAccountId },
            actions = new object[]
            {
                new { kind = "ExactCapture", providerAccountId = _seed.ProviderAccountId, sessionId = _seed.CheckoutSessionId, transactionId = "cap-1", amount = 100m },
                new { kind = "UnappliedReceipt", providerAccountId = secondAccountId, sessionId = unappliedSessionId, expireLinkedSession = true, transactionId = "unapplied-1", amount = 45m, description = "Partial receipt 45 vs 100" },
                new { kind = "CheckoutExpired", providerAccountId = _seed.ProviderAccountId, sessionId = expiredSessionId },
                new { kind = "OutgoingTransfer", providerAccountId = secondAccountId, transactionId = "out-1", amount = 25m, description = "Unexpected outgoing transfer" },
                new { kind = "Ignored", reason = "heartbeat" }
            }
        });

        var ingest = await SendAsync(services, new ReceiveProviderWebhook("stripe", ValidHeaders(), batchPayload, "transactions"));
        ingest.IsError.Should().BeFalse();

        var processed = await SendAsync(services, new ProcessWebhookEvent(ingest.Value.EventId));
        processed.IsError.Should().BeFalse();
        processed.Value.Outcome.Should().Be(WebhookProcessingOutcome.Processed);

        await using var connection = await OpenAsync();
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"Purchases\";")).Should().Be(1);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"ProviderTransactions\";")).Should().Be(3);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"LedgerEntries\" WHERE \"Type\"='Capture';")).Should().Be(1);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"LedgerEntries\" WHERE \"Type\"='UnappliedReceipt';")).Should().Be(1);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"ReconciliationFindings\" WHERE \"Severity\"='Warning';")).Should().Be(2);
        (await ScalarAsync<string>(connection, "SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;", ("id", _seed.CheckoutSessionId))).Should().Be("Completed");
        (await ScalarAsync<string>(connection, "SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;", ("id", unappliedSessionId))).Should().Be("Expired");
        (await ScalarAsync<string>(connection, "SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;", ("id", expiredSessionId))).Should().Be("Expired");

        // Second delivery with overlapping movements + CheckoutExpired on already-Completed session converges idempotently
        var overlappingPayload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            eventId = "batch-overlap-2",
            isBatch = true,
            accountIds = new[] { _seed.ProviderAccountId, secondAccountId },
            actions = new object[]
            {
                new { kind = "ExactCapture", providerAccountId = _seed.ProviderAccountId, sessionId = _seed.CheckoutSessionId, transactionId = "cap-1", amount = 100m },
                new { kind = "UnappliedReceipt", providerAccountId = secondAccountId, sessionId = unappliedSessionId, expireLinkedSession = true, transactionId = "unapplied-1", amount = 45m, description = "Partial receipt 45 vs 100" },
                new { kind = "CheckoutExpired", providerAccountId = _seed.ProviderAccountId, sessionId = _seed.CheckoutSessionId },
                new { kind = "OutgoingTransfer", providerAccountId = secondAccountId, transactionId = "out-1", amount = 25m, description = "Unexpected outgoing transfer" }
            }
        });
        var overlapIngest = await SendAsync(services, new ReceiveProviderWebhook("stripe", ValidHeaders(), overlappingPayload, "transactions"));
        var overlapResult = await SendAsync(services, new ProcessWebhookEvent(overlapIngest.Value.EventId));
        overlapResult.IsError.Should().BeFalse();
        overlapResult.Value.Outcome.Should().Be(WebhookProcessingOutcome.Duplicate);

        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"Purchases\";")).Should().Be(1);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"ProviderTransactions\";")).Should().Be(3);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"ReconciliationFindings\";")).Should().Be(2);
    }

    [Fact]
    public async Task Batch_failure_on_second_item_rolls_back_entire_batch_transaction_and_marks_webhook_failed()
    {
        await SeedCaptureAsync(includeLedgerAccounts: true);
        var secondAccountId = Guid.NewGuid();
        var secondRouteId = Guid.NewGuid();
        await using (var conn = await OpenAsync())
        {
            await ExecuteAsync(conn, """
                INSERT INTO "Payments"."ProviderAccounts" ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
                VALUES (@acct2,'stripe','Test','acct-2','Active','kv/stripe2','kv/hook2',@now);
                INSERT INTO "Payments"."ProviderCurrencyRoutes" ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
                VALUES (@route2,@acct2,'USD','USD','Exact',true,0,0,0,false);
                """, ("acct2", secondAccountId), ("route2", secondRouteId), ("now", _seed.OccurredAt));
        }

        await using var services = BuildServices();
        var failingBatch = JsonSerializer.SerializeToUtf8Bytes(new
        {
            eventId = "batch-rollback-1",
            isBatch = true,
            accountIds = new[] { _seed.ProviderAccountId, secondAccountId },
            actions = new object[]
            {
                new { kind = "ExactCapture", providerAccountId = _seed.ProviderAccountId, sessionId = _seed.CheckoutSessionId, transactionId = "cap-rollback-1", amount = 100m },
                // secondAccountId has no structural LedgerAccounts -> fails inside batch transaction after ExactCapture already ran!
                new { kind = "UnappliedReceipt", providerAccountId = secondAccountId, transactionId = "unapplied-fail-1", amount = 30m, description = "Should roll back item 1 too" }
            }
        });

        var ingest = await SendAsync(services, new ReceiveProviderWebhook("stripe", ValidHeaders(), failingBatch, "transactions"));
        ingest.IsError.Should().BeFalse();

        var processed = await SendAsync(services, new ProcessWebhookEvent(ingest.Value.EventId));
        processed.IsError.Should().BeTrue();
        processed.FirstError.Code.Should().Be("Webhook.StructuralAccountsMissing");

        await using var connection = await OpenAsync();
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"Purchases\";")).Should().Be(0);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"ProviderTransactions\";")).Should().Be(0);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"LedgerEntries\";")).Should().Be(0);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"PaymentsAuditLogs\";")).Should().Be(0);
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"ReconciliationFindings\";")).Should().Be(0);
        (await ScalarAsync<string>(connection, "SELECT \"Status\" FROM \"Payments\".\"CheckoutSessions\" WHERE \"Id\"=@id;", ("id", _seed.CheckoutSessionId))).Should().Be("Pending");
        (await ScalarAsync<string>(connection, "SELECT \"ProcessingOutcome\" FROM \"Payments\".\"WebhookEvents\" WHERE \"Id\"=@id;", ("id", ingest.Value.EventId))).Should().Be("Failed");
        (await OutboxCountAsync(connection, nameof(AlphaZero.Modules.Payments.IntegrationEvents.PurchaseActivatedIntegrationEvent))).Should().Be(0);
    }

    private ServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(options => options.UseNpgsql(ConnectionString));
        services.AddMassTransit(configuration =>
        {
            configuration.AddEntityFrameworkOutbox<AppDbContext>(outbox =>
            {
                outbox.UsePostgres(false);
                outbox.UseBusOutbox();
                outbox.QueryDelay = TimeSpan.FromSeconds(5);
            });
            configuration.UsingInMemory((context, bus) => bus.ConfigureEndpoints(context));
        });
        services.AddScoped<IProviderEventNormalizer>(_ => new FakeProviderEventNormalizer(_seed));
        services.AddSingleton<AlphaZero.Shared.Domain.IClock, AlphaZero.Shared.Domain.Clock>();
        services.AddPaymentsPrivateInfrastructure(new ConfigurationBuilder().Build());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task<ErrorOr<T>> SendAsync<T>(ServiceProvider services, IRequest<ErrorOr<T>> request)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISender>().Send(request);
    }

    private async Task SeedCaptureAsync(bool includeLedgerAccounts)
    {
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, """
            INSERT INTO "Payments"."ProviderAccounts"
                ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
            VALUES (@provider,'stripe','Test','acct-workflow','Active','kv/stripe','kv/webhook',@now);
            INSERT INTO "Payments"."ProviderCurrencyRoutes"
                ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
            VALUES (@route,@provider,'USD','USD','Exact',true,0,0,0,false);
            INSERT INTO "Payments"."Products"
                ("Id","TenantId","ItemType","ItemId","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt")
            VALUES (@product,@tenant,'CoursePlan',@plan,@course,@arn,'Stored Course Title','Available',1,@now);
            INSERT INTO "Payments"."Prices"
                ("Id","TenantId","ProductId","Amount","Currency","IsActive","CreatedByUserId","CreatedAt")
            VALUES (@price,@tenant,@product,100.00,'USD',true,@actor,@now);
            INSERT INTO "Payments"."AcademyPaymentSettings"
                ("Id","TenantId","OnlineSellingEnabled","CommissionShare","CreatedAt")
            VALUES (@settings,@tenant,true,0.2500,@now);
            INSERT INTO "Payments"."CheckoutSessions"
                ("Id","TenantId","UserId","ProductId","PriceId","ProviderCurrencyRouteId","Status","CreatedAt")
            VALUES (@session,@tenant,@user,@product,@price,@route,'Pending',@now);
            """, ("provider", _seed.ProviderAccountId), ("route", _seed.RouteId),
            ("product", _seed.ProductId), ("tenant", _seed.TenantId), ("plan", _seed.PlanId),
            ("course", _seed.CourseId), ("arn", _seed.TargetResourceArn), ("price", _seed.PriceId),
            ("actor", Guid.NewGuid()), ("settings", Guid.NewGuid()), ("session", _seed.CheckoutSessionId),
            ("user", _seed.UserId), ("now", _seed.OccurredAt));

        if (!includeLedgerAccounts) return;
        await ExecuteAsync(connection, """
            INSERT INTO "Payments"."LedgerAccounts"
                ("Id","Name","Role","Type","Currency","TenantId","ProviderAccountId","IsActive","CreatedAt")
            VALUES
                (@asset,'Provider Clearing','ProviderAsset','Asset','USD',NULL,@provider,true,@now),
                (@revenue,'Platform Revenue','PlatformRevenue','Income','USD',NULL,@provider,true,@now),
                (@fees,'Provider Fees','ProviderFees','Expense','USD',NULL,@provider,true,@now),
                (@unapplied,'Unapplied Funds','UnappliedFunds','Liability','USD',NULL,@provider,true,@now),
                (@payable,'Academy Payable','AcademyPayable','Liability','USD',@tenant,@provider,true,@now);
            """, ("asset", Guid.NewGuid()), ("revenue", Guid.NewGuid()), ("fees", Guid.NewGuid()),
            ("unapplied", Guid.NewGuid()), ("payable", Guid.NewGuid()), ("tenant", _seed.TenantId), ("provider", _seed.ProviderAccountId),
            ("now", _seed.OccurredAt));
    }

    private byte[] Payload(string eventId, decimal amount = 100m) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        eventId,
        transactionId = "movement-1",
        amount
    });

    private static IReadOnlyDictionary<string, string> ValidHeaders() =>
        new Dictionary<string, string> { ["signature"] = "valid" };

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<long> OutboxCountAsync(NpgsqlConnection connection, string messageType) =>
        await ScalarAsync<long>(connection,
            "SELECT count(*) FROM \"Payments\".\"OutboxMessage\" WHERE \"MessageType\" LIKE @type;",
            ("type", $"%{messageType}%"));

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = CreateCommand(connection, sql, parameters);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<T?> NullableScalarAsync<T>(NpgsqlConnection connection, string sql,
        params (string Name, object Value)[] parameters) where T : struct
    {
        await using var command = CreateCommand(connection, sql, parameters);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : (T)value;
    }

    private static async Task<string?> NullableStringAsync(NpgsqlConnection connection, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = CreateCommand(connection, sql, parameters);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : (string)value;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = CreateCommand(connection, sql, parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static NpgsqlCommand CreateCommand(NpgsqlConnection connection, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static PostgreSqlContainer? BuildContainerIfNeeded() =>
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PAYMENTS_TEST_CONNECTION_STRING"))
            ? new PostgreSqlBuilder()
                .WithImage("postgres:16.1-alpine3.19")
                .WithDatabase("payments_workflow_test")
                .WithUsername("postgres")
                .WithPassword("postgres")
                .Build()
            : null;

    private sealed class WorkflowSeed
    {
        public Guid TenantId { get; } = Guid.NewGuid();
        public Guid UserId { get; } = Guid.NewGuid();
        public Guid CourseId { get; } = Guid.NewGuid();
        public Guid PlanId { get; } = Guid.NewGuid();
        public Guid ProductId { get; } = Guid.NewGuid();
        public Guid PriceId { get; } = Guid.NewGuid();
        public Guid ProviderAccountId { get; } = Guid.NewGuid();
        public Guid RouteId { get; } = Guid.NewGuid();
        public Guid CheckoutSessionId { get; } = Guid.NewGuid();
        public DateTime OccurredAt { get; } = TruncateToMicroseconds(DateTime.UtcNow);
        public string TargetResourceArn => $"az:course:{TenantId:D}:course/{CourseId:D}/plan/{PlanId:D}";

        private static DateTime TruncateToMicroseconds(DateTime value) =>
            value.AddTicks(-(value.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    private sealed class FakeProviderEventNormalizer(WorkflowSeed seed) : IProviderEventNormalizer
    {
        public string ProviderName => "stripe";

        public Task<ErrorOr<VerifiedProviderWebhook>> VerifyAsync(IReadOnlyDictionary<string, string> headers,
            ReadOnlyMemory<byte> rawBody, string? callbackEventType, CancellationToken cancellationToken)
        {
            if (!headers.TryGetValue("signature", out var signature) || signature != "valid")
                return Task.FromResult<ErrorOr<VerifiedProviderWebhook>>(
                    Error.Unauthorized("Webhook.InvalidSignature", "Webhook signature is invalid."));
            using var document = JsonDocument.Parse(rawBody);
            var root = document.RootElement;
            var externalEventId = root.GetProperty("eventId").GetString()!;
            var isBatch = root.TryGetProperty("isBatch", out var isBatchEl) && isBatchEl.GetBoolean();
            var externalObjectId = root.TryGetProperty("externalObjectId", out var objEl)
                ? objEl.GetString()
                : (isBatch ? null : "object-1");
            IReadOnlyList<Guid>? accountIds = root.TryGetProperty("accountIds", out var acctsEl)
                ? acctsEl.EnumerateArray().Select(e => e.GetGuid()).ToArray()
                : null;
            var distinctCount = accountIds?.Distinct().Count() ?? 1;
            Guid? providerAccountId = isBatch
                ? (distinctCount == 1 ? accountIds![0] : null)
                : seed.ProviderAccountId;
            var eventType = callbackEventType ?? "capture.completed";

            return Task.FromResult<ErrorOr<VerifiedProviderWebhook>>(new VerifiedProviderWebhook(
                providerAccountId, externalEventId, eventType, externalObjectId,
                ProviderEnvironment.Test, false, accountIds, isBatch));
        }

        public Task<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>> NormalizeAsync(StoredProviderWebhook webhook,
            CancellationToken cancellationToken)
        {
            using var document = JsonDocument.Parse(webhook.PayloadJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("actions", out var actionsEl))
            {
                var transactionId = root.GetProperty("transactionId").GetString()!;
                var amount = root.TryGetProperty("amount", out var amountElement)
                    ? amountElement.GetDecimal()
                    : 100m;
                IReadOnlyList<NormalizedWebhookAction> single =
                [
                    new NormalizedWebhookAction.ExactCapture(
                        seed.CheckoutSessionId, seed.ProviderAccountId, transactionId,
                        "payment-1", "object-1", amount, "USD", 1m, amount, "USD", null,
                        seed.OccurredAt, false)
                ];
                return Task.FromResult<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>>(single.ToErrorOr());
            }

            var actions = new List<NormalizedWebhookAction>();
            foreach (var item in actionsEl.EnumerateArray())
            {
                var kind = item.GetProperty("kind").GetString()!;
                switch (kind)
                {
                    case "ExactCapture":
                        var capAmount = item.GetProperty("amount").GetDecimal();
                        actions.Add(new NormalizedWebhookAction.ExactCapture(
                            item.GetProperty("sessionId").GetGuid(),
                            item.GetProperty("providerAccountId").GetGuid(),
                            item.GetProperty("transactionId").GetString()!,
                            "payment-1", "object-1", capAmount, "USD", 1m, capAmount, "USD", null,
                            seed.OccurredAt, false));
                        break;
                    case "UnappliedReceipt":
                        actions.Add(new NormalizedWebhookAction.UnappliedReceipt(
                            item.GetProperty("providerAccountId").GetGuid(),
                            item.GetProperty("transactionId").GetString()!,
                            null, null,
                            AlphaZero.Modules.Payments.Domain.Finance.ProviderTransactionType.Transfer,
                            item.GetProperty("amount").GetDecimal(), "USD", 0m, seed.OccurredAt,
                            item.GetProperty("description").GetString()!, "PartialPayment",
                            item.TryGetProperty("sessionId", out var sEl) ? sEl.GetGuid() : null,
                            item.TryGetProperty("expireLinkedSession", out var expEl) && expEl.GetBoolean()));
                        break;
                    case "CheckoutExpired":
                        actions.Add(new NormalizedWebhookAction.CheckoutExpired(
                            item.GetProperty("sessionId").GetGuid(),
                            item.GetProperty("providerAccountId").GetGuid(),
                            null, seed.OccurredAt));
                        break;
                    case "OutgoingTransfer":
                        actions.Add(new NormalizedWebhookAction.OutgoingTransfer(
                            item.GetProperty("providerAccountId").GetGuid(),
                            item.GetProperty("transactionId").GetString()!,
                            null, null,
                            item.GetProperty("amount").GetDecimal(), "USD", 0m, seed.OccurredAt,
                            item.GetProperty("description").GetString()));
                        break;
                    case "Ignored":
                        actions.Add(new NormalizedWebhookAction.Ignored(
                            item.TryGetProperty("reason", out var rEl) ? rEl.GetString() : null));
                        break;
                }
            }

            return Task.FromResult<ErrorOr<IReadOnlyList<NormalizedWebhookAction>>>(actions);
        }
    }
}
