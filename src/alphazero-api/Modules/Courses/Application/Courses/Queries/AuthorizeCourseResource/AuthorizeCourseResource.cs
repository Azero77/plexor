using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Courses.Queries.AuthorizeCourseResource;

public sealed record AuthorizeCourseResourceQuery(
    Guid TenantId,
    Guid? UserId,
    string AuthenticationMethod,
    Guid CourseId,
    Guid ResourceId,
    string ExpectedResourceType) : IQuery<AuthorizeCourseResourceResponse>;

public sealed class AuthorizeCourseResourceQueryHandler(
    ICourseResourceQueryService courseResourceQueryService,
    AlphaZero.Modules.Courses.Application.Queries.IEnrollmentQueryService enrollmentQueryService,
    IPolicyEvaluatorService policyEvaluator)
    : IRequestHandler<AuthorizeCourseResourceQuery, ErrorOr<AuthorizeCourseResourceResponse>>
{
    public async Task<ErrorOr<AuthorizeCourseResourceResponse>> Handle(
        AuthorizeCourseResourceQuery request,
        CancellationToken cancellationToken)
    {
        if (request.TenantId == Guid.Empty)
            return AuthorizeCourseResourceResponse.Deny("Tenant.Required");

        if (!request.UserId.HasValue || request.UserId.Value == Guid.Empty)
            return AuthorizeCourseResourceResponse.Deny("Identity.Unauthorized");

        if (string.IsNullOrWhiteSpace(request.AuthenticationMethod))
            return AuthorizeCourseResourceResponse.Deny("Identity.Unauthorized");

        if (request.CourseId == Guid.Empty || request.ResourceId == Guid.Empty)
            return AuthorizeCourseResourceResponse.Deny("CurriculumResource.NotFound");

        if (!Enum.TryParse<ResourceType>(request.ExpectedResourceType, ignoreCase: true, out var expectedType))
            return AuthorizeCourseResourceResponse.Deny("CourseResource.InvalidType");

        var info = await courseResourceQueryService.GetResourceAuthorizationInfoAsync(
            request.TenantId, request.CourseId, request.ResourceId, cancellationToken);

        if (info is null)
            return AuthorizeCourseResourceResponse.Deny("CurriculumResource.NotFound");

        if (info.ResourceType != expectedType)
            return AuthorizeCourseResourceResponse.Deny("CourseResource.TypeMismatch");

        if (info.CourseAssetTenantId != request.TenantId || info.CourseAssetCourseId != request.CourseId)
            return AuthorizeCourseResourceResponse.Deny("CourseAsset.WrongCourse");

        if (info.CourseAssetState != CourseAssetState.Available)
            return AuthorizeCourseResourceResponse.Deny("CourseAsset.NotAvailable");

        var externalResourceId = info.ExternalResourceId;
        if (externalResourceId == Guid.Empty)
            return AuthorizeCourseResourceResponse.Deny("CourseAsset.InvalidResource");

        var hasActiveEnrollment = await enrollmentQueryService.HasActiveEnrollmentAsync(
            request.TenantId, request.UserId.Value, request.CourseId, DateTime.UtcNow, cancellationToken);
        if (!hasActiveEnrollment)
            return AuthorizeCourseResourceResponse.Deny("Enrollment.Required");

        var lessonArn = ResourceArn.ForLesson(request.TenantId, request.CourseId, info.SectionId, info.CurriculumItemId);
        var authContext = new AuthorizationContext
        {
            Id = request.UserId.Value,
            TenantId = request.TenantId,
            AuthenticationMethod = request.AuthenticationMethod
        }.ForResource(CoursesPermissions.View, lessonArn);

        var authDecision = await policyEvaluator.Authorize(authContext);
        if (authDecision.IsError)
            return AuthorizeCourseResourceResponse.Deny(authDecision.FirstError.Code);

        return new AuthorizeCourseResourceResponse(
            Allowed: true,
            ErrorCode: null,
            CourseAssetId: info.CourseAssetId,
            ExternalResourceId: externalResourceId,
            CanonicalResourceArn: info.ResourceArn.ToString(),
            SectionId: info.SectionId,
            CurriculumItemId: info.CurriculumItemId);
    }
}
