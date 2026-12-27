using AlphaZero.Modules.Identity.Application.Users.Queries.GetUserDevices;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Identity.Presentation.Users.Devices;

public class GetUserDevicesSummary : Summary<GetUserDevicesEndpoint>
{
    public GetUserDevicesSummary()
    {
        Summary = "Lists the authenticated tenant user's registered devices";
        Description = "Returns only the authenticated caller's own registered devices and indicates which is currently the main device.";
        Response<IReadOnlyList<UserDeviceDto>>(200, "Devices retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized (Missing or invalid sub GUID)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Requires TenantUser authentication)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "User not found (User.NotFound)");
    }
}

public class GetUserDevicesEndpoint(IdentityModule module) : EndpointWithoutRequest<IReadOnlyList<UserDeviceDto>>
{
    public override void Configure()
    {
        Get("/identity/users/devices");
        Description(d => d.WithTags("Devices"));
        Summary(new GetUserDevicesSummary());
    }

    public override async Task HandleAsync(CancellationToken ct)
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

        var result = await module.Send(new GetUserDevicesQuery(userId), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
