using AlphaZero.Modules.Tenants.Application.Tenants.Commands.SuspendTenant;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Tenants.Presentation.Endpoints.SuspendTenant;

public sealed record SuspendTenantRequest { public Guid Id { get; init; } }

public sealed class SuspendTenantSummary : Summary<SuspendTenantEndpoint>
{
    public SuspendTenantSummary()
    {
        Summary = "Suspends an academy tenant";
        Description = "Transitions an active academy tenant to Suspended status without deleting its data or branding.";
        Response(204, "Tenant suspended successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing tenants:Manage permission)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Tenant not found (Tenant.NotFound)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Tenant is already suspended or deactivated (Tenant.AlreadySuspended, Tenant.Deactivated)");
    }
}

public sealed class SuspendTenantEndpoint(TenantsModule module) : Endpoint<SuspendTenantRequest>
{
    public override void Configure()
    {
        Patch("/tenants/{Id}/suspend");
        this.AccessControl("tenants:Manage", req => ResourceArn.ForTenant(req.Id));
        Description(d => d.WithTags("Tenants").ClearDefaultAccepts());
        Summary(new SuspendTenantSummary());
    }

    public override async Task HandleAsync(SuspendTenantRequest req, CancellationToken ct)
    {
        var command = new SuspendTenantCommand(req.Id);
        var result = await module.Send(command, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
