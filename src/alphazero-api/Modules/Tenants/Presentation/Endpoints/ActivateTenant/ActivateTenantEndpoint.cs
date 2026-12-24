using AlphaZero.Modules.Tenants.Application.Tenants.Commands.ActivateTenant;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Tenants.Presentation.Endpoints.ActivateTenant;

public sealed record ActivateTenantRequest { public Guid Id { get; init; } }

public sealed class ActivateTenantSummary : Summary<ActivateTenantEndpoint>
{
    public ActivateTenantSummary()
    {
        Summary = "Activates a suspended academy tenant";
        Description = "Transitions a suspended academy tenant back to Active status.";
        Response(204, "Tenant activated successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing tenants:Manage permission)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Tenant not found (Tenant.NotFound)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Tenant is already active or deactivated (Tenant.AlreadyActive, Tenant.Deactivated)");
    }
}

public sealed class ActivateTenantEndpoint(TenantsModule module) : Endpoint<ActivateTenantRequest>
{
    public override void Configure()
    {
        Patch("/tenants/{Id}/activate");
        this.AccessControl("tenants:Manage", req => ResourceArn.ForTenant(req.Id));
        Description(d => d.WithTags("Tenants").ClearDefaultAccepts());
        Summary(new ActivateTenantSummary());
    }

    public override async Task HandleAsync(ActivateTenantRequest req, CancellationToken ct)
    {
        var command = new ActivateTenantCommand(req.Id);
        var result = await module.Send(command, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
