using AlphaZero.Modules.Courses.Application.Enrollments.Commands.CompleteItem;
using AlphaZero.Modules.Courses.Presentation.Enrollments;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Enrollments.CompleteItem;

public record CompleteItemRequest
{
    public Guid EnrollmentId { get; init; }
    public int BitIndex { get; init; }
}

public class CompleteItemSummary : Summary<CompleteItemEndpoint>
{
    public CompleteItemSummary()
    {
        Summary = "Marks a course item as completed";
        Description = "Updates the student's progress bitmask for the specified item bit index. Authorized for the owning TenantUser or staff holding enrollments:Complete on the parent course.";
        Response(204, "Item marked as completed successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing ownership or enrollments:Complete permission on parent course)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Not found (Enrollment.NotFound, Course.Item)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Conflict (Enrollment.Status - cannot complete items in inactive enrollment)");
    }
}

public class CompleteItemEndpoint : Endpoint<CompleteItemRequest>
{
    private readonly CoursesModule _module;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly ITenantProvider _tenantProvider;

    public CompleteItemEndpoint(
        CoursesModule module,
        IAuthorizationContextProvider authorizationContextProvider,
        ITenantProvider tenantProvider)
    {
        _module = module;
        _authorizationContextProvider = authorizationContextProvider;
        _tenantProvider = tenantProvider;
    }

    public override void Configure()
    {
        Post("/courses/enrollments/{EnrollmentId}/complete");
        Description(d => d.WithTags("Enrollment"));
        Summary(new CompleteItemSummary());
    }

    public override async Task HandleAsync(CompleteItemRequest req, CancellationToken ct)
    {
        var context = await EnrollmentEndpointAuth.ResolveCallerAndTenantAsync(
            this, _authorizationContextProvider, _tenantProvider, ct);
        if (context is null)
            return;

        var result = await _module.Send(new CompleteItemCommand(req.EnrollmentId, req.BitIndex), context.Value.Caller, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}

/// <summary>
/// ⛔ Route spelling policy (#31): the legacy misspelled '/courses/enrollements/{id}/complete'
/// route was retired outright — the app is not yet published, so no deployed clients depend
/// on the old spelling. The correctly-spelled route above is the only surface.
/// </summary>
