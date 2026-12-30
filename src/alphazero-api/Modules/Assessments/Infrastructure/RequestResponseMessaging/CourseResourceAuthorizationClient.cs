using AlphaZero.Modules.Assessments.Application.Services;
using AlphaZero.Modules.Courses.IntegrationEvents;
using ErrorOr;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Assessments.Infrastructure.RequestResponseMessaging;

public sealed class CourseResourceAuthorizationClient(
    IBus moduleBus,
    ILogger<CourseResourceAuthorizationClient> logger)
    : ICourseResourceAuthorizationClient
{
    private readonly IRequestClient<AuthorizeCourseResourceRequest> _requestClient =
        moduleBus.CreateRequestClient<AuthorizeCourseResourceRequest>(TimeSpan.FromSeconds(5));

    public async Task<ErrorOr<AuthorizeCourseResourceResult>> AuthorizeAsync(
        Guid tenantId,
        Guid userId,
        string authenticationMethod,
        Guid courseId,
        Guid resourceId,
        string expectedResourceType,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _requestClient.GetResponse<AuthorizeCourseResourceResponse>(
                new AuthorizeCourseResourceRequest(
                    tenantId,
                    userId,
                    authenticationMethod,
                    courseId,
                    resourceId,
                    expectedResourceType),
                cancellationToken);

            var msg = response.Message;
            return new AuthorizeCourseResourceResult(
                msg.Allowed,
                msg.ErrorCode,
                msg.CourseAssetId,
                msg.ExternalResourceId,
                msg.CanonicalResourceArn,
                msg.SectionId,
                msg.CurriculumItemId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex,
                "Course resource authorization failed or timed out for course {CourseId}, resource {ResourceId}, tenant {TenantId}.",
                courseId, resourceId, tenantId);
            return Error.Custom(503, "CourseResource.AuthorizationUnavailable", "Course authorization service is temporarily unavailable.");
        }
    }
}
