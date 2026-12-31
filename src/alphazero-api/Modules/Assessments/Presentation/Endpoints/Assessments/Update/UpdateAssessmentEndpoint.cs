using AlphaZero.Modules.Assessments.Application.Assessments.Commands.Update;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Assessments.Presentation.Endpoints.Assessments.Update;

public record UpdateAssessmentRequest
{
    public Guid AssessmentId { get; init; }
    public string Title { get; init; } = default!;
    public string? Description { get; init; }
    public decimal PassingScore { get; init; }
}

public class UpdateAssessmentSummary : Summary<UpdateAssessmentEndpoint>
{
    public UpdateAssessmentSummary()
    {
        Summary = "Updates assessment metadata";
        Description = "Updates title, description, and passing score of a non-archived assessment.";
        Response(204, "Assessment metadata updated successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (title, description length, or passingScore)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing assessments:Edit permission)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Assessment not found (Assessment.NotFound)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Conflict (Assessment.Status - archived assessment cannot be updated)");
    }
}

public class UpdateAssessmentEndpoint : Endpoint<UpdateAssessmentRequest>
{
    private readonly AssessmentsModule _module;

    public UpdateAssessmentEndpoint(AssessmentsModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Put("/assessments/{AssessmentId}");
        Description(d => d.WithTags("Assessments"));
        Summary(new UpdateAssessmentSummary());
    }

    public override async Task HandleAsync(UpdateAssessmentRequest req, CancellationToken ct)
    {
        var contextArn = HttpContext.Request.Headers[AssessmentContextualAuthorization.ContextHeaderName].FirstOrDefault();
        var authorized = await AssessmentContextualAuthorization.AuthorizeAsync(
            this,
            AlphaZero.Shared.Authorization.Permissions.Assessments.Edit.Name,
            tenantId => ResourceArn.ForAssessment(tenantId, req.AssessmentId),
            contextArn,
            tenantId => ResourceArn.ForAssessment(tenantId, req.AssessmentId),
            isMutating: true,
            validateContextWhenFlatAllowed: false,
            ct);
        if (!authorized)
            return;

        var command = new UpdateAssessmentCommand(req.AssessmentId, req.Title, req.Description, req.PassingScore);
        var result = await _module.Send(command, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
