using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Purchases;

namespace AlphaZero.Modules.Payments.Application.Aftercare;

public sealed record PurchaseProviderSnapshot(Purchase Purchase, string ProviderName);

public sealed record RefundabilitySnapshot(
    decimal PendingAndSucceededRefunds,
    decimal WithdrawnUnreinstatedDisputeExposure,
    decimal SucceededRefundsExcludingCurrent);

public interface IAftercareStore
{
    Task<PurchaseProviderSnapshot?> GetStudentPurchaseWithProviderAsync(
        Guid tenantId,
        Guid userId,
        Guid purchaseId,
        CancellationToken cancellationToken);

    Task<Purchase?> LockPurchaseAsync(Guid purchaseId, CancellationToken cancellationToken);
    Task UpdatePurchaseAsync(Purchase purchase, CancellationToken cancellationToken);

    Task<RefundabilitySnapshot> GetRefundabilitySnapshotAsync(
        Guid purchaseId,
        Guid? excludeRefundId,
        CancellationToken cancellationToken);

    Task<Refund?> GetRefundByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken);
    Task<Refund?> LockRefundByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken);
    Task AddRefundAsync(Refund refund, CancellationToken cancellationToken);
    Task UpdateRefundAsync(Refund refund, CancellationToken cancellationToken);

    Task LockAcademyPayableAccountAsync(
        Guid tenantId,
        Guid providerAccountId,
        string currency,
        CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<LedgerAccountRole, Guid>> GetReversalAccountsAsync(
        Guid tenantId,
        Guid providerAccountId,
        string currency,
        CancellationToken cancellationToken);

    Task<Guid?> FindLedgerEntryIdByRefundAsync(Guid refundId, CancellationToken cancellationToken);
}
