using AlphaZero.Modules.Identity.Application.Principals.Queries.ListPrincipals;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using AlphaZero.Shared.Queries;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Identity.Presentation.Principals.Queries.ListPrincipals;

public record ListPrincipalsRequest
{
    [QueryParam]
    public string? Search { get; init; }

    [QueryParam]
    public string? PrincipalType { get; init; }

    [QueryParam]
    public bool IncludeDeleted { get; init; } = false;

    [QueryParam]
    public int Page { get; init; } = 1;

    [QueryParam]
    public int PerPage { get; init; } = 25;
}

public class ListPrincipalsSummary : Summary<ListPrincipalsEndpoint>
{
    public ListPrincipalsSummary()
    {
        Summary = "Lists tenant principals";
        Description = "Lists IAM principals owned by the current tenant with optional search, type, and soft-delete filters.";
        Response<PagedResult<PrincipalDto>>(200, "Principals retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (invalid paging, principalType, or search length)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing identity:ManagePrincipals permission)");
    }
}

public class ListPrincipalsEndpoint : Endpoint<ListPrincipalsRequest, PagedResult<PrincipalDto>>
{
    private readonly IdentityModule _module;

    public ListPrincipalsEndpoint(IdentityModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Get("/identity/principals");
        this.AccessControl(AlphaZero.Shared.Authorization.Permissions.Identity.ManagePrincipals.Name, (req, tenantId) => ResourceArn.ForTenant(tenantId));
        Description(d => d.WithTags("Identity"));
        Summary(new ListPrincipalsSummary());
    }

    public override async Task HandleAsync(ListPrincipalsRequest req, CancellationToken ct)
    {
        var query = new ListPrincipalsQuery(req.Search, req.PrincipalType, req.IncludeDeleted, req.Page, req.PerPage);
        var result = await _module.Send(query, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
