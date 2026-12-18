using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Application.Providers;

public enum ProviderAccountHealthAction
{
    None,
    AutoDegrade,
    TryRecover
}

public sealed record ObservedProviderBalance(
    string Currency,
    decimal Available,
    decimal Blocked);

public sealed record ProviderReconciliationOutcome(
    ReconciliationRunStatus Status,
    IReadOnlyList<NewReconciliationFinding> Findings,
    IReadOnlyList<NormalizedWebhookAction> DiscoveredActions,
    IReadOnlyList<Guid> StaleExpiredSessionIds,
    ProviderAccountHealthAction HealthAction,
    DateTime? SyncedUntilUtc = null,
    IReadOnlyList<ObservedProviderBalance>? ObservedBalances = null,
    int TransactionsChecked = 0,
    int StaleInvoicesChecked = 0,
    bool AccountHealthy = true,
    bool BalancesChecked = false,
    bool RateLimited = false);

public interface IProviderReconciler
{
    string ProviderName { get; }
    Task<ErrorOr<ProviderReconciliationOutcome>> ReconcileAsync(
        Guid providerAccountId,
        ReconciliationRunKind kind,
        CancellationToken cancellationToken);
}

public interface IRefundProvider
{
    string ProviderName { get; }
}

public interface IProviderCapabilityRegistry
{
    bool IsProviderRegistered(string providerName);
    ErrorOr<ICheckoutProvider> ResolveCheckoutProvider(ProviderName providerName);
    ErrorOr<IProviderEventNormalizer> ResolveEventNormalizer(ProviderName providerName);
    ErrorOr<IProviderReconciler> ResolveReconciler(ProviderName providerName);
    ErrorOr<IRefundProvider> ResolveRefundProvider(ProviderName providerName);
    bool SupportsCurrencyRoute(
        ProviderName providerName,
        string integrationCurrency,
        string settlementCurrency,
        PresentmentMode presentmentMode);
}
