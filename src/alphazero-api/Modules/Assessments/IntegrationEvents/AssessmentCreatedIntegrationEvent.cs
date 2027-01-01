namespace AlphaZero.Modules.Assessments.IntegrationEvents;

public record AssessmentCreatedIntegrationEvent(
    Guid AssessmentId,
    Guid TenantId,
    string Title,
    string? TargetResourceArn = null);
