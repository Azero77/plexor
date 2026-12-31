using AlphaZero.Modules.Assessments.Application.Assessments.Commands.Archive;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Assessments.Presentation.Endpoints.Assessments.Archive;

public record ArchiveAssessmentRequest
{
    public Guid AssessmentId { get; init; }
}

public class ArchiveAssessmentSummary : Summary<ArchiveAssessmentEndpoint>
{
    public ArchiveAssessmentSummary()
    {
        Summary = "Archives an assessment";
        Description = "Transitions an assessment from Draft or Published to Archived. Restricted to Teacher and TenantCourseManager.";
        Response(204, "Assessment archived successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing assessments:Archive permission)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Assessment not found (Assessment.NotFound)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Already archived (Assessment.Status)");
    }
}

public class ArchiveAssessmentEndpoint : Endpoint<ArchiveAssessmentRequest>
{
    private readonly AssessmentsModule _module;

    public ArchiveAssessmentEndpoint(AssessmentsModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Patch("/assessments/{AssessmentId}/archive");
        Description(d => d.WithTags("Assessments").ClearDefaultAccepts());
        Summary(new ArchiveAssessmentSummary());
    }

    public override async Task HandleAsync(ArchiveAssessmentRequest req, CancellationToken ct)
    {
        var contextArn = HttpContext.Request.Headers[AssessmentContextualAuthorization.ContextHeaderName].FirstOrDefault();
        var authorized = await AssessmentContextualAuthorization.AuthorizeAsync(
            this,
            AlphaZero.Shared.Authorization.Permissions.Assessments.Archive.Name,
            tenantId => ResourceArn.ForAssessment(tenantId, req.AssessmentId),
            contextArn,
            tenantId => ResourceArn.ForAssessment(tenantId, req.AssessmentId),
            isMutating: true,
            validateContextWhenFlatAllowed: false,
            ct);
        if (!authorized)
            return;

        var command = new ArchiveAssessmentCommand(req.AssessmentId);
        var result = await _module.Send(command, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
