using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Settlements;

namespace AlphaZero.Modules.Payments.Application.Settlements;

public sealed record SettlementLedgerAccountSnapshot(
    Guid Id,
    Guid? TenantId,
    Guid? ProviderAccountId,
    LedgerAccountRole Role,
    string Currency);

public sealed record SettlementProviderAccountSnapshot(
    Guid Id,
    string ProviderName,
    ProviderAccountStatus Status,
    bool RequiresDailyReconciliation);

public sealed record SettlementPolicyDataSnapshot(
    string Currency,
    decimal LedgerBalance,
    decimal PendingRefundsPayable,
    bool RequiresDailyReconciliation,
    ProviderAccountStatus ProviderAccountStatus,
    bool HasUnresolvedCriticalBalanceDrift,
    DateTime? LastDailyReconciliationSyncedUntilUtc,
    SettlementRiskParameters RouteRisk,
    SettlementRiskOverride? OverrideRisk,
    IReadOnlyList<SettlementCaptureSnapshot> Captures,
    decimal SettledToDate,
    DateTime? LastSettlementRecordedAtUtc);

public interface ISettlementStore
{
    Task<SettlementLedgerAccountSnapshot?> GetLedgerAccountAsync(Guid accountId, CancellationToken cancellationToken);
    Task<SettlementLedgerAccountSnapshot?> LockPayableAccountAsync(Guid payableAccountId, CancellationToken cancellationToken);
    Task<SettlementProviderAccountSnapshot?> GetProviderAccountAsync(Guid providerAccountId, CancellationToken cancellationToken);
    Task<bool> HasInFlightSettlementCaseAsync(Guid payableAccountId, CancellationToken cancellationToken);

    Task<SettlementPolicyDataSnapshot?> GetSettlementPolicyDataAsync(
        Guid tenantId,
        Guid providerAccountId,
        Guid payableAccountId,
        string currency,
        CancellationToken cancellationToken);

    Task<ProviderTransaction?> LockOutgoingMovementAsync(Guid movementId, CancellationToken cancellationToken);
    Task<bool> IsMovementLinkedToSettlementAsync(Guid movementId, CancellationToken cancellationToken);

    Task<Settlement?> GetSettlementByReviewCaseAsync(Guid reviewCaseId, CancellationToken cancellationToken);
    Task AddSettlementAsync(Settlement settlement, CancellationToken cancellationToken);

    Task<Guid> AddStaleSettlementFindingAsync(
        Guid providerAccountId,
        Guid settlementId,
        Guid reviewCaseId,
        Guid payableAccountId,
        decimal settledAmount,
        decimal settleableBalance,
        string currency,
        string reason,
        DateTime now,
        CancellationToken cancellationToken);

    Task<Guid> AddAuditAsync(
        Guid? tenantId,
        Guid aggregateId,
        string action,
        string payloadJson,
        DateTime occurredAt,
        CancellationToken cancellationToken);

    Task FlushPendingRowsAsync(CancellationToken cancellationToken);
}
