using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;

namespace AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;

public enum ProvisioningStatus
{
    Pending = 0,
    Provisioned = 1,
    Failed = 2
}

/// <summary>
/// A parked provisioning failure, identified by (TenantId, SourceType, SourceId).
/// The same GUID from different sources is a different fact and must never collide.
/// Visible to the operations and fraud queues (#59) and retryable.
/// </summary>
public class FailedProvisioningRecord : TenantOwnedEntity
{
    public string SourceType { get; private set; } = string.Empty;
    public Guid SourceId { get; private set; }
    public Guid UserId { get; private set; }
    public string TargetResourceArn { get; private set; } = string.Empty;
    public string FailureReason { get; private set; } = string.Empty;
    public ProvisioningStatus Status { get; private set; }
    public int RetryCount { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime LastAttemptedAt { get; private set; }

    private FailedProvisioningRecord()
        : base(Guid.NewGuid(), Guid.Empty)
    {
    }

    public FailedProvisioningRecord(
        Guid id,
        Guid tenantId,
        string sourceType,
        Guid sourceId,
        Guid userId,
        string targetResourceArn,
        string failureReason,
        ProvisioningStatus status,
        int retryCount,
        DateTime createdAt,
        DateTime lastAttemptedAt)
        : base(id, tenantId)
    {
        SourceType = sourceType;
        SourceId = sourceId;
        UserId = userId;
        TargetResourceArn = targetResourceArn;
        FailureReason = failureReason;
        Status = status;
        RetryCount = retryCount;
        CreatedAt = createdAt;
        LastAttemptedAt = lastAttemptedAt;
    }

    public static FailedProvisioningRecord Create(
        Guid tenantId,
        string sourceType,
        Guid sourceId,
        Guid userId,
        string targetResourceArn,
        string failureReason,
        DateTime? now = null)
    {
        var timestamp = now ?? DateTime.UtcNow;
        return new FailedProvisioningRecord(
            Guid.NewGuid(),
            tenantId,
            sourceType,
            sourceId,
            userId,
            targetResourceArn,
            failureReason,
            ProvisioningStatus.Failed,
            1,
            timestamp,
            timestamp);
    }

    public void RecordRetryFailure(string failureReason, DateTime? now = null)
    {
        FailureReason = failureReason;
        RetryCount++;
        LastAttemptedAt = now ?? DateTime.UtcNow;
        Status = ProvisioningStatus.Failed;
    }

    public void MarkProvisioned(DateTime? now = null)
    {
        Status = ProvisioningStatus.Provisioned;
        LastAttemptedAt = now ?? DateTime.UtcNow;
    }
}
