using AlphaZero.Modules.Assessments.Application.Assessments.Commands.Publish;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Assessments.Presentation.Endpoints.Assessments.Publish;

public record PublishAssessmentRequest
{
    public Guid AssessmentId { get; init; }
}

public class PublishAssessmentSummary : Summary<PublishAssessmentEndpoint>
{
    public PublishAssessmentSummary()
    {
        Summary = "Publishes a draft assessment";
        Description = "Transitions an assessment from Draft to Published. Requires at least one content version with a question. Restricted to Teacher and TenantCourseManager.";
        Response(204, "Assessment published successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "No content or questions to publish (Assessment.NoContent)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing assessments:Publish permission)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Assessment not found (Assessment.NotFound)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Invalid status transition (Assessment.Status)");
    }
}

public class PublishAssessmentEndpoint : Endpoint<PublishAssessmentRequest>
{
    private readonly AssessmentsModule _module;

    public PublishAssessmentEndpoint(AssessmentsModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Patch("/assessments/{AssessmentId}/publish");
        this.AccessControl("assessments:Publish", (req, tenantId) => ResourceArn.ForAssessment(tenantId, req.AssessmentId));
        Description(d => d.WithTags("Assessments").ClearDefaultAccepts());
        Summary(new PublishAssessmentSummary());
    }

    public override async Task HandleAsync(PublishAssessmentRequest req, CancellationToken ct)
    {
        var command = new PublishAssessmentCommand(req.AssessmentId);
        var result = await _module.Send(command, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
