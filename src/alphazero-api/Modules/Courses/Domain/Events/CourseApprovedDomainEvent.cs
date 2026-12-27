using AlphaZero.Shared.Domain;

namespace AlphaZero.Modules.Courses.Domain.Events;

public sealed class CourseApprovedDomainEvent : DomainEvent
{
    public Guid CourseId { get; }
    public Guid TenantId { get; }
    public string CourseTitle { get; }
    public Guid? SubmitterId { get; }
    public DateTime OccurredOnUtc { get; }

    public CourseApprovedDomainEvent(
        Guid courseId,
        Guid tenantId,
        string courseTitle,
        Guid? submitterId,
        DateTime occurredOnUtc)
    {
        CourseId = courseId;
        TenantId = tenantId;
        CourseTitle = courseTitle;
        SubmitterId = submitterId;
        OccurredOnUtc = occurredOnUtc;
    }
}
