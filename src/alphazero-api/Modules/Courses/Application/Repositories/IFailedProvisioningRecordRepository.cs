using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;

namespace AlphaZero.Modules.Courses.Application.Repositories;

public interface IFailedProvisioningRecordRepository
{
    Task AddAsync(FailedProvisioningRecord record, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FailedProvisioningRecord>> GetFailedRecordsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Tenant- and source-scoped lookup. A record belonging to another tenant or source
    /// must never match, even when the GUID is identical.
    /// </summary>
    Task<FailedProvisioningRecord?> GetBySourceAsync(
        Guid tenantId,
        string sourceType,
        Guid sourceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically records a provisioning failure for (tenantId, sourceType, sourceId):
    /// inserts a Failed record on first park, otherwise bumps RetryCount and refreshes
    /// FailureReason/LastAttemptedAt. The unique (TenantId, SourceType, SourceId) index
    /// makes concurrent at-least-once redelivery converge onto a single row.
    /// </summary>
    Task ParkFailureAsync(
        Guid tenantId,
        string sourceType,
        Guid sourceId,
        Guid userId,
        string targetResourceArn,
        string failureReason,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Library-facing reconciliation read (#59): non-Provisioned AccessCode records for
    /// the requested codes, oldest first. Bypasses the global tenant filter because the
    /// caller runs without a request tenant context; the tenant is matched explicitly.
    /// </summary>
    Task<IReadOnlyList<FailedProvisioningRecord>> GetUnprovisionedByTenantAndAccessCodesAsync(
        Guid tenantId,
        IReadOnlyList<Guid> accessCodeIds,
        CancellationToken cancellationToken = default);

    /// <summary>Marks the existing source-scoped record (if any) Provisioned. No-op when absent.</summary>
    Task MarkProvisionedIfExistsAsync(
        Guid tenantId,
        string sourceType,
        Guid sourceId,
        CancellationToken cancellationToken = default);
}
