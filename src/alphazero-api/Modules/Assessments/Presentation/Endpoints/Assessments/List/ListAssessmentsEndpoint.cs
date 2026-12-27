using AlphaZero.Modules.Assessments.Application.Assessments.Queries.ListAssessments;
using AlphaZero.Modules.Assessments.Presentation;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using AlphaZero.Shared.Queries;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Assessments.Presentation.Endpoints.Assessments.List;

public record ListAssessmentsRequest
{
    public int Page { get; init; } = 1;
    public int PerPage { get; init; } = 10;
    public string? Status { get; init; }
}

public class ListAssessmentsSummary : Summary<ListAssessmentsEndpoint>
{
    public ListAssessmentsSummary()
    {
        Summary = "Lists assessments with pagination and optional status filter";
        Description = "Returns a paged list of assessments for the current tenant. Staff-only.";
        Response<PagedResult<AssessmentDto>>(200, "Assessments retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (invalid page, perPage, or status)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Unauthenticated, missing tenant, or missing assessments:View permission)");
    }
}

public class ListAssessmentsEndpoint : Endpoint<ListAssessmentsRequest, PagedResult<AssessmentDto>>
{
    private readonly AssessmentsModule _module;

    public ListAssessmentsEndpoint(AssessmentsModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Get("/assessments");
        this.AccessControl("assessments:View", (req, tenantId) => ResourceArn.ForServiceRoot("assessment", tenantId));
        Description(d => d.WithTags("Assessments"));
        Summary(new ListAssessmentsSummary());
    }

    public override async Task HandleAsync(ListAssessmentsRequest req, CancellationToken ct)
    {
        var query = new ListAssessmentsQuery(req.Page, req.PerPage, req.Status);
        var result = await _module.Send(query, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
