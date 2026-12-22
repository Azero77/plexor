using AlphaZero.Modules.Payments.Application.Purchases;
using AlphaZero.Modules.Payments.Domain.Catalog;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Purchases;

namespace AlphaZero.Modules.Payments.Application.Finance;

public sealed record RouteAccountSnapshot(
    Guid RouteId,
    Guid ProviderAccountId,
    string IntegrationCurrency,
    string SettlementCurrency,
    PresentmentMode PresentmentMode,
    bool IsEnabled);

public sealed record UnappliedBalanceSnapshot(
    decimal LedgerUnappliedBalance,
    decimal ApprovedUnresolvedTotal);

public sealed record LedgerAccountSummary(
    Guid Id,
    LedgerAccountRole Role,
    Guid? TenantId,
    Guid? ProviderAccountId,
    string Currency,
    bool IsActive);

public interface IFinanceReviewStore
{
    Task<ProviderTransaction?> GetMovementByIdAsync(Guid movementId, CancellationToken cancellationToken);
    Task<ProviderTransaction?> LockIncomingMovementAsync(Guid movementId, CancellationToken cancellationToken);
    Task<ProviderTransaction?> FindMovementByExternalIdAsync(Guid providerAccountId, string externalTransactionId, CancellationToken cancellationToken);
    Task LockMovementIdentityAsync(Guid providerAccountId, string externalTransactionId, CancellationToken cancellationToken);
    Task AddMovementAsync(ProviderTransaction movement, CancellationToken cancellationToken);
    Task<bool> IsOutgoingMovementLinkedAsync(Guid movementId, CancellationToken cancellationToken);

    Task<PaymentReviewCase?> GetReviewCaseAsync(Guid caseId, CancellationToken cancellationToken);
    Task<PaymentReviewCase?> LockReviewCaseAsync(Guid caseId, CancellationToken cancellationToken);
    Task<bool> HasOpenCaseForMovementAsync(Guid incomingMovementId, CancellationToken cancellationToken);
    Task<bool> HasApprovedOrResolvedApplyCaseForMovementAsync(Guid incomingMovementId, CancellationToken cancellationToken);
    Task AddReviewCaseAsync(PaymentReviewCase reviewCase, CancellationToken cancellationToken);
    Task UpdateReviewCaseAsync(PaymentReviewCase reviewCase, CancellationToken cancellationToken);

    Task<UnappliedBalanceSnapshot> GetUnappliedBalanceSnapshotAsync(Guid incomingMovementId, Guid? excludeCaseId, CancellationToken cancellationToken);
    Task<bool> HasUnappliedReceiptLedgerEntryAsync(Guid incomingMovementId, CancellationToken cancellationToken);

    Task<CheckoutSession?> GetCheckoutSessionAsync(Guid sessionId, CancellationToken cancellationToken);
    Task<CheckoutSession?> LockCheckoutSessionAsync(Guid sessionId, CancellationToken cancellationToken);
    Task<CheckoutSession?> LockPendingSessionForUserProductAsync(Guid userId, Guid productId, CancellationToken cancellationToken);
    Task<Guid?> FindSessionTenantByExternalCheckoutAsync(Guid providerAccountId, string externalCheckoutId, CancellationToken cancellationToken);
    Task AddCheckoutSessionAsync(CheckoutSession session, CancellationToken cancellationToken);
    Task UpdateCheckoutSessionAsync(CheckoutSession session, CancellationToken cancellationToken);

    Task<RouteAccountSnapshot?> GetRouteSnapshotAsync(Guid routeId, CancellationToken cancellationToken);
    Task<Price?> GetPriceAsync(Guid priceId, CancellationToken cancellationToken);
    Task<Product?> GetProductAsync(Guid productId, CancellationToken cancellationToken);
    Task<AcademyPaymentSettingsSnapshot?> GetSettingsAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<Purchase?> GetPurchaseByIdAsync(Guid purchaseId, CancellationToken cancellationToken);
    Task<Purchase?> LockPurchaseAsync(Guid purchaseId, CancellationToken cancellationToken);
    Task<Purchase?> FindPurchaseByMovementAsync(Guid movementId, CancellationToken cancellationToken);
    Task<Guid?> FindLedgerEntryIdByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken);

    Task AddPurchaseAsync(Purchase purchase, CancellationToken cancellationToken);
    Task EnsureAcademyPayableAccountAsync(Guid tenantId, Guid providerAccountId, string currency, DateTime now, CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetApplyUnappliedAccountsAsync(Guid tenantId, Guid providerAccountId, string currency, CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetReturnUnappliedAccountsAsync(Guid providerAccountId, string currency, CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<Guid, LedgerAccountSummary>> GetLedgerAccountsAsync(Guid providerAccountId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<Guid, LedgerAccountSummary>> LockLedgerAccountsAsync(Guid providerAccountId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken);
    Task<Guid> AddAuditAsync(Guid? tenantId, Guid aggregateId, string action, string payloadJson, DateTime occurredAt, CancellationToken cancellationToken);
    Task FlushPendingRowsAsync(CancellationToken cancellationToken);

    Task<UnappliedTransactionsPage> ListUnappliedTransactionsAsync(Guid? tenantId, Guid? providerAccountId, bool onlyWithRemainingBalance, int page, int pageSize, CancellationToken cancellationToken);
    Task<PaymentReviewCasesPage> ListReviewCasesAsync(Guid? tenantId, PaymentReviewCaseStatus? status, PaymentReviewCaseType? type, Guid? providerAccountId, int page, int pageSize, CancellationToken cancellationToken);
    Task<PaymentReviewCaseDto?> GetReviewCaseDtoAsync(Guid caseId, CancellationToken cancellationToken);
}
