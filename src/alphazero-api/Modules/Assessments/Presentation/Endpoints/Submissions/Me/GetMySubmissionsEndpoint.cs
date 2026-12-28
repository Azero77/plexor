using AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetMySubmissions;
using AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetSubmissions;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using AlphaZero.Shared.Queries;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Assessments.Presentation.Endpoints.Submissions.Me;

public record GetMySubmissionsRequest
{
    public Guid? AssessmentId { get; init; }
    public string? Status { get; init; }
    public int Page { get; init; } = 1;
    public int PerPage { get; init; } = 10;
}

public class GetMySubmissionsSummary : Summary<GetMySubmissionsEndpoint>
{
    public GetMySubmissionsSummary()
    {
        Summary = "Lists the authenticated student's own submissions";
        Description = "Retrieves a paginated history of submissions belonging to the authenticated TenantUser in the current tenant.";
        Response<PagedResult<SubmissionSummaryDto>>(200, "Submissions retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (invalid page, perPage, or status)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Not a TenantUser or missing tenant context)");
    }
}

public class GetMySubmissionsEndpoint(AssessmentsModule module) : Endpoint<GetMySubmissionsRequest, PagedResult<SubmissionSummaryDto>>
{
    public override void Configure()
    {
        Get("/assessments/submissions/me");
        Description(d => d.WithTags("Submissions"));
        Summary(new GetMySubmissionsSummary());
    }

    public override async Task HandleAsync(GetMySubmissionsRequest req, CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated != true)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var tenantProvider = HttpContext.RequestServices.GetService<ITenantProvider>();
        var tenantId = tenantProvider?.GetTenant();
        var tenantUser = User.ToTenantUserDTO();
        if (tenantId is null || tenantId == Guid.Empty || tenantUser is null || tenantUser.UserId == Guid.Empty)
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var query = new GetMySubmissionsQuery(tenantUser.UserId, req.AssessmentId, req.Status, req.Page, req.PerPage);
        var result = await module.Send(query, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
