using MassTransit;

namespace AlphaZero.Modules.Courses.Infrastructure.Sagas.CourseRevocation;

public class CourseRevocationState : SagaStateMachineInstance
{
    public Guid CorrelationId { get; set; }
    public string CurrentState { get; set; } = string.Empty;

    public Guid TenantId { get; set; }
    public string SourceType { get; set; } = string.Empty;
    public Guid SourceId { get; set; }
    public Guid UserId { get; set; }
    public string ResourceArn { get; set; } = string.Empty;

    public string? CauseType { get; set; }
    public Guid? CauseId { get; set; }
    public Guid? AuditReference { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public DateTime? UnauthorizedAt { get; set; }

    public string? FailureReason { get; set; }
}
