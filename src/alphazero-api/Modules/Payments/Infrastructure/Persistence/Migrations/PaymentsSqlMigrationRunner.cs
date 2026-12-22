using System.Reflection;
using AlphaZero.Modules.Payments.Infrastructure.Persistence;
using AlphaZero.Shared.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace AlphaZero.Modules.Payments.Infrastructure.Persistence.Migrations;

/// <summary>Applies the SQL baseline, then all generated EF Core Payments migrations.</summary>
public static class PaymentsSqlMigrationRunner
{
    public const string InitialMigrationId = "20261120000000_InitialPayments";
    public const string Slice3MigrationId = "20261130000000_Slice3ShamCashRefinements";
    public const string Slice3ApplyUnappliedTargetIntentMigrationId = "20261130010000_Slice3ApplyUnappliedTargetIntent";
    public const string Slice4MigrationId = "20261218000000_Slice4StripeRefinements";
    public const string Slice5MigrationId = "20261223000000_Slice5OperationsAndReporting";
    private const string InitialResourceSuffix = ".20261120000000_InitialPayments.sql";
    private const string Slice3ResourceSuffix = ".20261130000000_Slice3ShamCashRefinements.sql";
    private const string Slice3ApplyUnappliedTargetIntentResourceSuffix = ".20261130010000_Slice3ApplyUnappliedTargetIntent.sql";
    private const string Slice4ResourceSuffix = ".20261218000000_Slice4StripeRefinements.sql";
    private const string Slice5ResourceSuffix = ".20261223000000_Slice5OperationsAndReporting.sql";

    public static async Task ApplyConfiguredAsync(
        IConfiguration configuration,
        bool allowRuntimeConnectionFallback,
        CancellationToken cancellationToken = default)
    {
        var connectionString = configuration["Payments:MigrationConnectionString"];
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            if (!allowRuntimeConnectionFallback)
            {
                throw new InvalidOperationException(
                    "Payments:MigrationConnectionString must be configured for the deployment migration command. " +
                    "The migration principal must hold CREATEROLE and own the Payments schema or be a database administrator.");
            }

            connectionString = DatabaseSettings.GetDatabaseSettings(configuration).ConnectionString;
        }

        await ApplyAsync(connectionString, cancellationToken);

        var enabledProviders = ParseEnabledProviders(configuration);
        if (enabledProviders.Length > 0)
        {
            await EnableConfiguredProvidersAsync(connectionString, enabledProviders, cancellationToken);
        }
    }

    public static string[] ParseEnabledProviders(IConfiguration configuration)
    {
        var configured = configuration.GetSection("Payments:EnabledProviders").Get<string[]>();
        if (configured is null || configured.Length == 0)
            return [];

        return configured
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static async Task EnableConfiguredProvidersAsync(
        string connectionString,
        string[] enabledProviders,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        await SetMigrationRoleIfMemberAsync(connection, transaction: null, cancellationToken);

        await using var command = new NpgsqlCommand(
            """
            UPDATE "Payments"."PaymentProviders"
            SET "IsEnabled" = true
            WHERE "Name" = ANY(@providers)
              AND "IsEnabled" = false;
            """,
            connection);
        command.Parameters.AddWithValue("providers", enabledProviders);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task ApplyAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var lockCommand = new NpgsqlCommand(
                         "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('Payments.SqlMigrations', 0));",
                         connection,
                         transaction))
        {
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        var historyExists = await TableExistsAsync(connection, transaction, cancellationToken);
        if (historyExists)
        {
            await SetMigrationRoleIfMemberAsync(connection, transaction, cancellationToken);
        }

        if (!historyExists || !await IsAppliedAsync(connection, transaction, InitialMigrationId, cancellationToken))
        {
            await ExecuteEmbeddedMigrationAsync(connection, transaction, InitialResourceSuffix, cancellationToken);
        }

        await SetMigrationRoleIfMemberAsync(connection, transaction, cancellationToken);
        if (!await IsAppliedAsync(connection, transaction, Slice3MigrationId, cancellationToken))
        {
            await ExecuteEmbeddedMigrationAsync(connection, transaction, Slice3ResourceSuffix, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, Slice3ApplyUnappliedTargetIntentMigrationId, cancellationToken))
        {
            await ExecuteEmbeddedMigrationAsync(connection, transaction, Slice3ApplyUnappliedTargetIntentResourceSuffix, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, Slice4MigrationId, cancellationToken))
        {
            await ExecuteEmbeddedMigrationAsync(connection, transaction, Slice4ResourceSuffix, cancellationToken);
        }

        if (!await IsAppliedAsync(connection, transaction, Slice5MigrationId, cancellationToken))
        {
            await ExecuteEmbeddedMigrationAsync(connection, transaction, Slice5ResourceSuffix, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        await ApplyEfMigrationsAsync(connectionString, cancellationToken);
    }

    private static async Task ApplyEfMigrationsAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        await using (var roleCommand = new NpgsqlCommand(
                         "SELECT pg_catalog.to_regrole('payments_migration') IS NOT NULL " +
                         "AND pg_catalog.pg_has_role(current_user, 'payments_migration', 'MEMBER');",
                         connection))
        {
            if ((bool)(await roleCommand.ExecuteScalarAsync(cancellationToken) ?? false))
            {
                await using var setRoleCommand = new NpgsqlCommand("SET ROLE payments_migration;", connection);
                await setRoleCommand.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.MigrationsAssembly(typeof(AppDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__PaymentsMigrationHistory", AppDbContext.Schema);
            })
            .Options;

        await using var context = new AppDbContext(options);
        await context.Database.MigrateAsync(cancellationToken);
    }

    private static async Task<bool> TableExistsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_catalog.to_regclass('\"Payments\".\"__PaymentsMigrationHistory\"') IS NOT NULL;",
            connection,
            transaction);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken) ?? false);
    }

    private static async Task SetMigrationRoleIfMemberAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var roleCommand = new NpgsqlCommand(
            "SELECT pg_catalog.to_regrole('payments_migration') IS NOT NULL " +
            "AND pg_catalog.pg_has_role(current_user, 'payments_migration', 'MEMBER');",
            connection,
            transaction);
        if ((bool)(await roleCommand.ExecuteScalarAsync(cancellationToken) ?? false))
        {
            var setRoleSql = transaction is null
                ? "SET ROLE payments_migration;"
                : "SET LOCAL ROLE payments_migration;";
            await using var setRoleCommand = new NpgsqlCommand(setRoleSql, connection, transaction);
            await setRoleCommand.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task ExecuteEmbeddedMigrationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string resourceSuffix,
        CancellationToken cancellationToken)
    {
        var migrationSql = await ReadMigrationSqlAsync(resourceSuffix, cancellationToken);
        await using var migrationCommand = new NpgsqlCommand(migrationSql, connection, transaction)
        {
            CommandTimeout = 0
        };
        await migrationCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> IsAppliedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string migrationId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM \"Payments\".\"__PaymentsMigrationHistory\" WHERE \"MigrationId\" = @migrationId);",
            connection,
            transaction);
        command.Parameters.AddWithValue("migrationId", migrationId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken) ?? false);
    }

    private static async Task<string> ReadMigrationSqlAsync(string resourceSuffix, CancellationToken cancellationToken)
    {
        var assembly = typeof(PaymentsSqlMigrationRunner).Assembly;
        var resourceName = assembly.GetManifestResourceNames().SingleOrDefault(name => name.EndsWith(resourceSuffix, StringComparison.Ordinal));
        if (resourceName is null)
        {
            throw new InvalidOperationException($"Embedded Payments SQL migration {resourceSuffix} was not found.");
        }

        await using var stream = assembly.GetManifestResourceStream(resourceName)
                                 ?? throw new InvalidOperationException($"Could not open embedded migration {resourceName}.");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(cancellationToken);
    }
}
