using AlphaZero.Modules.Courses.Application.Analytics.Queries.GetTenantAnalytics;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Analytics;

public class GetTenantAnalyticsSummary : Summary<GetTenantAnalyticsEndpoint>
{
    public GetTenantAnalyticsSummary()
    {
        Summary = "Retrieves Academy-wide course and enrollment analytics";
        Description = "Returns lightweight tenant-scoped counts of courses and enrollments grouped by status (ADR-0016 D0.12, ADR-0018 D3.2).";
        Response<TenantAnalyticsDto>(200, "Tenant analytics retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing courses:ViewAnalytics permission on course root)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Conflict (Tenant.Required)");
    }
}

public class GetTenantAnalyticsEndpoint : EndpointWithoutRequest<TenantAnalyticsDto>
{
    private readonly CoursesModule _module;

    public GetTenantAnalyticsEndpoint(CoursesModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Get("/courses/analytics/tenant");
        this.AccessControl("courses:ViewAnalytics", (_, tenantId) => ResourceArn.ForServiceRoot("course", tenantId));
        Description(d => d.WithTags("Analytics"));
        Summary(new GetTenantAnalyticsSummary());
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var result = await _module.Send(new GetTenantAnalyticsQuery(), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
