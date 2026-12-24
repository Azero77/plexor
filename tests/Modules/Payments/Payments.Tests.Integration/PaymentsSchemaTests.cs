using FluentAssertions;
using Npgsql;
using Testcontainers.PostgreSql;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Migrations;
using Xunit;

namespace Payments.Tests.Integration;

public sealed class PaymentsSchemaTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer? _postgres = BuildContainerIfNeeded();
    private string ConnectionString => Environment.GetEnvironmentVariable("PAYMENTS_TEST_CONNECTION_STRING")
                                      ?? _postgres!.GetConnectionString();

    public async Task InitializeAsync()
    {
        if (_postgres is not null)
        {
            await _postgres.StartAsync();
        }
        else
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("DROP SCHEMA IF EXISTS \"Payments\" CASCADE;", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    public async Task DisposeAsync()
    {
        if (_postgres is not null)
        {
            await _postgres.DisposeAsync();
        }
    }

    private static PostgreSqlContainer? BuildContainerIfNeeded()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PAYMENTS_TEST_CONNECTION_STRING")))
        {
            return null;
        }

        return new PostgreSqlBuilder()
            .WithImage("postgres:16.1-alpine3.19")
            .WithDatabase("payments_test")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .Build();
    }

    [Fact]
    public async Task Initial_migration_is_tracked_repeatable_and_contains_required_schema()
    {
        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);

        await using var connection = await OpenAsync();
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'Payments' AND table_type = 'BASE TABLE';"))
            .Should().Be(29);
        (await ScalarAsync<string[]>(connection, "SELECT array_agg(\"MigrationId\" ORDER BY \"MigrationId\") FROM \"Payments\".\"__PaymentsMigrationHistory\";"))
            .Should().Equal(
                PaymentsSqlMigrationRunner.InitialMigrationId,
                "20261121181625_AddPaymentsOutboxTables",
                PaymentsSqlMigrationRunner.Slice3MigrationId,
                PaymentsSqlMigrationRunner.Slice3ApplyUnappliedTargetIntentMigrationId,
                PaymentsSqlMigrationRunner.Slice4MigrationId,
                PaymentsSqlMigrationRunner.Slice5MigrationId);
        (await ScalarAsync<bool>(connection, "SELECT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'Payments' AND table_name = 'PaymentReviewCases' AND column_name = 'ResolutionProviderTransactionId' AND is_nullable = 'YES');"))
            .Should().BeTrue();
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'Payments' AND table_name = 'PaymentReviewCases' AND column_name IN ('TargetUserId','TargetProductId','TargetPriceId','TargetProviderCurrencyRouteId') AND is_nullable = 'YES';"))
            .Should().Be(4);
        (await ScalarAsync<bool>(connection, "SELECT to_regclass('\"Payments\".\"UQ_PaymentReviewCases_ResolutionProviderTransactionId\"') IS NOT NULL;"))
            .Should().BeTrue();
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"Currencies\";"))
            .Should().Be(AlphaZero.Modules.Payments.Domain.Ledger.Money.SupportedCurrencies.Count);
        (await ScalarAsync<bool>(connection, "SELECT \"Payments\".enforce_minor_units(14.99, 'CAD') AND \"Payments\".enforce_minor_units(1500, 'JPY') AND NOT \"Payments\".enforce_minor_units(1500.5, 'JPY') AND \"Payments\".enforce_minor_units(12.345, 'JOD');"))
            .Should().BeTrue();
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"PaymentProviders\" WHERE NOT \"IsEnabled\";"))
            .Should().Be(2);
        (await ScalarAsync<bool>(connection, "SELECT has_table_privilege('payments_runtime', '\"Payments\".\"Prices\"', 'INSERT');"))
            .Should().BeTrue();
        (await ScalarAsync<long>(connection, "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'Payments' AND table_name IN ('InboxState','OutboxState','OutboxMessage');"))
            .Should().Be(3);
        (await ScalarAsync<bool>(connection, "SELECT has_table_privilege('payments_runtime', '\"Payments\".\"InboxState\"', 'SELECT,INSERT,UPDATE,DELETE');"))
            .Should().BeTrue();
        (await ScalarAsync<bool>(connection, "SELECT has_sequence_privilege('payments_runtime', '\"Payments\".\"InboxState_Id_seq\"', 'USAGE');"))
            .Should().BeTrue();
        (await ScalarAsync<bool>(connection, "SELECT to_regclass('\"Payments\".\"UQ_CheckoutSessions_User_Product_Pending\"') IS NOT NULL;"))
            .Should().BeTrue();
        (await ScalarAsync<string>(connection, "SELECT pg_get_expr(indpred, indrelid) FROM pg_index WHERE indexrelid = '\"Payments\".\"UQ_CheckoutSessions_User_Product_Pending\"'::regclass;"))
            .Should().Contain("Pending");
    }

    [Fact]
    public async Task Prices_enforce_currency_scale_reference_and_single_active_offer()
    {
        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
        await using var connection = await OpenAsync();
        var tenant = Guid.NewGuid();
        var product = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"Products\" (\"Id\",\"TenantId\",\"ItemId\",\"ParentContainerId\",\"TargetResourceArn\",\"Title\",\"SourceVersion\",\"CreatedAt\") VALUES (@id,@tenant,@item,@parent,'arn:test','Product',1,@now);",
            ("id", product), ("tenant", tenant), ("item", Guid.NewGuid()), ("parent", Guid.NewGuid()), ("now", now));

        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"Prices\" (\"Id\",\"TenantId\",\"ProductId\",\"Amount\",\"Currency\",\"IsActive\",\"CreatedByUserId\",\"CreatedAt\") VALUES (@id,@tenant,@product,12.34,'USD',true,@user,@now);",
            ("id", Guid.NewGuid()), ("tenant", tenant), ("product", product), ("user", Guid.NewGuid()), ("now", now));
        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"Prices\" (\"Id\",\"TenantId\",\"ProductId\",\"Amount\",\"Currency\",\"IsActive\",\"CreatedByUserId\",\"CreatedAt\") VALUES (@id,@tenant,@product,5.00,'USD',true,@user,@now);",
            ("id", Guid.NewGuid()), ("tenant", tenant), ("product", product), ("user", Guid.NewGuid()), ("now", now));
        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"Prices\" (\"Id\",\"TenantId\",\"ProductId\",\"Amount\",\"Currency\",\"IsActive\",\"CreatedByUserId\",\"CreatedAt\") VALUES (@id,@tenant,@product,12.3456,'USD',true,@user,@now);",
            ("id", Guid.NewGuid()), ("tenant", tenant), ("product", product), ("user", Guid.NewGuid()), ("now", now));
        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"Prices\" (\"Id\",\"TenantId\",\"ProductId\",\"Amount\",\"Currency\",\"IsActive\",\"CreatedByUserId\",\"CreatedAt\") VALUES (@id,@tenant,@product,1.00,'ZZZ',true,@user,@now);",
            ("id", Guid.NewGuid()), ("tenant", tenant), ("product", product), ("user", Guid.NewGuid()), ("now", now));

        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"Prices\";"))
            .Should().Be(1);
    }

    [Fact]
    public async Task Checkout_session_requires_active_price_matching_tenant_and_enabled_currency_route()
    {
        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
        await using var connection = await OpenAsync();
        var now = DateTimeOffset.UtcNow;
        var tenant = Guid.NewGuid();
        var product = Guid.NewGuid();
        var price = Guid.NewGuid();
        var providerAccount = Guid.NewGuid();
        var enabledRoute = Guid.NewGuid();
        var disabledRoute = Guid.NewGuid();

        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderAccounts\" (\"Id\",\"ProviderName\",\"Environment\",\"ExternalAccountId\",\"Status\",\"CredentialSecretName\",\"WebhookSecretName\",\"CreatedAt\") VALUES (@id,'stripe','Test','checkout-test','Active','kv/stripe','kv/hook',@now);",
            ("id", providerAccount), ("now", now));
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderCurrencyRoutes\" (\"Id\",\"ProviderAccountId\",\"IntegrationCurrency\",\"SettlementCurrency\",\"PresentmentMode\",\"IsEnabled\",\"ShortHoldDays\",\"ReserveRate\",\"DisputeHoldDays\",\"RequiresDailyReconciliation\") VALUES (@enabled,@provider,'USD','USD','Exact',true,0,0,0,false),(@disabled,@provider,'SYP','SYP','Exact',false,0,0,0,false);",
            ("enabled", enabledRoute), ("disabled", disabledRoute), ("provider", providerAccount));
        var historicalMovementId = Guid.NewGuid();
        await ExecuteAsync(connection, "SET ROLE payments_runtime;");
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderTransactions\" (\"Id\",\"ProviderAccountId\",\"ExternalTransactionId\",\"Type\",\"Direction\",\"Amount\",\"Currency\",\"OccurredAt\") VALUES (@id,@provider,'historical-disabled-route','Capture','Incoming',1.00,'SYP',@now);",
            ("id", historicalMovementId), ("provider", providerAccount), ("now", now));
        await ExecuteAsync(connection, "RESET ROLE;");

        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"Products\" (\"Id\",\"TenantId\",\"ItemId\",\"ParentContainerId\",\"TargetResourceArn\",\"Title\",\"SourceVersion\",\"CreatedAt\") VALUES (@id,@tenant,@item,@parent,'arn:checkout','Checkout Product',1,@now);",
            ("id", product), ("tenant", tenant), ("item", Guid.NewGuid()), ("parent", Guid.NewGuid()), ("now", now));
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"Prices\" (\"Id\",\"TenantId\",\"ProductId\",\"Amount\",\"Currency\",\"IsActive\",\"CreatedByUserId\",\"CreatedAt\") VALUES (@id,@tenant,@product,9.99,'USD',true,@user,@now);",
            ("id", price), ("tenant", tenant), ("product", product), ("user", Guid.NewGuid()), ("now", now));

        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"CheckoutSessions\" (\"Id\",\"TenantId\",\"UserId\",\"ProductId\",\"PriceId\",\"ProviderCurrencyRouteId\",\"Status\",\"CreatedAt\") VALUES (@id,@tenant,@user,@product,@price,@route,'Pending',@now);",
            ("id", Guid.NewGuid()), ("tenant", tenant), ("user", Guid.NewGuid()), ("product", product), ("price", price), ("route", enabledRoute), ("now", now));

        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"CheckoutSessions\" (\"Id\",\"TenantId\",\"UserId\",\"ProductId\",\"PriceId\",\"ProviderCurrencyRouteId\",\"Status\",\"CreatedAt\") VALUES (@id,@tenant,@user,@product,@price,@route,'Pending',@now);",
            "23514", ("id", Guid.NewGuid()), ("tenant", tenant), ("user", Guid.NewGuid()), ("product", product), ("price", price), ("route", disabledRoute), ("now", now));
        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"CheckoutSessions\" (\"Id\",\"TenantId\",\"UserId\",\"ProductId\",\"PriceId\",\"ProviderCurrencyRouteId\",\"Status\",\"CreatedAt\") VALUES (@id,@tenant,@user,@product,@price,@route,'Pending',@now);",
            "23514", ("id", Guid.NewGuid()), ("tenant", Guid.NewGuid()), ("user", Guid.NewGuid()), ("product", product), ("price", price), ("route", enabledRoute), ("now", now));

        await ExecuteAsync(connection,
            "UPDATE \"Payments\".\"Prices\" SET \"IsActive\"=false, \"ArchivedAt\"=@now WHERE \"Id\"=@id;",
            ("id", price), ("now", now));
        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"CheckoutSessions\" (\"Id\",\"TenantId\",\"UserId\",\"ProductId\",\"PriceId\",\"ProviderCurrencyRouteId\",\"Status\",\"CreatedAt\") VALUES (@id,@tenant,@user,@product,@price,@route,'Pending',@now);",
            "23514", ("id", Guid.NewGuid()), ("tenant", tenant), ("user", Guid.NewGuid()), ("product", product), ("price", price), ("route", enabledRoute), ("now", now));
    }

    [Fact]
    public async Task Ledger_posting_function_writes_balanced_entry_and_rejects_sub_minor_unit_lines()
    {
        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
        await using var connection = await OpenAsync();
        var now = DateTimeOffset.UtcNow;
        now = now.AddTicks(-(now.Ticks % 10));
        var providerAccount = Guid.NewGuid();
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderAccounts\" (\"Id\",\"ProviderName\",\"Environment\",\"ExternalAccountId\",\"Status\",\"CredentialSecretName\",\"WebhookSecretName\",\"CreatedAt\") VALUES (@id,'stripe','Test','acct_test','Active','kv/stripe','kv/stripe-hook',@now);",
            ("id", providerAccount), ("now", now));
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderCurrencyRoutes\" (\"Id\",\"ProviderAccountId\",\"IntegrationCurrency\",\"SettlementCurrency\",\"PresentmentMode\",\"IsEnabled\",\"ShortHoldDays\",\"ReserveRate\",\"DisputeHoldDays\",\"RequiresDailyReconciliation\") VALUES (@id,@provider,'USD','USD','Adaptive',true,14,0.1,120,false);",
            ("id", Guid.NewGuid()), ("provider", providerAccount));
        var providerAsset = Guid.NewGuid();
        var bank = Guid.NewGuid();
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"LedgerAccounts\" (\"Id\",\"Name\",\"Role\",\"Type\",\"Currency\",\"ProviderAccountId\",\"IsActive\",\"CreatedAt\") VALUES (@asset,'Provider Clearing','ProviderAsset','Asset','USD',@provider,true,@now), (@bank,'Bank Account','Bank','Asset','USD',NULL,true,@now);",
            ("asset", providerAsset), ("bank", bank), ("provider", providerAccount), ("now", now));
        var transactionId = Guid.NewGuid();
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderTransactions\" (\"Id\",\"ProviderAccountId\",\"ExternalTransactionId\",\"Type\",\"Direction\",\"Amount\",\"Currency\",\"OccurredAt\") VALUES (@id,@provider,'payout-1','Payout','Outgoing',20.00,'USD',@now);",
            ("id", transactionId), ("provider", providerAccount), ("now", now));

        var entryId = Guid.NewGuid();
        var effectiveAt = now.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ");
        var posting = $$"""
            {"entry":{"id":"{{entryId}}","type":"ProviderPayout","providerAccountId":"{{providerAccount}}","providerTransactionId":"{{transactionId}}","effectiveAt":"{{effectiveAt}}"},"lines":[{"id":"{{Guid.NewGuid()}}","accountId":"{{bank}}","direction":"Debit","amount":20.00,"currency":"USD"},{"id":"{{Guid.NewGuid()}}","accountId":"{{providerAsset}}","direction":"Credit","amount":20.00,"currency":"USD"}]}
            """;
        await ExecuteAsync(connection, "SET ROLE payments_runtime;");
        await ExecuteAsync(connection, "SELECT \"Payments\".post_ledger_entry(@posting::jsonb);", ("posting", posting));
        await ExecuteAsync(connection, "RESET ROLE;");
        (await ScalarAsync<decimal>(connection,
            "SELECT sum(\"Amount\") FILTER (WHERE \"Direction\"='Debit') FROM \"Payments\".\"LedgerLines\" WHERE \"EntryId\"=@id;", ("id", entryId)))
            .Should().Be(20m);

        var badMovementId = Guid.NewGuid();
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderTransactions\" (\"Id\",\"ProviderAccountId\",\"ExternalTransactionId\",\"Type\",\"Direction\",\"Amount\",\"Currency\",\"OccurredAt\") VALUES (@id,@provider,'payout-2','Payout','Outgoing',20.00,'USD',@now);",
            ("id", badMovementId), ("provider", providerAccount), ("now", now));
        var badPosting = $$"""
            {"entry":{"id":"{{Guid.NewGuid()}}","type":"ProviderPayout","providerAccountId":"{{providerAccount}}","providerTransactionId":"{{badMovementId}}","effectiveAt":"{{effectiveAt}}"},"lines":[{"id":"{{Guid.NewGuid()}}","accountId":"{{bank}}","direction":"Debit","amount":20.001,"currency":"USD"},{"id":"{{Guid.NewGuid()}}","accountId":"{{providerAsset}}","direction":"Credit","amount":20.001,"currency":"USD"}]}
            """;
        await ExecuteAsync(connection, "SET ROLE payments_runtime;");
        await ThrowsPostgresAsync(connection, "SELECT \"Payments\".post_ledger_entry(@posting::jsonb);", "23514", ("posting", badPosting));
        await ExecuteAsync(connection, "RESET ROLE;");
    }

    [Fact]
    public async Task Runtime_role_cannot_insert_ledger_directly_and_public_cannot_post()
    {
        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
        await using var connection = await OpenAsync();
        (await ScalarAsync<bool>(connection, "SELECT has_table_privilege('payments_runtime', '\"Payments\".\"LedgerEntries\"', 'INSERT');"))
            .Should().BeFalse();
        (await ScalarAsync<bool>(connection, "SELECT has_function_privilege('payments_runtime', '\"Payments\".post_ledger_entry(jsonb)', 'EXECUTE');"))
            .Should().BeTrue();
        (await ScalarAsync<bool>(connection, "SELECT has_function_privilege('public', '\"Payments\".post_ledger_entry(jsonb)', 'EXECUTE');"))
            .Should().BeFalse();

        await ExecuteAsync(connection, "SET ROLE payments_runtime;");
        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"LedgerEntries\" (\"Id\",\"Type\") VALUES (gen_random_uuid(),'ManualAdjustment');",
            "42501");
        await ExecuteAsync(connection, "RESET ROLE;");
    }

    [Fact]
    public async Task Slice3_review_case_keeps_incoming_movement_immutable_and_sets_resolution_movement_once()
    {
        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
        await using var connection = await OpenAsync();
        var now = DateTimeOffset.UtcNow;
        now = now.AddTicks(-(now.Ticks % 10));
        var effectiveAt = now.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ");

        var providerAccount = Guid.NewGuid();
        var providerAsset = Guid.NewGuid();
        var unappliedFunds = Guid.NewGuid();
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderAccounts\" (\"Id\",\"ProviderName\",\"Environment\",\"ExternalAccountId\",\"Status\",\"CredentialSecretName\",\"WebhookSecretName\",\"CreatedAt\") VALUES (@id,'sham-cash','Live','sc-acct-1','Active','ssm/sc','ssm/sc-hook',@now);",
            ("id", providerAccount), ("now", now));
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderCurrencyRoutes\" (\"Id\",\"ProviderAccountId\",\"IntegrationCurrency\",\"SettlementCurrency\",\"PresentmentMode\",\"IsEnabled\",\"ShortHoldDays\",\"ReserveRate\",\"DisputeHoldDays\",\"RequiresDailyReconciliation\") VALUES (@id,@provider,'USD','USD','Exact',true,0,0,0,true);",
            ("id", Guid.NewGuid()), ("provider", providerAccount));
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"LedgerAccounts\" (\"Id\",\"Name\",\"Role\",\"Type\",\"Currency\",\"ProviderAccountId\",\"IsActive\",\"CreatedAt\") VALUES (@asset,'ShamCash Wallet','ProviderAsset','Asset','USD',@provider,true,@now),(@unapplied,'Unapplied Funds','UnappliedFunds','Liability','USD',@provider,true,@now);",
            ("asset", providerAsset), ("unapplied", unappliedFunds), ("provider", providerAccount), ("now", now));

        var incomingId = Guid.NewGuid();
        var incoming2Id = Guid.NewGuid();
        var outgoingReturnId = Guid.NewGuid();
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderTransactions\" (\"Id\",\"ProviderAccountId\",\"ExternalTransactionId\",\"Type\",\"Direction\",\"Amount\",\"Currency\",\"OccurredAt\") VALUES (@in1,@provider,'sc-in-1','Transfer','Incoming',50.00,'USD',@now),(@in2,@provider,'sc-in-2','Transfer','Incoming',50.00,'USD',@now),(@out1,@provider,'sc-out-1','Transfer','Outgoing',50.00,'USD',@now);",
            ("in1", incomingId), ("in2", incoming2Id), ("out1", outgoingReturnId), ("provider", providerAccount), ("now", now));

        var makerId = Guid.NewGuid();
        var checkerId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        var secondCaseId = Guid.NewGuid();

        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"PaymentReviewCases\" (\"Id\",\"ProviderAccountId\",\"ProviderTransactionId\",\"ResolutionProviderTransactionId\",\"Amount\",\"Currency\",\"Type\",\"Status\",\"OpenedByUserId\",\"EvidenceReference\",\"CreatedAt\") VALUES (@id,@provider,@in1,@out1,50.00,'USD','UnappliedReturn','Open',@maker,'ev-1',@now);",
            "23514", ("id", caseId), ("provider", providerAccount), ("in1", incomingId), ("out1", outgoingReturnId), ("maker", makerId), ("now", now));

        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"PaymentReviewCases\" (\"Id\",\"ProviderAccountId\",\"ProviderTransactionId\",\"Amount\",\"Currency\",\"Type\",\"Status\",\"OpenedByUserId\",\"EvidenceReference\",\"CreatedAt\") VALUES (@id,@provider,@in1,50.00,'USD','UnappliedReturn','Open',@maker,'ev-1',@now),(@id2,@provider,@in2,50.00,'USD','UnappliedReturn','Open',@maker,'ev-2',@now);",
            ("id", caseId), ("id2", secondCaseId), ("provider", providerAccount), ("in1", incomingId), ("in2", incoming2Id), ("maker", makerId), ("now", now));

        await ExecuteAsync(connection,
            "UPDATE \"Payments\".\"PaymentReviewCases\" SET \"Status\"='Approved', \"ApprovedByUserId\"=@checker WHERE \"Id\"=@id;",
            ("id", caseId), ("checker", checkerId));
        await ExecuteAsync(connection,
            "UPDATE \"Payments\".\"PaymentReviewCases\" SET \"Status\"='Approved', \"ApprovedByUserId\"=@checker WHERE \"Id\"=@id;",
            ("id", secondCaseId), ("checker", checkerId));

        await ThrowsPostgresAsync(connection,
            "UPDATE \"Payments\".\"PaymentReviewCases\" SET \"Status\"='Resolved', \"ProviderTransactionId\"=@out1, \"ResolutionProviderTransactionId\"=@out1, \"ResolvedAt\"=@now, \"Resolution\"='overwrite attempted' WHERE \"Id\"=@id;",
            "55000", ("id", caseId), ("out1", outgoingReturnId), ("now", now));

        await using var tx = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, tx,
            "UPDATE \"Payments\".\"PaymentReviewCases\" SET \"Status\"='Resolved', \"ResolutionProviderTransactionId\"=@out1, \"ResolvedAt\"=@now, \"Resolution\"='returned' WHERE \"Id\"=@id;",
            ("id", caseId), ("out1", outgoingReturnId), ("now", now));

        var wrongRefPosting = $$"""
            {"entry":{"id":"{{Guid.NewGuid()}}","type":"ReturnUnappliedFunds","providerAccountId":"{{providerAccount}}","providerTransactionId":"{{incomingId}}","paymentReviewCaseId":"{{caseId}}","effectiveAt":"{{effectiveAt}}"},"lines":[{"id":"{{Guid.NewGuid()}}","accountId":"{{unappliedFunds}}","direction":"Debit","amount":50.00,"currency":"USD"},{"id":"{{Guid.NewGuid()}}","accountId":"{{providerAsset}}","direction":"Credit","amount":50.00,"currency":"USD"}]}
            """;
        await ThrowsPostgresAsync(connection, tx, "SELECT \"Payments\".post_ledger_entry(@posting::jsonb);", "23514", ("posting", wrongRefPosting));
        await tx.RollbackAsync();

        await using var validTx = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, validTx,
            "UPDATE \"Payments\".\"PaymentReviewCases\" SET \"Status\"='Resolved', \"ResolutionProviderTransactionId\"=@out1, \"ResolvedAt\"=@now, \"Resolution\"='returned' WHERE \"Id\"=@id;",
            ("id", caseId), ("out1", outgoingReturnId), ("now", now));
        var validReturnPosting = $$"""
            {"entry":{"id":"{{Guid.NewGuid()}}","type":"ReturnUnappliedFunds","providerAccountId":"{{providerAccount}}","providerTransactionId":"{{outgoingReturnId}}","paymentReviewCaseId":"{{caseId}}","effectiveAt":"{{effectiveAt}}"},"lines":[{"id":"{{Guid.NewGuid()}}","accountId":"{{unappliedFunds}}","direction":"Debit","amount":50.00,"currency":"USD"},{"id":"{{Guid.NewGuid()}}","accountId":"{{providerAsset}}","direction":"Credit","amount":50.00,"currency":"USD"}]}
            """;
        await ExecuteAsync(connection, validTx, "SELECT \"Payments\".post_ledger_entry(@posting::jsonb);", ("posting", validReturnPosting));
        await validTx.CommitAsync();

        (await ScalarAsync<Guid>(connection, "SELECT \"ProviderTransactionId\" FROM \"Payments\".\"PaymentReviewCases\" WHERE \"Id\"=@id;", ("id", caseId)))
            .Should().Be(incomingId);
        (await ScalarAsync<Guid>(connection, "SELECT \"ResolutionProviderTransactionId\" FROM \"Payments\".\"PaymentReviewCases\" WHERE \"Id\"=@id;", ("id", caseId)))
            .Should().Be(outgoingReturnId);

        await ThrowsPostgresAsync(connection,
            "UPDATE \"Payments\".\"PaymentReviewCases\" SET \"Status\"='Resolved', \"ResolutionProviderTransactionId\"=@out1, \"ResolvedAt\"=@now, \"Resolution\"='reused' WHERE \"Id\"=@id;",
            "23505", ("id", secondCaseId), ("out1", outgoingReturnId), ("now", now));
    }

    [Fact]
    public async Task Slice3_ledger_and_purchase_triggers_support_transfers_overpayments_and_null_external_payment_id()
    {
        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
        await using var connection = await OpenAsync();
        var now = DateTimeOffset.UtcNow;
        now = now.AddTicks(-(now.Ticks % 10));
        var effectiveAt = now.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ");

        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var priceId = Guid.NewGuid();
        var providerAccount = Guid.NewGuid();
        var routeId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var directSessionId = Guid.NewGuid();
        var providerAsset = Guid.NewGuid();
        var unappliedFunds = Guid.NewGuid();
        var revenue = Guid.NewGuid();
        var payable = Guid.NewGuid();

        await ExecuteAsync(connection, """
            INSERT INTO "Payments"."ProviderAccounts" ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
            VALUES (@provider,'sham-cash','Live','sc-overpay','Active','ssm/sc','ssm/sc-hook',@now);
            INSERT INTO "Payments"."ProviderCurrencyRoutes" ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
            VALUES (@route,@provider,'USD','USD','Exact',true,0,0,0,true);
            INSERT INTO "Payments"."Products" ("Id","TenantId","ItemType","ItemId","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt")
            VALUES (@product,@tenant,'CoursePlan',@plan,@course,'az:course:test','Course','Available',1,@now);
            INSERT INTO "Payments"."Prices" ("Id","TenantId","ProductId","Amount","Currency","IsActive","CreatedByUserId","CreatedAt")
            VALUES (@price,@tenant,@product,100.00,'USD',true,@actor,@now);
            INSERT INTO "Payments"."CheckoutSessions" ("Id","TenantId","UserId","ProductId","PriceId","ProviderCurrencyRouteId","Status","CreatedAt")
            VALUES (@session,@tenant,@user,@product,@price,@route,'Pending',@now),(@directSession,@tenant,@user2,@product,@price,@route,'Pending',@now);
            INSERT INTO "Payments"."LedgerAccounts" ("Id","Name","Role","Type","Currency","TenantId","ProviderAccountId","IsActive","CreatedAt")
            VALUES
                (@asset,'ShamCash Wallet','ProviderAsset','Asset','USD',NULL,@provider,true,@now),
                (@unapplied,'Unapplied Funds','UnappliedFunds','Liability','USD',NULL,@provider,true,@now),
                (@revenue,'Platform Revenue','PlatformRevenue','Income','USD',NULL,@provider,true,@now),
                (@payable,'Academy Payable','AcademyPayable','Liability','USD',@tenant,@provider,true,@now);
            """, ("provider", providerAccount), ("route", routeId), ("product", productId), ("tenant", tenantId),
            ("plan", Guid.NewGuid()), ("course", Guid.NewGuid()), ("price", priceId), ("actor", Guid.NewGuid()),
            ("session", sessionId), ("directSession", directSessionId), ("user", userId), ("user2", Guid.NewGuid()),
            ("asset", providerAsset), ("unapplied", unappliedFunds), ("revenue", revenue), ("payable", payable), ("now", now));

        var overpayTxId = Guid.NewGuid();
        var directOverpayTxId = Guid.NewGuid();
        var reversalTxId = Guid.NewGuid();
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderTransactions\" (\"Id\",\"ProviderAccountId\",\"ExternalTransactionId\",\"ExternalPaymentId\",\"Type\",\"Direction\",\"Amount\",\"Currency\",\"OccurredAt\") VALUES (@overpay,@provider,'sc-overpay-1',NULL,'Transfer','Incoming',120.00,'USD',@now),(@direct,@provider,'sc-overpay-direct',NULL,'Capture','Incoming',120.00,'USD',@now),(@rev,@provider,'sc-rev-1',NULL,'Transfer','Outgoing',100.00,'USD',@now);",
            ("overpay", overpayTxId), ("direct", directOverpayTxId), ("rev", reversalTxId), ("provider", providerAccount), ("now", now));

        // UnappliedReceipt accepts Transfer + Incoming
        var unappliedEntryId = Guid.NewGuid();
        var unappliedPosting = $$"""
            {"entry":{"id":"{{unappliedEntryId}}","type":"UnappliedReceipt","providerAccountId":"{{providerAccount}}","providerTransactionId":"{{overpayTxId}}","effectiveAt":"{{effectiveAt}}","description":"Overpayment 120 vs 100"},"lines":[{"id":"{{Guid.NewGuid()}}","accountId":"{{providerAsset}}","direction":"Debit","amount":120.00,"currency":"USD"},{"id":"{{Guid.NewGuid()}}","accountId":"{{unappliedFunds}}","direction":"Credit","amount":120.00,"currency":"USD"}]}
            """;
        await ExecuteAsync(connection, "SELECT \"Payments\".post_ledger_entry(@posting::jsonb);", ("posting", unappliedPosting));

        // Direct Capture without ApplyUnappliedFunds case still rejects under-settled Purchase
        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"Purchases\" (\"Id\",\"TenantId\",\"UserId\",\"ProductId\",\"PriceId\",\"CheckoutSessionId\",\"ProviderAccountId\",\"ProviderTransactionId\",\"ItemTitle\",\"PresentmentAmount\",\"PresentmentCurrency\",\"SettlementAmount\",\"SettlementCurrency\",\"ProviderFee\",\"CommissionShare\",\"ExternalPaymentId\",\"Status\",\"PaidAt\") VALUES (@id,@tenant,@user,@product,@price,@session,@provider,@tx,'Course',100.00,'USD',100.00,'USD',0,0.25,'sc-overpay-direct','Paid',@now);",
            "23514", ("id", Guid.NewGuid()), ("tenant", tenantId), ("user", userId), ("product", productId), ("price", priceId),
            ("session", directSessionId), ("provider", providerAccount), ("tx", directOverpayTxId), ("now", now));

        // ApplyUnappliedFunds review case (Open -> Approved -> Resolved) + Purchase (SettlementAmount = 100 <= 120, COALESCE ExternalTransactionId)
        var applyCaseId = Guid.NewGuid();
        var makerId = Guid.NewGuid();
        var checkerId = Guid.NewGuid();
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"PaymentReviewCases\" (\"Id\",\"TenantId\",\"ProviderAccountId\",\"CheckoutSessionId\",\"ProviderTransactionId\",\"Amount\",\"Currency\",\"Type\",\"Status\",\"OpenedByUserId\",\"EvidenceReference\",\"CreatedAt\") VALUES (@id,@tenant,@provider,@session,@tx,100.00,'USD','ApplyUnappliedFunds','Open',@maker,'ev-apply',@now);",
            ("id", applyCaseId), ("tenant", tenantId), ("provider", providerAccount), ("session", sessionId), ("tx", overpayTxId), ("maker", makerId), ("now", now));
        await ExecuteAsync(connection,
            "UPDATE \"Payments\".\"PaymentReviewCases\" SET \"Status\"='Approved', \"ApprovedByUserId\"=@checker WHERE \"Id\"=@id;",
            ("id", applyCaseId), ("checker", checkerId));

        // Overwriting ProviderTransactionId on ApplyUnappliedFunds is rejected
        await ThrowsPostgresAsync(connection,
            "UPDATE \"Payments\".\"PaymentReviewCases\" SET \"Status\"='Resolved', \"ProviderTransactionId\"=@direct, \"ResolvedAt\"=@now, \"Resolution\"='bad' WHERE \"Id\"=@id;",
            "55000", ("id", applyCaseId), ("direct", directOverpayTxId), ("now", now));

        var purchaseId = Guid.NewGuid();
        await using var tx = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, tx,
            "INSERT INTO \"Payments\".\"Purchases\" (\"Id\",\"TenantId\",\"UserId\",\"ProductId\",\"PriceId\",\"CheckoutSessionId\",\"ProviderAccountId\",\"ProviderTransactionId\",\"ItemTitle\",\"PresentmentAmount\",\"PresentmentCurrency\",\"SettlementAmount\",\"SettlementCurrency\",\"ProviderFee\",\"CommissionShare\",\"ExternalPaymentId\",\"Status\",\"PaidAt\") VALUES (@id,@tenant,@user,@product,@price,@session,@provider,@tx,'Course',100.00,'USD',100.00,'USD',0,0.25,'sc-overpay-1','Paid',@now);",
            ("id", purchaseId), ("tenant", tenantId), ("user", userId), ("product", productId), ("price", priceId),
            ("session", sessionId), ("provider", providerAccount), ("tx", overpayTxId), ("now", now));
        await ExecuteAsync(connection, tx,
            "UPDATE \"Payments\".\"PaymentReviewCases\" SET \"Status\"='Resolved', \"ResolvedAt\"=@now, \"Resolution\"='applied' WHERE \"Id\"=@id;",
            ("id", applyCaseId), ("now", now));
        var applyPosting = $$"""
            {"entry":{"id":"{{Guid.NewGuid()}}","type":"ApplyUnappliedFunds","tenantId":"{{tenantId}}","providerAccountId":"{{providerAccount}}","providerTransactionId":"{{overpayTxId}}","purchaseId":"{{purchaseId}}","paymentReviewCaseId":"{{applyCaseId}}","effectiveAt":"{{effectiveAt}}"},"lines":[{"id":"{{Guid.NewGuid()}}","accountId":"{{unappliedFunds}}","direction":"Debit","amount":100.00,"currency":"USD","tenantId":"{{tenantId}}"},{"id":"{{Guid.NewGuid()}}","accountId":"{{payable}}","direction":"Credit","amount":75.00,"currency":"USD","tenantId":"{{tenantId}}"},{"id":"{{Guid.NewGuid()}}","accountId":"{{revenue}}","direction":"Credit","amount":25.00,"currency":"USD","tenantId":"{{tenantId}}"}]}
            """;
        await ExecuteAsync(connection, tx, "SELECT \"Payments\".post_ledger_entry(@posting::jsonb);", ("posting", applyPosting));
        await tx.CommitAsync();

        // RefundReversal accepts Transfer + Outgoing for ProviderSupport reversal
        var revCaseId = Guid.NewGuid();
        var refundId = Guid.NewGuid();
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"PaymentReviewCases\" (\"Id\",\"TenantId\",\"ProviderAccountId\",\"PurchaseId\",\"Amount\",\"Currency\",\"ReasonCode\",\"RevokeAccess\",\"Type\",\"Status\",\"OpenedByUserId\",\"EvidenceReference\",\"CreatedAt\") VALUES (@id,@tenant,@provider,@purchase,100.00,'USD','RequestedByCustomer',true,'ProviderReversal','Open',@maker,'ev-rev',@now);",
            ("id", revCaseId), ("tenant", tenantId), ("provider", providerAccount), ("purchase", purchaseId), ("maker", makerId), ("now", now));
        await ExecuteAsync(connection,
            "UPDATE \"Payments\".\"PaymentReviewCases\" SET \"Status\"='Approved', \"ApprovedByUserId\"=@checker WHERE \"Id\"=@id;",
            ("id", revCaseId), ("checker", checkerId));
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"Refunds\" (\"Id\",\"PurchaseId\",\"TenantId\",\"ProviderAccountId\",\"PaymentReviewCaseId\",\"Source\",\"Reason\",\"ReasonCode\",\"RevokeAccess\",\"Amount\",\"Currency\",\"Status\",\"CreatedAt\") VALUES (@id,@purchase,@tenant,@provider,@caseId,'ProviderSupport','Support reversal','RequestedByCustomer',true,100.00,'USD','Pending',@now);",
            ("id", refundId), ("purchase", purchaseId), ("tenant", tenantId), ("provider", providerAccount), ("caseId", revCaseId), ("now", now));
        await ExecuteAsync(connection,
            "UPDATE \"Payments\".\"Refunds\" SET \"Status\"='Succeeded', \"ProviderTransactionId\"=@rev, \"CompletedAt\"=@now WHERE \"Id\"=@id;",
            ("id", refundId), ("rev", reversalTxId), ("now", now));

        await using var revTx = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, revTx,
            "UPDATE \"Payments\".\"PaymentReviewCases\" SET \"Status\"='Resolved', \"ProviderTransactionId\"=@rev, \"ResolvedAt\"=@now, \"Resolution\"='reversed' WHERE \"Id\"=@id;",
            ("id", revCaseId), ("rev", reversalTxId), ("now", now));
        var revPosting = $$"""
            {"entry":{"id":"{{Guid.NewGuid()}}","type":"RefundReversal","tenantId":"{{tenantId}}","providerAccountId":"{{providerAccount}}","providerTransactionId":"{{reversalTxId}}","purchaseId":"{{purchaseId}}","refundId":"{{refundId}}","effectiveAt":"{{effectiveAt}}"},"lines":[{"id":"{{Guid.NewGuid()}}","accountId":"{{payable}}","direction":"Debit","amount":75.00,"currency":"USD","tenantId":"{{tenantId}}"},{"id":"{{Guid.NewGuid()}}","accountId":"{{revenue}}","direction":"Debit","amount":25.00,"currency":"USD","tenantId":"{{tenantId}}"},{"id":"{{Guid.NewGuid()}}","accountId":"{{providerAsset}}","direction":"Credit","amount":100.00,"currency":"USD","tenantId":"{{tenantId}}"}]}
            """;
        await ExecuteAsync(connection, revTx, "SELECT \"Payments\".post_ledger_entry(@posting::jsonb);", ("posting", revPosting));
        await revTx.CommitAsync();

        (await ScalarAsync<long>(connection, "SELECT count(*) FROM \"Payments\".\"LedgerEntries\" WHERE \"Type\" IN ('UnappliedReceipt','ApplyUnappliedFunds','RefundReversal');"))
            .Should().Be(3);
    }

    [Fact]
    public async Task Slice3_multi_account_webhook_with_null_provider_account_id_spawns_matching_movements_and_rejects_mismatch()
    {
        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
        await using var connection = await OpenAsync();
        var now = DateTimeOffset.UtcNow;

        var shamCashLive1 = Guid.NewGuid();
        var shamCashLive2 = Guid.NewGuid();
        var shamCashTest = Guid.NewGuid();
        var stripeLive = Guid.NewGuid();

        await ExecuteAsync(connection, """
            INSERT INTO "Payments"."ProviderAccounts" ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
            VALUES
                (@sc1,'sham-cash','Live','sc-live-1','Active','ssm/sc1','ssm/sc1-hook',@now),
                (@sc2,'sham-cash','Live','sc-live-2','Active','ssm/sc2','ssm/sc2-hook',@now),
                (@sct,'sham-cash','Test','sc-test-1','Active','ssm/sct','ssm/sct-hook',@now),
                (@st1,'stripe','Live','st-live-1','Active','ssm/st1','ssm/st1-hook',@now);
            INSERT INTO "Payments"."ProviderCurrencyRoutes" ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
            VALUES
                (@r1,@sc1,'USD','USD','Exact',true,0,0,0,true),
                (@r2,@sc2,'USD','USD','Exact',true,0,0,0,true),
                (@r3,@sct,'USD','USD','Exact',true,0,0,0,true),
                (@r4,@st1,'USD','USD','Adaptive',true,14,0.1,120,false);
            """, ("sc1", shamCashLive1), ("sc2", shamCashLive2), ("sct", shamCashTest), ("st1", stripeLive),
            ("r1", Guid.NewGuid()), ("r2", Guid.NewGuid()), ("r3", Guid.NewGuid()), ("r4", Guid.NewGuid()), ("now", now));

        var batchEventId = Guid.NewGuid();
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"WebhookEvents\" (\"Id\",\"ProviderName\",\"ProviderAccountId\",\"ExternalEventId\",\"EventType\",\"ExternalObjectId\",\"SignatureVerified\",\"Environment\",\"Livemode\",\"DeliveryCount\",\"ReceivedAt\") VALUES (@id,'sham-cash',NULL,'batch-evt-1','transactions.batch',NULL,true,'Live',true,1,@now);",
            ("id", batchEventId), ("now", now));

        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderTransactions\" (\"Id\",\"ProviderAccountId\",\"WebhookEventId\",\"ExternalTransactionId\",\"Type\",\"Direction\",\"Amount\",\"Currency\",\"OccurredAt\") VALUES (@id1,@sc1,@evt,'tx-1','Transfer','Incoming',10.00,'USD',@now),(@id2,@sc2,@evt,'tx-2','Transfer','Outgoing',20.00,'USD',@now);",
            ("id1", Guid.NewGuid()), ("id2", Guid.NewGuid()), ("sc1", shamCashLive1), ("sc2", shamCashLive2), ("evt", batchEventId), ("now", now));

        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderTransactions\" (\"Id\",\"ProviderAccountId\",\"WebhookEventId\",\"ExternalTransactionId\",\"Type\",\"Direction\",\"Amount\",\"Currency\",\"OccurredAt\") VALUES (@id,@sct,@evt,'tx-bad-env','Transfer','Incoming',10.00,'USD',@now);",
            "23514", ("id", Guid.NewGuid()), ("sct", shamCashTest), ("evt", batchEventId), ("now", now));

        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderTransactions\" (\"Id\",\"ProviderAccountId\",\"WebhookEventId\",\"ExternalTransactionId\",\"Type\",\"Direction\",\"Amount\",\"Currency\",\"OccurredAt\") VALUES (@id,@st1,@evt,'tx-bad-provider','Transfer','Incoming',10.00,'USD',@now);",
            "23514", ("id", Guid.NewGuid()), ("st1", stripeLive), ("evt", batchEventId), ("now", now));
    }

    [Fact]
    public async Task Slice3_apply_unapplied_target_intent_columns_enforce_type_check_and_immutability()
    {
        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
        await using var connection = await OpenAsync();
        var now = DateTimeOffset.UtcNow;

        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var priceId = Guid.NewGuid();
        var providerAccount = Guid.NewGuid();
        var routeId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var makerId = Guid.NewGuid();
        var checkerId = Guid.NewGuid();

        await ExecuteAsync(connection, """
            INSERT INTO "Payments"."ProviderAccounts" ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
            VALUES (@provider,'sham-cash','Test','sc-target-intent','Active','ssm/sc','ssm/sc-hook',@now);
            INSERT INTO "Payments"."ProviderCurrencyRoutes" ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
            VALUES (@route,@provider,'USD','USD','Exact',true,0,0,0,true);
            INSERT INTO "Payments"."Products" ("Id","TenantId","ItemType","ItemId","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt")
            VALUES (@product,@tenant,'CoursePlan',@plan,@course,'az:course:target','Course','Available',1,@now);
            INSERT INTO "Payments"."Prices" ("Id","TenantId","ProductId","Amount","Currency","IsActive","CreatedByUserId","CreatedAt")
            VALUES (@price,@tenant,@product,40.00,'USD',true,@maker,@now);
            INSERT INTO "Payments"."ProviderTransactions" ("Id","ProviderAccountId","ExternalTransactionId","Type","Direction","Amount","Currency","OccurredAt")
            VALUES (@tx,@provider,'sc-unmatched-1','Transfer','Incoming',40.00,'USD',@now);
            """, ("provider", providerAccount), ("route", routeId), ("product", productId), ("tenant", tenantId),
            ("plan", Guid.NewGuid()), ("course", Guid.NewGuid()), ("price", priceId), ("maker", makerId),
            ("tx", txId), ("now", now));

        // Partial target intent fails CK_PaymentReviewCases_ApplyUnappliedTargetIntent
        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"PaymentReviewCases\" (\"Id\",\"TenantId\",\"ProviderAccountId\",\"ProviderTransactionId\",\"TargetUserId\",\"Amount\",\"Currency\",\"Type\",\"Status\",\"OpenedByUserId\",\"EvidenceReference\",\"CreatedAt\") VALUES (@id,@tenant,@provider,@tx,@user,40.00,'USD','ApplyUnappliedFunds','Open',@maker,'ev-partial',@now);",
            "23514", ("id", Guid.NewGuid()), ("tenant", tenantId), ("provider", providerAccount), ("tx", txId), ("user", userId), ("maker", makerId), ("now", now));

        // Non-ApplyUnappliedFunds cannot set target columns
        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"PaymentReviewCases\" (\"Id\",\"TenantId\",\"ProviderAccountId\",\"ProviderTransactionId\",\"TargetUserId\",\"TargetProductId\",\"TargetPriceId\",\"TargetProviderCurrencyRouteId\",\"Amount\",\"Currency\",\"Type\",\"Status\",\"OpenedByUserId\",\"EvidenceReference\",\"CreatedAt\") VALUES (@id,@tenant,@provider,@tx,@user,@product,@price,@route,40.00,'USD','UnappliedReturn','Open',@maker,'ev-wrong-type',@now);",
            "23514", ("id", Guid.NewGuid()), ("tenant", tenantId), ("provider", providerAccount), ("tx", txId),
            ("user", userId), ("product", productId), ("price", priceId), ("route", routeId), ("maker", makerId), ("now", now));

        // Valid wholly unmatched ApplyUnappliedFunds inserts and target fields are immutable
        var caseId = Guid.NewGuid();
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"PaymentReviewCases\" (\"Id\",\"TenantId\",\"ProviderAccountId\",\"ProviderTransactionId\",\"TargetUserId\",\"TargetProductId\",\"TargetPriceId\",\"TargetProviderCurrencyRouteId\",\"Amount\",\"Currency\",\"Type\",\"Status\",\"OpenedByUserId\",\"EvidenceReference\",\"CreatedAt\") VALUES (@id,@tenant,@provider,@tx,@user,@product,@price,@route,40.00,'USD','ApplyUnappliedFunds','Open',@maker,'ev-valid',@now);",
            ("id", caseId), ("tenant", tenantId), ("provider", providerAccount), ("tx", txId),
            ("user", userId), ("product", productId), ("price", priceId), ("route", routeId), ("maker", makerId), ("now", now));

        await ThrowsPostgresAsync(connection,
            "UPDATE \"Payments\".\"PaymentReviewCases\" SET \"Status\"='Approved', \"ApprovedByUserId\"=@checker, \"TargetUserId\"=@other WHERE \"Id\"=@id;",
            "55000", ("id", caseId), ("checker", checkerId), ("other", Guid.NewGuid()));
    }

    [Fact]
    public async Task Slice4_guard_dispute_transition_allows_one_time_fee_stamp_on_Open_and_Lost_and_validates_minor_units()
    {
        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
        await using var connection = await OpenAsync();
        var now = DateTimeOffset.UtcNow;

        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var priceId = Guid.NewGuid();
        var providerAccount = Guid.NewGuid();
        var routeId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var capTxId = Guid.NewGuid();
        var purchaseId = Guid.NewGuid();

        await ExecuteAsync(connection, """
            INSERT INTO "Payments"."ProviderAccounts" ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
            VALUES (@provider,'stripe','Test','acct_disp_trig','Active','kv/s','kv/wh',@now);
            INSERT INTO "Payments"."ProviderCurrencyRoutes" ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
            VALUES (@route,@provider,'USD','USD','Exact',true,14,0.10,120,false);
            INSERT INTO "Payments"."Products" ("Id","TenantId","ItemType","ItemId","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt")
            VALUES (@product,@tenant,'CoursePlan',@plan,@course,'az:course:dispute-trig','Course','Available',1,@now);
            INSERT INTO "Payments"."Prices" ("Id","TenantId","ProductId","Amount","Currency","IsActive","CreatedByUserId","CreatedAt")
            VALUES (@price,@tenant,@product,100.00,'USD',true,@user,@now);
            INSERT INTO "Payments"."CheckoutSessions" ("Id","TenantId","UserId","ProductId","PriceId","ProviderCurrencyRouteId","Status","CreatedAt")
            VALUES (@session,@tenant,@user,@product,@price,@route,'Pending',@now);
            UPDATE "Payments"."CheckoutSessions" SET "Status"='Completed', "CompletedAt"=@now WHERE "Id"=@session;
            INSERT INTO "Payments"."ProviderTransactions" ("Id","ProviderAccountId","ExternalTransactionId","ExternalPaymentId","Type","Direction","Amount","Currency","FeeAmount","OccurredAt")
            VALUES (@tx,@provider,'txn_disp_trig_cap','pi_disp_trig','Capture','Incoming',100.00,'USD',3.20,@now);
            INSERT INTO "Payments"."Purchases" ("Id","TenantId","UserId","ProductId","PriceId","CheckoutSessionId","ProviderAccountId","ProviderTransactionId","ItemTitle","PresentmentAmount","PresentmentCurrency","SettlementAmount","SettlementCurrency","ProviderFee","CommissionShare","ExternalPaymentId","Status","PaidAt")
            VALUES (@purchase,@tenant,@user,@product,@price,@session,@provider,@tx,'Course',100.00,'USD',100.00,'USD',3.20,0.25,'pi_disp_trig','Paid',@now);
            """,
            ("provider", providerAccount), ("route", routeId), ("product", productId), ("tenant", tenantId),
            ("plan", Guid.NewGuid()), ("course", Guid.NewGuid()), ("price", priceId), ("user", userId),
            ("session", sessionId), ("tx", capTxId), ("purchase", purchaseId), ("now", now));

        var dispute1 = Guid.NewGuid();
        await ExecuteAsync(connection, """
            INSERT INTO "Payments"."Disputes" ("Id","PurchaseId","TenantId","ProviderAccountId","ExternalDisputeId","Status","Reason","Amount","Currency","ProviderDisputeFee","OpenedAt")
            VALUES (@id,@purchase,@tenant,@provider,'dp_trig_1','Open','fraudulent',50.00,'USD',0,@now);
            """, ("id", dispute1), ("purchase", purchaseId), ("tenant", tenantId), ("provider", providerAccount), ("now", now));

        // Sub-minor-unit fee on UPDATE rejected
        await ThrowsPostgresAsync(connection,
            "UPDATE \"Payments\".\"Disputes\" SET \"ProviderDisputeFee\"=15.005 WHERE \"Id\"=@id;",
            "23514", ("id", dispute1));

        // One-time fee stamp while Status = 'Open' succeeds
        await ExecuteAsync(connection,
            "UPDATE \"Payments\".\"Disputes\" SET \"ProviderDisputeFee\"=15.00 WHERE \"Id\"=@id;",
            ("id", dispute1));

        // Second fee change fails
        await ThrowsPostgresAsync(connection,
            "UPDATE \"Payments\".\"Disputes\" SET \"ProviderDisputeFee\"=20.00 WHERE \"Id\"=@id;",
            "55000", ("id", dispute1));

        // Immutable field change fails
        await ThrowsPostgresAsync(connection,
            "UPDATE \"Payments\".\"Disputes\" SET \"Status\"='Won', \"ResolvedAt\"=@now, \"Amount\"=40.00 WHERE \"Id\"=@id;",
            "55000", ("id", dispute1), ("now", now));

        // Open -> Won succeeds; further stamp on Won fails
        await ExecuteAsync(connection,
            "UPDATE \"Payments\".\"Disputes\" SET \"Status\"='Won', \"ResolvedAt\"=@now WHERE \"Id\"=@id;",
            ("id", dispute1), ("now", now));
        await ThrowsPostgresAsync(connection,
            "UPDATE \"Payments\".\"Disputes\" SET \"ProviderDisputeFee\"=15.00 WHERE \"Id\"=@id;",
            "55000", ("id", dispute1));

        // Dispute 2: Open -> Lost (fee=0), then one-time fee stamp while Status = 'Lost' succeeds
        var dispute2 = Guid.NewGuid();
        await ExecuteAsync(connection, """
            INSERT INTO "Payments"."Disputes" ("Id","PurchaseId","TenantId","ProviderAccountId","ExternalDisputeId","Status","Reason","Amount","Currency","ProviderDisputeFee","OpenedAt")
            VALUES (@id,@purchase,@tenant,@provider,'dp_trig_2','Open','fraudulent',50.00,'USD',0,@now);
            UPDATE "Payments"."Disputes" SET "Status"='Lost', "ResolvedAt"=@now WHERE "Id"=@id;
            UPDATE "Payments"."Disputes" SET "ProviderDisputeFee"=15.00 WHERE "Id"=@id;
            """, ("id", dispute2), ("purchase", purchaseId), ("tenant", tenantId), ("provider", providerAccount), ("now", now));

        (await ScalarAsync<decimal>(connection,
            "SELECT \"ProviderDisputeFee\" FROM \"Payments\".\"Disputes\" WHERE \"Id\"=@id;", ("id", dispute2)))
            .Should().Be(15.00m);

        // Second fee stamp on Lost fails
        await ThrowsPostgresAsync(connection,
            "UPDATE \"Payments\".\"Disputes\" SET \"ProviderDisputeFee\"=25.00 WHERE \"Id\"=@id;",
            "55000", ("id", dispute2));

        // Mutating OutcomeNotes on Lost fails
        await ThrowsPostgresAsync(connection,
            "UPDATE \"Payments\".\"Disputes\" SET \"OutcomeNotes\"='tamper' WHERE \"Id\"=@id;",
            "55000", ("id", dispute2));
    }

    [Fact]
    public async Task Slice5_migration_enforces_settlement_tx_uniqueness_hold_order_raw_hash_adjustment_lines_and_negative_daily_refunds()
    {
        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
        await PaymentsSqlMigrationRunner.ApplyAsync(ConnectionString);
        await using var connection = await OpenAsync();
        var now = DateTimeOffset.UtcNow;

        // 1. UQ_Settlements_ProviderTransactionId partial unique index exists and filters NULL
        (await ScalarAsync<bool>(connection,
            "SELECT to_regclass('\"Payments\".\"UQ_Settlements_ProviderTransactionId\"') IS NOT NULL;"))
            .Should().BeTrue();
        (await ScalarAsync<string>(connection,
            "SELECT pg_get_expr(indpred, indrelid) FROM pg_index WHERE indexrelid = '\"Payments\".\"UQ_Settlements_ProviderTransactionId\"'::regclass;"))
            .Should().Contain("IS NOT NULL");

        // 2. CK_ProviderCurrencyRoutes_HoldOrder rejects DisputeHoldDays < ShortHoldDays
        var providerAccount = Guid.NewGuid();
        var routeId = Guid.NewGuid();
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderAccounts\" (\"Id\",\"ProviderName\",\"Environment\",\"ExternalAccountId\",\"Status\",\"CredentialSecretName\",\"WebhookSecretName\",\"CreatedAt\") VALUES (@id,'stripe','Test','acct_s5','Active','kv/s','kv/wh',@now);",
            ("id", providerAccount), ("now", now));

        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderCurrencyRoutes\" (\"Id\",\"ProviderAccountId\",\"IntegrationCurrency\",\"SettlementCurrency\",\"PresentmentMode\",\"IsEnabled\",\"ShortHoldDays\",\"ReserveRate\",\"DisputeHoldDays\",\"RequiresDailyReconciliation\") VALUES (@id,@provider,'USD','USD','Adaptive',true,30,0.10,14,false);",
            "23514", ("id", Guid.NewGuid()), ("provider", providerAccount));

        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"ProviderCurrencyRoutes\" (\"Id\",\"ProviderAccountId\",\"IntegrationCurrency\",\"SettlementCurrency\",\"PresentmentMode\",\"IsEnabled\",\"ShortHoldDays\",\"ReserveRate\",\"DisputeHoldDays\",\"RequiresDailyReconciliation\") VALUES (@id,@provider,'USD','USD','Adaptive',true,14,0.10,120,false);",
            ("id", routeId), ("provider", providerAccount));

        // 3. guard_risk_override enforces effective DisputeHoldDays >= effective ShortHoldDays
        var tenantId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        // ShortHoldDays = 130 > route default DisputeHoldDays = 120
        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"AcademyProviderRiskOverrides\" (\"Id\",\"TenantId\",\"ProviderCurrencyRouteId\",\"ShortHoldDays\",\"ReserveRate\",\"DisputeHoldDays\",\"UpdatedByUserId\",\"UpdatedAt\") VALUES (@id,@tenant,@route,130,NULL,NULL,@actor,@now);",
            "23514", ("id", Guid.NewGuid()), ("tenant", tenantId), ("route", routeId), ("actor", actorId), ("now", now));

        // Explicit inverted override (150 > 140)
        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"AcademyProviderRiskOverrides\" (\"Id\",\"TenantId\",\"ProviderCurrencyRouteId\",\"ShortHoldDays\",\"ReserveRate\",\"DisputeHoldDays\",\"UpdatedByUserId\",\"UpdatedAt\") VALUES (@id,@tenant,@route,150,NULL,140,@actor,@now);",
            "23514", ("id", Guid.NewGuid()), ("tenant", tenantId), ("route", routeId), ("actor", actorId), ("now", now));

        // Valid sparse stricter override
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"AcademyProviderRiskOverrides\" (\"Id\",\"TenantId\",\"ProviderCurrencyRouteId\",\"ShortHoldDays\",\"ReserveRate\",\"DisputeHoldDays\",\"UpdatedByUserId\",\"UpdatedAt\") VALUES (@id,@tenant,@route,30,NULL,NULL,@actor,@now);",
            ("id", Guid.NewGuid()), ("tenant", tenantId), ("route", routeId), ("actor", actorId), ("now", now));

        // 4. WebhookEventPayloads.RawContentHash check constraint & immutability
        var eventId = Guid.NewGuid();
        var rawHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var otherHash = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"WebhookEvents\" (\"Id\",\"ProviderName\",\"ProviderAccountId\",\"ExternalEventId\",\"EventType\",\"SignatureVerified\",\"Environment\",\"Livemode\",\"DeliveryCount\",\"ReceivedAt\") VALUES (@id,'stripe',@provider,'evt_s5_hash','charge.succeeded',true,'Test',false,1,@now);",
            ("id", eventId), ("provider", providerAccount), ("now", now));

        // Invalid hex rejected
        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"WebhookEventPayloads\" (\"EventId\",\"Payload\",\"RawContentHash\",\"ArchiveState\") VALUES (@id,'{\"ok\":true}'::jsonb,'NOT-A-SHA256','Hot');",
            "23514", ("id", eventId));

        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"WebhookEventPayloads\" (\"EventId\",\"Payload\",\"ArchiveState\") VALUES (@id,'{\"ok\":true}'::jsonb,'Hot');",
            ("id", eventId));

        // Hot -> Uploading sets RawContentHash
        await ExecuteAsync(connection,
            "UPDATE \"Payments\".\"WebhookEventPayloads\" SET \"ArchiveState\"='Uploading', \"RawContentHash\"=@hash, \"LastArchiveAttemptAt\"=@now WHERE \"EventId\"=@id;",
            ("id", eventId), ("hash", rawHash), ("now", now));

        // Mutating RawContentHash once set fails
        await ThrowsPostgresAsync(connection,
            "UPDATE \"Payments\".\"WebhookEventPayloads\" SET \"ArchiveState\"='Uploading', \"RawContentHash\"=@other, \"LastArchiveAttemptAt\"=@now WHERE \"EventId\"=@id;",
            "55000", ("id", eventId), ("other", otherHash), ("now", now));

        // Uploading -> Archived keeping RawContentHash succeeds
        await ExecuteAsync(connection,
            "UPDATE \"Payments\".\"WebhookEventPayloads\" SET \"ArchiveState\"='Archived', \"Payload\"=NULL, \"ArchiveObjectKey\"='payments/webhooks/stripe/2026/12/23/test.json', \"ContentHash\"=@other, \"ArchivedAt\"=@now WHERE \"EventId\"=@id;",
            ("id", eventId), ("other", otherHash), ("now", now));

        // 5. PaymentReviewCases.AdjustmentLines check constraint & immutability
        var mcCaseId = Guid.NewGuid();
        var mcLines = "[{\"accountId\":\"00000000-0000-0000-0000-000000000001\",\"direction\":\"Debit\",\"amount\":10},{\"accountId\":\"00000000-0000-0000-0000-000000000002\",\"direction\":\"Credit\",\"amount\":10}]";
        var checkerId = Guid.NewGuid();

        // ManualCorrection without AdjustmentLines fails
        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"PaymentReviewCases\" (\"Id\",\"TenantId\",\"ProviderAccountId\",\"Amount\",\"Currency\",\"Type\",\"Status\",\"OpenedByUserId\",\"EvidenceReference\",\"CreatedAt\") VALUES (@id,@tenant,@provider,10.00,'USD','ManualCorrection','Open',@actor,'ev-mc',@now);",
            "23514", ("id", Guid.NewGuid()), ("tenant", tenantId), ("provider", providerAccount), ("actor", actorId), ("now", now));

        // Non-ManualCorrection with AdjustmentLines fails
        await ThrowsPostgresAsync(connection,
            "INSERT INTO \"Payments\".\"PaymentReviewCases\" (\"Id\",\"TenantId\",\"ProviderAccountId\",\"Amount\",\"Currency\",\"Type\",\"Status\",\"OpenedByUserId\",\"EvidenceReference\",\"AdjustmentLines\",\"CreatedAt\") VALUES (@id,@tenant,@provider,10.00,'USD','UnappliedReturn','Open',@actor,'ev-non-mc',@lines::jsonb,@now);",
            "23514", ("id", Guid.NewGuid()), ("tenant", tenantId), ("provider", providerAccount), ("actor", actorId), ("lines", mcLines), ("now", now));

        // Valid ManualCorrection inserts
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"PaymentReviewCases\" (\"Id\",\"TenantId\",\"ProviderAccountId\",\"Amount\",\"Currency\",\"Type\",\"Status\",\"OpenedByUserId\",\"EvidenceReference\",\"AdjustmentLines\",\"CreatedAt\") VALUES (@id,@tenant,@provider,10.00,'USD','ManualCorrection','Open',@actor,'ev-mc',@lines::jsonb,@now);",
            ("id", mcCaseId), ("tenant", tenantId), ("provider", providerAccount), ("actor", actorId), ("lines", mcLines), ("now", now));

        // Mutating AdjustmentLines on update fails
        await ThrowsPostgresAsync(connection,
            "UPDATE \"Payments\".\"PaymentReviewCases\" SET \"Status\"='Approved', \"ApprovedByUserId\"=@checker, \"AdjustmentLines\"='[]'::jsonb WHERE \"Id\"=@id;",
            "55000", ("id", mcCaseId), ("checker", checkerId));

        // 6. ProductDailyPurchases allows negative Refunded*Amount (for DisputeWon daily netting) with no >= 0 constraint
        await ExecuteAsync(connection,
            "INSERT INTO \"Payments\".\"ProductDailyPurchases\" (\"Id\",\"TenantId\",\"ProviderAccountId\",\"ProductId\",\"Day\",\"SettlementCurrency\",\"PurchaseCount\",\"GrossAmount\",\"CommissionAmount\",\"NetAcademyAmount\",\"RefundCount\",\"RefundedGrossAmount\",\"RefundedCommissionAmount\",\"RefundedNetAcademyAmount\",\"RefreshedAt\") VALUES (@id,@tenant,@provider,@product,'2026-12-23','USD',0,0,0,0,0,-100.00,-25.00,-75.00,@now);",
            ("id", Guid.NewGuid()), ("tenant", tenantId), ("provider", providerAccount), ("product", Guid.NewGuid()), ("now", now));
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = CreateCommand(connection, sql, parameters);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = CreateCommand(connection, sql, parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = CreateCommand(connection, sql, parameters);
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ThrowsPostgresAsync(
        NpgsqlConnection connection,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = CreateCommand(connection, sql, parameters);
        await FluentActions.Invoking(() => command.ExecuteNonQueryAsync())
            .Should().ThrowAsync<PostgresException>();
    }

    private static async Task ThrowsPostgresAsync(
        NpgsqlConnection connection,
        string sql,
        string expectedSqlState,
        params (string Name, object Value)[] parameters)
    {
        await using var command = CreateCommand(connection, sql, parameters);
        var exception = await FluentActions.Invoking(() => command.ExecuteNonQueryAsync())
            .Should().ThrowAsync<PostgresException>();
        exception.Which.SqlState.Should().Be(expectedSqlState);
    }

    private static async Task ThrowsPostgresAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        string expectedSqlState,
        params (string Name, object Value)[] parameters)
    {
        await using var command = CreateCommand(connection, sql, parameters);
        command.Transaction = transaction;
        var exception = await FluentActions.Invoking(() => command.ExecuteNonQueryAsync())
            .Should().ThrowAsync<PostgresException>();
        exception.Which.SqlState.Should().Be(expectedSqlState);
    }

    private static NpgsqlCommand CreateCommand(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        return command;
    }
}
