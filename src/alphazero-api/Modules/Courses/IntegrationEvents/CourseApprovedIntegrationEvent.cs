namespace AlphaZero.Modules.Courses.IntegrationEvents;

/// <summary>
/// Published via the module outbox when a course under review is approved.
/// Consumed by thin Notifications (D4.1).
/// </summary>
public record CourseApprovedIntegrationEvent(
    Guid EventId,
    Guid TenantId,
    Guid CourseId,
    string CourseTitle,
    Guid? SubmitterId,
    DateTime OccurredOnUtc);
