using AlphaZero.Modules.Tenants.Application.Tenants.Commands.DeactivateTenant;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Tenants.Presentation.Endpoints.DeactivateTenant;

public sealed record DeactivateTenantRequest { public Guid Id { get; init; } }

public sealed class DeactivateTenantSummary : Summary<DeactivateTenantEndpoint>
{
    public DeactivateTenantSummary()
    {
        Summary = "Deactivates an academy tenant";
        Description = "Soft-deletes and permanently deactivates an academy tenant while keeping its subdomain reserved.";
        Response(204, "Tenant deactivated successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing tenants:Manage permission)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Tenant not found (Tenant.NotFound)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Tenant is already deactivated (Tenant.AlreadyDeactivated)");
    }
}

public sealed class DeactivateTenantEndpoint(TenantsModule module) : Endpoint<DeactivateTenantRequest>
{
    public override void Configure()
    {
        Patch("/tenants/{Id}/deactivate");
        this.AccessControl("tenants:Manage", req => ResourceArn.ForTenant(req.Id));
        Description(d => d.WithTags("Tenants").ClearDefaultAccepts());
        Summary(new DeactivateTenantSummary());
    }

    public override async Task HandleAsync(DeactivateTenantRequest req, CancellationToken ct)
    {
        var command = new DeactivateTenantCommand(req.Id);
        var result = await module.Send(command, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
