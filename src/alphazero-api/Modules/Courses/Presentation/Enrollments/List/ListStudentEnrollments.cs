using AlphaZero.Modules.Courses.Application.Enrollments;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollment;
using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetStudentEnrollments;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using AlphaZero.Shared.Queries;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Enrollments.List;

public record ListStudentEnrollmentsRequest
{
    public Guid? StudentId { get; init; }

    public int Page { get; init; } = 1;

    public int PerPage { get; init; } = 10;
}

public class ListStudentEnrollmentsSummary : Summary<ListStudentEnrollmentsEndpoint>
{
    public ListStudentEnrollmentsSummary()
    {
        Summary = "Lists a student's enrollments";
        Description = "Paged, tenant-scoped listing of all of a student's enrollments (any status) with course reference, status, completion percentage and enrollment date. Students see their own enrollments; staff require enrollments:List on the tenant.";
        Response<PagedResult<EnrollmentDto>>(200, "Enrollments retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (StudentId empty for staff, paging bounds)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing enrollments:List permission)");
    }
}

public class ListStudentEnrollmentsEndpoint : Endpoint<ListStudentEnrollmentsRequest, PagedResult<EnrollmentDto>>
{
    private readonly CoursesModule _module;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly ResourceAuthorizationService _resourceAuthorizationService;
    private readonly ITenantProvider _tenantProvider;

    public ListStudentEnrollmentsEndpoint(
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
        Get("/courses/enrollments");
        Description(d => d.WithTags("Enrollment"));
        Summary(new ListStudentEnrollmentsSummary());
    }

    public override async Task HandleAsync(ListStudentEnrollmentsRequest req, CancellationToken ct)
    {
        var context = await EnrollmentEndpointAuth.ResolveCallerAndTenantAsync(
            this, _authorizationContextProvider, _tenantProvider, ct);
        if (context is null)
            return;

        var (caller, tenantId) = context.Value;
        var isTenantUser = string.Equals(caller.AuthenticationMethod, nameof(AuthenticationMethod.TenantUser), StringComparison.OrdinalIgnoreCase);
        var isSelfRead = isTenantUser && (req.StudentId is null || req.StudentId == caller.Id);

        if (!isSelfRead)
        {
            var evalResult = await _resourceAuthorizationService.AuthorizeAsync(
                EnrollmentPermissions.List,
                ResourceArn.ForTenant(tenantId),
                ct);
            if (evalResult.IsError)
            {
                await Send.ForbiddenAsync(ct);
                return;
            }
        }

        var effectiveStudentId = isSelfRead ? caller.Id : (req.StudentId ?? Guid.Empty);
        var query = new GetStudentEnrollmentsQuery(effectiveStudentId, req.Page, req.PerPage, tenantId);
        var result = await _module.Send(query, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
