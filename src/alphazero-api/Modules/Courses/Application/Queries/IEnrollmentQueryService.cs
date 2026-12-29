using AlphaZero.Modules.Courses.Application.Courses.Queries.GetCourseView;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollment;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollmentAudit;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetStudentDashboard;
using AlphaZero.Shared.Queries;

namespace AlphaZero.Modules.Courses.Application.Queries;

/// <summary>
/// Read-side port for enrollment listings. One method per endpoint need, each with its own
/// narrow projection — no generic "load everything" queries. Derivation (completed/active
/// counts, completion percentage) stays a single-source-of-truth job of
/// <see cref="Domain.Aggregates.Enrollments.ProgressCalculation"/>, applied on rows that carry
/// only the two varbit masks plus the scalar fields the endpoint serializes.
/// </summary>
public interface IEnrollmentQueryService
{
    /// <summary>Checkout eligibility: explicit tenant/course scope and effective access-window check.</summary>
    Task<bool> HasActiveEnrollmentAsync(Guid tenantId, Guid studentId, Guid courseId, DateTime nowUtc,
        CancellationToken cancellationToken = default);

    /// <summary>Document download eligibility (T13 / ADR-0017 D2.6): active enrollment in any course referencing the document.</summary>
    Task<bool> HasActiveEnrollmentForDocumentAsync(Guid tenantId, Guid studentId, Guid documentId, DateTime nowUtc,
        CancellationToken cancellationToken = default);

    /// <summary>Enrollment audit history (GET /courses/enrollments/{Id}/audit): newest first, paged, tenant-scoped.</summary>
    Task<PagedResult<EnrollmentAuditEntryDto>> ListEnrollmentAuditEntriesAsync(Guid enrollmentId, int page, int perPage,
        CancellationToken cancellationToken = default);

    /// <summary>Support listing (GET /courses/enrollments): all statuses of one student, paged, tenant-scoped.</summary>
    Task<PagedResult<EnrollmentDto>> ListStudentEnrollmentsAsync(Guid studentId, int page, int perPage, CancellationToken cancellationToken = default, Guid? tenantId = null);

    /// <summary>Spec-34 roster read path: tenant-pinned listing of every status for one student (explicit tenant argument, no paging).</summary>
    Task<List<EnrollmentDto>> GetStudentEnrollmentsForTenantAsync(Guid studentId, Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>Analytics listing (GET /courses/{CourseId}/students): enrollments of one course, paged, tenant-scoped.</summary>
    Task<PagedResult<EnrollmentDto>> ListCourseEnrollmentsAsync(Guid courseId, int page, int perPage, CancellationToken cancellationToken = default);

    /// <summary>Dashboard (GET /courses/dashboard/{StudentId}): active enrollments across tenants, intentionally unfiltered.</summary>
    Task<List<DashboardEnrollmentRow>> ListStudentDashboardEnrollmentsAsync(Guid studentId, CancellationToken cancellationToken = default);

    /// <summary>Enrollment detail (GET /courses/enrollments/{Id}): single enrollment, tenant-scoped.</summary>
    Task<EnrollmentDto?> GetEnrollmentByIdAsync(Guid enrollmentId, CancellationToken cancellationToken = default);

    /// <summary>Course view overlay (GET /courses/{Id}/view): the caller's own enrollment, any status, tenant-scoped.</summary>
    Task<EnrollmentCourseViewDto?> GetEnrollmentForCourseAsync(Guid studentId, Guid courseId, CancellationToken cancellationToken = default);
}
