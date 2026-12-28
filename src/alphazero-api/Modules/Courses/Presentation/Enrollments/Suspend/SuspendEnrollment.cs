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
    private readonly IPolicyEvaluatorService _policyEvaluatorService;
    private readonly ITenantProvider _tenantProvider;

    public SuspendEnrollmentEndpoint(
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
        Patch("/courses/enrollments/{Id}/suspend");
        Description(d => d.WithTags("Enrollment"));
        Summary(new SuspendEnrollmentSummary());
    }

    public override async Task HandleAsync(SuspendEnrollmentRequest req, CancellationToken ct)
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

        var command = new SuspendEnrollmentCommand(req.Id, req.Reason);
        var result = await _module.Send(command, resourceContext, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
