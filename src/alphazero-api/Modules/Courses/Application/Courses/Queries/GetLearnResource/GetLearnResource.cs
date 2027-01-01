using AlphaZero.Modules.Courses.Application.Queries;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Courses.Queries.GetLearnResource;

public sealed record GetLearnResourceQuery(
    Guid CourseId,
    Guid ResourceId) : IQuery<LearnResourceResponse>;

public sealed class GetLearnResourceQueryHandler(
    ICourseResourceQueryService courseResourceQueryService,
    IEnrollmentQueryService enrollmentQueryService,
    IPolicyEvaluatorService policyEvaluator,
    ILearnResourceDeliveryClient deliveryClient,
    ITenantProvider tenantProvider,
    IAuthorizationContextProvider authorizationContextProvider)
    : IRequestHandler<GetLearnResourceQuery, ErrorOr<LearnResourceResponse>>
{
    internal const int DocumentUrlTtlSeconds = 600;

    public async Task<ErrorOr<LearnResourceResponse>> Handle(
        GetLearnResourceQuery request,
        CancellationToken cancellationToken)
    {
        var authContext = authorizationContextProvider.Get(cancellationToken);
        if (authContext.IsError || authContext.Value is null || authContext.Value.Id == Guid.Empty)
            return Error.Unauthorized("Identity.Unauthorized", "Authentication is required.");

        var tenantId = tenantProvider.GetTenant();
        if (!tenantId.HasValue || tenantId.Value == Guid.Empty)
            return Error.Forbidden("Tenant.Required", "Tenant context is required.");

        var info = await courseResourceQueryService.GetLearnResourceInfoAsync(
            tenantId.Value, request.CourseId, request.ResourceId, cancellationToken);
        if (info is null)
            return Error.NotFound("CurriculumResource.NotFound", "Curriculum resource not found in course.");

        var assetError = ValidateAssetBinding(info, tenantId.Value, request.CourseId);
        if (assetError.HasValue)
            return assetError.Value;

        var hasActiveEnrollment = await enrollmentQueryService.HasActiveEnrollmentAsync(
            tenantId.Value, authContext.Value.Id, request.CourseId, DateTime.UtcNow, cancellationToken);
        if (!hasActiveEnrollment)
            return Error.Forbidden("Enrollment.Required", "An active enrollment is required to view this resource.");

        var lessonArn = ResourceArn.ForLesson(tenantId.Value, request.CourseId, info.SectionId, info.CurriculumItemId);
        var authDecision = await policyEvaluator.Authorize(
            authContext.Value.ForResource(CoursesPermissions.View, lessonArn));
        if (authDecision.IsError)
            return authDecision.Errors;

        return await BuildResponseAsync(info, tenantId.Value, authContext.Value.Id, deliveryClient, cancellationToken);
    }

    internal static Error? ValidateAssetBinding(LearnResourceInfoDto info, Guid tenantId, Guid courseId)
    {
        if (info.ResourceType == ResourceType.Article)
            return null;

        if (!info.CourseAssetId.HasValue || info.CourseAssetTenantId != tenantId || info.CourseAssetCourseId != courseId)
            return Error.Forbidden("CourseAsset.WrongCourse", "Asset does not belong to this course.");

        if (info.CourseAssetState != CourseAssetState.Available)
            return Error.Conflict("CourseAsset.NotAvailable", "Course asset is not available.");

        if (info.ExternalResourceId == Guid.Empty)
            return Error.NotFound("CurriculumResource.NotFound", "Resource identifier is invalid.");

        return null;
    }

    internal static async Task<ErrorOr<LearnResourceResponse>> BuildResponseAsync(
        LearnResourceInfoDto info,
        Guid tenantId,
        Guid userId,
        ILearnResourceDeliveryClient deliveryClient,
        CancellationToken cancellationToken)
    {
        switch (info.ResourceType)
        {
            case ResourceType.Article:
                return new LearnResourceResponse(
                    info.CourseId,
                    info.CurriculumResourceId,
                    "article",
                    Article: new LearnArticleDto(info.ArticleContent ?? string.Empty));

            case ResourceType.Video:
                return new LearnResourceResponse(
                    info.CourseId,
                    info.CurriculumResourceId,
                    "video",
                    Video: new LearnVideoDto(info.VideoDurationSeconds ?? 0, info.VideoThumbnailUrl));

            case ResourceType.Document:
            {
                var docResult = await deliveryClient.GetDocumentDeliveryAsync(
                    tenantId, info.ExternalResourceId, info.DocumentVariantName, DocumentUrlTtlSeconds, cancellationToken);
                if (docResult.IsError)
                    return docResult.Errors;

                var doc = docResult.Value;
                if (!doc.Found)
                    return Error.NotFound(doc.ErrorCode ?? "Document.NotFound", "Document not found.");

                if (!string.IsNullOrEmpty(doc.ErrorCode) || string.IsNullOrEmpty(doc.DownloadUrl))
                    return Error.Custom(503, doc.ErrorCode ?? "Document.DeliveryUnavailable", "Document delivery is temporarily unavailable.");

                return new LearnResourceResponse(
                    info.CourseId,
                    info.CurriculumResourceId,
                    "document",
                    Document: new LearnDocumentDto(
                        doc.IsPublic, doc.FileName, doc.ContentType, doc.FileSizeBytes, doc.DownloadUrl, doc.ExpiresAt));
            }

            case ResourceType.Assessment:
            {
                var placementType = (info.AssessmentType ?? AssessmentType.Practice).ToString();
                var assessmentResult = await deliveryClient.GetAssessmentForLearnerAsync(
                    tenantId, userId, info.CourseId, info.CurriculumResourceId, info.ExternalResourceId, placementType, cancellationToken);
                if (assessmentResult.IsError)
                    return assessmentResult.Errors;

                var assessment = assessmentResult.Value;
                if (!assessment.Found)
                {
                    return assessment.ErrorCode == "Assessment.Unavailable"
                        ? Error.Custom(503, assessment.ErrorCode, "Assessment service is temporarily unavailable.")
                        : Error.NotFound(assessment.ErrorCode ?? "Assessment.NotFound", "Assessment not found.");
                }

                return new LearnResourceResponse(
                    info.CourseId,
                    info.CurriculumResourceId,
                    "assessment",
                    Assessment: new LearnAssessmentDto(
                        assessment.Title,
                        assessment.Description,
                        assessment.PassingScore,
                        assessment.VersionNumber,
                        placementType,
                        assessment.AttemptState,
                        assessment.ActiveSubmissionId,
                        assessment.Questions));
            }

            default:
                return Error.Validation("CourseResource.InvalidType", "Unsupported resource type.");
        }
    }
}
