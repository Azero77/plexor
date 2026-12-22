using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Settings;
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

public sealed class AcademyRiskOverrideTests : IAsyncLifetime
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
    public async Task Upsert_and_list_risk_overrides_enforce_stricter_policy_hold_order_and_write_audit_logs()
    {
        var routeId = Guid.NewGuid();
        var providerAccountId = Guid.NewGuid();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using (var conn = await OpenAsync())
        {
            await ExecuteAsync(conn, """
                INSERT INTO "Payments"."ProviderAccounts" ("Id","ProviderName","Environment","ExternalAccountId","Status","CredentialSecretName","WebhookSecretName","CreatedAt")
                VALUES (@provider,'stripe','Test','acct_risk_override','Active','kv/stripe','kv/hook',@now);
                INSERT INTO "Payments"."ProviderCurrencyRoutes" ("Id","ProviderAccountId","IntegrationCurrency","SettlementCurrency","PresentmentMode","IsEnabled","ShortHoldDays","ReserveRate","DisputeHoldDays","RequiresDailyReconciliation")
                VALUES (@route,@provider,'USD','USD','Adaptive',true,14,0.10,120,false);
                """, ("provider", providerAccountId), ("route", routeId), ("now", now));
        }

        await using var services = BuildServices();

        // Missing route -> NotFound
        var missing = await SendAsync(services, new UpsertAcademyProviderRiskOverride(
            tenantA, Guid.NewGuid(), 21, null, null, actorId));
        missing.IsError.Should().BeTrue();
        missing.FirstError.Type.Should().Be(ErrorType.NotFound);

        // Weaker than route default -> Validation error
        var weaker = await SendAsync(services, new UpsertAcademyProviderRiskOverride(
            tenantA, routeId, 7, null, null, actorId));
        weaker.IsError.Should().BeTrue();
        weaker.FirstError.Code.Should().Be("RiskOverride.WeakerThanDefault");

        // Effective hold order inverted (ShortHoldDays 130 > route default DisputeHoldDays 120) -> Validation error
        var inverted = await SendAsync(services, new UpsertAcademyProviderRiskOverride(
            tenantA, routeId, 130, null, null, actorId));
        inverted.IsError.Should().BeTrue();
        inverted.FirstError.Code.Should().Be("RiskOverride.HoldOrder");

        // Valid sparse insert for Tenant A
        var inserted = await SendAsync(services, new UpsertAcademyProviderRiskOverride(
            tenantA, routeId, 30, 0.20m, null, actorId));
        inserted.IsError.Should().BeFalse();
        inserted.Value.TenantId.Should().Be(tenantA);
        inserted.Value.ProviderCurrencyRouteId.Should().Be(routeId);
        inserted.Value.ShortHoldDays.Should().Be(30);
        inserted.Value.ReserveRate.Should().Be(0.20m);
        inserted.Value.DisputeHoldDays.Should().BeNull();
        inserted.Value.EffectiveShortHoldDays.Should().Be(30);
        inserted.Value.EffectiveReserveRate.Should().Be(0.20m);
        inserted.Value.EffectiveDisputeHoldDays.Should().Be(120);

        // Valid update for Tenant A (keeping same Id)
        var updated = await SendAsync(services, new UpsertAcademyProviderRiskOverride(
            tenantA, routeId, 45, null, 180, actorId));
        updated.IsError.Should().BeFalse();
        updated.Value.Id.Should().Be(inserted.Value.Id);
        updated.Value.ShortHoldDays.Should().Be(45);
        updated.Value.ReserveRate.Should().BeNull();
        updated.Value.DisputeHoldDays.Should().Be(180);
        updated.Value.EffectiveReserveRate.Should().Be(0.10m);

        // Valid override for Tenant B
        var tenantBInsert = await SendAsync(services, new UpsertAcademyProviderRiskOverride(
            tenantB, routeId, null, 0.25m, 150, actorId));
        tenantBInsert.IsError.Should().BeFalse();

        // List returns both overrides with effective policy
        var list = await SendAsync(services, new ListRouteRiskOverrides(routeId));
        list.IsError.Should().BeFalse();
        list.Value.Should().HaveCount(2);
        list.Value.Should().Contain(x => x.TenantId == tenantA && x.EffectiveDisputeHoldDays == 180);
        list.Value.Should().Contain(x => x.TenantId == tenantB && x.EffectiveReserveRate == 0.25m);

        // Missing route on GET -> NotFound
        var missingList = await SendAsync(services, new ListRouteRiskOverrides(Guid.NewGuid()));
        missingList.IsError.Should().BeTrue();
        missingList.FirstError.Type.Should().Be(ErrorType.NotFound);

        // Verify audit logs written for all 3 successful upserts
        await using (var conn = await OpenAsync())
        {
            var auditCount = await ScalarAsync<long>(conn,
                "SELECT count(*) FROM \"Payments\".\"PaymentsAuditLogs\" WHERE \"Action\" = 'AcademyProviderRiskOverrideUpdated';");
            auditCount.Should().Be(3);

            var payloadJson = await ScalarAsync<string>(conn,
                "SELECT \"Payload\"::text FROM \"Payments\".\"PaymentsAuditLogs\" WHERE \"Action\" = 'AcademyProviderRiskOverrideUpdated' AND \"TenantId\" = @tenant ORDER BY \"OccurredAt\" DESC LIMIT 1;",
                ("tenant", tenantA));
            using var doc = JsonDocument.Parse(payloadJson);
            doc.RootElement.GetProperty("routeId").GetGuid().Should().Be(routeId);
            doc.RootElement.GetProperty("actorUserId").GetGuid().Should().Be(actorId);
            doc.RootElement.GetProperty("shortHoldDays").GetInt16().Should().Be(45);
            doc.RootElement.GetProperty("disputeHoldDays").GetInt16().Should().Be(180);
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
        services.AddSingleton<AlphaZero.Shared.Domain.IClock, AlphaZero.Shared.Domain.Clock>();
        services.AddPaymentsPrivateInfrastructure(new ConfigurationBuilder().Build());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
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
                .WithDatabase("payments_risk_override_test")
                .WithUsername("postgres")
                .WithPassword("postgres")
                .Build()
            : null;
}
