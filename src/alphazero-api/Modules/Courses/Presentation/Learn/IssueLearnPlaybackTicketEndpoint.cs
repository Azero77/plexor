using AlphaZero.Modules.Courses.Application;
using AlphaZero.Modules.Courses.Application.Courses.Commands.Playback;
using AlphaZero.Modules.Courses.Presentation.Courses.Items;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Learn;

public sealed class IssueLearnPlaybackTicketEndpoint
    : EndpointWithoutRequest<IssuePlaybackTicketResponse>
{
    private readonly ICoursesModule _module;

    public IssueLearnPlaybackTicketEndpoint(ICoursesModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Post("/learn/courses/{CourseId:guid}/resources/{ResourceId:guid}/playback-ticket");
        Description(d => d.WithTags("Learn"));
        Summary(s =>
        {
            s.Summary = "Issues a short-lived playback ticket for an enrolled learner";
            s.Description = "Derives placement from resourceId, verifies active enrollment and courses:View on ResourceArn.ForLesson, and mints a 120s stateless playback ticket.";
            s.Response<IssuePlaybackTicketResponse>(StatusCodes.Status200OK);
            s.Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(StatusCodes.Status400BadRequest);
            s.Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(StatusCodes.Status401Unauthorized);
            s.Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(StatusCodes.Status403Forbidden);
            s.Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(StatusCodes.Status404NotFound);
            s.Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(StatusCodes.Status409Conflict);
        });
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var courseId = Route<Guid>("CourseId");
        var resourceId = Route<Guid>("ResourceId");

        var result = await _module.Send(new IssueLearnPlaybackTicketCommand(courseId, resourceId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        HttpContext.Response.Headers.CacheControl = "no-store";
        await Send.OkAsync(new IssuePlaybackTicketResponse(
            result.Value.Ticket,
            result.Value.VideoId,
            result.Value.ExpiresInSeconds), ct);
    }
}
