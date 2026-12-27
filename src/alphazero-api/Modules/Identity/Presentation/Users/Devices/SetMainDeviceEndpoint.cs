using AlphaZero.Modules.Identity.Application.Users.Commands.SetMainDevice;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Identity.Presentation.Users.Devices;

public record SetMainDeviceRequest
{
    public Guid DeviceId { get; init; }
}

public class SetMainDeviceSummary : Summary<SetMainDeviceEndpoint>
{
    public SetMainDeviceSummary()
    {
        Summary = "Sets the user's primary device";
        Description = "Updates the user's main device for playback security (90-day switch cooldown). After switching, the BFF should refresh/re-authenticate to issue a new token with the updated main_device_id claim.";
        Response(204, "Main device updated successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Cooldown active (Device.Cooldown)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized (Missing or invalid sub GUID)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Requires TenantUser authentication)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Device not found (Device.NotFound)");
    }
}

public class SetMainDeviceEndpoint(IdentityModule module) : Endpoint<SetMainDeviceRequest>
{
    public override void Configure()
    {
        Post("/identity/users/devices/main");
        Description(d => d.WithTags("Devices"));
        Summary(new SetMainDeviceSummary());
    }

    public override async Task HandleAsync(SetMainDeviceRequest req, CancellationToken ct)
    {
        var authMethod = User.Claims.FirstOrDefault(c => c.Type == "auth_method")?.Value;
        if (!string.Equals(authMethod, nameof(AuthenticationMethod.TenantUser), StringComparison.OrdinalIgnoreCase))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var userIdStr = User.Claims.FirstOrDefault(c => c.Type == "sub")?.Value;
        if (!Guid.TryParse(userIdStr, out var userId))
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var command = new SetMainDeviceCommand(
            userId,
            req.DeviceId);

        var result = await module.Send(command, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
