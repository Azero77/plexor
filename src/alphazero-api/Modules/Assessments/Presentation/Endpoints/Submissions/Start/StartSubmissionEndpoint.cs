using AlphaZero.Modules.Assessments.Application.Submissions.Commands.Start;
using AlphaZero.Modules.Assessments.Domain.Models.Content;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Assessments.Presentation.Endpoints.Submissions.Start;

public record StartSubmissionRequest
{
    public Guid CourseId { get; init; }
    public Guid ResourceId { get; init; }
}

public record StartSubmissionResponse(
    Guid SubmissionId,
    Guid AssessmentId,
    int VersionNumber,
    string Status,
    string Title,
    string? Description,
    AssessmentContent Content);

public class StartSubmissionSummary : Summary<StartSubmissionEndpoint>
{
    public StartSubmissionSummary()
    {
        Summary = "Starts or resumes an assessment submission for a course placement";
        Description = "Authorizes the course placement via Courses, creates an InProgress submission pinned to the assessment's current version and PassingScore snapshot (201), or resumes an existing InProgress submission for the same placement (200).";
        Response<StartSubmissionResponse>(200, "Existing InProgress submission resumed");
        Response<StartSubmissionResponse>(201, "New InProgress submission created");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing enrollment/permission or not a TenantUser)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Not found (Assessment.NotFound; unpublished assessments are masked as 404)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Conflict (Assessment.NoContent or Assessment.NotPublished)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(503, "Course resource authorization unavailable");
    }
}

public class StartSubmissionEndpoint(AssessmentsModule module) : Endpoint<StartSubmissionRequest, StartSubmissionResponse>
{
    public override void Configure()
    {
        Post("/learn/courses/{CourseId:guid}/resources/{ResourceId:guid}/submissions");
        this.AccessControl("assessments:Submit", (_, tenantId) => ResourceArn.ForServiceRoot("submission", tenantId));
        Description(d => d.WithTags("Submissions").ClearDefaultAccepts());
        Summary(new StartSubmissionSummary());
    }

    public override async Task HandleAsync(StartSubmissionRequest req, CancellationToken ct)
    {
        var tenantUser = User.ToTenantUserDTO();
        if (tenantUser is null || tenantUser.UserId == Guid.Empty)
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var authMethod = User.FindFirst(CustomClaimTypes.AuthMethod)?.Value ?? "TenantUser";
        var result = await module.Send(
            new StartSubmissionCommand(req.CourseId, req.ResourceId, tenantUser.UserId, authMethod),
            ct);
        if (result.IsError)
        {
            int? statusOverride = result.FirstError.NumericType == StatusCodes.Status503ServiceUnavailable
                ? StatusCodes.Status503ServiceUnavailable
                : null;
            await this.SendErrorResponseAsync(result.Errors, statusOverride, ct);
            return;
        }

        HttpContext.Response.Headers.CacheControl = "no-store";

        var dto = result.Value;
        var response = new StartSubmissionResponse(
            dto.SubmissionId,
            dto.AssessmentId,
            dto.VersionNumber,
            dto.Status,
            dto.Title,
            dto.Description,
            dto.Content);

        if (dto.Created)
        {
            HttpContext.Response.Headers.Location = $"/assessments/submissions/{dto.SubmissionId}";
            await Send.ResponseAsync(response, StatusCodes.Status201Created, ct);
            return;
        }

        await Send.OkAsync(response, ct);
    }
}
