using AlphaZero.Modules.Courses.Application.Enrollments;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollment;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Enrollments.Get;

public record GetEnrollmentRequest { public Guid Id { get; init; } }

public record EnrollmentResponse(
    Guid Id,
    Guid StudentId,
    Guid CourseId,
    string Status,
    int CompletedItemsCount,
    int ActiveItemsCount,
    double CompletionPercentage,
    DateTime EnrolledOn,
    Guid TenantId,
    DateTime? LastStatusChangedOn = null,
    Guid? LastStatusChangedBy = null);

public class GetEnrollmentSummary : Summary<GetEnrollmentEndpoint>
{
    public GetEnrollmentSummary()
    {
        Summary = "Retrieves enrollment details";
        Description = "Returns the student enrollment details including completion percentage and status. Authorized for the owning TenantUser or staff holding enrollments:View on the parent course.";
        Response<EnrollmentResponse>(200, "Enrollment retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing ownership or enrollments:View permission on parent course)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Enrollment not found (Enrollment.NotFound)");
    }
}

public class GetEnrollmentEndpoint : Endpoint<GetEnrollmentRequest, EnrollmentResponse>
{
    private readonly CoursesModule _module;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly IPolicyEvaluatorService _policyEvaluatorService;
    private readonly ITenantProvider _tenantProvider;

    public GetEnrollmentEndpoint(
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
        Get("/courses/enrollments/{Id}");
        Description(d => d.WithTags("Enrollment"));
        Summary(new GetEnrollmentSummary());
    }

    public override async Task HandleAsync(GetEnrollmentRequest req, CancellationToken ct)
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

        var query = new GetEnrollmentQuery(req.Id);
        var result = await _module.Send(query, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        var enrollment = result.Value;
        var caller = authResult.Value;
        var isOwner = string.Equals(caller.AuthenticationMethod, nameof(AuthenticationMethod.TenantUser), StringComparison.OrdinalIgnoreCase)
            && enrollment.StudentId == caller.Id;

        if (!isOwner)
        {
            var evalResult = await _policyEvaluatorService.Authorize(
                caller.ForResource(EnrollmentPermissions.View, ResourceArn.ForCourse(tenantId.Value, enrollment.CourseId)));
            if (evalResult.IsError)
            {
                await Send.ForbiddenAsync(ct);
                return;
            }
        }

        var response = new EnrollmentResponse(
            enrollment.Id,
            enrollment.StudentId,
            enrollment.CourseId,
            enrollment.Status,
            enrollment.CompletedItemsCount,
            enrollment.ActiveItemsCount,
            enrollment.CompletionPercentage,
            enrollment.EnrolledOn,
            enrollment.TenantId,
            enrollment.LastStatusChangedOn,
            enrollment.LastStatusChangedBy);

        await Send.OkAsync(response, ct);
    }
}
