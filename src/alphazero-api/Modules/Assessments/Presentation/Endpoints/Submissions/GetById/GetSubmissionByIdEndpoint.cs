using AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetSubmissionById;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Assessments.Presentation.Endpoints.Submissions.GetById;

public record GetSubmissionByIdRequest
{
    public Guid SubmissionId { get; init; }
}

public class GetSubmissionByIdSummary : Summary<GetSubmissionByIdEndpoint>
{
    public GetSubmissionByIdSummary()
    {
        Summary = "Gets a submission detail";
        Description = "Returns submission detail for the owning student or staff with assessments:ViewSubmissions on the parent assessment. Correct choices are included only when status is Graded.";
        Response<SubmissionDetailDto>(200, "Submission retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Cross-student, missing assessments:ViewSubmissions, or masked missing submission)");
    }
}

public class GetSubmissionByIdEndpoint(AssessmentsModule module) : Endpoint<GetSubmissionByIdRequest, SubmissionDetailDto>
{
    public override void Configure()
    {
        Get("/assessments/submissions/{SubmissionId:guid}");
        Description(d => d.WithTags("Submissions"));
        Summary(new GetSubmissionByIdSummary());
    }

    public override async Task HandleAsync(GetSubmissionByIdRequest req, CancellationToken ct)
    {
        var result = await module.Send(new GetSubmissionByIdQuery(req.SubmissionId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
