using AlphaZero.Modules.Identity.Application.Auth.Commands.LoginAsTenantUser;
using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Identity.Presentation.Auth.Commands.LoginAsTenantUser;

public record LoginAsTenantUserRequest
{
    public Guid TenantId { get; init; }
    public string PublicKey { get; init; } = string.Empty;
    public string DeviceName { get; init; } = "Unknown Device";
    public string Platform { get; init; } = string.Empty;
}

public class LoginAsTenantUserSummary : Summary<LoginAsTenantUserEndpoint>
{
    public LoginAsTenantUserSummary()
    {
        Summary = "Exchanges global IDP token for a tenant-scoped access token";
        Description = "Authenticates an IDP user against a tenant, registers or verifies their device, and returns a tenant token.";
        Response<TokenResponse>(200, "Token exchange successful");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (Invalid Platform)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized (Missing or invalid IDP claims)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (or Tenant.Suspended when the academy is suspended)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Tenant not found or deactivated (Tenant.NotFound)");
    }
}

public class LoginAsTenantUserEndpoint : Endpoint<LoginAsTenantUserRequest, TokenResponse>
{
    private readonly IdentityModule _module;

    public LoginAsTenantUserEndpoint(IdentityModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Post("/identity/auth/exchange-tenant-token");
        // This endpoint requires the GLOBAL Cognito JWT
        // It will be validated by the standard ASP.NET Core Authentication middleware
        // which we will configure for Cognito
        Description(d => d.WithTags("Identity Auth"));
        Summary(new LoginAsTenantUserSummary());
    }

    public override async Task HandleAsync(LoginAsTenantUserRequest req, CancellationToken ct)
    {
        // Extract the sub claim from the Cognito JWT
        var identityId = User.Claims.FirstOrDefault(c => c.Type == "sub")?.Value;
        var name = User.Claims.FirstOrDefault(c => c.Type == "name")?.Value ?? "User";

        if (string.IsNullOrEmpty(identityId))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var command = new LoginAsTenantUserCommand(
            identityId, 
            req.TenantId, 
            name, 
            req.PublicKey, 
            req.DeviceName, 
            req.Platform);
            
        var result = await _module.Send(command, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
