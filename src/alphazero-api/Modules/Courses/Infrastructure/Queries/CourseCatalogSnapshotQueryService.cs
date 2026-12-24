using AlphaZero.Modules.Courses.Application.Queries;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Courses.Infrastructure.Queries;

/// <summary>
/// Read-only snapshot query for CoursePlan catalog reconciliation.
/// Bypasses tenant and soft-delete filters deliberately so unpublished or soft-deleted
/// courses are reported accurately as Unavailable instead of appearing missing.
/// </summary>
public sealed class CourseCatalogSnapshotQueryService(AppDbContext context)
    : ICourseCatalogSnapshotQueryService
{
    private static readonly string[] AllFilters = [DbContstants.TenantFilter, DbContstants.SoftDeleteFilter];

    public async Task<IReadOnlyList<CoursePlanCatalogSnapshotItem>> GetCoursePlanSnapshotsAsync(
        IReadOnlyCollection<Guid>? tenantIds,
        IReadOnlyCollection<Guid>? coursePlanIds,
        CancellationToken cancellationToken = default)
    {
        var coursesQuery = context.Courses
            .IgnoreQueryFilters(AllFilters)
            .AsNoTracking();

        if (tenantIds is { Count: > 0 })
            coursesQuery = coursesQuery.Where(c => tenantIds.Contains(c.TenantId));

        if (coursePlanIds is { Count: > 0 })
            coursesQuery = coursesQuery.Where(c => c.Plans.Any(p => coursePlanIds.Contains(p.Id)));

        var courses = await coursesQuery
            .Select(c => new
            {
                c.TenantId,
                c.Id,
                c.Title,
                c.Status,
                c.IsDeleted,
                Plans = c.Plans.Select(p => new
                {
                    p.Id,
                    p.IsRemoved,
                    p.CatalogSourceVersion
                }).ToList()
            })
            .ToListAsync(cancellationToken);

        var planFilter = coursePlanIds is { Count: > 0 } ? coursePlanIds.ToHashSet() : null;
        var items = new List<CoursePlanCatalogSnapshotItem>();

        foreach (var course in courses)
        {
            var coursePrefix = ResourceArn.ForCourse(course.TenantId, course.Id).ToString() + "/plan/";
            var courseSellable = !course.IsDeleted && course.Status == CourseStatus.Published;

            foreach (var plan in course.Plans)
            {
                if (planFilter is not null && !planFilter.Contains(plan.Id))
                    continue;

                var availability = courseSellable && !plan.IsRemoved
                    ? CoursePlanAvailability.Available
                    : CoursePlanAvailability.Unavailable;

                items.Add(new CoursePlanCatalogSnapshotItem(
                    course.TenantId,
                    course.Id,
                    plan.Id,
                    coursePrefix + plan.Id,
                    course.Title,
                    availability,
                    plan.CatalogSourceVersion));
            }
        }

        return items;
    }
}
