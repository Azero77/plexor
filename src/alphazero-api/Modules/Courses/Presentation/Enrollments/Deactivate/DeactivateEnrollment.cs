using AlphaZero.Modules.Courses.Application.Enrollments;
using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Deactivate;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollment;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Enrollments.Deactivate;

public record DeactivateEnrollmentRequest
{
    public Guid Id { get; init; }
}

public class DeactivateEnrollmentSummary : Summary<DeactivateEnrollmentEndpoint>
{
    public DeactivateEnrollmentSummary()
    {
        Summary = "Deactivates an enrollment";
        Description = "Support/admin operation to deactivate a student's enrollment (idempotent — deactivating an already-inactive enrollment succeeds). Completed progress is retained for later reactivation. Requires enrollments:Manage on the parent course.";
        ExampleRequest = new DeactivateEnrollmentRequest { Id = Guid.NewGuid() };
        Response(204, "Enrollment deactivated successfully (also returned when it was already inactive)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (id empty)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized (Tenant.NotFound)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing enrollments:Manage permission on parent course)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Enrollment not found (Enrollment.NotFound)");
    }
}

public class DeactivateEnrollmentEndpoint : Endpoint<DeactivateEnrollmentRequest>
{
    private readonly CoursesModule _module;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly ResourceAuthorizationService _resourceAuthorizationService;
    private readonly ITenantProvider _tenantProvider;

    public DeactivateEnrollmentEndpoint(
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
        Post("/courses/enrollments/{Id}/deactivate");
        Description(d => d.WithTags("Enrollment"));
        Summary(new DeactivateEnrollmentSummary());
    }

    public override async Task HandleAsync(DeactivateEnrollmentRequest req, CancellationToken ct)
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
            new DeactivateEnrollmentByIdCommand(req.Id),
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
