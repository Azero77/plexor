using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetStudentDashboard;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Enrollments.Dashboard;

public record GetStudentDashboardRequest { public Guid StudentId { get; init; } }

public record DashboardResponse(Dictionary<Guid, List<EnrollmentDto>> Academies);

public record EnrollmentDto(
    Guid EnrollmentId,
    Guid CourseId,
    string Status,
    int CompletedItemsCount,
    int ActiveItemsCount,
    double CompletionPercentage,
    DateTime EnrolledOn);

public class GetStudentDashboardSummary : Summary<GetStudentDashboardEndpoint>
{
    public GetStudentDashboardSummary()
    {
        Summary = "Retrieves student's learning dashboard across all academies";
        Description = "Returns a list of all active course enrollments for the student, grouped by the academy (tenant) they belong to.";
        Response<DashboardResponse>(200, "Dashboard retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Requires matching TenantUser identity)");
    }
}

public class GetStudentDashboardEndpoint : Endpoint<GetStudentDashboardRequest, DashboardResponse>
{
    private readonly CoursesModule _module;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;

    public GetStudentDashboardEndpoint(
        CoursesModule module,
        IAuthorizationContextProvider authorizationContextProvider)
    {
        _module = module;
        _authorizationContextProvider = authorizationContextProvider;
    }

    public override void Configure()
    {
        Get("/courses/dashboard/{StudentId}");
        Description(d => d.WithTags("Enrollment"));
        Summary(new GetStudentDashboardSummary());
    }

    public override async Task HandleAsync(GetStudentDashboardRequest req, CancellationToken ct)
    {
        var authResult = _authorizationContextProvider.Get(ct);
        if (authResult.IsError || authResult.Value is null)
        {
            if (authResult.IsError && authResult.FirstError.Code == "Auth.Unauthenticated")
            {
                await Send.UnauthorizedAsync(ct);
                return;
            }

            await Send.ForbiddenAsync(ct);
            return;
        }

        var caller = authResult.Value;
        if (!string.Equals(caller.AuthenticationMethod, nameof(AuthenticationMethod.TenantUser), StringComparison.OrdinalIgnoreCase)
            || caller.Id != req.StudentId)
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var query = new GetStudentDashboardQuery(req.StudentId);
        var result = await _module.Send(query, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        var academies = result.Value.ToDictionary(
            g => g.Key,
            g => g.Value.Select(r => new EnrollmentDto(
                r.EnrollmentId,
                r.CourseId,
                r.Status,
                r.CompletedItemsCount,
                r.ActiveItemsCount,
                r.CompletionPercentage,
                r.EnrolledOn)).ToList());

        await Send.OkAsync(new DashboardResponse(academies), ct);
    }
}
