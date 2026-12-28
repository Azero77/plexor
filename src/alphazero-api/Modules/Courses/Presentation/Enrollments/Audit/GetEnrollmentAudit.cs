using AlphaZero.Modules.Courses.Application.Enrollments;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollment;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollmentAudit;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using AlphaZero.Shared.Queries;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Enrollments.Audit;

public record GetEnrollmentAuditRequest
{
    public Guid Id { get; init; }

    public int Page { get; init; } = 1;

    public int PerPage { get; init; } = 25;
}

public class GetEnrollmentAuditSummary : Summary<GetEnrollmentAuditEndpoint>
{
    public GetEnrollmentAuditSummary()
    {
        Summary = "Lists an enrollment's lifecycle audit history";
        Description = "Staff-only paged audit log of lifecycle transitions for an enrollment, ordered newest first. Requires enrollments:View on the parent course.";
        Response<PagedResult<EnrollmentAuditEntryDto>>(200, "Audit history retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (id empty, paging bounds)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing enrollments:View permission on parent course)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Enrollment not found (Enrollment.NotFound)");
    }
}

public class GetEnrollmentAuditEndpoint : Endpoint<GetEnrollmentAuditRequest, PagedResult<EnrollmentAuditEntryDto>>
{
    private readonly CoursesModule _module;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly IPolicyEvaluatorService _policyEvaluatorService;
    private readonly ITenantProvider _tenantProvider;

    public GetEnrollmentAuditEndpoint(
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
        Get("/courses/enrollments/{Id}/audit");
        Description(d => d.WithTags("Enrollment"));
        Summary(new GetEnrollmentAuditSummary());
    }

    public override async Task HandleAsync(GetEnrollmentAuditRequest req, CancellationToken ct)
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

        var evalResult = await _policyEvaluatorService.Authorize(
            authResult.Value.ForResource(EnrollmentPermissions.View, targetArn));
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

        var result = await _module.Send(new GetEnrollmentAuditQuery(req.Id, req.Page, req.PerPage), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
