using ErrorOr;

namespace AlphaZero.Modules.Assessments.Application.Services;

public sealed record AuthorizeCourseResourceResult(
    bool Allowed,
    string? ErrorCode,
    Guid? CourseAssetId,
    Guid? ExternalResourceId,
    string? CanonicalResourceArn,
    Guid? SectionId,
    Guid? CurriculumItemId);

public interface ICourseResourceAuthorizationClient
{
    Task<ErrorOr<AuthorizeCourseResourceResult>> AuthorizeAsync(
        Guid tenantId,
        Guid userId,
        string authenticationMethod,
        Guid courseId,
        Guid resourceId,
        string expectedResourceType,
        CancellationToken cancellationToken = default);
}
