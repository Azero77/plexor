using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Shared.Application;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Queries;

public interface ICourseCatalogSnapshotQueryService
{
    Task<IReadOnlyList<CoursePlanCatalogSnapshotItem>> GetCoursePlanSnapshotsAsync(
        IReadOnlyCollection<Guid>? tenantIds,
        IReadOnlyCollection<Guid>? coursePlanIds,
        CancellationToken cancellationToken = default);
}

public sealed record GetCoursePlanCatalogSnapshotsQuery(
    IReadOnlyCollection<Guid>? TenantIds = null,
    IReadOnlyCollection<Guid>? CoursePlanIds = null)
    : IQuery<IReadOnlyList<CoursePlanCatalogSnapshotItem>>;

public sealed class GetCoursePlanCatalogSnapshotsQueryHandler(ICourseCatalogSnapshotQueryService queryService)
    : IRequestHandler<GetCoursePlanCatalogSnapshotsQuery, ErrorOr<IReadOnlyList<CoursePlanCatalogSnapshotItem>>>
{
    public async Task<ErrorOr<IReadOnlyList<CoursePlanCatalogSnapshotItem>>> Handle(
        GetCoursePlanCatalogSnapshotsQuery request,
        CancellationToken cancellationToken)
    {
        var items = await queryService.GetCoursePlanSnapshotsAsync(
            request.TenantIds,
            request.CoursePlanIds,
            cancellationToken);

        return ErrorOrFactory.From(items);
    }
}
