using AlphaZero.Modules.Courses.Application.Queries;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Tenats;
using Autofac;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Enrollments;

internal static class EnrollmentEndpointAuth
{
    public static async Task<Guid?> ResolveEnrollmentCourseIdAsync(
        CoursesModule module,
        Guid enrollmentId,
        CancellationToken ct)
    {
        // Bypass user-facing GetEnrollmentQuery authorizer so Manage-only callers can scope Manage checks to the parent course.
        using var scope = module.CreateScope();
        var enrollment = await scope.Resolve<IEnrollmentQueryService>().GetEnrollmentByIdAsync(enrollmentId, ct);
        return enrollment?.CourseId;
    }

    public static async Task<(AuthorizationContext Caller, Guid TenantId)?> ResolveCallerAndTenantAsync(
        IEndpoint endpoint,
        IAuthorizationContextProvider authProvider,
        ITenantProvider tenantProvider,
        CancellationToken ct)
    {
        var authResult = authProvider.Get(ct);
        if (authResult.IsError || authResult.Value is null)
        {
            var status = authResult.IsError && authResult.FirstError.Code == "Auth.Unauthenticated"
                ? StatusCodes.Status401Unauthorized
                : StatusCodes.Status403Forbidden;
            await endpoint.HttpContext.Response.SendErrorsAsync([], status, cancellation: ct);
            return null;
        }

        var tenantId = tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
        {
            await endpoint.HttpContext.Response.SendErrorsAsync([], StatusCodes.Status403Forbidden, cancellation: ct);
            return null;
        }

        return (authResult.Value, tenantId.Value);
    }
}
