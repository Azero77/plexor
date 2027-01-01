using AlphaZero.Modules.Courses.Application.Analytics.Queries.GetCourseAnalytics;
using AlphaZero.Modules.Courses.Application.Analytics.Queries.GetTenantAnalytics;

namespace AlphaZero.Modules.Courses.Application.Queries;

public interface ICourseAnalyticsQueryService
{
    Task<CourseAnalyticsDto?> GetCourseAnalyticsAsync(Guid courseId, CancellationToken cancellationToken = default);
    Task<TenantAnalyticsDto> GetTenantAnalyticsAsync(Guid tenantId, CancellationToken cancellationToken = default);
}
