using AlphaZero.Modules.Courses.Application.Enrollments;
using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Suspend;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollment;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Enrollments.Suspend;

public record SuspendEnrollmentRequest
{
    public Guid Id { get; init; }
    public string? Reason { get; init; }
}

public class SuspendEnrollmentSummary : Summary<SuspendEnrollmentEndpoint>
{
    public SuspendEnrollmentSummary()
    {
        Summary = "Suspends an enrollment";
        Description = "Support/billing operation to suspend a student's enrollment (distinct from deactivation — reversible pause of access, e.g. while a billing dispute resolves). Idempotent — suspending an already-suspended enrollment succeeds. Completed progress is retained. Requires enrollments:Manage on the parent course.";
        ExampleRequest = new SuspendEnrollmentRequest { Id = Guid.NewGuid(), Reason = "Billing dispute" };
        Response(204, "Enrollment suspended successfully (also returned when it was already suspended)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (id empty)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized (Tenant.NotFound)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing enrollments:Manage permission on parent course)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Enrollment not found (Enrollment.NotFound)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Invalid transition (Enrollment.InvalidTransition)");
    }
}

public class SuspendEnrollmentEndpoint : Endpoint<SuspendEnrollmentRequest>
{
    private readonly CoursesModule _module;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly ResourceAuthorizationService _resourceAuthorizationService;
    private readonly ITenantProvider _tenantProvider;

    public SuspendEnrollmentEndpoint(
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
        Patch("/courses/enrollments/{Id}/suspend");
        Description(d => d.WithTags("Enrollment"));
        Summary(new SuspendEnrollmentSummary());
    }

    public override async Task HandleAsync(SuspendEnrollmentRequest req, CancellationToken ct)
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
            new SuspendEnrollmentCommand(req.Id, req.Reason),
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
