using AlphaZero.Modules.Payments.Application.Observability;
using AlphaZero.Modules.Payments.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AlphaZero.Modules.Payments.Infrastructure.Observability;

/// <summary>
/// Read-only operational health check for the Payments module exposing stuck/failed webhooks,
/// open critical reconciliation findings, and oldest run ages per kind.
/// </summary>
public sealed class PaymentsHealthCheck(IServiceScopeFactory scopeFactory) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var conn = db.Database.GetDbConnection();
            var shouldClose = conn.State != System.Data.ConnectionState.Open;
            if (shouldClose)
                await conn.OpenAsync(cancellationToken);

            try
            {
                long stuckWebhooks;
                long failedWebhooks;
                await using (var whCmd = conn.CreateCommand())
                {
                    whCmd.CommandText = """
                        SELECT
                            COUNT(*) FILTER (WHERE "ProcessingOutcome" IS NULL AND "ReceivedAt" < now() - interval '5 minutes'),
                            COUNT(*) FILTER (WHERE "ProcessingOutcome" = 'Failed')
                        FROM "Payments"."WebhookEvents";
                        """;
                    await using var reader = await whCmd.ExecuteReaderAsync(cancellationToken);
                    await reader.ReadAsync(cancellationToken);
                    stuckWebhooks = reader.GetInt64(0);
                    failedWebhooks = reader.GetInt64(1);
                }

                var criticalByKind = new Dictionary<string, long>(StringComparer.Ordinal);
                long totalCritical = 0;
                await using (var findCmd = conn.CreateCommand())
                {
                    findCmd.CommandText = """
                        SELECT "Kind", COUNT(*)
                        FROM "Payments"."ReconciliationFindings"
                        WHERE "Severity" = 'Critical'
                          AND "ResolvedAt" IS NULL
                        GROUP BY "Kind";
                        """;
                    await using var reader = await findCmd.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        var kind = reader.GetString(0);
                        var count = reader.GetInt64(1);
                        criticalByKind[kind] = count;
                        totalCritical += count;
                    }
                }

                var reconciliationAges = new Dictionary<string, double>(StringComparer.Ordinal);
                await using (var recCmd = conn.CreateCommand())
                {
                    recCmd.CommandText = """
                        SELECT "Kind", MAX("FinishedAt")
                        FROM "Payments"."ReconciliationRuns"
                        WHERE "Status" = 'Completed' AND "FinishedAt" IS NOT NULL
                        GROUP BY "Kind";
                        """;
                    await using var reader = await recCmd.ExecuteReaderAsync(cancellationToken);
                    var utcNow = DateTime.UtcNow;
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        var kind = reader.GetString(0);
                        var lastCompleted = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
                        var ageSeconds = Math.Max(0d, (utcNow - lastCompleted).TotalSeconds);
                        reconciliationAges[kind] = ageSeconds;
                        PaymentsTelemetry.UpdateReconciliationAge(kind, "internal", lastCompleted, isStale: false);
                    }
                }

                var data = new Dictionary<string, object>
                {
                    ["stuckWebhooks"] = stuckWebhooks,
                    ["failedWebhooks"] = failedWebhooks,
                    ["openCriticalFindings"] = totalCritical,
                    ["criticalFindingsByKind"] = criticalByKind,
                    ["reconciliationLastAgeSeconds"] = reconciliationAges
                };

                if (totalCritical > 0 || stuckWebhooks > 0 || failedWebhooks > 0)
                {
                    return HealthCheckResult.Degraded(
                        $"Payments degraded: criticalFindings={totalCritical}, stuckWebhooks={stuckWebhooks}, failedWebhooks={failedWebhooks}.",
                        data: data);
                }

                return HealthCheckResult.Healthy("Payments operational health checks passed.", data);
            }
            finally
            {
                if (shouldClose)
                    await conn.CloseAsync();
            }
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Payments health check failed to query database.", ex);
        }
    }
}
