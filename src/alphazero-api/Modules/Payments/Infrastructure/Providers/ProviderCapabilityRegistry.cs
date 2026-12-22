using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Providers;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers;

public sealed class ProviderCapabilityRegistry : IProviderCapabilityRegistry
{
    private readonly IReadOnlyDictionary<string, ICheckoutProvider> _checkoutProviders;
    private readonly IReadOnlyDictionary<string, IProviderEventNormalizer> _normalizers;
    private readonly IReadOnlyDictionary<string, IProviderReconciler> _reconcilers;
    private readonly IReadOnlyDictionary<string, IRefundProvider> _refundProviders;
    private readonly HashSet<string> _registeredProviders;

    public ProviderCapabilityRegistry(
        IEnumerable<ICheckoutProvider> checkoutProviders,
        IEnumerable<IProviderEventNormalizer> normalizers,
        IEnumerable<IProviderReconciler> reconcilers,
        IEnumerable<IRefundProvider> refundProviders)
    {
        _checkoutProviders = checkoutProviders.ToDictionary(provider => provider.ProviderName, StringComparer.Ordinal);
        _normalizers = normalizers.ToDictionary(normalizer => normalizer.ProviderName, StringComparer.Ordinal);
        _reconcilers = reconcilers.ToDictionary(reconciler => reconciler.ProviderName, StringComparer.Ordinal);
        _refundProviders = refundProviders.ToDictionary(refund => refund.ProviderName, StringComparer.Ordinal);

        _registeredProviders = new HashSet<string>(StringComparer.Ordinal);
        _registeredProviders.UnionWith(_checkoutProviders.Keys);
        _registeredProviders.UnionWith(_normalizers.Keys);
        _registeredProviders.UnionWith(_reconcilers.Keys);
        _registeredProviders.UnionWith(_refundProviders.Keys);
    }

    public bool IsProviderRegistered(string providerName) =>
        !string.IsNullOrWhiteSpace(providerName) && _registeredProviders.Contains(providerName);

    public ErrorOr<ICheckoutProvider> ResolveCheckoutProvider(ProviderName providerName) =>
        Resolve(_checkoutProviders, providerName, "hosted-checkout");

    public ErrorOr<IProviderEventNormalizer> ResolveEventNormalizer(ProviderName providerName) =>
        Resolve(_normalizers, providerName, "event-normalization");

    public ErrorOr<IProviderReconciler> ResolveReconciler(ProviderName providerName) =>
        Resolve(_reconcilers, providerName, "reconciliation");

    public ErrorOr<IRefundProvider> ResolveRefundProvider(ProviderName providerName) =>
        Resolve(_refundProviders, providerName, "refund");

    public bool SupportsCurrencyRoute(
        ProviderName providerName,
        string integrationCurrency,
        string settlementCurrency,
        PresentmentMode presentmentMode) =>
        _checkoutProviders.TryGetValue(providerName.Value, out var checkoutProvider)
        && checkoutProvider.SupportsCurrencyRoute(integrationCurrency, settlementCurrency, presentmentMode);

    public Task<ErrorOr<Success>> ValidateAccountSettlementCurrencyAsync(
        ProviderName providerName,
        ProviderEnvironment environment,
        string externalAccountId,
        string credentialSecretName,
        string settlementCurrency,
        CancellationToken cancellationToken)
    {
        if (!_checkoutProviders.TryGetValue(providerName.Value, out var checkoutProvider))
            return Task.FromResult<ErrorOr<Success>>(Result.Success);

        return checkoutProvider.ValidateAccountSettlementCurrencyAsync(
            environment, externalAccountId, credentialSecretName, settlementCurrency, cancellationToken);
    }

    private static ErrorOr<TCapability> Resolve<TCapability>(
        IReadOnlyDictionary<string, TCapability> map,
        ProviderName providerName,
        string capabilityName) =>
        map.TryGetValue(providerName.Value, out var capability)
            ? ErrorOrFactory.From(capability)
            : Error.NotFound("Payments.ProviderCapabilityUnavailable",
                $"Provider '{providerName.Value}' has no {capabilityName} capability registered.");
}
