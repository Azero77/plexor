using AlphaZero.Modules.Identity.Application.Users.Commands.RegisterDevice;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Identity.Presentation.Users.Devices;

public record RegisterDeviceRequest
{
    public string DeviceName { get; init; } = default!;
    public string Platform { get; init; } = default!;
    public string PublicKey { get; init; } = default!;
}

public record RegisterDeviceResponse(Guid DeviceId);

public class RegisterDeviceSummary : Summary<RegisterDeviceEndpoint>
{
    public RegisterDeviceSummary()
    {
        Summary = "Registers a new device for the user";
        Description = "Registers a client device public key for secure offline playback.";
        Response<RegisterDeviceResponse>(200, "Device registered successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (DeviceName empty/too long, PublicKey empty, Platform invalid)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized (Missing or invalid sub GUID)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Requires TenantUser authentication)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Device already registered (Device.Exists)");
    }
}

public class RegisterDeviceEndpoint(IdentityModule module) : Endpoint<RegisterDeviceRequest, RegisterDeviceResponse>
{
    public override void Configure()
    {
        Post("/identity/users/devices");
        Description(d => d.WithTags("Devices"));
        Summary(new RegisterDeviceSummary());
    }

    public override async Task HandleAsync(RegisterDeviceRequest req, CancellationToken ct)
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

        var command = new RegisterDeviceCommand(
            userId,
            req.DeviceName,
            req.Platform,
            req.PublicKey);

        var result = await module.Send(command, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(new RegisterDeviceResponse(result.Value), ct);
    }
}
