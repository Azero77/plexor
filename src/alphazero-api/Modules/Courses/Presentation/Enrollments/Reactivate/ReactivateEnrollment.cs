using AlphaZero.Modules.Courses.Application.Enrollments;
using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Reactivate;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollment;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Enrollments.Reactivate;

public record ReactivateEnrollmentRequest
{
    public Guid Id { get; init; }
}

public class ReactivateEnrollmentSummary : Summary<ReactivateEnrollmentEndpoint>
{
    public ReactivateEnrollmentSummary()
    {
        Summary = "Reactivates an enrollment";
        Description = "Support/admin operation to reactivate a suspended, deactivated, or expired enrollment so a resumed payment or resolved dispute restores the student. Progress earned before the transition is preserved; therefore re-activation only flips status. Idempotent — reactivating an already-active enrollment succeeds. Requires enrollments:Manage on the parent course.";
        ExampleRequest = new ReactivateEnrollmentRequest { Id = Guid.NewGuid() };
        Response(204, "Enrollment reactivated successfully (also returned when it was already active)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (id empty)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized (Tenant.NotFound)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing enrollments:Manage permission on parent course)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Enrollment not found (Enrollment.NotFound)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Invalid transition (Enrollment.InvalidTransition)");
    }
}

public class ReactivateEnrollmentEndpoint : Endpoint<ReactivateEnrollmentRequest>
{
    private readonly CoursesModule _module;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly ResourceAuthorizationService _resourceAuthorizationService;
    private readonly ITenantProvider _tenantProvider;

    public ReactivateEnrollmentEndpoint(
        CoursesModule module,
        IAuthorizationContextProvider authorizationContextProvider,
        ResourceAuthorizationService resourceAuthorizationService,
        ITenantProvider tenantProvider)
    {
        _module = module;
        _authorizationContextProvider = authorizationContextProvider;
        _resourceAuthorizationService = resourceAuthorizationService;
        _tenantProvider = tenantProvider;
    }

    public override void Configure()
    {
        Patch("/courses/enrollments/{Id}/reactivate");
        Description(d => d.WithTags("Enrollment"));
        Summary(new ReactivateEnrollmentSummary());
    }

    public override async Task HandleAsync(ReactivateEnrollmentRequest req, CancellationToken ct)
    {
        var context = await EnrollmentEndpointAuth.ResolveCallerAndTenantAsync(
            this, _authorizationContextProvider, _tenantProvider, ct);
        if (context is null)
            return;

        var (caller, tenantId) = context.Value;
        var courseId = await EnrollmentEndpointAuth.ResolveEnrollmentCourseIdAsync(_module, req.Id, ct);
        var targetArn = courseId is { } cid
            ? ResourceArn.ForCourse(tenantId, cid)
            : ResourceArn.ForTenant(tenantId);

        var evalResult = await _resourceAuthorizationService.AuthorizeAsync(EnrollmentPermissions.Manage, targetArn, ct);
        if (evalResult.IsError)
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        if (courseId is null)
        {
            await this.SendErrorResponseAsync([ErrorOr.Error.NotFound("Enrollment.NotFound", "Enrollment not found.")], ct);
            return;
        }

        var result = await _module.Send(
            new ReactivateEnrollmentCommand(req.Id),
            caller.ForResource(EnrollmentPermissions.Manage, targetArn),
            ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
