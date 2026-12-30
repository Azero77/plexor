using AlphaZero.Modules.Courses.Application;
using AlphaZero.Modules.Courses.Application.Courses.Queries.GetLearnResource;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Learn;

public sealed class GetLearnResourcePreviewEndpoint
    : EndpointWithoutRequest<LearnResourceResponse>
{
    private readonly ICoursesModule _module;

    public GetLearnResourcePreviewEndpoint(ICoursesModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Get("/learn/courses/{CourseId:guid}/resources/{ResourceId:guid}/preview");
        AllowAnonymous();
        Description(d => d.WithTags("Learn"));
        Summary(s =>
        {
            s.Summary = "Reads an anonymous public preview resource";
            s.Description = "Allows anonymous access strictly when Course.Status == Published and resource.IsPreview == true. Rejects assessments. Zero IAM or enrollment checks.";
            s.Response<LearnResourceResponse>(StatusCodes.Status200OK);
            s.Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(StatusCodes.Status403Forbidden);
            s.Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(StatusCodes.Status404NotFound);
            s.Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(StatusCodes.Status409Conflict);
            s.Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(StatusCodes.Status503ServiceUnavailable);
        });
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var courseId = Route<Guid>("CourseId");
        var resourceId = Route<Guid>("ResourceId");

        var result = await _module.Send(new GetLearnResourcePreviewQuery(courseId, resourceId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        if (result.Value.RequiresNoStore)
            HttpContext.Response.Headers.CacheControl = "no-store";

        await Send.OkAsync(result.Value, ct);
    }
}
