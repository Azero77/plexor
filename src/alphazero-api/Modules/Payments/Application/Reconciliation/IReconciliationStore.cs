using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Reconciliation;

namespace AlphaZero.Modules.Payments.Application.Reconciliation;

public sealed record NewReconciliationFinding(
    ReconciliationFindingSeverity Severity,
    string Kind,
    Guid? AggregateId,
    string Detail);

public sealed record ReconciliationRunDto(
    Guid Id,
    Guid? ProviderAccountId,
    string? ProviderName,
    string Kind,
    DateTime StartedAt,
    DateTime? FinishedAt,
    string Status,
    string? CountsJson,
    string TriggeredBy,
    int FindingsCount);

public sealed record ReconciliationFindingDto(
    Guid Id,
    Guid RunId,
    Guid? ProviderAccountId,
    string RunKind,
    string Severity,
    string Kind,
    Guid? AggregateId,
    string Detail,
    DateTime? ResolvedAt,
    Guid? ResolvedByUserId);

public sealed record ReconciliationRunPage(
    IReadOnlyList<ReconciliationRunDto> Items,
    int TotalCount,
    int Page,
    int PageSize);

public sealed record ReconciliationFindingPage(
    IReadOnlyList<ReconciliationFindingDto> Items,
    int TotalCount,
    int Page,
    int PageSize);

public sealed record ReconciliationAccountTarget(
    Guid ProviderAccountId,
    string ProviderName);

public sealed record StoredMovementSnapshot(
    Guid Id,
    string ExternalTransactionId,
    ProviderTransactionType Type,
    ProviderTransactionDirection Direction,
    decimal Amount,
    string Currency,
    decimal FeeAmount,
    string? ExternalObjectId,
    string? ExternalPaymentId);

public sealed record StalePendingCheckoutSnapshot(
    Guid SessionId,
    string? ExternalCheckoutId,
    DateTime CreatedAt);

public interface IReconciliationStore
{
    Task<IReadOnlyList<ReconciliationAccountTarget>> ListActiveOrDegradedAccountsAsync(
        string? providerName,
        Guid? providerAccountId,
        CancellationToken cancellationToken);

    Task CreateRunAsync(
        Guid runId,
        Guid? providerAccountId,
        ReconciliationRunKind kind,
        DateTime startedAt,
        string triggeredBy,
        CancellationToken cancellationToken);

    Task CompleteRunAsync(
        Guid runId,
        ReconciliationRunStatus status,
        DateTime finishedAt,
        string? countsJson,
        CancellationToken cancellationToken);

    Task AddFindingsAsync(
        Guid runId,
        IReadOnlyList<NewReconciliationFinding> findings,
        CancellationToken cancellationToken);

    Task<Guid> RecordAnomalyRunAsync(
        Guid providerAccountId,
        ReconciliationRunKind kind,
        string triggeredBy,
        IReadOnlyList<NewReconciliationFinding> findings,
        DateTime now,
        CancellationToken cancellationToken);

    Task<bool> HasUnresolvedCriticalHealthOrDriftFindingsAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken);

    Task<DateTime?> GetLastSyncedUntilAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<string, decimal>> GetLedgerProviderAssetBalancesAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken);

    Task<ReconciliationRunDto?> GetRunAsync(Guid runId, CancellationToken cancellationToken);

    Task<ReconciliationRunPage> ListRunsAsync(
        Guid? providerAccountId,
        ReconciliationRunKind? kind,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    Task<ReconciliationFindingPage> ListFindingsAsync(
        Guid? runId,
        Guid? providerAccountId,
        ReconciliationFindingSeverity? severity,
        bool? unresolvedOnly,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    Task<ReconciliationFindingDto?> ResolveFindingAsync(
        Guid findingId,
        Guid resolvedByUserId,
        DateTime resolvedAt,
        CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<string, StoredMovementSnapshot>> FindMovementsByExternalIdsAsync(
        Guid providerAccountId,
        IReadOnlyCollection<string> externalTransactionIds,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<StalePendingCheckoutSnapshot>> ListPendingCheckoutSessionsForProviderAsync(
        Guid providerAccountId,
        DateTime createdBeforeUtc,
        int limit,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> ListEnabledRouteCurrenciesAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken);

    Task<IReadOnlySet<string>> ListUnresolvedUnappliedCaptureDisputeIdsAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken);

    Task<int> AutoResolveUnappliedCaptureDisputeFindingsAsync(
        Guid providerAccountId,
        IReadOnlyCollection<string> disputeIds,
        DateTime resolvedAt,
        CancellationToken cancellationToken);

    Task<int> EscalateStaleUnappliedCaptureDisputeFindingsAsync(
        Guid providerAccountId,
        Guid currentRunId,
        DateTime cycleStartedAtUtc,
        DateTime escalatedAtUtc,
        CancellationToken cancellationToken);
}
