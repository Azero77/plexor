using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Courses.Queries.GetLearnResource;

public sealed record GetLearnResourcePreviewQuery(
    Guid CourseId,
    Guid ResourceId) : IQuery<LearnResourceResponse>;

public sealed class GetLearnResourcePreviewQueryHandler(
    ICourseResourceQueryService courseResourceQueryService,
    ILearnResourceDeliveryClient deliveryClient,
    ITenantProvider tenantProvider)
    : IRequestHandler<GetLearnResourcePreviewQuery, ErrorOr<LearnResourceResponse>>
{
    public async Task<ErrorOr<LearnResourceResponse>> Handle(
        GetLearnResourcePreviewQuery request,
        CancellationToken cancellationToken)
    {
        var tenantId = tenantProvider.GetTenant();
        if (!tenantId.HasValue || tenantId.Value == Guid.Empty)
            return Error.Forbidden("Tenant.Required", "Tenant context is required.");

        var info = await courseResourceQueryService.GetLearnResourceInfoAsync(
            tenantId.Value, request.CourseId, request.ResourceId, cancellationToken);
        if (info is null)
            return Error.NotFound("CurriculumResource.NotFound", "Curriculum resource not found in course.");

        if (info.CourseStatus != CourseStatus.Published)
            return Error.Forbidden("Course.NotPublished", "Preview is only available for published courses.");

        if (!info.IsPreview)
            return Error.Forbidden("CurriculumResource.NotPreview", "Resource is not marked as a public preview.");

        if (info.ResourceType == ResourceType.Assessment)
            return Error.Forbidden("CurriculumResource.PreviewNotSupported", "Assessments cannot be previewed anonymously.");

        var assetError = GetLearnResourceQueryHandler.ValidateAssetBinding(info, tenantId.Value, request.CourseId);
        if (assetError.HasValue)
            return assetError.Value;

        return await GetLearnResourceQueryHandler.BuildResponseAsync(info, tenantId.Value, Guid.Empty, deliveryClient, cancellationToken);
    }
}
