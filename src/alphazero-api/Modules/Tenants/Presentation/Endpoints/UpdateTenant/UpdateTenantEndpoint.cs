using AlphaZero.Modules.Tenants.Application.Tenants.Commands.UpdateTenant;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Tenants.Presentation.Endpoints.UpdateTenant;

public sealed record UpdateTenantRequest
{
    public Guid Id { get; init; }
    public string Name { get; init; } = default!;
    public string? PrimaryColor { get; init; }
    public string? SecondaryColor { get; init; }
    public string? LogoUrl { get; init; }
    public string? DarkModeLogoUrl { get; init; }
    public string? FaviconUrl { get; init; }
}

public sealed class UpdateTenantSummary : Summary<UpdateTenantEndpoint>
{
    public UpdateTenantSummary()
    {
        Summary = "Updates tenant details and branding";
        Description = "Updates the name, logos, favicon, and dynamic brand colors of an academy tenant.";
        Response(204, "Tenant updated successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (Id empty, Name empty/too long, Invalid hex colors)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing tenants:Manage permission)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Tenant not found (Tenant.NotFound)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Tenant is deactivated (Tenant.Deactivated)");
    }
}

public sealed class UpdateTenantEndpoint(TenantsModule module) : Endpoint<UpdateTenantRequest>
{
    public override void Configure()
    {
        Put("/tenants/{Id}");
        this.AccessControl("tenants:Manage", req => ResourceArn.ForTenant(req.Id));
        Description(d => d.WithTags("Tenants"));
        Summary(new UpdateTenantSummary());
    }

    public override async Task HandleAsync(UpdateTenantRequest req, CancellationToken ct)
    {
        var command = new UpdateTenantCommand(
            req.Id,
            req.Name,
            req.PrimaryColor,
            req.SecondaryColor,
            req.LogoUrl,
            req.DarkModeLogoUrl,
            req.FaviconUrl);

        var result = await module.Send(command, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
