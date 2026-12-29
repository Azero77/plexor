using AlphaZero.Modules.Courses.Application.Courses;
using AlphaZero.Modules.Courses.Application.Courses.Commands.Playback;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Courses.Items;

public record IssuePlaybackTicketRequest
{
    public Guid ResourceId { get; init; }
    public Guid CourseId { get; init; }
    public Guid SectionId { get; init; }
    public Guid ItemId { get; init; }
}

public record IssuePlaybackTicketResponse(string Ticket, Guid VideoId, int ExpiresInSeconds);

public class IssuePlaybackTicketSummary : Summary<IssuePlaybackTicketEndpoint>
{
    public IssuePlaybackTicketSummary()
    {
        Summary = "Issues a short-lived playback ticket";
        Description = "Returns a short-lived HMAC-signed playback ticket for a video resource. Requires courses:View on the course plus a direct DB active-enrollment check within the access window for students (staff holding courses:Edit or courses:Approve may preview without enrollment). Does not require X-Access-Ticket. Route SectionId and ItemId must match the requested ResourceId.";
        Response<IssuePlaybackTicketResponse>(200, "Playback ticket successfully issued");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure or curriculum resource does not contain a video");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing courses:View permission on the course or active enrollment)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Course or curriculum resource not found (or SectionId/ItemId mismatch)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Conflict (Enrollment suspended, expired, inactive, or access window elapsed)");
    }
}

public class IssuePlaybackTicketEndpoint : Endpoint<IssuePlaybackTicketRequest, IssuePlaybackTicketResponse>
{
    private readonly CoursesModule _module;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly ResourceAuthorizationService _resourceAuthorization;
    private readonly ITenantProvider _tenantProvider;

    public IssuePlaybackTicketEndpoint(
        CoursesModule module,
        IAuthorizationContextProvider authorizationContextProvider,
        ResourceAuthorizationService resourceAuthorization,
        ITenantProvider tenantProvider)
    {
        _module = module;
        _authorizationContextProvider = authorizationContextProvider;
        _resourceAuthorization = resourceAuthorization;
        _tenantProvider = tenantProvider;
    }

    public override void Configure()
    {
        Post("/courses/{CourseId:guid}/sections/{SectionId:guid}/items/{ItemId:guid}/playback-ticket");
        this.AccessControl(CoursesPermissions.View, (req, tenantId) => ResourceArn.ForCourse(tenantId, req.CourseId));
        Description(d => d.WithTags("Courses"));
        Summary(new IssuePlaybackTicketSummary());
    }

    public override async Task HandleAsync(IssuePlaybackTicketRequest req, CancellationToken ct)
    {
        var authResult = _authorizationContextProvider.Get(ct);
        if (authResult.IsError || authResult.Value is null || authResult.Value.Id == Guid.Empty)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var tenantId = _tenantProvider.GetTenant();
        if (!tenantId.HasValue || tenantId == Guid.Empty)
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var courseArn = ResourceArn.ForCourse(tenantId.Value, req.CourseId);
        var bypassDecision = await _resourceAuthorization.AuthorizeAnyAsync(
            [new PermissionRequirement(CoursesPermissions.Edit, courseArn), new PermissionRequirement(CoursesPermissions.Approve, courseArn)],
            ct);
        var canBypassEnrollment = !bypassDecision.IsError;

        var command = new IssuePlaybackTicketCommand(
            req.CourseId,
            req.SectionId,
            req.ItemId,
            req.ResourceId,
            canBypassEnrollment);

        var result = await _module.Send(command, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(new IssuePlaybackTicketResponse(
            result.Value.Ticket,
            result.Value.VideoId,
            result.Value.ExpiresInSeconds), ct);
    }
}
