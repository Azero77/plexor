using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Deactivate;
using AlphaZero.Modules.Courses.Presentation.Enrollments;
using AlphaZero.Shared.Authorization;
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
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing enrollments:Manage permission on parent course)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Enrollment not found (Enrollment.NotFound)");
    }
}

public class DeactivateEnrollmentEndpoint(
    CoursesModule module,
    IAuthorizationContextProvider authorizationContextProvider,
    ITenantProvider tenantProvider) : Endpoint<DeactivateEnrollmentRequest>
{
    public override void Configure()
    {
        Post("/courses/enrollments/{Id}/deactivate");
        Description(d => d.WithTags("Enrollment"));
        Summary(new DeactivateEnrollmentSummary());
    }

    public override async Task HandleAsync(DeactivateEnrollmentRequest req, CancellationToken ct)
    {
        var context = await EnrollmentEndpointAuth.ResolveCallerAndTenantAsync(
            this, authorizationContextProvider, tenantProvider, ct);
        if (context is null)
            return;

        var result = await module.Send(new DeactivateEnrollmentByIdCommand(req.Id), context.Value.Caller, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
