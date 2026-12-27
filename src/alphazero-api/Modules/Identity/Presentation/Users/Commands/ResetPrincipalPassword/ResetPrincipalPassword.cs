using AlphaZero.Modules.Identity.Application.Users.Commands.ResetPrincipalPassword;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Identity.Presentation.Users.Commands.ResetPrincipalPassword;

public record ResetPrincipalPasswordRequest
{
    public Guid UserId { get; init; }
    public string NewPassword { get; init; } = string.Empty;
}

public class ResetPrincipalPasswordSummary : Summary<ResetPrincipalPasswordEndpoint>
{
    public ResetPrincipalPasswordSummary()
    {
        Summary = "Resets the password of a local user principal";
        Description = "Resets the password of a local non-managed PrincipalType.User IAM principal. Managed Role principals and Keycloak-managed Global/TenantUser accounts are excluded.";
        Response(204, "Password reset successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (UserId empty or NewPassword empty / shorter than 8 characters)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing identity:ManagePrincipals permission or target exceeds caller scope)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Principal not found (Principal.NotFound)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(409, "Target is a Role or managed principal (Principal.ManagedOrRole)");
    }
}

public class ResetPrincipalPasswordEndpoint : Endpoint<ResetPrincipalPasswordRequest>
{
    private readonly IdentityModule _module;

    public ResetPrincipalPasswordEndpoint(IdentityModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Post("/identity/users/{UserId}/reset-password");
        this.AccessControl("identity:ManagePrincipals", (req, tenantId) => ResourceArn.ForTenant(tenantId));
        Description(d => d.WithTags("Identity"));
        Summary(new ResetPrincipalPasswordSummary());
    }

    public override async Task HandleAsync(ResetPrincipalPasswordRequest req, CancellationToken ct)
    {
        var command = new ResetPrincipalPasswordCommand(req.UserId, req.NewPassword);
        var result = await _module.Send(command, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
