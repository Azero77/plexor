namespace AlphaZero.Modules.Assessments.IntegrationEvents;

public record AssessmentGradingCompletedIntegrationEvent(
    Guid EventId,
    Guid TenantId,
    Guid SubmissionId,
    Guid AssessmentId,
    Guid StudentId,
    decimal Score,
    bool IsSuccess);
