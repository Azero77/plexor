using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Purchases;
using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Modules.Payments.Domain.Ledger;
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

public sealed class PaymentsConfigurationTests : IAsyncLifetime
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
        if (_postgres is not null) await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task Configuring_account_routes_and_academy_opt_in_provisions_structural_and_payable_ledger_accounts_idempotently()
    {
        await EnableProviderAsync("sham-cash");
        await using var services = BuildServices();

        var accountId = Guid.NewGuid();
        var accountResult = await SendAsync(services, new ConfigureProviderAccount(
            accountId, "sham-cash", "Test", "acct-sc-1",
            "Active", "shamcash/test/api", "shamcash/test/webhook"));
        accountResult.IsError.Should().BeFalse();

        // Unsupported route (EUR) cannot be enabled
        var eurEnabled = await SendAsync(services, new ConfigureProviderCurrencyRoute(
            accountId, Guid.NewGuid(), "EUR", "EUR", "Exact", true,
            0, 0, 0, true));
        eurEnabled.IsError.Should().BeTrue();
        eurEnabled.FirstError.Code.Should().Be("ProviderCurrencyRoute.Capability");

        // Disabled EUR route is allowed without provisioning Ledger accounts
        var eurDisabled = await SendAsync(services, new ConfigureProviderCurrencyRoute(
            accountId, Guid.NewGuid(), "EUR", "EUR", "Exact", false,
            0, 0, 0, true));
        eurDisabled.IsError.Should().BeFalse();

        // Enabled SYP route provisions 4 structural accounts (and replay is idempotent)
        var sypRouteId = Guid.NewGuid();
        (await SendAsync(services, new ConfigureProviderCurrencyRoute(
            accountId, sypRouteId, "SYP", "SYP", "Exact", true,
            0, 0, 0, true))).IsError.Should().BeFalse();
        (await SendAsync(services, new ConfigureProviderCurrencyRoute(
            accountId, sypRouteId, "SYP", "SYP", "Exact", true,
            0, 0, 0, true))).IsError.Should().BeFalse();

        var tenantId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        (await SendAsync(services, new UpdateAcademyPaymentSettings(tenantId, true, 0.25m, null, actorId)))
            .IsError.Should().BeFalse();

        // Replay settings update is idempotent on AcademyPayable
        (await SendAsync(services, new UpdateAcademyPaymentSettings(tenantId, true, 0.20m, 14, actorId)))
            .IsError.Should().BeFalse();

        await using (var conn = await OpenAsync())
        {
            (await ScalarAsync<long>(conn,
                "SELECT count(*) FROM \"Payments\".\"LedgerAccounts\" WHERE \"ProviderAccountId\"=@p AND \"Currency\"='SYP' AND \"TenantId\" IS NULL;",
                ("p", accountId))).Should().Be(4);
            (await ScalarAsync<string>(conn,
                "SELECT \"Name\" FROM \"Payments\".\"LedgerAccounts\" WHERE \"ProviderAccountId\"=@p AND \"Currency\"='SYP' AND \"Role\"='ProviderAsset';",
                ("p", accountId))).Should().Be("ShamCash Wallet");
            (await ScalarAsync<long>(conn,
                "SELECT count(*) FROM \"Payments\".\"LedgerAccounts\" WHERE \"ProviderAccountId\"=@p AND \"Currency\"='EUR';",
                ("p", accountId))).Should().Be(0);
            (await ScalarAsync<long>(conn,
                "SELECT count(*) FROM \"Payments\".\"LedgerAccounts\" WHERE \"ProviderAccountId\"=@p AND \"TenantId\"=@t AND \"Currency\"='SYP' AND \"Role\"='AcademyPayable';",
                ("p", accountId), ("t", tenantId))).Should().Be(1);
        }

        // Now add a USD route AFTER academy opt-in and capture a purchase — CapturePurchase must idempotently ensure AcademyPayable
        var usdRouteId = Guid.NewGuid();
        (await SendAsync(services, new ConfigureProviderCurrencyRoute(
            accountId, usdRouteId, "USD", "USD", "Exact", true,
            0, 0, 0, true))).IsError.Should().BeFalse();

        var productId = Guid.NewGuid();
        var priceId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var utcNow = DateTime.UtcNow;
        var now = utcNow.AddTicks(-(utcNow.Ticks % TimeSpan.TicksPerMicrosecond));

        await using (var conn = await OpenAsync())
        {
            await ExecuteAsync(conn, """
                INSERT INTO "Payments"."Products" ("Id","TenantId","ItemType","ItemId","ParentContainerId","TargetResourceArn","Title","SourceAvailability","SourceVersion","CreatedAt")
                VALUES (@product,@tenant,'CoursePlan',@plan,@course,@arn,'ShamCash Plan','Available',1,@now);
                INSERT INTO "Payments"."Prices" ("Id","TenantId","ProductId","Amount","Currency","IsActive","CreatedByUserId","CreatedAt")
                VALUES (@price,@tenant,@product,50.00,'USD',true,@actor,@now);
                INSERT INTO "Payments"."CheckoutSessions" ("Id","TenantId","UserId","ProductId","PriceId","ProviderCurrencyRouteId","Status","CreatedAt")
                VALUES (@session,@tenant,@user,@product,@price,@route,'Pending',@now);
                """,
                ("product", productId), ("tenant", tenantId), ("plan", Guid.NewGuid()), ("course", Guid.NewGuid()),
                ("arn", $"az:course:{tenantId:D}:course/1/plan/1"), ("price", priceId), ("actor", actorId),
                ("session", sessionId), ("user", userId), ("route", usdRouteId), ("now", now));
        }

        var capture = await SendAsync(services, new CapturePurchase(
            sessionId, accountId, "sc-txn-usd-1", "sc-pmt-usd-1", null,
            50.00m, "USD", 0m, 50.00m, "USD", null, now, false));
        capture.IsError.Should().BeFalse();

        // Status change and route disable
        (await SendAsync(services, new SetProviderAccountStatus(accountId, "Degraded")))
            .Value.Status.Should().Be("Degraded");
        (await SendAsync(services, new DisableProviderCurrencyRoute(accountId, sypRouteId)))
            .IsError.Should().BeFalse();

        await using (var conn = await OpenAsync())
        {
            (await ScalarAsync<string>(conn,
                "SELECT \"Status\" FROM \"Payments\".\"ProviderAccounts\" WHERE \"Id\"=@id;",
                ("id", accountId))).Should().Be("Degraded");
            (await ScalarAsync<bool>(conn,
                "SELECT \"IsEnabled\" FROM \"Payments\".\"ProviderCurrencyRoutes\" WHERE \"Id\"=@id;",
                ("id", sypRouteId))).Should().BeFalse();
        }
    }

    [Fact]
    public async Task Duplicate_account_duplicate_route_and_immutable_route_map_to_conflict_errors()
    {
        await EnableProviderAsync("sham-cash");
        await using var services = BuildServices();

        var accountId = Guid.NewGuid();
        var externalAccountId = $"acct-dup-{accountId:N}";
        var firstAccount = await SendAsync(services, new ConfigureProviderAccount(
            accountId, "sham-cash", "Test", externalAccountId,
            "Active", "shamcash/test/api", "shamcash/test/webhook"));
        firstAccount.IsError.Should().BeFalse();

        // 1. Duplicate provider account hits UQ_ProviderAccounts_Identity -> 409 ProviderAccount.AlreadyExists
        var dupAccount = await SendAsync(services, new ConfigureProviderAccount(
            Guid.NewGuid(), "sham-cash", "Test", externalAccountId,
            "Active", "shamcash/test/api", "shamcash/test/webhook"));
        dupAccount.IsError.Should().BeTrue();
        dupAccount.FirstError.Type.Should().Be(ErrorType.Conflict);
        dupAccount.FirstError.Code.Should().Be("ProviderAccount.AlreadyExists");

        // 2. Duplicate route (different RouteId, same IntegrationCurrency) -> 409 ProviderCurrencyRoute.AlreadyExists
        var routeId = Guid.NewGuid();
        (await SendAsync(services, new ConfigureProviderCurrencyRoute(
            accountId, routeId, "USD", "USD", "Exact", true, 0, 0, 0, true)))
            .IsError.Should().BeFalse();
        var dupRoute = await SendAsync(services, new ConfigureProviderCurrencyRoute(
            accountId, Guid.NewGuid(), "USD", "USD", "Exact", true, 0, 0, 0, true));
        dupRoute.IsError.Should().BeTrue();
        dupRoute.FirstError.Type.Should().Be(ErrorType.Conflict);
        dupRoute.FirstError.Code.Should().Be("ProviderCurrencyRoute.AlreadyExists");

        // 3. Immutable route identity update (same RouteId, changed PresentmentMode) -> 409 ProviderCurrencyRoute.IdentityImmutable
        var immutableUpdate = await SendAsync(services, new ConfigureProviderCurrencyRoute(
            accountId, routeId, "USD", "USD", "Adaptive", true, 0, 0, 0, true));
        immutableUpdate.IsError.Should().BeTrue();
        immutableUpdate.FirstError.Type.Should().Be(ErrorType.Conflict);
        immutableUpdate.FirstError.Code.Should().Be("ProviderCurrencyRoute.IdentityImmutable");

        // 4. Direct UnitOfWork boundary hitting DB trigger TR_ProviderCurrencyRoutes_Identity -> ProviderCurrencyRoute.IdentityImmutable
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var uow = scope.ServiceProvider.GetRequiredService<AlphaZero.Shared.Application.IUnitOfWork>();
            var row = await db.ProviderCurrencyRoutes.SingleAsync(r => r.Id == routeId);
            row.PresentmentMode = "Adaptive";
            var triggerResult = await uow.SaveChangesOrErrorAsync(CancellationToken.None);
            triggerResult.IsError.Should().BeTrue();
            triggerResult.FirstError.Type.Should().Be(ErrorType.Conflict);
            triggerResult.FirstError.Code.Should().Be("ProviderCurrencyRoute.IdentityImmutable");
        }

        // 5. Direct UnitOfWork boundary hitting UQ_ProviderCurrencyRoutes_Account_IntegrationCurrency -> ProviderCurrencyRoute.AlreadyExists
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var uow = scope.ServiceProvider.GetRequiredService<AlphaZero.Shared.Application.IUnitOfWork>();
            await db.ProviderCurrencyRoutes.AddAsync(new AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities.ProviderCurrencyRouteDataModel
            {
                Id = Guid.NewGuid(),
                ProviderAccountId = accountId,
                IntegrationCurrency = "USD",
                SettlementCurrency = "USD",
                PresentmentMode = "Exact",
                IsEnabled = true,
                ShortHoldDays = 0,
                ReserveRate = 0m,
                DisputeHoldDays = 0,
                RequiresDailyReconciliation = true
            });
            var dupResult = await uow.SaveChangesOrErrorAsync(CancellationToken.None);
            dupResult.IsError.Should().BeTrue();
            dupResult.FirstError.Type.Should().Be(ErrorType.Conflict);
            dupResult.FirstError.Code.Should().Be("ProviderCurrencyRoute.AlreadyExists");
        }

        // 6. Unmapped DB constraint exception (FK violation) bubbles out of SaveChangesOrErrorAsync
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var uow = scope.ServiceProvider.GetRequiredService<AlphaZero.Shared.Application.IUnitOfWork>();
            await db.ProviderCurrencyRoutes.AddAsync(new AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities.ProviderCurrencyRouteDataModel
            {
                Id = Guid.NewGuid(),
                ProviderAccountId = Guid.NewGuid(),
                IntegrationCurrency = "USD",
                SettlementCurrency = "USD",
                PresentmentMode = "Exact",
                IsEnabled = false,
                ShortHoldDays = 0,
                ReserveRate = 0m,
                DisputeHoldDays = 0,
                RequiresDailyReconciliation = true
            });
            var act = () => uow.SaveChangesOrErrorAsync(CancellationToken.None);
            await act.Should().ThrowAsync<DbUpdateException>();
        }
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
        services.AddScoped<ICheckoutProvider, StubShamCashCheckoutProvider>();
        services.AddSingleton<AlphaZero.Shared.Domain.IClock, AlphaZero.Shared.Domain.Clock>();
        services.AddPaymentsPrivateInfrastructure(new ConfigurationBuilder().Build());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private async Task EnableProviderAsync(string name)
    {
        await using var conn = await OpenAsync();
        await ExecuteAsync(conn, "UPDATE \"Payments\".\"PaymentProviders\" SET \"IsEnabled\" = true WHERE \"Name\" = @name;",
            ("name", name));
    }

    private static async Task<ErrorOr<T>> SendAsync<T>(ServiceProvider services, IRequest<ErrorOr<T>> request)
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

    private static NpgsqlCommand CreateCommand(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static PostgreSqlContainer? BuildContainerIfNeeded() =>
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PAYMENTS_TEST_CONNECTION_STRING"))
            ? new PostgreSqlBuilder()
                .WithImage("postgres:16.1-alpine3.19")
                .WithDatabase("payments_config_test")
                .WithUsername("postgres")
                .WithPassword("postgres")
                .Build()
            : null;

    private sealed class StubShamCashCheckoutProvider : ICheckoutProvider
    {
        public string ProviderName => "sham-cash";

        public bool SupportsCurrencyRoute(string integrationCurrency, string settlementCurrency, PresentmentMode presentmentMode) =>
            presentmentMode == PresentmentMode.Exact
            && integrationCurrency == settlementCurrency
            && integrationCurrency is "SYP" or "USD";

        public Task<ErrorOr<HostedCheckoutResult>> CreateHostedCheckoutAsync(HostedCheckoutRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<ErrorOr<HostedCheckoutResult>>(new HostedCheckoutResult(
                $"sc-{request.CheckoutSessionId:N}",
                $"https://shamcash.example/pay/{request.CheckoutSessionId:N}",
                DateTime.UtcNow.AddMinutes(30),
                new ProviderCheckoutMetadata("AZ1-TEST", "addr", "Academy")));
    }
}
