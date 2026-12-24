using AlphaZero.Modules.Tenants.Application.Queries;
using AlphaZero.Modules.Tenants.Application.Tenants.Queries.GetTenant;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Tenants.Presentation.Endpoints.GetTenant;

public sealed record GetTenantRequest { public Guid Id { get; init; } }

public sealed class GetTenantSummary : Summary<GetTenantEndpoint>
{
    public GetTenantSummary()
    {
        Summary = "Gets tenant details by ID";
        Description = "Retrieves configuration and metadata for the specified academy tenant.";
        Response<TenantDto>(200, "Tenant retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing tenants:Manage permission)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Tenant not found (Tenant.NotFound)");
    }
}

public sealed class GetTenantEndpoint(TenantsModule module) : Endpoint<GetTenantRequest, TenantDto>
{
    public override void Configure()
    {
        Get("/tenants/{Id}");
        this.AccessControl("tenants:Manage", req => ResourceArn.ForTenant(req.Id));
        Description(d => d.WithTags("Tenants"));
        Summary(new GetTenantSummary());
    }

    public override async Task HandleAsync(GetTenantRequest req, CancellationToken ct)
    {
        var query = new GetTenantQuery(req.Id);
        var result = await module.Send(query, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
