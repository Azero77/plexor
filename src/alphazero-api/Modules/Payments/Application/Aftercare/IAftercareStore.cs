using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Purchases;

namespace AlphaZero.Modules.Payments.Application.Aftercare;

public sealed record PurchaseProviderSnapshot(Purchase Purchase, string ProviderName);

public sealed record RefundRequestItem(
    Guid Id,
    Guid PurchaseId,
    Guid TenantId,
    Guid RequestedByUserId,
    string? Reason,
    string Status,
    decimal? ApprovedAmount,
    string Currency,
    Guid? DecidedByUserId,
    DateTime? DecidedAt,
    string? DecisionNotes,
    Guid? RefundId,
    DateTime CreatedAt);

public sealed record ProviderAccountRefundSnapshot(
    Guid Id,
    string ProviderName,
    string CredentialSecretName,
    string Environment,
    string ExternalAccountId);

public sealed record RefundabilitySnapshot(
    decimal PendingAndSucceededRefunds,
    decimal WithdrawnUnreinstatedDisputeExposure,
    decimal SucceededRefundsExcludingCurrent,
    decimal LostDisputeWithdrawnTotal = 0m);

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

    Task<int?> GetAcademyRefundWindowDaysAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<bool> HasOpenDisputeAsync(Guid purchaseId, CancellationToken cancellationToken);
    Task<bool> HasOpenRefundRequestAsync(Guid purchaseId, CancellationToken cancellationToken);
    Task<bool> HasPendingRefundAsync(Guid purchaseId, CancellationToken cancellationToken);

    Task<RefundRequest?> LockRefundRequestAsync(Guid refundRequestId, CancellationToken cancellationToken);
    Task AddRefundRequestAsync(RefundRequest refundRequest, CancellationToken cancellationToken);
    Task UpdateRefundRequestAsync(RefundRequest refundRequest, CancellationToken cancellationToken);
    Task<IReadOnlyList<RefundRequestItem>> ListStudentPurchaseRefundRequestsAsync(
        Guid tenantId,
        Guid userId,
        Guid purchaseId,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<RefundRequestItem>> ListStudentRefundRequestsAsync(
        Guid tenantId,
        Guid userId,
        string? status,
        int limit,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<RefundRequestItem>> ListPlatformRefundRequestsAsync(
        Guid? tenantId,
        Guid? purchaseId,
        string? status,
        int limit,
        CancellationToken cancellationToken);

    Task<Refund?> GetRefundByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken);
    Task<Refund?> LockRefundByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken);
    Task<Refund?> LockRefundAsync(Guid refundId, CancellationToken cancellationToken);
    Task<Refund?> FindRefundByIdAsync(Guid refundId, CancellationToken cancellationToken);
    Task<Refund?> FindRefundByExternalIdAsync(
        Guid providerAccountId,
        string externalRefundId,
        CancellationToken cancellationToken);
    Task AddRefundAsync(Refund refund, CancellationToken cancellationToken);
    Task UpdateRefundAsync(Refund refund, CancellationToken cancellationToken);

    Task<ProviderAccountRefundSnapshot?> GetProviderAccountForRefundAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken);
    Task<string?> GetPurchaseProductArnAsync(Guid productId, CancellationToken cancellationToken);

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

    Task<Dispute?> FindDisputeByExternalIdAsync(
        Guid providerAccountId,
        string externalDisputeId,
        CancellationToken cancellationToken);
    Task<Dispute?> LockDisputeAsync(Guid disputeId, CancellationToken cancellationToken);
    Task AddDisputeAsync(Dispute dispute, CancellationToken cancellationToken);
    Task UpdateDisputeAsync(Dispute dispute, CancellationToken cancellationToken);
    Task<Guid?> FindLedgerEntryIdByDisputeAndTypeAsync(
        Guid disputeId,
        LedgerEntryType entryType,
        CancellationToken cancellationToken);

    Task<Guid> AddAuditAsync(
        Guid? tenantId,
        Guid aggregateId,
        string action,
        string payloadJson,
        DateTime occurredAt,
        CancellationToken cancellationToken);

    Task AddReconciliationFindingAsync(
        Guid? providerAccountId,
        string runKind,
        string severity,
        string findingKind,
        Guid? aggregateId,
        string detail,
        DateTime now,
        CancellationToken cancellationToken);

    Task FlushPendingRowsAsync(CancellationToken cancellationToken);
}
