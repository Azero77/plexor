using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollmentAudit;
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

public class GetEnrollmentAuditEndpoint(CoursesModule module) : Endpoint<GetEnrollmentAuditRequest, PagedResult<EnrollmentAuditEntryDto>>
{
    public override void Configure()
    {
        Get("/courses/enrollments/{Id}/audit");
        Description(d => d.WithTags("Enrollment"));
        Summary(new GetEnrollmentAuditSummary());
    }

    public override async Task HandleAsync(GetEnrollmentAuditRequest req, CancellationToken ct)
    {
        var result = await module.Send(new GetEnrollmentAuditQuery(req.Id, req.Page, req.PerPage), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value.Page, ct);
    }
}
