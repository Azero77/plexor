using AlphaZero.Modules.Identity.Application.Users.Commands.ResetMainDeviceCooldown;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Identity.Presentation.Users.Devices;

public record ResetMainDeviceRequest
{
    public Guid TenantUserId { get; init; }
}

public class ResetMainDeviceSummary : Summary<ResetMainDeviceEndpoint>
{
    public ResetMainDeviceSummary()
    {
        Summary = "Resets the 90-day main-device switch cooldown for a tenant user";
        Description = "Support recovery action for lost-phone scenarios. Clears LastMainDeviceSwitchDate for a tenant user within the caller's tenant and emits an audit log.";
        Response(204, "Main-device switch cooldown cleared");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (TenantUserId empty)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing identity:ManagePrincipals permission)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Tenant user not found (User.NotFound)");
    }
}

public class ResetMainDeviceEndpoint(IdentityModule module) : EndpointWithoutRequest
{
    public override void Configure()
    {
        Post("/identity/users/{TenantUserId}/devices/reset-main");
        this.AccessControl(AlphaZero.Shared.Authorization.Permissions.Identity.ManagePrincipals.Name, (_, tenantId) => ResourceArn.ForTenant(tenantId));
        Description(d => d.WithTags("Devices"));
        Summary(new ResetMainDeviceSummary());
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var tenantUserId = Route<Guid>("TenantUserId");
        var result = await module.Send(new ResetMainDeviceCooldownCommand(tenantUserId), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
