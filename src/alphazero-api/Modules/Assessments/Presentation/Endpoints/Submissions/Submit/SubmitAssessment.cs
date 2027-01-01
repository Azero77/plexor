using AlphaZero.Modules.Assessments.Application.Submissions.Commands.Submit;
using AlphaZero.Modules.Assessments.Domain.Models.Submissions;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Assessments.Presentation.Endpoints.Submissions.Submit;

public record SubmitAssessmentRequest
{
    [RouteParam]
    public Guid SubmissionId { get; init; }
    public AssessmentSubmissionResponses? Responses { get; init; }
}

public record SubmitAssessmentResponse(decimal? Score, bool? Passed, string Status);

public class SubmitAssessmentSummary : Summary<SubmitAssessmentEndpoint>
{
    public SubmitAssessmentSummary()
    {
        Summary = "Submits responses for an assessment";
        Description = "Submits the owning student's responses, triggers automated MCQ grading, and returns score, pass/fail status, and submission status.";
        Response<SubmitAssessmentResponse>(200, "Assessment submitted successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (missing responses/answers or Submission.Empty)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing assessments:Submit permission or not submission owner)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Not found (Submission.NotFound, Assessment.NotFound)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Conflict (Submission.Status - only in-progress submissions can be submitted)");
    }
}

public class SubmitAssessmentEndpoint : Endpoint<SubmitAssessmentRequest, SubmitAssessmentResponse>
{
    private readonly AssessmentsModule _module;

    public SubmitAssessmentEndpoint(AssessmentsModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Post("/assessments/submissions/{SubmissionId:guid}/submit");
        this.AccessControl("assessments:Submit", (req, tenantId) => ResourceArn.ForAssessmentSubmission(tenantId, req.SubmissionId));
        Description(d => d.WithTags("Submissions"));
        Summary(new SubmitAssessmentSummary());
    }

    public override async Task HandleAsync(SubmitAssessmentRequest req, CancellationToken ct)
    {
        var tenantUser = User.ToTenantUserDTO();
        if (tenantUser is null || tenantUser.UserId == Guid.Empty)
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var authMethod = User.FindFirst(CustomClaimTypes.AuthMethod)?.Value ?? "TenantUser";
        var command = new SubmitAssessmentCommand(req.SubmissionId, tenantUser.UserId, req.Responses!, authMethod);
        var result = await _module.Send(command, ct);

        if (result.IsError)
        {
            int? statusOverride = result.FirstError.NumericType == StatusCodes.Status503ServiceUnavailable
                ? StatusCodes.Status503ServiceUnavailable
                : null;
            await this.SendErrorResponseAsync(result.Errors, statusOverride, ct);
            return;
        }

        await Send.OkAsync(new SubmitAssessmentResponse(
            result.Value.Score,
            result.Value.Passed,
            result.Value.Status), ct);
    }
}
