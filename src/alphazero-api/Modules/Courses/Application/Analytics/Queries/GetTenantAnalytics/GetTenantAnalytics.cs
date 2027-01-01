using AlphaZero.Modules.Courses.Application.Queries;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Analytics.Queries.GetTenantAnalytics;

public record TenantAnalyticsDto(
    Guid TenantId,
    int TotalCourses,
    int PublishedCourses,
    int DraftCourses,
    int UnderReviewCourses,
    int TotalEnrollments,
    int ActiveEnrollments,
    int SuspendedEnrollments,
    int ExpiredEnrollments,
    int InactiveEnrollments);

public record GetTenantAnalyticsQuery() : IQuery<TenantAnalyticsDto>;

public sealed class GetTenantAnalyticsQueryHandler : IRequestHandler<GetTenantAnalyticsQuery, ErrorOr<TenantAnalyticsDto>>
{
    private readonly ICourseAnalyticsQueryService _queryService;
    private readonly ITenantProvider _tenantProvider;

    public GetTenantAnalyticsQueryHandler(
        ICourseAnalyticsQueryService queryService,
        ITenantProvider tenantProvider)
    {
        _queryService = queryService;
        _tenantProvider = tenantProvider;
    }

    public async Task<ErrorOr<TenantAnalyticsDto>> Handle(
        GetTenantAnalyticsQuery request,
        CancellationToken cancellationToken)
    {
        var tenantId = _tenantProvider.GetTenant();
        if (!tenantId.HasValue || tenantId == Guid.Empty)
        {
            return Error.Conflict("Tenant.Required", "Tenant context is required for tenant analytics.");
        }

        return await _queryService.GetTenantAnalyticsAsync(tenantId.Value, cancellationToken);
    }
}
