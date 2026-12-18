using AlphaZero.Modules.Identity.Application.Principals.Commands.DeletePrincipal;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Identity.Presentation.Principals.Commands.DeletePrincipal;

public record DeletePrincipalRequest
{
    public Guid PrincipalId { get; init; }
}

public class DeletePrincipalSummary : Summary<DeletePrincipalEndpoint>
{
    public DeletePrincipalSummary()
    {
        Summary = "Soft-deletes a principal";
        Description = "Retires an IAM principal so it cannot be assigned to new users or plans while preserving existing assignments.";
        Response(204, "Principal soft-deleted successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (PrincipalId empty or global principal)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing identity:ManagePrincipals permission)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Principal not found (Principal.NotFound)");
    }
}

public class DeletePrincipalEndpoint : Endpoint<DeletePrincipalRequest>
{
    private readonly IdentityModule _module;

    public DeletePrincipalEndpoint(IdentityModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Delete("/identity/principals/{PrincipalId}");
        this.AccessControl("identity:ManagePrincipals", (req, tenantId) => ResourceArn.ForTenant(tenantId));
        Description(d => d.WithTags("Identity"));
        Summary(new DeletePrincipalSummary());
    }

    public override async Task HandleAsync(DeletePrincipalRequest req, CancellationToken ct)
    {
        var command = new DeletePrincipalCommand(req.PrincipalId);
        var result = await _module.Send(command, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
