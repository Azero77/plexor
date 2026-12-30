namespace AlphaZero.Modules.Courses.IntegrationEvents;

public sealed record AuthorizeCourseResourceRequest(
    Guid TenantId,
    Guid? UserId,
    string AuthenticationMethod,
    Guid CourseId,
    Guid ResourceId,
    string ExpectedResourceType);

public sealed record AuthorizeCourseResourceResponse(
    bool Allowed,
    string? ErrorCode,
    Guid? CourseAssetId,
    Guid? ExternalResourceId,
    string? CanonicalResourceArn,
    Guid? SectionId,
    Guid? CurriculumItemId)
{
    public static AuthorizeCourseResourceResponse Deny(string errorCode) =>
        new(false, errorCode, null, null, null, null, null);
}
