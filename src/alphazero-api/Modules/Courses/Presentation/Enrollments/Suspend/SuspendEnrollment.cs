using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Suspend;
using AlphaZero.Modules.Courses.Presentation.Enrollments;
using AlphaZero.Shared.Authorization;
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
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing enrollments:Manage permission on parent course)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Enrollment not found (Enrollment.NotFound)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Invalid transition (Enrollment.InvalidTransition)");
    }
}

public class SuspendEnrollmentEndpoint(
    CoursesModule module,
    IAuthorizationContextProvider authorizationContextProvider,
    ITenantProvider tenantProvider) : Endpoint<SuspendEnrollmentRequest>
{
    public override void Configure()
    {
        Patch("/courses/enrollments/{Id}/suspend");
        Description(d => d.WithTags("Enrollment"));
        Summary(new SuspendEnrollmentSummary());
    }

    public override async Task HandleAsync(SuspendEnrollmentRequest req, CancellationToken ct)
    {
        var context = await EnrollmentEndpointAuth.ResolveCallerAndTenantAsync(
            this, authorizationContextProvider, tenantProvider, ct);
        if (context is null)
            return;

        var result = await module.Send(new SuspendEnrollmentCommand(req.Id, req.Reason), context.Value.Caller, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
