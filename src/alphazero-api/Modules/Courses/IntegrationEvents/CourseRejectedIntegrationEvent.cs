namespace AlphaZero.Modules.Courses.IntegrationEvents;

/// <summary>
/// Published via the module outbox when a course under review is rejected back to Draft.
/// Consumed by thin Notifications (D4.1) with persisted RejectionReason (D0.8).
/// </summary>
public record CourseRejectedIntegrationEvent(
    Guid EventId,
    Guid TenantId,
    Guid CourseId,
    string CourseTitle,
    Guid? SubmitterId,
    string RejectionReason,
    DateTime OccurredOnUtc);
