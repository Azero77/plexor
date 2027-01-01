using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Courses.Queries.AuthorizeContextualAction;

public sealed record AuthorizeContextualActionQuery(
    AuthorizeContextualActionRequest Request) : IQuery<AuthorizeContextualActionResponse>;

public sealed class AuthorizeContextualActionQueryHandler(
    ICourseResourceQueryService courseResourceQueryService,
    IPolicyEvaluatorService policyEvaluator)
    : IRequestHandler<AuthorizeContextualActionQuery, ErrorOr<AuthorizeContextualActionResponse>>
{
    private static readonly AuthorizeContextualActionResponse Denied =
        new(Allowed: false, ErrorCode: "Access.Denied");

    public async Task<ErrorOr<AuthorizeContextualActionResponse>> Handle(
        AuthorizeContextualActionQuery query,
        CancellationToken cancellationToken)
    {
        var request = query.Request;

        if (request.TenantId == Guid.Empty
            || !request.UserId.HasValue
            || request.UserId.Value == Guid.Empty
            || string.IsNullOrWhiteSpace(request.AuthenticationMethod)
            || string.IsNullOrWhiteSpace(request.RequiredPermission))
        {
            return Denied;
        }

        if (!TryParseCourseContainer(request.ContextResourceArn, request.TenantId, out var courseId))
            return Denied;

        ResourceArn? targetArn = null;
        if (request.TargetResourceArn is not null)
        {
            if (!ResourceArn.TryParse(request.TargetResourceArn, out var parsedTarget)
                || !Guid.TryParse(parsedTarget.TenantIdString, out var targetTenantId)
                || targetTenantId != request.TenantId)
            {
                return Denied;
            }

            targetArn = parsedTarget;
        }

        // Evaluate container permission before any DB probe (0 DB queries on deny; uniform 403 oracle guard).
        var courseArn = ResourceArn.ForCourse(request.TenantId, courseId);
        var authContext = new AuthorizationContext
        {
            Id = request.UserId.Value,
            TenantId = request.TenantId,
            AuthenticationMethod = request.AuthenticationMethod
        }.ForResource(request.RequiredPermission, courseArn);

        var decision = await policyEvaluator.Authorize(authContext);
        if (decision.IsError)
            return Denied;

        if (targetArn is null)
        {
            if (!await courseResourceQueryService.CourseExistsInTenantAsync(request.TenantId, courseId, cancellationToken))
                return Denied;
        }
        else
        {
            var isMember = await courseResourceQueryService.HasActiveCourseAssetAsync(
                request.TenantId, courseId, targetArn, cancellationToken);
            if (!isMember)
                return Denied;

            if (request.IsMutating)
            {
                var isShared = await courseResourceQueryService.IsAssetSharedAcrossCoursesAsync(
                    request.TenantId, targetArn, cancellationToken);
                if (isShared)
                {
                    return new AuthorizeContextualActionResponse(
                        Allowed: false,
                        ErrorCode: ContextualAuthorizationConstants.SharedAcrossContainersErrorCode,
                        IsSharedAcrossContainers: true);
                }
            }
        }

        return new AuthorizeContextualActionResponse(Allowed: true);
    }

    private static bool TryParseCourseContainer(string rawArn, Guid expectedTenantId, out Guid courseId)
    {
        courseId = Guid.Empty;
        if (!ResourceArn.TryParse(rawArn, out var arn))
            return false;

        if (!Guid.TryParse(arn.TenantIdString, out var tenantId) || tenantId != expectedTenantId)
            return false;

        var segments = arn.ResourcePath.Split('/');
        return segments.Length == 3
            && string.Equals(segments[0], "courses", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[1], "course", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(segments[2], out courseId)
            && courseId != Guid.Empty;
    }
}
