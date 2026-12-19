using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Providers;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;

internal sealed record StripeAccountSnapshot(
    Guid ProviderAccountId,
    ProviderEnvironment Environment,
    string ExternalAccountId,
    ProviderAccountStatus Status,
    string WebhookSecretName,
    string CredentialSecretName);

internal sealed record StripeSessionExpectation(
    Guid CheckoutSessionId,
    decimal LockedAmount,
    string SettlementCurrency,
    string IntegrationCurrency,
    PresentmentMode PresentmentMode,
    CheckoutSessionStatus Status);

internal sealed record StripePurchaseLookupResult(
    Guid PurchaseId,
    string SettlementCurrency);

internal interface IStripeWebhookLookup
{
    Task<IReadOnlyList<StripeAccountSnapshot>> GetStripeAccountsAsync(CancellationToken cancellationToken);

    Task<StripeSessionExpectation?> GetSessionExpectationAsync(
        Guid? checkoutSessionId,
        Guid providerAccountId,
        string? externalCheckoutId,
        CancellationToken cancellationToken);

    Task<StripePurchaseLookupResult?> FindPurchaseByPaymentIntentOrChargeAsync(
        Guid providerAccountId,
        string? paymentIntentId,
        string? chargeId,
        CancellationToken cancellationToken);
}
