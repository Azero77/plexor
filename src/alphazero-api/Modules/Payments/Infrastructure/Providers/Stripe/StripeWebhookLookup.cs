using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;

internal sealed class StripeWebhookLookup(AppDbContext context) : IStripeWebhookLookup
{
    public async Task<IReadOnlyList<StripeAccountSnapshot>> GetStripeAccountsAsync(CancellationToken cancellationToken)
    {
        var rows = await context.ProviderAccounts.AsNoTracking()
            .Where(a => a.ProviderName == "stripe")
            .Select(a => new
            {
                a.Id,
                a.Environment,
                a.ExternalAccountId,
                a.Status,
                a.WebhookSecretName,
                a.CredentialSecretName
            })
            .ToListAsync(cancellationToken);

        return rows.Select(r => new StripeAccountSnapshot(
                r.Id,
                Enum.Parse<ProviderEnvironment>(r.Environment),
                r.ExternalAccountId,
                Enum.Parse<ProviderAccountStatus>(r.Status),
                r.WebhookSecretName,
                r.CredentialSecretName))
            .ToArray();
    }

    public async Task<StripeSessionExpectation?> GetSessionExpectationAsync(
        Guid? checkoutSessionId,
        Guid providerAccountId,
        string? externalCheckoutId,
        CancellationToken cancellationToken)
    {
        if (checkoutSessionId is { } id && id != Guid.Empty)
        {
            var byId = await (
                from s in context.CheckoutSessions.AsNoTracking()
                join p in context.Prices.AsNoTracking() on s.PriceId equals p.Id
                join r in context.ProviderCurrencyRoutes.AsNoTracking() on s.ProviderCurrencyRouteId equals r.Id
                where r.ProviderAccountId == providerAccountId && s.Id == id
                select new StripeSessionExpectationProjection(
                    s.Id,
                    s.ExternalCheckoutId,
                    p.Amount,
                    r.SettlementCurrency,
                    r.IntegrationCurrency,
                    r.PresentmentMode,
                    s.Status))
                .SingleOrDefaultAsync(cancellationToken);
            if (byId is not null)
                return byId.ToExpectation();
        }

        if (!string.IsNullOrWhiteSpace(externalCheckoutId))
        {
            var byExt = await (
                from s in context.CheckoutSessions.AsNoTracking()
                join p in context.Prices.AsNoTracking() on s.PriceId equals p.Id
                join r in context.ProviderCurrencyRoutes.AsNoTracking() on s.ProviderCurrencyRouteId equals r.Id
                where r.ProviderAccountId == providerAccountId && s.ExternalCheckoutId == externalCheckoutId
                select new StripeSessionExpectationProjection(
                    s.Id,
                    s.ExternalCheckoutId,
                    p.Amount,
                    r.SettlementCurrency,
                    r.IntegrationCurrency,
                    r.PresentmentMode,
                    s.Status))
                .SingleOrDefaultAsync(cancellationToken);
            return byExt?.ToExpectation();
        }

        return null;
    }

    public async Task<StripePurchaseLookupResult?> FindPurchaseByPaymentIntentOrChargeAsync(
        Guid providerAccountId,
        string? paymentIntentId,
        string? chargeId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(paymentIntentId))
        {
            var byPi = await context.Purchases.AsNoTracking()
                .Where(p => p.ProviderAccountId == providerAccountId && p.ExternalPaymentId == paymentIntentId)
                .Select(p => new StripePurchaseLookupResult(p.Id, p.SettlementCurrency))
                .FirstOrDefaultAsync(cancellationToken);
            if (byPi is not null)
                return byPi;
        }

        if (!string.IsNullOrWhiteSpace(chargeId))
        {
            var byCharge = await context.Purchases.AsNoTracking()
                .Where(p => p.ProviderAccountId == providerAccountId && p.ExternalPaymentId == chargeId)
                .Select(p => new StripePurchaseLookupResult(p.Id, p.SettlementCurrency))
                .FirstOrDefaultAsync(cancellationToken);
            if (byCharge is not null)
                return byCharge;
        }

        return null;
    }

    private sealed record StripeSessionExpectationProjection(
        Guid CheckoutSessionId,
        string? ExternalCheckoutId,
        decimal LockedAmount,
        string SettlementCurrency,
        string IntegrationCurrency,
        string PresentmentMode,
        string Status)
    {
        public StripeSessionExpectation ToExpectation() => new(
            CheckoutSessionId,
            LockedAmount,
            SettlementCurrency,
            IntegrationCurrency,
            Enum.Parse<PresentmentMode>(PresentmentMode),
            Enum.Parse<CheckoutSessionStatus>(Status));
    }
}
