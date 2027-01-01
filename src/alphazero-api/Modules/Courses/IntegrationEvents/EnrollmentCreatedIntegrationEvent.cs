namespace AlphaZero.Modules.Courses.IntegrationEvents;

/// <summary>
/// Raised when a user enrolls in a course (Courses → Identity grant, ADR 0007).
/// <see cref="CoursePlanPrincipalId"/> carries the plan's pre-created access principal:
/// Identity assigns that principal at the course ARN for both windowed and unlimited plans.
/// </summary>
public record EnrollmentCreatedIntegrationEvent(
    Guid EnrollmentId,
    Guid StudentId,
    Guid CourseId,
    Guid TenantId = default,
    Guid? CoursePlanPrincipalId = null,
    DateTimeOffset? ExpiresAt = null);
