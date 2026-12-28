using AlphaZero.Modules.Courses.Application.Enrollments;
using AlphaZero.Modules.Courses.Application.Enrollments.Commands.CompleteItem;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollment;
using AlphaZero.Modules.Courses.Presentation;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Enrollments.CompleteItem;

public record CompleteItemRequest
{
    public Guid EnrollmentId { get; init; }
    public int BitIndex { get; init; }
}

public class CompleteItemSummary : Summary<CompleteItemEndpoint>
{
    public CompleteItemSummary()
    {
        Summary = "Marks a course item as completed";
        Description = "Updates the student's progress bitmask for the specified item bit index. Authorized for the owning TenantUser or staff holding enrollments:Complete on the parent course.";
        Response(204, "Item marked as completed successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing ownership or enrollments:Complete permission on parent course)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Not found (Enrollment.NotFound, Course.Item)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Conflict (Enrollment.Status - cannot complete items in inactive enrollment)");
    }
}

public class CompleteItemEndpoint : Endpoint<CompleteItemRequest>
{
    private readonly CoursesModule _module;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly IPolicyEvaluatorService _policyEvaluatorService;
    private readonly ITenantProvider _tenantProvider;

    public CompleteItemEndpoint(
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
        Post("/courses/enrollments/{EnrollmentId}/complete");
        Description(d => d.WithTags("Enrollment"));
        Summary(new CompleteItemSummary());
    }

    public override async Task HandleAsync(CompleteItemRequest req, CancellationToken ct)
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

        var enrollmentResult = await _module.Send(new GetEnrollmentQuery(req.EnrollmentId), ct);
        if (enrollmentResult.IsError)
        {
            await this.SendErrorResponseAsync(enrollmentResult.Errors, ct);
            return;
        }

        var enrollment = enrollmentResult.Value;
        var caller = authResult.Value;
        var isOwner = string.Equals(caller.AuthenticationMethod, nameof(AuthenticationMethod.TenantUser), StringComparison.OrdinalIgnoreCase)
            && enrollment.StudentId == caller.Id;

        if (!isOwner)
        {
            var evalResult = await _policyEvaluatorService.Authorize(
                caller.ForResource(EnrollmentPermissions.Complete, ResourceArn.ForCourse(tenantId.Value, enrollment.CourseId)));
            if (evalResult.IsError)
            {
                await Send.ForbiddenAsync(ct);
                return;
            }
        }

        var command = new CompleteItemCommand(req.EnrollmentId, req.BitIndex);
        var result = await _module.Send(command, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}

/// <summary>
/// ⛔ Route spelling policy (#31): the legacy misspelled '/courses/enrollements/{id}/complete'
/// route was retired outright — the app is not yet published, so no deployed clients depend
/// on the old spelling. The correctly-spelled route above is the only surface.
/// </summary>
