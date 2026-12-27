using AlphaZero.Shared.Domain;

namespace AlphaZero.Modules.Courses.Domain.Events;

public sealed class CourseRejectedDomainEvent : DomainEvent
{
    public Guid CourseId { get; }
    public Guid TenantId { get; }
    public string CourseTitle { get; }
    public Guid? SubmitterId { get; }
    public string RejectionReason { get; }
    public DateTime OccurredOnUtc { get; }

    public CourseRejectedDomainEvent(
        Guid courseId,
        Guid tenantId,
        string courseTitle,
        Guid? submitterId,
        string rejectionReason,
        DateTime occurredOnUtc)
    {
        CourseId = courseId;
        TenantId = tenantId;
        CourseTitle = courseTitle;
        SubmitterId = submitterId;
        RejectionReason = rejectionReason;
        OccurredOnUtc = occurredOnUtc;
    }
}
