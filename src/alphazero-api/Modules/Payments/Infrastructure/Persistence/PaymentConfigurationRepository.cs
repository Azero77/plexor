using AlphaZero.Modules.Payments.Application.Settings;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Settings;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Payments.Infrastructure.Persistence;

public sealed class PaymentConfigurationRepository(AppDbContext context) : IPaymentConfigurationRepository
{
    public async Task<AcademyPaymentSettings?> GetSettingsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var row = await context.AcademyPaymentSettings.AsNoTracking()
            .SingleOrDefaultAsync(settings => settings.TenantId == tenantId, cancellationToken);
        return row is null ? null : AcademyPaymentSettings.Reconstitute(row.Id, row.TenantId, row.OnlineSellingEnabled,
            row.CommissionShare, row.RefundWindowDays, row.UpdatedByUserId, row.CreatedAt, row.UpdatedAt);
    }

    public async Task AddSettingsAsync(AcademyPaymentSettings settings, CancellationToken cancellationToken) =>
        await context.AcademyPaymentSettings.AddAsync(new AcademyPaymentSettingDataModel
        {
            Id = settings.Id, TenantId = settings.TenantId, OnlineSellingEnabled = settings.OnlineSellingEnabled,
            CommissionShare = settings.CommissionShare, RefundWindowDays = settings.RefundWindowDays,
            UpdatedByUserId = settings.UpdatedByUserId, CreatedAt = settings.CreatedAt, UpdatedAt = settings.UpdatedAt
        }, cancellationToken);

    public async Task UpdateSettingsAsync(AcademyPaymentSettings settings, CancellationToken cancellationToken)
    {
        var affected = await context.AcademyPaymentSettings
            .Where(candidate => candidate.Id == settings.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(candidate => candidate.OnlineSellingEnabled, settings.OnlineSellingEnabled)
                .SetProperty(candidate => candidate.CommissionShare, settings.CommissionShare)
                .SetProperty(candidate => candidate.RefundWindowDays, settings.RefundWindowDays)
                .SetProperty(candidate => candidate.UpdatedByUserId, settings.UpdatedByUserId)
                .SetProperty(candidate => candidate.UpdatedAt, settings.UpdatedAt),
                cancellationToken);

        if (affected != 1)
        {
            throw new InvalidOperationException(
                $"AcademyPaymentSettings {settings.Id} update affected {affected} rows.");
        }
    }

    public Task<bool> ProviderExistsAsync(ProviderName provider, CancellationToken cancellationToken) =>
        context.PaymentProviders.AsNoTracking()
            .AnyAsync(candidate => candidate.Name == provider.Value && candidate.IsEnabled, cancellationToken);

    public async Task<IReadOnlyList<string>> GetEnabledProviderNamesAsync(CancellationToken cancellationToken) =>
        await context.PaymentProviders.AsNoTracking()
            .Where(provider => provider.IsEnabled)
            .Select(provider => provider.Name)
            .ToListAsync(cancellationToken);

    public async Task EnsureAcademyPayableAccountsAsync(Guid tenantId, DateTime now, CancellationToken cancellationToken)
    {
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Payments"."LedgerAccounts"
                ("Id", "Name", "Role", "Type", "Currency", "TenantId", "ProviderAccountId", "IsActive", "CreatedAt")
            SELECT gen_random_uuid(), 'Academy Payable', 'AcademyPayable', 'Liability', r."SettlementCurrency", {tenantId}, r."ProviderAccountId", true, {now}
            FROM (
                SELECT DISTINCT "ProviderAccountId", "SettlementCurrency"
                FROM "Payments"."ProviderCurrencyRoutes"
                WHERE "IsEnabled" = true
            ) r
            ON CONFLICT ("TenantId", "ProviderAccountId", "Currency")
                WHERE "Role" = 'AcademyPayable'
            DO NOTHING;
            """, cancellationToken);
    }

    public async Task EnsureStructuralLedgerAccountsAsync(Guid providerAccountId, ProviderName provider, string currency,
        DateTime now, CancellationToken cancellationToken)
    {
        var assetName = provider.Value switch
        {
            "sham-cash" => "ShamCash Wallet",
            "stripe" => "Stripe Clearing",
            _ => $"{provider.Value} Asset"
        };

        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Payments"."LedgerAccounts"
                ("Id", "Name", "Role", "Type", "Currency", "TenantId", "ProviderAccountId", "IsActive", "CreatedAt")
            VALUES
                ({Guid.CreateVersion7()}, {assetName}, 'ProviderAsset', 'Asset', {currency}, NULL, {providerAccountId}, true, {now}),
                ({Guid.CreateVersion7()}, 'Platform Revenue', 'PlatformRevenue', 'Income', {currency}, NULL, {providerAccountId}, true, {now}),
                ({Guid.CreateVersion7()}, 'Provider Fees', 'ProviderFees', 'Expense', {currency}, NULL, {providerAccountId}, true, {now}),
                ({Guid.CreateVersion7()}, 'Unapplied Funds', 'UnappliedFunds', 'Liability', {currency}, NULL, {providerAccountId}, true, {now})
            ON CONFLICT ("Role", "ProviderAccountId", "Currency")
                WHERE "TenantId" IS NULL AND "ProviderAccountId" IS NOT NULL
            DO NOTHING;
            """, cancellationToken);

        await PaymentsPersistenceHelpers.EnsureBankLedgerAccountAsync(context, currency, now, cancellationToken);
    }

    public async Task<ProviderConfiguration?> GetProviderConfigurationAsync(Guid providerAccountId, CancellationToken cancellationToken)
    {
        var row = await context.ProviderAccounts.AsNoTracking()
            .Include(account => account.ProviderCurrencyRoutes)
            .SingleOrDefaultAsync(account => account.Id == providerAccountId, cancellationToken);
        if (row is null) return null;
        var provider = ProviderName.Create(row.ProviderName).Value;
        var routes = row.ProviderCurrencyRoutes.Select(route => ProviderCurrencyRoute.Reconstitute(route.Id, route.ProviderAccountId,
            route.IntegrationCurrency, route.SettlementCurrency, Enum.Parse<PresentmentMode>(route.PresentmentMode),
            route.IsEnabled, route.ShortHoldDays, route.ReserveRate, route.DisputeHoldDays,
            route.RequiresDailyReconciliation));
        return ProviderConfiguration.Reconstitute(row.Id, provider, Enum.Parse<ProviderEnvironment>(row.Environment),
            row.ExternalAccountId, Enum.Parse<ProviderAccountStatus>(row.Status), row.CredentialSecretName,
            row.WebhookSecretName, routes, row.CreatedAt, row.UpdatedAt);
    }

    public async Task AddProviderConfigurationAsync(ProviderConfiguration configuration, CancellationToken cancellationToken) =>
        await context.ProviderAccounts.AddAsync(new ProviderAccountDataModel
        {
            Id = configuration.Id, ProviderName = configuration.Provider.Value, Environment = configuration.Environment.ToString(),
            ExternalAccountId = configuration.ExternalAccountId, Status = configuration.Status.ToString(),
            CredentialSecretName = configuration.CredentialSecretName, WebhookSecretName = configuration.WebhookSecretName,
            CreatedAt = configuration.CreatedAt, UpdatedAt = configuration.UpdatedAt
        }, cancellationToken);

    public async Task UpdateProviderConfigurationAsync(ProviderConfiguration configuration, CancellationToken cancellationToken)
    {
        if (configuration.ExpectedPreviousStatus is { } expectedPrev)
        {
            var expectedStatus = expectedPrev.ToString();
            var nextStatus = configuration.Status.ToString();
            var affected = await context.ProviderAccounts
                .Where(a => a.Id == configuration.Id && a.Status == expectedStatus)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(a => a.Status, nextStatus)
                    .SetProperty(a => a.UpdatedAt, configuration.UpdatedAt),
                    cancellationToken);

            if (affected != 1)
            {
                throw new InvalidOperationException(
                    $"ProviderAccount {configuration.Id} transition from '{expectedStatus}' to '{nextStatus}' affected {affected} rows.");
            }
        }
        else if (configuration.UpdatedAt is { } updatedAt)
        {
            await context.ProviderAccounts
                .Where(a => a.Id == configuration.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(a => a.CredentialSecretName, configuration.CredentialSecretName)
                    .SetProperty(a => a.WebhookSecretName, configuration.WebhookSecretName)
                    .SetProperty(a => a.UpdatedAt, updatedAt),
                    cancellationToken);
        }

        foreach (var route in configuration.Routes)
        {
            var presentmentMode = route.PresentmentMode.ToString();
            var routeUpdated = await context.ProviderCurrencyRoutes
                .Where(candidate => candidate.Id == route.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(candidate => candidate.IsEnabled, route.IsEnabled)
                    .SetProperty(candidate => candidate.ShortHoldDays, route.ShortHoldDays)
                    .SetProperty(candidate => candidate.ReserveRate, route.ReserveRate)
                    .SetProperty(candidate => candidate.DisputeHoldDays, route.DisputeHoldDays)
                    .SetProperty(candidate => candidate.RequiresDailyReconciliation, route.RequiresDailyReconciliation),
                    cancellationToken);

            if (routeUpdated == 0)
            {
                await context.ProviderCurrencyRoutes.AddAsync(new ProviderCurrencyRouteDataModel
                {
                    Id = route.Id, ProviderAccountId = configuration.Id, IntegrationCurrency = route.IntegrationCurrency,
                    SettlementCurrency = route.SettlementCurrency, PresentmentMode = presentmentMode,
                    IsEnabled = route.IsEnabled, ShortHoldDays = route.ShortHoldDays, ReserveRate = route.ReserveRate,
                    DisputeHoldDays = route.DisputeHoldDays, RequiresDailyReconciliation = route.RequiresDailyReconciliation
                }, cancellationToken);
            }
        }
    }

    public Task<Guid> AddAuditAsync(
        Guid? tenantId,
        Guid aggregateId,
        string action,
        string payloadJson,
        DateTime occurredAt,
        CancellationToken cancellationToken) =>
        PaymentsPersistenceHelpers.AddAuditAsync(context, tenantId, aggregateId, action, payloadJson, occurredAt, cancellationToken);
}
