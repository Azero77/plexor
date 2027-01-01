using AlphaZero.Modules.Courses.Application.Analytics.Queries.GetCourseAnalytics;
using AlphaZero.Modules.Courses.Application.Analytics.Queries.GetTenantAnalytics;
using AlphaZero.Modules.Courses.Application.Queries;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Courses.Infrastructure.Queries;

public class CourseAnalyticsQueryService : ICourseAnalyticsQueryService
{
    private readonly AppDbContext _context;

    public CourseAnalyticsQueryService(AppDbContext context)
    {
        _context = context;
    }

    public async Task<CourseAnalyticsDto?> GetCourseAnalyticsAsync(Guid courseId, CancellationToken cancellationToken = default)
    {
        var analytics = await _context.CourseAnalytics
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.CourseId == courseId, cancellationToken);

        if (analytics == null)
            return null;

        var avgCompletion = analytics.TotalEnrollments > 0 
            ? Math.Round(analytics.SumOfCompletionPercentages / analytics.TotalEnrollments, 2) 
            : 0;

        var itemRates = new List<ItemCompletionDto>();
        if (analytics.ItemCompletions != null)
        {
            foreach (var kvp in analytics.ItemCompletions)
            {
                double itemAvg = analytics.TotalEnrollments > 0 
                    ? Math.Round((double)kvp.Value / analytics.TotalEnrollments * 100, 2) 
                    : 0;

                itemRates.Add(new ItemCompletionDto(kvp.Key, kvp.Value, itemAvg));
            }
        }

        return new CourseAnalyticsDto(
            courseId,
            analytics.TotalEnrollments,
            avgCompletion,
            itemRates.OrderBy(x => x.BitIndex).ToList()
        );
    }

    public async Task<TenantAnalyticsDto> GetTenantAnalyticsAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var courseCounts = await _context.Courses
            .AsNoTracking()
            .Where(c => c.TenantId == tenantId)
            .GroupBy(c => c.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Status, x => x.Count, cancellationToken);

        var enrollmentCounts = await _context.Enrollments
            .AsNoTracking()
            .Where(e => e.TenantId == tenantId)
            .GroupBy(e => e.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Status, x => x.Count, cancellationToken);

        return new TenantAnalyticsDto(
            TenantId: tenantId,
            TotalCourses: courseCounts.Values.Sum(),
            PublishedCourses: courseCounts.GetValueOrDefault(CourseStatus.Published),
            DraftCourses: courseCounts.GetValueOrDefault(CourseStatus.Draft),
            UnderReviewCourses: courseCounts.GetValueOrDefault(CourseStatus.UnderReview),
            TotalEnrollments: enrollmentCounts.Values.Sum(),
            ActiveEnrollments: enrollmentCounts.GetValueOrDefault(EnrollmentStatus.Active),
            SuspendedEnrollments: enrollmentCounts.GetValueOrDefault(EnrollmentStatus.Suspended),
            ExpiredEnrollments: enrollmentCounts.GetValueOrDefault(EnrollmentStatus.Expired),
            InactiveEnrollments: enrollmentCounts.GetValueOrDefault(EnrollmentStatus.Inactive));
    }
}
