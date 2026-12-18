using System.Linq.Expressions;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Infrastructure.Persistence;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public sealed class ShamCashSessionLookup(AppDbContext context) : IShamCashSessionLookup
{
    public async Task<IReadOnlyList<ShamCashAccountSnapshot>> GetShamCashAccountsAsync(
        CancellationToken cancellationToken)
    {
        var rows = await context.ProviderAccounts.AsNoTracking()
            .Where(account => account.ProviderName == "sham-cash")
            .Select(account => new
            {
                account.Id,
                account.ExternalAccountId,
                account.Environment,
                account.CredentialSecretName,
                account.WebhookSecretName,
                account.Status,
                EnabledCurrencies = account.ProviderCurrencyRoutes
                    .Where(r => r.IsEnabled)
                    .Select(r => r.SettlementCurrency)
                    .ToList()
            })
            .ToListAsync(cancellationToken);

        return rows.Select(row => new ShamCashAccountSnapshot(
            row.Id,
            row.ExternalAccountId,
            Enum.Parse<ProviderEnvironment>(row.Environment),
            row.CredentialSecretName,
            row.WebhookSecretName,
            Enum.Parse<ProviderAccountStatus>(row.Status),
            row.EnabledCurrencies)).ToArray();
    }

    public async Task<ShamCashSessionCandidate?> FindSessionByOrderOrExternalIdAsync(
        Guid providerAccountId,
        Guid? orderSessionId,
        string? externalCheckoutId,
        CancellationToken cancellationToken)
    {
        if (orderSessionId is { } sessionId && sessionId != Guid.Empty)
        {
            var byOrder = await context.CheckoutSessions.AsNoTracking()
                .Where(s => s.Id == sessionId && s.ProviderCurrencyRoute.ProviderAccountId == providerAccountId)
                .Select(SessionProjection)
                .SingleOrDefaultAsync(cancellationToken);

            if (byOrder is not null)
                return ToCandidate(byOrder);
        }

        if (!string.IsNullOrWhiteSpace(externalCheckoutId))
        {
            var byExternal = await context.CheckoutSessions.AsNoTracking()
                .Where(s => s.ProviderCurrencyRoute.ProviderAccountId == providerAccountId
                            && s.ExternalCheckoutId == externalCheckoutId)
                .Select(SessionProjection)
                .FirstOrDefaultAsync(cancellationToken);

            if (byExternal is not null)
                return ToCandidate(byExternal);
        }

        return null;
    }

    public async Task<IReadOnlyList<ShamCashSessionCandidate>> FindCandidateSessionsInWindowAsync(
        Guid providerAccountId,
        DateTime windowStartUtc,
        DateTime windowEndUtc,
        CancellationToken cancellationToken)
    {
        var start = PaymentTimestamps.NormalizeUtc(windowStartUtc);
        var end = PaymentTimestamps.NormalizeUtc(windowEndUtc);

        var rows = await context.CheckoutSessions.AsNoTracking()
            .Where(s => s.ProviderCurrencyRoute.ProviderAccountId == providerAccountId
                        && s.CreatedAt >= start
                        && s.CreatedAt <= end)
            .OrderByDescending(s => s.CreatedAt)
            .Select(SessionProjection)
            .ToListAsync(cancellationToken);

        return rows.Select(ToCandidate).ToArray();
    }

    public async Task<IReadOnlyList<ShamCashSessionCandidate>> FindStalePendingSessionsAsync(
        Guid providerAccountId,
        DateTime createdBeforeUtc,
        int limit,
        CancellationToken cancellationToken)
    {
        var cutoff = PaymentTimestamps.NormalizeUtc(createdBeforeUtc);
        var rows = await context.CheckoutSessions.AsNoTracking()
            .Where(s => s.ProviderCurrencyRoute.ProviderAccountId == providerAccountId
                        && s.Status == "Pending"
                        && s.ExternalCheckoutId != null
                        && s.CreatedAt <= cutoff)
            .OrderBy(s => s.CreatedAt)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(SessionProjection)
            .ToListAsync(cancellationToken);

        return rows.Select(ToCandidate).ToArray();
    }

    private static readonly Expression<Func<CheckoutSessionDataModel, SessionRow>> SessionProjection = s =>
        new SessionRow(
            s.Id,
            s.ProviderCurrencyRoute.ProviderAccountId,
            s.ExternalCheckoutId,
            s.Status,
            s.CreatedAt,
            s.Price.Amount,
            s.Price.Currency,
            s.ProviderCurrencyRoute.IntegrationCurrency,
            s.ProviderCurrencyRoute.SettlementCurrency,
            s.ProviderCurrencyRoute.PresentmentMode,
            s.Purchase != null ? s.Purchase.ProviderTransaction.ExternalTransactionId : null);

    private static ShamCashSessionCandidate ToCandidate(SessionRow row) => new(
        row.Id,
        row.ProviderAccountId,
        row.ExternalCheckoutId,
        row.Status,
        PaymentTimestamps.NormalizeUtc(row.CreatedAt),
        row.LockedAmount,
        row.LockedCurrency,
        row.IntegrationCurrency,
        Enum.Parse<PresentmentMode>(row.PresentmentMode),
        row.FundingExternalTransactionId,
        row.SettlementCurrency);

    private sealed record SessionRow(
        Guid Id,
        Guid ProviderAccountId,
        string? ExternalCheckoutId,
        string Status,
        DateTime CreatedAt,
        decimal LockedAmount,
        string LockedCurrency,
        string IntegrationCurrency,
        string SettlementCurrency,
        string PresentmentMode,
        string? FundingExternalTransactionId);
}
