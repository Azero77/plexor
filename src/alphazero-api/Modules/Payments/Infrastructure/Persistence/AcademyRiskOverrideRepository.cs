using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Settings;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Payments.Infrastructure.Persistence;

public sealed class AcademyRiskOverrideRepository(AppDbContext context) : IAcademyRiskOverrideRepository
{
    public async Task<ProviderCurrencyRoute?> GetRouteAsync(Guid routeId, CancellationToken cancellationToken)
    {
        var row = await context.ProviderCurrencyRoutes.AsNoTracking()
            .SingleOrDefaultAsync(r => r.Id == routeId, cancellationToken);
        return row is null
            ? null
            : ProviderCurrencyRoute.Reconstitute(
                row.Id,
                row.ProviderAccountId,
                row.IntegrationCurrency,
                row.SettlementCurrency,
                Enum.Parse<PresentmentMode>(row.PresentmentMode),
                row.IsEnabled,
                row.ShortHoldDays,
                row.ReserveRate,
                row.DisputeHoldDays,
                row.RequiresDailyReconciliation);
    }

    public async Task<AcademyProviderRiskOverride?> GetAsync(
        Guid tenantId,
        Guid routeId,
        CancellationToken cancellationToken)
    {
        var row = await context.AcademyProviderRiskOverrides.AsNoTracking()
            .SingleOrDefaultAsync(
                o => o.TenantId == tenantId && o.ProviderCurrencyRouteId == routeId,
                cancellationToken);
        return row is null ? null : ToDomain(row);
    }

    public async Task<IReadOnlyList<AcademyProviderRiskOverride>> ListByRouteAsync(
        Guid routeId,
        CancellationToken cancellationToken)
    {
        var rows = await context.AcademyProviderRiskOverrides.AsNoTracking()
            .Where(o => o.ProviderCurrencyRouteId == routeId)
            .OrderBy(o => o.TenantId)
            .ToListAsync(cancellationToken);
        return rows.Select(ToDomain).ToArray();
    }

    public async Task UpsertAsync(AcademyProviderRiskOverride riskOverride, CancellationToken cancellationToken)
    {
        var updatedAt = PaymentTimestamps.NormalizeUtc(riskOverride.UpdatedAt);
        var updated = await context.AcademyProviderRiskOverrides
            .Where(o => o.TenantId == riskOverride.TenantId
                && o.ProviderCurrencyRouteId == riskOverride.ProviderCurrencyRouteId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(o => o.ShortHoldDays, riskOverride.ShortHoldDays)
                .SetProperty(o => o.ReserveRate, riskOverride.ReserveRate)
                .SetProperty(o => o.DisputeHoldDays, riskOverride.DisputeHoldDays)
                .SetProperty(o => o.UpdatedByUserId, riskOverride.UpdatedByUserId)
                .SetProperty(o => o.UpdatedAt, updatedAt),
                cancellationToken);

        if (updated == 0)
        {
            await context.AcademyProviderRiskOverrides.AddAsync(new AcademyProviderRiskOverrideDataModel
            {
                Id = riskOverride.Id,
                TenantId = riskOverride.TenantId,
                ProviderCurrencyRouteId = riskOverride.ProviderCurrencyRouteId,
                ShortHoldDays = riskOverride.ShortHoldDays,
                ReserveRate = riskOverride.ReserveRate,
                DisputeHoldDays = riskOverride.DisputeHoldDays,
                UpdatedByUserId = riskOverride.UpdatedByUserId,
                UpdatedAt = updatedAt
            }, cancellationToken);
        }

        var payload = JsonSerializer.Serialize(new
        {
            routeId = riskOverride.ProviderCurrencyRouteId,
            tenantId = riskOverride.TenantId,
            actorUserId = riskOverride.UpdatedByUserId,
            shortHoldDays = riskOverride.ShortHoldDays,
            reserveRate = riskOverride.ReserveRate,
            disputeHoldDays = riskOverride.DisputeHoldDays
        });

        await PaymentsPersistenceHelpers.AddAuditAsync(
            context,
            riskOverride.TenantId,
            riskOverride.Id,
            "AcademyProviderRiskOverrideUpdated",
            payload,
            updatedAt,
            cancellationToken);
    }

    private static AcademyProviderRiskOverride ToDomain(AcademyProviderRiskOverrideDataModel row) =>
        AcademyProviderRiskOverride.Reconstitute(
            row.Id,
            row.TenantId,
            row.ProviderCurrencyRouteId,
            row.ShortHoldDays,
            row.ReserveRate,
            row.DisputeHoldDays,
            row.UpdatedByUserId,
            PaymentTimestamps.NormalizeUtc(row.UpdatedAt));
}
