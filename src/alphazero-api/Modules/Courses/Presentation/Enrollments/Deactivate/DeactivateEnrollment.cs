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
    private readonly IPolicyEvaluatorService _policyEvaluatorService;
    private readonly ITenantProvider _tenantProvider;

    public DeactivateEnrollmentEndpoint(
        CoursesModule module,
        IAuthorizationContextProvider authorizationContextProvider,
        IPolicyEvaluatorService policyEvaluatorService,
        ITenantProvider tenantProvider)
    {
        _module = module;
        _authorizationContextProvider = authorizationContextProvider;
        _policyEvaluatorService = policyEvaluatorService;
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
        var authResult = _authorizationContextProvider.Get(ct);
        if (authResult.IsError || authResult.Value is null)
        {
            if (authResult.IsError && authResult.FirstError.Code == "Auth.Unauthenticated")
            {
                await Send.UnauthorizedAsync(ct);
                return;
            }

            await Send.ForbiddenAsync(ct);
            return;
        }

        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var enrollmentResult = await _module.Send(new GetEnrollmentQuery(req.Id), ct);
        var targetArn = enrollmentResult.IsError
            ? ResourceArn.ForTenant(tenantId.Value)
            : ResourceArn.ForCourse(tenantId.Value, enrollmentResult.Value.CourseId);

        var resourceContext = authResult.Value.ForResource(EnrollmentPermissions.Manage, targetArn);
        var evalResult = await _policyEvaluatorService.Authorize(resourceContext);
        if (evalResult.IsError)
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        if (enrollmentResult.IsError)
        {
            await this.SendErrorResponseAsync(enrollmentResult.Errors, ct);
            return;
        }

        var command = new DeactivateEnrollmentByIdCommand(req.Id);
        var result = await _module.Send(command, resourceContext, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
