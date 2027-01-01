using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Database;
using AlphaZero.Shared.Infrastructure.Repositores;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Courses.Infrastructure.Repositories;

public class CourseRepository : BaseRepository<AppDbContext, Course>, ICourseRepository
{
    public CourseRepository(AppDbContext context) : base(context)
    {
    }

    public ICourseQueryBuilder Query() => new CourseQueryBuilder(_context);

    public ICourseQueryBuilder Query(Guid courseId) => new CourseQueryBuilder(_context).ForCourse(courseId);

    public async Task<bool> IsAssetInUseAsync(Guid courseAssetId, CancellationToken cancellationToken = default)
    {
        return await _context.Set<CurriculumResource>()
            .AnyAsync(r => r.CourseAssetId == courseAssetId, cancellationToken);
    }

    public async Task<bool> IsPrincipalInUseAsync(Guid principalId, CancellationToken cancellationToken = default)
    {
        return await _context.CoursePlans
            .AnyAsync(p => p.PrincipalId == principalId, cancellationToken);
    }

    public Task<CourseResourceAuthorizationInfoDto?> GetResourceAuthorizationInfoAsync(
        Guid tenantId,
        Guid courseId,
        Guid curriculumResourceId,
        CancellationToken cancellationToken = default) =>
        QueryResourceAuthorizationInfoAsync(_context, tenantId, courseId, curriculumResourceId, cancellationToken);

    internal static async Task<CourseResourceAuthorizationInfoDto?> QueryResourceAuthorizationInfoAsync(
        AppDbContext context,
        Guid tenantId,
        Guid courseId,
        Guid curriculumResourceId,
        CancellationToken cancellationToken = default)
    {
        // Named tenant filter is bypassed so module-bus consumers work without ambient ITenantProvider;
        // TenantId is explicitly scoped on Course and returned for CourseAsset validation.
        var matchingResourceIds = context.Set<CurriculumResource>()
            .IgnoreQueryFilters([DbContstants.TenantFilter])
            .Where(r => r.Id == curriculumResourceId && r.CourseAssetId != null)
            .Select(r => r.Id);

        var query = from course in context.Courses.IgnoreQueryFilters([DbContstants.TenantFilter])
                    where course.TenantId == tenantId && course.Id == courseId
                    from section in course.Sections
                    from item in section.Items
                    from resource in item.Resources
                    where matchingResourceIds.Contains(resource.Id)
                    join asset in context.CourseAssets.IgnoreQueryFilters([DbContstants.TenantFilter])
                        on resource.CourseAssetId equals asset.Id
                    select new CourseResourceAuthorizationInfoDto(
                        resource.Id,
                        item.Id,
                        section.Id,
                        course.Id,
                        course.Status,
                        asset.Id,
                        asset.CourseId,
                        asset.TenantId,
                        asset.State,
                        asset.ResourceArn,
                        resource.ResourceType,
                        resource.IsPreview);

        return await query.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
    }
}

public class CourseResourceQueryService : ICourseResourceQueryService
{
    private readonly AppDbContext _context;

    public CourseResourceQueryService(AppDbContext context)
    {
        _context = context;
    }

    public async Task<CourseResourceDetailsDto?> GetResourceDetailsAsync(
        Guid courseId,
        Guid curriculumResourceId,
        CancellationToken cancellationToken = default)
    {
        var query = BuildResourceDetailsQuery(
            courseId,
            resource => resource.Id == curriculumResourceId);

        return await query.FirstOrDefaultAsync(cancellationToken);
    }

    public Task<CourseResourceAuthorizationInfoDto?> GetResourceAuthorizationInfoAsync(
        Guid tenantId,
        Guid courseId,
        Guid curriculumResourceId,
        CancellationToken cancellationToken = default) =>
        CourseRepository.QueryResourceAuthorizationInfoAsync(_context, tenantId, courseId, curriculumResourceId, cancellationToken);

    public async Task<LearnResourceInfoDto?> GetLearnResourceInfoAsync(
        Guid tenantId,
        Guid courseId,
        Guid curriculumResourceId,
        CancellationToken cancellationToken = default)
    {
        var query = from course in _context.Courses.IgnoreQueryFilters([DbContstants.TenantFilter])
                    where course.TenantId == tenantId && course.Id == courseId
                    from section in course.Sections
                    from item in section.Items
                    from resource in item.Resources
                    where resource.Id == curriculumResourceId
                    join asset in _context.CourseAssets.IgnoreQueryFilters([DbContstants.TenantFilter])
                        on resource.CourseAssetId equals (Guid?)asset.Id into assets
                    from asset in assets.DefaultIfEmpty()
                    select new { course.Id, course.Status, SectionId = section.Id, ItemId = item.Id, resource, asset };

        var row = await query.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        if (row is null)
            return null;

        var videoAsset = row.asset as VideoCourseAsset;
        var assessmentAsset = row.asset as AssessmentCourseAsset;
        var videoResource = row.resource as VideoCurriculumResource;

        double? durationSeconds = videoAsset is not null && videoAsset.Duration > TimeSpan.Zero
            ? videoAsset.Duration.TotalSeconds
            : videoResource?.DurationSeconds;

        return new LearnResourceInfoDto(
            CurriculumResourceId: row.resource.Id,
            CurriculumItemId: row.ItemId,
            SectionId: row.SectionId,
            CourseId: row.Id,
            CourseStatus: row.Status,
            ResourceType: row.resource.ResourceType,
            IsPreview: row.resource.IsPreview,
            CourseAssetId: row.asset?.Id,
            CourseAssetCourseId: row.asset?.CourseId,
            CourseAssetTenantId: row.asset?.TenantId,
            CourseAssetState: row.asset?.State,
            ResourceArn: row.asset?.ResourceArn,
            ArticleContent: (row.resource as ArticleCurriculumResource)?.TextContent,
            DocumentVariantName: (row.resource as DocumentCurriculumResource)?.VariantName,
            VideoDurationSeconds: durationSeconds,
            VideoThumbnailUrl: videoAsset?.ThumbnailUrl,
            AssessmentType: assessmentAsset?.Type);
    }

    private IQueryable<CourseResourceDetailsDto> BuildResourceDetailsQuery(
        Guid courseId,
        System.Linq.Expressions.Expression<Func<CurriculumResource, bool>> resourceFilter)
    {
        // The predicate must stay an expression for EF translation, so it is applied to the
        // strongly-typed CurriculumResource set first; placements then join by resource id.
        var matchingResourceIds = _context.Set<CurriculumResource>()
            .Where(resourceFilter)
            .Where(r => r.CourseAssetId != null)
            .Select(r => r.Id);

        return from course in _context.Courses
               where course.Id == courseId
               from section in course.Sections
               from item in section.Items
               from resource in item.Resources
               where matchingResourceIds.Contains(resource.Id)
               join asset in _context.CourseAssets
                   on resource.CourseAssetId equals asset.Id
               select new CourseResourceDetailsDto(
                   resource.Id,
                   item.Id,
                   section.Id,
                   course.Id,
                   asset.Id,
                   asset.ResourceArn,
                   resource.ResourceType);
    }

    public Task<bool> CourseExistsInTenantAsync(
        Guid tenantId,
        Guid courseId,
        CancellationToken cancellationToken = default) =>
        _context.Courses
            .IgnoreQueryFilters([DbContstants.TenantFilter])
            .AnyAsync(c => c.TenantId == tenantId && c.Id == courseId, cancellationToken);

    public Task<bool> HasActiveCourseAssetAsync(
        Guid tenantId,
        Guid courseId,
        ResourceArn resourceArn,
        CancellationToken cancellationToken = default) =>
        (from asset in _context.CourseAssets.IgnoreQueryFilters([DbContstants.TenantFilter])
         join course in _context.Courses.IgnoreQueryFilters([DbContstants.TenantFilter])
             on new { asset.TenantId, Id = asset.CourseId } equals new { course.TenantId, course.Id }
         where asset.TenantId == tenantId
             && asset.CourseId == courseId
             && asset.ResourceArn == resourceArn
             && asset.State != CourseAssetState.Archived
         select asset.Id)
        .AnyAsync(cancellationToken);

    public async Task<bool> IsAssetSharedAcrossCoursesAsync(
        Guid tenantId,
        ResourceArn resourceArn,
        CancellationToken cancellationToken = default) =>
        await (from asset in _context.CourseAssets.IgnoreQueryFilters([DbContstants.TenantFilter])
               join course in _context.Courses.IgnoreQueryFilters([DbContstants.TenantFilter])
                   on new { asset.TenantId, Id = asset.CourseId } equals new { course.TenantId, course.Id }
               where asset.TenantId == tenantId
                   && asset.ResourceArn == resourceArn
                   && asset.State != CourseAssetState.Archived
               select asset.CourseId)
            .Distinct()
            .CountAsync(cancellationToken) > 1;
}