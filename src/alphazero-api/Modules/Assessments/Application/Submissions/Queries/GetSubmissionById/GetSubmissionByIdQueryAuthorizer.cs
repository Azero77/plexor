using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;

namespace AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetSubmissionById;

public sealed class GetSubmissionByIdQueryAuthorizer : IQueryAuthorizer<GetSubmissionByIdQuery, SubmissionDetailDto>
{
    private const string ViewSubmissionsPermission = "assessments:ViewSubmissions";

    public NotFoundPolicy NotFoundPolicy => NotFoundPolicy.MaskAsForbidden;

    public PermissionRequirement? GetPreReadRequirement(
        GetSubmissionByIdQuery request,
        AuthorizationContext context) =>
        context.TenantId is { } tenantId && tenantId != Guid.Empty
            ? new PermissionRequirement(ViewSubmissionsPermission, ResourceArn.ForServiceRoot("assessment", tenantId))
            : null;

    public PermissionRequirement? GetPostReadStaffRequirement(
        SubmissionDetailDto response,
        AuthorizationContext context) =>
        context.TenantId is { } tenantId && tenantId != Guid.Empty
            ? new PermissionRequirement(ViewSubmissionsPermission, ResourceArn.ForAssessment(tenantId, response.AssessmentId))
            : null;

    public bool CanAccessLoadedResource(
        GetSubmissionByIdQuery request,
        SubmissionDetailDto response,
        AuthorizationContext? context) =>
        context is TenantUserAuthorizationContext
        && context.TenantId is { } tenantId
        && tenantId != Guid.Empty
        && context.Id == response.StudentId;
}
